import type {
  AiMetricState,
  AiProfileState,
  AuthResponse,
  CheckoutStart,
  FreeUnlockState,
  Language,
  SavedAnalysis,
  SubscriptionOverview,
  SupportReportInput,
  SupportReportReceipt,
  UserProfile,
} from '../types'
import { getDeviceId } from './deviceId'
import type { SharedStoryPayload } from './shareStory'

const API_BASE_URL = import.meta.env.VITE_API_URL ?? 'http://localhost:5175'

/** Carries the machine-readable `code` the API sends alongside a rejection (e.g.
 * `pro_required`, `consent_required`) so callers can branch without matching on prose. */
export class ApiError extends Error {
  readonly status: number
  readonly code?: string
  /** The rest of the JSON body, for the few rejections that carry more than a message — the
   * report limits send the ticket number the account already has. Absent for anything that
   * did not come from our own API as JSON. */
  readonly data?: Record<string, unknown>

  constructor(message: string, status: number, code?: string, data?: Record<string, unknown>) {
    super(message)
    this.name = 'ApiError'
    this.status = status
    this.code = code
    this.data = data
  }
}

/**
 * Turns a failed response's body into `{ message, code }`.
 *
 * Every endpoint that means to talk to the user answers with `{ message, code }` — that
 * `message` is written for display and safe to show as-is. A body that *isn't* that shape
 * (an HTML proxy page, a bare 502, anything a load balancer or CDN generated before the
 * request even reached the API) is not: showing it verbatim is how a stack trace or a
 * third-party error page ends up rendered in the UI. The raw text still goes to the
 * console, for whoever is debugging with devtools open.
 */
function readErrorBody(text: string, status: number): { message: string; code?: string; data?: Record<string, unknown> } {
  try {
    // Valid JSON means this came from our own API, which always writes `message` for
    // display — `code` is safe to trust even on the rare response that left it out,
    // since it is always one of our own short, structured labels, never arbitrary text.
    const parsed = JSON.parse(text) as { message?: string; code?: string } & Record<string, unknown>
    return {
      message: parsed.message || `Request failed with status ${status}`,
      code: parsed.code,
      // `null` and arrays parse as valid JSON too; only an object has fields to read.
      data: parsed !== null && typeof parsed === 'object' && !Array.isArray(parsed) ? parsed : undefined,
    }
  } catch {
    // Not JSON at all means this never went through our API's error handling — a proxy's
    // HTML page, a bare 502 from something in front of it. Nothing in that body was
    // written to be shown to anyone, so nothing in it gets shown here either.
    if (text) {
      console.error(`[api] non-JSON error body for status ${status}:`, text)
    }
    return { message: `Request failed with status ${status}` }
  }
}

export async function request<T>(path: string, init?: RequestInit, token?: string): Promise<T> {
  const response = await fetch(`${API_BASE_URL}${path}`, {
    ...init,
    headers: {
      'Content-Type': 'application/json',
      ...(token ? { Authorization: `Bearer ${token}` } : {}),
      ...(init?.headers ?? {}),
    },
  })

  if (!response.ok) {
    const { message, code, data } = readErrorBody(await response.text(), response.status)
    throw new ApiError(message, response.status, code, data)
  }

  return (await response.json()) as T
}

/** Like `request`, for endpoints that answer 204 with no body. */
export async function requestNoContent(path: string, init?: RequestInit, token?: string): Promise<void> {
  const response = await fetch(`${API_BASE_URL}${path}`, {
    ...init,
    headers: {
      'Content-Type': 'application/json',
      ...(token ? { Authorization: `Bearer ${token}` } : {}),
      ...(init?.headers ?? {}),
    },
  })

  if (!response.ok) {
    const { message, code, data } = readErrorBody(await response.text(), response.status)
    throw new ApiError(message, response.status, code, data)
  }
}

/** Like `request`, for the few endpoints that answer with a file instead of JSON. */
export async function requestBlob(path: string, token: string): Promise<Blob> {
  const response = await fetch(`${API_BASE_URL}${path}`, { headers: { Authorization: `Bearer ${token}` } })

  if (!response.ok) {
    const { message, code, data } = readErrorBody(await response.text(), response.status)
    throw new ApiError(message, response.status, code, data)
  }

  return response.blob()
}

