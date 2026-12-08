import { render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { adminCopy } from '../../copy/adminCopy'
import type { AdminCampaign } from '../types'

vi.mock('../adminApi', () => ({
  getAdminCampaigns: vi.fn(),
  getAdminCampaignUsers: vi.fn(),
  createAdminCampaign: vi.fn(),
  renameAdminCampaign: vi.fn(),
  resetAdminCampaignVisits: vi.fn(),
  deleteAdminCampaign: vi.fn(),
}))

// jsdom no tiene canvas ni sabe abrir imágenes: leer el QR se prueba aparte (qrImage.test.ts).
vi.mock('../../lib/qrImage', () => ({ readQrFromImage: vi.fn() }))

import { ApiError } from '../../lib/api'
import { readQrFromImage } from '../../lib/qrImage'
import * as api from '../adminApi'
import { CampaignsSection } from '../CampaignsSection'

const copy = adminCopy.es

function campaign(overrides: Partial<AdminCampaign>): AdminCampaign {
  return {
    id: 'c1',
    code: 'ab3k9x',
    title: 'Folleto red flags',
    createdAtUtc: '2026-11-01T12:00:00Z',
    visitsResetAtUtc: null,
    visits: 40,
    uniqueVisitors: 30,
    lastVisitAtUtc: '2026-11-20T12:00:00Z',
    signups: 6,
    trials: 3,
    paid: 2,
    revenue: 15600,
    ...overrides,
  }
}

function renderSection() {
  return render(<CampaignsSection token="t" language="es" copy={copy} onOpenUser={vi.fn()} />)
}

describe('Campañas', () => {
  beforeEach(() => {
    vi.mocked(api.getAdminCampaigns).mockResolvedValue([
      campaign({}),
      campaign({ id: 'c2', code: 'zz77qq', title: 'Personalidad de tu pareja', visits: 90, uniqueVisitors: 80, signups: 9, paid: 1 }),
    ])
    vi.mocked(api.getAdminCampaignUsers).mockResolvedValue([])
    vi.mocked(api.resetAdminCampaignVisits).mockResolvedValue()
    vi.mocked(api.deleteAdminCampaign).mockResolvedValue()
  })

  it('compara las campañas y ordena por la columna elegida', async () => {
    renderSection()
    const rows = await screen.findAllByRole('row')

    // Por defecto, la que más pagos trajo arriba.
    expect(within(rows[1]).getByText('Folleto red flags')).toBeInTheDocument()

    await userEvent.click(screen.getByRole('button', { name: /^Visitas/ }))
    expect(within(screen.getAllByRole('row')[1]).getByText('Personalidad de tu pareja')).toBeInTheDocument()
  })

  it('muestra el link fijo de la campaña', async () => {
    renderSection()
    await userEvent.click(await screen.findByRole('button', { name: 'Folleto red flags' }))

    expect(screen.getByText(`${window.location.origin}/q/ab3k9x`)).toBeInTheDocument()
  })

  it('reiniciar las visitas pide confirmación antes de hacer nada', async () => {
    renderSection()
    await userEvent.click(await screen.findByRole('button', { name: 'Folleto red flags' }))

    await userEvent.click(screen.getByRole('button', { name: copy.campaigns.resetVisits }))
    expect(api.resetAdminCampaignVisits).not.toHaveBeenCalled()
    expect(screen.getByRole('alertdialog')).toHaveTextContent('40 visitas')

    await userEvent.click(screen.getByRole('button', { name: copy.campaigns.confirm }))
    await waitFor(() => expect(api.resetAdminCampaignVisits).toHaveBeenCalledWith('t', 'c1'))
  })

  it('borrar pide confirmación y se puede volver atrás', async () => {
    renderSection()
    await userEvent.click(await screen.findByRole('button', { name: 'Folleto red flags' }))

    await userEvent.click(screen.getByRole('button', { name: copy.campaigns.delete }))
    await userEvent.click(screen.getByRole('button', { name: copy.campaigns.back }))
    expect(api.deleteAdminCampaign).not.toHaveBeenCalled()

    await userEvent.click(screen.getByRole('button', { name: copy.campaigns.delete }))
    await userEvent.click(screen.getByRole('button', { name: copy.campaigns.confirm }))
    await waitFor(() => expect(api.deleteAdminCampaign).toHaveBeenCalledWith('t', 'c1'))
  })

  describe('sumar un link', () => {
    const linkField = () => screen.getByLabelText(copy.campaigns.linkLabel)
    const titleField = () => screen.getByPlaceholderText(copy.campaigns.titlePlaceholder)
    const imageField = () => screen.getByLabelText(copy.campaigns.readQr)
    const pickImage = () => userEvent.upload(imageField(), new File(['qr'], 'qr.png', { type: 'image/png' }))

    async function openRegister() {
      renderSection()
      await userEvent.click(await screen.findByRole('button', { name: copy.campaigns.modeExisting }))
    }

    async function fillRegister(link: string) {
      await userEvent.type(linkField(), link)
      await userEvent.type(titleField(), 'Folleto de antes')
      await userEvent.click(screen.getByRole('button', { name: copy.campaigns.register }))
    }

    it('crear uno nuevo manda sólo el título: el código lo elige el servidor', async () => {
      vi.mocked(api.createAdminCampaign).mockResolvedValue({ id: 'c1', code: 'ab3k9x', title: 'Folleto nuevo' })
      renderSection()
      await userEvent.type(await screen.findByPlaceholderText(copy.campaigns.titlePlaceholder), 'Folleto nuevo')

      await userEvent.click(screen.getByRole('button', { name: copy.campaigns.create }))

      await waitFor(() => expect(api.createAdminCampaign).toHaveBeenCalledWith('t', 'Folleto nuevo', undefined))
    })

    it('si falla crear uno nuevo, lo dice', async () => {
      vi.mocked(api.createAdminCampaign).mockRejectedValue(new Error('boom'))
      renderSection()
      await userEvent.type(await screen.findByPlaceholderText(copy.campaigns.titlePlaceholder), 'Folleto nuevo')

      await userEvent.click(screen.getByRole('button', { name: copy.campaigns.create }))

      expect(await screen.findByRole('alert')).toHaveTextContent(copy.campaigns.createFailed)
    })

    it('registra el link de un QR ya impreso con el código que trae', async () => {
      vi.mocked(api.createAdminCampaign).mockResolvedValue({ id: 'c1', code: 'ab3k9x', title: 'Folleto de antes' })
      await openRegister()

      await fillRegister('https://vistazo.example/q/AB3K9X?utm=folleto')

      await waitFor(() => expect(api.createAdminCampaign).toHaveBeenCalledWith('t', 'Folleto de antes', 'ab3k9x'))
      await waitFor(() => expect(linkField()).toHaveValue(''))
      expect(titleField()).toHaveValue('')
    })

    it('no deja registrar hasta tener el link y el título', async () => {
      await openRegister()
      const register = screen.getByRole('button', { name: copy.campaigns.register })

      await userEvent.type(titleField(), 'Folleto de antes')
      expect(register).toBeDisabled()

      await userEvent.type(linkField(), 'ab3k9x')
      expect(register).toBeEnabled()
    })

    it('un link sin código no se manda y dice por qué', async () => {
      await openRegister()

      await fillRegister('https://vistazo.example/otra-cosa')

      expect(screen.getByRole('alert')).toHaveTextContent(copy.campaigns.linkInvalid)
      expect(api.createAdminCampaign).not.toHaveBeenCalled()
    })

    it('si el código ya tiene campaña, dice cuál', async () => {
      vi.mocked(api.createAdminCampaign).mockRejectedValue(
        new ApiError('Ese link ya está registrado.', 409, 'code_taken', { title: 'Folleto red flags' }),
      )
      await openRegister()

      await fillRegister('ab3k9x')

      expect(await screen.findByRole('alert')).toHaveTextContent('Ese link ya está registrado como "Folleto red flags".')
    })

    it('cualquier otra falla al registrar se avisa con un mensaje general', async () => {
      vi.mocked(api.createAdminCampaign).mockRejectedValue(new Error('boom'))
      await openRegister()

      await fillRegister('ab3k9x')

      expect(await screen.findByRole('alert')).toHaveTextContent(copy.campaigns.registerFailed)
    })

    it('cambiar de modo borra el aviso anterior', async () => {
      await openRegister()
      await fillRegister('https://vistazo.example/otra-cosa')
      expect(screen.getByRole('alert')).toBeInTheDocument()

      await userEvent.click(screen.getByRole('button', { name: copy.campaigns.modeNew }))

      expect(screen.queryByRole('alert')).not.toBeInTheDocument()
    })

    it('el botón del QR abre el selector de imágenes', async () => {
      await openRegister()
      const open = vi.spyOn(imageField(), 'click')

      await userEvent.click(screen.getByRole('button', { name: copy.campaigns.readQr }))

      expect(open).toHaveBeenCalled()
    })

    it('lee el QR de una imagen y completa el link', async () => {
      vi.mocked(readQrFromImage).mockResolvedValue('https://vistazo.example/q/ab3k9x')
      await openRegister()

      await pickImage()

      await waitFor(() => expect(linkField()).toHaveValue('https://vistazo.example/q/ab3k9x'))
      expect(screen.queryByRole('alert')).not.toBeInTheDocument()
    })

    it('mientras lee la imagen, el botón avisa y no se puede tocar', async () => {
      let finish!: (text: string | null) => void
      vi.mocked(readQrFromImage).mockReturnValue(new Promise((resolve) => (finish = resolve)))
      await openRegister()

      await pickImage()

      expect(await screen.findByRole('button', { name: copy.campaigns.readingQr })).toBeDisabled()
      finish(null)
      expect(await screen.findByRole('button', { name: copy.campaigns.readQr })).toBeEnabled()
    })

    it('un QR que no es de una campaña muestra lo que trae y avisa', async () => {
      vi.mocked(readQrFromImage).mockResolvedValue('https://otro.example/')
      await openRegister()

      await pickImage()

      expect(await screen.findByRole('alert')).toHaveTextContent(copy.campaigns.linkInvalid)
      expect(linkField()).toHaveValue('https://otro.example/')
    })

    it('una imagen sin QR avisa y deja el link como estaba', async () => {
      vi.mocked(readQrFromImage).mockResolvedValue(null)
      await openRegister()
      await userEvent.type(linkField(), 'ab3k9x')

      await pickImage()

      expect(await screen.findByRole('alert')).toHaveTextContent(copy.campaigns.qrNotFound)
      expect(linkField()).toHaveValue('ab3k9x')
    })
  })
})
