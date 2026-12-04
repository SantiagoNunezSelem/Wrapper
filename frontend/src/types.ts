export type Language = 'es' | 'en'

export interface UserProfile {
  id: string
  email: string
  displayName: string
  avatarUrl: string | null
  isAdmin: boolean
  hasUsedTrial: boolean
  hasVipAccess: boolean
  subscriptionState: string
  /** Whether this user agreed to send filtered snippets to the AI. */
  hasAiConsent: boolean
  /** Whether this user agreed to send a *sample of their messages* — not just the keyword
   * hits — to the AI, for the personality profiles. A separate yes from `hasAiConsent` on
   * purpose: the first covers something narrower. Optional because a profile cached before
   * the field existed simply does not have it, which reads as "not yet". */
  hasAiProfileConsent?: boolean
  /** Whether the backend has a Google AI Studio key configured at all. */
  aiEnabled: boolean
  /** Whether the backend has Mercado Pago credentials. Without them the upsell says so
   * instead of opening a checkout that cannot complete. */
  paymentsEnabled: boolean
  /** The forced test payer address, when `MercadoPago:TestPayerEmail` is set — otherwise
   * null. While it has a value, every checkout opens as that payer instead of the person
   * clicking, so the app says so on screen: nothing else about the UI would look wrong. */
  checkoutTestPayerEmail: string | null
  /** The language this user last chose, persisted server-side so it survives a
   * refresh or a login from another device instead of falling back to the browser's. */
  preferredLanguage: Language
  /** Which edition of the terms this account accepted (`TERMS_VERSION`), or null if none.
   * Optional because a profile cached before the field existed simply does not have it. */
  acceptedTermsVersion?: string | null
}

/** De qué se trata un reporte de la página de ayuda. Los valores son los del backend. */
export type SupportReportCategory = 'pagos' | 'analisis' | 'cuenta' | 'otro'

/** Lo que vuelve al mandar un reporte: el código con el que queda registrado, de seis
 * caracteres como `K7M2QX`. Es aleatorio y sin orden a propósito: no dice cuántos escribieron antes. */
export interface SupportReportReceipt {
  id: string
  ticketCode: string
  createdAtUtc: string
}

export interface SupportReportInput {
  contactEmail: string
  category: SupportReportCategory
  description: string
  /** El tamaño de la ventana, "1280x720". */
  viewport: string
  language: Language
}

/**
 * Subscription lifecycle, mirroring the backend's Spanish status vocabulary:
 * - `pendiente`: not authorized yet. Two very different situations wear this one label —
 *   Mercado Pago processing a charge, and a checkout that was opened and abandoned — so
 *   read `paymentInProgress` before writing a word about it on screen.
 * - `trial`: inside the free week; nothing charged.
 * - `activa`: paid and current.
 * - `pago_fallido`: a charge was rejected; access survives the grace window.
 * - `pausada`: debits suspended, card kept.
 * - `cancelada`: no renewal; access lasts until the paid period ends.
 * - `inactiva`: no access.
 */
export type SubscriptionStatus =
  | 'pendiente'
  | 'trial'
  | 'activa'
  | 'pago_fallido'
  | 'pausada'
  | 'cancelada'
  | 'inactiva'

export interface SubscriptionPlan {
  amount: number
  currencyId: string
  frequency: number
  frequencyType: string
  trialFrequency: number
  trialFrequencyType: string
  name: string
  /** Whether Mercado Pago credentials are configured on the server — without them
   * "Comprar" cannot complete, since the Brick has no subscription to create against. */
  providerConfigured: boolean
}