export async function loginWithGoogle(
  idToken: string,
  recaptcha?: { token?: string; isFallback?: boolean },
  campaignCode?: string | null,
): Promise<AuthResponse> {
  return request<AuthResponse>(
    '/api/auth/google',
    {
      method: 'POST',
      body: JSON.stringify({
        idToken,
        recaptchaToken: recaptcha?.token,
        recaptchaIsFallback: recaptcha?.isFallback ?? false,
        // Sólo cuenta si la cuenta es nueva; ver lib/campaign.ts.
        ...(campaignCode ? { campaignCode } : {}),
      }),
    },
  )
}

export async function getCurrentUser(token: string): Promise<UserProfile> {
  return request<UserProfile>('/api/auth/me', { method: 'GET' }, token)
}

export async function listAnalyses(token: string): Promise<SavedAnalysis[]> {
  return request<SavedAnalysis[]>('/api/analyses', { method: 'GET' }, token)
}

/** One filtered fragment of chat, as built by `aiCandidates.ts`. */
export interface AiSnippetPayload {
  id: string
  keyword: string
  text: string
}

interface AiMetricsEnvelope {
  results: AiMetricState[]
}

/**
 * Asks the backend to run the AI-backed metrics. It only calls Google for metrics
 * with no stored verdict and outside their retry cooldown, so re-running this is
 * cheap by design; every rejection path (no Pro, no consent) costs zero tokens.
 */
export async function analyzeAiMetrics(
  token: string,
  payload: {
    sourceHash: string
    /** How many people the chat has. Between two, the red-flags prompts read it as a couple. */
    participants?: number
    metrics: { metricId: string; snippets: AiSnippetPayload[] }[]
  },
): Promise<AiMetricState[]> {
  const response = await request<AiMetricsEnvelope>(
    '/api/ai/metrics',
    {
      method: 'POST',
      body: JSON.stringify(payload),
    },
    token,
  )

  return response.results
}

/** Re-runs every metric of this chat that is currently failed, reusing the snippets
 * the backend stored on the first attempt. */
export async function retryAiMetrics(token: string, sourceHash: string): Promise<AiMetricState[]> {
  const response = await request<AiMetricsEnvelope>(
    '/api/ai/metrics/retry',
    {
      method: 'POST',
      body: JSON.stringify({ sourceHash }),
    },
    token,
  )

  return response.results
}

interface AiProfilesEnvelope {
  results: AiProfileState[]
}

/**
 * Asks the backend to write the personalities of the people in this chat. Like the metrics
 * above, it only calls Google for whoever has no stored profile and is outside a retry
 * cooldown — so the same call serves the first attempt and every retry — and every rejection
 * path (no Pro, no consent) costs zero tokens. The people are named by letter: the real
 * names never leave the browser.
 */
export async function analyzeAiProfiles(
  token: string,
  payload: {
    sourceHash: string
    language: Language
    group: Record<string, number>
    people: { id: string; features: Record<string, number>; messages: string[] }[]
  },
): Promise<AiProfileState[]> {
  const response = await request<AiProfilesEnvelope>(
    '/api/ai/profiles',
    {
      method: 'POST',
      body: JSON.stringify(payload),
    },
    token,
  )

  return response.results
}

/** Reads stored personalities without triggering any AI call. */
export async function getAiProfiles(token: string, sourceHash: string, language: Language): Promise<AiProfileState[]> {
  const response = await request<AiProfilesEnvelope>(
    `/api/ai/profiles?sourceHash=${encodeURIComponent(sourceHash)}&language=${language}`,
    { method: 'GET' },
    token,
  )

  return response.results
}

/** Reads stored verdicts without triggering any AI call. */
export async function getAiMetrics(token: string, sourceHash: string): Promise<AiMetricState[]> {
  const response = await request<AiMetricsEnvelope>(
    `/api/ai/metrics?sourceHash=${encodeURIComponent(sourceHash)}`,
    { method: 'GET' },
    token,
  )

  return response.results
}

export async function grantAiConsent(token: string): Promise<UserProfile> {
  return request<UserProfile>('/api/ai/consent', { method: 'POST' }, token)
}

