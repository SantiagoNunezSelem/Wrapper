import { render, screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { shellCopy } from '../../copy/shellCopy'
import { ApiError, startCheckout } from '../../lib/api'
import { SubscriptionPage } from '../SubscriptionPage'
import { TooltipProvider } from '../TooltipProvider'
import type {
  SubscriptionActions,
  SubscriptionOverview,
  SubscriptionRecord,
  UserProfile,
} from '../../types'

// Only the checkout call is replaced: the tests below check which address it is opened
// for, and a real request (or a real redirect) has no place in a component test.
vi.mock('../../lib/api', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../../lib/api')>()),
  startCheckout: vi.fn(),
}))

const copy = shellCopy.es.subscriptionPage

const user: UserProfile = {
  id: 'u1',
  email: 'santi@example.com',
  displayName: 'Santi',
  avatarUrl: null,
  isAdmin: false,
  hasUsedTrial: false,
  hasVipAccess: false,
  subscriptionState: 'inactiva',
  hasAiConsent: false,
  aiEnabled: true,
  paymentsEnabled: true,
  checkoutTestPayerEmail: null,
  preferredLanguage: 'es',
}

const noActions: SubscriptionActions = {
  canSubscribe: false,
  canResumeCheckout: false,
  canCancel: false,
  canResume: false,
}

function record(overrides: Partial<SubscriptionRecord> = {}): SubscriptionRecord {
  return {
    id: 's1',
    status: 'activa',
    planType: 'mensual',
    amount: 7800,
    currencyId: 'ARS',
    paymentProvider: 'mercadopago',
    paymentMethodLabel: 'visa ···· 6411',
    externalSubscriptionId: 'pre-1',
    trialStartsAtUtc: null,
    trialEndsAtUtc: null,
    subscriptionStartsAtUtc: '2026-07-01T00:00:00Z',
    nextBillingAtUtc: '2026-09-01T00:00:00Z',
    lastPaymentAtUtc: '2026-08-01T00:00:00Z',
    cancelledAtUtc: null,
    graceEndsAtUtc: null,
    pausedAtUtc: null,
    lastSyncedAtUtc: '2026-08-26T10:00:00Z',
    trialWasApplied: false,
    isDevSimulated: false,
    hasAccess: true,
    autoRenewEnabled: true,
    accessUntilUtc: '2026-09-01T00:00:00Z',
    checkoutUrl: null,
    payerEmail: null,
    pendingReason: null,
    pendingReasonKind: null,
    paymentInProgress: false,
    createdAtUtc: '2026-07-01T00:00:00Z',
    ...overrides,
  }
}

function overview(
  current: SubscriptionRecord | null,
  actions: Partial<SubscriptionActions> = {},
): SubscriptionOverview {
  return {
    plan: {
      amount: 7800,
      currencyId: 'ARS',
      frequency: 1,
      frequencyType: 'months',
      trialFrequency: 7,
      trialFrequencyType: 'days',
      name: 'Vistazo Pro',
      providerConfigured: true,
    },
    current,
    hasVipAccess: current?.hasAccess ?? false,
    isAdmin: false,
    accessFromAdminOverride: false,
    trialAvailable: false,
    trialDeniedReason: null,
    actions: { ...noActions, ...actions },
    manageUrl: 'https://www.mercadopago.com.ar/subscriptions',
    history: current ? [current] : [],
    invoices: [],
    events: [],
    warning: null,
    cancellation: null,
  }
}

function renderPage(data: SubscriptionOverview | null, props: Record<string, unknown> = {}) {
  const handlers = {
    onBack: vi.fn(),
    onLanguageToggle: vi.fn(),
    onCancel: vi.fn(),
    onResume: vi.fn(),
    onRefresh: vi.fn(),
    onSignIn: vi.fn(),
    onHelp: vi.fn(),
  }

  render(
    <TooltipProvider>
      <SubscriptionPage
        language="es"
        copy={copy}
        user={user}
        token="token"
        overview={data}
        busyAction={null}
        error=""
        {...handlers}
        {...props}
      />
    </TooltipProvider>,
  )

  return handlers
}