export interface SubscriptionRecord {
  id: string
  status: SubscriptionStatus
  planType: string
  amount: number
  currencyId: string
  paymentProvider: string | null
  paymentMethodLabel: string | null
  externalSubscriptionId: string | null
  trialStartsAtUtc: string | null
  trialEndsAtUtc: string | null
  subscriptionStartsAtUtc: string | null
  nextBillingAtUtc: string | null
  lastPaymentAtUtc: string | null
  cancelledAtUtc: string | null
  graceEndsAtUtc: string | null
  pausedAtUtc: string | null
  lastSyncedAtUtc: string | null
  trialWasApplied: boolean
  isDevSimulated: boolean
  hasAccess: boolean
  /** Whether Mercado Pago will charge this again. Separate from `hasAccess` on purpose:
   * a cancelled subscription keeps Pro until the paid period ends, so "¿tengo acceso?"
   * and "¿me van a cobrar?" have different answers and the screen states both. */
  autoRenewEnabled: boolean
  /** When Pro ends if nothing changes. */
  accessUntilUtc: string | null
  /** The unfinished checkout to go back to, when the payer left one half-done. */
  checkoutUrl: string | null
  /** Who the checkout was opened for; Mercado Pago only lets that account pay it. */
  payerEmail: string | null
  /** Mercado Pago's `status_detail` for a charge that has not settled — `pending_contingency`,
   * `pending_challenge`, `cc_rejected_insufficient_amount`… See `pendingReasons` in the copy. */
  pendingReason: string | null
  /** What became of that charge, decided on the server from the payment's status. */
  pendingReasonKind: 'in_progress' | 'declined' | 'cancelled' | 'refunded' | 'disputed' | null
  /** Whether Mercado Pago has a charge for this subscription that has not settled yet.
   * `pendiente` covers two opposite situations — a payment being processed and a checkout
   * the payer opened and walked away from — and this is what tells them apart. Without it
   * the screen greets someone who never paid with "Pendiente de pago", which reads as
   * "your money is somewhere in the system" when nothing ever left their account. */
  paymentInProgress: boolean
  createdAtUtc: string
  /** Which situation the screen has to word, decided on the server — see `SubscriptionPhase`.
   * Missing from an API older than the field; `phaseOf` works it out then. */
  phase?: SubscriptionPhase
}

/**
 * What the account screen says about a subscription. The status alone cannot: `pendiente`
 * is both "tu pago se está confirmando" and "abriste el pago y no lo terminaste", and
 * `cancelada` is both "conservás el acceso hasta el 30" and "terminó hace un mes".
 *
 * - `processing`: the payer finished; Mercado Pago is still settling it.
 * - `declined`: the charge was refused and nothing was ever collected.
 * - `checkout_open`: a checkout opened and not finished, still resumable.
 * - `abandoned`: an attempt that went nowhere — nothing paid, nothing to resume.
 * - `cancelled`: renewal off, the paid period (or the free week) still running.
 * - `ended`: it ran, and its access is over.
 */
export type SubscriptionPhase =
  | 'processing'
  | 'declined'
  | 'checkout_open'
  | 'abandoned'
  | 'cancelled'
  | 'ended'
  | 'trial'
  | 'activa'
  | 'pago_fallido'
  | 'pausada'

/** Which buttons the server will actually honour. Decided backend-side so the screen never
 * offers an action that would come back as a 409. */
export interface SubscriptionActions {
  canSubscribe: boolean
  canResumeCheckout: boolean
  canCancel: boolean
  canResume: boolean
}

/** What a cancellation just did, sent once, on the response to the cancel call. */
export interface CancellationResult {
  nothingWillBeCharged: boolean
  alreadyCancelled: boolean
  accessUntilUtc: string | null
}

export interface SubscriptionInvoice {
  id: string
  amount: number
  currencyId: string
  /** `aprobado` | `rechazado` | `pendiente` | `reintentando` | `devuelto` */
  status: string
  /** Mercado Pago's `status_detail`, untranslated. */
  statusDetail: string | null
  paymentMethodLabel: string | null
  periodStartUtc: string | null
  periodEndUtc: string | null
  paidAtUtc: string | null
  debitScheduledAtUtc: string | null
  attemptNumber: number
  createdAtUtc: string
}

