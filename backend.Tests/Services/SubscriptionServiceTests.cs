using System.Net;
using System.Text;
using backend.Models;
using backend.Options;
using backend.Services;
using backend.Tests.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace backend.Tests.Services;

/// <summary>
/// El ciclo de vida completo de una suscripción. La regla que gobierna todo el archivo:
/// <b>Mercado Pago decide, nosotros registramos</b> — nada de avanzar el estado local de
/// forma optimista después de un redirect, porque lo único que mueve plata está del otro
/// lado.
/// </summary>
public class SubscriptionServiceTests : IDisposable
{
    private readonly TestDb _db = TestDb.Create();
    private readonly StubHttpMessageHandler _http = new();

    public void Dispose() => _db.Dispose();

    private SubscriptionService Service(MercadoPagoOptions? options = null)
    {
        var settings = options ?? new MercadoPagoOptions { AccessToken = "TEST-123" };
        var client = new MercadoPagoClient(_http.CreateClient(), Opt.Of(settings), NullLogger<MercadoPagoClient>.Instance);
        var fingerprint = new ClientFingerprint(Opt.Of(new TrialGuardOptions()), Opt.Of(new JwtOptions()));
        var trials = new TrialEligibilityService(
            _db.Context,
            fingerprint,
            Opt.Of(new TrialGuardOptions()),
            Opt.Of(settings),
            NullLogger<TrialEligibilityService>.Instance);

        return new SubscriptionService(_db.Context, client, trials, Opt.Of(settings), NullLogger<SubscriptionService>.Instance);
    }

    private User CreateUser(bool hasUsedTrial = false, params Subscription[] subscriptions)
    {
        var user = new User
        {
            Email = $"{Guid.NewGuid():N}@example.com",
            DisplayName = "Test",
            HasUsedTrial = hasUsedTrial,
            // Una cuenta que ya dijo con qué mail de Mercado Pago paga: sin uno el checkout se
            // niega a abrirse (payer_email_required), y cada prueba que no trata del mail
            // tendría que declararlo. Las que sí tratan de eso usan
            // CreateUserWithoutMercadoPagoEmail.
            MercadoPagoEmail = "pagador@example.com",
        };
        user.Subscriptions.AddRange(subscriptions);
        _db.Context.Users.Add(user);
        _db.Context.SaveChanges();
        return user;
    }

    /// <summary>Una cuenta a la que nunca se le preguntó con qué mail de Mercado Pago paga.</summary>
    private User CreateUserWithoutMercadoPagoEmail(params Subscription[] subscriptions)
    {
        var user = CreateUser(subscriptions: subscriptions);
        user.MercadoPagoEmail = null;
        _db.Context.SaveChanges();
        return user;
    }

    /// <summary>
    /// Deja registrado un cobro aprobado de esta suscripción — el de $0 de la semana gratis,
    /// salvo que se pida otro importe.
    ///
    /// Es la prueba de que la tarjeta funcionó, y desde que una rechazada dejó de encender
    /// la prueba es lo único que separa a un cliente de un checkout que rebotó: sin un
    /// cobro aprobado detrás, cancelar devuelve la semana y las fechas que proyecta el
    /// preapproval se descartan.
    /// </summary>
    private void AddApprovedInvoice(Subscription subscription, decimal amount = 0m)
    {
        _db.Context.SubscriptionInvoices.Add(new SubscriptionInvoice
        {
            SubscriptionId = subscription.Id,
            UserId = subscription.UserId,
            ExternalPaymentId = $"ap-{Guid.NewGuid():N}",
            Status = "aprobado",
            Amount = amount,
        });
        _db.Context.SaveChanges();
    }

