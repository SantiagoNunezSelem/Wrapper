import { useId, useState } from 'react'
import { ApiError, startCheckout } from '../lib/api'
import { goToCheckout, prefersCheckoutWindow } from '../lib/checkoutWindow'
import { formatMoney, formatTrialLength, planOffersTrial } from '../lib/format'
import { isPlausibleEmail } from '../lib/payerEmail'
import { checkoutErrorMessage } from '../lib/paymentReasons'
import type { SubscriptionPlan } from '../types'
import { MailHelpButton } from './MailHelpButton'
import type { MailHelpCopy } from './mailHelpDialog'
import { PlanExamples, type PlanExamplesProps } from './PlanExamples'

export interface PlanPurchaseFlowCopy {
  planName: string
  perMonth: string
  planDurationLabel: string
  planDurationValue: string
  planAccessLabel: string
  planAccessValue: string
  trialToday: string
  trialTodayDetail: string
  trialFirstCharge: string
  trialCancelBefore: string
  checkoutHintWindow: string
  checkoutHintRedirect: string
  checkoutWindowWaiting: string
  checkoutWindowReopen: string
  planBenefitsLabel: string
  planBenefits: readonly string[]
  payerEmailLabel: string
  payerEmailChange: string
  payerEmailInputLabel: string
  payerEmailHint: string
  payerEmailInvalid: string
  payerEmailCancel: string
  /** The panel of the first purchase, while nobody has said yet which account pays. */
  payerEmailAskTitle: string
  payerEmailAskBody: string
  payerEmailAskPlaceholder: string
  payerEmailAskCta: string
  /** The «?» inside the address fields: what it says, and the video it opens. */
  payerEmailHelp: string
  mailHelp: MailHelpCopy
  buyCta: string
  buyTrialCta: string
  trialUnavailable: string
  trialReasons: Record<string, string>
  paymentsDisabled: string
  redirecting: string
  genericError: string
  /** By the code the server answers with when a checkout does not open. */
  checkoutErrors: Record<string, string>
}

/**
 * What the address row is doing: nothing (it shows the known address, or nothing at all),
 * asking for it because this is the first purchase, or changing a known one.
 */
type EmailMode = 'closed' | 'asking' | 'editing'

/**
 * The address fields never autofill. The browser's idea of "your email" is the Google one —
 * the very address that is so often not the Mercado Pago account — and offering it is how
 * the wrong one got pressed through. `type="text"` with `inputMode="email"` keeps the email
 * keyboard on a phone without the browser treating the field as an email field. No browser
 * promises to honour `autocomplete="off"`, so the name is a neutral one and the password
 * managers are told to stay out as well.
 */
const NO_AUTOFILL = {
  type: 'text',
  inputMode: 'email',
  autoComplete: 'off',
  autoCapitalize: 'off',
  autoCorrect: 'off',
  spellCheck: false,
  name: 'mp-account',
  maxLength: 320,
  'data-1p-ignore': true,
  'data-lpignore': 'true',
} as const

/**
 * The plan card plus its "buy" button. Used both by the full `/suscripcion` page (inside
 * its collapsible plan card) and by the quick popover a locked metric's "Desbloquear VIP"
 * opens — same component, same behaviour, no navigation between them.
 *
 * Buying itself is not something that happens on this page: the button opens a checkout
 * on Mercado Pago's side and sends the person to their hosted page (card form, 3-D
 * Secure, all of it lives there, never embedded here). On a desktop browser that page
 * opens in a window of its own and this one stays, saying where the payment went; on a
 * phone or in the installed app the tab itself goes there (see lib/checkoutWindow).
 *
 * The one thing asked before leaving is which Mercado Pago account will pay. Mercado Pago
 * only lets the account whose address the checkout was opened for authorise it, and it
 * turns everyone else away on its own page with no way back. So nothing is guessed from
 * the Google login: the first time, the button opens a small panel that asks for the
 * address (empty, never autofilled) and the same button goes on to Mercado Pago with it.
 * From then on the address the account already has sits next to the button with a
 * "Cambiar", and a checkout the person walked away from shows it again, so a typo is put
 * right here instead of found out over there.
 */
