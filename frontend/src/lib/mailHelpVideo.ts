/**
 * El video de ayuda "¿Dónde veo mi mail de Mercado Pago?" y su precarga.
 *
 * Es una grabación de la app de Mercado Pago: tocar el nombre, arriba a la izquierda, abre
 * la cuenta, y ahí abajo está el mail. Dura 6 segundos y pesa ~60 KB, con la misma receta
 * que los videos del tutorial de exportación (ver lib/tutorialVideos): 720 px, 30 fps, sin
 * audio y con el índice (moov) al principio, para que arranque sin esperar el archivo entero.
 *
 * La grabación original era de 1080×1350, con franjas negras arriba y abajo (el contenido es
 * cuadrado) y audio: 924 KB. Para reemplazarlo por otro se pasa por lo mismo:
 *
 *   ffmpeg -i original.mp4 -vf "crop=1080:1080:0:136,scale=720:720:flags=lanczos,fps=30" \
 *     -an -c:v libx264 -preset veryslow -crf 24 -profile:v main -pix_fmt yuv420p \
 *     -movflags +faststart mercadopago-mail.mp4
 *
 * (`crop` sale de `ffmpeg -vf cropdetect`: hay que ajustarlo al video nuevo.) El poster es su
 * primer cuadro, para que se vea algo detrás del spinner mientras baja.
 */
export interface MailHelpVideoSource {
  src: string
  poster: string
  /** Ancho / alto: el contenedor lo reserva desde antes de que cargue, así nada salta. */
  aspect: number
}

export const mailHelpVideo: MailHelpVideoSource = {
  src: '/ayuda/mercadopago-mail.mp4',
  poster: '/ayuda/mercadopago-mail-poster.webp',
  aspect: 1,
}

/** La URL `blob:` ya descargada. Vive lo que vive la pestaña: son ~60 KB. */
let readyUrl: string | null = null
let isInFlight = false

/**
 * Empieza a bajar el video si todavía no está. Se llama apenas aparece el campo del mail, o
 * sea antes de que alguien toque el «?»: cuando lo toca ya salió de memoria y arranca al
 * instante. Llamarla de más no cuesta nada.
 */
export function preloadMailHelpVideo() {
  if (readyUrl || isInFlight || typeof fetch !== 'function' || typeof URL.createObjectURL !== 'function') {
    return
  }

  isInFlight = true
  fetch(mailHelpVideo.src)
    .then((response) => (response.ok ? response.blob() : Promise.reject(new Error(`${response.status}`))))
    .then((blob) => {
      readyUrl = URL.createObjectURL(blob)
    })
    .catch(() => {
      // Sin precarga el video se pide igual cuando se abre la ayuda, con su spinner.
    })
    .finally(() => {
      isInFlight = false
    })
}

/** La URL con la que conviene reproducir el video: la de memoria si ya está, si no la de red. */
export function mailHelpVideoUrl(): string {
  return readyUrl ?? mailHelpVideo.src
}

/**
 * Lo pone a reproducir. `play()` devuelve una promesa que se rechaza cuando el navegador no
 * deja arrancar solo (el modo de ahorro de batería de un iPhone, por ejemplo): ahí `onBlocked`
 * avisa para ofrecer un botón de play en vez de dejar el primer cuadro quieto.
 */
export function playMailHelpVideo(video: HTMLVideoElement | null, onBlocked?: () => void) {
  const started = video?.play()
  started?.catch(() => onBlocked?.())
}
