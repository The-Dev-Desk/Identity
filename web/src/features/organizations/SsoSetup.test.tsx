// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, expect, it, vi } from 'vitest'
import type { ApiRequest } from '../../shared/api'
import { SsoSetup } from './SsoSetup'

vi.mock('@auth0/auth0-react', () => ({ useAuth0: () => ({}) }))
afterEach(cleanup)

function setup(api: ApiRequest) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  return render(<QueryClientProvider client={client}><MemoryRouter><SsoSetup api={api} subject="user" organizationId="org" /></MemoryRouter></QueryClientProvider>)
}

it('requests a private organization-scoped link and opens it without a referrer', async () => {
  const mock = vi.fn(async (_path: string, options?: Parameters<ApiRequest>[1]) => options?.method
    ? { ticket: 'https://identity.example.test/setup?ticket=private' } : { status: 'not-configured', canManageConnection: true })
  const api: ApiRequest = async <T,>(path: string, options?: Parameters<ApiRequest>[1]) => await mock(path, options) as T
  setup(api)
  fireEvent.click(await screen.findByRole('button', { name: 'Set up SSO' }))
  const link = await screen.findByRole('link', { name: 'Open setup assistant' })
  expect(mock).toHaveBeenCalledWith('/organizations/org/sso/setup', { method: 'POST', tenantId: 'org' })
  expect(link.getAttribute('href')).toBe('https://identity.example.test/setup?ticket=private')
  expect(link.getAttribute('rel')).toContain('noreferrer')
  expect(screen.queryByText(/ticket=private/)).toBeNull()
})

it('rejects unsafe links and shows provider errors', async () => {
  const api: ApiRequest = async <T,>(_path: string, options?: Parameters<ApiRequest>[1]) =>
    (options?.method ? { ticket: 'http://identity.example.test/setup' } : { status: 'not-configured', canManageConnection: true }) as T
  setup(api)
  fireEvent.click(await screen.findByRole('button', { name: 'Set up SSO' }))
  await waitFor(() => expect(screen.getByRole('alert')).toBeTruthy())
  expect(screen.queryByRole('link', { name: 'Open setup assistant' })).toBeNull()
})

it('requires confirmation before disabling application SSO access', async () => {
  const mock = vi.fn(async (_path: string, options?: Parameters<ApiRequest>[1]) =>
    ({ status: options?.method === 'POST' ? 'disabled' : 'active', canManageConnection: true }))
  const api: ApiRequest = async <T,>(path: string, options?: Parameters<ApiRequest>[1]) => await mock(path, options) as T
  setup(api)
  fireEvent.click(await screen.findByRole('button', { name: 'Disable SSO access' }))
  expect(mock).not.toHaveBeenCalledWith('/organizations/org/sso/disable', expect.anything())
  const dialog = screen.getByRole('dialog', { name: 'Disable SSO access?' })
  expect(within(dialog).getByText(/Other organizations using the connection are not disabled/)).toBeTruthy()
  fireEvent.click(within(dialog).getByRole('button', { name: 'Disable SSO access' }))
  await waitFor(() => expect(mock).toHaveBeenCalledWith('/organizations/org/sso/disable', { method: 'POST', tenantId: 'org' }))
})

it('allows retrying revocation after disabling access succeeds but the provider fails', async () => {
  let disabled = false
  let attempts = 0
  const api: ApiRequest = async <T,>(_path: string, options?: Parameters<ApiRequest>[1]) => {
    if (options?.method === 'POST') {
      disabled = true
      if (++attempts === 1) throw new Error('Setup session revocation needs retrying')
    }
    return { status: disabled ? 'disabled' : 'active', canManageConnection: true } as T
  }
  setup(api)
  fireEvent.click(await screen.findByRole('button', { name: 'Disable SSO access' }))
  fireEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Disable SSO access' }))
  expect(await screen.findByText(/revocation needs retrying/)).toBeTruthy()
  fireEvent.click(await screen.findByRole('button', { name: 'Retry setup session revocation' }))
  await waitFor(() => expect(attempts).toBe(2))
})

it('attaches a shared connection and hides provider controls for the attached organization', async () => {
  let attached = false
  const mock = vi.fn(async (_path: string, options?: Parameters<ApiRequest>[1]) => {
    if (options?.method === 'POST') attached = true
    return { status: attached ? 'active' : 'not-configured', canManageConnection: !attached }
  })
  const api: ApiRequest = async <T,>(path: string, options?: Parameters<ApiRequest>[1]) => await mock(path, options) as T
  setup(api)
  fireEvent.change(await screen.findByLabelText('Managing organization ID'), { target: { value: 'source-id' } })
  fireEvent.click(screen.getByRole('button', { name: 'Use existing SSO' }))
  await screen.findByText('This connection is managed by another organization.')
  expect(mock).toHaveBeenCalledWith('/organizations/org/sso/attach', {
    method: 'POST', tenantId: 'org', body: { sourceOrganizationId: 'source-id' },
  })
  expect(screen.queryByRole('button', { name: 'Set up SSO' })).toBeNull()
})

it('confirms transfer of provider management', async () => {
  let transferred = false
  const mock = vi.fn(async (_path: string, options?: Parameters<ApiRequest>[1]) => {
    if (options?.method === 'POST') transferred = true
    return { status: 'active', canManageConnection: !transferred }
  })
  const api: ApiRequest = async <T,>(path: string, options?: Parameters<ApiRequest>[1]) => await mock(path, options) as T
  setup(api)
  fireEvent.change(await screen.findByLabelText('New managing organization ID'), { target: { value: 'target-id' } })
  fireEvent.click(screen.getByRole('button', { name: 'Transfer SSO management' }))
  const dialog = screen.getByRole('dialog', { name: 'Transfer SSO management?' })
  expect(mock).not.toHaveBeenCalledWith('/organizations/org/sso/transfer-management', expect.anything())
  fireEvent.click(within(dialog).getByRole('button', { name: 'Transfer SSO management' }))
  await screen.findByText('This connection is managed by another organization.')
  expect(mock).toHaveBeenCalledWith('/organizations/org/sso/transfer-management', {
    method: 'POST', tenantId: 'org', body: { targetOrganizationId: 'target-id' },
  })
})