export function PlanPurchaseFlow({
  copy,
  token,
  payerEmail,
  payerEmailLocked,
  plan,
  locale,
  trialAvailable,
  trialDeniedReason,
  examples,
}: {
  copy: PlanPurchaseFlowCopy
  token: string
  locale: string
  /** The Mercado Pago account this person pays with, when it is known (see
   * `defaultPayerEmail`). Null means nobody has said yet: the first press of the button
   * asks instead of buying. */
  payerEmail: string | null
  /** `MercadoPago:TestPayerEmail` is set: the server ignores anything typed, so no field. */
  payerEmailLocked: boolean
  plan: SubscriptionPlan | null
  trialAvailable: boolean
  trialDeniedReason: string | null
  /** Replaces the list of benefits. Without cards (still being computed, or the account
   * page, which has room) the list stays. */
  examples?: PlanExamplesProps
}) {
  const [error, setError] = useState('')
  const [isRedirecting, setIsRedirecting] = useState(false)
  // Only what the person typed is state; until then the prop is shown, so an overview
  // that arrives after the first render still fills in the right address. The panel that
  // asks never shows the prop: whatever is in it was typed there.
  const [typedEmail, setTypedEmail] = useState<string | null>(null)
  const [emailMode, setEmailMode] = useState<EmailMode>('closed')
  const [emailError, setEmailError] = useState('')
  const email = typedEmail ?? (emailMode === 'asking' ? '' : (payerEmail ?? ''))
  // Sin días de prueba en el plan no se habla de la prueba, aunque el backend la dé por
  // disponible o diga por qué no.
  const trialOffered = planOffersTrial(plan)
  const showTrial = trialAvailable && trialOffered

  // Set once the checkout is running in a window of its own: this page stays, so it has
  // to say where the payment went, and offer a way back to that window.
  const [openWindowUrl, setOpenWindowUrl] = useState<string | null>(null)
  const inWindow = prefersCheckoutWindow()

  function closeEmailField() {
    setEmailMode('closed')
    setTypedEmail(null)
    setEmailError('')
  }

  async function handleBuy() {
    const chosen = email.trim()

    if (!payerEmailLocked) {
      // Nobody has said which Mercado Pago account pays, and the Google login is a poor
      // guess for it: the first press asks, and the same button goes on to Mercado Pago
      // once there is an address.
      if (chosen === '' && emailMode === 'closed') {
        setEmailMode('asking')
        return
      }

      if (!isPlausibleEmail(chosen)) {
        setEmailMode((mode) => (mode === 'closed' ? 'editing' : mode))
        setEmailError(copy.payerEmailInvalid)
        return
      }
    }

    setIsRedirecting(true)
    setError('')

    try {
      let initPoint = ''
      const where = await goToCheckout(async () => {
        initPoint = (await startCheckout(token, payerEmailLocked ? undefined : chosen)).initPoint
        return initPoint
      })
      // Opened: the address now lives on the account, and from here on it is the line next
      // to the button instead of a panel.
      setEmailMode('closed')
      setEmailError('')
      if (where === 'window') {
        setOpenWindowUrl(initPoint)
        setIsRedirecting(false)
      }
    } catch (caught) {
      if (caught instanceof ApiError && caught.code === 'invalid_payer_email') {
        setEmailMode((mode) => (mode === 'closed' ? 'editing' : mode))
        setEmailError(copy.payerEmailInvalid)
      } else if (caught instanceof ApiError && caught.code === 'payer_email_required' && !payerEmailLocked) {
        // The server has no address for this account — what the screen believed was out of
        // date — so it asks, the same way the first press does.
        setTypedEmail(null)
        setEmailMode('asking')
      } else {
        setError(checkoutErrorMessage(copy.checkoutErrors, copy.genericError, caught))
      }
      setIsRedirecting(false)
    }
  }

  return (
    <div className="plan-flow-details">
      <dl className="plan-card-facts">
        <div>
          <dt>{copy.planDurationLabel}</dt>
          <dd>{copy.planDurationValue}</dd>
        </div>
        <div>
          <dt>{copy.planAccessLabel}</dt>
          <dd>{copy.planAccessValue}</dd>
        </div>
      </dl>

      {showTrial && plan ? <TrialTimeline copy={copy} plan={plan} locale={locale} /> : null}

      <div className="plan-card-benefits">
        <p className="plan-card-benefits-label">{copy.planBenefitsLabel}</p>
        {examples && examples.cards.length > 0 ? (
          <PlanExamples {...examples} />
        ) : (
          <ul>
            {copy.planBenefits.map((benefit) => (
              <li key={benefit}>
                <CheckIcon />
                {benefit}
              </li>
            ))}
          </ul>
        )}
      </div>

      {plan?.providerConfigured ? (
        <>
          {emailMode === 'asking' ? (
            <PayerEmailAsk
              copy={copy}
              value={email}
              error={emailError}
              disabled={isRedirecting}
              onChange={(value) => {
                setTypedEmail(value)
                setEmailError('')
              }}
              onSubmit={() => void handleBuy()}
              onCancel={closeEmailField}
            />
          ) : payerEmailLocked || email !== '' || emailMode === 'editing' ? (
            // Also while editing with the field emptied: clearing a known address to type
            // another one must not make the field disappear from under the cursor.
            <PayerEmailPicker
              copy={copy}
              email={email}
              isEditing={emailMode === 'editing'}
              locked={payerEmailLocked}
              error={emailError}
              disabled={isRedirecting || openWindowUrl !== null}
              onEdit={() => setEmailMode('editing')}
              onChange={(value) => {
                setTypedEmail(value)
                setEmailError('')
              }}
              onCancelEdit={closeEmailField}
            />
          ) : null}

          {openWindowUrl ? (
            <div className="plan-window-wait" role="status">
              <p>{copy.checkoutWindowWaiting}</p>
              <button
                type="button"
                className="ghost-button"
                onClick={() => void goToCheckout(() => openWindowUrl)}
              >
                {copy.checkoutWindowReopen}
              </button>
            </div>
          ) : (
            <>
              <button type="button" className="primary-button plan-card-cta" onClick={handleBuy} disabled={isRedirecting}>
                {isRedirecting
                  ? copy.redirecting
                  : emailMode === 'asking'
                    ? copy.payerEmailAskCta
                    : showTrial && plan
                      ? copy.buyTrialCta.replace('{trial}', formatTrialLength(plan.trialFrequency, plan.trialFrequencyType, locale))
                      : copy.buyCta}
              </button>
              {emailMode === 'asking' ? (
                <button type="button" className="plan-ask-cancel" onClick={closeEmailField} disabled={isRedirecting}>
                  {copy.payerEmailCancel}
                </button>
              ) : (
                <p className="plan-card-hint">{inWindow ? copy.checkoutHintWindow : copy.checkoutHintRedirect}</p>
              )}
            </>
          )}
        </>
      ) : (
        <p className="plan-card-hint">{copy.paymentsDisabled}</p>
      )}

      {trialOffered && !trialAvailable && trialDeniedReason ? (
        <p className="plan-card-hint">
          {copy.trialUnavailable} {copy.trialReasons[trialDeniedReason] ?? ''}
        </p>
      ) : null}

      {error ? <p className="plan-flow-error">{error}</p> : null}
    </div>
  )
}