export async function updatePreferredLanguage(token: string, language: Language): Promise<UserProfile> {
  return request<UserProfile>(
    '/api/user/language',
    { method: 'POST', body: JSON.stringify({ language }) },
    token,
  )
}

/** Registra que la cuenta aceptó esta edición de los términos. Devuelve el perfil al día. */
export async function acceptTerms(token: string, version: string): Promise<UserProfile> {
  return request<UserProfile>('/api/user/terms', { method: 'POST', body: JSON.stringify({ version }) }, token)
}

/**
 * Manda un reporte de la página de ayuda. Queda en el panel admin: no sale ningún mail, así
 * que el código de seguimiento que vuelve es lo único que se lleva quien lo mandó.
 *
 * Con una cuenta que ya llegó a su tope (dos por día, cinco por semana) rechaza con un
 * `ApiError` 429 de código `daily_limit` o `weekly_limit`, y en `data` el código del reporte
 * que ya tiene (`ticketCode`) y si sigue abierto (`ticketStatus`).
 */
export async function sendSupportReport(token: string, report: SupportReportInput): Promise<SupportReportReceipt> {
  return request('/api/support/reports', { method: 'POST', body: JSON.stringify(report) }, token)
}

// ---------------------------------------------------------------------------
// Subscriptions
// ---------------------------------------------------------------------------

/**
 * Everything the account screen needs in one call: current plan, entitlement, trial
 * eligibility, billing history and the audit trail.
 *
 * The device id travels with it because trial eligibility is part of the answer — the
 * screen has to know whether to offer "7 días gratis" or go straight to the paid price.
 */
export async function getSubscription(token: string): Promise<SubscriptionOverview> {
  return request<SubscriptionOverview>(
    `/api/subscription?deviceId=${encodeURIComponent(getDeviceId())}`,
    { method: 'GET' },
    token,
  )
}

/**
 * Opens a checkout and hands back Mercado Pago's own hosted page — the card form, 3-D
 * Secure if the bank asks for it, all of it happens over there, not in this app. The
 * caller's whole job with the result is `window.location.href = initPoint`; whether the
 * subscription actually goes through is unknown here, and shows up later once the payer
 * is sent back (see `syncSubscription`) or the webhook lands.
 *
 * `payerEmail` is the Mercado Pago account that will pay — the only one Mercado Pago lets
 * through. Left out, the server keeps the open checkout's address or the one already saved
 * on the account, and refuses (`payer_email_required`) when it has neither: it no longer
 * guesses from the login. A different one closes the open checkout and opens a new one for
 * it, and is kept as the account's own.
 */
export async function startCheckout(token: string, payerEmail?: string): Promise<CheckoutStart> {
  return request<CheckoutStart>(
    '/api/subscription/checkout',
    {
      method: 'POST',
      body: JSON.stringify({ deviceId: getDeviceId(), payerEmail }),
    },
    token,
  )
}

/**
 * Stops automatic renewal. Access continues until the end of the paid period, and the
 * reply's `cancellation` says whether any money is going to move at all — cancelling
 * inside the free week means the first debit is never attempted.
 */
export async function cancelSubscription(token: string): Promise<SubscriptionOverview> {
  return request<SubscriptionOverview>('/api/subscription/cancel', { method: 'POST' }, token)
}

/** Puts a paused subscription back on its schedule. */
export async function resumeSubscription(token: string): Promise<SubscriptionOverview> {
  return request<SubscriptionOverview>('/api/subscription/resume', { method: 'POST' }, token)
}

/** Re-reads the subscription from Mercado Pago. Used on return from checkout, where the
 * redirect normally beats the webhook, and as a manual "no aparece mi pago" escape. */
export async function syncSubscription(token: string): Promise<SubscriptionOverview> {
  return request<SubscriptionOverview>('/api/subscription/sync', { method: 'POST' }, token)
}

// ---------------------------------------------------------------------------
// Free daily metric unlocks
// ---------------------------------------------------------------------------

/**
 * Today's free-unlock allowance for the signed-in account, plus what it already bought
 * on `sourceHash`. Omitting the chat still answers how many are left today, just with an
 * empty unlock list.
 */
