// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import axe from 'axe-core'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, expect, it, vi } from 'vitest'
import { ApiError, type ApiRequest } from '../../shared/api'
import { AccountDeletion } from './AccountDeletion'

vi.mock('@auth0/auth0-react', () => ({ useAuth0: () => ({ loginWithRedirect: vi.fn() }) }))
afterEach(cleanup)

function show(api: ApiRequest, signOut = vi.fn().mockResolvedValue(undefined)) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  render(<QueryClientProvider client={client}><MemoryRouter>
    <AccountDeletion api={api} subject="user" signOut={signOut} />
  </MemoryRouter></QueryClientProvider>)
  return signOut
}

it('does not offer account deletion when the capability is disabled', async () => {
  const api = vi.fn(async (path: string) => path === '/me' ? { id: 'user' } : { accountDeletion: false })
  show(api as ApiRequest)
  await waitFor(() => expect(api).toHaveBeenCalledWith('/capabilities'))
  expect(screen.queryByRole('button', { name: 'Delete account' })).toBeNull()
})

it('supports keyboard access to the deletion dialog and restores focus on escape', async () => {
  const api: ApiRequest = async <T,>(path: string) =>
    (path === '/capabilities' ? { accountDeletion: true } : { id: 'user' }) as T
  const user = userEvent.setup()
  show(api)
  const trigger = await screen.findByRole('button', { name: 'Delete account' })
  await user.tab()
  expect(document.activeElement).toBe(trigger)
  await user.keyboard('{Enter}')
  const dialog = await screen.findByRole('dialog', { name: 'Delete your account?' })
  await waitFor(() => expect(dialog.contains(document.activeElement)).toBe(true))
  expect((await axe.run(dialog, { rules: { 'color-contrast': { enabled: false } } })).violations).toEqual([])
  await user.tab()
  expect(document.activeElement).toBe(screen.getByRole('textbox', { name: /type DELETE/i }))
  await user.type(screen.getByRole('textbox', { name: /type DELETE/i }), 'DELETE')
  expect(screen.getByRole('button', { name: 'Confirm deletion' })).toHaveProperty('disabled', false)
  await user.keyboard('{Escape}')
  await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull())
  expect(document.activeElement).toBe(trigger)
})

it('requires explicit confirmation and signs out after a durable request', async () => {
  const mockApi = vi.fn(async (path: string, options?: { method?: string }) => {
    if (path === '/capabilities') return { accountDeletion: true }
    return options?.method === 'DELETE' ? { status: 'pending' } : { id: 'user' }
  })
  const signOut = show(mockApi as ApiRequest)
  fireEvent.click(await screen.findByRole('button', { name: 'Delete account' }))
  const confirm = screen.getByRole('button', { name: 'Confirm deletion' })
  expect(confirm).toHaveProperty('disabled', true)
  fireEvent.change(screen.getByRole('textbox', { name: /type DELETE/i }), { target: { value: 'DELETE' } })
  fireEvent.click(screen.getByRole('button', { name: 'Cancel' }))
  fireEvent.click(await screen.findByRole('button', { name: 'Delete account' }))
  expect(screen.getByRole('button', { name: 'Confirm deletion' })).toHaveProperty('disabled', true)
  fireEvent.change(screen.getByRole('textbox', { name: /type DELETE/i }), { target: { value: 'DELETE' } })
  fireEvent.click(screen.getByRole('button', { name: 'Confirm deletion' }))
  await waitFor(() => expect(mockApi).toHaveBeenCalledWith('/me', { method: 'DELETE' }))
  await waitFor(() => expect(signOut).toHaveBeenCalledOnce())
  expect(await screen.findByText(/account deletion was requested/i)).toBeTruthy()
})

