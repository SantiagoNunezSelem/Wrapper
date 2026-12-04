using System.Globalization;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using backend.Data;
using backend.Models;
using backend.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace backend.Services;

/// <summary>
/// The whole subscription lifecycle in one place: opening a checkout, applying what
/// Mercado Pago reports, cancelling, and reconciling.
///
/// One rule governs everything here — <b>Mercado Pago decides, we record</b>. Local
/// state is never advanced optimistically (no "assume it worked" after a redirect),
/// because the only thing that actually moves money is on their side. Every state
/// change re-reads the resource and writes a <see cref="SubscriptionEvent"/>, so the
/// history screen and any future billing dispute have a real trail.
/// </summary>
public sealed class SubscriptionService(
    AppDbContext db,
    MercadoPagoClient client,
    TrialEligibilityService trialEligibility,
    IOptions<MercadoPagoOptions> options,
    ILogger<SubscriptionService> logger)
{
    private readonly MercadoPagoOptions _options = options.Value;

    // ---------------------------------------------------------------------------
    // Reading
    // ---------------------------------------------------------------------------

    public PlanInfo GetPlanInfo() =>
        new(
            _options.Plan.TransactionAmountArs,
            MercadoPagoPlanOptions.CurrencyId,
            MercadoPagoPlanOptions.Frequency,
            MercadoPagoPlanOptions.FrequencyType,
            _options.Plan.TrialFrequencyDays,
            MercadoPagoPlanOptions.TrialFrequencyType,
            _options.Reason,
            client.IsConfigured);

    /// <summary>
    /// Mercado Pago's own subscription page, where the payer replaces the card behind a
    /// running subscription. There is no API for that — no endpoint accepts a new card
    /// token for an existing preapproval — so the honest move is to send them where it
    /// actually works instead of building a form that cannot save.
    /// </summary>
    public string? GetManageUrl() =>
        string.IsNullOrWhiteSpace(_options.ManageUrl) ? null : _options.ManageUrl;

    public async Task<IReadOnlyList<SubscriptionInvoice>> GetInvoicesAsync(Guid userId, CancellationToken cancellationToken) =>
        await db.SubscriptionInvoices
            .Where(invoice => invoice.UserId == userId)
            .OrderByDescending(invoice => invoice.PeriodStartUtc ?? invoice.PaidAtUtc ?? invoice.CreatedAtUtc)
            .Take(60)
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<SubscriptionEvent>> GetEventsAsync(Guid userId, CancellationToken cancellationToken) =>
        await db.SubscriptionEvents
            .Where(item => item.UserId == userId)
            .OrderByDescending(item => item.CreatedAtUtc)
            .Take(60)
            .ToListAsync(cancellationToken);

    // ---------------------------------------------------------------------------
    // Checkout
    // ---------------------------------------------------------------------------

    /// <summary>
    /// Opens a checkout: a local "pendiente" row and the URL to send the payer's browser
    /// to.
    ///
    /// The preapproval is created here, per payer, with <c>status: "pending"</c> and no
    /// card token (see <see cref="MercadoPagoClient.CreateSubscriptionAsync"/>), so this
    /// method already knows its id and has stamped <c>external_reference</c> with the
    /// local row's — which is what stops a completed payment from being stranded on
    /// "pendiente". If Mercado Pago refuses the preapproval, checkout fails here and the
    /// payer is charged nothing; see <see cref="OpenProviderCheckoutAsync"/> for why there
    /// is no second route.
    /// </summary>
    /// <param name="payerEmail">
    /// The Mercado Pago account the person says they will pay with. Null keeps whatever
    /// the open checkout was created for, or the address already known for the account;
    /// with neither the checkout is refused (<c>payer_email_required</c>) instead of being
    /// opened for the Google login, which is often not the Mercado Pago account.
    /// </param>
    public async Task<CheckoutResult> StartCheckoutAsync(
        User user,
        HttpContext http,
        string? deviceId,
        string? payerEmail,
        CancellationToken cancellationToken)
    {
        if (!client.IsConfigured)
        {
            throw new MercadoPagoException("Mercado Pago is not configured: set MercadoPago:AccessToken.");
        }

        var requestedPayerEmail = NormalizePayerEmail(payerEmail);

        // The stored state is only as fresh as the last notification, and those arrive late
        // or not at all. Deciding on it is how a payer who had just authorised a
        // subscription was handed a second checkout — and charged for two — so an attempt
        // still pending here is re-read from Mercado Pago before anything below is decided.
        await RefreshPendingAttemptAsync(user, cancellationToken);

        // Anything still granting Pro blocks a second checkout, not only "activa" and
        // "trial": a cancelled subscription keeps the period it already paid for, and
        // buying again inside that window is paying twice over for the same days. Pro
        // given from the admin panel counts too, for the same reason.
        if (SubscriptionAccessEvaluator.HasCourtesyAccess(user) ||
            (SubscriptionAccessEvaluator.GetLatestRelevantSubscription(user) is { } current &&
             !current.IsDevSimulated &&
             SubscriptionAccessEvaluator.HasVipAccess(current)))
        {
            throw new SubscriptionConflictException("already_active", "This account already has an active subscription.");
        }

        // A checkout left half-finished is resumed, never duplicated. Mercado Pago keeps a
        // pending preapproval's init_point valid until it is authorised, so opening a
        // second one would leave the payer with two authorisable subscriptions — and the
        // very real chance of two monthly charges.
        if (FindResumableCheckout(user) is { CheckoutUrl: { Length: > 0 } resumeUrl } resumable)
        {
            // A row from before the address was stored was opened for the signed-in one,
            // which was all checkout defaulted to then.
            var openedFor = resumable.PayerEmail ?? OpenedForBeforeItWasStored(user);

            if (requestedPayerEmail is null ||
                string.Equals(PayerEmailFor(user, requestedPayerEmail), openedFor, StringComparison.OrdinalIgnoreCase))
            {
                // Typing the address the open checkout already carries still says whose
                // account is theirs.
                if (RememberPayerEmail(user, requestedPayerEmail))
                {
                    await db.SaveChangesAsync(cancellationToken);
                }

                return new CheckoutResult(
                    resumable.Status,
                    resumable.Id,
                    resumable.TrialWasApplied,
                    null,
                    resumeUrl,
                    Resumed: true);
            }

            // Resuming is the one thing that cannot help here: that link belongs to the
            // other address, and Mercado Pago will turn this person away from it every
            // time ("Tu e-mail no coincide con el de la suscripción"). It is closed before
            // the new one opens, so there are never two authorisable checkouts at once.
            await ReplaceCheckoutAsync(user, resumable, cancellationToken);
        }

        // Authorised at Mercado Pago with the first charge still on its way, or a charge
        // Mercado Pago is still deciding on: a new checkout here is a second subscription,
        // and both would be charged. There is nothing to resume either — the payer already
        // did their part — so the answer is to wait, which the screen says in so many words.
        if (SubscriptionAccessEvaluator.GetLatestRelevantSubscription(user) is { Status: "pendiente", IsDevSimulated: false } attempt &&
            SubscriptionAccessEvaluator.HasPaymentInFlight(attempt))
        {
            throw new SubscriptionConflictException(
                "payment_in_progress",
                "Mercado Pago is still processing a payment for this account.");
        }

        // The one place the address can be missing: a new checkout has to know whose account
        // will pay, and the signed-in Google address is a bad guess — often not the Mercado
        // Pago one, which opened checkouts nobody could authorise. The screen asks first, and
        // a request that still arrives without one (a tab from before that) is refused here
        // instead of defaulted.
        var payerEmailForCheckout = PayerEmailFor(user, requestedPayerEmail);

        var eligibility = await trialEligibility.EvaluateAsync(user, http, deviceId, cancellationToken);

        // Built but not tracked yet: a half-built row must not be written before Mercado
        // Pago has accepted anything. Its Id exists from construction, which is what
        // external_reference carries.
        var subscription = new Subscription
        {
            UserId = user.Id,
            Status = "pendiente",
            PlanType = "mensual",
            PaymentProvider = "mercadopago",
            Amount = _options.Plan.TransactionAmountArs,
            CurrencyId = MercadoPagoPlanOptions.CurrencyId,
            TrialWasApplied = eligibility.IsEligible,
            PayerEmail = payerEmailForCheckout,
        };

        var redirectUrl = await OpenProviderCheckoutAsync(subscription, eligibility.IsEligible, cancellationToken);

        subscription.CheckoutUrl = redirectUrl;

        db.Subscriptions.Add(subscription);
        user.Subscriptions.Add(subscription);

        // The link is open, so the address is kept as the account's own: the next checkout
        // opens for it without asking, and the screen keeps it next to the button with a
        // "Cambiar" — whether it was the right account is something only Mercado Pago's own
        // page says. An address Mercado Pago refuses to open a checkout for never gets here.
        RememberPayerEmail(user, requestedPayerEmail);

        // Burned here, not on conversion: an abandoned checkout still consumes the offer,
        // the conservative direction (see TrialEligibilityService.Claim).
        if (eligibility.IsEligible)
        {
            trialEligibility.Claim(user, subscription, eligibility.Identity);
        }

        RecordEvent(
            subscription,
            "checkout",
            action: eligibility.IsEligible ? "trial" : "no_trial",
            externalEventId: null,
            notes: eligibility.Reason is { } reason ? $"trial denied: {reason}" : null);

        await db.SaveChangesAsync(cancellationToken);

        return new CheckoutResult(subscription.Status, subscription.Id, eligibility.IsEligible, eligibility.Reason, redirectUrl);
    }

    /// <summary>
    /// Re-reads the latest attempt from Mercado Pago when it is still "pendiente" here.
    /// A failure is logged and swallowed: opening the checkout reaches Mercado Pago too,
    /// and fails on its own with a clearer message if they are down.
    /// </summary>
    private async Task RefreshPendingAttemptAsync(User user, CancellationToken cancellationToken)
    {
        if (SubscriptionAccessEvaluator.GetLatestRelevantSubscription(user) is not { Status: "pendiente", IsDevSimulated: false } latest ||
            string.IsNullOrWhiteSpace(latest.ExternalSubscriptionId))
        {
            return;
        }

        try
        {
            await SyncAsync(user, cancellationToken);
        }
        catch (MercadoPagoException exception)
        {
            logger.LogWarning(exception, "Could not re-read the pending attempt for user {UserId} before checkout.", user.Id);
        }
    }

    /// <summary>
    /// The still-usable checkout on this account, if there is one. Only a row that
    /// Mercado Pago has not authorised counts, and only while the link is young enough to
    /// still be the same offer — a month-old "pendiente" is an abandoned attempt, not a
    /// payment in progress, and its price may not even be current any more.
    /// </summary>
    private Subscription? FindResumableCheckout(User user) =>
        user.Subscriptions
            .Where(item =>
                item.Status == "pendiente" &&
                !item.IsDevSimulated &&
                !string.IsNullOrWhiteSpace(item.CheckoutUrl) &&
                item.CreatedAtUtc >= DateTime.UtcNow.AddHours(-_options.PendingCheckoutHours))
            .OrderByDescending(item => item.CreatedAtUtc)
            .FirstOrDefault();

    /// <summary>
    /// The address a checkout is opened for. <c>MercadoPago:TestPayerEmail</c> wins over
    /// everything, because against a test seller no other payer is accepted at all; then
    /// the one the person typed; then the one already known for the account. There is no
    /// last resort: the Google login is not a guess worth opening a checkout on, so with
    /// nothing else the checkout is refused and the screen asks.
    /// </summary>
    private string PayerEmailFor(User user, string? chosen) =>
        !string.IsNullOrWhiteSpace(_options.TestPayerEmail) ? _options.TestPayerEmail
        : chosen
          ?? KnownPayerEmail(user)
          ?? throw new SubscriptionConflictException(
              "payer_email_required",
              "Mercado Pago needs the email of the account that will pay.");

    /// <summary>
    /// The Mercado Pago address this person is known to pay with, when there is one: what
    /// they typed at their last checkout or, for an account that paid before that was kept,
    /// the address on a subscription that actually ran (a free week that started, or a
    /// month that was charged). A row that never got past "pendiente" proves nothing — it
    /// may carry the Google address nobody ever checked, which is the very guess this
    /// replaces.
    /// </summary>
    internal static string? KnownPayerEmail(User user) =>
        !string.IsNullOrWhiteSpace(user.MercadoPagoEmail)
            ? user.MercadoPagoEmail
            : user.Subscriptions
                .Where(item =>
                    !item.IsDevSimulated &&
                    !string.IsNullOrWhiteSpace(item.PayerEmail) &&
                    (item.TrialEndsAtUtc is not null || item.LastPaymentAtUtc is not null))
                .OrderByDescending(item => item.CreatedAtUtc)
                .Select(item => item.PayerEmail)
                .FirstOrDefault();

    /// <summary>
    /// Keeps a typed address as the account's own, so the next checkout opens for it
    /// without asking. Not while <c>MercadoPago:TestPayerEmail</c> is set: then whatever was
    /// typed is ignored, and a test payer's address must never end up as a real person's.
    /// </summary>
    /// <returns>Whether the account changed and needs saving.</returns>
    private bool RememberPayerEmail(User user, string? requestedPayerEmail)
    {
        if (requestedPayerEmail is null ||
            !string.IsNullOrWhiteSpace(_options.TestPayerEmail) ||
            string.Equals(user.MercadoPagoEmail, requestedPayerEmail, StringComparison.Ordinal))
        {
            return false;
        }

        user.MercadoPagoEmail = requestedPayerEmail;
        user.UpdatedAtUtc = DateTime.UtcNow;
        return true;
    }

    /// <summary>
    /// Who a checkout row without a stored address was opened for: the test payer when one
    /// is configured, otherwise the signed-in address — all that checkout defaulted to
    /// before the address was kept per attempt.
    /// </summary>
    private string OpenedForBeforeItWasStored(User user) =>
        !string.IsNullOrWhiteSpace(_options.TestPayerEmail) ? _options.TestPayerEmail : user.Email;

    /// <summary>
    /// Trims and lower-cases a typed payer address, or refuses it. Blank means "not
    /// chosen" and comes back null. The check is deliberately just "is this an address":
    /// only Mercado Pago knows which accounts exist, and it says so on its own page.
    /// </summary>
    private static string? NormalizePayerEmail(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var normalized = value.Trim().ToLowerInvariant();

        if (normalized.Length > 320 ||
            !MailAddress.TryCreate(normalized, out var parsed) ||
            parsed.Address != normalized ||
            !parsed.Host.Contains('.'))
        {
            throw new SubscriptionConflictException("invalid_payer_email", "That is not a valid email address.");
        }

        return normalized;
    }

    /// <summary>
    /// Closes an unfinished checkout so it can be opened again for another Mercado Pago
    /// account. Cancelled at Mercado Pago first: if that fails, nothing here changes and
    /// no second checkout is opened, since two authorisable preapprovals for one account
    /// is how a customer ends up charged twice a month.
    ///
    /// The free week goes back the same way it does for "Descartar": nobody got a day of
    /// it, and the new checkout claims it again straight away.
    /// </summary>
    private async Task ReplaceCheckoutAsync(User user, Subscription previous, CancellationToken cancellationToken)
    {
        // A charge Mercado Pago is still working on is money possibly on its way. Closing
        // the row under it would strand that payment; the screen does not offer this then.
        if (SubscriptionAccessEvaluator.HasPaymentInFlight(previous))
        {
            throw new SubscriptionConflictException(
                "payment_in_progress",
                "Mercado Pago is still processing a payment for this checkout.");
        }

        if (!string.IsNullOrWhiteSpace(previous.ExternalSubscriptionId))
        {
            await client.CancelSubscriptionAsync(previous.ExternalSubscriptionId, cancellationToken);
        }

        if (await NothingWasEverCollectedAsync(previous, cancellationToken))
        {
            await trialEligibility.ReleaseAsync(user, previous, cancellationToken);
        }

        previous.Status = "cancelada";
        previous.CancelledAtUtc = DateTime.UtcNow;
        previous.CheckoutUrl = null;
        previous.UpdatedAtUtc = DateTime.UtcNow;
        RecordEvent(previous, "cancel", "payer_email_changed", null, "Checkout replaced to pay with a different Mercado Pago account.");

        // Saved on its own: once Mercado Pago has cancelled it, a failure opening the next
        // one must not leave this row still offering a link that no longer works.
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Asks Mercado Pago for a checkout URL: one preapproval for this payer, whose id and
    /// <c>external_reference</c> are stamped on the local row before the redirect.
    ///
    /// There is deliberately no fallback to the shared plan link. Redirecting there when
    /// this call fails reads as resilience and is the opposite: that link is anonymous, so
    /// Mercado Pago charges the card and creates a subscription on their side with an id we
    /// never learn and no <c>external_reference</c>. Nothing links it back — the webhook
    /// can only guess by payer email, the reconciler skips it for having no id — so the
    /// payer watches "pendiente" forever while being debited every month, and we cannot
    /// even cancel it for them. A checkout that refuses to open is an annoyance the payer
    /// can retry; a charge nobody can match is money we cannot account for.
    /// </summary>
    private async Task<string> OpenProviderCheckoutAsync(
        Subscription subscription,
        bool withTrial,
        CancellationToken cancellationToken)
    {
        var preapproval = await client.CreateSubscriptionAsync(
            subscription.PayerEmail!,
            subscription.Id.ToString(),
            withTrial,
            cancellationToken);

        var initPoint = preapproval.InitPoint ?? preapproval.SandboxInitPoint;
        if (string.IsNullOrWhiteSpace(preapproval.Id) || string.IsNullOrWhiteSpace(initPoint))
        {
            throw new MercadoPagoException(
                "Mercado Pago accepted the preapproval but returned no usable checkout URL.");
        }

        // Stored before the redirect — the whole point of this path.
        subscription.ExternalSubscriptionId = preapproval.Id;
        subscription.ExternalPlanId = preapproval.PreapprovalPlanId;

        if (withTrial)
        {
            subscription.TrialStartsAtUtc = DateTime.UtcNow;
        }

        return initPoint;
    }

    // ---------------------------------------------------------------------------
    // Cancellation
    // ---------------------------------------------------------------------------

    /// <summary>
    /// Turns off automatic renewal. Access is intentionally *not* revoked: the customer
    /// keeps what their last charge already bought, which is both the stated policy and
    /// the thing that keeps cancellations from turning into refund requests.
    ///
    /// Cancelling inside the free week is the case worth being precise about — Mercado
    /// Pago's own engine is what schedules the first debit, so removing the preapproval
    /// before that date means the charge is never attempted at all. That is a stronger
    /// promise than "we will refund you", and the screen is allowed to say it because
    /// <see cref="CancellationOutcome.NothingWillBeCharged"/> is decided from the state
    /// Mercado Pago just confirmed, not from what the customer clicked.
    /// </summary>
    public async Task<CancellationOutcome> CancelAsync(User user, CancellationToken cancellationToken)
    {
        var subscription = SubscriptionAccessEvaluator.GetLatestRelevantSubscription(user)
            ?? throw new SubscriptionConflictException("no_subscription", "There is no subscription to cancel.");

        // Read before the status is overwritten: afterwards there is no way to tell a
        // cancellation during the free week from one after a paid month.
        var wasInTrial = subscription.Status == "trial" ||
                         (subscription.TrialEndsAtUtc is { } trialEnd && trialEnd > DateTime.UtcNow && subscription.LastPaymentAtUtc is null);

        if (subscription.Status is "cancelada")
        {
            return CancellationOutcome.From(subscription, wasInTrial, alreadyCancelled: true);
        }

        if (subscription.IsDevSimulated)
        {
            // The local toggle never touched Mercado Pago, so neither does cancelling it.
            subscription.Status = "cancelada";
            subscription.CancelledAtUtc = DateTime.UtcNow;
            subscription.NextBillingAtUtc = null;
            subscription.TrialEndsAtUtc = null;
            subscription.UpdatedAtUtc = DateTime.UtcNow;
            RecordEvent(subscription, "dev", "cancel", null, "Simulated subscription cancelled locally.");
            await db.SaveChangesAsync(cancellationToken);
            return CancellationOutcome.From(subscription, wasInTrial, alreadyCancelled: false);
        }

        if (string.IsNullOrWhiteSpace(subscription.ExternalSubscriptionId))
        {
            // An unlinked row that is still "pendiente" is an abandoned checkout: nothing
            // was ever authorised on Mercado Pago's side, so there is nothing to cancel
            // there — but leaving it standing keeps offering to resume a payment the
            // customer has just said they do not want. Closing it locally is both honest
            // and the only thing that can be done.
            if (subscription.Status == "pendiente")
            {
                // The free week is handed back. It was burned when the checkout opened —
                // the conservative default — but this customer never got a single day of
                // it, and "Cancelar" is the only way out of a checkout they changed their
                // mind about. Charging them their one free week for closing a tab would be
                // indefensible, and it costs nothing: they still get exactly one when they
                // do subscribe.
                await trialEligibility.ReleaseAsync(user, subscription, cancellationToken);

                subscription.Status = "cancelada";
                subscription.CancelledAtUtc = DateTime.UtcNow;
                subscription.CheckoutUrl = null;
                subscription.UpdatedAtUtc = DateTime.UtcNow;
                RecordEvent(subscription, "cancel", "abandoned_checkout", null, "Checkout closed before Mercado Pago authorised it.");
                await db.SaveChangesAsync(cancellationToken);
                return CancellationOutcome.From(subscription, wasInTrial, alreadyCancelled: false);
            }

            // Anything else unlinked is a row we cannot reason about — an active
            // subscription with no provider id should not exist — and quietly marking it
            // cancelled would tell the customer their billing stopped without stopping
            // anything.
            throw new SubscriptionConflictException("not_linked", "This subscription is not linked to Mercado Pago.");
        }

        var updated = await client.CancelSubscriptionAsync(subscription.ExternalSubscriptionId, cancellationToken);

        if (updated is not null)
        {
            await ApplyPreapprovalAsync(subscription, updated, cancellationToken, initiatedHere: true);
        }

        // Asked after the mapping, not before: the preapproval Mercado Pago just handed back
        // carries its own last_charged_date, and folding that in first means the question
        // below is answered with everything known about this subscription rather than with
        // whatever had reached the invoices by now.

        // The free week goes back whenever this subscription never collected a peso — not
        // only when the row was never linked to Mercado Pago, which is what this used to
        // check. That test stood in for "nothing was ever authorised", and it stopped being
        // a fair proxy the moment a declined card started leaving a perfectly linked row
        // behind: Mercado Pago authorises the preapproval on the payer picking a card, so a
        // checkout that was refused four times over has an id, has a preapproval, and has
        // still given this customer nothing. Charging them their one free week for a card
        // their bank declined is indefensible — and it costs nothing, because a declined
        // card never starts a free week, so retrying with a dead card in a loop yields
        // exactly as much Pro as it should: none.
        //
        // A free week that did run is the one case of "nothing collected" that is not
        // handed back: they had their Pro, and returning the week on cancellation would
        // let anyone chain free weeks forever by cancelling and subscribing again.
        if (!wasInTrial && await NothingWasEverCollectedAsync(subscription, cancellationToken))
        {
            await trialEligibility.ReleaseAsync(user, subscription, cancellationToken);
        }

        // Applied after the mapping, not before: ApplyPreapproval trusts the provider's
        // status, and a just-cancelled preapproval sometimes still reads as authorized for
        // a moment.
        subscription.Status = "cancelada";
        subscription.CancelledAtUtc ??= DateTime.UtcNow;
        subscription.CheckoutUrl = null;
        subscription.UpdatedAtUtc = DateTime.UtcNow;

        RecordEvent(subscription, "cancel", "user_requested", null, wasInTrial ? "Cancelled during the free trial." : null);
        await db.SaveChangesAsync(cancellationToken);

        logger.LogInformation("User {UserId} cancelled subscription {SubscriptionId}.", user.Id, subscription.Id);
        return CancellationOutcome.From(subscription, wasInTrial, alreadyCancelled: false);
    }

    /// <summary>Puts a paused subscription back on its schedule.</summary>
    public async Task<Subscription> ResumeAsync(User user, CancellationToken cancellationToken)
    {
        var subscription = RequireLinkedSubscription(user, "resume");

        if (subscription.Status is not "pausada")
        {
            throw new SubscriptionConflictException("not_paused", "Only a paused subscription can be resumed.");
        }

        var updated = await client.ResumeSubscriptionAsync(subscription.ExternalSubscriptionId!, cancellationToken);

        if (updated is not null)
        {
            await ApplyPreapprovalAsync(subscription, updated, cancellationToken, initiatedHere: true);
        }
        else
        {
            subscription.Status = "activa";
        }

        subscription.PausedAtUtc = null;
        subscription.UpdatedAtUtc = DateTime.UtcNow;

        RecordEvent(subscription, "resume", "user_requested", null, null);
        await db.SaveChangesAsync(cancellationToken);

        return subscription;
    }

    private static Subscription RequireLinkedSubscription(User user, string action)
    {
        var subscription = SubscriptionAccessEvaluator.GetLatestRelevantSubscription(user)
            ?? throw new SubscriptionConflictException("no_subscription", $"There is no subscription to {action}.");

        if (subscription.IsDevSimulated || string.IsNullOrWhiteSpace(subscription.ExternalSubscriptionId))
        {
            throw new SubscriptionConflictException("not_linked", "This subscription is not linked to Mercado Pago.");
        }

        return subscription;
    }

    // ---------------------------------------------------------------------------
    // Admin revocation
    // ---------------------------------------------------------------------------

    /// <summary>
    /// Takes Pro away now from every subscription still granting it — the admin panel's
    /// "Quitar VIP". Unlike <see cref="CancelAsync"/>, which leaves the customer the period
    /// they already paid for, access ends immediately: this is for tests, and for the rare
    /// account that has to lose Pro today.
    ///
    /// A subscription Mercado Pago would charge again is cancelled there first and only
    /// then marked revoked, so a failed call leaves that row as it was: an account charged
    /// every month for Pro it cannot use is worse than one that keeps Pro a while longer.
    /// </summary>
    /// <returns>The Mercado Pago ids cancelled on the way, for the audit trail.</returns>
    public async Task<IReadOnlyList<string>> RevokeAccessAsync(User user, CancellationToken cancellationToken)
    {
        var cancelled = new List<string>();

        // Plus whatever Mercado Pago would still charge without having granted anything yet —
        // an attempt authorised there whose first charge is on its way. Left out, "Quitar
        // VIP" took Pro away and left those to be charged a week later.
        foreach (var subscription in user.Subscriptions
                     .Where(item => SubscriptionAccessEvaluator.HasVipAccess(item) || SubscriptionAccessEvaluator.BillsAtProvider(item))
                     .ToList())
        {
            var bills = SubscriptionAccessEvaluator.BillsAtProvider(subscription);

            if (bills)
            {
                var updated = await client.CancelSubscriptionAsync(subscription.ExternalSubscriptionId!, cancellationToken);
                if (updated is not null)
                {
                    await ApplyPreapprovalAsync(subscription, updated, cancellationToken, initiatedHere: true);
                }

                cancelled.Add(subscription.ExternalSubscriptionId!);
            }

            var now = DateTime.UtcNow;
            subscription.Status = "cancelada";
            subscription.CancelledAtUtc ??= now;
            subscription.AccessRevokedAtUtc = now;
            subscription.CheckoutUrl = null;
            subscription.UpdatedAtUtc = now;

            RecordEvent(
                subscription,
                "admin",
                "revoke_access",
                null,
                bills ? "Access revoked from the admin panel; cancelled at Mercado Pago." : "Access revoked from the admin panel.");

            // One row at a time: once Mercado Pago has cancelled one, a failure on the next
            // must not lose that — it would stay cancelled there and "activa" here.
            await db.SaveChangesAsync(cancellationToken);
        }

        return cancelled;
    }

    // ---------------------------------------------------------------------------
    // Reconciliation
    // ---------------------------------------------------------------------------

    /// <summary>
    /// Re-reads the subscription and its charges straight from Mercado Pago. Webhooks
    /// get lost — a deploy mid-delivery, an expired tunnel in development — and without
    /// a way to catch up, a paying customer would simply stay locked out. This is also
    /// what the checkout return page calls, since the redirect usually beats the
    /// notification.
    /// </summary>
    public async Task<Subscription?> SyncAsync(User user, CancellationToken cancellationToken)
    {
        if (!client.IsConfigured)
        {
            return SubscriptionAccessEvaluator.GetLatestRelevantSubscription(user);
        }

        // Newest attempt first, by when it was opened rather than when it was last
        // touched: a resubscription supersedes whatever came before it, and ordering by
        // UpdatedAtUtc would let a cancelled row that a webhook happened to touch
        // afterwards win over the subscription the customer is actually holding.
        var subscription = user.Subscriptions
            .Where(item => !string.IsNullOrWhiteSpace(item.ExternalSubscriptionId) && !item.IsDevSimulated)
            .OrderByDescending(item => item.CreatedAtUtc)
            .FirstOrDefault();

        // A row opened through the shared plan link starts with no id — Mercado Pago only
        // hands one out once the payer finishes on their own hosted page, and the link
        // carries nothing that points back here. Look it up by payer email, the same
        // signal the webhook handler falls back to in FindSubscriptionAsync. Checkouts
        // opened the normal way never reach this: they already have their id.
        if (subscription is null)
        {
            var pending = user.Subscriptions
                .Where(item => item.Status == "pendiente" && string.IsNullOrWhiteSpace(item.ExternalSubscriptionId))
                .OrderByDescending(item => item.CreatedAtUtc)
                .FirstOrDefault();

            if (pending is not null)
            {
                var candidates = await client.SearchSubscriptionsByPayerEmailAsync(pending.PayerEmail ?? user.Email, cancellationToken);
                var found = candidates
                    .Where(candidate => candidate.Id is not null && candidate.PreapprovalPlanId == pending.ExternalPlanId)
                    .OrderByDescending(candidate => candidate.DateCreated)
                    .FirstOrDefault();

                if (found is not null)
                {
                    pending.ExternalSubscriptionId = found.Id;
                    subscription = pending;
                }
            }
        }

        if (subscription is null)
        {
            return SubscriptionAccessEvaluator.GetLatestRelevantSubscription(user);
        }

        var preapproval = await client.GetSubscriptionAsync(subscription.ExternalSubscriptionId!, cancellationToken);
        if (preapproval is null)
        {
            return subscription;
        }

        var previousStatus = subscription.Status;

        // Saved as it goes, before the next step reads them back: RefreshPendingReasonAsync
        // queries the database, and an invoice that exists only in the change tracker is
        // invisible to that query — which would be exactly the refused charge this sync
        // just learned about, the one thing standing between a dead card and the free week.
        await RecordProviderChargesAsync(subscription, subscription.ExternalSubscriptionId!, cancellationToken);

        // The authorized_payments list carries the subscription's own scheduled charges,
        // but only /v1/payments knows *why* one is unsettled. Reading it for the newest
        // unsettled charge is what turns a bare "pendiente" into "tu banco tiene que
        // confirmar el pago" — one extra call, and only when something is actually stuck.
        await RefreshPendingReasonAsync(subscription, cancellationToken);

        // The preapproval last, folded in on top of what those charges just said. Mercado
        // Pago reports it as "authorized" from the moment the payer picks a card, before
        // knowing whether the card works, so reading it first derives the free week from
        // the authorisation and then never hears the charge that bounced.
        await ApplyPreapprovalAsync(subscription, preapproval, cancellationToken);

        subscription.LastSyncedAtUtc = DateTime.UtcNow;

        if (previousStatus != subscription.Status)
        {
            RecordEvent(subscription, "sync", previousStatus, null, $"{previousStatus} → {subscription.Status}");
        }

        await db.SaveChangesAsync(cancellationToken);
        return subscription;
    }

    /// <summary>
    /// The charges Mercado Pago has on file, or none when it refuses to list them.
    ///
    /// This is an enrichment: the preapproval decides the subscription's state, and these
    /// only fill in the billing history. Letting a refusal here abort the caller cost
    /// months of silence — <c>/authorized_payments/search</c> answered 400 to the page size
    /// we asked for, so every sync and every reconciler pass died on it before reading the
    /// preapproval, and the account screen quietly stopped updating itself. The page size
    /// is fixed now; the swallow stays, because the next thing Mercado Pago refuses must
    /// not cost the status update it was attached to.
    /// </summary>
    private async Task<IReadOnlyList<AuthorizedPayment>> ListChargesAsync(
        string preapprovalId,
        CancellationToken cancellationToken)
    {
        try
        {
            return await client.SearchAuthorizedPaymentsAsync(preapprovalId, cancellationToken);
        }
        catch (MercadoPagoException exception)
        {
            logger.LogWarning(
                exception,
                "Could not list the charges for preapproval {Id}; syncing without them.",
                preapprovalId);

            return [];
        }
    }

    /// <summary>
    /// The payments Mercado Pago has recorded against this subscription, or none when it
    /// refuses to list them. Swallowed for the same reason as
    /// <see cref="ListChargesAsync"/>: this enriches the caller's work and must never be
    /// what kills it.
    ///
    /// Matched by <c>external_reference</c> — the local row's own id, stamped on the
    /// preapproval before the payer was ever redirected, and copied by Mercado Pago onto
    /// every payment the subscription produces.
    /// </summary>
    private async Task<IReadOnlyList<MercadoPagoPayment>> ListPaymentsAsync(
        Subscription subscription,
        CancellationToken cancellationToken)
    {
        try
        {
            return await client.SearchPaymentsAsync(
                subscription.Id.ToString(),
                cancellationToken);
        }
        catch (MercadoPagoException exception)
        {
            logger.LogWarning(
                exception,
                "Could not list the payments for subscription {SubscriptionId}; continuing without them.",
                subscription.Id);

            return [];
        }
    }

    /// <summary>
    /// Writes everything Mercado Pago has on file about this subscription's money into the
    /// billing history: the subscription's own scheduled debits, and the plain payments
    /// behind them.
    ///
    /// Both lists are needed, for two different charges. The scheduled debits are the
    /// monthly ones. The payments are the only place a card refused <em>during</em> the
    /// hosted checkout ever shows up — that attempt never becomes a scheduled debit, so
    /// asking only for those left it invisible: "Historial de pagos" stayed empty on an
    /// account whose card had just been declined four times, and — the expensive half —
    /// the mapping below was left with nothing to weigh against a preapproval that Mercado
    /// Pago reports as <c>authorized</c> whether the card worked or not. That is how a
    /// declined card walked off with the free week.
    ///
    /// Saved in between deliberately: the second pass has to recognise the row the first
    /// pass may have just created, and a query cannot see an entity that is still only in
    /// the change tracker — which would split one charge into two lines of someone's
    /// billing history.
    /// </summary>
    private async Task RecordProviderChargesAsync(
        Subscription subscription,
        string preapprovalId,
        CancellationToken cancellationToken)
    {
        foreach (var charge in await ListChargesAsync(preapprovalId, cancellationToken))
        {
            await UpsertInvoiceAsync(subscription, charge, cancellationToken);
        }

        await db.SaveChangesAsync(cancellationToken);

        foreach (var payment in await ListPaymentsAsync(subscription, cancellationToken))
        {
            await UpsertInvoiceFromPaymentAsync(subscription, payment, cancellationToken);
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Reads <c>status_detail</c> off the newest charge that has not settled, so the
    /// account screen can explain the delay instead of restating it. Failures here are
    /// swallowed: an explanation is a nicety, and losing it must never cost the caller the
    /// status update it came for.
    /// </summary>
    private async Task RefreshPendingReasonAsync(Subscription subscription, CancellationToken cancellationToken)
    {
        var unsettled = await db.SubscriptionInvoices
            .Where(invoice =>
                invoice.SubscriptionId == subscription.Id &&
                (invoice.Status == "pendiente" || invoice.Status == "rechazado" || invoice.Status == "reintentando") &&
                invoice.ExternalTransactionId != null)
            .OrderByDescending(invoice => invoice.UpdatedAtUtc)
            .FirstOrDefaultAsync(cancellationToken);

        if (unsettled is null)
        {
            // A refusal Mercado Pago gave no invoice for is only known from the cancellation
            // that recorded it, and a later sync with nothing unsettled to read must not
            // erase the one thing the screen has to say about that attempt.
            if (subscription.LastPaymentStatusDetail != CheckoutRefusedDetail)
            {
                subscription.LastPaymentStatusDetail = null;
                subscription.LastPaymentStatus = null;
            }

            return;
        }

        try
        {
            var payment = await client.GetPaymentAsync(unsettled.ExternalTransactionId!, cancellationToken);
            if (payment?.StatusDetail is { Length: > 0 } detail)
            {
                unsettled.StatusDetail = detail;
                unsettled.UpdatedAtUtc = DateTime.UtcNow;
                subscription.LastPaymentStatusDetail = detail;
                subscription.LastPaymentStatus = payment.Status;
            }
        }
        catch (MercadoPagoException exception)
        {
            logger.LogDebug(exception, "Could not read the payment behind invoice {InvoiceId}.", unsettled.Id);
        }
    }

    /// <summary>
    /// Re-reads every subscription Mercado Pago may have moved without us hearing about
    /// it, and hands back how many actually changed.
    ///
    /// This is the safety net under the webhook, not a substitute for it. A notification
    /// can be lost for reasons that leave no trace on our side — the topic was never
    /// enabled in the panel, the secret was rotated, a deploy ate the delivery, the retry
    /// budget ran out while the host was down — and every one of those ends with a paying
    /// customer locked out of what they bought. Polling a handful of rows on a timer is a
    /// cheap price for that never being a support ticket.
    /// </summary>
    public async Task<int> ReconcileAsync(int batchSize, CancellationToken cancellationToken)
    {
        if (!client.IsConfigured)
        {
            return 0;
        }

        var now = DateTime.UtcNow;
        var checkoutFloor = now.AddHours(-_options.PendingCheckoutHours);
        var inProgressFloor = now.AddHours(-_options.PendingPaymentInProgressHours);

        // A "pendiente" row is either of two very different things, and they need two
        // different clocks. Most are an abandoned checkout — nobody finished, nothing is
        // coming, stop polling after PendingCheckoutHours. But once a charge is sitting in
        // Mercado Pago's own `in_process` (a real "pendiente" invoice, not one we invented),
        // the payer did act and Mercado Pago is still deciding — that gets the longer
        // PendingPaymentInProgressHours instead of being cut off at the same 48 hours as a
        // checkout nobody touched.
        var candidates = await db.Subscriptions
            .Where(item =>
                !item.IsDevSimulated &&
                item.ExternalSubscriptionId != null &&
                (
                    (item.Status == "pendiente" &&
                     (item.CreatedAtUtc >= checkoutFloor ||
                      (item.CreatedAtUtc >= inProgressFloor &&
                       db.SubscriptionInvoices.Any(invoice =>
                           invoice.SubscriptionId == item.Id && invoice.Status == "pendiente")))) ||
                    // A retry may have gone through since the rejection.
                    item.Status == "pago_fallido" ||
                    // The renewal was due and we were never told how it went.
                    ((item.Status == "activa" || item.Status == "trial") &&
                     item.NextBillingAtUtc != null &&
                     item.NextBillingAtUtc < now)
                ))
            .OrderBy(item => item.LastSyncedAtUtc ?? item.CreatedAtUtc)
            .Take(batchSize)
            .ToListAsync(cancellationToken);

        var changed = 0;

        foreach (var subscription in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var preapproval = await client.GetSubscriptionAsync(subscription.ExternalSubscriptionId!, cancellationToken);
                if (preapproval is null)
                {
                    subscription.LastSyncedAtUtc = now;
                    continue;
                }

                var previousStatus = subscription.Status;

                // Charges first, preapproval last — the same order as SyncAsync, for the
                // same reason: "authorized" arrives the moment the payer picks a card and
                // says nothing about whether that card paid.
                await RecordProviderChargesAsync(subscription, subscription.ExternalSubscriptionId!, cancellationToken);
                await RefreshPendingReasonAsync(subscription, cancellationToken);
                await ApplyPreapprovalAsync(subscription, preapproval, cancellationToken);

                subscription.LastSyncedAtUtc = DateTime.UtcNow;

                if (previousStatus != subscription.Status)
                {
                    RecordEvent(subscription, "reconcile", previousStatus, null, $"{previousStatus} → {subscription.Status}");
                    changed++;

                    logger.LogInformation(
                        "Reconciler moved subscription {SubscriptionId} {Previous} → {Current}; the notification for it never arrived.",
                        subscription.Id,
                        previousStatus,
                        subscription.Status);
                }
            }
            catch (MercadoPagoException exception)
            {
                // One unreachable subscription must not stop the rest of the batch.
                logger.LogWarning(exception, "Could not reconcile subscription {SubscriptionId}.", subscription.Id);
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        return changed;
    }

    // ---------------------------------------------------------------------------
    // Webhooks
    // ---------------------------------------------------------------------------

    /// <summary>
    /// Applies one verified notification. The body is treated as a doorbell, not as
    /// data: it says which resource changed, and the resource is then fetched over an
    /// authenticated connection. That way a forged payload — should one ever get past
    /// the signature check — still cannot invent a payment.
    /// </summary>
    public async Task HandleNotificationAsync(
        string topic,
        string? action,
        string dataId,
        string rawBody,
        CancellationToken cancellationToken)
    {
        switch (topic)
        {
            case "subscription_preapproval":
            case "preapproval":
                await HandlePreapprovalNotificationAsync(topic, action, dataId, rawBody, cancellationToken);
                break;

            case "subscription_authorized_payment":
            case "authorized_payment":
                await HandleAuthorizedPaymentNotificationAsync(topic, action, dataId, rawBody, cancellationToken);
                break;

            case "payment":
                await HandlePaymentNotificationAsync(topic, action, dataId, rawBody, cancellationToken);
                break;

            default:
                // subscription_preapproval_plan / point_integration_wh and anything
                // Mercado Pago adds later. Logged and acknowledged: a 2xx stops the retry
                // storm for events this product has no use for.
                logger.LogInformation("Ignoring Mercado Pago notification of topic {Topic}.", topic);
                break;
        }
    }

    /// <summary>
    /// Applies a plain <c>payment</c> notification.
    ///
    /// Mercado Pago's own documentation tells you to enable this topic alongside the two
    /// subscription ones, and it earns its place: for a first charge it is regularly the
    /// only notification that arrives, and it is the sole carrier of <c>status_detail</c>.
    /// Dropping it — which is what happened before — is how an account that has genuinely
    /// paid keeps reading "pendiente".
    ///
    /// Payments that belong to no subscription of ours (a one-off collected by the same
    /// account) are acknowledged and ignored rather than treated as an error.
    /// </summary>
    private async Task HandlePaymentNotificationAsync(
        string topic,
        string? action,
        string dataId,
        string rawBody,
        CancellationToken cancellationToken)
    {
        var payment = await client.GetPaymentAsync(dataId, cancellationToken);
        if (payment is null)
        {
            logger.LogWarning("Mercado Pago notified payment {Id} but it could not be read back.", dataId);
            return;
        }

        var subscription = await FindSubscriptionForPaymentAsync(payment, cancellationToken);
        if (subscription is null)
        {
            logger.LogInformation("Payment {Id} does not belong to any subscription; ignoring.", dataId);
            return;
        }

        var eventId = BuildEventId(topic, dataId, payment.DateLastUpdated);
        if (await IsAlreadyProcessedAsync(eventId, cancellationToken))
        {
            return;
        }

        var previousStatus = subscription.Status;

        // This charge's own outcome lands on the row first, because everything below
        // reads it: the preapproval mapping refuses to derive the free week while a charge
        // of ours is refused or still undecided, and it can only know that if the reason
        // is already there. It has to come from the payment — Mercado Pago goes on
        // reporting the preapproval as "authorized" throughout.
        //
        // The approval date belongs to the same handover. A payment Mercado Pago sat on for
        // two days and then accredited arrives here as the proof that the card worked, and
        // if the mapping runs before that lands it still reads "nothing has been collected"
        // — clearing the free week and the next debit date off a subscription that had just
        // been paid for.
        if (payment.Status is "approved")
        {
            subscription.LastPaymentStatusDetail = null;
            subscription.LastPaymentStatus = null;
            subscription.LastPaymentAtUtc = payment.DateApproved ?? payment.DateLastUpdated ?? DateTime.UtcNow;
        }
        else
        {
            subscription.LastPaymentStatusDetail = payment.StatusDetail;
            subscription.LastPaymentStatus = payment.Status;
        }

        // Then the preapproval, the authority on trial-vs-active and on when the next
        // debit lands — and then the payment's own status on top, because a charge is the
        // strongest available signal about the subscription's health and it arrives before
        // the preapproval's status catches up. Reversed, a rejection would be wiped by a
        // preapproval that still reads "authorized" (which it does, for days, while
        // Mercado Pago retries) and the grace window would never start.
        if (!string.IsNullOrWhiteSpace(subscription.ExternalSubscriptionId))
        {
            try
            {
                if (await client.GetSubscriptionAsync(subscription.ExternalSubscriptionId, cancellationToken) is { } preapproval)
                {
                    await ApplyPreapprovalAsync(subscription, preapproval, cancellationToken);
                }
            }
            catch (MercadoPagoException exception)
            {
                logger.LogWarning(exception, "Could not re-read preapproval {Id} after payment {PaymentId}.", subscription.ExternalSubscriptionId, dataId);
            }
        }

        if (BuildPaymentMethodLabel(payment.PaymentMethodId, payment.Card?.LastFourDigits) is { } label)
        {
            subscription.PaymentMethodLabel = label;
        }

        // The charge belongs in the billing history whichever topic announced it. Without
        // this, a first payment that only ever arrives as `payment` — which is the common
        // case — would flip the account to "activa" while "Historial de pagos" stayed
        // empty, and the one screen someone opens to check they were charged correctly
        // would be missing the charge.
        await UpsertInvoiceFromPaymentAsync(subscription, payment, cancellationToken);

        if (payment.Status is "approved")
        {
            subscription.GraceEndsAtUtc = null;
            subscription.CheckoutUrl = null;

            // Only forward, and only out of the states this payment actually disproves.
            // A subscription the preapproval says is still in its free week stays there —
            // the trial's own $0 invoice is an approved payment too.
            if (subscription.Status is "pendiente" or "pago_fallido")
            {
                subscription.Status = "activa";
                subscription.SubscriptionStartsAtUtc ??= subscription.LastPaymentAtUtc;
            }
        }
        else if (MapPaymentStatus(payment.Status) is "rechazado" && subscription.Status is "activa" or "trial")
        {
            // The grace window is there so a customer who has been paying does not see an
            // outage while Mercado Pago retries a card that stopped working. A
            // subscription that never collected anything has nothing to protect: its
            // first charge being refused means it never started, and handing it days of
            // Pro on the way out is the free account nobody paid for.
            if (subscription.LastPaymentAtUtc is null)
            {
                subscription.Status = "pendiente";
                subscription.TrialEndsAtUtc = null;
            }
            else
            {
                subscription.Status = "pago_fallido";
                // Started on the first failure only, so Mercado Pago's own retries cannot
                // keep extending the window indefinitely.
                subscription.GraceEndsAtUtc ??= DateTime.UtcNow.AddDays(_options.FailedPaymentGraceDays);
            }
        }

        subscription.UpdatedAtUtc = DateTime.UtcNow;

        RecordEvent(
            subscription,
            topic,
            action,
            eventId,
            $"{payment.Status}/{payment.StatusDetail} · {previousStatus} → {subscription.Status}",
            rawBody);

        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Which subscription a bare payment belongs to. Three signals, strongest first:
    /// the preapproval id Mercado Pago attaches in metadata, our own
    /// <c>external_reference</c> (present on everything the direct-preapproval checkout
    /// creates), and finally the payer's email.
    /// </summary>
    private async Task<Subscription?> FindSubscriptionForPaymentAsync(
        MercadoPagoPayment payment,
        CancellationToken cancellationToken)
    {
        if (payment.PreapprovalId is { Length: > 0 } preapprovalId)
        {
            var byPreapproval = await db.Subscriptions
                .FirstOrDefaultAsync(item => item.ExternalSubscriptionId == preapprovalId, cancellationToken);

            if (byPreapproval is not null)
            {
                return byPreapproval;
            }
        }

        if (Guid.TryParse(payment.ExternalReference, out var localId))
        {
            var byReference = await db.Subscriptions.FirstOrDefaultAsync(item => item.Id == localId, cancellationToken);
            if (byReference is not null)
            {
                return byReference;
            }
        }

        if (payment.Payer?.Email is not { Length: > 0 } email)
        {
            return null;
        }

        var normalized = email.Trim().ToLowerInvariant();

        return await db.Subscriptions
            .Where(item => item.User!.Email == normalized && item.PaymentProvider == "mercadopago")
            .OrderByDescending(item => item.CreatedAtUtc)
            .FirstOrDefaultAsync(cancellationToken);
    }

    private async Task HandlePreapprovalNotificationAsync(
        string topic,
        string? action,
        string dataId,
        string rawBody,
        CancellationToken cancellationToken)
    {
        var preapproval = await client.GetSubscriptionAsync(dataId, cancellationToken);
        if (preapproval is null)
        {
            logger.LogWarning("Mercado Pago notified preapproval {Id} but it could not be read back.", dataId);
            return;
        }

        var subscription = await FindSubscriptionAsync(dataId, preapproval.ExternalReference, preapproval.PayerEmail, cancellationToken);
        if (subscription is null)
        {
            logger.LogWarning("No local subscription matches preapproval {Id}.", dataId);
            await RecordOrphanEventAsync(topic, action, dataId, rawBody, cancellationToken);
            return;
        }

        // The resource's own last-modified stamp is part of the key: a genuine repeat
        // delivery collapses, while a real later change still gets applied.
        var eventId = BuildEventId(topic, dataId, preapproval.LastModified);
        if (await IsAlreadyProcessedAsync(eventId, cancellationToken))
        {
            return;
        }

        var previousStatus = subscription.Status;

        // Charges first, same as SyncAsync and ReconcileAsync, and for the same reason:
        // this topic fires the moment the payer picks a card, which proves nothing about
        // whether it worked. Without this call, a preapproval-only notification was the
        // one path with no way to learn a charge had bounced — it had to arrive already
        // knowing, from a `payment` notification or an earlier sync that had reached the
        // same conclusion first. When neither had happened yet — the ordinary order these
        // two notifications arrive in, not an edge case — this granted the free week to a
        // card that had already been declined.
        await RecordProviderChargesAsync(subscription, subscription.ExternalSubscriptionId ?? dataId, cancellationToken);
        await RefreshPendingReasonAsync(subscription, cancellationToken);
        await ApplyPreapprovalAsync(subscription, preapproval, cancellationToken);

        RecordEvent(subscription, topic, action, eventId, $"{previousStatus} → {subscription.Status}", rawBody);
        await db.SaveChangesAsync(cancellationToken);

        logger.LogInformation(
            "Subscription {SubscriptionId} moved {Previous} → {Current} from a {Topic} notification.",
            subscription.Id,
            previousStatus,
            subscription.Status,
            topic);
    }

    private async Task HandleAuthorizedPaymentNotificationAsync(
        string topic,
        string? action,
        string dataId,
        string rawBody,
        CancellationToken cancellationToken)
    {
        var payment = await client.GetAuthorizedPaymentAsync(dataId, cancellationToken);
        if (payment?.PreapprovalId is null)
        {
            logger.LogWarning("Mercado Pago notified authorized_payment {Id} but it could not be read back.", dataId);
            return;
        }

        var subscription = await FindSubscriptionAsync(payment.PreapprovalId, null, null, cancellationToken);
        if (subscription is null)
        {
            logger.LogWarning("No local subscription matches preapproval {Id} from authorized_payment {PaymentId}.", payment.PreapprovalId, dataId);
            await RecordOrphanEventAsync(topic, action, dataId, rawBody, cancellationToken);
            return;
        }

        var eventId = BuildEventId(topic, dataId, payment.LastModified);
        if (await IsAlreadyProcessedAsync(eventId, cancellationToken))
        {
            return;
        }

        var previousStatus = subscription.Status;
        var invoice = await UpsertInvoiceAsync(subscription, payment, cancellationToken);
        // Match the plain payment topic: an approved charge clears any previous refusal,
        // including provider aliases such as processed/accredited and stale details.
        if (invoice.Status == "aprobado")
        {
            subscription.LastPaymentStatus = null;
            subscription.LastPaymentStatusDetail = null;
        }
        else
        {
            subscription.LastPaymentStatus = payment.Payment?.Status ?? payment.Status;
            subscription.LastPaymentStatusDetail = invoice.StatusDetail;
        }

        // A cancelled subscription stays cancelled whatever a charge says. Mercado Pago
        // redelivers notifications long after the fact — one for a charge approved an hour
        // earlier arrived after the subscription had been cancelled and its Pro taken away,
        // and flipped it straight back to "activa". The charge itself is still recorded:
        // the period it paid for is kept by the cancelled-state rules.
        var settled = subscription.Status is "cancelada" || subscription.AccessRevokedAtUtc is not null;

        // A charge is the strongest available signal about the subscription's health, and
        // it arrives before the preapproval's own status catches up.
        switch (invoice.Status)
        {
            case "aprobado" when settled:
                subscription.LastPaymentAtUtc = invoice.PaidAtUtc ?? DateTime.UtcNow;
                break;

            case "rechazado" when settled:
                break;

            case "aprobado":
                subscription.Status = "activa";
                subscription.GraceEndsAtUtc = null;
                subscription.LastPaymentAtUtc = invoice.PaidAtUtc ?? DateTime.UtcNow;
                if (invoice.PeriodEndUtc is { } periodEnd)
                {
                    subscription.NextBillingAtUtc = periodEnd;
                }
                subscription.SubscriptionStartsAtUtc ??= invoice.PeriodStartUtc ?? DateTime.UtcNow;
                break;

            // A refused charge on a subscription that never collected anything means it
            // never started: there is no paid period for a grace window to protect, and
            // granting one is free Pro. Same split as HandlePaymentNotificationAsync.
            case "rechazado" when subscription.LastPaymentAtUtc is null:
                subscription.Status = "pendiente";
                subscription.TrialEndsAtUtc = null;
                break;

            case "rechazado":
                subscription.Status = "pago_fallido";
                // Started on the first failure only, so Mercado Pago's own retries
                // cannot keep extending the window indefinitely.
                subscription.GraceEndsAtUtc ??= DateTime.UtcNow.AddDays(_options.FailedPaymentGraceDays);
                break;
        }

        subscription.UpdatedAtUtc = DateTime.UtcNow;

        RecordEvent(subscription, topic, action, eventId, $"{invoice.Status} · {previousStatus} → {subscription.Status}", rawBody);
        await db.SaveChangesAsync(cancellationToken);
    }

    // ---------------------------------------------------------------------------
    // Mapping
    // ---------------------------------------------------------------------------

    /// <summary>Folds a Mercado Pago preapproval into the local row.</summary>
    /// <param name="initiatedHere">
    /// True when this app is the one that just changed the preapproval (cancelling,
    /// resuming, revoking) and is folding Mercado Pago's answer back in. A cancellation
    /// read that way is ours, never a refusal; see <see cref="RecordCheckoutRefusedAsync"/>.
    /// </param>
    private async Task ApplyPreapprovalAsync(
        Subscription subscription,
        Preapproval preapproval,
        CancellationToken cancellationToken,
        bool initiatedHere = false)
    {
        var nothingCollected = await NothingWasEverCollectedAsync(subscription, cancellationToken);
        var wasPendingAttempt = subscription.Status == "pendiente";

        // Read before the status is rewritten below. A charge that did not go through — one
        // Mercado Pago refused, or one it is still deciding on — is what outweighs an
        // "authorized" preapproval for the free week; see ResolveAuthorizedStatus. The
        // refused invoice counts on its own: the reason is not always on the row by the
        // time the preapproval's notification arrives, and the screen lists that invoice.
        var chargeRefused =
            SubscriptionAccessEvaluator.DescribeLastPayment(subscription) is not null ||
            (nothingCollected && await HasRefusedChargeAsync(subscription, cancellationToken));

        subscription.ExternalSubscriptionId ??= preapproval.Id;
        subscription.ExternalPlanId ??= preapproval.PreapprovalPlanId;
        subscription.ExternalPayerId = preapproval.PayerId?.ToString(CultureInfo.InvariantCulture) ?? subscription.ExternalPayerId;
        subscription.PaymentProvider = "mercadopago";
        subscription.ProviderStatus = preapproval.Status ?? subscription.ProviderStatus;
        subscription.UpdatedAtUtc = DateTime.UtcNow;
        subscription.LastSyncedAtUtc = DateTime.UtcNow;

        if (preapproval.AutoRecurring is { } recurring)
        {
            subscription.Amount = recurring.TransactionAmount ?? subscription.Amount;
            subscription.CurrencyId = recurring.CurrencyId ?? subscription.CurrencyId;
        }

        if (!string.IsNullOrWhiteSpace(preapproval.PaymentMethodId))
        {
            subscription.PaymentMethodLabel = preapproval.PaymentMethodId;
        }

        // From the approved charges on file, not from `summarized.last_charged_date`: Mercado
        // Pago stamps that date on a charge it refused just the same, and read as "último
        // pago" it turned a declined card into a paying customer — the row said money had
        // been collected, so every check built on that handed out Pro.
        if (await LastApprovedChargeAtAsync(subscription, cancellationToken) is { } lastApproved &&
            (subscription.LastPaymentAtUtc is null || lastApproved > subscription.LastPaymentAtUtc))
        {
            subscription.LastPaymentAtUtc = lastApproved;
        }

        subscription.Status = preapproval.Status switch
        {
            "pending" => "pendiente",
            "authorized" => ResolveAuthorizedStatus(subscription, preapproval, nothingCollected, chargeRefused),
            "paused" => "pausada",
            "cancelled" or "canceled" => "cancelada",
            _ => subscription.Status,
        };

        if (subscription.Status == "cancelada")
        {
            subscription.CancelledAtUtc ??= DateTime.UtcNow;
        }

        // Mercado Pago cancelling an attempt on its own, right after the checkout, is how a
        // refused card ends when there is a free week: the payment that validates the card is
        // no subscription charge, so nothing about it — no invoice, no status_detail — ever
        // reaches us, and the screen showed nothing at all, as if the payer had never tried.
        // A checkout nobody finished stays "pending" there for days instead, so a
        // cancellation we did not ask for, of an attempt that never ran, while a checkout
        // would still be alive, is read as the refusal it is.
        if (!initiatedHere &&
            wasPendingAttempt &&
            subscription.Status == "cancelada" &&
            nothingCollected &&
            !TrialStarted(subscription, chargeRefused) &&
            subscription.CreatedAtUtc >= DateTime.UtcNow.AddHours(-_options.PendingCheckoutHours))
        {
            await RecordCheckoutRefusedAsync(subscription, cancellationToken);
        }

        if (subscription.Status == "pausada")
        {
            subscription.PausedAtUtc ??= DateTime.UtcNow;
        }
        else
        {
            subscription.PausedAtUtc = null;
        }

        // The checkout link only has a job while the payer still has to use it, and that
        // window is Mercado Pago's to close, not ours: an init_point stops working the
        // moment the preapproval leaves "pending", whatever the local row says. Reading our
        // own status here instead was survivable only while an authorised preapproval
        // always moved the row off "pendiente" — now that a declined card correctly leaves
        // it there, the same test would keep offering "Terminá el pago" on a link that
        // cannot be paid, and FindResumableCheckout would send every retry back to it
        // instead of opening a checkout that works.
        if (preapproval.Status != "pending")
        {
            subscription.CheckoutUrl = null;
        }

        if (preapproval.NextPaymentDate is { } next)
        {
            subscription.NextBillingAtUtc = next;
        }

        // Nothing collected and the last charge did not settle, so the dates Mercado Pago
        // is projecting belong to a subscription that never started. Left standing they
        // grant access on their own — a trial end through the "trial" and "cancelada"
        // rules, a billing date through "activa" and "pausada", a start date through the
        // plan card — which is the free account a refused card used to walk away with,
        // and it outlived even cancelling. They come back by themselves as soon as a
        // charge is approved.
        //
        // A free week that genuinely started is the exception: nothing is collected during
        // one by design, and stripping its dates is what made every trial read "pago sin
        // terminar" — and, once cancelled, end on the spot instead of on the day promised.
        if (nothingCollected && !TrialStarted(subscription, chargeRefused))
        {
            subscription.TrialEndsAtUtc = null;
            subscription.NextBillingAtUtc = null;
            subscription.SubscriptionStartsAtUtc = null;
        }
        else
        {
            subscription.SubscriptionStartsAtUtc ??= preapproval.AutoRecurring?.StartDate ?? preapproval.DateCreated;
        }
    }

    /// <summary>
    /// Whether this subscription has ever actually collected money — the one question that
    /// separates a customer from a card that was declined. Mercado Pago will not answer it:
    /// it holds the preapproval on "authorized" from the moment the payer picks a card,
    /// long before knowing whether that card works, and it never moves off it when the
    /// charge is refused.
    ///
    /// <b>An approved charge is required, and nothing else will do.</b> The previous
    /// version asked the opposite question — it looked for a charge that had failed, and
    /// read "no failure on file" as proof that one had succeeded. Which meant that the case
    /// where we knew <em>nothing at all</em>, because the checkout's own declined payment
    /// is not a scheduled debit and so appeared in none of the lists we read, came out as
    /// "the money moved". That is the whole bug: every declined card landed here with an
    /// empty billing history and was handed the free week on the strength of it. Absence of
    /// evidence is not evidence, least of all about money, and the two ways to be wrong are
    /// not symmetrical — a payer who really did pay and is briefly left on "pendiente" is
    /// one sync away from being right, while Pro given to a card that never paid is revenue
    /// gone and nobody finds out.
    ///
    /// Read from the invoices, the same rows "Historial de pagos" lists, so the screen and
    /// this decision can never disagree about the same money — plus
    /// <see cref="Models.Subscription.LastPaymentAtUtc"/> for the approval that the
    /// notification in flight has already applied but whose invoice is written a few lines
    /// later.
    /// </summary>
    private async Task<bool> NothingWasEverCollectedAsync(
        Subscription subscription,
        CancellationToken cancellationToken)
    {
        if (subscription.LastPaymentAtUtc is not null)
        {
            return false;
        }

        return !await db.SubscriptionInvoices
            .AnyAsync(
                invoice => invoice.SubscriptionId == subscription.Id && invoice.Status == "aprobado",
                cancellationToken);
    }

    /// <summary>
    /// An authorised subscription is inside its free week, genuinely paying, or — without
    /// a free week — waiting on its first charge. Mercado Pago does not expose a
    /// "trialing" status, so it is derived: a plan with a free trial that has not been
    /// charged yet is still in the trial, and the first real debit date is exactly when
    /// it ends.
    /// </summary>
    private static string ResolveAuthorizedStatus(
        Subscription subscription,
        Preapproval preapproval,
        bool nothingCollected,
        bool chargeRefused)
    {
        var hasFreeTrial = preapproval.AutoRecurring?.FreeTrial is not null;
        var chargedCount = preapproval.Summarized?.ChargedQuantity ?? 0;
        var firstChargeAt = preapproval.NextPaymentDate;

        // A free week has nothing to collect: Mercado Pago validates the card during the
        // checkout and schedules the first debit for the day the week ends, so
        // "authorized" with the trial still ahead is the only signal there will be for
        // seven days. Waiting for an approved charge instead — what this used to do — made
        // every real trial read "pago sin terminar, no se te cobró nada", with a "Comprar"
        // underneath that opened a second subscription on top of the first. What keeps a
        // dead card out is a refusal on file: a card Mercado Pago declined does not get
        // the week, whatever the preapproval says.
        if (hasFreeTrial && chargedCount == 0 && firstChargeAt is { } trialEnd && trialEnd > DateTime.UtcNow)
        {
            if (chargeRefused)
            {
                return "pendiente";
            }

            subscription.TrialWasApplied = true;
            subscription.TrialStartsAtUtc ??= preapproval.DateCreated ?? DateTime.UtcNow;
            subscription.TrialEndsAtUtc = trialEnd;
            return "trial";
        }

        // No free week: Mercado Pago authorises the preapproval as soon as the payer picks
        // a card and runs the first debit right after, so until that debit is approved
        // this is money on its way, not a customer — and if the card bounces, Mercado Pago
        // cancels the preapproval. The row stays "pendiente" in the meantime, and
        // HasPaymentInFlight reads it as "procesando" from ProviderStatus, which is what
        // keeps the screen from offering to pay a second time.
        if (nothingCollected)
        {
            return "pendiente";
        }

        subscription.GraceEndsAtUtc = null;
        return "activa";
    }

    /// <summary>
    /// Whether this subscription's free week actually began: the preapproval was
    /// authorised with the trial ahead of it and no charge of it was refused. Nothing is
    /// collected during one, so "nothing was ever collected" alone cannot tell it apart
    /// from a checkout that never went anywhere.
    /// </summary>
    private static bool TrialStarted(Subscription subscription, bool chargeRefused) =>
        !chargeRefused &&
        subscription.TrialWasApplied &&
        subscription.TrialEndsAtUtc is not null &&
        subscription.Status is "trial" or "cancelada" or "pausada";

    /// <summary>
    /// The <c>status_detail</c> this app records when Mercado Pago refused a checkout without
    /// saying why — see the cancellation rule in <see cref="ApplyPreapprovalAsync"/>. Ours,
    /// not one of Mercado Pago's codes: the screen words it as "no aceptó la tarjeta".
    /// </summary>
    internal const string CheckoutRefusedDetail = "checkout_refused";

    /// <summary>
    /// Marks an attempt Mercado Pago refused, and hands back the free week it had claimed.
    /// The real reason wins when one was read — a refused first debit without a free week
    /// brings its own. The week goes back because it was claimed when the checkout opened
    /// and a card that bounced got not a single day of it: left claimed, the next screen
    /// greeted someone whose only problem was a declined card with "La semana gratis ya fue
    /// usada". It cannot be farmed: a refused card yields no Pro, however often it is tried.
    /// </summary>
    private async Task RecordCheckoutRefusedAsync(Subscription subscription, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(subscription.LastPaymentStatusDetail))
        {
            subscription.LastPaymentStatus = "rejected";
            subscription.LastPaymentStatusDetail = CheckoutRefusedDetail;
        }

        if (subscription.TrialWasApplied &&
            await db.Users.FirstOrDefaultAsync(item => item.Id == subscription.UserId, cancellationToken) is { } user)
        {
            await trialEligibility.ReleaseAsync(user, subscription, cancellationToken);
        }
    }

    private Task<bool> HasRefusedChargeAsync(Subscription subscription, CancellationToken cancellationToken) =>
        db.SubscriptionInvoices.AnyAsync(
            invoice => invoice.SubscriptionId == subscription.Id && invoice.Status == "rechazado",
            cancellationToken);

    /// <summary>
    /// When the newest approved charge of this subscription settled, if any. Only charges
    /// that moved money: the $0 that validates the card for a free week proves the card
    /// works, not that anything was paid, and counted as "último pago" it would make a
    /// cancellation during the week stop promising that nothing will be charged.
    /// </summary>
    private async Task<DateTime?> LastApprovedChargeAtAsync(Subscription subscription, CancellationToken cancellationToken) =>
        await db.SubscriptionInvoices
            .Where(invoice => invoice.SubscriptionId == subscription.Id && invoice.Status == "aprobado" && invoice.Amount > 0)
            .OrderByDescending(invoice => invoice.PaidAtUtc ?? invoice.CreatedAtUtc)
            .Select(invoice => (DateTime?)(invoice.PaidAtUtc ?? invoice.CreatedAtUtc))
            .FirstOrDefaultAsync(cancellationToken);

    private async Task<SubscriptionInvoice> UpsertInvoiceAsync(
        Subscription subscription,
        AuthorizedPayment payment,
        CancellationToken cancellationToken)
    {
        var externalId = payment.Id?.ToString(CultureInfo.InvariantCulture) ?? Guid.NewGuid().ToString();
        var transactionId = payment.Payment?.Id?.ToString(CultureInfo.InvariantCulture);

        var invoice = await db.SubscriptionInvoices
            .FirstOrDefaultAsync(item => item.ExternalPaymentId == externalId, cancellationToken);

        // The same charge can reach us twice under two different ids: the `payment` topic
        // knows only the payment, the `subscription_authorized_payment` topic knows the
        // scheduled debit that wraps it. Whichever arrived first already made a row, and
        // the underlying payment id is what proves they are the same money — so that row
        // is adopted and re-keyed rather than duplicated into a second line on someone's
        // billing history.
        if (invoice is null && transactionId is not null)
        {
            invoice = await db.SubscriptionInvoices
                .FirstOrDefaultAsync(item => item.ExternalTransactionId == transactionId, cancellationToken);

            if (invoice is not null)
            {
                invoice.ExternalPaymentId = externalId;
            }
        }

        if (invoice is null)
        {
            invoice = new SubscriptionInvoice
            {
                SubscriptionId = subscription.Id,
                UserId = subscription.UserId,
                ExternalPaymentId = externalId,
            };

            db.SubscriptionInvoices.Add(invoice);
        }

        invoice.Amount = payment.TransactionAmount ?? subscription.Amount;
        invoice.CurrencyId = payment.CurrencyId ?? subscription.CurrencyId;
        invoice.RawStatus = payment.Payment?.Status ?? payment.Status;
        invoice.Status = MapInvoiceStatus(payment);
        invoice.StatusDetail = payment.Payment?.StatusDetail ?? invoice.StatusDetail;
        invoice.ExternalTransactionId = payment.Payment?.Id?.ToString(CultureInfo.InvariantCulture);
        invoice.PeriodStartUtc = payment.Period?.StartDate;
        invoice.PeriodEndUtc = payment.Period?.EndDate;
        invoice.DebitScheduledAtUtc = payment.DebitDate;
        invoice.AttemptNumber = payment.RetryAttempt ?? invoice.AttemptNumber;
        invoice.PaidAtUtc = invoice.Status == "aprobado" ? payment.LastModified ?? payment.DateCreated : null;
        invoice.PaymentMethodLabel = BuildPaymentMethodLabel(payment) ?? invoice.PaymentMethodLabel;
        invoice.UpdatedAtUtc = DateTime.UtcNow;

        if (invoice.PaymentMethodLabel is not null)
        {
            subscription.PaymentMethodLabel = invoice.PaymentMethodLabel;
        }

        return invoice;
    }

    /// <summary>
    /// Records a charge announced by the plain <c>payment</c> topic. Deliberately keyed on
    /// the payment id under <see cref="SubscriptionInvoice.ExternalTransactionId"/> as well
    /// as <c>ExternalPaymentId</c>, so that when the matching
    /// <c>subscription_authorized_payment</c> shows up later — with its own, different id —
    /// <see cref="UpsertInvoiceAsync"/> recognises this row as the same money and re-keys
    /// it instead of adding a second line.
    /// </summary>
    private async Task<SubscriptionInvoice> UpsertInvoiceFromPaymentAsync(
        Subscription subscription,
        MercadoPagoPayment payment,
        CancellationToken cancellationToken)
    {
        var paymentId = payment.Id?.ToString(CultureInfo.InvariantCulture) ?? Guid.NewGuid().ToString();

        var invoice =
            await db.SubscriptionInvoices.FirstOrDefaultAsync(
                item => item.ExternalTransactionId == paymentId, cancellationToken) ??
            await db.SubscriptionInvoices.FirstOrDefaultAsync(
                item => item.ExternalPaymentId == paymentId, cancellationToken);

        if (invoice is null)
        {
            invoice = new SubscriptionInvoice
            {
                SubscriptionId = subscription.Id,
                UserId = subscription.UserId,
                ExternalPaymentId = paymentId,
            };

            db.SubscriptionInvoices.Add(invoice);
        }

        invoice.ExternalTransactionId = paymentId;
        invoice.Amount = payment.TransactionAmount ?? subscription.Amount;
        invoice.CurrencyId = payment.CurrencyId ?? subscription.CurrencyId;
        invoice.RawStatus = payment.Status;
        invoice.Status = MapPaymentStatus(payment.Status);
        invoice.StatusDetail = payment.StatusDetail ?? invoice.StatusDetail;
        invoice.PaidAtUtc = invoice.Status == "aprobado" ? payment.DateApproved ?? payment.DateLastUpdated : null;
        invoice.PaymentMethodLabel =
            BuildPaymentMethodLabel(payment.PaymentMethodId, payment.Card?.LastFourDigits) ?? invoice.PaymentMethodLabel;
        invoice.UpdatedAtUtc = DateTime.UtcNow;

        return invoice;
    }

    /// <summary>
    /// Maps a payment's own status. <c>in_process</c> and <c>authorized</c> are pending,
    /// not failures: the first is Mercado Pago still deciding (the state behind
    /// <c>pending_contingency</c>), the second is money held but not yet captured.
    /// </summary>
    private static string MapPaymentStatus(string? status) =>
        status?.ToLowerInvariant() switch
        {
            "approved" => "aprobado",
            "rejected" or "cancelled" or "canceled" => "rechazado",
            "refunded" or "charged_back" => "devuelto",
            _ => "pendiente",
        };

    private static string MapInvoiceStatus(AuthorizedPayment payment) =>
        (payment.Payment?.Status ?? payment.Status)?.ToLowerInvariant() switch
        {
            "approved" or "accredited" or "processed" => "aprobado",
            "rejected" or "cancelled" or "canceled" => "rechazado",
            "refunded" or "charged_back" => "devuelto",
            "recycling" or "retrying" => "reintentando",
            // `in_process` is Mercado Pago's "we are still deciding" — the state behind
            // pending_contingency and pending_review_manual, and the one most likely to be
            // what a customer is staring at. It is pending, not a failure.
            _ => "pendiente",
        };

    private static string? BuildPaymentMethodLabel(AuthorizedPayment payment) =>
        BuildPaymentMethodLabel(payment.Payment?.PaymentMethodId, payment.Payment?.LastFourDigits);

    private static string? BuildPaymentMethodLabel(string? method, string? lastFour)
    {
        if (string.IsNullOrWhiteSpace(method))
        {
            return null;
        }

        // Mercado Pago sometimes sends the digits already masked ("***4"), which read as
        // "···· ***4" on screen. Four real digits or none.
        var digits = lastFour is null ? string.Empty : new string(lastFour.Where(char.IsAsciiDigit).ToArray());
        return digits.Length == 4 ? $"{method} ···· {digits}" : method;
    }

    // ---------------------------------------------------------------------------
    // Plumbing
    // ---------------------------------------------------------------------------

    private async Task<Subscription?> FindSubscriptionAsync(
        string externalSubscriptionId,
        string? externalReference,
        string? payerEmail,
        CancellationToken cancellationToken)
    {
        // external_reference carries our own subscription id, which is the only link
        // available for the window between creating the preapproval and storing its id.
        var fallbackId = Guid.TryParse(externalReference, out var parsed) ? parsed : (Guid?)null;

        var byId = await db.Subscriptions.FirstOrDefaultAsync(
            item => item.ExternalSubscriptionId == externalSubscriptionId ||
                    (fallbackId != null && item.Id == fallbackId),
            cancellationToken);

        if (byId is not null || string.IsNullOrWhiteSpace(payerEmail))
        {
            return byId;
        }

        // No id and no external_reference to go on. In the normal card-token flow this
        // should not happen — CreateSubscriptionAsync sets ExternalSubscriptionId in the
        // same call that creates the row — so reaching here means an earlier attempt
        // failed partway (e.g. the process crashed after Mercado Pago accepted the
        // subscription but before the response was saved). The email Mercado Pago shares
        // with the seller is the best remaining signal: match it to whichever account most
        // recently opened a checkout that never got linked — by the address the checkout
        // was opened for first, since that is the one Mercado Pago knows.
        var normalizedEmail = payerEmail.Trim().ToLowerInvariant();

        return await db.Subscriptions
            .Where(item => item.ExternalSubscriptionId == null &&
                           (item.PayerEmail == normalizedEmail || item.User!.Email == normalizedEmail))
            .OrderByDescending(item => item.CreatedAtUtc)
            .FirstOrDefaultAsync(cancellationToken);
    }

    private Task<bool> IsAlreadyProcessedAsync(string eventId, CancellationToken cancellationToken) =>
        db.SubscriptionEvents.AnyAsync(item => item.ExternalEventId == eventId, cancellationToken);

    private static string BuildEventId(string topic, string dataId, DateTime? version) =>
        $"{topic}:{dataId}:{version?.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture) ?? "na"}";

    private async Task RecordOrphanEventAsync(
        string topic,
        string? action,
        string dataId,
        string rawBody,
        CancellationToken cancellationToken)
    {
        db.SubscriptionEvents.Add(new SubscriptionEvent
        {
            Topic = topic,
            Action = action,
            ExternalSubscriptionId = dataId,
            ExternalEventId = BuildEventId(topic, dataId, DateTime.UtcNow),
            PayloadJson = Trim(rawBody),
            Notes = "No matching local subscription.",
        });

        await db.SaveChangesAsync(cancellationToken);
    }

    private void RecordEvent(
        Subscription subscription,
        string topic,
        string? action,
        string? externalEventId,
        string? notes,
        string? rawBody = null)
    {
        db.SubscriptionEvents.Add(new SubscriptionEvent
        {
            SubscriptionId = subscription.Id,
            UserId = subscription.UserId,
            ExternalSubscriptionId = subscription.ExternalSubscriptionId,
            Topic = topic,
            Action = action,
            ExternalEventId = externalEventId,
            ResultingStatus = subscription.Status,
            Notes = notes,
            PayloadJson = Trim(rawBody),
        });
    }

    private static string? Trim(string? value) =>
        value is null ? null : value.Length <= 4000 ? value : value[..4000];
}

public sealed record PlanInfo(
    decimal Amount,
    string CurrencyId,
    int Frequency,
    string FrequencyType,
    int TrialFrequency,
    string TrialFrequencyType,
    string Reason,
    bool ProviderConfigured);

/// <param name="Status">Always <c>pendiente</c> at this point — <c>StartCheckoutAsync</c>
/// only opens the checkout, it never learns the outcome. The webhook or a later
/// <see cref="SubscriptionService.SyncAsync"/> is what eventually moves it to
/// <c>trial</c>/<c>activa</c> (or leaves it <c>pendiente</c>, if the payer never finishes).</param>
/// <param name="RedirectUrl">Mercado Pago's hosted checkout page — send the browser here.</param>
/// <param name="Resumed">Whether this handed back an earlier unfinished checkout rather
/// than opening a new one. The screen says so, because "te llevamos de nuevo al pago que
/// dejaste a medias" and "abrimos un pago nuevo" are not the same promise.</param>
public sealed record CheckoutResult(
    string Status,
    Guid SubscriptionId,
    bool TrialApplied,
    string? TrialDeniedReason,
    string RedirectUrl,
    bool Resumed = false);

/// <summary>
/// What a cancellation actually did, in the terms the customer cares about: will they be
/// charged again, and until when do they keep Pro. Derived server-side rather than left to
/// the screen, because the answer depends on Mercado Pago's confirmed state and getting it
/// wrong in either direction is a support ticket — or a chargeback.
/// </summary>
/// <param name="NothingWillBeCharged">True when the subscription was cancelled before its
/// first real debit, so no money ever moves.</param>
/// <param name="AccessUntilUtc">The moment Pro ends. Null when access ended immediately —
/// an abandoned checkout that never bought anything.</param>
public sealed record CancellationOutcome(
    Guid SubscriptionId,
    string Status,
    bool NothingWillBeCharged,
    bool AlreadyCancelled,
    DateTime? AccessUntilUtc)
{
    public static CancellationOutcome From(Subscription subscription, bool wasInTrial, bool alreadyCancelled)
    {
        var accessUntil = SubscriptionAccessEvaluator.HasVipAccess(subscription)
            ? subscription.NextBillingAtUtc ?? subscription.TrialEndsAtUtc
            : null;

        return new CancellationOutcome(
            subscription.Id,
            subscription.Status,
            // "Nada se te va a cobrar" is only safe to say when no charge ever landed.
            wasInTrial && subscription.LastPaymentAtUtc is null,
            alreadyCancelled,
            accessUntil);
    }
}

public sealed class SubscriptionConflictException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
