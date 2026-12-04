import type { SubscriptionOverview, UserProfile } from '../types'

/**
 * The address a new checkout would be opened for, when there is one: the forced test payer,
 * or the Mercado Pago account this person already said they pay with (the server keeps it,
 * see `overview.mercadoPagoEmail`).
 *
 * Never the Google login. That was the default once, and it is the wrong guess often
 * enough — Mercado Pago only lets the account whose address the checkout was opened for
 * pay it, and turns everyone else away on its own page — so with nothing known this is null
 * and the plan card asks before opening anything.
 */
export function defaultPayerEmail(user: UserProfile, overview: SubscriptionOverview | null): string | null {
  return user.checkoutTestPayerEmail ?? overview?.mercadoPagoEmail ?? null
}

/** Only "does this look like an address" — which accounts exist is Mercado Pago's to say. */
export function isPlausibleEmail(value: string): boolean {
  return /^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(value.trim())
}