    private static HttpContext Context()
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("203.0.113.7");
        return context;
    }

    /// <summary>
    /// Arma un JSON de prueba reemplazando marcadores <c>@nombre@</c>.
    ///
    /// No se usa interpolación de cadenas: las respuestas de Mercado Pago están llenas de
    /// llaves anidadas, y un <c>}}</c> de cierre choca con el delimitador de interpolación
    /// de C#. Con marcadores, el JSON queda escrito tal cual llega por la red.
    /// </summary>
    private static string Json(string template, params (string Token, object Value)[] values)
    {
        foreach (var (token, value) in values)
        {
            var text = value is DateTime date ? date.ToString("yyyy-MM-ddTHH:mm:ssZ") : value.ToString();
            template = template.Replace($"@{token}@", text);
        }

        return template;
    }

    /// <summary>
    /// Un cobro aprobado, tal como lo devuelve <c>/authorized_payments/search</c> cuando la
    /// tarjeta funcionó.
    ///
    /// Aparece en casi todos los fixtures de una suscripción que de verdad cobró, y no es
    /// decorado: desde que una tarjeta rechazada dejó de encender la prueba, un preapproval
    /// en "authorized" sin un solo cobro aprobado detrás ya no alcanza para dar acceso.
    /// Mercado Pago autoriza apenas el pagador elige tarjeta y se queda ahí aunque el cobro
    /// rebote, así que "authorized" sin plata es justo el estado de la tarjeta rechazada.
    /// </summary>
    private const string CobroAprobado =
        """{"results":[{"id":555,"status":"processed","payment":{"id":999,"status":"approved"}}]}""";

    /// <summary>Un cobro rechazado: la tarjeta que el banco no autorizó.</summary>
    private const string CobroRechazado =
        """{"results":[{"id":556,"status":"rejected","payment":{"id":998,"status":"rejected","status_detail":"cc_rejected_insufficient_amount"}}]}""";

    /// <summary>Responde según la ruta, que es lo que hace falta cuando un solo flujo
    /// pega a `/preapproval` y `/authorized_payments`.</summary>
    private void RouteMercadoPago(
        string? preapproval = null,
        string? createdPreapproval = null,
        string? preapprovalSearch = null,
        string? paymentsSearch = null,
        string? paymentSearch = null,
        string? payment = null,
        string? authorizedPayment = null)
    {
        _http.Route(request =>
        {
            var path = request.RequestUri!.AbsolutePath;

            // POST /preapproval (abrir una suscripcion) y GET /preapproval/{id} (leerla)
            // comparten prefijo pero son cosas distintas, asi que el metodo tambien decide.
            var isCreate = path.TrimEnd('/').EndsWith("/preapproval") && request.Method == HttpMethod.Post;

            var body = path switch
            {
                var p when p.Contains("/preapproval/search") => preapprovalSearch ?? """{"results":[]}""",
                _ when isCreate => createdPreapproval ?? """{"id":"pre-1","status":"pending","init_point":"https://mp.test/subscribe/pre-1"}""",
                var p when p.Contains("/preapproval") => preapproval ?? """{"id":"pre-1","status":"pending"}""",
                var p when p.Contains("/authorized_payments/search") => paymentsSearch ?? """{"results":[]}""",
                // Antes que /v1/payments/{id}: la ruta de búsqueda lo contiene como prefijo.
                var p when p.Contains("/v1/payments/search") => paymentSearch ?? """{"results":[]}""",
                var p when p.Contains("/v1/payments/") => payment ?? """{"id":1,"status":"approved","status_detail":"accredited"}""",
                _ => authorizedPayment ?? "{}",
            };

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
        });
    }

    // =======================================================================
    // Plan publicado
    // =======================================================================

    [Fact]
    public void GetPlanInfo_devuelve_lo_configurado()
    {
        var options = new MercadoPagoOptions
        {
            AccessToken = "TEST-1",
            Plan = new MercadoPagoPlanOptions { TransactionAmountArs = 9900m, TrialFrequencyDays = 14 },
            Reason = "Vistazo Pro",
        };

        var plan = Service(options).GetPlanInfo();

        Assert.Equal(9900m, plan.Amount);
        Assert.Equal("ARS", plan.CurrencyId);
        Assert.Equal(1, plan.Frequency);
        Assert.Equal("months", plan.FrequencyType);
        Assert.Equal(14, plan.TrialFrequency);
        Assert.Equal("days", plan.TrialFrequencyType);
        Assert.Equal("Vistazo Pro", plan.Reason);
        Assert.True(plan.ProviderConfigured);
    }

    [Fact]
    public void GetPlanInfo_avisa_cuando_el_proveedor_no_esta_configurado()
    {
        // La landing tiene que poder mostrar el precio igual y explicar que el checkout
        // todavía no está disponible, en vez de abrir un flujo condenado a fallar.
        Assert.False(Service(new MercadoPagoOptions { AccessToken = "" }).GetPlanInfo().ProviderConfigured);
    }

    // =======================================================================
    // Checkout
    // =======================================================================

    [Fact]
    public async Task Sin_credenciales_el_checkout_falla_explicitamente()
    {
        var user = CreateUser();

        await Assert.ThrowsAsync<MercadoPagoException>(() =>
            Service(new MercadoPagoOptions { AccessToken = "" }).StartCheckoutAsync(user, Context(), null, null, default));
    }

    [Fact]
    public async Task El_checkout_crea_una_fila_pendiente_y_devuelve_el_init_point()
    {
        RouteMercadoPago();
        var user = CreateUser();

        var result = await Service().StartCheckoutAsync(user, Context(), "device-abc", null, default);

        Assert.Equal("pendiente", result.Status);
        Assert.Equal("https://mp.test/subscribe/pre-1", result.RedirectUrl);
        Assert.True(result.TrialApplied);

        var stored = await _db.NewContext().Subscriptions.SingleAsync();
        Assert.Equal("pendiente", stored.Status);
        Assert.Equal("mercadopago", stored.PaymentProvider);
        // El id externo YA está, antes de mandar a nadie a pagar: es lo que hace que la
        // notificación posterior encuentre esta fila en vez de quedar huérfana.
        Assert.Equal("pre-1", stored.ExternalSubscriptionId);
        Assert.Equal("https://mp.test/subscribe/pre-1", stored.CheckoutUrl);
    }

    [Fact]
    public async Task El_checkout_quema_el_trial_aunque_el_pagador_abandone()
    {
        RouteMercadoPago();
        var user = CreateUser();

        await Service().StartCheckoutAsync(user, Context(), "device-abc", null, default);

        var reread = _db.NewContext();
        Assert.True(await reread.Users.Where(item => item.Id == user.Id).Select(item => item.HasUsedTrial).SingleAsync());
        Assert.Equal(1, await reread.TrialClaims.CountAsync());
    }

    [Fact]
    public async Task Sin_trial_disponible_no_se_registra_ningun_reclamo()
    {
        RouteMercadoPago();
        var user = CreateUser(hasUsedTrial: true);

        var result = await Service().StartCheckoutAsync(user, Context(), null, null, default);

        Assert.False(result.TrialApplied);
        Assert.Equal("account_used", result.TrialDeniedReason);
        Assert.Equal(0, await _db.NewContext().TrialClaims.CountAsync());
    }

    [Fact]
    public async Task El_checkout_deja_un_evento_en_el_historial()
    {
        RouteMercadoPago();
        var user = CreateUser();

        await Service().StartCheckoutAsync(user, Context(), null, null, default);

        var record = await _db.NewContext().SubscriptionEvents.SingleAsync();
        Assert.Equal("checkout", record.Topic);
        Assert.Equal("trial", record.Action);
        Assert.Equal("pendiente", record.ResultingStatus);
    }

    [Fact]
    public async Task El_evento_anota_por_que_se_negó_el_trial()
    {
        RouteMercadoPago();
        var user = CreateUser(hasUsedTrial: true);

        await Service().StartCheckoutAsync(user, Context(), null, null, default);

        var record = await _db.NewContext().SubscriptionEvents.SingleAsync();
        Assert.Equal("no_trial", record.Action);
        Assert.Contains("account_used", record.Notes);
    }

    [Theory]
    [InlineData("activa")]
    [InlineData("trial")]
    // Cancelar apaga la renovación, no el período ya pagado: mientras ese acceso siga
    // vivo, abrir otro checkout es pagar dos veces los mismos días.
    [InlineData("cancelada")]
    public async Task No_se_puede_abrir_un_checkout_con_una_suscripcion_vigente(string status)
    {
        RouteMercadoPago();
        var user = CreateUser(subscriptions: new Subscription
        {
            Status = status,
            NextBillingAtUtc = DateTime.UtcNow.AddDays(20),
            TrialEndsAtUtc = DateTime.UtcNow.AddDays(5),
        });

        var error = await Assert.ThrowsAsync<SubscriptionConflictException>(() =>
            Service().StartCheckoutAsync(user, Context(), null, null, default));

        Assert.Equal("already_active", error.Code);
    }

    [Fact]
    public async Task Una_suscripcion_simulada_no_bloquea_el_checkout_real()
    {
        RouteMercadoPago();
        var user = CreateUser(subscriptions: new Subscription
        {
            Status = "activa",
            NextBillingAtUtc = DateTime.UtcNow.AddDays(20),
            IsDevSimulated = true,
        });

        var result = await Service().StartCheckoutAsync(user, Context(), null, null, default);

        Assert.Equal("pendiente", result.Status);
    }

    [Fact]
    public async Task Una_suscripcion_cancelada_no_bloquea_un_checkout_nuevo()
    {
        RouteMercadoPago();
        var user = CreateUser(subscriptions: new Subscription { Status = "cancelada", NextBillingAtUtc = DateTime.UtcNow.AddDays(-1) });

        var result = await Service().StartCheckoutAsync(user, Context(), null, null, default);

        Assert.Equal("pendiente", result.Status);
    }

    [Fact]
    public async Task Un_preapproval_sin_init_point_es_un_error_explicito()
    {
        RouteMercadoPago(createdPreapproval: """{"id":"pre-1","status":"pending"}""");

        await Assert.ThrowsAsync<MercadoPagoException>(() =>
            Service().StartCheckoutAsync(CreateUser(), Context(), null, null, default));
    }

    [Fact]
    public async Task Un_preapproval_rechazado_no_abre_el_checkout_ni_deja_fila()
    {
        // El desvío al link compartido del plan se sacó a propósito. Cobraba igual, pero la
        // fila que dejaba no tenía preapproval id: nada la vinculaba de vuelta, el
        // reconciliador la salteaba, y el pagador quedaba mirando "pendiente" mientras le
        // debitaban todos los meses. Que el checkout no abra es recuperable; un cobro que
        // nadie puede matchear, no.
        _http.Route(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent(
                """{"message":"Both payer and collector must be real or test users","status":400}""",
                Encoding.UTF8,
                "application/json"),
        });

        await Assert.ThrowsAsync<MercadoPagoException>(() =>
            Service().StartCheckoutAsync(CreateUser(), Context(), null, null, default));

        Assert.Empty(await _db.NewContext().Subscriptions.ToListAsync());
    }

    // =======================================================================
    // Cancelación
    // =======================================================================

    [Fact]
    public async Task Cancelar_sin_suscripcion_es_un_conflicto()
    {
        var error = await Assert.ThrowsAsync<SubscriptionConflictException>(() =>
            Service().CancelAsync(CreateUser(), default));

        Assert.Equal("no_subscription", error.Code);
    }

    [Fact]
    public async Task Cancelar_una_suscripcion_ya_cancelada_no_hace_nada()
    {
        var user = CreateUser(subscriptions: new Subscription { Status = "cancelada", ExternalSubscriptionId = "pre-1" });

        var result = await Service().CancelAsync(user, default);

        Assert.Equal("cancelada", result.Status);
        Assert.True(result.AlreadyCancelled);
        Assert.Empty(_http.Requests);
    }

    [Fact]
    public async Task Cancelar_una_simulada_no_toca_Mercado_Pago()
    {
        var user = CreateUser(subscriptions: new Subscription
        {
            Status = "activa",
            NextBillingAtUtc = DateTime.UtcNow.AddDays(20),
            IsDevSimulated = true,
        });

        await Service().CancelAsync(user, default);

        var stored = await _db.NewContext().Subscriptions.SingleAsync();
        Assert.Equal("cancelada", stored.Status);
        Assert.NotNull(stored.CancelledAtUtc);
        // Y a diferencia de una cancelación real, corta el acceso de una: es un
        // interruptor de prueba, no una política de facturación.
        Assert.Null(stored.NextBillingAtUtc);
        Assert.Empty(_http.Requests);
    }

    [Fact]
    public async Task No_se_puede_cancelar_una_suscripcion_sin_vincular()
    {
        var user = CreateUser(subscriptions: new Subscription
        {
            Status = "activa",
            NextBillingAtUtc = DateTime.UtcNow.AddDays(20),
        });

        var error = await Assert.ThrowsAsync<SubscriptionConflictException>(() => Service().CancelAsync(user, default));

        Assert.Equal("not_linked", error.Code);
    }

    [Fact]
    public async Task Cancelar_llama_a_Mercado_Pago_y_CONSERVA_el_periodo_pagado()
    {
        var nextBilling = DateTime.UtcNow.AddDays(20);
        RouteMercadoPago(preapproval: Json(
            """{"id":"pre-1","status":"cancelled","next_payment_date":"@next@"}""",
            ("next", nextBilling)));
        var user = CreateUser(subscriptions: new Subscription
        {
            Status = "activa",
            NextBillingAtUtc = nextBilling,
            ExternalSubscriptionId = "pre-1",
            LastPaymentAtUtc = DateTime.UtcNow.AddDays(-10),
        });

        var result = await Service().CancelAsync(user, default);

        Assert.Equal("cancelada", result.Status);
        // Lo que ya pagó no se achica por apagar la renovación.
        Assert.True(SubscriptionAccessEvaluator.HasVipAccess(user.Subscriptions.Single()));
        Assert.NotNull(result.AccessUntilUtc);
        // Cancelar en medio de un mes pago SÍ implica que ya se cobró algo.
        Assert.False(result.NothingWillBeCharged);
        Assert.Contains(_http.Requests, request => request.Method == HttpMethod.Put);
    }

    [Fact]
    public async Task Cancelar_deja_un_evento_en_el_historial()
    {
        RouteMercadoPago(preapproval: """{"id":"pre-1","status":"cancelled"}""");
        var user = CreateUser(subscriptions: new Subscription
        {
            Status = "activa",
            NextBillingAtUtc = DateTime.UtcNow.AddDays(20),
            ExternalSubscriptionId = "pre-1",
        });

        await Service().CancelAsync(user, default);

        var record = await _db.NewContext().SubscriptionEvents.SingleAsync();
        Assert.Equal("cancel", record.Topic);
        Assert.Equal("user_requested", record.Action);
    }

    // =======================================================================
    // Reconciliación
    // =======================================================================

    [Fact]
    public async Task Sin_credenciales_el_sync_devuelve_el_estado_local()
    {
        var user = CreateUser(subscriptions: new Subscription { Status = "activa", NextBillingAtUtc = DateTime.UtcNow.AddDays(10) });

        var result = await Service(new MercadoPagoOptions { AccessToken = "" }).SyncAsync(user, default);

        Assert.Equal("activa", result!.Status);
        Assert.Empty(_http.Requests);
    }

    [Fact]
    public async Task El_sync_vincula_una_fila_pendiente_buscando_por_email_del_pagador()
    {
        // El redirect casi siempre llega antes que el webhook: sin esto, el cliente
        // vería "pendiente" justo después de pagar.
        var user = CreateUser(subscriptions: new Subscription { Status = "pendiente", ExternalPlanId = "plan-1" });
        RouteMercadoPago(
            preapprovalSearch: """{"results":[{"id":"pre-99","preapproval_plan_id":"plan-1","date_created":"2025-03-10T10:00:00Z"}]}""",
            preapproval: """{"id":"pre-99","status":"authorized"}""",
            paymentsSearch: CobroAprobado);

        var result = await Service().SyncAsync(user, default);

        Assert.Equal("pre-99", result!.ExternalSubscriptionId);
        Assert.Equal("activa", result.Status);
    }

    [Fact]
    public async Task El_sync_ignora_un_preapproval_de_otro_plan()
    {
        var user = CreateUser(subscriptions: new Subscription { Status = "pendiente", ExternalPlanId = "plan-1" });
        RouteMercadoPago(preapprovalSearch: """{"results":[{"id":"pre-99","preapproval_plan_id":"OTRO-plan"}]}""");

        var result = await Service().SyncAsync(user, default);

        Assert.Null(result!.ExternalSubscriptionId);
        Assert.Equal("pendiente", result.Status);
    }

    [Fact]
    public async Task El_sync_registra_los_cobros_como_facturas()
    {
        var user = CreateUser(subscriptions: new Subscription { Status = "activa", ExternalSubscriptionId = "pre-1" });
        RouteMercadoPago(
            preapproval: """{"id":"pre-1","status":"authorized"}""",
            paymentsSearch: """
            {"results":[{"id":555,"status":"processed","transaction_amount":7900,"currency_id":"ARS",
              "payment":{"id":999,"status":"approved","payment_method_id":"visa","last_four_digits":"6411"}}]}
            """);

        await Service().SyncAsync(user, default);

        var invoice = await _db.NewContext().SubscriptionInvoices.SingleAsync();
        Assert.Equal("aprobado", invoice.Status);
        Assert.Equal(7900m, invoice.Amount);
        Assert.Equal("visa ···· 6411", invoice.PaymentMethodLabel);
    }

    [Fact]
    public async Task El_sync_deja_un_evento_solo_cuando_el_estado_cambia()
    {
        var user = CreateUser(subscriptions: new Subscription { Status = "pendiente", ExternalSubscriptionId = "pre-1" });
        RouteMercadoPago(preapproval: """{"id":"pre-1","status":"authorized"}""", paymentsSearch: CobroAprobado);
        var service = Service();

        await service.SyncAsync(user, default);
        Assert.Equal(1, await _db.NewContext().SubscriptionEvents.CountAsync());

        await service.SyncAsync(user, default);
        Assert.Equal(1, await _db.NewContext().SubscriptionEvents.CountAsync());
    }

    [Fact]
    public async Task Un_preapproval_que_no_se_puede_leer_deja_el_estado_como_estaba()
    {
        var user = CreateUser(subscriptions: new Subscription { Status = "activa", ExternalSubscriptionId = "pre-1" });
        _http.Route(_ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") });

        var result = await Service().SyncAsync(user, default);

        Assert.Equal("activa", result!.Status);
    }

    // =======================================================================
    // Mapeo de estados de Mercado Pago
    // =======================================================================

    [Theory]
    [InlineData("pending", "pendiente")]
    [InlineData("paused", "pausada")]
    [InlineData("cancelled", "cancelada")]
    [InlineData("canceled", "cancelada")]
    public async Task Traduce_el_estado_de_Mercado_Pago(string providerStatus, string expected)
    {
        var user = CreateUser(subscriptions: new Subscription { Status = "activa", ExternalSubscriptionId = "pre-1" });
        RouteMercadoPago(preapproval: Json("""{"id":"pre-1","status":"@status@"}""", ("status", providerStatus)));

        var result = await Service().SyncAsync(user, default);

        Assert.Equal(expected, result!.Status);
    }

    [Fact]
    public async Task Un_estado_desconocido_no_pisa_el_local()
    {
        var user = CreateUser(subscriptions: new Subscription { Status = "activa", ExternalSubscriptionId = "pre-1" });
        RouteMercadoPago(preapproval: """{"id":"pre-1","status":"algo_nuevo"}""");

        var result = await Service().SyncAsync(user, default);

        Assert.Equal("activa", result!.Status);
    }

    [Fact]
    public async Task Un_plan_con_prueba_gratis_se_lee_como_trial_cuando_la_tarjeta_funciono()
    {
        // Mercado Pago no expone un estado "trialing": se deriva. La semana gratis tiene su
        // propio cobro en $0, y ese cobro aprobado es la prueba de que la tarjeta funciona
        // — sin el, no se enciende nada, porque un "authorized" pelado es tambien lo que
        // muestra un preapproval cuya tarjeta rebotó.
        var trialEnd = DateTime.UtcNow.AddDays(5);
        var user = CreateUser(subscriptions: new Subscription { Status = "pendiente", ExternalSubscriptionId = "pre-1" });
        RouteMercadoPago(
            preapproval: Json(
                """
                {"id":"pre-1","status":"authorized","next_payment_date":"@trialEnd@",
                 "auto_recurring":{"free_trial":{"frequency":7,"frequency_type":"days"}},
                 "summarized":{"charged_quantity":0}}
                """,
                ("trialEnd", trialEnd)),
            paymentsSearch:
                """{"results":[{"id":555,"status":"processed","transaction_amount":0,"payment":{"id":999,"status":"approved"}}]}""");

        var result = await Service().SyncAsync(user, default);

        Assert.Equal("trial", result!.Status);
        Assert.True(result.TrialWasApplied);
        Assert.NotNull(result.TrialEndsAtUtc);
    }

    [Fact]
    public async Task Con_un_cobro_hecho_el_trial_ya_terminó()
    {
        var user = CreateUser(subscriptions: new Subscription { Status = "trial", ExternalSubscriptionId = "pre-1" });
        RouteMercadoPago(
            preapproval: Json(
                """
                {"id":"pre-1","status":"authorized","next_payment_date":"@next@",
                 "auto_recurring":{"free_trial":{"frequency":7}},
                 "summarized":{"charged_quantity":1}}
                """,
                ("next", DateTime.UtcNow.AddDays(25))),
            paymentsSearch: CobroAprobado);

        var result = await Service().SyncAsync(user, default);

        Assert.Equal("activa", result!.Status);
    }

    [Fact]
    public async Task Un_plan_sin_prueba_gratis_arranca_activo()
    {
        var user = CreateUser(subscriptions: new Subscription { Status = "pendiente", ExternalSubscriptionId = "pre-1" });
        RouteMercadoPago(preapproval: """{"id":"pre-1","status":"authorized"}""", paymentsSearch: CobroAprobado);

        var result = await Service().SyncAsync(user, default);

        Assert.Equal("activa", result!.Status);
    }

    // =======================================================================
    // Tarjeta rechazada en el checkout
    //
    // El caso que se llevaba la prueba gratis. Mercado Pago autoriza el preapproval apenas
    // el pagador elige una tarjeta y lo deja autorizado aunque el cobro rebote, así que
    // "authorized" no dice absolutamente nada sobre si alguien pagó. Y el rechazo del
    // checkout no es un débito agendado, así que no aparece en /authorized_payments: vive
    // sólo en /v1/payments, que es el único lugar donde se lo puede ir a buscar.
    // =======================================================================

    [Fact]
    public async Task Una_tarjeta_rechazada_NO_enciende_la_prueba_gratis()
    {
        var user = CreateUser(subscriptions: new Subscription
        {
            Status = "pendiente",
            ExternalSubscriptionId = "pre-1",
            TrialWasApplied = true,
        });

        RouteMercadoPago(
            // Mercado Pago sigue diciendo "authorized", con su semana gratis y su primera
            // fecha de débito, como si no hubiera pasado nada.
            preapproval: Json(
                """
                {"id":"pre-1","status":"authorized","next_payment_date":"@trialEnd@",
                 "auto_recurring":{"free_trial":{"frequency":7,"frequency_type":"days"}},
                 "summarized":{"charged_quantity":0}}
                """,
                ("trialEnd", DateTime.UtcNow.AddDays(7))),
            paymentSearch: Json(
                """
                {"results":[{"id":998,"status":"rejected","status_detail":"cc_rejected_insufficient_amount",
                  "external_reference":"@ref@","transaction_amount":7900,"currency_id":"ARS"}]}
                """,
                ("ref", user.Subscriptions[0].Id)),
            // El mismo cobro leído de a uno: es lo que hace RefreshPendingReasonAsync para
            // poder contar el motivo en la pantalla.
            payment: """{"id":998,"status":"rejected","status_detail":"cc_rejected_insufficient_amount"}""");

        var result = await Service().SyncAsync(user, default);

        Assert.Equal("pendiente", result!.Status);
        Assert.Null(result.TrialEndsAtUtc);
        Assert.Null(result.NextBillingAtUtc);
        Assert.False(SubscriptionAccessEvaluator.HasVipAccess(user));
        Assert.Equal("inactiva", SubscriptionAccessEvaluator.GetVisibleState(user));
    }

    [Fact]
    public async Task El_rechazo_del_checkout_queda_en_el_historial_de_pagos()
    {
        // La otra mitad del mismo problema: la pantalla que alguien abre para entender por
        // qué no le anduvo la tarjeta estaba vacía, porque el único cobro que existía no
        // era un débito agendado y no lo buscábamos donde estaba.
        var user = CreateUser(subscriptions: new Subscription { Status = "pendiente", ExternalSubscriptionId = "pre-1" });

        RouteMercadoPago(
            preapproval: """{"id":"pre-1","status":"authorized"}""",
            paymentSearch: Json(
                """
                {"results":[{"id":998,"status":"rejected","status_detail":"cc_rejected_insufficient_amount",
                  "external_reference":"@ref@","transaction_amount":7900,"currency_id":"ARS",
                  "payment_method_id":"visa","card":{"last_four_digits":"6411"}}]}
                """,
                ("ref", user.Subscriptions[0].Id)),
            payment: """{"id":998,"status":"rejected","status_detail":"cc_rejected_insufficient_amount"}""");

        await Service().SyncAsync(user, default);

        var invoice = await _db.NewContext().SubscriptionInvoices.SingleAsync();
        Assert.Equal("rechazado", invoice.Status);
        Assert.Equal("cc_rejected_insufficient_amount", invoice.StatusDetail);
        Assert.Equal(7900m, invoice.Amount);
        Assert.Equal("visa ···· 6411", invoice.PaymentMethodLabel);
    }

    [Fact]
    public async Task Sin_ningun_cobro_a_la_vista_tampoco_se_da_acceso()
    {
        // El agujero exacto por el que se colaban las rechazadas: no había cobro fallido
        // registrado —el del checkout no aparecía en ninguna lista que consultáramos— y eso
        // se leía como prueba de que el cobro había salido bien. No saber nada no es saber
        // que se pagó, y sobre plata las dos formas de equivocarse no salen lo mismo.
        var user = CreateUser(subscriptions: new Subscription { Status = "pendiente", ExternalSubscriptionId = "pre-1" });
        RouteMercadoPago(preapproval: """{"id":"pre-1","status":"authorized"}""");

        var result = await Service().SyncAsync(user, default);

        Assert.Equal("pendiente", result!.Status);
        Assert.False(SubscriptionAccessEvaluator.HasVipAccess(user));
    }

    [Fact]
    public async Task El_link_del_checkout_se_descarta_cuando_Mercado_Pago_ya_lo_autorizo()
    {
        // Un init_point deja de servir en cuanto el preapproval sale de "pending". Mientras
        // una tarjeta rechazada movía la fila a "trial" esto no se notaba; ahora la fila se
        // queda en "pendiente", y sin esto la cuenta seguiría ofreciendo "Terminá el pago"
        // contra un link muerto —y cada reintento volvería a ese mismo link en vez de abrir
        // un checkout que funcione.
        var user = CreateUser(subscriptions: new Subscription
        {
            Status = "pendiente",
            ExternalSubscriptionId = "pre-1",
            CheckoutUrl = "https://mp.test/subscribe/pre-1",
        });
        RouteMercadoPago(preapproval: """{"id":"pre-1","status":"authorized"}""");

        var result = await Service().SyncAsync(user, default);

        Assert.Null(result!.CheckoutUrl);
    }

    [Fact]
    public async Task Un_checkout_que_todavia_no_se_pago_conserva_su_link()
    {
        // El otro lado: mientras Mercado Pago lo sigue teniendo en "pending", el link es lo
        // único que le permite a alguien terminar un pago que dejó a medias.
        var user = CreateUser(subscriptions: new Subscription
        {
            Status = "pendiente",
            ExternalSubscriptionId = "pre-1",
            CheckoutUrl = "https://mp.test/subscribe/pre-1",
        });
        RouteMercadoPago(preapproval: """{"id":"pre-1","status":"pending"}""");

        var result = await Service().SyncAsync(user, default);

        Assert.Equal("https://mp.test/subscribe/pre-1", result!.CheckoutUrl);
    }

    [Fact]
    public async Task Cancelar_un_checkout_que_rebotó_devuelve_la_semana()
    {
        // Se quema al abrir el checkout, que es el default conservador. Pero cobrarle la
        // única semana gratis a alguien porque su banco le rechazó la tarjeta es
        // indefendible, y no cuesta nada: la semana sólo arranca con un cobro aprobado, así
        // que reintentar con una tarjeta muerta no rinde un día de Pro.
        RouteMercadoPago(preapproval: """{"id":"pre-1","status":"cancelled"}""");
        var user = CreateUser(subscriptions: new Subscription
        {
            Status = "pendiente",
            ExternalSubscriptionId = "pre-1",
            TrialWasApplied = true,
        });
        user.HasUsedTrial = true;
        _db.Context.TrialClaims.Add(new TrialClaim { UserId = user.Id, SubscriptionId = user.Subscriptions[0].Id });
        await _db.Context.SaveChangesAsync();

        await Service().CancelAsync(user, default);

        var reread = _db.NewContext();
        Assert.False(await reread.Users.Where(item => item.Id == user.Id).Select(item => item.HasUsedTrial).SingleAsync());
        Assert.Equal(0, await reread.TrialClaims.CountAsync());
    }

    // =======================================================================
    // Webhooks
    // =======================================================================

    [Fact]
    public async Task Un_topico_desconocido_se_ignora_sin_romper()
    {
        await Service().HandleNotificationAsync("point_integration_wh", "state_FINISHED", "123", "{}", default);

        Assert.Empty(_http.Requests);
        Assert.Equal(0, await _db.NewContext().SubscriptionEvents.CountAsync());
    }

    [Theory]
    [InlineData("subscription_preapproval")]
    [InlineData("preapproval")]
    public async Task Una_notificacion_de_preapproval_aplica_el_estado(string topic)
    {
        var user = CreateUser(subscriptions: new Subscription { Status = "pendiente", ExternalSubscriptionId = "pre-1" });
        RouteMercadoPago(
            preapproval: """{"id":"pre-1","status":"authorized","last_modified":"2025-03-10T10:00:00Z"}""",
            paymentsSearch: CobroAprobado);

        await Service().HandleNotificationAsync(topic, "updated", "pre-1", "{}", default);

        var stored = await _db.NewContext().Subscriptions.SingleAsync();
        Assert.Equal("activa", stored.Status);
        Assert.Equal(user.Id, stored.UserId);
    }

    [Fact]
    public async Task El_cuerpo_del_webhook_es_un_timbre_no_un_dato()
    {
        // Aunque el payload afirme "activa", lo que vale es lo que devuelve la API.
        var user = CreateUser(subscriptions: new Subscription { Status = "pendiente", ExternalSubscriptionId = "pre-1" });
        RouteMercadoPago(preapproval: """{"id":"pre-1","status":"cancelled","last_modified":"2025-03-10T10:00:00Z"}""");

        await Service().HandleNotificationAsync("preapproval", "updated", "pre-1", """{"status":"authorized"}""", default);

        Assert.Equal("cancelada", (await _db.NewContext().Subscriptions.SingleAsync()).Status);
        Assert.NotNull(user);
    }

    [Fact]
    public async Task Una_notificacion_repetida_se_aplica_una_sola_vez()
    {
        CreateUser(subscriptions: new Subscription { Status = "pendiente", ExternalSubscriptionId = "pre-1" });
        RouteMercadoPago(preapproval: """{"id":"pre-1","status":"authorized","last_modified":"2025-03-10T10:00:00Z"}""");
        var service = Service();

        await service.HandleNotificationAsync("preapproval", "updated", "pre-1", "{}", default);
        await service.HandleNotificationAsync("preapproval", "updated", "pre-1", "{}", default);

        Assert.Equal(1, await _db.NewContext().SubscriptionEvents.CountAsync());
    }

    [Fact]
    public async Task Un_cambio_posterior_del_mismo_recurso_SI_se_aplica()
    {
        CreateUser(subscriptions: new Subscription { Status = "pendiente", ExternalSubscriptionId = "pre-1" });
        var service = Service();

        RouteMercadoPago(preapproval: """{"id":"pre-1","status":"authorized","last_modified":"2025-03-10T10:00:00Z"}""");
        await service.HandleNotificationAsync("preapproval", "updated", "pre-1", "{}", default);

        RouteMercadoPago(preapproval: """{"id":"pre-1","status":"cancelled","last_modified":"2025-03-11T10:00:00Z"}""");
        await service.HandleNotificationAsync("preapproval", "updated", "pre-1", "{}", default);

        Assert.Equal(2, await _db.NewContext().SubscriptionEvents.CountAsync());
        Assert.Equal("cancelada", (await _db.NewContext().Subscriptions.SingleAsync()).Status);
    }

    [Fact]
    public async Task Una_notificacion_sin_suscripcion_local_deja_un_evento_huerfano()
    {
        RouteMercadoPago(preapproval: """{"id":"pre-desconocido","status":"authorized"}""");

        await Service().HandleNotificationAsync("preapproval", "updated", "pre-desconocido", """{"raw":true}""", default);

        var record = await _db.NewContext().SubscriptionEvents.SingleAsync();
        Assert.Null(record.SubscriptionId);
        Assert.Contains("No matching local subscription", record.Notes);
    }

    [Fact]
    public async Task Vincula_por_external_reference_cuando_todavia_no_hay_id()
    {
        var subscription = new Subscription { Status = "pendiente" };
        CreateUser(subscriptions: subscription);
        RouteMercadoPago(
            preapproval: Json(
                """{"id":"pre-1","status":"authorized","external_reference":"@ref@","last_modified":"2025-03-10T10:00:00Z"}""",
                ("ref", subscription.Id)),
            paymentsSearch: CobroAprobado);

        await Service().HandleNotificationAsync("preapproval", "updated", "pre-1", "{}", default);

        var stored = await _db.NewContext().Subscriptions.SingleAsync();
        Assert.Equal("pre-1", stored.ExternalSubscriptionId);
        Assert.Equal("activa", stored.Status);
    }

    [Fact]
    public async Task Vincula_por_email_del_pagador_como_ultimo_recurso()
    {
        var user = CreateUser(subscriptions: new Subscription { Status = "pendiente" });
        RouteMercadoPago(preapproval: Json(
            """{"id":"pre-1","status":"authorized","payer_email":"@email@","last_modified":"2025-03-10T10:00:00Z"}""",
            ("email", user.Email.ToUpperInvariant())));

        await Service().HandleNotificationAsync("preapproval", "updated", "pre-1", "{}", default);

        Assert.Equal("pre-1", (await _db.NewContext().Subscriptions.SingleAsync()).ExternalSubscriptionId);
    }

    // -----------------------------------------------------------------------
    // Cobros
    // -----------------------------------------------------------------------

    [Theory]
    [InlineData("subscription_authorized_payment")]
    [InlineData("authorized_payment")]
    public async Task Un_cobro_aprobado_activa_la_suscripcion(string topic)
    {
        CreateUser(subscriptions: new Subscription { Status = "pendiente", ExternalSubscriptionId = "pre-1" });
        var periodEnd = DateTime.UtcNow.AddDays(30);
        _http.Route(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(Json(
                """
                {"id":555,"preapproval_id":"pre-1","status":"processed","transaction_amount":7900,
                 "last_modified":"2025-03-10T10:00:00Z",
                 "period":{"start_date":"2025-03-10T00:00:00Z","end_date":"@periodEnd@"},
                 "payment":{"id":999,"status":"approved","payment_method_id":"visa","last_four_digits":"6411"}}
                """,
                ("periodEnd", periodEnd)), Encoding.UTF8, "application/json"),
        });

        await Service().HandleNotificationAsync(topic, "created", "555", "{}", default);

        var stored = await _db.NewContext().Subscriptions.SingleAsync();
        Assert.Equal("activa", stored.Status);
        Assert.Null(stored.GraceEndsAtUtc);
        Assert.NotNull(stored.LastPaymentAtUtc);
        Assert.Equal("visa ···· 6411", stored.PaymentMethodLabel);
    }

    [Fact]
    public async Task Un_cobro_rechazado_abre_la_ventana_de_gracia()
    {
        // Con un cobro aprobado encima: la gracia protege a quien viene pagando, no
        // estrena una suscripción que todavía no cobró nada.
        CreateUser(subscriptions: new Subscription
        {
            Status = "activa",
            ExternalSubscriptionId = "pre-1",
            LastPaymentAtUtc = DateTime.UtcNow.AddDays(-30),
        });
        _http.Route(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
            {"id":556,"preapproval_id":"pre-1","status":"rejected","last_modified":"2025-03-10T10:00:00Z",
             "payment":{"id":1000,"status":"rejected"}}
            """, Encoding.UTF8, "application/json"),
        });

        await Service(new MercadoPagoOptions { AccessToken = "TEST-1", FailedPaymentGraceDays = 3 })
            .HandleNotificationAsync("authorized_payment", "updated", "556", "{}", default);

        var stored = await _db.NewContext().Subscriptions.SingleAsync();
        Assert.Equal("pago_fallido", stored.Status);
        Assert.NotNull(stored.GraceEndsAtUtc);
        // Y sigue con acceso mientras dure la gracia: una tarjeta que se recupera sola
        // no puede producir un corte visible.
        Assert.True(SubscriptionAccessEvaluator.HasVipAccess(stored));
    }

    [Fact]
    public async Task Un_primer_cobro_rechazado_no_abre_ninguna_gracia()
    {
        // Sin un solo cobro aprobado no hay período pagado que proteger: la tarjeta nunca
        // funcionó, así que el rechazo no estrena nada. Dar la gracia igual es regalar
        // días de Pro a una suscripción que no cobró un peso.
        CreateUser(subscriptions: new Subscription
        {
            Status = "trial",
            ExternalSubscriptionId = "pre-1",
            TrialEndsAtUtc = DateTime.UtcNow.AddDays(7),
        });
        _http.Route(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
            {"id":557,"preapproval_id":"pre-1","status":"rejected","last_modified":"2025-03-10T10:00:00Z",
             "payment":{"id":1001,"status":"rejected"}}
            """, Encoding.UTF8, "application/json"),
        });

        await Service().HandleNotificationAsync("authorized_payment", "updated", "557", "{}", default);

        var stored = await _db.NewContext().Subscriptions.SingleAsync();
        Assert.Equal("pendiente", stored.Status);
        Assert.Null(stored.GraceEndsAtUtc);
        Assert.Null(stored.TrialEndsAtUtc);
        Assert.False(SubscriptionAccessEvaluator.HasVipAccess(stored));
    }

    [Fact]
    public async Task Los_reintentos_de_Mercado_Pago_no_estiran_la_gracia_indefinidamente()
    {
        CreateUser(subscriptions: new Subscription
        {
            Status = "activa",
            ExternalSubscriptionId = "pre-1",
            LastPaymentAtUtc = DateTime.UtcNow.AddDays(-30),
        });
        var service = Service();
        var attempt = 0;
        _http.Route(_ =>
        {
            attempt += 1;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Json(
                    """
                    {"id":@id@,"preapproval_id":"pre-1","status":"rejected",
                     "last_modified":"2025-03-1@n@T10:00:00Z","payment":{"id":@paymentId@,"status":"rejected"}}
                    """,
                    ("id", 500 + attempt), ("n", attempt), ("paymentId", 900 + attempt)),
                    Encoding.UTF8, "application/json"),
            };
        });

        await service.HandleNotificationAsync("authorized_payment", "updated", "501", "{}", default);
        var firstGrace = (await _db.NewContext().Subscriptions.SingleAsync()).GraceEndsAtUtc;

        await service.HandleNotificationAsync("authorized_payment", "updated", "502", "{}", default);

        Assert.Equal(firstGrace, (await _db.NewContext().Subscriptions.SingleAsync()).GraceEndsAtUtc);
    }

    [Fact]
    public async Task Un_cobro_que_no_se_puede_leer_se_descarta()
    {
        CreateUser(subscriptions: new Subscription { Status = "activa", ExternalSubscriptionId = "pre-1" });
        _http.Route(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") });

        await Service().HandleNotificationAsync("authorized_payment", "updated", "555", "{}", default);

        Assert.Equal("activa", (await _db.NewContext().Subscriptions.SingleAsync()).Status);
        Assert.Equal(0, await _db.NewContext().SubscriptionEvents.CountAsync());
    }

    [Theory]
    [InlineData("approved", "aprobado")]
    [InlineData("accredited", "aprobado")]
    [InlineData("processed", "aprobado")]
    [InlineData("rejected", "rechazado")]
    [InlineData("cancelled", "rechazado")]
    [InlineData("refunded", "devuelto")]
    [InlineData("charged_back", "devuelto")]
    [InlineData("recycling", "reintentando")]
    [InlineData("in_process", "pendiente")]
    public async Task Traduce_el_estado_de_un_cobro(string providerStatus, string expected)
    {
        CreateUser(subscriptions: new Subscription { Status = "activa", ExternalSubscriptionId = "pre-1" });
        _http.Route(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(Json(
                """
                {"id":555,"preapproval_id":"pre-1","last_modified":"2025-03-10T10:00:00Z",
                 "payment":{"id":999,"status":"@status@"}}
                """,
                ("status", providerStatus)), Encoding.UTF8, "application/json"),
        });

        await Service().HandleNotificationAsync("authorized_payment", "updated", "555", "{}", default);

        Assert.Equal(expected, (await _db.NewContext().SubscriptionInvoices.SingleAsync()).Status);
    }

    [Theory]
    [InlineData("approved")]
    [InlineData("accredited")]
    [InlineData("processed")]
    public async Task Un_cobro_aprobado_limpia_el_rechazo_anterior(string approvedStatus)
    {
        CreateUser(subscriptions: new Subscription { Status = "pendiente", ExternalSubscriptionId = "pre-1" });
        var service = Service();
        var status = "rejected";
        var day = 10;
        _http.Route(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(Json(
                """
                {"id":555,"preapproval_id":"pre-1","last_modified":"2025-03-@day@T10:00:00Z",
                 "payment":{"id":999,"status":"@status@","status_detail":"cc_rejected_insufficient_amount"}}
                """,
                ("day", day), ("status", status)), Encoding.UTF8, "application/json"),
        });

        await service.HandleNotificationAsync("authorized_payment", "updated", "555", "{}", default);
        using (var db = _db.NewContext())
        {
            Assert.Equal(PaymentOutcomes.Declined,
                SubscriptionAccessEvaluator.DescribeLastPayment(await db.Subscriptions.SingleAsync()));
        }

        // The provider may approve a retry without replacing the previous detail.
        status = approvedStatus;
        day++;
        await service.HandleNotificationAsync("authorized_payment", "updated", "555", "{}", default);

        using var finalDb = _db.NewContext();
        var subscription = await finalDb.Subscriptions.SingleAsync();
        Assert.Equal("activa", subscription.Status);
        Assert.Null(subscription.LastPaymentStatus);
        Assert.Null(subscription.LastPaymentStatusDetail);
        Assert.Null(SubscriptionAccessEvaluator.DescribeLastPayment(subscription));
        Assert.False(SubscriptionAccessEvaluator.HasPaymentInFlight(subscription));
        Assert.Equal("aprobado", (await finalDb.SubscriptionInvoices.SingleAsync()).Status);
    }

    [Fact]
    public async Task Un_cobro_repetido_no_duplica_la_factura()
    {
        CreateUser(subscriptions: new Subscription { Status = "activa", ExternalSubscriptionId = "pre-1" });
        var service = Service();
        var modified = 10;
        _http.Route(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(Json(
                """
                {"id":555,"preapproval_id":"pre-1","status":"processed","last_modified":"2025-03-@day@T10:00:00Z",
                 "payment":{"id":999,"status":"approved"}}
                """,
                ("day", modified)), Encoding.UTF8, "application/json"),
        });

        await service.HandleNotificationAsync("authorized_payment", "updated", "555", "{}", default);
        modified = 11;
        await service.HandleNotificationAsync("authorized_payment", "updated", "555", "{}", default);

        Assert.Equal(1, await _db.NewContext().SubscriptionInvoices.CountAsync());
    }


    // =======================================================================
    // Checkout directo (POST /preapproval) — el arreglo del "pago pendiente"
    // =======================================================================

    [Fact]
    public async Task El_checkout_crea_el_preapproval_con_nuestra_referencia_y_el_mail_del_pagador()
    {
        RouteMercadoPago();
        var user = CreateUser();

        var result = await Service().StartCheckoutAsync(user, Context(), null, null, default);

        var create = _http.Requests.Single(request =>
            request.Method == HttpMethod.Post && request.Uri.AbsolutePath.EndsWith("/preapproval"));

        // external_reference es LO que hace que la notificación posterior encuentre esta
        // fila. Sin él, el único vínculo es el mail de la cuenta de Mercado Pago del
        // pagador, que muy seguido no es con el que se logueó acá — y ahí es donde una
        // suscripción realmente pagada se queda para siempre en "pendiente".
        Assert.Contains(result.SubscriptionId.ToString(), create.Body);
        Assert.Contains("\"payer_email\":\"pagador@example.com\"", create.Body);
        Assert.Contains("\"status\":\"pending\"", create.Body);
        // Sin card_token_id: ese es el flujo "authorized", el que devuelve
        // "Card token service not found" cuando el token se generó en otro lado.
        Assert.DoesNotContain("card_token_id", create.Body);
    }

    [Fact]
    public async Task TestPayerEmail_reemplaza_al_mail_del_usuario_sin_romper_el_vinculo()
    {
        // Mercado Pago rechaza un preapproval cuyo pagador y cobrador no sean los dos
        // reales o los dos de prueba, y el mail de un comprador de prueba es un
        // @testuser.com con el que no se puede entrar por Google. Sin esta opción el
        // checkout no se puede ejercitar entero contra un vendedor de prueba.
        RouteMercadoPago();
        var options = new MercadoPagoOptions
        {
            AccessToken = "TEST-1",
            TestPayerEmail = "test_user_9999@testuser.com",
        };
        var user = CreateUser();

        var result = await Service(options).StartCheckoutAsync(user, Context(), null, null, default);

        var create = _http.Requests.Single(request =>
            request.Method == HttpMethod.Post && request.Uri.AbsolutePath.EndsWith("/preapproval"));

        Assert.Contains("test_user_9999@testuser.com", create.Body);
        Assert.DoesNotContain(user.Email, create.Body);

        // Lo que importa: cambiar el mail no desengancha nada. El vínculo real es el
        // external_reference y el id que vuelve, los dos guardados antes del redirect.
        Assert.Contains(result.SubscriptionId.ToString(), create.Body);
        Assert.Equal("pre-1", (await _db.NewContext().Subscriptions.SingleAsync()).ExternalSubscriptionId);
    }

    [Fact]
    public async Task El_trial_viaja_en_el_preapproval_de_cada_pagador()
    {
        RouteMercadoPago();

        await Service().StartCheckoutAsync(CreateUser(), Context(), null, null, default);

        var create = _http.Requests.Single(request =>
            request.Method == HttpMethod.Post && request.Uri.AbsolutePath.EndsWith("/preapproval"));

        Assert.Contains("free_trial", create.Body);
    }

    [Fact]
    public async Task Sin_trial_disponible_el_preapproval_no_lleva_free_trial()
    {
        RouteMercadoPago();

        await Service().StartCheckoutAsync(CreateUser(hasUsedTrial: true), Context(), null, null, default);

        var create = _http.Requests.Single(request =>
            request.Method == HttpMethod.Post && request.Uri.AbsolutePath.EndsWith("/preapproval"));

        // Nunca en null: un "free_trial": null se serializaría igual y Mercado Pago lo
        // rechaza. La clave directamente no está.
        Assert.DoesNotContain("free_trial", create.Body);
    }

    [Fact]
    public async Task Con_0_dias_de_prueba_el_checkout_cobra_directo_y_no_gasta_la_prueba()
    {
        RouteMercadoPago();
        var settings = new MercadoPagoOptions { AccessToken = "TEST-123", Plan = { TrialFrequencyDays = 0 } };
        var user = CreateUser();

        var result = await Service(settings).StartCheckoutAsync(user, Context(), null, null, default);

        var create = _http.Requests.Single(request =>
            request.Method == HttpMethod.Post && request.Uri.AbsolutePath.EndsWith("/preapproval"));
        Assert.DoesNotContain("free_trial", create.Body);
        Assert.False(result.TrialApplied);
        Assert.Null(result.TrialDeniedReason);

        await using var fresh = _db.NewContext();
        Assert.False((await fresh.Subscriptions.SingleAsync()).TrialWasApplied);
        // La prueba sigue sin usar: si después se vuelve a ofrecer, esta cuenta la tiene.
        Assert.False((await fresh.Users.SingleAsync(candidate => candidate.Id == user.Id)).HasUsedTrial);
        Assert.Empty(fresh.TrialClaims);
    }

    [Fact]
    public async Task Un_checkout_a_medias_se_retoma_en_vez_de_duplicarse()
    {
        // Dos checkouts abiertos a la vez son dos suscripciones autorizables — o sea, el
        // riesgo de dos cobros mensuales por la misma cuenta.
        RouteMercadoPago();
        var service = Service();
        var user = CreateUser();

        var first = await service.StartCheckoutAsync(user, Context(), null, null, default);
        var second = await service.StartCheckoutAsync(user, Context(), null, null, default);

        Assert.True(second.Resumed);
        Assert.Equal(first.SubscriptionId, second.SubscriptionId);
        Assert.Equal(first.RedirectUrl, second.RedirectUrl);
        Assert.Equal(1, await _db.NewContext().Subscriptions.CountAsync());
    }

    [Fact]
    public async Task Un_checkout_viejo_no_se_retoma()
    {
        RouteMercadoPago();
        var user = CreateUser(subscriptions: new Subscription
        {
            Status = "pendiente",
            CheckoutUrl = "https://mp.test/viejo",
            CreatedAtUtc = DateTime.UtcNow.AddDays(-30),
        });

        var result = await Service().StartCheckoutAsync(user, Context(), null, null, default);

        Assert.False(result.Resumed);
        Assert.Equal("https://mp.test/subscribe/pre-1", result.RedirectUrl);
    }

    // =======================================================================
    // Mail del pagador
    // =======================================================================
    //
    // Mercado Pago solo deja autorizar el preapproval a la cuenta cuyo mail es el
    // payer_email ("Tu e-mail no coincide con el de la suscripción"), y ese mail muchas
    // veces no es el de Google con el que la persona entró acá. Por eso se elige en la
    // tarjeta del plan y queda guardado en cada intento.

    private CapturedRequest CreatePreapprovalRequest() =>
        _http.Requests.Single(request =>
            request.Method == HttpMethod.Post && request.Uri.AbsolutePath.EndsWith("/preapproval"));

    [Fact]
    public async Task El_mail_elegido_viaja_como_payer_email_y_queda_en_la_fila()
    {
        RouteMercadoPago();
        var user = CreateUser();

        await Service().StartCheckoutAsync(user, Context(), null, "  Otra.Cuenta@Hotmail.com ", default);

        // Normalizado: Mercado Pago no distingue mayúsculas, y comparar contra la fila
        // después (para retomar o reemplazar) tiene que dar lo mismo que dio acá.
        Assert.Contains("\"payer_email\":\"otra.cuenta@hotmail.com\"", CreatePreapprovalRequest().Body);
        Assert.DoesNotContain(user.Email, CreatePreapprovalRequest().Body);
        Assert.Equal("otra.cuenta@hotmail.com", (await _db.NewContext().Subscriptions.SingleAsync()).PayerEmail);
    }

    [Fact]
    public async Task Sin_mail_elegido_se_usa_el_guardado_en_la_cuenta_y_tambien_queda_en_la_fila()
    {
        RouteMercadoPago();
        var user = CreateUser();

        await Service().StartCheckoutAsync(user, Context(), null, null, default);

        // El de Google no viaja: el mail de la cuenta de Mercado Pago es otro dato, y el que la
        // persona ya dijo es el que vale.
        Assert.Contains("\"payer_email\":\"pagador@example.com\"", CreatePreapprovalRequest().Body);
        Assert.DoesNotContain(user.Email, CreatePreapprovalRequest().Body);
        Assert.Equal("pagador@example.com", (await _db.NewContext().Subscriptions.SingleAsync()).PayerEmail);
    }

    [Fact]
    public async Task Sin_mail_elegido_ni_guardado_no_abre_nada_en_vez_de_usar_el_de_Google()
    {
        // El de Google es una mala suposición: muchas veces no es el de Mercado Pago, y un
        // checkout abierto para él lo rebota Mercado Pago en su propia página sin avisarnos.
        RouteMercadoPago();
        var user = CreateUserWithoutMercadoPagoEmail();

        var error = await Assert.ThrowsAsync<SubscriptionConflictException>(() =>
            Service().StartCheckoutAsync(user, Context(), "device-abc", null, default));

        Assert.Equal("payer_email_required", error.Code);
        Assert.Empty(_http.Requests);
        var reread = _db.NewContext();
        Assert.Equal(0, await reread.Subscriptions.CountAsync());
        // Tampoco quema la semana gratis: no llegó a abrirse nada.
        Assert.Equal(0, await reread.TrialClaims.CountAsync());
    }

    [Fact]
    public async Task El_mail_elegido_queda_guardado_en_la_cuenta_para_la_proxima_vez()
    {
        RouteMercadoPago();
        var user = CreateUserWithoutMercadoPagoEmail();

        await Service().StartCheckoutAsync(user, Context(), null, "  Otra.Cuenta@Hotmail.com ", default);

        Assert.Equal("otra.cuenta@hotmail.com", (await _db.NewContext().Users.SingleAsync()).MercadoPagoEmail);
    }

    [Fact]
    public async Task Un_mail_nuevo_reemplaza_al_guardado()
    {
        // Quien se equivocó la primera vez lo corrige con "Cambiar": el siguiente checkout ya
        // sale para el bueno, sin volver a preguntar.
        RouteMercadoPago();
        var user = CreateUser();

        await Service().StartCheckoutAsync(user, Context(), null, "otra@hotmail.com", default);

        Assert.Equal("otra@hotmail.com", (await _db.NewContext().Users.SingleAsync()).MercadoPagoEmail);
    }

    [Fact]
    public async Task Si_Mercado_Pago_no_abre_el_checkout_el_mail_no_queda_guardado()
    {
        _http.Route(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent(
                """{"message":"Both payer and collector must be real or test users","status":400}""",
                Encoding.UTF8,
                "application/json"),
        });
        var user = CreateUserWithoutMercadoPagoEmail();

        await Assert.ThrowsAsync<MercadoPagoException>(() =>
            Service().StartCheckoutAsync(user, Context(), null, "vendedora@example.com", default));

        Assert.Null((await _db.NewContext().Users.SingleAsync()).MercadoPagoEmail);
    }

    [Fact]
    public async Task Retomar_con_el_mismo_mail_tambien_lo_guarda_en_la_cuenta()
    {
        // Un intento de antes de que el mail se guardara: su link ya está abierto para ese mail,
        // y escribirlo de nuevo es la persona diciendo que esa es su cuenta.
        RouteMercadoPago();
        var user = CreateUserWithoutMercadoPagoEmail(new Subscription
        {
            Status = "pendiente",
            ExternalSubscriptionId = "pre-1",
            CheckoutUrl = "https://mp.test/subscribe/pre-1",
            PayerEmail = "ana@gmail.com",
        });

        var result = await Service().StartCheckoutAsync(user, Context(), null, "ANA@gmail.com", default);

        Assert.True(result.Resumed);
        Assert.Equal("ana@gmail.com", (await _db.NewContext().Users.SingleAsync()).MercadoPagoEmail);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_checkout_de_antes_de_guardar_el_mail_se_considera_abierto_para_el_de_la_cuenta(bool withTestPayer)
    {
        // Esa fila no tiene PayerEmail: se abrió cuando el checkout todavía usaba el mail con el
        // que la persona había entrado (o el del comprador de prueba), y retomarla con ese mismo
        // mail no abre otro.
        RouteMercadoPago();
        var options = new MercadoPagoOptions
        {
            AccessToken = "TEST-1",
            TestPayerEmail = withTestPayer ? "test_user_9999@testuser.com" : string.Empty,
        };
        var user = CreateUser(subscriptions: new Subscription
        {
            Status = "pendiente",
            ExternalSubscriptionId = "pre-1",
            CheckoutUrl = "https://mp.test/subscribe/pre-1",
        });

        var result = await Service(options).StartCheckoutAsync(user, Context(), null, withTestPayer ? null : user.Email, default);

        Assert.True(result.Resumed);
        Assert.Equal(1, await _db.NewContext().Subscriptions.CountAsync());
    }

    [Fact]
    public async Task Con_TestPayerEmail_el_mail_elegido_no_se_guarda_en_la_cuenta()
    {
        // El mail de un comprador de prueba no puede terminar siendo el de una persona real.
        RouteMercadoPago();
        var options = new MercadoPagoOptions { AccessToken = "TEST-1", TestPayerEmail = "test_user_9999@testuser.com" };
        var user = CreateUserWithoutMercadoPagoEmail();

        await Service(options).StartCheckoutAsync(user, Context(), null, "otra@hotmail.com", default);

        Assert.Null((await _db.NewContext().Users.SingleAsync()).MercadoPagoEmail);
    }

    [Fact]
    public async Task Con_TestPayerEmail_el_checkout_abre_sin_pedir_ningun_mail()
    {
        RouteMercadoPago();
        var options = new MercadoPagoOptions { AccessToken = "TEST-1", TestPayerEmail = "test_user_9999@testuser.com" };
        var user = CreateUserWithoutMercadoPagoEmail();

        await Service(options).StartCheckoutAsync(user, Context(), null, null, default);

        Assert.Contains("test_user_9999@testuser.com", CreatePreapprovalRequest().Body);
    }

    [Fact]
    public async Task Una_cuenta_que_ya_corrio_una_suscripcion_la_reabre_con_el_mail_de_esa_suscripcion()
    {
        // Las que pagaron antes de que el mail se guardara no ven el cartel: el de esa
        // suscripción ya demostró que anda.
        RouteMercadoPago();
        var user = CreateUserWithoutMercadoPagoEmail(new Subscription
        {
            Status = "cancelada",
            PayerEmail = "vieja@hotmail.com",
            LastPaymentAtUtc = DateTime.UtcNow.AddDays(-60),
            NextBillingAtUtc = DateTime.UtcNow.AddDays(-30),
        });

        await Service().StartCheckoutAsync(user, Context(), null, null, default);

        Assert.Contains("\"payer_email\":\"vieja@hotmail.com\"", CreatePreapprovalRequest().Body);
    }

    [Fact]
    public void KnownPayerEmail_prefiere_el_guardado_sobre_el_de_una_suscripcion()
    {
        var user = new User { Email = "google@example.com", MercadoPagoEmail = "guardado@hotmail.com" };
        user.Subscriptions.Add(new Subscription { PayerEmail = "vieja@hotmail.com", LastPaymentAtUtc = DateTime.UtcNow.AddDays(-40) });

        Assert.Equal("guardado@hotmail.com", SubscriptionService.KnownPayerEmail(user));
    }

    [Fact]
    public void KnownPayerEmail_sin_guardado_usa_el_de_la_ultima_suscripcion_que_corrio()
    {
        var user = new User { Email = "google@example.com" };
        user.Subscriptions.Add(new Subscription
        {
            PayerEmail = "primera@hotmail.com",
            LastPaymentAtUtc = DateTime.UtcNow.AddDays(-90),
            CreatedAtUtc = DateTime.UtcNow.AddDays(-100),
        });
        user.Subscriptions.Add(new Subscription
        {
            PayerEmail = "segunda@hotmail.com",
            TrialEndsAtUtc = DateTime.UtcNow.AddDays(-20),
            CreatedAtUtc = DateTime.UtcNow.AddDays(-27),
        });

        Assert.Equal("segunda@hotmail.com", SubscriptionService.KnownPayerEmail(user));
    }

    [Fact]
    public void KnownPayerEmail_no_cree_en_lo_que_nunca_se_verifico()
    {
        // Un intento que nunca cobró ni empezó la prueba puede traer el mail de Google que nadie
        // revisó (los de antes de que se preguntara); una fila simulada no tiene pagador, y una
        // sin mail no dice nada.
        var user = new User { Email = "google@example.com" };
        user.Subscriptions.Add(new Subscription { Status = "pendiente", PayerEmail = "google@example.com" });
        user.Subscriptions.Add(new Subscription { PayerEmail = "simulada@example.com", IsDevSimulated = true, LastPaymentAtUtc = DateTime.UtcNow });
        user.Subscriptions.Add(new Subscription { PayerEmail = " ", LastPaymentAtUtc = DateTime.UtcNow });

        Assert.Null(SubscriptionService.KnownPayerEmail(user));
    }

    [Fact]
    public async Task TestPayerEmail_gana_tambien_sobre_el_mail_elegido()
    {
        // Contra un vendedor de prueba no hay otro pagador que Mercado Pago acepte.
        RouteMercadoPago();
        var options = new MercadoPagoOptions { AccessToken = "TEST-1", TestPayerEmail = "test_user_9999@testuser.com" };

        await Service(options).StartCheckoutAsync(CreateUser(), Context(), null, "otra@hotmail.com", default);

        Assert.Contains("test_user_9999@testuser.com", CreatePreapprovalRequest().Body);
        Assert.DoesNotContain("otra@hotmail.com", CreatePreapprovalRequest().Body);
    }

    [Theory]
    [InlineData("no-es-un-mail")]
    [InlineData("ana@localhost")]
    [InlineData("ana @gmail.com")]
    public async Task Un_mail_invalido_no_abre_nada(string payerEmail)
    {
        RouteMercadoPago();
        var user = CreateUser();

        var error = await Assert.ThrowsAsync<SubscriptionConflictException>(() =>
            Service().StartCheckoutAsync(user, Context(), null, payerEmail, default));

        Assert.Equal("invalid_payer_email", error.Code);
        Assert.Empty(_http.Requests);
        Assert.Equal(0, await _db.NewContext().Subscriptions.CountAsync());
    }

    [Fact]
    public async Task El_mismo_mail_retoma_el_checkout_en_vez_de_abrir_otro()
    {
        RouteMercadoPago();
        var service = Service();
        var user = CreateUser();

        var first = await service.StartCheckoutAsync(user, Context(), null, "otra@hotmail.com", default);
        var second = await service.StartCheckoutAsync(user, Context(), null, "OTRA@hotmail.com", default);

        Assert.True(second.Resumed);
        Assert.Equal(first.SubscriptionId, second.SubscriptionId);
        Assert.Equal(1, await _db.NewContext().Subscriptions.CountAsync());
    }

    [Fact]
    public async Task Otro_mail_reemplaza_el_checkout_a_medias()
    {
        // Retomar no sirve: ese link es de la otra cuenta y Mercado Pago lo va a rebotar
        // siempre. Se cancela allá antes de abrir el nuevo, para que nunca haya dos
        // preapprovals autorizables a la vez.
        RouteMercadoPago();
        var service = Service();
        var user = CreateUser();

        var first = await service.StartCheckoutAsync(user, Context(), "device-abc", null, default);
        var second = await service.StartCheckoutAsync(user, Context(), "device-abc", "otra@hotmail.com", default);

        Assert.False(second.Resumed);
        Assert.NotEqual(first.SubscriptionId, second.SubscriptionId);

        var cancel = _http.Requests.Single(request => request.Method == HttpMethod.Put);
        Assert.EndsWith("/preapproval/pre-1", cancel.Uri.AbsolutePath);
        Assert.Contains("\"status\":\"cancelled\"", cancel.Body);

        var reread = _db.NewContext();
        var previous = await reread.Subscriptions.SingleAsync(item => item.Id == first.SubscriptionId);
        Assert.Equal("cancelada", previous.Status);
        Assert.Null(previous.CheckoutUrl);
        Assert.Equal("otra@hotmail.com", (await reread.Subscriptions.SingleAsync(item => item.Id == second.SubscriptionId)).PayerEmail);
        Assert.Contains(await reread.SubscriptionEvents.ToListAsync(), item => item.Action == "payer_email_changed");
    }

    [Fact]
    public async Task Cambiar_de_mail_no_le_cuesta_la_semana_gratis()
    {
        // La semana se quemó al abrir el primer checkout, que nadie llegó a pagar. Sin
        // devolverla, corregir el mail dejaría a la persona sin prueba gratis.
        RouteMercadoPago();
        var service = Service();
        var user = CreateUser();

        await service.StartCheckoutAsync(user, Context(), "device-abc", null, default);
        var second = await service.StartCheckoutAsync(user, Context(), "device-abc", "otra@hotmail.com", default);

        Assert.True(second.TrialApplied);
        Assert.Contains("free_trial", _http.Requests.Where(request => request.Method == HttpMethod.Post).Last().Body);

        var reread = _db.NewContext();
        var claim = await reread.TrialClaims.SingleAsync();
        Assert.Equal(second.SubscriptionId, claim.SubscriptionId);
    }

    [Fact]
    public async Task Si_Mercado_Pago_no_cancela_el_anterior_no_se_abre_otro()
    {
        var user = CreateUser(subscriptions: new Subscription
        {
            Status = "pendiente",
            ExternalSubscriptionId = "pre-1",
            CheckoutUrl = "https://mp.test/subscribe/pre-1",
            PayerEmail = "ana@gmail.com",
        });
        _http.Route(request => request.Method == HttpMethod.Put
            ? new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("{}") }
            : new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":"pre-2","status":"pending","init_point":"https://mp.test/subscribe/pre-2"}""", Encoding.UTF8, "application/json"),
            });

        await Assert.ThrowsAsync<MercadoPagoException>(() =>
            Service().StartCheckoutAsync(user, Context(), null, "otra@hotmail.com", default));

        Assert.DoesNotContain(_http.Requests, request => request.Method == HttpMethod.Post);
        var stored = await _db.NewContext().Subscriptions.SingleAsync();
        Assert.Equal("pendiente", stored.Status);
        Assert.Equal("https://mp.test/subscribe/pre-1", stored.CheckoutUrl);
    }

    [Fact]
    public async Task Un_pago_en_curso_no_se_reemplaza_por_otro_mail()
    {
        // Antes de decidir se vuelve a leer a Mercado Pago, y lo que contesta es lo mismo:
        // el cobro sigue en proceso. Leer está bien; cerrar ese checkout o abrir otro, no.
        RouteMercadoPago(payment: """{"id":9500,"status":"in_process","status_detail":"pending_contingency"}""");
        var user = CreateUser(subscriptions: new Subscription
        {
            Status = "pendiente",
            ExternalSubscriptionId = "pre-1",
            CheckoutUrl = "https://mp.test/subscribe/pre-1",
            PayerEmail = "ana@gmail.com",
            LastPaymentStatusDetail = "pending_contingency",
            LastPaymentStatus = "in_process",
        });
        _db.Context.SubscriptionInvoices.Add(new SubscriptionInvoice
        {
            SubscriptionId = user.Subscriptions.Single().Id,
            UserId = user.Id,
            ExternalPaymentId = "9500",
            ExternalTransactionId = "9500",
            Status = "pendiente",
            StatusDetail = "pending_contingency",
        });
        _db.Context.SaveChanges();

        var error = await Assert.ThrowsAsync<SubscriptionConflictException>(() =>
            Service().StartCheckoutAsync(user, Context(), null, "otra@hotmail.com", default));

        Assert.Equal("payment_in_progress", error.Code);
        Assert.DoesNotContain(_http.Requests, request => request.Method != HttpMethod.Get);
    }

    [Fact]
    public async Task El_webhook_vincula_por_el_mail_con_el_que_se_abrio_el_checkout()
    {
        var user = CreateUser(subscriptions: new Subscription { Status = "pendiente", PayerEmail = "otra@hotmail.com" });
        RouteMercadoPago(preapproval:
            """{"id":"pre-9","status":"authorized","payer_email":"Otra@Hotmail.com","last_modified":"2025-03-10T10:00:00Z"}""");

        await Service().HandleNotificationAsync("preapproval", "updated", "pre-9", "{}", default);

        Assert.Equal("pre-9", (await _db.NewContext().Subscriptions.SingleAsync()).ExternalSubscriptionId);
    }

    // =======================================================================
    // Notificaciones de pago (topic `payment`)
    // =======================================================================

    [Fact]
    public async Task Un_pago_aprobado_activa_una_suscripcion_pendiente()
    {
        // Este es el agujero que dejaba todo en "pendiente": el topic `payment` —el que la
        // documentación de Mercado Pago pide habilitar junto a los dos de suscripción— se
        // descartaba, y para un primer cobro suele ser la ÚNICA notificación que llega.
        CreateUser(subscriptions: new Subscription { Status = "pendiente", ExternalSubscriptionId = "pre-1" });
        RouteMercadoPago(
            payment: """
            {"id":9001,"status":"approved","status_detail":"accredited","operation_type":"recurring_payment",
             "date_approved":"2025-03-10T10:00:00Z","date_last_updated":"2025-03-10T10:00:00Z",
             "payment_method_id":"visa","card":{"last_four_digits":"6411"},
             "metadata":{"preapproval_id":"pre-1"}}
            """,
            preapproval: """{"id":"pre-1","status":"authorized","last_modified":"2025-03-10T10:00:00Z"}""");

        await Service().HandleNotificationAsync("payment", "payment.updated", "9001", "{}", default);

        var stored = await _db.NewContext().Subscriptions.SingleAsync();
        Assert.Equal("activa", stored.Status);
        Assert.Equal("visa ···· 6411", stored.PaymentMethodLabel);
        Assert.Null(stored.LastPaymentStatusDetail);
        Assert.NotNull(stored.LastPaymentAtUtc);
    }

    [Fact]
    public async Task Un_pago_en_proceso_guarda_el_motivo_para_poder_explicarlo()
    {
        CreateUser(subscriptions: new Subscription { Status = "pendiente", ExternalSubscriptionId = "pre-1" });
        RouteMercadoPago(
            payment: """
            {"id":9002,"status":"in_process","status_detail":"pending_contingency",
             "date_last_updated":"2025-03-10T10:00:00Z","metadata":{"preapproval_id":"pre-1"}}
            """,
            preapproval: """{"id":"pre-1","status":"pending","last_modified":"2025-03-10T10:00:00Z"}""");

        await Service().HandleNotificationAsync("payment", "payment.updated", "9002", "{}", default);

        var stored = await _db.NewContext().Subscriptions.SingleAsync();
        Assert.Equal("pendiente", stored.Status);
        // "Pendiente" a secas no le sirve a nadie; "lo está procesando Mercado Pago, hasta
        // 2 días hábiles" sí.
        Assert.Equal("pending_contingency", stored.LastPaymentStatusDetail);
        Assert.Equal("in_process", stored.LastPaymentStatus);
        Assert.True(SubscriptionAccessEvaluator.HasPaymentInFlight(stored));
    }

    [Fact]
    public async Task Una_tarjeta_pasada_de_su_limite_no_queda_como_procesando()
    {
        // `cc_amount_rate_limit_exceeded` no empieza con cc_rejected: leído por su
        // redacción figuraba "procesando" para siempre. El status del pago dice rejected.
        CreateUser(subscriptions: new Subscription { Status = "pendiente", ExternalSubscriptionId = "pre-1" });
        RouteMercadoPago(
            payment: """
            {"id":9003,"status":"rejected","status_detail":"cc_amount_rate_limit_exceeded",
             "date_last_updated":"2025-03-10T10:00:00Z","metadata":{"preapproval_id":"pre-1"}}
            """,
            preapproval: """{"id":"pre-1","status":"pending","last_modified":"2025-03-10T10:00:00Z"}""");

        await Service().HandleNotificationAsync("payment", "payment.updated", "9003", "{}", default);

        var stored = await _db.NewContext().Subscriptions.SingleAsync();
        Assert.Equal("rejected", stored.LastPaymentStatus);
        Assert.Equal(PaymentOutcomes.Declined, SubscriptionAccessEvaluator.DescribeLastPayment(stored));
        Assert.False(SubscriptionAccessEvaluator.HasPaymentInFlight(stored));
    }

    [Fact]
    public async Task Un_pago_rechazado_abre_la_ventana_de_gracia()
    {
        CreateUser(subscriptions: new Subscription
        {
            Status = "activa",
            ExternalSubscriptionId = "pre-1",
            NextBillingAtUtc = DateTime.UtcNow.AddDays(-1),
            LastPaymentAtUtc = DateTime.UtcNow.AddDays(-30),
        });
        RouteMercadoPago(
            payment: """
            {"id":9003,"status":"rejected","status_detail":"cc_rejected_insufficient_amount",
             "date_last_updated":"2025-03-10T10:00:00Z","metadata":{"preapproval_id":"pre-1"}}
            """,
            preapproval: """{"id":"pre-1","status":"authorized","last_modified":"2025-03-10T10:00:00Z"}""");

        await Service().HandleNotificationAsync("payment", "payment.updated", "9003", "{}", default);

        var stored = await _db.NewContext().Subscriptions.SingleAsync();
        Assert.Equal("cc_rejected_insufficient_amount", stored.LastPaymentStatusDetail);
        Assert.NotNull(stored.GraceEndsAtUtc);
    }

    [Fact]
    public async Task Una_tarjeta_rechazada_no_enciende_la_prueba_gratis()
    {
        // El caso que se veía en producción: Mercado Pago da la preapproval por
        // "authorized" apenas el pagador elige tarjeta, sin que el cobro haya salido.
        // Leer eso como un cliente nuevo encendía la semana gratis con una tarjeta que
        // acababa de rebotar.
        CreateUser(subscriptions: new Subscription { Status = "pendiente", ExternalSubscriptionId = "pre-1" });
        RouteMercadoPago(
            payment: """
            {"id":9010,"status":"rejected","status_detail":"cc_rejected_insufficient_amount",
             "date_last_updated":"2025-03-10T10:00:00Z","metadata":{"preapproval_id":"pre-1"}}
            """,
            preapproval: Json(
                """
                {"id":"pre-1","status":"authorized","last_modified":"2025-03-10T10:00:00Z",
                 "auto_recurring":{"free_trial":{"frequency":7,"frequency_type":"days"}},
                 "next_payment_date":"@trialEnd@"}
                """,
                ("trialEnd", DateTime.UtcNow.AddDays(7))));

        await Service().HandleNotificationAsync("payment", "payment.updated", "9010", "{}", default);

        var stored = await _db.NewContext().Subscriptions.SingleAsync();
        Assert.Equal("pendiente", stored.Status);
        Assert.Null(stored.TrialEndsAtUtc);
        Assert.Null(stored.GraceEndsAtUtc);
        Assert.False(SubscriptionAccessEvaluator.HasVipAccess(stored));
    }

    [Theory]
    // Las tarjetas de prueba de Mercado Pago, con el status_detail que devuelve cada una.
    [InlineData("rejected", "cc_rejected_other_reason")]              // OTHE
    [InlineData("in_process", "pending_contingency")]                 // CONT
    [InlineData("rejected", "cc_rejected_call_for_authorize")]        // CALL
    [InlineData("rejected", "cc_rejected_insufficient_amount")]       // FUND
    [InlineData("rejected", "cc_rejected_bad_filled_security_code")]  // SECU
    [InlineData("rejected", "cc_rejected_bad_filled_date")]           // EXPI
    [InlineData("rejected", "cc_rejected_bad_filled_other")]          // FORM
    public async Task Ninguna_tarjeta_que_no_pago_enciende_la_prueba(string status, string detail)
    {
        // CONT es el que más engaña: no es un rechazo sino un "todavía lo estoy pensando",
        // y la preapproval queda igual de "authorized" que con una tarjeta buena. Mientras
        // la plata no llegue tampoco empieza la semana gratis; si después lo aprueban, la
        // suscripción arranca sola con el mismo webhook.
        CreateUser(subscriptions: new Subscription { Status = "pendiente", ExternalSubscriptionId = "pre-1" });
        RouteMercadoPago(
            payment: Json(
                """
                {"id":9020,"status":"@status@","status_detail":"@detail@",
                 "date_last_updated":"2025-03-10T10:00:00Z","metadata":{"preapproval_id":"pre-1"}}
                """,
                ("status", status), ("detail", detail)),
            preapproval: Json(
                """
                {"id":"pre-1","status":"authorized","last_modified":"2025-03-10T10:00:00Z",
                 "auto_recurring":{"free_trial":{"frequency":7,"frequency_type":"days"}},
                 "next_payment_date":"@trialEnd@"}
                """,
                ("trialEnd", DateTime.UtcNow.AddDays(7))));

        await Service().HandleNotificationAsync("payment", "payment.updated", "9020", "{}", default);

        var stored = await _db.NewContext().Subscriptions.SingleAsync();
        Assert.NotEqual("trial", stored.Status);
        Assert.Null(stored.TrialEndsAtUtc);
        Assert.False(SubscriptionAccessEvaluator.HasVipAccess(stored));
    }

    [Fact]
    public async Task Una_prueba_que_nadie_pago_no_sobrevive_a_la_cancelacion()
    {
        // El estado en el que quedaron las cuentas antes del arreglo: la semana gratis
        // encendida por una tarjeta que rebotó y, al cancelar, ocho días de Pro que nadie
        // pagó — porque una fila cancelada conserva el acceso de lo que ya estaba pago. La
        // próxima sincronización tiene que apagarlo sola, sin tocar la base a mano.
        var user = CreateUser(subscriptions: new Subscription
        {
            Status = "cancelada",
            ExternalSubscriptionId = "pre-1",
            TrialEndsAtUtc = DateTime.UtcNow.AddDays(8),
            NextBillingAtUtc = DateTime.UtcNow.AddDays(8),
        });
        RouteMercadoPago(
            preapproval: """{"id":"pre-1","status":"cancelled","last_modified":"2025-03-10T10:00:00Z"}""",
            paymentsSearch: """
            {"results":[{"id":557,"preapproval_id":"pre-1","status":"rejected",
             "last_modified":"2025-03-10T10:00:00Z",
             "payment":{"id":1001,"status":"rejected","status_detail":"cc_rejected_other_reason"}}]}
            """,
            payment: """
            {"id":1001,"status":"rejected","status_detail":"cc_rejected_other_reason",
             "date_last_updated":"2025-03-10T10:00:00Z"}
            """);

        await Service().SyncAsync(user, default);

        var stored = await _db.NewContext().Subscriptions.SingleAsync();
        Assert.Null(stored.TrialEndsAtUtc);
        Assert.Null(stored.NextBillingAtUtc);
        Assert.False(SubscriptionAccessEvaluator.HasVipAccess(stored));
    }

    [Fact]
    public async Task Un_pago_demorado_que_al_final_se_acredita_enciende_la_cuenta()
    {
        // El CONT que termina bien. Mientras Mercado Pago lo piensa no hay Pro, y cuando
        // acredita la cuenta se enciende sola y conserva la semana gratis que la preapproval
        // sigue declarando — el cobro aprobado es la prueba de que la tarjeta servía.
        CreateUser(subscriptions: new Subscription { Status = "pendiente", ExternalSubscriptionId = "pre-1" });
        var service = Service();
        var preapproval = Json(
            """
            {"id":"pre-1","status":"authorized","last_modified":"2025-03-10T10:00:00Z",
             "auto_recurring":{"free_trial":{"frequency":7,"frequency_type":"days"}},
             "next_payment_date":"@trialEnd@"}
            """,
            ("trialEnd", DateTime.UtcNow.AddDays(7)));

        RouteMercadoPago(
            payment: """
            {"id":9301,"status":"in_process","status_detail":"pending_contingency",
             "date_last_updated":"2025-03-10T10:00:00Z","metadata":{"preapproval_id":"pre-1"}}
            """,
            preapproval: preapproval);
        await service.HandleNotificationAsync("payment", "payment.updated", "9301", "{}", default);

        var waiting = await _db.NewContext().Subscriptions.SingleAsync();
        Assert.Equal("pendiente", waiting.Status);
        Assert.False(SubscriptionAccessEvaluator.HasVipAccess(waiting));

        RouteMercadoPago(
            payment: """
            {"id":9301,"status":"approved","status_detail":"accredited",
             "date_approved":"2025-03-11T10:00:00Z","date_last_updated":"2025-03-11T10:00:00Z",
             "metadata":{"preapproval_id":"pre-1"}}
            """,
            preapproval: preapproval);
        await service.HandleNotificationAsync("payment", "payment.updated", "9301", "{}", default);

        var stored = await _db.NewContext().Subscriptions.SingleAsync();
        Assert.Equal("trial", stored.Status);
        Assert.NotNull(stored.TrialEndsAtUtc);
        Assert.NotNull(stored.LastPaymentAtUtc);
        Assert.True(SubscriptionAccessEvaluator.HasVipAccess(stored));
    }

    [Fact]
    public async Task Si_Mercado_Pago_no_lista_los_cobros_la_sincronizacion_sigue()
    {
        // Los cobros son un extra; el estado de la suscripción no. Cuando la búsqueda
        // fallaba, el sync moría antes de leer la preapproval y la cuenta se quedaba
        // congelada en lo último que hubiera escrito un webhook.
        var user = CreateUser(subscriptions: new Subscription
        {
            Status = "pendiente",
            ExternalSubscriptionId = "pre-1",
        });

        _http.Route(request => request.RequestUri!.AbsolutePath.Contains("/authorized_payments/search")
            ? new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent(
                    """{"message":"Invalid value for limit","status":400}""",
                    Encoding.UTF8,
                    "application/json"),
            }
            : new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"id":"pre-1","status":"cancelled","last_modified":"2025-03-10T10:00:00Z"}""",
                    Encoding.UTF8,
                    "application/json"),
            });

        await Service().SyncAsync(user, default);

        Assert.Equal("cancelada", (await _db.NewContext().Subscriptions.SingleAsync()).Status);
    }

    [Fact]
    public async Task El_webhook_de_la_preapproval_consulta_los_cobros_antes_de_decidir()
    {
        // El caso de produccion, visto en los logs: la unica notificacion que llega es
        // subscription_preapproval. Ninguna de payment, y todavia no corrio ningun sync,
        // asi que en la fila no hay ni motivo de rechazo ni factura. Antes este camino
        // decidia a ciegas con "authorized" — que Mercado Pago pone apenas el pagador
        // elige tarjeta — y regalaba la semana gratis a una tarjeta ya rechazada.
        CreateUser(subscriptions: new Subscription
        {
            Status = "pendiente",
            ExternalSubscriptionId = "pre-1",
        });

        RouteMercadoPago(
            preapproval: Json(
                """
                {"id":"pre-1","status":"authorized","last_modified":"2025-03-10T10:00:00Z",
                 "auto_recurring":{"free_trial":{"frequency":7,"frequency_type":"days"}},
                 "next_payment_date":"@trialEnd@"}
                """,
                ("trialEnd", DateTime.UtcNow.AddDays(7))),
            paymentsSearch: """
            {"results":[{"id":557,"preapproval_id":"pre-1","status":"rejected",
             "last_modified":"2025-03-10T10:00:00Z",
             "payment":{"id":1001,"status":"rejected","status_detail":"cc_rejected_other_reason"}}]}
            """,
            payment: """
            {"id":1001,"status":"rejected","status_detail":"cc_rejected_other_reason",
             "date_last_updated":"2025-03-10T10:00:00Z"}
            """);

        await Service().HandleNotificationAsync("subscription_preapproval", "updated", "pre-1", "{}", default);

        var stored = await _db.NewContext().Subscriptions.SingleAsync();
        Assert.Equal("pendiente", stored.Status);
        Assert.Null(stored.TrialEndsAtUtc);
        Assert.False(SubscriptionAccessEvaluator.HasVipAccess(stored));

        // El cobro rechazado tambien queda en el historial: es la misma notificacion la
        // que lo trajo, y la pantalla lo lista desde ahi.
        Assert.Contains(
            await _db.NewContext().SubscriptionInvoices.ToListAsync(),
            invoice => invoice.Status == "rechazado");
    }

    [Fact]
    public async Task Una_suscripcion_que_nunca_cobro_no_se_queda_con_la_fecha_de_inicio()
    {
        // La fecha de inicio se escribia sin condicion, y el bloque que limpia el resto no
        // la tocaba. Quedaba una suscripcion "pendiente" declarando desde cuando esta
        // andando — la misma fecha que la tarjeta del plan mostraba sobre un pago que
        // nunca se completo.
        var user = CreateUser(subscriptions: new Subscription
        {
            Status = "pendiente",
            ExternalSubscriptionId = "pre-1",
            SubscriptionStartsAtUtc = DateTime.UtcNow.AddDays(-1),
        });
        _db.Context.SubscriptionInvoices.Add(new SubscriptionInvoice
        {
            SubscriptionId = user.Subscriptions.Single().Id,
            UserId = user.Id,
            ExternalPaymentId = "9400",
            ExternalTransactionId = "9400",
            Status = "rechazado",
            StatusDetail = "cc_rejected_other_reason",
        });
        _db.Context.SaveChanges();
        RouteMercadoPago(preapproval: """{"id":"pre-1","status":"authorized","last_modified":"2025-03-10T10:00:00Z"}""");

        await Service().HandleNotificationAsync("subscription_preapproval", "updated", "pre-1", "{}", default);

        Assert.Null((await _db.NewContext().Subscriptions.SingleAsync()).SubscriptionStartsAtUtc);
    }

    [Fact]
    public async Task Una_factura_rechazada_basta_para_no_dar_la_prueba()
    {
        // El webhook de la preapproval puede llegar solo, sin que el motivo del rechazo
        // esté escrito en la fila: o nunca se guardó, o lo limpió una sincronización que no
        // encontró nada pendiente. La factura rechazada sigue ahí, y es la misma fila que
        // la pantalla lista en "Historial de pagos" — si no contara, la cuenta terminaría
        // diciendo dos cosas distintas sobre la misma plata.
        var user = CreateUser(subscriptions: new Subscription
        {
            Status = "pendiente",
            ExternalSubscriptionId = "pre-1",
        });

        _db.Context.SubscriptionInvoices.Add(new SubscriptionInvoice
        {
            SubscriptionId = user.Subscriptions.Single().Id,
            UserId = user.Id,
            ExternalPaymentId = "9200",
            ExternalTransactionId = "9200",
            Status = "rechazado",
            StatusDetail = "cc_rejected_other_reason",
        });
        _db.Context.SaveChanges();

        RouteMercadoPago(preapproval: Json(
            """
            {"id":"pre-1","status":"authorized","last_modified":"2025-03-10T10:00:00Z",
             "auto_recurring":{"free_trial":{"frequency":7,"frequency_type":"days"}},
             "next_payment_date":"@trialEnd@"}
            """,
            ("trialEnd", DateTime.UtcNow.AddDays(7))));

        await Service().HandleNotificationAsync("subscription_preapproval", "updated", "pre-1", "{}", default);

        var stored = await _db.NewContext().Subscriptions.SingleAsync();
        Assert.Equal("pendiente", stored.Status);
        Assert.Null(stored.TrialEndsAtUtc);
        Assert.False(SubscriptionAccessEvaluator.HasVipAccess(stored));
    }

    [Fact]
    public async Task Cada_intento_de_pago_queda_en_el_historial_con_su_motivo()
    {
        // "Historial de pagos" cuenta todos los intentos, no sólo los que salieron bien: el
        // rechazado con su motivo es justamente el que alguien va a buscar cuando la
        // tarjeta no le anduvo.
        CreateUser(subscriptions: new Subscription { Status = "pendiente", ExternalSubscriptionId = "pre-1" });
        var service = Service();

        RouteMercadoPago(
            payment: """
            {"id":9101,"status":"rejected","status_detail":"cc_rejected_insufficient_amount",
             "date_last_updated":"2025-03-10T10:00:00Z","metadata":{"preapproval_id":"pre-1"}}
            """,
            preapproval: """{"id":"pre-1","status":"pending","last_modified":"2025-03-10T10:00:00Z"}""");
        await service.HandleNotificationAsync("payment", "payment.updated", "9101", "{}", default);

        RouteMercadoPago(
            payment: """
            {"id":9102,"status":"approved","status_detail":"accredited","transaction_amount":7800,
             "date_approved":"2025-03-11T10:00:00Z","date_last_updated":"2025-03-11T10:00:00Z",
             "metadata":{"preapproval_id":"pre-1"}}
            """,
            preapproval: """{"id":"pre-1","status":"authorized","last_modified":"2025-03-11T10:00:00Z"}""");
        await service.HandleNotificationAsync("payment", "payment.updated", "9102", "{}", default);

        var invoices = await _db.NewContext().SubscriptionInvoices.ToListAsync();
        Assert.Equal(2, invoices.Count);

        var rejected = invoices.Single(invoice => invoice.ExternalPaymentId == "9101");
        Assert.Equal("rechazado", rejected.Status);
        Assert.Equal("cc_rejected_insufficient_amount", rejected.StatusDetail);
        Assert.Equal("aprobado", invoices.Single(invoice => invoice.ExternalPaymentId == "9102").Status);
    }

    [Fact]
    public async Task Al_volver_a_la_pantalla_la_prueba_sigue_sin_encenderse()
    {
        // La otra mitad del mismo agujero. Aunque el rechazo ya esté registrado, cada
        // sincronización vuelve a leer la preapproval, que sigue diciendo "authorized"
        // por días: sin esto, volver a la pantalla devolvía la semana gratis.
        var user = CreateUser(subscriptions: new Subscription
        {
            Status = "pendiente",
            ExternalSubscriptionId = "pre-1",
        });
        RouteMercadoPago(
            preapproval: Json(
                """
                {"id":"pre-1","status":"authorized","last_modified":"2025-03-10T10:00:00Z",
                 "auto_recurring":{"free_trial":{"frequency":7,"frequency_type":"days"}},
                 "next_payment_date":"@trialEnd@"}
                """,
                ("trialEnd", DateTime.UtcNow.AddDays(7))),
            // El rechazo entra por donde entra en producción: el cobro que Mercado Pago
            // lista para esta suscripción, que es lo que deja la factura rechazada.
            paymentsSearch: """
            {"results":[{"id":556,"preapproval_id":"pre-1","status":"rejected",
             "last_modified":"2025-03-10T10:00:00Z",
             "payment":{"id":1000,"status":"rejected","status_detail":"cc_rejected_insufficient_amount"}}]}
            """,
            payment: """
            {"id":1000,"status":"rejected","status_detail":"cc_rejected_insufficient_amount",
             "date_last_updated":"2025-03-10T10:00:00Z"}
            """);

        await Service().SyncAsync(user, default);

        var stored = await _db.NewContext().Subscriptions.SingleAsync();
        Assert.Equal("pendiente", stored.Status);
        Assert.Null(stored.TrialEndsAtUtc);
        Assert.False(SubscriptionAccessEvaluator.HasVipAccess(stored));
    }

    [Fact]
    public async Task Un_pago_se_vincula_por_external_reference_cuando_no_hay_metadata()
    {
        var subscription = new Subscription { Status = "pendiente", ExternalSubscriptionId = "pre-1" };
        CreateUser(subscriptions: subscription);
        RouteMercadoPago(
            payment: Json(
                """
                {"id":9004,"status":"approved","status_detail":"accredited","external_reference":"@ref@",
                 "date_approved":"2025-03-10T10:00:00Z","date_last_updated":"2025-03-10T10:00:00Z"}
                """,
                ("ref", subscription.Id)),
            preapproval: """{"id":"pre-1","status":"authorized","last_modified":"2025-03-10T10:00:00Z"}""");

        await Service().HandleNotificationAsync("payment", "payment.updated", "9004", "{}", default);

        Assert.Equal("activa", (await _db.NewContext().Subscriptions.SingleAsync()).Status);
    }

    [Fact]
    public async Task Un_pago_ajeno_a_toda_suscripcion_se_ignora_sin_romper()
    {
        CreateUser();
        RouteMercadoPago(payment: """{"id":9005,"status":"approved","status_detail":"accredited"}""");

        await Service().HandleNotificationAsync("payment", "payment.updated", "9005", "{}", default);

        Assert.Equal(0, await _db.NewContext().SubscriptionEvents.CountAsync());
    }

    [Fact]
    public async Task Una_notificacion_de_pago_repetida_se_aplica_una_sola_vez()
    {
        CreateUser(subscriptions: new Subscription { Status = "pendiente", ExternalSubscriptionId = "pre-1" });
        RouteMercadoPago(
            payment: """
            {"id":9006,"status":"approved","status_detail":"accredited",
             "date_last_updated":"2025-03-10T10:00:00Z","metadata":{"preapproval_id":"pre-1"}}
            """,
            preapproval: """{"id":"pre-1","status":"authorized","last_modified":"2025-03-10T10:00:00Z"}""");
        var service = Service();

        await service.HandleNotificationAsync("payment", "payment.updated", "9006", "{}", default);
        await service.HandleNotificationAsync("payment", "payment.updated", "9006", "{}", default);

        Assert.Equal(1, await _db.NewContext().SubscriptionEvents.CountAsync(item => item.Topic == "payment"));
    }


    [Fact]
    public async Task La_clave_de_idempotencia_del_checkout_sale_de_nuestra_suscripcion()
    {
        // Un Guid nuevo por llamada no deduplica nada: si esta llamada expira DESPUÉS de
        // que Mercado Pago la aceptó, reintentar tiene que caer sobre el mismo preapproval
        // en vez de dejarle al pagador un segundo para autorizar.
        RouteMercadoPago();

        var result = await Service().StartCheckoutAsync(CreateUser(), Context(), null, null, default);

        var create = _http.Requests.Single(request =>
            request.Method == HttpMethod.Post && request.Uri.AbsolutePath.EndsWith("/preapproval"));

        Assert.Equal($"preapproval:{result.SubscriptionId}", create.Headers["X-Idempotency-Key"]);
    }

    [Fact]
    public async Task Un_pago_notificado_aparece_en_el_historial_de_cobros()
    {
        // Para un primer cobro, `payment` suele ser la única notificación que llega. Sin
        // esto la cuenta pasaba a "activa" con el historial de pagos vacío — justo la
        // pantalla que alguien abre para confirmar que le cobraron bien.
        CreateUser(subscriptions: new Subscription { Status = "pendiente", ExternalSubscriptionId = "pre-1" });
        RouteMercadoPago(
            payment: """
            {"id":9100,"status":"approved","status_detail":"accredited","transaction_amount":7800,
             "currency_id":"ARS","date_approved":"2025-03-10T10:00:00Z","date_last_updated":"2025-03-10T10:00:00Z",
             "payment_method_id":"visa","card":{"last_four_digits":"6411"},
             "metadata":{"preapproval_id":"pre-1"}}
            """,
            preapproval: """{"id":"pre-1","status":"authorized","last_modified":"2025-03-10T10:00:00Z"}""");

        await Service().HandleNotificationAsync("payment", "payment.updated", "9100", "{}", default);

        var invoice = await _db.NewContext().SubscriptionInvoices.SingleAsync();
        Assert.Equal("aprobado", invoice.Status);
        Assert.Equal(7800m, invoice.Amount);
        Assert.Equal("visa ···· 6411", invoice.PaymentMethodLabel);
        Assert.NotNull(invoice.PaidAtUtc);
    }

    [Fact]
    public async Task Un_pago_pendiente_queda_como_factura_pendiente_con_su_motivo()
    {
        CreateUser(subscriptions: new Subscription { Status = "pendiente", ExternalSubscriptionId = "pre-1" });
        RouteMercadoPago(
            payment: """
            {"id":9101,"status":"in_process","status_detail":"pending_contingency",
             "date_last_updated":"2025-03-10T10:00:00Z","metadata":{"preapproval_id":"pre-1"}}
            """,
            preapproval: """{"id":"pre-1","status":"pending","last_modified":"2025-03-10T10:00:00Z"}""");

        await Service().HandleNotificationAsync("payment", "payment.updated", "9101", "{}", default);

        var invoice = await _db.NewContext().SubscriptionInvoices.SingleAsync();
        // `in_process` es Mercado Pago decidiendo todavía, no un fracaso.
        Assert.Equal("pendiente", invoice.Status);
        Assert.Equal("pending_contingency", invoice.StatusDetail);
        Assert.Null(invoice.PaidAtUtc);
    }

    [Fact]
    public async Task El_mismo_cobro_por_los_dos_topicos_es_UNA_sola_linea()
    {
        // El mismo movimiento de plata llega con dos ids distintos: `payment` conoce el
        // pago, `subscription_authorized_payment` conoce el débito programado que lo
        // envuelve. Duplicarlo sería mostrarle a alguien dos cobros donde hubo uno.
        CreateUser(subscriptions: new Subscription { Status = "pendiente", ExternalSubscriptionId = "pre-1" });
        var service = Service();

        RouteMercadoPago(
            payment: """
            {"id":999,"status":"approved","status_detail":"accredited",
             "date_last_updated":"2025-03-10T10:00:00Z","metadata":{"preapproval_id":"pre-1"}}
            """,
            preapproval: """{"id":"pre-1","status":"authorized","last_modified":"2025-03-10T10:00:00Z"}""");
        await service.HandleNotificationAsync("payment", "payment.updated", "999", "{}", default);

        // Ahora el débito programado, con SU id (555) y el mismo pago adentro (999).
        RouteMercadoPago(authorizedPayment: """
            {"id":555,"preapproval_id":"pre-1","status":"processed","last_modified":"2025-03-10T11:00:00Z",
             "payment":{"id":999,"status":"approved","status_detail":"accredited"}}
            """);
        await service.HandleNotificationAsync("authorized_payment", "updated", "555", "{}", default);

        var invoice = await _db.NewContext().SubscriptionInvoices.SingleAsync();
        // La fila se adopta y se re-clava con el id del débito, no se duplica.
        Assert.Equal("555", invoice.ExternalPaymentId);
        Assert.Equal("999", invoice.ExternalTransactionId);
    }

    // =======================================================================
    // Cancelar, pausar, reanudar
    // =======================================================================

    [Fact]
    public async Task Cancelar_durante_la_prueba_promete_que_NO_se_cobra_nada()
    {
        RouteMercadoPago(preapproval: """{"id":"pre-1","status":"cancelled"}""");
        var user = CreateUser(subscriptions: new Subscription
        {
            Status = "trial",
            ExternalSubscriptionId = "pre-1",
            TrialEndsAtUtc = DateTime.UtcNow.AddDays(4),
            NextBillingAtUtc = DateTime.UtcNow.AddDays(4),
        });

        // Las dos mitades de una prueba de verdad: la tarjeta funcionó —su cobro de $0
        // está aprobado— y todavía no salió un peso. De ahí salen las dos afirmaciones de
        // abajo, y ninguna de las dos se puede hacer sobre un checkout que fue rechazado.
        AddApprovedInvoice(user.Subscriptions[0]);

        var result = await Service().CancelAsync(user, default);

        // El motor de Mercado Pago es el que agenda el primer débito: si el preapproval ya
        // no está cuando llega la fecha, el cobro no se intenta. Eso es más fuerte que
        // "te lo devolvemos", y por eso la pantalla puede decirlo.
        Assert.True(result.NothingWillBeCharged);
        Assert.NotNull(result.AccessUntilUtc);
    }

    [Fact]
    public async Task Cancelar_un_checkout_abandonado_lo_cierra_sin_llamar_a_Mercado_Pago()
    {
        var user = CreateUser(subscriptions: new Subscription
        {
            Status = "pendiente",
            CheckoutUrl = "https://mp.test/subscribe/pre-1",
        });

        var result = await Service().CancelAsync(user, default);

        Assert.Equal("cancelada", result.Status);
        Assert.Empty(_http.Requests);
        // El link deja de ofrecerse: si no, la pantalla seguiría invitando a terminar un
        // pago que el usuario acaba de descartar.
        Assert.Null((await _db.NewContext().Subscriptions.SingleAsync()).CheckoutUrl);
    }

    [Fact]
    public async Task Abandonar_un_checkout_DEVUELVE_la_semana_gratis()
    {
        // La semana se quema al abrir el checkout, no al convertir. Cancelar es la única
        // salida de un pago del que alguien se arrepintió, así que sin esto cerrar una
        // pestaña le costaría su única semana gratis sin haber usado ni un día.
        RouteMercadoPago();
        var service = Service();
        var user = CreateUser();

        await service.StartCheckoutAsync(user, Context(), "device-abc", null, default);
        // Se abre sin id externo: Mercado Pago nunca llegó a autorizar nada.
        user.Subscriptions[0].ExternalSubscriptionId = null;
        await _db.Context.SaveChangesAsync();

        await service.CancelAsync(user, default);

        var reread = _db.NewContext();
        Assert.False(await reread.Users.Where(item => item.Id == user.Id).Select(item => item.HasUsedTrial).SingleAsync());
        Assert.Equal(0, await reread.TrialClaims.CountAsync());
    }

    [Fact]
    public async Task Cancelar_una_prueba_que_arranco_de_verdad_no_devuelve_la_semana()
    {
        // Acá sí la usó, y el reintegro no es para esto. Lo que decide no es si la fila
        // estaba vinculada a Mercado Pago —una tarjeta rechazada también deja una fila
        // vinculada— sino si alguna vez hubo un cobro aprobado: con uno, la semana que
        // estuvo corriendo ya se consumió.
        RouteMercadoPago(preapproval: """{"id":"pre-1","status":"cancelled"}""");
        var user = CreateUser(subscriptions: new Subscription
        {
            Status = "trial",
            ExternalSubscriptionId = "pre-1",
            TrialWasApplied = true,
            TrialEndsAtUtc = DateTime.UtcNow.AddDays(3),
        });
        user.HasUsedTrial = true;
        _db.Context.TrialClaims.Add(new TrialClaim { UserId = user.Id, SubscriptionId = user.Subscriptions[0].Id });
        await _db.Context.SaveChangesAsync();
        AddApprovedInvoice(user.Subscriptions[0]);

        await Service().CancelAsync(user, default);

        var reread = _db.NewContext();
        Assert.True(await reread.Users.Where(item => item.Id == user.Id).Select(item => item.HasUsedTrial).SingleAsync());
        Assert.Equal(1, await reread.TrialClaims.CountAsync());
    }

    [Fact]
    public async Task Devolver_la_semana_no_borra_el_reclamo_de_otra_suscripcion()
    {
        // El registro tiene que sobrevivir: si no, abandonar un checkout nuevo limpiaría
        // la semana que la cuenta YA usó, y ahí sí se regalarían dos.
        var used = new Subscription
        {
            Status = "cancelada",
            TrialWasApplied = true,
            CreatedAtUtc = DateTime.UtcNow.AddMonths(-6),
        };
        var abandoned = new Subscription
        {
            Status = "pendiente",
            TrialWasApplied = true,
            CreatedAtUtc = DateTime.UtcNow,
        };

        var user = CreateUser(hasUsedTrial: true, subscriptions: [used, abandoned]);
        _db.Context.TrialClaims.Add(new TrialClaim { UserId = user.Id, SubscriptionId = used.Id });
        _db.Context.TrialClaims.Add(new TrialClaim { UserId = user.Id, SubscriptionId = abandoned.Id });
        await _db.Context.SaveChangesAsync();

        await Service().CancelAsync(user, default);

        var reread = _db.NewContext();
        Assert.True(await reread.Users.Where(item => item.Id == user.Id).Select(item => item.HasUsedTrial).SingleAsync());
        Assert.Equal(1, await reread.TrialClaims.CountAsync());
    }

    [Fact]
    public async Task Reanudar_vuelve_a_poner_la_suscripcion_en_marcha()
    {
        RouteMercadoPago(preapproval: """{"id":"pre-1","status":"authorized"}""", paymentsSearch: CobroAprobado);
        var user = CreateUser(subscriptions: new Subscription
        {
            Status = "pausada",
            ExternalSubscriptionId = "pre-1",
            PausedAtUtc = DateTime.UtcNow.AddDays(-3),
            NextBillingAtUtc = DateTime.UtcNow.AddDays(10),
            LastPaymentAtUtc = DateTime.UtcNow.AddDays(-20),
        });

        var result = await Service().ResumeAsync(user, default);

        Assert.Equal("activa", result.Status);
        Assert.Null(result.PausedAtUtc);
        Assert.Contains(_http.Requests, request => request.Method == HttpMethod.Put && request.Body!.Contains("authorized"));
    }

    [Fact]
    public async Task Solo_se_reanuda_lo_que_estaba_pausado()
    {
        var user = CreateUser(subscriptions: new Subscription
        {
            Status = "activa",
            ExternalSubscriptionId = "pre-1",
            NextBillingAtUtc = DateTime.UtcNow.AddDays(10),
        });

        var error = await Assert.ThrowsAsync<SubscriptionConflictException>(() => Service().ResumeAsync(user, default));

        Assert.Equal("not_paused", error.Code);
    }

    // =======================================================================
    // Reconciliación en segundo plano
    // =======================================================================

    [Fact]
    public async Task El_reconciliador_levanta_una_suscripcion_que_quedo_colgada()
    {
        // El webhook se pierde de maneras que no dejan rastro de este lado: el topic nunca
        // se habilitó en el panel, el secreto rotó, un deploy se comió la entrega. Todas
        // terminan igual: cobrada la tarjeta y la app diciendo "pendiente".
        CreateUser(subscriptions: new Subscription { Status = "pendiente", ExternalSubscriptionId = "pre-1" });
        RouteMercadoPago(
            preapproval: """{"id":"pre-1","status":"authorized","last_modified":"2025-03-10T10:00:00Z"}""",
            paymentsSearch: CobroAprobado);

        var changed = await Service().ReconcileAsync(10, default);

        Assert.Equal(1, changed);
        Assert.Equal("activa", (await _db.NewContext().Subscriptions.SingleAsync()).Status);
        Assert.Contains(await _db.NewContext().SubscriptionEvents.ToListAsync(), item => item.Topic == "reconcile");
    }

    [Fact]
    public async Task El_reconciliador_no_toca_lo_que_esta_tranquilo()
    {
        CreateUser(subscriptions: new Subscription
        {
            Status = "activa",
            ExternalSubscriptionId = "pre-1",
            NextBillingAtUtc = DateTime.UtcNow.AddDays(20),
        });
        RouteMercadoPago();

        Assert.Equal(0, await Service().ReconcileAsync(10, default));
        Assert.Empty(_http.Requests);
    }

    [Fact]
    public async Task El_reconciliador_abandona_un_checkout_lo_bastante_viejo()
    {
        // Alguien que cerró la pestaña hace una semana no es un pago en curso.
        CreateUser(subscriptions: new Subscription
        {
            Status = "pendiente",
            ExternalSubscriptionId = "pre-1",
            CreatedAtUtc = DateTime.UtcNow.AddDays(-7),
        });
        RouteMercadoPago();

        Assert.Equal(0, await Service().ReconcileAsync(10, default));
        Assert.Empty(_http.Requests);
    }

    [Fact]
    public async Task Un_cobro_en_curso_se_sigue_mirando_pasadas_las_48_horas()
    {
        // La tarjeta CONT deja el cobro en_process, y Mercado Pago dice hasta 2 días
        // hábiles para resolverlo — con un fin de semana de por medio eso pasa las 48
        // horas del checkout abandonado comun. La diferencia con el test de arriba es la
        // factura "pendiente" real: no es un checkout que nadie tocó, es uno que Mercado
        // Pago sigue procesando.
        var user = CreateUser(subscriptions: new Subscription
        {
            Status = "pendiente",
            ExternalSubscriptionId = "pre-1",
            CreatedAtUtc = DateTime.UtcNow.AddDays(-3),
        });
        _db.Context.SubscriptionInvoices.Add(new SubscriptionInvoice
        {
            SubscriptionId = user.Subscriptions.Single().Id,
            UserId = user.Id,
            ExternalPaymentId = "9301",
            ExternalTransactionId = "9301",
            Status = "pendiente",
            StatusDetail = "pending_contingency",
        });
        _db.Context.SaveChanges();
        RouteMercadoPago(preapproval: """{"id":"pre-1","status":"authorized","last_modified":"2025-03-10T10:00:00Z"}""");

        // El estado se queda en "pendiente" — nada se acreditó todavía, eso es correcto.
        // Lo que este test prueba es que se la sigue mirando en vez de saltarla.
        await Service().ReconcileAsync(10, default);

        Assert.NotEmpty(_http.Requests);
        Assert.NotNull((await _db.NewContext().Subscriptions.SingleAsync()).LastSyncedAtUtc);
    }

    [Fact]
    public async Task Un_cobro_en_curso_deja_de_mirarse_pasado_el_tope_absoluto()
    {
        // Cinco días de "todavía lo estamos pensando" ya no es una demora de Mercado Pago,
        // es una cuenta que necesita soporte, no otro poll cada 15 minutos para siempre.
        var user = CreateUser(subscriptions: new Subscription
        {
            Status = "pendiente",
            ExternalSubscriptionId = "pre-1",
            CreatedAtUtc = DateTime.UtcNow.AddDays(-6),
        });
        _db.Context.SubscriptionInvoices.Add(new SubscriptionInvoice
        {
            SubscriptionId = user.Subscriptions.Single().Id,
            UserId = user.Id,
            ExternalPaymentId = "9301",
            ExternalTransactionId = "9301",
            Status = "pendiente",
            StatusDetail = "pending_contingency",
        });
        _db.Context.SaveChanges();
        RouteMercadoPago();

        Assert.Equal(0, await Service().ReconcileAsync(10, default));
        Assert.Empty(_http.Requests);
    }

    [Fact]
    public async Task Sin_credenciales_el_reconciliador_no_hace_nada()
    {
        CreateUser(subscriptions: new Subscription { Status = "pendiente", ExternalSubscriptionId = "pre-1" });

        Assert.Equal(0, await Service(new MercadoPagoOptions { AccessToken = "" }).ReconcileAsync(10, default));
    }

    // =======================================================================
    // Historial
    // =======================================================================

    [Fact]
    public async Task Las_facturas_y_eventos_se_leen_por_usuario()
    {
        var user = CreateUser(subscriptions: new Subscription { Status = "activa", ExternalSubscriptionId = "pre-1" });
        var other = CreateUser();
        _db.Context.SubscriptionInvoices.Add(new SubscriptionInvoice
        {
            SubscriptionId = user.Subscriptions[0].Id,
            UserId = other.Id,
            ExternalPaymentId = "otro",
            Status = "aprobado",
        });
        await _db.Context.SaveChangesAsync();

        Assert.Empty(await Service().GetInvoicesAsync(user.Id, default));
        Assert.Single(await Service().GetInvoicesAsync(other.Id, default));
        Assert.Empty(await Service().GetEventsAsync(user.Id, default));
    }

    // =======================================================================
    // Lo que se vio en producción con las tarjetas de prueba
    //
    // Con semana gratis, Mercado Pago valida la tarjeta en el checkout y agenda el primer
    // débito para el día en que termina la semana: durante siete días no hay ningún cobro
    // que esperar. La validación no llega como débito de la suscripción ni como
    // notificación, y la búsqueda de pagos tarda minutos en mostrarla (o nunca la muestra).
    // =======================================================================

    private static string TrialPreapproval(string status = "authorized") => Json(
        """
        {"id":"pre-1","status":"@status@","last_modified":"2025-03-10T10:00:00Z","payment_method_id":"master",
         "auto_recurring":{"free_trial":{"frequency":7,"frequency_type":"days"}},
         "next_payment_date":"@trialEnd@"}
        """,
        ("status", status),
        ("trialEnd", DateTime.UtcNow.AddDays(7)));

    [Fact]
    public async Task APRO_con_semana_gratis_la_enciende_apenas_Mercado_Pago_la_autoriza()
    {
        // El caso de producción: "Tu prueba gratis comenzó" en Mercado Pago, y en la app
        // "Pago sin terminar · No se te cobró nada" con un "Comprar" abajo, para siempre.
        var user = CreateUser(subscriptions: new Subscription
        {
            Status = "pendiente",
            ExternalSubscriptionId = "pre-1",
            TrialWasApplied = true,
            CheckoutUrl = "https://mp.test/subscribe/pre-1",
        });
        RouteMercadoPago(preapproval: TrialPreapproval());

        await Service().SyncAsync(user, default);

        var stored = await _db.NewContext().Subscriptions.SingleAsync();
        Assert.Equal("trial", stored.Status);
        Assert.NotNull(stored.TrialEndsAtUtc);
        Assert.Null(stored.CheckoutUrl);
        Assert.Null(stored.LastPaymentAtUtc);
        Assert.True(SubscriptionAccessEvaluator.HasVipAccess(stored));
    }

    [Fact]
    public async Task Sin_semana_gratis_autorizada_y_sin_cobro_todavia_es_un_pago_en_curso()
    {
        // Entre que el pagador termina y llega el primer débito pasan segundos o minutos.
        // En ese rato no es "no pagaste": es "lo estamos confirmando".
        var user = CreateUser(subscriptions: new Subscription { Status = "pendiente", ExternalSubscriptionId = "pre-1" });
        RouteMercadoPago(preapproval: """{"id":"pre-1","status":"authorized","last_modified":"2025-03-10T10:00:00Z"}""");

        await Service().SyncAsync(user, default);

        var stored = await _db.NewContext().Subscriptions.SingleAsync();
        Assert.Equal("pendiente", stored.Status);
        Assert.Equal("authorized", stored.ProviderStatus);
        Assert.True(SubscriptionAccessEvaluator.HasPaymentInFlight(stored));
        Assert.False(SubscriptionAccessEvaluator.HasVipAccess(stored));
    }

    [Fact]
    public async Task No_se_abre_un_segundo_checkout_sobre_uno_que_Mercado_Pago_ya_autorizo()
    {
        // Lo que pasó tres veces seguidas: la prueba gratis quedaba "pendiente" acá, la
        // pantalla ofrecía "Comprar", y el segundo checkout era una segunda suscripción —
        // las dos se iban a cobrar. Antes de decidir se vuelve a leer a Mercado Pago, y ya
        // está andando.
        var user = CreateUser(subscriptions: new Subscription
        {
            Status = "pendiente",
            ExternalSubscriptionId = "pre-1",
            TrialWasApplied = true,
        });
        RouteMercadoPago(preapproval: TrialPreapproval());

        var error = await Assert.ThrowsAsync<SubscriptionConflictException>(() =>
            Service().StartCheckoutAsync(user, Context(), null, null, default));

        Assert.Equal("already_active", error.Code);
        Assert.DoesNotContain(_http.Requests, request => request.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task Con_el_primer_cobro_en_camino_tampoco_se_abre_otro()
    {
        var user = CreateUser(subscriptions: new Subscription { Status = "pendiente", ExternalSubscriptionId = "pre-1" });
        RouteMercadoPago(preapproval: """{"id":"pre-1","status":"authorized","last_modified":"2025-03-10T10:00:00Z"}""");

        var error = await Assert.ThrowsAsync<SubscriptionConflictException>(() =>
            Service().StartCheckoutAsync(user, Context(), null, null, default));

        Assert.Equal("payment_in_progress", error.Code);
        Assert.DoesNotContain(_http.Requests, request => request.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task Si_Mercado_Pago_cancelo_el_intento_rechazado_se_puede_volver_a_pagar_enseguida()
    {
        // Sin semana gratis, una tarjeta rechazada hace que Mercado Pago cancele la
        // preapproval. Si la fila todavía tenía su link, "Comprar" mandaba a ese link
        // muerto: "Esta suscripción no está disponible". Releyendo antes, se abre uno nuevo.
        var user = CreateUser(subscriptions: new Subscription
        {
            Status = "pendiente",
            ExternalSubscriptionId = "pre-1",
            CheckoutUrl = "https://mp.test/subscribe/pre-1",
            PayerEmail = "ana@gmail.com",
        });
        RouteMercadoPago(
            preapproval: """{"id":"pre-1","status":"cancelled","last_modified":"2025-03-10T10:00:00Z"}""",
            createdPreapproval: """{"id":"pre-2","status":"pending","init_point":"https://mp.test/subscribe/pre-2"}""");

        var result = await Service().StartCheckoutAsync(user, Context(), null, null, default);

        Assert.False(result.Resumed);
        Assert.Equal("https://mp.test/subscribe/pre-2", result.RedirectUrl);
    }

    [Fact]
    public async Task La_fecha_de_un_cobro_rechazado_no_cuenta_como_ultimo_pago()
    {
        // Mercado Pago pone last_charged_date también sobre un cobro que rechazó. Leído
        // como "último pago", la fila decía que se había cobrado algo y la cuenta pasaba a
        // "activa" con una tarjeta que rebotó.
        var user = CreateUser(subscriptions: new Subscription { Status = "pendiente", ExternalSubscriptionId = "pre-1" });
        RouteMercadoPago(
            preapproval: """
            {"id":"pre-1","status":"authorized","last_modified":"2025-03-10T10:00:00Z",
             "summarized":{"charged_quantity":0,"last_charged_date":"2025-03-10T10:00:00Z"}}
            """,
            paymentsSearch: CobroRechazado,
            payment: """{"id":998,"status":"rejected","status_detail":"cc_rejected_insufficient_amount"}""");

        await Service().SyncAsync(user, default);

        var stored = await _db.NewContext().Subscriptions.SingleAsync();
        Assert.Equal("pendiente", stored.Status);
        Assert.Null(stored.LastPaymentAtUtc);
        Assert.False(SubscriptionAccessEvaluator.HasVipAccess(stored));
        Assert.False(SubscriptionAccessEvaluator.HasPaymentInFlight(stored));
    }

    [Fact]
    public async Task Un_aviso_tardio_de_un_cobro_no_revive_una_suscripcion_cancelada()
    {
        // Visto en producción: el aviso de un cobro aprobado una hora antes llegó después de
        // cancelar y quitarle el Pro, y la volvió a poner "activa".
        var user = CreateUser(subscriptions: new Subscription
        {
            Status = "cancelada",
            ExternalSubscriptionId = "pre-1",
            CancelledAtUtc = DateTime.UtcNow.AddMinutes(-30),
            AccessRevokedAtUtc = DateTime.UtcNow.AddMinutes(-30),
        });
        RouteMercadoPago(authorizedPayment: """
            {"id":7033193994,"preapproval_id":"pre-1","status":"processed","last_modified":"2025-03-10T10:00:00Z",
             "payment":{"id":999,"status":"approved","status_detail":"accredited"}}
            """);

        await Service().HandleNotificationAsync("subscription_authorized_payment", "updated", "7033193994", "{}", default);

        var stored = await _db.NewContext().Subscriptions.SingleAsync();
        Assert.Equal("cancelada", stored.Status);
        Assert.False(SubscriptionAccessEvaluator.HasVipAccess(stored));
        Assert.Contains(await _db.NewContext().SubscriptionInvoices.ToListAsync(), invoice => invoice.Status == "aprobado");
        _ = user;
    }

    [Fact]
    public async Task Cancelar_una_semana_gratis_de_verdad_conserva_el_acceso_y_no_devuelve_la_semana()
    {
        // Lo prometido en pantalla: "conservás el acceso hasta esa fecha". Y la semana no
        // vuelve: si volviera, cancelar y suscribirse de nuevo daría semanas gratis sin fin.
        var user = CreateUser(hasUsedTrial: true, subscriptions: new Subscription
        {
            Status = "trial",
            ExternalSubscriptionId = "pre-1",
            TrialWasApplied = true,
            TrialStartsAtUtc = DateTime.UtcNow.AddDays(-1),
            TrialEndsAtUtc = DateTime.UtcNow.AddDays(6),
            NextBillingAtUtc = DateTime.UtcNow.AddDays(6),
        });
        _db.Context.TrialClaims.Add(new TrialClaim { UserId = user.Id, SubscriptionId = user.Subscriptions[0].Id });
        _db.Context.SaveChanges();
        RouteMercadoPago(preapproval: TrialPreapproval("cancelled"));

        var result = await Service().CancelAsync(user, default);

        Assert.True(result.NothingWillBeCharged);
        Assert.NotNull(result.AccessUntilUtc);
        var reread = _db.NewContext();
        Assert.True(SubscriptionAccessEvaluator.HasVipAccess(await reread.Subscriptions.SingleAsync()));
        Assert.True(await reread.Users.Where(item => item.Id == user.Id).Select(item => item.HasUsedTrial).SingleAsync());
        Assert.Equal(1, await reread.TrialClaims.CountAsync());
    }

    // =======================================================================
    // Tarjeta rechazada con semana gratis
    //
    // Visto en producción con OTHE y CALL: Mercado Pago valida la tarjeta con un pago que
    // no es un débito de la suscripción, y cuando lo rechaza cancela el intento sin dejar
    // nada más. Sin factura y sin status_detail, la pantalla no decía nada — y la semana
    // gratis quedaba gastada por una tarjeta que rebotó.
    // =======================================================================

    private User UsuarioConIntentoConPrueba(DateTime? createdAt = null)
    {
        var subscription = new Subscription
        {
            Status = "pendiente",
            ExternalSubscriptionId = "pre-1",
            TrialWasApplied = true,
            CheckoutUrl = "https://mp.test/subscribe/pre-1",
            CreatedAtUtc = createdAt ?? DateTime.UtcNow.AddMinutes(-2),
        };
        var user = CreateUser(hasUsedTrial: true, subscriptions: subscription);
        _db.Context.TrialClaims.Add(new TrialClaim { UserId = user.Id, SubscriptionId = subscription.Id });
        _db.Context.SaveChanges();
        return user;
    }

    [Fact]
    public async Task Si_Mercado_Pago_cancela_el_intento_con_prueba_se_dice_rechazado_y_vuelve_la_semana()
    {
        var user = UsuarioConIntentoConPrueba();
        RouteMercadoPago(preapproval: TrialPreapproval("cancelled"));

        await Service().SyncAsync(user, default);

        var reread = _db.NewContext();
        var stored = await reread.Subscriptions.SingleAsync();
        Assert.Equal("cancelada", stored.Status);
        Assert.Equal("declined", backend.Endpoints.SubscriptionResponse.PhaseOf(stored, hasAccess: false));
        Assert.Equal(SubscriptionService.CheckoutRefusedDetail, stored.LastPaymentStatusDetail);
        Assert.False(SubscriptionAccessEvaluator.HasVipAccess(stored));
        Assert.False(await reread.Users.Where(item => item.Id == user.Id).Select(item => item.HasUsedTrial).SingleAsync());
        Assert.Equal(0, await reread.TrialClaims.CountAsync());
    }

    [Fact]
    public async Task Descartar_el_intento_no_se_confunde_con_un_rechazo()
    {
        // Cuando el que cancela es la app — "Descartar este intento" — no hubo ninguna
        // tarjeta rechazada, y decir "Pago rechazado" sería inventarlo.
        var user = UsuarioConIntentoConPrueba();
        RouteMercadoPago(preapproval: TrialPreapproval("cancelled"));

        await Service().CancelAsync(user, default);

        var stored = await _db.NewContext().Subscriptions.SingleAsync();
        Assert.Equal("cancelada", stored.Status);
        Assert.Null(stored.LastPaymentStatusDetail);
        Assert.Equal("abandoned", backend.Endpoints.SubscriptionResponse.PhaseOf(stored, hasAccess: false));
    }

    [Fact]
    public async Task Un_intento_viejo_que_Mercado_Pago_cierra_no_se_lee_como_rechazo()
    {
        // Pasada la ventana de un checkout vivo, que Mercado Pago lo cierre es un link
        // vencido, no una tarjeta rechazada.
        var user = UsuarioConIntentoConPrueba(createdAt: DateTime.UtcNow.AddDays(-5));
        RouteMercadoPago(preapproval: TrialPreapproval("cancelled"));

        await Service().SyncAsync(user, default);

        var stored = await _db.NewContext().Subscriptions.SingleAsync();
        Assert.Equal("cancelada", stored.Status);
        Assert.Null(stored.LastPaymentStatusDetail);
    }

    [Fact]
    public async Task Un_sync_posterior_no_borra_el_rechazo_que_no_tenia_factura()
    {
        var user = UsuarioConIntentoConPrueba();
        RouteMercadoPago(preapproval: TrialPreapproval("cancelled"));
        await Service().SyncAsync(user, default);

        var again = await _db.NewContext().Users.Include(item => item.Subscriptions).SingleAsync(item => item.Id == user.Id);
        await Service().SyncAsync(again, default);

        var stored = await _db.NewContext().Subscriptions.SingleAsync();
        Assert.Equal(SubscriptionService.CheckoutRefusedDetail, stored.LastPaymentStatusDetail);
        Assert.Equal("declined", backend.Endpoints.SubscriptionResponse.PhaseOf(stored, hasAccess: false));
    }

    [Fact]
    public async Task Quitar_VIP_cancela_tambien_lo_que_Mercado_Pago_iba_a_cobrar_sin_haber_dado_nada()
    {
        // Las pruebas gratis que quedaron "pendientes" por el error de arriba seguían vivas
        // en Mercado Pago: "Quitar VIP" sólo miraba las que daban Pro, y esas se iban a
        // cobrar igual al terminar la semana.
        var user = CreateUser(subscriptions: new Subscription
        {
            Status = "pendiente",
            ExternalSubscriptionId = "pre-1",
            ProviderStatus = "authorized",
        });
        RouteMercadoPago(preapproval: """{"id":"pre-1","status":"cancelled","last_modified":"2025-03-10T10:00:00Z"}""");

        var cancelled = await Service().RevokeAccessAsync(user, default);

        Assert.Equal(["pre-1"], cancelled);
        Assert.Contains(_http.Requests, request => request.Method == HttpMethod.Put);
        Assert.Equal("cancelada", (await _db.NewContext().Subscriptions.SingleAsync()).Status);
    }
}
