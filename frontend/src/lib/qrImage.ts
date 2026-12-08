/*
 * Leer el QR de una imagen —una captura, o la foto de un folleto— para no tener que
 * tipear el link a mano. Todo pasa en el navegador: la imagen no se sube a ningún lado.
 */

/**
 * Lados mayores con los que se prueba. Una foto de celular tiene unos 12 megapíxeles y
 * jsQR se pone lento ahí, así que primero se achica a 1600 px. Si no apareció nada y la
 * imagen era más grande, se vuelve a intentar con más detalle: el QR de una foto de un
 * folleto entero queda chiquito.
 */
const attemptSides = [1600, 3200]

/**
 * El texto que trae el QR de la imagen, o null si no se pudo: no era una imagen que el
 * navegador sepa abrir, o no se encontró ningún QR legible.
 */
export async function readQrFromImage(file: Blob): Promise<string | null> {
  try {
    const bitmap = await createImageBitmap(file)
    try {
      return await scan(bitmap)
    } finally {
      bitmap.close()
    }
  } catch {
    return null
  }
}

async function scan(bitmap: ImageBitmap): Promise<string | null> {
  // jsQR pesa lo suyo y sólo se necesita acá: se baja la primera vez que se lee un QR.
  const { default: jsQR } = await import('jsqr')

  const longest = Math.max(bitmap.width, bitmap.height)
  // Una imagen chica da el mismo tamaño en los dos intentos: se prueba una sola vez.
  const scales = new Set(attemptSides.map((side) => Math.min(1, side / longest)))

  for (const scale of scales) {
    const width = Math.max(1, Math.round(bitmap.width * scale))
    const height = Math.max(1, Math.round(bitmap.height * scale))
    const canvas = document.createElement('canvas')
    canvas.width = width
    canvas.height = height

    const context = canvas.getContext('2d', { willReadFrequently: true })
    if (!context) {
      return null
    }

    context.drawImage(bitmap, 0, 0, width, height)
    const found = jsQR(context.getImageData(0, 0, width, height).data, width, height)
    if (found?.data) {
      return found.data
    }
  }

  return null
}
