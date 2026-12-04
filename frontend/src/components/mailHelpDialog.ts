import { createContext, type ComponentType } from 'react'
import { MailHelpModal } from './MailHelpModal'

export interface MailHelpCopy {
  eyebrow: string
  title: string
  /** Un renglón por paso, en el orden en que aparecen en el video. */
  steps: readonly string[]
  videoLabel: string
  play: string
  next: string
  back: string
  done: string
  close: string
}

export interface MailHelpDialogProps {
  copy: MailHelpCopy
  onClose: () => void
}

/**
 * Cómo se presenta la ayuda del mail de Mercado Pago: un modal en escritorio (el default) y
 * una hoja inferior en teléfono, igual que el tutorial de exportación.
 *
 * El campo del mail vive en `PlanPurchaseFlow`, que usan los dos shells, y `useIsMobile` sólo
 * se lee arriba de todo para elegir shell: nadie más abajo vuelve a preguntar. Por eso cada
 * shell dice con qué se dibuja su ayuda, y el campo sólo la abre. `MobileShell` reemplaza el
 * default por `MailHelpSheet`.
 */
export const MailHelpDialogContext = createContext<ComponentType<MailHelpDialogProps>>(MailHelpModal)
