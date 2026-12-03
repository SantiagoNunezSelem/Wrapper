import { fireEvent, render, screen, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { shellCopy } from '../../copy/shellCopy'
import { mailHelpVideo } from '../../lib/mailHelpVideo'
import { MailHelpSheet } from '../../shells/mobile/MailHelpSheet'
import { stubMatchMedia } from '../../test/setup'
import { MailHelpButton } from '../MailHelpButton'
import { MailHelpDialogContext } from '../mailHelpDialog'
import { TooltipProvider } from '../TooltipProvider'

const copy = shellCopy.es.subscriptionPage

// La cruz del modal usa el sistema de tooltips de la app, que arma el provider de la raíz.
function renderButton(sheet = false) {
  const button = <MailHelpButton label={copy.payerEmailHelp} copy={copy.mailHelp} />
  return render(
    <TooltipProvider>
      {sheet ? <MailHelpDialogContext.Provider value={MailHelpSheet}>{button}</MailHelpDialogContext.Provider> : button}
    </TooltipProvider>,
  )
}

const open = () => userEvent.click(screen.getByRole('button', { name: copy.payerEmailHelp }))
const video = () => document.querySelector('video') as HTMLVideoElement

/**
 * La ayuda del mail de Mercado Pago: un «?» que abre un video con los pasos para encontrarlo.
 * En escritorio es un modal que sólo indica los pasos; en teléfono, la hoja inferior que el shell
 * de mobile pone en su lugar, donde se puede ir y volver entre los pasos. En los dos el video es
 * uno solo, va de corrido y en bucle, y los pasos no lo tocan.
 *
 * jsdom no reproduce video: `play` se reemplaza para ver cuándo se lo pide, y `currentTime` por
 * una propiedad común para ver que nadie lo mueve.
 */
describe('ayuda para encontrar el mail de Mercado Pago', () => {
  let play: ReturnType<typeof vi.spyOn>

  beforeEach(() => {
    play = vi.spyOn(HTMLMediaElement.prototype, 'play').mockResolvedValue(undefined)
    Object.defineProperty(HTMLMediaElement.prototype, 'currentTime', {
      configurable: true,
      get() {
        return (this as { _t?: number })._t ?? 0
      },
      set(value: number) {
        ;(this as { _t?: number })._t = value
      },
    })
  })

  afterEach(() => {
    vi.restoreAllMocks()
    Reflect.deleteProperty(HTMLMediaElement.prototype, 'currentTime')
  })

  describe('el «?» y el modal de escritorio', () => {
    it('el «?» dice para qué es, y todavía no hay nada abierto', () => {
      renderButton()

      const button = screen.getByRole('button', { name: copy.payerEmailHelp })
      expect(button).toHaveAttribute('title', copy.payerEmailHelp)
      expect(button).toHaveAttribute('aria-haspopup', 'dialog')
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    })

    it('al tocarlo abre el modal con su título, los tres pasos numerados y el video', async () => {
      renderButton()

      await open()

      const dialog = screen.getByRole('dialog', { name: copy.mailHelp.title })
      expect(screen.getByText(copy.mailHelp.eyebrow)).toBeInTheDocument()
      expect(within(dialog).getAllByRole('listitem').map((item) => item.textContent)).toEqual(
        copy.mailHelp.steps.map((step, index) => `${index + 1}${step}`),
      )
      expect(video()).toHaveAttribute('src', mailHelpVideo.src)
      expect(video()).toHaveAttribute('aria-label', copy.mailHelp.videoLabel)
      // Un video sin sonido que arranca solo y se repite, y que no abre pantalla completa.
      expect(video().muted).toBe(true)
      expect(video().loop).toBe(true)
      expect(video().autoplay).toBe(true)
      expect(video()).toHaveAttribute('playsinline')
    })

    it('los pasos son sólo para leer: no son botones y tocarlos no mueve el video', async () => {
      renderButton()
      await open()
      video().currentTime = 1.7

      for (const step of copy.mailHelp.steps) {
        expect(screen.queryByRole('button', { name: new RegExp(step) })).not.toBeInTheDocument()
      }
      await userEvent.click(screen.getByText(copy.mailHelp.steps[2]))

      expect(video().currentTime).toBe(1.7)
      expect(play).not.toHaveBeenCalled()
      // No hay un paso marcado: ninguno se distingue de los demás.
      expect(document.querySelector('[aria-current]')).toBeNull()
    })

    it('mientras el video baja hay un símbolo de carga, que se va cuando llega el primer cuadro', async () => {
      renderButton()
      await open()

      expect(screen.getByRole('status')).toBeInTheDocument()
      expect(video().parentElement).toHaveClass('is-loading')

      fireEvent.loadedData(video())

      expect(screen.queryByRole('status')).not.toBeInTheDocument()
      expect(video().parentElement).not.toHaveClass('is-loading')
    })

    it('el contenedor ya tiene la proporción del video y su primer cuadro de fondo, así nada salta', async () => {
      renderButton()
      await open()

      const frame = video().parentElement as HTMLElement
      expect(frame.style.aspectRatio).toBe(String(mailHelpVideo.aspect))
      expect(frame.style.backgroundImage).toContain(mailHelpVideo.poster)
    })

    it('si el video no se puede cargar no deja el símbolo de carga girando para siempre', async () => {
      renderButton()
      await open()

      fireEvent.error(video())

      expect(screen.queryByRole('status')).not.toBeInTheDocument()
    })

    it('si ya estaba en memoria al abrirse, no muestra el símbolo de carga', async () => {
      Object.defineProperty(HTMLMediaElement.prototype, 'readyState', { configurable: true, get: () => 4 })
      try {
        renderButton()
        await open()

        expect(screen.queryByRole('status')).not.toBeInTheDocument()
      } finally {
        Reflect.deleteProperty(HTMLMediaElement.prototype, 'readyState')
      }
    })

    it('"Listo, ya lo tengo" cierra la ayuda', async () => {
      renderButton()
      await open()

      await userEvent.click(screen.getByRole('button', { name: copy.mailHelp.done }))

      expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    })

    it('la cruz y Escape también la cierran', async () => {
      renderButton()
      await open()
      await userEvent.click(screen.getByRole('button', { name: copy.mailHelp.close }))
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument()

      await open()
      await userEvent.keyboard('{Escape}')
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    })
  })

  describe('si el video no arranca solo', () => {
    it('con el ahorro de batería de un teléfono que no lo deja, ofrece un play y lo reproduce al tocarlo', async () => {
      play.mockRejectedValue(new Error('NotAllowedError'))
      renderButton()
      await open()

      fireEvent.loadedData(video())

      const tap = await screen.findByRole('button', { name: copy.mailHelp.play })
      play.mockResolvedValue(undefined)
      await userEvent.click(tap)

      expect(play).toHaveBeenCalledTimes(2)
      // Apenas arranca, el botón sobra.
      fireEvent.playing(video())
      expect(screen.queryByRole('button', { name: copy.mailHelp.play })).not.toBeInTheDocument()
    })

    it('con "reducir movimiento" no arranca solo: no lleva autoplay y espera el play', async () => {
      stubMatchMedia((query) => query.includes('prefers-reduced-motion'))
      renderButton()
      await open()

      expect(video().autoplay).toBe(false)
      // Mientras baja, sólo el símbolo de carga; el play aparece cuando hay algo para reproducir.
      expect(screen.queryByRole('button', { name: copy.mailHelp.play })).not.toBeInTheDocument()

      fireEvent.loadedData(video())

      expect(play).not.toHaveBeenCalled()
      expect(screen.getByRole('button', { name: copy.mailHelp.play })).toBeInTheDocument()
    })
  })

  describe('la hoja inferior de teléfono', () => {
    it('se abre como hoja, con su título, el video y el primer paso', async () => {
      const { baseElement } = renderButton(true)

      await open()

      expect(screen.getByRole('dialog', { name: copy.mailHelp.title })).toBeInTheDocument()
      expect(baseElement.querySelector('.m-sheet')).not.toBeNull()
      // No el modal de escritorio.
      expect(baseElement.querySelector('.mail-help-modal')).toBeNull()
      expect(video()).toHaveAttribute('src', mailHelpVideo.src)
      expect(screen.getByText(copy.mailHelp.steps[0])).toBeInTheDocument()
      expect(screen.getByRole('status')).toBeInTheDocument()
    })

    it('va de a un paso por vez: "Siguiente" avanza y en el último dice "Listo"', async () => {
      renderButton(true)
      await open()
      const back = screen.getByRole('button', { name: copy.mailHelp.back })

      expect(back).toBeDisabled()
      expect(screen.queryByRole('button', { name: copy.mailHelp.done })).not.toBeInTheDocument()

      await userEvent.click(screen.getByRole('button', { name: copy.mailHelp.next }))

      expect(screen.getByText(copy.mailHelp.steps[1])).toBeInTheDocument()
      expect(back).toBeEnabled()

      await userEvent.click(screen.getByRole('button', { name: copy.mailHelp.next }))

      expect(screen.getByText(copy.mailHelp.steps[2])).toBeInTheDocument()
      expect(screen.queryByRole('button', { name: copy.mailHelp.next })).not.toBeInTheDocument()

      await userEvent.click(screen.getByRole('button', { name: copy.mailHelp.done }))

      expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    })

    it('"‹" vuelve al paso anterior', async () => {
      renderButton(true)
      await open()
      await userEvent.click(screen.getByRole('button', { name: copy.mailHelp.next }))

      await userEvent.click(screen.getByRole('button', { name: copy.mailHelp.back }))

      expect(screen.getByText(copy.mailHelp.steps[0])).toBeInTheDocument()
      expect(screen.getByRole('button', { name: copy.mailHelp.back })).toBeDisabled()
    })

    it('cambiar de paso no reinicia el video: es el mismo, en el mismo segundo y sigue en bucle', async () => {
      renderButton(true)
      await open()
      const frame = video()
      frame.currentTime = 1.7

      await userEvent.click(screen.getByRole('button', { name: copy.mailHelp.next }))
      await userEvent.click(screen.getByRole('button', { name: copy.mailHelp.next }))
      await userEvent.click(screen.getByRole('button', { name: copy.mailHelp.back }))

      // El mismo elemento (no se volvió a montar), sin saltar de segundo y sin que nadie pida reproducirlo.
      expect(video()).toBe(frame)
      expect(video().currentTime).toBe(1.7)
      expect(video().loop).toBe(true)
      expect(video()).toHaveAttribute('src', mailHelpVideo.src)
      expect(play).not.toHaveBeenCalled()
    })

    it('se cierra con la cruz, con el fondo y con Escape', async () => {
      renderButton(true)

      await open()
      const [scrim, cross] = screen.getAllByRole('button', { name: copy.mailHelp.close })
      await userEvent.click(scrim)
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument()

      await open()
      await userEvent.click(screen.getAllByRole('button', { name: copy.mailHelp.close })[1])
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
      expect(cross).toBeDefined()

      await open()
      await userEvent.keyboard('{Escape}')
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    })
  })
})