export async function getFreeUnlocks(token: string, sourceHash?: string): Promise<FreeUnlockState> {
  const query = sourceHash ? `?sourceHash=${encodeURIComponent(sourceHash)}` : ''
  return request<FreeUnlockState>(`/api/metric-unlocks${query}`, { method: 'GET' }, token)
}

/**
 * Spends one of the day's free unlocks on a free-tier metric, for one chat, and hands
 * back the allowance as it stands afterwards.
 *
 * Idempotent per (chat, metric, day), so re-asking for something already unlocked on
 * that chat is free — while the same metric on a different export is a separate unlock.
 * Rejections carry a `code`: `daily_limit_reached`, `vip_metric` (a Pro metric can never
 * be bought this way), `source_hash_required` or `vip_active`.
 */
export async function spendFreeUnlock(
  token: string,
  metricId: string,
  sourceHash: string,
): Promise<FreeUnlockState> {
  return request<FreeUnlockState>(
    '/api/metric-unlocks',
    {
      method: 'POST',
      body: JSON.stringify({ metricId, sourceHash }),
    },
    token,
  )
}

/** Local dev only; the backend refuses this outside Development + loopback. */
export async function toggleDevSubscription(token: string): Promise<{ simulatedSubscriptionActive: boolean }> {
  return request<{ simulatedSubscriptionActive: boolean }>(
    '/api/dev/subscription/toggle',
    { method: 'POST' },
    token,
  )
}

/** Local dev only: hands today's free unlocks back so the flow can be walked again.
 * Clears every chat's; `sourceHash` only picks which chat the reply describes. */
export async function resetDevFreeUnlocks(token: string, sourceHash?: string): Promise<FreeUnlockState> {
  const query = sourceHash ? `?sourceHash=${encodeURIComponent(sourceHash)}` : ''
  return request<FreeUnlockState>(`/api/dev/free-unlocks/reset${query}`, { method: 'POST' }, token)
}

/**
 * Publica el recorrido y devuelve el slug del link.
 *
 * `cardsJson` viaja ya recortado por `buildSharePayload` — el texto literal de
 * los mensajes nunca sale del navegador. El backend igual lo vuelve a recortar
 * por su cuenta antes de guardar nada.
 */
export async function createShare(
  token: string,
  payload: {
    chatName: string
    dateRangeLabel: string
    sourceHash: string
    language: string
    messageCount: number
    participantCount: number
    cardsJson: string
  },
): Promise<{ slug: string; expiresAtUtc: string }> {
  return request<{ slug: string; expiresAtUtc: string }>(
    '/api/shares',
    { method: 'POST', body: JSON.stringify(payload) },
    token,
  )
}

/** Lee un recorrido compartido. Deliberadamente sin token: es la única ruta de
 * la API que responde sin sesión, que es justamente el punto del link. */
export async function getSharedStory(slug: string): Promise<SharedStoryPayload> {
  return request<SharedStoryPayload>(`/api/shares/${encodeURIComponent(slug)}`)
}

/**
 * Borra un análisis guardado. Responde 204 sin cuerpo, así que no pasa por
 * `request` —que siempre intenta parsear JSON— y se resuelve acá.
 *
 * Un id de otra cuenta da 404, igual que uno inexistente: el backend no confirma
 * que exista algo ajeno.
 */
export async function deleteAnalysis(token: string, id: string): Promise<void> {
  const response = await fetch(`${API_BASE_URL}/api/analyses/${encodeURIComponent(id)}`, {
    method: 'DELETE',
    headers: { Authorization: `Bearer ${token}` },
  })

  if (!response.ok) {
    const { message, code, data } = readErrorBody(await response.text(), response.status)
    throw new ApiError(message, response.status, code, data)
  }
}

export async function saveAnalysis(
  token: string,
  payload: {
    chatName: string
    dateRangeLabel: string
    messageCount: number
    participantCount: number
    resultsJson: string
    sourceHash: string
  },
): Promise<SavedAnalysis> {
  return request<SavedAnalysis>(
    '/api/analyses',
    {
      method: 'POST',
      body: JSON.stringify(payload),
    },
    token,
  )
}