export interface SubscriptionEvent {
  id: string
  topic: string
  action: string | null
  resultingStatus: string | null
  notes: string | null
  createdAtUtc: string
}

/** What starting a checkout hands back: nothing about the subscription is known to have
 * succeeded yet, just where to send the browser to find out. */
export interface CheckoutStart {
  initPoint: string
  subscriptionId: string
  /** True when this handed back an earlier unfinished checkout instead of opening a new
   * one — two checkouts open at once means two subscriptions the payer could authorise. */
  resumed: boolean
}

export interface SubscriptionOverview {
  plan: SubscriptionPlan
  current: SubscriptionRecord | null
  hasVipAccess: boolean
  isAdmin: boolean
  /** Access granted by the admin override rather than by a purchase — nothing to cancel. */
  accessFromAdminOverride: boolean
  trialAvailable: boolean
  /** `account_used` | `ip_used` | `network_used` | `device_used` | `country_not_allowed` */
  trialDeniedReason: string | null
  actions: SubscriptionActions
  /** Mercado Pago's own subscription page, where the card behind the plan is replaced.
   * There is no API for that, so this is a link out rather than a form. */
  manageUrl: string | null
  history: SubscriptionRecord[]
  invoices: SubscriptionInvoice[]
  events: SubscriptionEvent[]
  warning: string | null
  cancellation: CancellationResult | null
  /** The end of the Pro an admin gave without a charge, while it runs. Not a subscription:
   * nothing is charged and there is nothing to cancel. */
  courtesyUntilUtc?: string | null
  /** The Mercado Pago account this person pays with, when the server knows it: typed at an
   * earlier checkout, or carried by a subscription that actually ran. Null means the plan
   * card asks for it before opening a checkout — it never falls back to the Google login.
   * Optional because an API older than the field does not send it. */
  mercadoPagoEmail?: string | null
}

/**
 * How many of today's free detail unlocks an account has left, and which metrics they
 * already bought on one chat. Server-issued, so the allowance reads the same after a
 * reload, in another browser, or on another chat — see the backend's FreeUnlockEndpoints.
 *
 * Two scopes in one object, deliberately: `used`/`remaining` belong to the *account* and
 * count every chat, while `unlockedMetricIds` belongs to the *chat* named by
 * `sourceHash`. Spending one on a metric never opens that metric on a different export.
 *
 * Only ever meaningful for a viewer without Pro: with Pro every detail is open already.
 */
export interface FreeUnlockState {
  dailyLimit: number
  /** Spent today across every chat. */
  used: number
  remaining: number
  /** Free-tier metric ids unlocked today **for `sourceHash`**. Resets with `resetsAtUtc`. */
  unlockedMetricIds: string[]
  /** Which chat `unlockedMetricIds` describes. Null when the request named no chat. */
  sourceHash: string | null
  /** Next UTC midnight — an absolute instant, so the countdown needs no server ticks. */
  resetsAtUtc: string
}

/**
 * Why an AI-backed metric is (or isn't) showing data.
 * - `ready`: the model answered and the card holds verified numbers.
 * - `failed`: the call failed — show "Analizar de nuevo" plus the countdown.
 * - `pending`: no verdict yet (still running, or the viewer isn't Pro).
 * - `consent`: Pro, but hasn't authorized sending snippets yet.
 * - `unavailable`: this deployment has no AI key configured.
 */
export type AiMetricStatus = 'ready' | 'failed' | 'pending' | 'consent' | 'unavailable'

export interface AiCardState {
  status: AiMetricStatus
  errorCode?: string | null
  /** Server timestamp. The retry button stays disabled until this moment passes. */
  retryAvailableAtUtc?: string | null
}

/** One metric's stored verdict, exactly as the backend returns it. */
export interface AiMetricState {
  metricId: string
  status: 'ready' | 'failed'
  acceptedIds: string[]
  /** Candidates the AI actually looked at and explicitly said no to — distinct from one
   * that was blocked or never sent at all. */
  rejectedIds: string[]
  errorCode: string | null
  retryAvailableAtUtc: string | null
  updatedAtUtc: string
}

