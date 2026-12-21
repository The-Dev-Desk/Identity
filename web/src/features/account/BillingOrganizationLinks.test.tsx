// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, expect, it, vi } from 'vitest'
import { ApiError, type ApiRequest } from '../../shared/api'
import { BillingOrganizationLinks } from './BillingOrganizationLinks'

vi.mock('@auth0/auth0-react', () => ({ useAuth0: () => ({ loginWithRedirect: vi.fn() }) }))
afterEach(cleanup)

const organizations = [
  { id: 'current', name: 'Current', role: 'Owner', membershipId: 'one' },
  { id: 'other', name: 'Other', role: 'Owner', membershipId: 'two' },
  { id: 'member', name: 'Member', role: 'Member', membershipId: 'three' },
]

function show(request: (path: string, options?: Parameters<ApiRequest>[1]) => Promise<unknown>) {
  const api: ApiRequest = async <T,>() => ({ items: organizations, nextCursor: null }) as T
  const billingApi: ApiRequest = async <T,>(path: string, options?: Parameters<ApiRequest>[1]) => await request(path, options) as T
  render(<QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
    <MemoryRouter><BillingOrganizationLinks api={api} billingApi={billingApi} subject="subject"
      accountId="account" selectedOrganizationId="current" /></MemoryRouter>
  </QueryClientProvider>)
}

it('links only after confirmation and makes no access claim', async () => {
  const billing = vi.fn(async () => undefined)
  show(billing)
  fireEvent.click(screen.getByRole('button', { name: 'Link another organization' }))
  fireEvent.click(await screen.findByRole('button', { name: 'Other' }))
  expect(screen.queryByRole('button', { name: 'Member' })).toBeNull()
  expect(screen.getByText(/no unlink or authority-transfer flow/)).toBeTruthy()
  expect(billing).not.toHaveBeenCalled()
  fireEvent.click(screen.getByRole('button', { name: 'Confirm link' }))
  expect(await screen.findByText(/does not establish a subscription or access/)).toBeTruthy()
  expect(billing).toHaveBeenCalledWith('/billing-accounts/account/organizations', {
    method: 'POST', body: { organizationId: 'other' },
  })
})

it('shows a conflict when the organization is already linked elsewhere', async () => {
  show(async () => { throw new ApiError(409, undefined, 'Conflict') })
  fireEvent.click(screen.getByRole('button', { name: 'Link another organization' }))
  fireEvent.click(await screen.findByRole('button', { name: 'Other' }))
  fireEvent.click(screen.getByRole('button', { name: 'Confirm link' }))
  expect(await screen.findByText(/already linked to another billing account/)).toBeTruthy()
  expect(screen.queryByText(/does not establish a subscription or access/)).toBeNull()
})
