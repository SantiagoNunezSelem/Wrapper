import { render, screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import type { ComponentProps } from 'react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { shellCopy } from '../../copy/shellCopy'
import { ApiError, startCheckout } from '../../lib/api'
import type { SubscriptionPlan } from '../../types'
import { ModalShell } from '../ModalShell'
import { PlanPurchaseFlow } from '../PlanPurchaseFlow'
import { TooltipProvider } from '../TooltipProvider'

// Only the checkout call is replaced: what these tests check is when it is made and for
// which address, and a real request has no place in a component test.
vi.mock('../../lib/api', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../../lib/api')>()),
  startCheckout: vi.fn(),
}))

const copy = shellCopy.es.subscriptionPage
const checkout = vi.mocked(startCheckout)

const plan: SubscriptionPlan = {
  amount: 7800,
  currencyId: 'ARS',
  frequency: 1,
  frequencyType: 'months',
  trialFrequency: 7,
  trialFrequencyType: 'days',
  name: 'Vistazo Pro',
  providerConfigured: true,
}

// El provider de tooltips es el de la raíz de la app: la cruz del modal de la ayuda lo usa.
function renderFlow(props: Partial<ComponentProps<typeof PlanPurchaseFlow>> = {}) {
  return render(
    <TooltipProvider>
      <PlanPurchaseFlow
        copy={copy}
        token="token"
        locale="es-AR"
        payerEmail={null}
        payerEmailLocked={false}
        plan={plan}
        trialAvailable={false}
        trialDeniedReason={null}
        {...props}
      />
    </TooltipProvider>,
  )
}

const askField = () => screen.getByLabelText(copy.payerEmailAskTitle)

/**
 * Mercado Pago only lets the account whose address the checkout was opened for pay it, and
 * the address a person signed in here with is often not that one. So the first purchase
 * guesses nothing: the button opens a panel that asks, empty, and the same button goes on
 * with what was typed.
 */