/**
 * The closed vocabulary of personalities. The model picks one of these ids and anything
 * else is rejected on both sides, which is what lets every profile be translated, get an
 * icon and a color, and never be a label somebody made up about a real person.
 */
export type PersonalityLabelId =
  | 'confianzudo'
  | 'timido'
  | 'suizo'
  | 'agresivo'
  | 'bromista'
  | 'intenso'
  | 'carinoso'
  | 'lider'
  | 'dramatico'
  | 'seco'
  | 'curioso'
  | 'quejoso'

/** One person's personality, on the card. */
export interface ParticipantProfile {
  name: string
  /** The participant's fixed color, same as in every other metric. */
  color?: string
  labelId: PersonalityLabelId
  /** `labelId` in the card's language. */
  label: string
  secondaryLabelId?: PersonalityLabelId
  secondaryLabel?: string
  /** Why this label — a few sentences. Written by the AI, or by the local reading when
   * the AI could not. */
  summary: string
  /** Who wrote `summary` and picked the label. `local` is the fallback that only shows
   * when the AI failed for this person. */
  source: 'ai' | 'local'
  /** Always computed locally, so it reads the same whichever source wrote the label. */
  radar: RadarDatum[]
  /** How many messages this reading is based on. */
  messageCount: number
}

/** One person's stored profile, exactly as the backend returns it. */
export interface AiProfileState {
  /** The letter the browser gave this person for this chat — the real name never travels. */
  personId: string
  status: 'ready' | 'failed'
  labelId: string | null
  secondaryLabelId: string | null
  summary: string | null
  errorCode: string | null
  retryAvailableAtUtc: string | null
  updatedAtUtc: string
}

export interface AuthResponse {
  token: string
  user: UserProfile
}

export interface SavedAnalysis {
  id: string
  chatName: string
  dateRangeLabel: string
  messageCount: number
  participantCount: number
  resultsJson: string
  sourceHash: string
  createdAtUtc: string
  updatedAtUtc: string
}

export interface ChatMessage {
  id: string
  timestamp: string
  sender: string | null
  /** Raw text as exported by WhatsApp — kept for literal-quote display. */
  message: string
  /** `message` with WhatsApp's own `<...>` markers stripped out. This is what every
   * text/word-based stat must read from, so placeholders never pollute word counts. */
  contentText: string
  isSystem: boolean
  /** Matches a media-omitted marker (any language/bracket variant). */
  isMedia: boolean
  isDeleted: boolean
  /** True when the whole message was a WhatsApp auto-marker with no authored text
   * left after stripping (e.g. "<Media omitted>"). Excluded from every content stat
   * except "El Fan de la Multimedia". */
  isSystemPlaceholder: boolean
  wordCount: number
}

export interface BarDatum {
  label: string
  value: number
  displayValue: string
  /** Set only when `label` is a real chat participant — see `colorForParticipant`
   * in lib/metrics.ts. Absent for category-style rankings (laugh styles, content
   * types, emoji), which fall back to the chart's own by-position palette. */
  color?: string
}

export interface DonutDatum {
  label: string
  value: number
  /** Same rule as `BarDatum.color`. */
  color?: string
}

export interface RadarDatum {
  axis: string
  value: number
}

export interface TimelinePoint {
  dateLabel: string
  label: string
  value: number
}

export interface WordCloudDatum {
  word: string
  count: number
}

export interface CalendarDay {
  date: string
  count: number
}

export interface StreakRange {
  startLabel: string
  endLabel: string
  days: number
}

export interface MonthDatum {
  monthLabel: string
  count: number
}