describe('SubscriptionPage', () => {
  describe('encabezado', () => {
    it('muestra la inicial en el mismo círculo que el resto de la app, no el nombre escrito', () => {
      renderPage(overview(record()))

      expect(screen.getByRole('img', { name: user.displayName })).toHaveTextContent(/^S$/)
    })
  })

  /**
   * Lo que se vio en producción con las tarjetas de prueba: después de pagar, la pantalla
   * decía "no se te cobró nada" y ofrecía comprar de nuevo; y una suscripción que había
   * terminado hacía semanas seguía diciendo "conservás el acceso hasta que termine el
   * período".
   */
  describe('cada situación con sus palabras', () => {
    it('recién vuelto de Mercado Pago dice que lo está verificando, no que no lo terminaste', () => {
      renderPage(
        overview(
          record({ status: 'pendiente', hasAccess: false, phase: 'checkout_open', checkoutUrl: 'https://mp.test/subscribe/pre-1' }),
          { canResumeCheckout: true },
        ),
        { confirmingCheckout: true },
      )

      expect(screen.getByText(copy.confirmingStatus)).toBeInTheDocument()
      expect(screen.getByText(copy.liveUpdating)).toBeInTheDocument()
      expect(screen.queryByText(copy.checkoutOpenHint)).not.toBeInTheDocument()
    })

    it('con el pago ya hecho dice "confirmando", sin "Comprar" ni "Descartar"', () => {
      renderPage(
        overview(record({ status: 'pendiente', hasAccess: false, phase: 'processing', checkoutUrl: null }), {
          canSubscribe: false,
          canCancel: false,
        }),
      )

      // En el cartel y en el historial: los dos lo cuentan igual.
      expect(screen.getAllByText(copy.processingStatus)).toHaveLength(2)
      expect(screen.getByText(copy.processingHint)).toBeInTheDocument()
      expect(screen.queryByRole('button', { name: copy.buyCta })).not.toBeInTheDocument()
      expect(screen.queryByText(copy.discardCheckoutCta)).not.toBeInTheDocument()
      expect(screen.queryByText(copy.checkoutOpenHint)).not.toBeInTheDocument()
    })

    it('una suscripción que ya terminó lo dice con la fecha, y no promete acceso', () => {
      renderPage(
        overview(
          record({
            status: 'cancelada',
            phase: 'ended',
            hasAccess: false,
            autoRenewEnabled: false,
            accessUntilUtc: null,
            nextBillingAtUtc: '2026-09-29T12:00:00Z',
          }),
          { canSubscribe: true },
        ),
      )

      expect(screen.getAllByText(copy.endedStatus)).toHaveLength(2)
      expect(screen.getByText(/^Tu suscripción terminó el .+\. Ya no tenés acceso Pro\.$/)).toBeInTheDocument()
      expect(screen.queryByText(copy.statusHints.cancelada)).not.toBeInTheDocument()
      // Sin la tarjeta del plan: su "Acceso hasta el" era una fecha pasada leída como futura.
      expect(screen.queryByText(copy.endsOn)).not.toBeInTheDocument()
      expect(screen.getByText(copy.resubscribeTitle)).toBeInTheDocument()
    })

    it('cancelada con acceso todavía dice hasta qué día, con la fecha', () => {
      renderPage(
        overview(
          record({
            status: 'cancelada',
            phase: 'cancelled',
            hasAccess: true,
            autoRenewEnabled: false,
            accessUntilUtc: '2099-09-01T12:00:00Z',
            nextBillingAtUtc: '2099-09-01T12:00:00Z',
          }),
        ),
      )

      expect(screen.getByText(/^No se renueva más\. Conservás el acceso Pro hasta el .*2099\.$/)).toBeInTheDocument()
    })

    it('un intento que no fue a ningún lado no se presenta como una suscripción', () => {
      renderPage(
        overview(record({ status: 'cancelada', phase: 'abandoned', hasAccess: false, autoRenewEnabled: false }), {
          canSubscribe: true,
        }),
      )

      expect(screen.queryByText(copy.statuses.cancelada)).not.toBeInTheDocument()
      expect(screen.queryByText(copy.endedStatus)).not.toBeInTheDocument()
      expect(screen.getByText(copy.plansTitle)).toBeInTheDocument()
    })

    it('una tarjeta rechazada con semana gratis se avisa aunque Mercado Pago no diga el motivo', () => {
      // Visto con OTHE y CALL: Mercado Pago cancela el intento y no manda ningún motivo.
      renderPage(
        overview(
          record({
            status: 'cancelada',
            phase: 'declined',
            hasAccess: false,
            autoRenewEnabled: false,
            pendingReason: 'checkout_refused',
            pendingReasonKind: 'declined',
          }),
          { canSubscribe: true },
        ),
      )

      expect(screen.getAllByText(copy.checkoutRejectedStatus).length).toBeGreaterThan(0)
      expect(screen.getByText(copy.pendingReasons.checkout_refused, { exact: false })).toBeInTheDocument()
      expect(screen.getByText(copy.reasonActions.other_method, { exact: false })).toBeInTheDocument()
    })

    it('un rechazo sin motivo sugiere otra tarjeta antes que el banco', () => {
      renderPage(
        overview(
          record({
            status: 'cancelada',
            phase: 'declined',
            hasAccess: false,
            pendingReason: 'cc_rejected_other_reason',
            pendingReasonKind: 'declined',
          }),
          { canSubscribe: true },
        ),
      )

      expect(screen.getByText(copy.reasonActions.other_method, { exact: false })).toBeInTheDocument()
      expect(screen.queryByText(copy.reasonActions.call_bank, { exact: false })).not.toBeInTheDocument()
    })

    it('las fechas de cobro son las del día de Mercado Pago (UTC)', () => {
      // Un débito a las 02:47 UTC del 23 es el 22 a la noche en Argentina; Mercado Pago dice "23".
      renderPage(
        overview(
          record({
            status: 'activa',
            phase: 'activa',
            nextBillingAtUtc: '2026-11-23T02:47:25Z',
            accessUntilUtc: '2026-11-23T02:47:25Z',
          }),
        ),
      )

      // En el cartel y en la tarjeta del plan: los dos con el día de Mercado Pago.
      expect(screen.getAllByText(/23 nov 2026/).length).toBeGreaterThan(0)
      expect(screen.queryByText(/22 nov 2026/)).not.toBeInTheDocument()
    })

    it('cuando el pago que se estaba esperando se confirma, avisa "¡Listo!" sin recargar', () => {
      const props = {
        language: 'es' as const,
        copy,
        user,
        token: 'token',
        busyAction: null,
        error: '',
        onBack: vi.fn(),
        onLanguageToggle: vi.fn(),
        onCancel: vi.fn(),
        onResume: vi.fn(),
        onRefresh: vi.fn(),
        onSignIn: vi.fn(),
        onHelp: vi.fn(),
      }
      const { rerender } = render(
        <TooltipProvider>
          <SubscriptionPage
            {...props}
            overview={overview(record({ status: 'pendiente', hasAccess: false, phase: 'processing' }))}
          />
        </TooltipProvider>,
      )

      rerender(
        <TooltipProvider>
          <SubscriptionPage
            {...props}
            overview={overview(
              record({ status: 'trial', phase: 'trial', trialWasApplied: true, trialEndsAtUtc: '2099-01-01T00:00:00Z' }),
            )}
          />
        </TooltipProvider>,
      )

      expect(screen.getByText(copy.trialActivatedNote)).toBeInTheDocument()
    })
  })

  describe('medio de pago', () => {
    it('dice "Dinero en cuenta", no el id de Mercado Pago', () => {
      // Lo que se veía era el id crudo: "account_money".
      renderPage(overview(record({ paymentMethodLabel: 'account_money' })))

      expect(screen.getByText('Dinero en cuenta')).toBeInTheDocument()
      expect(screen.queryByText(/account_money/)).not.toBeInTheDocument()
    })

    it('una tarjeta se lee con su marca y conserva los últimos dígitos', () => {
      renderPage(overview(record({ paymentMethodLabel: 'visa ···· 6411' })))

      expect(screen.getByText('Visa ···· 6411')).toBeInTheDocument()
    })
  })

  describe('Pro de regalo', () => {
    it('dice hasta cuándo y que no se cobra nada', () => {
      renderPage({ ...overview(null), hasVipAccess: true, courtesyUntilUtc: '2026-12-10T12:00:00Z' })

      expect(screen.getByText(/^Tenés Pro de regalo hasta el .+\. No se te cobra nada\.$/)).toBeInTheDocument()
    })

    it('sin vencimiento no inventa una fecha', () => {
      renderPage({ ...overview(null), hasVipAccess: true, courtesyUntilUtc: '2099-12-31T00:00:00Z' })

      expect(screen.getByText(copy.courtesyNoteForever)).toBeInTheDocument()
    })
  })

  describe('actividad de la cuenta', () => {
    // Tópicos de webhook y transiciones de estado: un diagnóstico para quien administra la
    // facturación, no algo que un cliente pueda leer.
    const event = {
      id: 'e1',
      topic: 'subscription_preapproval',
      action: 'updated',
      resultingStatus: 'activa',
      notes: 'activa → activa',
      createdAtUtc: '2026-09-10T03:16:00Z',
    }

    it('no se le muestra a un usuario común', () => {
      renderPage({ ...overview(record()), events: [event] })

      expect(screen.queryByText(copy.eventsTitle)).not.toBeInTheDocument()
    })

    it('sí se le muestra a un admin', () => {
      renderPage({ ...overview(record()), isAdmin: true, events: [event] })

      expect(screen.getByText(copy.eventsTitle)).toBeInTheDocument()
    })
  })

  describe('pago en proceso', () => {
    it('explica POR QUÉ está pendiente en vez de repetir la palabra', () => {
      renderPage(
        overview(
          record({
            status: 'pendiente',
            hasAccess: false,
            autoRenewEnabled: false,
            paymentInProgress: true,
            pendingReason: 'pending_contingency',
          }),
        ),
      )

      expect(screen.getByText(copy.pendingReasons.pending_contingency, { exact: false })).toBeInTheDocument()
    })

    it('un status_detail que no conocemos cae en el texto genérico, nunca en el código crudo', () => {
      renderPage(
        overview(
          record({
            status: 'pendiente',
            hasAccess: false,
            paymentInProgress: true,
            pendingReason: 'algo_que_mercado_pago_agregue',
          }),
        ),
      )

      expect(screen.getByText(copy.pendingReasonFallback, { exact: false })).toBeInTheDocument()
      expect(screen.queryByText(/algo_que_mercado_pago_agregue/)).not.toBeInTheDocument()
    })

    it('un rechazo dice el motivo con la tarjeta y el monto, y qué hacer', () => {
      renderPage(
        overview(
          record({
            status: 'pago_fallido',
            amount: 4990,
            paymentMethodLabel: 'visa ···· 6411',
            pendingReason: 'cc_rejected_call_for_authorize',
            pendingReasonKind: 'declined',
          }),
        ),
      )

      expect(screen.getByText(/Tu banco tiene que autorizar el cobro de \$\s?4\.990 con Visa ···· 6411\./)).toBeInTheDocument()
      expect(screen.getByText(copy.reasonActions.call_bank, { exact: false })).toBeInTheDocument()
    })

    it('una tarjeta pasada de su límite (antes figuraba "procesando") se dice como rechazo', () => {
      renderPage(
        overview(
          record({
            status: 'pago_fallido',
            paymentMethodLabel: null,
            pendingReason: 'cc_amount_rate_limit_exceeded',
            pendingReasonKind: 'declined',
          }),
        ),
      )

      expect(screen.getByText('El cobro supera el límite de tu tarjeta.', { exact: false })).toBeInTheDocument()
      expect(screen.getByText(copy.reasonActions.other_method, { exact: false })).toBeInTheDocument()
    })

    it('una devolución o una disputa se cuentan como lo que son, sin "qué hacer"', () => {
      renderPage(
        overview(record({ status: 'activa', pendingReason: 'in_process', pendingReasonKind: 'disputed' })),
      )

      expect(screen.getByText(copy.disputedReason, { exact: false })).toBeInTheDocument()
      expect(screen.queryByText(copy.reasonActionLabel, { exact: false })).not.toBeInTheDocument()
    })

    it('un pago que sigue en curso no pide hacer nada', () => {
      renderPage(
        overview(
          record({
            status: 'pendiente',
            hasAccess: false,
            paymentInProgress: true,
            pendingReason: 'pending_contingency',
            pendingReasonKind: 'in_progress',
          }),
        ),
      )

      expect(screen.queryByText(copy.reasonActionLabel, { exact: false })).not.toBeInTheDocument()
    })

    it('sin checkout para retomar no inventa un link muerto', () => {
      renderPage(
        overview(record({ status: 'pendiente', hasAccess: false, paymentInProgress: true, checkoutUrl: null })),
      )

      expect(screen.queryByRole('link', { name: copy.resumeCheckoutCta })).not.toBeInTheDocument()
      // Pero sí sigue diciendo que lo estamos mirando solos, que es la parte que evita
      // que alguien que ya pagó crea que se perdió la plata.
      expect(screen.getByText(copy.processingNext)).toBeInTheDocument()
      expect(screen.getByText(copy.liveUpdating)).toBeInTheDocument()
    })
  })

  /**
   * El caso que motivó la separación: alguien abre el checkout, se arrepiente y cierra la
   * pestaña. Por dentro queda igual de `pendiente` que un cobro en curso, pero no se
   * intentó cobrar nada — y decirle "Pendiente de pago" lo hace pensar que tiene plata
   * dando vueltas.
   */
  describe('checkout que se abrió y no se terminó', () => {
    const abandoned = () =>
      record({
        status: 'pendiente',
        hasAccess: false,
        autoRenewEnabled: false,
        paymentInProgress: false,
        pendingReason: null,
        checkoutUrl: 'https://mp.test/subscribe/pre-1',
      })

    it('no lo llama pago pendiente ni lo pinta como algo que atender', () => {
      renderPage(overview(abandoned(), { canResumeCheckout: true }))

      // Dos veces: el panel de arriba y la fila del historial. Las dos tienen que contar
      // la misma historia, o el historial desmiente al panel.
      expect(screen.getAllByText(copy.checkoutOpenStatus)).toHaveLength(2)
      expect(screen.queryByText(copy.statuses.pendiente)).not.toBeInTheDocument()
      expect(screen.queryByText(copy.statusHints.pendiente)).not.toBeInTheDocument()
    })

    it('dice explícitamente que no se cobró nada', () => {
      renderPage(overview(abandoned(), { canResumeCheckout: true }))

      expect(screen.getByText(copy.checkoutOpenHint)).toBeInTheDocument()
      expect(screen.getByText(copy.checkoutOpenPaidNote)).toBeInTheDocument()
      expect(screen.queryByText(copy.processingStatus)).not.toBeInTheDocument()
    })

    it('con la tarjeta rechazada dice el motivo sin llamarlo pago en curso', () => {
      // El intento terminó: no hay nada procesándose, pero sí algo que contar. Tampoco es
      // un checkout abandonado: el pagador llegó hasta el final y la tarjeta lo rebotó,
      // así que decirle que no llegó a completarlo sería falso.
      renderPage(
        overview(
          record({
            status: 'pendiente',
            hasAccess: false,
            paymentInProgress: false,
            pendingReason: 'cc_rejected_insufficient_amount',
            pendingReasonKind: 'declined',
            checkoutUrl: 'https://mp.test/subscribe/pre-1',
          }),
          { canResumeCheckout: true },
        ),
      )

      expect(screen.getByText(copy.checkoutRejectedHint)).toBeInTheDocument()
      expect(screen.queryByText(copy.checkoutOpenHint)).not.toBeInTheDocument()
      expect(
        screen.getByText(copy.pendingReasons.cc_rejected_insufficient_amount, { exact: false }),
      ).toBeInTheDocument()
    })

    it('igual ofrece retomarlo donde quedó', () => {
      renderPage(overview(abandoned(), { canResumeCheckout: true }))

      expect(screen.getByRole('link', { name: copy.resumeCheckoutCta })).toHaveAttribute(
        'href',
        'https://mp.test/subscribe/pre-1',
      )
    })

    it('no dibuja la tarjeta del plan: todavía no hay plan', () => {
      // Mercado Pago proyecta un día de inicio y un primer cobro apenas se abre el
      // checkout. Mostrarlos arriba de "Tu plan" describe una suscripción andando, que es
      // justo lo contrario de lo que dice el cartel de al lado.
      renderPage(
        overview(
          record({
            ...abandoned(),
            subscriptionStartsAtUtc: '2026-09-11T00:00:00Z',
            nextBillingAtUtc: '2026-09-18T00:00:00Z',
          }),
          { canResumeCheckout: true },
        ),
      )

      expect(screen.queryByText(copy.currentPlanTitle)).not.toBeInTheDocument()
      expect(screen.queryByText(copy.startedOn)).not.toBeInTheDocument()
    })

    it('deja descartar el intento desde el mismo cartel', async () => {
      // La acción vivía en la tarjeta del plan, que ya no se dibuja acá. Sin esto, un
      // checkout trabado no tendría salida.
      const handlers = renderPage(overview(abandoned(), { canCancel: true }))

      await userEvent.click(screen.getByRole('button', { name: copy.discardCheckoutCta }))
      await userEvent.click(screen.getByRole('button', { name: copy.discardCheckoutYes }))

      expect(handlers.onCancel).toHaveBeenCalledTimes(1)
    })
  })

  // Mercado Pago solo deja pagar a la cuenta cuyo mail es el del checkout, y cuando no
  // coincide rebota en su propia página, sin salida y sin avisarnos. Por eso el mail se
  // muestra (y se puede cambiar) antes de salir, y otra vez si la persona vuelve sin pagar.
  describe('mail de Mercado Pago', () => {
    const checkout = vi.mocked(startCheckout)

    beforeEach(() => {
      checkout.mockReset()
      checkout.mockResolvedValue({ initPoint: '#mercado-pago', subscriptionId: 's2', resumed: false })
    })

    const unfinished = (overrides: Partial<SubscriptionRecord> = {}) =>
      record({
        status: 'pendiente',
        hasAccess: false,
        autoRenewEnabled: false,
        paymentInProgress: false,
        checkoutUrl: 'https://mp.test/subscribe/pre-1',
        payerEmail: 'santi@example.com',
        ...overrides,
      })

    // La cuenta ya dijo con qué mail de Mercado Pago paga (el servidor lo guarda al abrir el
    // primer checkout y lo devuelve en la vista general). Sin eso la tarjeta del plan pregunta
    // antes de abrir nada: eso se prueba en PlanPurchaseFlow.test.tsx.
    const known = (data: SubscriptionOverview, email = 'santi@hotmail.com'): SubscriptionOverview => ({
      ...data,
      mercadoPagoEmail: email,
    })

    it('si Mercado Pago no responde, lo dice y sugiere reintentar', async () => {
      checkout.mockRejectedValue(new ApiError('No pudimos…', 502, 'provider_unreachable'))
      renderPage(known(overview(null, { canSubscribe: true })))

      await userEvent.click(screen.getByRole('button', { name: copy.buyCta }))

      expect(await screen.findByText(copy.checkoutErrors.provider_unreachable)).toBeInTheDocument()
    })

    it('nunca muestra el mensaje crudo del servidor', async () => {
      // Los conflictos llegan con un mensaje en inglés pensado para logs.
      checkout.mockRejectedValue(new ApiError('This account already has an active subscription.', 409, 'something_new'))
      renderPage(known(overview(null, { canSubscribe: true })))

      await userEvent.click(screen.getByRole('button', { name: copy.buyCta }))

      expect(await screen.findByText(copy.genericError)).toBeInTheDocument()
      expect(screen.queryByText(/active subscription/)).not.toBeInTheDocument()
    })

    it('sin mail guardado la tarjeta del plan no ofrece el de Google: el botón pregunta primero', async () => {
      renderPage(overview(null, { canSubscribe: true }))

      expect(screen.queryByText(copy.payerEmailLabel)).not.toBeInTheDocument()
      expect(screen.queryByText('santi@example.com')).not.toBeInTheDocument()

      await userEvent.click(screen.getByRole('button', { name: copy.buyCta }))

      expect(checkout).not.toHaveBeenCalled()
      expect(screen.getByLabelText(copy.payerEmailAskTitle)).toHaveValue('')
    })

    it('la tarjeta del plan dice con qué cuenta se va a pagar, y el botón usa la guardada tal cual', async () => {
      renderPage(known(overview(null, { canSubscribe: true })))

      expect(screen.getByText(copy.payerEmailLabel)).toBeInTheDocument()
      expect(screen.getByText('santi@hotmail.com')).toBeInTheDocument()
      // El de Google ya no se ofrece de antemano: es justo el que muchas veces no es.
      expect(screen.queryByText('santi@example.com')).not.toBeInTheDocument()

      await userEvent.click(screen.getByRole('button', { name: copy.buyCta }))

      expect(checkout).toHaveBeenCalledWith('token', 'santi@hotmail.com')
    })

    it('"Cambiar" deja abrir el pago a nombre de otra cuenta', async () => {
      renderPage(known(overview(null, { canSubscribe: true })))

      await userEvent.click(screen.getByRole('button', { name: copy.payerEmailChange }))
      const field = screen.getByLabelText(copy.payerEmailInputLabel)
      await userEvent.clear(field)
      await userEvent.type(field, 'otra.cuenta@hotmail.com')
      await userEvent.click(screen.getByRole('button', { name: copy.buyCta }))

      expect(checkout).toHaveBeenCalledWith('token', 'otra.cuenta@hotmail.com')
    })

    it('un mail que no es un mail no sale de la pantalla', async () => {
      renderPage(known(overview(null, { canSubscribe: true })))

      await userEvent.click(screen.getByRole('button', { name: copy.payerEmailChange }))
      const field = screen.getByLabelText(copy.payerEmailInputLabel)
      await userEvent.clear(field)
      await userEvent.type(field, 'otra.cuenta')
      await userEvent.click(screen.getByRole('button', { name: copy.buyCta }))

      expect(checkout).not.toHaveBeenCalled()
      expect(screen.getByText(copy.payerEmailInvalid)).toBeInTheDocument()
    })

    it('con un intento anterior, ofrece el mail guardado en la cuenta y no el de Google', () => {
      renderPage(known(overview(unfinished({ payerEmail: 'otra@hotmail.com' }), { canSubscribe: true }), 'otra@hotmail.com'))

      expect(screen.getAllByText('otra@hotmail.com', { exact: false }).length).toBeGreaterThan(0)
      expect(screen.queryByText('santi@example.com')).not.toBeInTheDocument()
    })

    it('con el comprador de prueba forzado no hay nada que cambiar', () => {
      renderPage(overview(null, { canSubscribe: true }), {
        user: { ...user, checkoutTestPayerEmail: 'test_user_1@testuser.com' },
      })

      expect(screen.getByText('test_user_1@testuser.com')).toBeInTheDocument()
      expect(screen.queryByRole('button', { name: copy.payerEmailChange })).not.toBeInTheDocument()
    })

    it('al volver sin pagar, muestra con qué cuenta y UN solo botón', () => {
      // Nada compitiendo con "Terminar el pago": ni un "Actualizar estado" (eso pasa solo),
      // ni la tarjeta del plan con su propio "Empezar" (haría lo mismo con otro nombre).
      renderPage(overview(unfinished(), { canResumeCheckout: true, canSubscribe: true, canCancel: true }))

      expect(screen.getByText('santi@example.com')).toBeInTheDocument()
      expect(screen.getByRole('link', { name: copy.resumeCheckoutCta })).toHaveAttribute(
        'href',
        'https://mp.test/subscribe/pre-1',
      )
      expect(screen.queryByRole('button', { name: /actualizar estado/i })).not.toBeInTheDocument()
      expect(screen.queryByRole('button', { name: copy.buyCta })).not.toBeInTheDocument()
      expect(screen.queryByText(copy.planName)).not.toBeInTheDocument()
    })

    it('dice qué hacer si Mercado Pago contestó que el mail no coincide', () => {
      // Mercado Pago lo rechaza en su página y no nos avisa: la persona vuelve a este mismo
      // pago sin terminar, y la salida tiene que estar al lado del mail.
      renderPage(overview(unfinished(), { canResumeCheckout: true, canSubscribe: true, canCancel: true }))

      expect(screen.getByText(copy.payerEmailMismatchHint)).toBeInTheDocument()
    })

    it('"Cambiar" en el pago sin terminar lo abre a nombre de otra cuenta', async () => {
      renderPage(overview(unfinished(), { canResumeCheckout: true }))

      await userEvent.click(screen.getByRole('button', { name: copy.payerEmailChange }))
      const field = screen.getByLabelText(copy.payerEmailInputLabel)
      await userEvent.clear(field)
      await userEvent.type(field, 'otra@hotmail.com')
      await userEvent.click(screen.getByRole('button', { name: copy.payerEmailContinue }))

      expect(checkout).toHaveBeenCalledWith('token', 'otra@hotmail.com')
    })

    it('con el mismo mail sigue siendo el link de siempre, sin abrir otro checkout', async () => {
      renderPage(overview(unfinished(), { canResumeCheckout: true }))

      await userEvent.click(screen.getByRole('button', { name: copy.payerEmailChange }))

      expect(screen.getByRole('link', { name: copy.resumeCheckoutCta })).toBeInTheDocument()
      expect(screen.queryByRole('button', { name: copy.payerEmailContinue })).not.toBeInTheDocument()
    })

    it('"Cancelar" vuelve a la línea con el mail original', async () => {
      renderPage(overview(unfinished(), { canResumeCheckout: true }))

      await userEvent.click(screen.getByRole('button', { name: copy.payerEmailChange }))
      await userEvent.type(screen.getByLabelText(copy.payerEmailInputLabel), 'xx')
      await userEvent.click(screen.getByRole('button', { name: copy.payerEmailCancel }))

      expect(screen.getByText('santi@example.com')).toBeInTheDocument()
      expect(screen.queryByLabelText(copy.payerEmailInputLabel)).not.toBeInTheDocument()
    })

    it('con un pago en curso deja volver al checkout, pero no cambiar de cuenta', () => {
      // `pending_challenge`: el banco pide que la persona confirme, y eso se hace en la
      // misma página de Mercado Pago. Abrirlo para otra cuenta dejaría ese cobro colgado.
      renderPage(
        overview(unfinished({ paymentInProgress: true, pendingReason: 'pending_challenge' }), {
          canResumeCheckout: true,
        }),
      )

      expect(screen.getByRole('link', { name: copy.resumeCheckoutCta })).toBeInTheDocument()
      expect(screen.queryByRole('button', { name: copy.payerEmailChange })).not.toBeInTheDocument()
    })

    it('descartar es un link dentro de la letra chica, no otro botón grande', () => {
      renderPage(overview(unfinished(), { canResumeCheckout: true, canCancel: true }))

      const discard = screen.getByRole('button', { name: copy.discardCheckoutCta })
      expect(discard).toHaveClass('subpage-text-link')
      expect(discard.closest('p')).toHaveTextContent(copy.discardCheckoutPrompt)
    })
  })

  describe('prueba gratis en la tarjeta del plan', () => {
    it('dice cuándo y cuánto es el primer cobro, antes del botón', () => {
      vi.useFakeTimers({ toFake: ['Date'] })
      vi.setSystemTime(new Date('2026-09-29T12:00:00'))

      renderPage({ ...overview(null, { canSubscribe: true }), trialAvailable: true })

      expect(screen.getByText(copy.trialToday)).toBeInTheDocument()
      expect(screen.getByText(copy.trialTodayDetail)).toBeInTheDocument()
      // 7 días desde hoy, con el precio del plan.
      expect(screen.getByText('6 oct')).toBeInTheDocument()
      expect(screen.getByText(/^Primer cobro de \$\s?7\.800$/)).toBeInTheDocument()
      expect(screen.getByText('Si cancelás antes del 6 oct, no se te cobra nada.')).toBeInTheDocument()

      vi.useRealTimers()
    })

    it('de noche promete la misma fecha que Mercado Pago, no la del día local', () => {
      // 23:30 en Argentina ya es el 30 en UTC: Mercado Pago agenda el cobro el 7 de octubre.
      vi.useFakeTimers({ toFake: ['Date'] })
      vi.setSystemTime(new Date('2026-09-29T23:30:00-03:00'))

      renderPage({ ...overview(null, { canSubscribe: true }), trialAvailable: true })

      expect(screen.getByText('7 oct')).toBeInTheDocument()

      vi.useRealTimers()
    })

    it('sin prueba disponible no promete ninguna fecha', () => {
      renderPage(overview(null, { canSubscribe: true }))

      expect(screen.queryByText(copy.trialToday)).not.toBeInTheDocument()
    })

    it('con 0 días de prueba en el plan no la nombra, aunque el backend la dé por disponible', () => {
      const data = { ...overview(null, { canSubscribe: true }), trialAvailable: true }
      renderPage({ ...data, plan: { ...data.plan, trialFrequency: 0 } })

      expect(screen.queryByText(copy.trialToday)).not.toBeInTheDocument()
      expect(screen.queryByText(/gratis/i)).not.toBeInTheDocument()
      expect(screen.getByRole('button', { name: copy.buyCta })).toBeInTheDocument()
    })

    it('con 0 días de prueba tampoco dice que la prueba ya fue usada', () => {
      const data = { ...overview(null, { canSubscribe: true }), trialDeniedReason: 'account_used' }
      renderPage({ ...data, plan: { ...data.plan, trialFrequency: 0 } })

      expect(screen.queryByText(new RegExp(copy.trialUnavailable))).not.toBeInTheDocument()
    })
  })

  describe('re-chequeo automático', () => {
    function returnToTab() {
      Object.defineProperty(document, 'visibilityState', { value: 'visible', configurable: true })
      document.dispatchEvent(new Event('visibilitychange'))
    }

    it('al volver a la pestaña con algo pendiente, le vuelve a preguntar a Mercado Pago', () => {
      const handlers = renderPage(
        overview(record({ status: 'pendiente', hasAccess: false, checkoutUrl: 'https://mp.test/x' }), {
          canResumeCheckout: true,
        }),
      )

      returnToTab()
      // Una vez por minuto como mucho: cada chequeo llega hasta Mercado Pago.
      returnToTab()

      expect(handlers.onRefresh).toHaveBeenCalledTimes(1)
    })

    it('sin nada pendiente no molesta a Mercado Pago', () => {
      const handlers = renderPage(overview(record()))

      returnToTab()

      expect(handlers.onRefresh).not.toHaveBeenCalled()
    })
  })

  describe('cancelar', () => {
    it('durante la prueba promete que NO se cobra nada', async () => {
      renderPage(
        overview(
          record({
            status: 'trial',
            trialEndsAtUtc: '2026-09-02T00:00:00Z',
            nextBillingAtUtc: '2026-09-02T00:00:00Z',
            lastPaymentAtUtc: null,
            trialWasApplied: true,
          }),
          { canCancel: true },
        ),
      )

      await userEvent.click(screen.getByRole('button', { name: copy.cancelCta }))

      // El texto de la prueba, no el genérico: cancelar antes del primer débito significa
      // que el cobro ni se intenta.
      expect(screen.getByText(/no se va a hacer/i)).toBeInTheDocument()
    })

    it('con un mes ya pagado promete el acceso hasta la fecha, no la ausencia de cobro', async () => {
      renderPage(overview(record(), { canCancel: true }))

      await userEvent.click(screen.getByRole('button', { name: copy.cancelCta }))

      expect(screen.getByText(/Mantenés el acceso Pro hasta/i)).toBeInTheDocument()
    })

    it('confirmar dispara onCancel una sola vez', async () => {
      const handlers = renderPage(overview(record(), { canCancel: true }))

      await userEvent.click(screen.getByRole('button', { name: copy.cancelCta }))
      await userEvent.click(screen.getByRole('button', { name: copy.cancelConfirmYes }))

      expect(handlers.onCancel).toHaveBeenCalledTimes(1)
    })

    it('se puede salir con Escape sin cancelar nada', async () => {
      const handlers = renderPage(overview(record(), { canCancel: true }))

      await userEvent.click(screen.getByRole('button', { name: copy.cancelCta }))
      expect(screen.getByRole('dialog')).toBeInTheDocument()

      await userEvent.keyboard('{Escape}')

      expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
      expect(handlers.onCancel).not.toHaveBeenCalled()
    })

    it('el aviso de qué pasó se muestra con lo que respondió el servidor', () => {
      const data = overview(record({ status: 'cancelada', autoRenewEnabled: false }))
      data.cancellation = { nothingWillBeCharged: true, alreadyCancelled: false, accessUntilUtc: null }

      renderPage(data)

      expect(screen.getByText(copy.cancelledNothingCharged)).toBeInTheDocument()
    })
  })

  describe('acciones', () => {
    it('sólo muestra los botones que el servidor habilita', () => {
      renderPage(overview(record({ status: 'pausada', autoRenewEnabled: false }), { canResume: true }))

      expect(screen.getByRole('button', { name: copy.resumeCta })).toBeInTheDocument()
      expect(screen.queryByRole('button', { name: copy.cancelCta })).not.toBeInTheDocument()
    })

    it('el link para cambiar la tarjeta abre Mercado Pago, que es donde se cambia', () => {
      renderPage(overview(record()))

      const link = screen.getByRole('link', { name: copy.changeCardCta })
      expect(link).toHaveAttribute('href', 'https://www.mercadopago.com.ar/subscriptions')
      expect(link).toHaveAttribute('target', '_blank')
    })
  })

  describe('estado de la renovación', () => {
    it('una suscripción cancelada dice hasta cuándo llega el acceso, no cuándo renueva', () => {
      renderPage(overview(record({ status: 'cancelada', autoRenewEnabled: false })))

      expect(screen.getByText(copy.endsOn)).toBeInTheDocument()
      expect(screen.queryByText(copy.renewsOn)).not.toBeInTheDocument()
      expect(screen.getByText(copy.autoRenewOff)).toBeInTheDocument()
    })

    it('una activa dice cuándo es el próximo cobro', () => {
      renderPage(overview(record()))

      expect(screen.getByText(copy.renewsOn)).toBeInTheDocument()
      expect(screen.getByText(copy.autoRenewOn)).toBeInTheDocument()
    })
  })

  describe('ayuda', () => {
    it('al pie hay un "¿Tuviste algún problema?" que lleva a la ayuda', async () => {
      const handlers = renderPage(overview(record()))

      expect(screen.getByText(copy.helpPrompt, { exact: false })).toBeInTheDocument()
      await userEvent.click(screen.getByRole('button', { name: copy.helpCta }))

      expect(handlers.onHelp).toHaveBeenCalled()
    })
  })
})