describe('PlanPurchaseFlow', () => {
  beforeEach(() => {
    checkout.mockReset()
    checkout.mockResolvedValue({ initPoint: '#mercado-pago', subscriptionId: 's1', resumed: false })
  })

  describe('la primera compra, sin mail guardado', () => {
    it('no trae ningún mail puesto: ni la línea "Vas a pagar con…" ni el de Google', () => {
      renderFlow()

      expect(screen.queryByText(copy.payerEmailLabel)).not.toBeInTheDocument()
      expect(screen.getByRole('button', { name: copy.buyCta })).toBeInTheDocument()
      expect(screen.queryByLabelText(copy.payerEmailAskTitle)).not.toBeInTheDocument()
    })

    it('el primer toque despliega el cartel y todavía no abre Mercado Pago', async () => {
      renderFlow()

      await userEvent.click(screen.getByRole('button', { name: copy.buyCta }))

      expect(checkout).not.toHaveBeenCalled()
      expect(askField()).toBeInTheDocument()
      expect(screen.getByText(copy.payerEmailAskBody)).toBeInTheDocument()
      // El mismo botón sigue: ahora es el que sigue a Mercado Pago, y el otro texto se va.
      expect(screen.getByRole('button', { name: copy.payerEmailAskCta })).toBeInTheDocument()
      expect(screen.queryByRole('button', { name: copy.buyCta })).not.toBeInTheDocument()
      expect(screen.queryByText(copy.checkoutHintRedirect)).not.toBeInTheDocument()
    })

    it('el campo arranca vacío, con el cursor adentro y sin dejar que el navegador autocomplete', async () => {
      renderFlow()

      await userEvent.click(screen.getByRole('button', { name: copy.buyCta }))

      const field = askField()
      expect(field).toHaveValue('')
      expect(field).toHaveFocus()
      expect(field).toHaveAttribute('autocomplete', 'off')
      expect(field).toHaveAttribute('inputmode', 'email')
      expect(field).toHaveAttribute('placeholder', copy.payerEmailAskPlaceholder)
      // Un nombre que no dice "email": los navegadores deciden qué sugerir por el nombre.
      expect(field).toHaveAttribute('name', 'mp-account')
    })

    it('un mail que no parece mail avisa debajo del campo y no abre nada', async () => {
      renderFlow()

      await userEvent.click(screen.getByRole('button', { name: copy.buyCta }))
      await userEvent.type(askField(), 'ana@')
      await userEvent.click(screen.getByRole('button', { name: copy.payerEmailAskCta }))

      expect(checkout).not.toHaveBeenCalled()
      expect(screen.getByRole('alert')).toHaveTextContent(copy.payerEmailInvalid)
      expect(askField()).toHaveAttribute('aria-invalid', 'true')

      // El aviso se va apenas la persona vuelve a escribir.
      await userEvent.type(askField(), 'x')
      expect(screen.queryByRole('alert')).not.toBeInTheDocument()
    })

    it('con el campo vacío también avisa, en vez de abrir un checkout sin pagador', async () => {
      renderFlow()

      await userEvent.click(screen.getByRole('button', { name: copy.buyCta }))
      await userEvent.click(screen.getByRole('button', { name: copy.payerEmailAskCta }))

      expect(checkout).not.toHaveBeenCalled()
      expect(screen.getByRole('alert')).toHaveTextContent(copy.payerEmailInvalid)
    })

    it('con un mail válido abre el checkout para ese mail, sin los espacios de los costados', async () => {
      renderFlow()

      await userEvent.click(screen.getByRole('button', { name: copy.buyCta }))
      await userEvent.type(askField(), '  ana@hotmail.com ')
      await userEvent.click(screen.getByRole('button', { name: copy.payerEmailAskCta }))

      expect(checkout).toHaveBeenCalledTimes(1)
      expect(checkout).toHaveBeenCalledWith('token', 'ana@hotmail.com')
    })

    it('Enter hace lo mismo que el botón', async () => {
      renderFlow()

      await userEvent.click(screen.getByRole('button', { name: copy.buyCta }))
      await userEvent.type(askField(), 'ana@hotmail.com{Enter}')

      expect(checkout).toHaveBeenCalledWith('token', 'ana@hotmail.com')
    })

    it('al abrirse el checkout el cartel se va y el mail queda a la vista, para poder cambiarlo', async () => {
      renderFlow()

      await userEvent.click(screen.getByRole('button', { name: copy.buyCta }))
      await userEvent.type(askField(), 'ana@hotmail.com')
      await userEvent.click(screen.getByRole('button', { name: copy.payerEmailAskCta }))

      expect(await screen.findByText(copy.payerEmailLabel)).toBeInTheDocument()
      expect(screen.getByText('ana@hotmail.com')).toBeInTheDocument()
      expect(screen.getByRole('button', { name: copy.payerEmailChange })).toBeInTheDocument()
      expect(screen.queryByLabelText(copy.payerEmailAskTitle)).not.toBeInTheDocument()
    })

    it('"Cancelar" cierra el cartel sin guardar nada: la próxima vez vuelve a preguntar, vacío', async () => {
      renderFlow()

      await userEvent.click(screen.getByRole('button', { name: copy.buyCta }))
      await userEvent.type(askField(), 'ana@hotmail.com')
      await userEvent.click(screen.getByRole('button', { name: copy.payerEmailCancel }))

      expect(screen.queryByLabelText(copy.payerEmailAskTitle)).not.toBeInTheDocument()
      expect(screen.queryByText(copy.payerEmailLabel)).not.toBeInTheDocument()
      expect(screen.getByText(copy.checkoutHintRedirect)).toBeInTheDocument()

      await userEvent.click(screen.getByRole('button', { name: copy.buyCta }))

      expect(askField()).toHaveValue('')
      expect(checkout).not.toHaveBeenCalled()
    })

    it('Escape cierra el cartel', async () => {
      renderFlow()

      await userEvent.click(screen.getByRole('button', { name: copy.buyCta }))
      await userEvent.keyboard('{Escape}')

      expect(screen.queryByLabelText(copy.payerEmailAskTitle)).not.toBeInTheDocument()
      expect(screen.getByRole('button', { name: copy.buyCta })).toBeInTheDocument()
    })

    it('dentro de un popover, Escape cierra el cartel y recién el siguiente cierra el popover', async () => {
      const onDismiss = vi.fn()
      render(
        <ModalShell onDismiss={onDismiss} label="Desbloquear VIP">
          <PlanPurchaseFlow
            copy={copy}
            token="token"
            locale="es-AR"
            payerEmail={null}
            payerEmailLocked={false}
            plan={plan}
            trialAvailable={false}
            trialDeniedReason={null}
          />
        </ModalShell>,
      )

      await userEvent.click(screen.getByRole('button', { name: copy.buyCta }))
      await userEvent.keyboard('{Escape}')

      expect(screen.queryByLabelText(copy.payerEmailAskTitle)).not.toBeInTheDocument()
      expect(onDismiss).not.toHaveBeenCalled()

      await userEvent.keyboard('{Escape}')

      expect(onDismiss).toHaveBeenCalledTimes(1)
    })

    it('si Mercado Pago no abre el checkout, el cartel sigue abierto con lo que se escribió', async () => {
      checkout.mockRejectedValue(new ApiError('No pudimos…', 502, 'provider_unreachable'))
      renderFlow()

      await userEvent.click(screen.getByRole('button', { name: copy.buyCta }))
      await userEvent.type(askField(), 'ana@hotmail.com')
      await userEvent.click(screen.getByRole('button', { name: copy.payerEmailAskCta }))

      expect(await screen.findByText(copy.checkoutErrors.provider_unreachable)).toBeInTheDocument()
      expect(askField()).toHaveValue('ana@hotmail.com')
      expect(screen.getByRole('button', { name: copy.payerEmailAskCta })).toBeEnabled()
    })

    it('si el servidor dice que el mail no es válido, lo marca en el campo', async () => {
      checkout.mockRejectedValue(new ApiError('That is not a valid email address.', 400, 'invalid_payer_email'))
      renderFlow()

      await userEvent.click(screen.getByRole('button', { name: copy.buyCta }))
      await userEvent.type(askField(), 'ana@hotmail.com')
      await userEvent.click(screen.getByRole('button', { name: copy.payerEmailAskCta }))

      expect(await screen.findByRole('alert')).toHaveTextContent(copy.payerEmailInvalid)
      expect(askField()).toHaveValue('ana@hotmail.com')
    })
  })

  describe('con un mail guardado en la cuenta', () => {
    it('no pregunta: el botón abre el checkout con ese mail y la línea ya está a la vista', async () => {
      renderFlow({ payerEmail: 'ana@hotmail.com' })

      expect(screen.getByText(copy.payerEmailLabel)).toBeInTheDocument()
      expect(screen.getByText('ana@hotmail.com')).toBeInTheDocument()

      await userEvent.click(screen.getByRole('button', { name: copy.buyCta }))

      expect(screen.queryByLabelText(copy.payerEmailAskTitle)).not.toBeInTheDocument()
      expect(checkout).toHaveBeenCalledWith('token', 'ana@hotmail.com')
    })

    it('"Cambiar" abre el campo con el mail guardado, y tampoco ahí se autocompleta', async () => {
      renderFlow({ payerEmail: 'ana@hotmail.com' })

      await userEvent.click(screen.getByRole('button', { name: copy.payerEmailChange }))

      const field = screen.getByLabelText(copy.payerEmailInputLabel)
      expect(field).toHaveValue('ana@hotmail.com')
      expect(field).toHaveAttribute('autocomplete', 'off')
    })

    it('al borrar el mail para escribir otro, el campo no desaparece', async () => {
      renderFlow({ payerEmail: 'ana@hotmail.com' })

      await userEvent.click(screen.getByRole('button', { name: copy.payerEmailChange }))
      await userEvent.clear(screen.getByLabelText(copy.payerEmailInputLabel))

      expect(screen.getByLabelText(copy.payerEmailInputLabel)).toHaveValue('')
    })

    it('si el servidor no tiene el mail (la pantalla estaba desactualizada), pregunta como la primera vez', async () => {
      checkout.mockRejectedValue(new ApiError('Mercado Pago needs the email…', 400, 'payer_email_required'))
      renderFlow({ payerEmail: 'ana@hotmail.com' })

      await userEvent.click(screen.getByRole('button', { name: copy.buyCta }))

      expect(await screen.findByLabelText(copy.payerEmailAskTitle)).toHaveValue('')
      expect(screen.queryByText(copy.genericError)).not.toBeInTheDocument()
    })
  })

  /**
   * El «?» adentro de los campos donde se escribe el mail: abre un video que muestra dónde se ve
   * ese mail en la app de Mercado Pago. Lo de adentro del video se prueba en MailHelp.test.tsx.
   */
  describe('ayuda para encontrar el mail', () => {
    // jsdom no reproduce video: alcanza con que pedirlo no explote.
    let play: ReturnType<typeof vi.spyOn>

    beforeEach(() => {
      play = vi.spyOn(HTMLMediaElement.prototype, 'play').mockResolvedValue(undefined)
    })

    afterEach(() => {
      play.mockRestore()
    })

    const help = () => screen.getByRole('button', { name: copy.payerEmailHelp })

    it('mientras no hay un campo para escribir el mail no hay «?»', () => {
      renderFlow()

      expect(screen.queryByRole('button', { name: copy.payerEmailHelp })).not.toBeInTheDocument()
    })

    it('el campo del primer pago lo trae adentro, pegado al campo', async () => {
      renderFlow()

      await userEvent.click(screen.getByRole('button', { name: copy.buyCta }))

      expect(help().parentElement).toHaveClass('plan-field')
      expect(help().parentElement).toContainElement(askField())
    })

    it('abrirla no manda nada ni toca lo que ya se escribió', async () => {
      renderFlow()
      await userEvent.click(screen.getByRole('button', { name: copy.buyCta }))
      await userEvent.type(askField(), 'ana@hotmail.com')

      await userEvent.click(help())

      expect(screen.getByRole('dialog', { name: copy.mailHelp.title })).toBeInTheDocument()
      await userEvent.click(screen.getByRole('button', { name: copy.mailHelp.done }))

      expect(screen.queryByRole('dialog', { name: copy.mailHelp.title })).not.toBeInTheDocument()
      expect(checkout).not.toHaveBeenCalled()
      expect(askField()).toHaveValue('ana@hotmail.com')
    })

    it('el campo de "Cambiar" también lo trae', async () => {
      renderFlow({ payerEmail: 'ana@hotmail.com' })

      await userEvent.click(screen.getByRole('button', { name: copy.payerEmailChange }))

      expect(help().parentElement).toContainElement(screen.getByLabelText(copy.payerEmailInputLabel))
    })

    it('dentro de un popover, Escape cierra la ayuda y recién el siguiente cierra el popover', async () => {
      const onDismiss = vi.fn()
      render(
        <TooltipProvider>
          <ModalShell onDismiss={onDismiss} label="Desbloquear VIP">
            <PlanPurchaseFlow
              copy={copy}
              token="token"
              locale="es-AR"
              payerEmail={null}
              payerEmailLocked={false}
              plan={plan}
              trialAvailable={false}
              trialDeniedReason={null}
            />
          </ModalShell>
        </TooltipProvider>,
      )
      await userEvent.click(screen.getByRole('button', { name: copy.buyCta }))
      await userEvent.click(help())

      await userEvent.keyboard('{Escape}')

      expect(screen.queryByRole('dialog', { name: copy.mailHelp.title })).not.toBeInTheDocument()
      expect(onDismiss).not.toHaveBeenCalled()
      // El campo sigue donde estaba.
      expect(askField()).toBeInTheDocument()

      await userEvent.keyboard('{Escape}')

      expect(onDismiss).toHaveBeenCalledTimes(1)
    })
  })

  describe('casos aparte', () => {
    it('con el comprador de prueba forzado nunca pregunta, y no manda mail', async () => {
      renderFlow({ payerEmail: 'test_user_1@testuser.com', payerEmailLocked: true })

      expect(screen.getByText('test_user_1@testuser.com')).toBeInTheDocument()
      await userEvent.click(screen.getByRole('button', { name: copy.buyCta }))

      expect(screen.queryByLabelText(copy.payerEmailAskTitle)).not.toBeInTheDocument()
      expect(checkout).toHaveBeenCalledWith('token', undefined)
    })

    it('sin pagos configurados no hay botón ni cartel', () => {
      renderFlow({ plan: { ...plan, providerConfigured: false } })

      expect(screen.getByText(copy.paymentsDisabled)).toBeInTheDocument()
      expect(screen.queryByRole('button', { name: copy.buyCta })).not.toBeInTheDocument()
    })
  })
})