type PayerEmailCopy = Pick<
  PlanPurchaseFlowCopy,
  | 'payerEmailLabel'
  | 'payerEmailChange'
  | 'payerEmailInputLabel'
  | 'payerEmailHint'
  | 'payerEmailCancel'
  | 'payerEmailHelp'
  | 'mailHelp'
>

/**
 * "Vas a pagar con la cuenta de Mercado Pago — ana@gmail.com · Cambiar": the identity
 * line, and the field it turns into. Shared by the plan card and the unfinished-checkout
 * banner so both read the same. Controlled: whoever owns the button that leaves for
 * Mercado Pago owns the address too.
 */
export function PayerEmailPicker({
  copy,
  email,
  isEditing,
  locked,
  error,
  disabled,
  onEdit,
  onChange,
  onCancelEdit,
}: {
  copy: PayerEmailCopy
  email: string
  isEditing: boolean
  /** `MercadoPago:TestPayerEmail` is set: shown, never editable. */
  locked: boolean
  error: string
  disabled: boolean
  onEdit: () => void
  onChange: (value: string) => void
  onCancelEdit: () => void
}) {
  if (isEditing && !locked) {
    return (
      <PayerEmailField
        copy={copy}
        value={email}
        error={error}
        disabled={disabled}
        onChange={onChange}
        onCancel={onCancelEdit}
      />
    )
  }

  return (
    <div className="plan-payer">
      <div className="plan-payer-text">
        <span className="plan-payer-label">{copy.payerEmailLabel}</span>
        <span className="plan-payer-email">{email}</span>
      </div>
      {locked ? null : (
        <button type="button" className="plan-payer-change" onClick={onEdit} disabled={disabled}>
          {copy.payerEmailChange}
        </button>
      )}
    </div>
  )
}

/**
 * The first purchase's panel: it opens in the slot the line above takes afterwards, so the
 * card does not rearrange itself the second time. Short on purpose — what it is, and what
 * to put in it — and empty, because the only address the app could fill in is the wrong one
 * often enough to be worse than a blank.
 *
 * It has no button of its own: the one under it, which turned into "Continuar a Mercado
 * Pago", is the way on. Enter does the same, and Escape closes the panel without closing
 * the popover it may be sitting in.
 */
