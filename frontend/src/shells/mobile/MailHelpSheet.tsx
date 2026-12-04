import { useState } from 'react'
import type { MailHelpDialogProps } from '../../components/mailHelpDialog'
import { MailHelpVideo } from '../../components/MailHelpVideo'
import { useModalDismiss } from '../../components/useModalDismiss'
import { useSheetDrag } from './useSheetDrag'

/**
 * La ayuda para encontrar el mail de Mercado Pago en teléfono, como hoja inferior: el video
 * arriba y un paso a la vez abajo, igual que el tutorial de exportación (`ExportTutorialSheet`).
 * En escritorio es un modal (`MailHelpModal`); ver `mailHelpDialog`.
 *
 * Se puede ir y volver entre los pasos, pero el video no se entera: es uno solo, va de corrido y
 * en bucle, y cambiar de paso no lo mueve ni lo reinicia.
 *
 * La hoja abarca sólo lo que ocupa (`is-short`) y no toda la pantalla: son un video cuadrado y
 * una línea. Se cierra con la cruz, el fondo, Escape, "Listo" o arrastrándola hacia abajo.
 */
export function MailHelpSheet({ copy, onClose }: MailHelpDialogProps) {
  const [step, setStep] = useState(0)

  // Escape, scroll de fondo y foco: los mismos que el resto de los diálogos.
  const panelRef = useModalDismiss<HTMLElement>(onClose)
  useSheetDrag(panelRef, onClose)

  const isLast = step === copy.steps.length - 1

  return (
    <div className="m-layer" role="dialog" aria-modal="true" aria-label={copy.title}>
      <button type="button" className="m-scrim" onClick={onClose} aria-label={copy.close} />

      <section className="m-sheet is-short" ref={panelRef}>
        <span className="m-grabber" aria-hidden="true" />

        <header className="m-sheet-head">
          <div className="m-sheet-title">
            <p className="eyebrow">{copy.eyebrow}</p>
            <h2>{copy.title}</h2>
          </div>
          <button type="button" className="m-sheet-close" onClick={onClose} aria-label={copy.close}>
            ✕
          </button>
        </header>

        <div className="m-sheet-body">
          <div className="m-tutorial-art m-mail-help-art">
            <MailHelpVideo label={copy.videoLabel} playLabel={copy.play} />
          </div>

          <div className="m-tutorial-step-copy" aria-live="polite">
            <span className="m-step-n">{step + 1}</span>
            <span className="m-step-body">
              <strong>{copy.steps[step]}</strong>
            </span>
          </div>

          <div className="m-tutorial-dots">
            {copy.steps.map((text, index) => (
              <span key={text} className={`m-tutorial-dot ${index === step ? 'is-active' : ''}`} />
            ))}
          </div>
        </div>

        <div className="m-tutorial-foot">
          <div className="m-tutorial-foot-actions">
            <button
              type="button"
              className="ghost-button"
              aria-label={copy.back}
              onClick={() => setStep((current) => Math.max(0, current - 1))}
              disabled={step === 0}
            >
              ‹
            </button>
            <button
              type="button"
              className="primary-button"
              onClick={isLast ? onClose : () => setStep((current) => current + 1)}
            >
              {isLast ? copy.done : copy.next}
            </button>
          </div>
        </div>
      </section>
    </div>
  )
}
