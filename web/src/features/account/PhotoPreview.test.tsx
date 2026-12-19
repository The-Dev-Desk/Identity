// @vitest-environment jsdom
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, expect, it, vi } from 'vitest'
import { ApiError, type ApiRequest } from '../../shared/api'
import { PhotoPreview } from './PhotoPreview'

const revoke = vi.fn()
const create = vi.fn(() => 'blob:preview')

function renderPreview(name: string | null = 'Example', request?: (path: string, options?: { method?: string; body?: Blob }) => Promise<unknown>) {
  const OriginalURL = URL
  vi.stubGlobal('URL', class extends OriginalURL {
    static createObjectURL = create
    static revokeObjectURL = revoke
  })
  let photo: Blob | null = null
  const api = vi.fn(request ?? (async (path: string, options?: { method?: string; body?: Blob }) => {
    if (path === '/capabilities') return { images: true }
    if (options?.method === 'PUT') photo = options.body!
    if (!options?.method) {
      if (photo) return photo
      throw new ApiError(404, undefined, 'Not found')
    }
    return { version: null }
  }))
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  const result = render(<QueryClientProvider client={client}><MemoryRouter>
    <PhotoPreview api={api as ApiRequest} subject="user" name={name} />
  </MemoryRouter></QueryClientProvider>)
  return { ...result, api, input: result.container.querySelector<HTMLInputElement>('input[type="file"]')! }
}

afterEach(() => { cleanup(); vi.unstubAllGlobals(); vi.clearAllMocks() })

it('uploads a valid photo and releases its displayed image', async () => {
  const { container, input, unmount, api } = renderPreview('Mary Jane Watson')
  await waitFor(() => expect(screen.getByRole('button', { name: 'Edit photo' }).hasAttribute('disabled')).toBe(false))
  expect(container.querySelector('.MuiAvatar-root')?.textContent).toBe('MW')
  const openFilePicker = vi.spyOn(input, 'click')
  fireEvent.click(screen.getByRole('button', { name: 'Edit photo' }))
  expect(openFilePicker).toHaveBeenCalledOnce()
  fireEvent.change(input, { target: { files: [new File(['image'], 'photo.png', { type: 'image/png' })] } })
  await waitFor(() => expect(api).toHaveBeenCalledWith('/me/photo', expect.objectContaining({ method: 'PUT' })))
  await waitFor(() => expect(screen.queryByText('Saving photo…')).toBeNull())
  expect(screen.getByAltText('Profile photo')).toBeTruthy()
  expect(screen.queryByText(/Photo change submitted/)).toBeNull()
  unmount()
  expect(revoke).toHaveBeenCalledWith('blob:preview')
})

it('shows saving and delayed processing without reporting success prematurely', async () => {
  let finishUpload = () => {}
  const upload = new Promise<void>((resolve) => { finishUpload = resolve })
  let uploaded = false
  const { input, unmount } = renderPreview('Example', async (path, options) => {
    if (path === '/capabilities') return { images: true }
    if (options?.method === 'PUT') { await upload; uploaded = true; return { version: null } }
    throw new ApiError(uploaded ? 503 : 404, undefined, uploaded ? 'Processing' : 'Not found')
  })
  await waitFor(() => expect(screen.getByRole('button', { name: 'Edit photo' }).hasAttribute('disabled')).toBe(false))
  fireEvent.change(input, { target: { files: [new File(['image'], 'photo.png', { type: 'image/png' })] } })
  expect(await screen.findByText('Saving photo…')).toBeTruthy()
  await act(async () => { finishUpload(); await upload })
  expect(await screen.findByText('Photo processing is taking longer than usual…')).toBeTruthy()
  expect(screen.queryByText(/Photo change submitted/)).toBeNull()
  unmount()
})

it('uses a generic icon when the name is blank', () => {
  const { container } = renderPreview('   ')
  expect(container.querySelector('[data-testid="AccountCircleOutlinedIcon"]')).toBeTruthy()
})

it('rejects unsupported and oversized files without displaying a dimension limit', async () => {
  const { input, api } = renderPreview()
  await waitFor(() => expect(screen.getByRole('button', { name: 'Edit photo' }).hasAttribute('disabled')).toBe(false))
  fireEvent.change(input, { target: { files: [new File(['x'], 'photo.gif', { type: 'image/gif' })] } })
  expect(screen.getByText(/Choose a JPG/)).toBeTruthy()
  fireEvent.change(input, { target: { files: [new File([new Uint8Array(5_000_001)], 'large.png', { type: 'image/png' })] } })
  expect(screen.getByText(/no larger than 5 MB/)).toBeTruthy()
  expect(screen.queryByText(/4096/)).toBeNull()
  expect(api).not.toHaveBeenCalledWith('/me/photo', expect.objectContaining({ method: 'PUT' }))
})

it('shows the server resize instruction when image safety limits are exceeded', async () => {
  const { input } = renderPreview('Example', async (path, options) => {
    if (path === '/capabilities') return { images: true }
    if (options?.method === 'PUT')
      throw new ApiError(400, 'urn:identity:errors:image-dimensions-exceeded',
        'Image dimensions exceed the safety limit. Resize the image and try again.')
    throw new ApiError(404, undefined, 'Not found')
  })
  await waitFor(() => expect(screen.getByRole('button', { name: 'Edit photo' }).hasAttribute('disabled')).toBe(false))
  fireEvent.change(input, { target: { files: [new File(['image'], 'photo.png', { type: 'image/png' })] } })
  expect(await screen.findByText(/Image dimensions exceed the safety limit. Resize/)).toBeTruthy()
})