export type ChartData =
  | { kind: 'bar'; items: BarDatum[] }
  | { kind: 'donut'; items: DonutDatum[] }
  | { kind: 'hourHeatmap'; hours: number[]; peakPeriodLabel?: string; unit?: string }
  | { kind: 'yearHeatmap'; days: CalendarDay[]; unit?: string }
  | { kind: 'monthHeatmap'; months: MonthDatum[]; unit?: string }
  | { kind: 'radar'; axes: RadarDatum[] }
  | { kind: 'calendarStreak'; streaks: StreakRange[]; unit?: string }
  | { kind: 'timeline'; points: TimelinePoint[] }
  | { kind: 'activityWave'; points: TimelinePoint[] }
  | { kind: 'wordCloud'; words: WordCloudDatum[]; unit?: string }
  | { kind: 'histogram'; buckets: BarDatum[] }

/** A single WhatsApp-style bubble inside a message group. `isHighlight` marks the
 * actual moment the metric is about; non-highlighted bubbles are just the message
 * right before/after it, shown for context so the user can recall the exchange. */
export interface ChatBubble {
  sender: string
  text: string
  timestampLabel: string
  isHighlight: boolean
  /** A synthetic "N messages skipped" marker rather than a real message — rendered
   * as a plain divider so a truncated streak never looks like it just ended there. */
  isDivider?: boolean
  /** Present only on a clickable divider: the bubbles it reveals on click. Absent
   * (or already exhausted by a nested non-clickable divider) means there's nothing
   * left to reveal — see `revealedGapBubbles` in lib/metrics.ts. */
  expand?: { bubbles: ChatBubble[] }
}

/** A collapsible unit in a metric's detail view: one heading (e.g. "Fran encadenó 9
 * mensajes:") plus the chat bubbles that back it up. */
export interface MessageGroup {
  id: string
  heading: string
  bubbles: ChatBubble[]
}

export interface MetricStat {
  value: string
  label: string
  /** Optional short literal context line shown under the stat (e.g. a quote). */
  note?: string
  chart?: ChartData
}

export interface ParticipantBreakdownEntry {
  name: string
  value: number
  displayValue: string
  /** Same rule as `BarDatum.color` — `name` here is always a participant, so this
   * is set whenever that participant appears in the chat's canonical list. */
  color?: string
}

export interface MetricSeriesEntry {
  name: string
  chart: ChartData
}

export interface MetricDetail {
  intro?: string
  chart?: ChartData
  breakdown?: ParticipantBreakdownEntry[]
  /** Per-participant mini charts (e.g. one heatmap/radar/donut per person). */
  series?: MetricSeriesEntry[]
  /** Chat-bubble moments with context (used by metrics that quote real messages). */
  groups?: MessageGroup[]
  /** Heading for `groups`. Falls back to `paginatedItemsLabel` when absent, since most
   * metrics only ever set one of the two lists and historically shared one label. */
  groupsLabel?: string
  /** Plain list, for metrics with no literal messages to quote (e.g. word tallies). */
  paginatedItems?: string[]
  paginatedItemsLabel?: string
  /** One personality per person (used only by the personalities metric). */
  profiles?: ParticipantProfile[]
}

export interface MetricCard {
  id: string
  title: string
  /** The metric's playful nickname, shown as a tagline under the title. Always
   * visible, even locked. */
  description: string
  tier: 'free' | 'vip'
  accent: string
  /** Whether this chat has meaningful data for this metric at all. Cards with no
   * data are omitted entirely by the caller — never rendered, blurred or not. */
  hasData: boolean
  /** Undefined when locked (vip tier card without VIP access) — render the skeleton state. */
  basic?: MetricStat
  /** Undefined when locked (any tier, viewer lacks VIP access) — render the skeleton state. */
  detail?: MetricDetail
  /** Safe teaser copy shown in place of `basic`/`detail` while locked. */
  preview: string
  /** Present only on metrics whose result depends on the AI pass. */
  ai?: AiCardState
}

export interface AnalysisBundle {
  chatName: string
  dateRangeLabel: string
  generatedAt: string
  messageCount: number
  participantCount: number
  participants: string[]
  sourceHash: string
  freeMetrics: MetricCard[]
  vipMetrics: MetricCard[]
}
