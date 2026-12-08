import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import {
  captureCampaignFromLocation,
  clearStoredCampaign,
  parseCampaignCode,
  readCampaignPath,
  readStoredCampaign,
} from '../campaign'

describe('links de campaña', () => {
  beforeEach(() => {
    localStorage.clear()
    vi.stubGlobal('fetch', vi.fn(async () => new Response(null, { status: 204 })))
  })

  afterEach(() => {
    vi.unstubAllGlobals()
    window.history.replaceState(null, '', '/')
  })

  it('reconoce sólo /q/{código}', () => {
    expect(readCampaignPath('/q/ab3k9x')).toBe('ab3k9x')
    expect(readCampaignPath('/q/AB3K9X/')).toBe('ab3k9x')
    expect(readCampaignPath('/q/')).toBeNull()
    expect(readCampaignPath('/q/ab3k9x/otra')).toBeNull()
    expect(readCampaignPath('/s/ab3k9x')).toBeNull()
  })

  it('saca el código de lo que se pega al registrar un link ya impreso', () => {
    // El link entero, como lo lee un lector de QR (con lo que le agreguen después).
    expect(parseCampaignCode('https://vistazo.example/q/ab3k9x')).toBe('ab3k9x')
    expect(parseCampaignCode('  https://vistazo.example/q/AB3K9X/?utm=folleto#arriba  ')).toBe('ab3k9x')
    expect(parseCampaignCode('HTTPS://VISTAZO.EXAMPLE/Q/AB3K9X')).toBe('ab3k9x')
    // Sin el https://, o sólo el path, como se copia de la barra de direcciones.
    expect(parseCampaignCode('vistazo.example/q/ab3k9x')).toBe('ab3k9x')
    expect(parseCampaignCode('/q/ab3k9x')).toBe('ab3k9x')
    // El código solo.
    expect(parseCampaignCode(' Ab3K9x ')).toBe('ab3k9x')
  })

  it('no inventa un código donde no lo hay', () => {
    for (const input of [
      '',
      '   ',
      'https://vistazo.example/',
      'https://vistazo.example/q/',
      'https://vistazo.example/q/ab3',
      'https://vistazo.example/s/ab3k9x',
      'https://vistazo.example/q/ab3k9x/otra',
      'dos palabras',
      'abc',
      'abcdefghijklmnopq',
      'javascript:alert(1)',
    ]) {
      expect(parseCampaignCode(input), input).toBeNull()
    }
  })

  it('guarda el código, deja la URL en la página principal y avisa la visita', () => {
    window.history.replaceState(null, '', '/q/ab3k9x?lang=es')

    expect(captureCampaignFromLocation()).toBe('ab3k9x')

    expect(window.location.pathname).toBe('/')
    expect(window.location.search).toBe('?lang=es')
    expect(readStoredCampaign()).toBe('ab3k9x')
    const [url, init] = vi.mocked(fetch).mock.calls[0] as [string, RequestInit]
    expect(url).toMatch(/\/api\/campaigns\/visit$/)
    expect(JSON.parse(init.body as string)).toMatchObject({ code: 'ab3k9x' })
  })

  it('fuera de un link de campaña no hace nada', () => {
    window.history.replaceState(null, '', '/cuenta')

    expect(captureCampaignFromLocation()).toBeNull()

    expect(window.location.pathname).toBe('/cuenta')
    expect(fetch).not.toHaveBeenCalled()
  })

  it('un código viejo ya no se atribuye', () => {
    localStorage.setItem('vistazo-campaign', JSON.stringify({ code: 'ab3k9x', at: Date.now() - 31 * 24 * 60 * 60 * 1000 }))

    expect(readStoredCampaign()).toBeNull()
  })

  it('después del login se olvida', () => {
    window.history.replaceState(null, '', '/q/ab3k9x')
    captureCampaignFromLocation()

    clearStoredCampaign()

    expect(readStoredCampaign()).toBeNull()
  })
})