function PayerEmailAsk({
  copy,
  value,
  error,
  disabled,
  onChange,
  onSubmit,
  onCancel,
}: {
  copy: Pick<
    PlanPurchaseFlowCopy,
    'payerEmailAskTitle' | 'payerEmailAskBody' | 'payerEmailAskPlaceholder' | 'payerEmailHelp' | 'mailHelp'
  >
  value: string
  error: string
  disabled: boolean
  onChange: (value: string) => void
  onSubmit: () => void
  onCancel: () => void
}) {
  const id = useId()

  return (
    <div className="plan-ask">
      <label className="plan-ask-title" htmlFor={id}>
        {copy.payerEmailAskTitle}
      </label>
      <p className="plan-ask-body" id={`${id}-body`}>
        {copy.payerEmailAskBody}
      </p>
      <div className="plan-field">
        <input
          {...NO_AUTOFILL}
          id={id}
          className="word-search-input"
          value={value}
          placeholder={copy.payerEmailAskPlaceholder}
          onChange={(event) => onChange(event.target.value)}
          onKeyDown={(event) => {
            if (event.key === 'Enter') {
              event.preventDefault()
              onSubmit()
            } else if (event.key === 'Escape') {
              event.stopPropagation()
              onCancel()
            }
          }}
          autoFocus
          disabled={disabled}
          aria-invalid={error ? true : undefined}
          aria-describedby={error ? `${id}-error ${id}-body` : `${id}-body`}
        />
        <MailHelpButton label={copy.payerEmailHelp} copy={copy.mailHelp} />
      </div>
      {error ? (
        <span id={`${id}-error`} className="plan-payer-field-error" role="alert">
          {error}
        </span>
      ) : null}
    </div>
  )
}

function PayerEmailField({
  copy,
  value,
  error,
  disabled,
  onChange,
  onCancel,
}: {
  copy: PayerEmailCopy
  value: string
  error: string
  disabled: boolean
  onChange: (value: string) => void
  onCancel: () => void
}) {
  const id = useId()

  return (
    <div className="plan-payer-field">
      <div className="plan-payer-field-head">
        <label className="plan-payer-field-label" htmlFor={id}>
          {copy.payerEmailInputLabel}
        </label>
        <button type="button" className="plan-payer-change" onClick={onCancel} disabled={disabled}>
          {copy.payerEmailCancel}
        </button>
      </div>
      <div className="plan-field">
        <input
          {...NO_AUTOFILL}
          id={id}
          className="word-search-input"
          value={value}
          onChange={(event) => onChange(event.target.value)}
          autoFocus
          disabled={disabled}
          aria-invalid={error ? true : undefined}
          aria-describedby={error ? `${id}-error ${id}-hint` : `${id}-hint`}
        />
        <MailHelpButton label={copy.payerEmailHelp} copy={copy.mailHelp} />
      </div>
      {error ? (
        <span id={`${id}-error`} className="plan-payer-field-error" role="alert">
          {error}
        </span>
      ) : null}
      <span id={`${id}-hint`} className="plan-payer-field-hint">
        {copy.payerEmailHint}
      </span>
    </div>
  )
}

/**
 * "Hoy: sin cargo · 6 oct: primer cobro de $ 4.990" — the free week as dates and an
 * amount, before the button rather than after it. "7 días gratis" alone leaves the one
 * question that matters (when do I get charged, and how much) for the person to work out.
 *
 * The date is counted from today, which is when Mercado Pago starts the week if the
 * checkout is finished now; it is an estimate for a page, the account screen shows the
 * real one once the subscription exists. Counted and shown in UTC, the way Mercado Pago
 * dates its debits: bought at night in Argentina, local time promised "29 oct" while
 * Mercado Pago's own page said the 30th.
 */
function TrialTimeline({
  copy,
  plan,
  locale,
}: {
  copy: Pick<PlanPurchaseFlowCopy, 'trialToday' | 'trialTodayDetail' | 'trialFirstCharge' | 'trialCancelBefore'>
  plan: SubscriptionPlan
  locale: string
}) {
  const firstCharge = new Date()
  if (plan.trialFrequencyType === 'months') {
    firstCharge.setUTCMonth(firstCharge.getUTCMonth() + plan.trialFrequency)
  } else {
    firstCharge.setUTCDate(firstCharge.getUTCDate() + plan.trialFrequency)
  }

  const date = new Intl.DateTimeFormat(locale, { day: 'numeric', month: 'short', timeZone: 'UTC' }).format(firstCharge)
  const amount = formatMoney(plan.amount, plan.currencyId, locale)

  return (
    <div className="plan-trial">
      <ol className="plan-trial-steps">
        <li className="is-now">
          <span className="plan-trial-when">{copy.trialToday}</span>
          <span className="plan-trial-what">{copy.trialTodayDetail}</span>
        </li>
        <li>
          <span className="plan-trial-when">{date}</span>
          <span className="plan-trial-what">{copy.trialFirstCharge.replace('{amount}', amount)}</span>
        </li>
      </ol>
      <p className="plan-trial-note">{copy.trialCancelBefore.replace('{date}', date)}</p>
    </div>
  )
}

function CheckIcon() {
  return (
    <svg viewBox="0 0 24 24" width={16} height={16} fill="none" stroke="currentColor" strokeWidth={2.4} strokeLinecap="round" strokeLinejoin="round">
      <path d="M5 13l4 4L19 7" />
    </svg>
  )
}
