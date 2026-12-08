import { beforeEach, describe, expect, it, vi } from 'vitest'

vi.mock('jsqr', () => ({ default: vi.fn() }))

import jsQR from 'jsqr'
import { readQrFromImage } from '../qrImage'

type Found = ReturnType<typeof jsQR>

const qr = (data: string) => ({ data }) as unknown as Found

function bitmap(width: number, height: number) {
  return { width, height, close: vi.fn() }
}

describe('leer el QR de una imagen', () => {
  const drawImage = vi.fn()
  const getImageData = vi.fn()

  beforeEach(() => {
    // Un `mockReturnValueOnce` que un test no llegó a gastar no puede pasar al siguiente.
    vi.mocked(jsQR).mockReset()
    drawImage.mockReset()
    getImageData.mockReset()
    getImageData.mockImplementation((_x: number, _y: number, width: number, height: number) => ({
      data: new Uint8ClampedArray(width * height * 4),
    }))
    vi.spyOn(HTMLCanvasElement.prototype, 'getContext').mockReturnValue({
      drawImage,
      getImageData,
    } as unknown as CanvasRenderingContext2D)
  })

  function openAs(image: ReturnType<typeof bitmap>) {
    vi.stubGlobal('createImageBitmap', vi.fn().mockResolvedValue(image))
  }

  it('devuelve el texto del QR y suelta la imagen', async () => {
    const image = bitmap(800, 600)
    openAs(image)
    vi.mocked(jsQR).mockReturnValue(qr('https://vistazo.example/q/ab3k9x'))

    const text = await readQrFromImage(new Blob(['x']))

    expect(text).toBe('https://vistazo.example/q/ab3k9x')
    expect(drawImage).toHaveBeenCalledWith(image, 0, 0, 800, 600)
    expect(jsQR).toHaveBeenCalledTimes(1)
    expect(vi.mocked(jsQR).mock.calls[0].slice(1)).toEqual([800, 600])
    expect(image.close).toHaveBeenCalled()
  })

  it('en una foto grande prueba primero achicada y después con más detalle', async () => {
    openAs(bitmap(4000, 3000))
    vi.mocked(jsQR).mockReturnValueOnce(null).mockReturnValueOnce(qr('ab3k9x'))

    const text = await readQrFromImage(new Blob(['x']))

    expect(text).toBe('ab3k9x')
    expect(vi.mocked(jsQR).mock.calls.map((call) => call.slice(1))).toEqual([
      [1600, 1200],
      [3200, 2400],
    ])
  })

  it('una imagen chica se prueba una sola vez', async () => {
    openAs(bitmap(300, 300))
    vi.mocked(jsQR).mockReturnValue(null)

    expect(await readQrFromImage(new Blob(['x']))).toBeNull()

    expect(jsQR).toHaveBeenCalledTimes(1)
  })

  it('un QR sin texto no cuenta como encontrado', async () => {
    openAs(bitmap(300, 300))
    vi.mocked(jsQR).mockReturnValue(qr(''))

    expect(await readQrFromImage(new Blob(['x']))).toBeNull()
  })

  it('si el navegador no puede abrir el archivo devuelve null', async () => {
    vi.stubGlobal('createImageBitmap', vi.fn().mockRejectedValue(new Error('no es una imagen')))

    expect(await readQrFromImage(new Blob(['no soy una imagen']))).toBeNull()

    expect(jsQR).not.toHaveBeenCalled()
  })

  it('sin un canvas donde dibujar devuelve null y suelta la imagen igual', async () => {
    const image = bitmap(300, 300)
    openAs(image)
    vi.spyOn(HTMLCanvasElement.prototype, 'getContext').mockReturnValue(null)

    expect(await readQrFromImage(new Blob(['x']))).toBeNull()

    expect(jsQR).not.toHaveBeenCalled()
    expect(image.close).toHaveBeenCalled()
  })
})
