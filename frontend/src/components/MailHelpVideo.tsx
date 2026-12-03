import { useEffect, useRef, useState } from 'react'
import { mailHelpVideo, mailHelpVideoUrl, playMailHelpVideo } from '../lib/mailHelpVideo'
import { prefersReducedMotion } from '../lib/prefersReducedMotion'

/**
 * El video de la ayuda del mail, con un spinner encima hasta que llega el primer cuadro y el
 * primer cuadro de fondo mientras tanto. Es el mismo patrón y el mismo spinner que los videos
 * del tutorial de exportación (`TutorialVideo`, en ExportTutorialArt): el contenedor ya tiene
 * la proporción del video, así que el spinner ocupa el mismo lugar que el video y nada salta
 * cuando aparece.
 *
 * Va de corrido: sin sonido y en bucle, y nada de lo que lo rodea —los pasos, la hoja— lo
 * mueve ni lo reinicia. Con "reducir movimiento" no arranca, y si el navegador no lo deja
 * (ahorro de batería) tampoco: en los dos casos queda un botón de play.
 */
export function MailHelpVideo({ label, playLabel }: { label: string; playLabel: string }) {
  const videoRef = useRef<HTMLVideoElement>(null)
  const [isLoading, setIsLoading] = useState(true)
  const [reducedMotion] = useState(prefersReducedMotion)
  const [needsTap, setNeedsTap] = useState(reducedMotion)
  // Una sola vez: si la precarga termina con el video ya montado, cambiar la URL a mitad de
  // camino lo reiniciaría.
  const [src] = useState(mailHelpVideoUrl)

  // Si el video ya estaba en caché, `loadeddata` puede dispararse antes de que React enganche
  // el handler: se mira el estado directamente al montar.
  useEffect(() => {
    if ((videoRef.current?.readyState ?? 0) >= HTMLMediaElement.HAVE_CURRENT_DATA) {
      setIsLoading(false)
    }
  }, [])

  function handleLoaded() {
    setIsLoading(false)
    if (!reducedMotion) {
      playMailHelpVideo(videoRef.current, () => setNeedsTap(true))
    }
  }

  function handleTap() {
    setNeedsTap(false)
    playMailHelpVideo(videoRef.current, () => setNeedsTap(true))
  }

  return (
    <div
      className={`tutorial-video mail-help-video ${isLoading ? 'is-loading' : ''}`}
      style={{ aspectRatio: mailHelpVideo.aspect, backgroundImage: `url(${mailHelpVideo.poster})` }}
    >
      <video
        ref={videoRef}
        src={src}
        className="tutorial-gif"
        aria-label={label}
        autoPlay={!reducedMotion}
        loop
        muted
        playsInline
        preload="auto"
        onLoadedData={handleLoaded}
        onPlaying={() => setNeedsTap(false)}
        // Sin video no tiene sentido dejar el spinner girando para siempre.
        onError={() => setIsLoading(false)}
      />
      {isLoading ? <span className="tutorial-video-spinner" role="status" aria-label={label} /> : null}
      {needsTap && !isLoading ? (
        <button type="button" className="mail-help-play" aria-label={playLabel} onClick={handleTap}>
          <svg viewBox="0 0 24 24" width={22} height={22} fill="currentColor" aria-hidden="true">
            <path d="M8 5v14l11-7z" />
          </svg>
        </button>
      ) : null}
    </div>
  )
}
