import type { MailHelpDialogProps } from './mailHelpDialog'
import { MailHelpVideo } from './MailHelpVideo'
import { ModalShell } from './ModalShell'

/**
 * La ayuda para encontrar el mail de Mercado Pago en escritorio: los pasos a la izquierda y
 * el video a la derecha, como el tutorial de exportación (`ExportTutorialModal`) pero con un
 * solo video. Los pasos son sólo para leer: no se tocan ni llevan a ningún lado, y el video va
 * de corrido y en bucle. En teléfono se abre como hoja (`MailHelpSheet`); ver `mailHelpDialog`.
 */
export function MailHelpModal({ copy, onClose }: MailHelpDialogProps) {
  return (
    <ModalShell onDismiss={onClose} label={copy.title} className="mail-help-modal" closeLabel={copy.close}>
      <p className="eyebrow">{copy.eyebrow}</p>
      <h2>{copy.title}</h2>

      <div className="tutorial-body">
        <ol className="mail-help-steps">
          {copy.steps.map((text, index) => (
            <li key={text} className="mail-help-step">
              <span className="tutorial-step-num">{index + 1}</span>
              <span className="mail-help-step-text">{text}</span>
            </li>
          ))}
        </ol>

        <div className="tutorial-art">
          <MailHelpVideo label={copy.videoLabel} playLabel={copy.play} />
        </div>
      </div>

      <div className="mail-help-foot">
        <button type="button" className="primary-button" onClick={onClose}>
          {copy.done}
        </button>
      </div>
    </ModalShell>
  )
}