it('shows ownership requirements without signing out when deletion is rejected', async () => {
  const api: ApiRequest = async <T,>(path: string, options?: Parameters<ApiRequest>[1]) => {
    if (path === '/capabilities') return { accountDeletion: true } as T
    if (options?.method === 'DELETE') throw new ApiError(409, 'urn:identity:errors:ownership-transfer-required', 'Ownership transfer required')
    return { id: 'user' } as T
  }
  const signOut = show(api)
  fireEvent.click(await screen.findByRole('button', { name: 'Delete account' }))
  fireEvent.change(screen.getByRole('textbox', { name: /type DELETE/i }), { target: { value: 'DELETE' } })
  fireEvent.click(screen.getByRole('button', { name: 'Confirm deletion' }))
  expect(await screen.findByText(/transfer ownership of all your organizations/i)).toBeTruthy()
  expect(signOut).not.toHaveBeenCalled()
})

it('does not mislabel other conflicts as an ownership problem', async () => {
  const api: ApiRequest = async <T,>(path: string, options?: Parameters<ApiRequest>[1]) => {
    if (path === '/capabilities') return { accountDeletion: true } as T
    if (options?.method === 'DELETE') throw new ApiError(409, 'urn:identity:errors:deletion-conflict', 'Deletion is unavailable')
    return { id: 'user' } as T
  }
  show(api)
  fireEvent.click(await screen.findByRole('button', { name: 'Delete account' }))
  fireEvent.change(screen.getByRole('textbox', { name: /type DELETE/i }), { target: { value: 'DELETE' } })
  fireEvent.click(screen.getByRole('button', { name: 'Confirm deletion' }))
  expect(await screen.findByText('Deletion is unavailable')).toBeTruthy()
})

it('does not claim success or sign out when the server response is ambiguous', async () => {
  const api: ApiRequest = async <T,>(path: string, options?: Parameters<ApiRequest>[1]) =>
    (path === '/capabilities' ? { accountDeletion: true } : options?.method === 'DELETE' ? {} : { id: 'user' }) as T
  const signOut = show(api)
  fireEvent.click(await screen.findByRole('button', { name: 'Delete account' }))
  fireEvent.change(screen.getByRole('textbox', { name: /type DELETE/i }), { target: { value: 'DELETE' } })
  fireEvent.click(screen.getByRole('button', { name: 'Confirm deletion' }))
  expect(await screen.findByText(/deletion request could not be confirmed/i)).toBeTruthy()
  expect(signOut).not.toHaveBeenCalled()
})

it('explains that an unavailable response may follow an accepted request', async () => {
  const api: ApiRequest = async <T,>(path: string, options?: Parameters<ApiRequest>[1]) => {
    if (path === '/capabilities') return { accountDeletion: true } as T
    if (options?.method === 'DELETE') throw new ApiError(503, 'urn:identity:errors:account-deletion-unavailable', 'Account deletion is unavailable')
    return { id: 'user' } as T
  }
  show(api)
  fireEvent.click(await screen.findByRole('button', { name: 'Delete account' }))
  fireEvent.change(screen.getByRole('textbox', { name: /type DELETE/i }), { target: { value: 'DELETE' } })
  fireEvent.click(screen.getByRole('button', { name: 'Confirm deletion' }))
  expect(await screen.findByText(/request may have been accepted/i)).toBeTruthy()
})

it('keeps the accepted state and offers sign-out retry if logout fails', async () => {
  const api: ApiRequest = async <T,>(path: string, options?: Parameters<ApiRequest>[1]) =>
    (path === '/capabilities' ? { accountDeletion: true } : options?.method === 'DELETE' ? { status: 'pending' } : { id: 'user' }) as T
  const signOut = vi.fn().mockRejectedValueOnce(new Error('logout failed')).mockResolvedValue(undefined)
  show(api, signOut)
  fireEvent.click(await screen.findByRole('button', { name: 'Delete account' }))
  fireEvent.change(screen.getByRole('textbox', { name: /type DELETE/i }), { target: { value: 'DELETE' } })
  fireEvent.click(screen.getByRole('button', { name: 'Confirm deletion' }))
  fireEvent.click(await screen.findByRole('button', { name: 'Sign out' }))
  await waitFor(() => expect(signOut).toHaveBeenCalledTimes(2))
})
