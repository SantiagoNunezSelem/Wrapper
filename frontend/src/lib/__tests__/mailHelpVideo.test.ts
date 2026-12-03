import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

/**
 * El video de ayuda del mail guarda su precarga en variables del módulo, así que cada test lo
 * importa de nuevo y empieza de cero.
 */
async function freshModule() {
  vi.resetModules()
  return import('../mailHelpVideo')
}

const originalCreateObjectUrl = URL.createObjectURL

describe('mailHelpVideo', () => {
  beforeEach(() => {
    URL.createObjectURL = vi.fn(() => 'blob:mail-help')
  })

  afterEach(() => {
    URL.createObjectURL = originalCreateObjectUrl
    vi.unstubAllGlobals()
  })

  describe('precarga', () => {
    it('hasta que baja, el video se pide por su URL de siempre', async () => {
      const { mailHelpVideo, mailHelpVideoUrl } = await freshModule()

      expect(mailHelpVideoUrl()).toBe(mailHelpVideo.src)
    })

    it('una vez bajado sale de memoria, y llamarla de nuevo no lo baja otra vez', async () => {
      const fetchMock = vi.fn().mockResolvedValue({ ok: true, blob: async () => new Blob(['video']) })
      vi.stubGlobal('fetch', fetchMock)
      const { mailHelpVideo, mailHelpVideoUrl, preloadMailHelpVideo } = await freshModule()

      preloadMailHelpVideo()
      preloadMailHelpVideo()
      await vi.waitFor(() => expect(mailHelpVideoUrl()).toBe('blob:mail-help'))
      preloadMailHelpVideo()

      expect(fetchMock).toHaveBeenCalledTimes(1)
      expect(fetchMock).toHaveBeenCalledWith(mailHelpVideo.src)
    })

    it('si no baja, el video se pide igual cuando se abre, y una llamada posterior lo reintenta', async () => {
      const fetchMock = vi.fn().mockResolvedValue({ ok: false, status: 404 })
      vi.stubGlobal('fetch', fetchMock)
      const { mailHelpVideo, mailHelpVideoUrl, preloadMailHelpVideo } = await freshModule()

      preloadMailHelpVideo()
      await vi.waitFor(() => expect(fetchMock).toHaveBeenCalledTimes(1))
      await Promise.resolve()

      expect(mailHelpVideoUrl()).toBe(mailHelpVideo.src)

      // `finally` suelta el cerrojo un turno después: la siguiente llamada ya puede reintentar.
      await vi.waitFor(() => {
        preloadMailHelpVideo()
        expect(fetchMock.mock.calls.length).toBeGreaterThan(1)
      })
    })

    it('sin forma de guardarlo en memoria no baja nada por adelantado', async () => {
      const fetchMock = vi.fn()
      vi.stubGlobal('fetch', fetchMock)
      // jsdom no trae `URL.createObjectURL`: acá se lo saca, como en un entorno que no lo tiene.
      Object.defineProperty(URL, 'createObjectURL', { configurable: true, value: undefined })
      const { preloadMailHelpVideo } = await freshModule()

      preloadMailHelpVideo()

      expect(fetchMock).not.toHaveBeenCalled()
    })
  })

  describe('reproducir', () => {
    it('lo pone a reproducir', async () => {
      const { playMailHelpVideo } = await freshModule()
      const play = vi.fn().mockResolvedValue(undefined)
      const onBlocked = vi.fn()

      playMailHelpVideo({ play } as unknown as HTMLVideoElement, onBlocked)
      await Promise.resolve()

      expect(play).toHaveBeenCalledTimes(1)
      expect(onBlocked).not.toHaveBeenCalled()
    })

    it('avisa cuando el navegador no lo deja arrancar solo', async () => {
      const { playMailHelpVideo } = await freshModule()
      const play = vi.fn().mockRejectedValue(new Error('NotAllowedError'))
      const onBlocked = vi.fn()

      playMailHelpVideo({ play } as unknown as HTMLVideoElement, onBlocked)
      await vi.waitFor(() => expect(onBlocked).toHaveBeenCalledTimes(1))
    })

    it('no se rompe sin video, sin aviso, o donde play() no devuelve nada (jsdom)', async () => {
      const { playMailHelpVideo } = await freshModule()

      expect(() => playMailHelpVideo(null)).not.toThrow()
      expect(() => playMailHelpVideo({ play: () => undefined } as unknown as HTMLVideoElement)).not.toThrow()
      expect(() =>
        playMailHelpVideo({ play: () => Promise.reject(new Error('no')) } as unknown as HTMLVideoElement),
      ).not.toThrow()
    })
  })
})
