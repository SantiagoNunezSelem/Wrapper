import { useContext, useEffect, useState } from 'react'
import { preloadMailHelpVideo } from '../lib/mailHelpVideo'
import { MailHelpDialogContext, type MailHelpCopy } from './mailHelpDialog'

/**
 * El «?» que va adentro del campo del mail de Mercado Pago, a la derecha, y la ayuda que
 * abre: un video corto que muestra dónde se ve ese mail en la app de Mercado Pago.
 *
 * Es un botón y no un texto porque el campo ya trae su título y su explicación; el área para
 * tocarlo es más grande que el círculo que se ve, para que en un teléfono no haya que acertarle.
 * Abrir la ayuda no manda nada ni toca lo que se escribió: es un diálogo aparte.
 */
export function MailHelpButton({ label, copy }: { label: string; copy: MailHelpCopy }) {
  const [isOpen, setIsOpen] = useState(false)
  const Dialog = useContext(MailHelpDialogContext)

  // El video empieza a bajar apenas aparece el campo: cuando alguien toca el «?» ya está.
  useEffect(() => {
    preloadMailHelpVideo()
  }, [])

  return (
    <>
      <button
        type="button"
        className="plan-help"
        aria-label={label}
        aria-haspopup="dialog"
        title={label}
        onClick={() => setIsOpen(true)}
      >
        <span aria-hidden="true">?</span>
      </button>
      {isOpen ? <Dialog copy={copy} onClose={() => setIsOpen(false)} /> : null}
    </>
  )
}
