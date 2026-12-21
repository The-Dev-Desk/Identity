// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, expect, it, vi } from 'vitest'
import { ApiError, type ApiRequest } from '../../shared/api'
import { BillingSubscriptions } from './BillingSubscriptions'

vi.mock('@auth0/auth0-react', () => ({ useAuth0: () => ({ loginWithRedirect: vi.fn() }) }))
afterEach(cleanup)

const owner = { id: 'owner', name: 'Owner organization', role: 'Owner', membershipId: 'membership' }
const member = { id: 'member', name: 'Member organization', role: 'Member', membershipId: 'membership-2' }

function show(identity: (path: string) => Promise<unknown>, billing: (path: string, options?: Parameters<ApiRequest>[1]) => Promise<unknown>) {
  const api: ApiRequest = async <T,>(path: string) => await identity(path) as T
  const billingApi: ApiRequest = async <T,>(path: string, options?: Parameters<ApiRequest>[1]) => await billing(path, options) as T
  render(<QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
    <MemoryRouter><BillingSubscriptions api={api} billingApi={billingApi} subject="subject" /></MemoryRouter>
  </QueryClientProvider>)
}

it('discovers the selected owner account and paginates subscription statuses', async () => {
  const billing = vi.fn(async (path: string) => {
    if (path === '/billing-accounts/by-organization/owner') return { id: 'account' }
    if (path === '/billing-accounts/account/subscriptions') return {
      subscriptions: [{ reference: 'first', status: 'active', cancelAtPeriodEnd: true, itemsHaveMore: true, hasPendingUpdate: null }],
      nextCursor: 'next',
    }
    if (path === '/billing-accounts/account/subscriptions?startingAfter=next') return { subscriptions: [], nextCursor: null }
    throw new Error('Unexpected Billing request')
  })
  show(async () => ({ items: [owner, member], nextCursor: null }), billing)
  expect(await screen.findByRole('button', { name: owner.name })).toBeTruthy()
  expect(screen.queryByRole('button', { name: member.name })).toBeNull()
  expect(billing).not.toHaveBeenCalled()
  fireEvent.click(screen.getByRole('button', { name: owner.name }))
  expect(await screen.findByText('Status: active')).toBeTruthy()
  expect(screen.getByText(/do not confirm payment or access/)).toBeTruthy()
  expect(screen.getByText(/Additional subscription items are not shown/)).toBeTruthy()
  expect(screen.getByText(/Update status is unavailable/)).toBeTruthy()
  fireEvent.click(screen.getByRole('button', { name: 'Next subscriptions' }))
  expect(await screen.findByText('No subscriptions on this page.')).toBeTruthy()
  fireEvent.click(screen.getByRole('button', { name: 'Previous subscriptions' }))
  expect(await screen.findByText('Status: active')).toBeTruthy()
})

it('does not interpret an inaccessible account as absent', async () => {
  show(async () => ({ items: [owner], nextCursor: null }), async () => { throw new ApiError(404, undefined, 'Not found') })
  fireEvent.click(await screen.findByRole('button', { name: owner.name }))
  expect(await screen.findByText(/not found or is not accessible/)).toBeTruthy()
  expect(screen.queryByText('No subscriptions on this page.')).toBeNull()
})

it('creates an account only after explicit confirmation and reloads the account', async () => {
  let created = false
  const billing = vi.fn(async (path: string, options?: Parameters<ApiRequest>[1]) => {
    if (path === '/billing-accounts' && options?.method === 'POST') {
      created = true
      return { id: 'account', authorityOrganizationId: 'owner' }
    }
    if (path === '/billing-accounts/by-organization/owner') {
      if (!created) throw new ApiError(404, undefined, 'Not found')
      return { id: 'account' }
    }
    if (path === '/billing-accounts/account/subscriptions') return { subscriptions: [], nextCursor: null }
    throw new Error('Unexpected Billing request')
  })
  show(async () => ({ items: [owner], nextCursor: null }), billing)
  fireEvent.click(await screen.findByRole('button', { name: owner.name }))
  fireEvent.click(await screen.findByRole('button', { name: 'Set up billing account' }))
  expect(billing).not.toHaveBeenCalledWith('/billing-accounts', expect.anything())
  fireEvent.click(screen.getByRole('button', { name: 'Confirm setup' }))
  expect(await screen.findByText('No subscriptions on this page.')).toBeTruthy()
  expect(billing).toHaveBeenCalledWith('/billing-accounts', { method: 'POST', body: { organizationId: 'owner' } })
})

it('reports account setup conflicts without treating them as success', async () => {
  show(async () => ({ items: [owner], nextCursor: null }), async (path) => {
    if (path === '/billing-accounts') throw new ApiError(409, undefined, 'Conflict')
    throw new ApiError(404, undefined, 'Not found')
  })
  fireEvent.click(await screen.findByRole('button', { name: owner.name }))
  fireEvent.click(await screen.findByRole('button', { name: 'Set up billing account' }))
  fireEvent.click(screen.getByRole('button', { name: 'Confirm setup' }))
  expect(await screen.findByText(/already be linked to another billing account/)).toBeTruthy()
  expect(screen.queryByText('No subscriptions on this page.')).toBeNull()
})

it('shows paginated invoice amounts without exposing hosted bearer links', async () => {
  const billing = vi.fn(async (path: string) => {
    if (path.includes('/by-organization/')) return { id: 'account' }
    if (path.endsWith('/subscriptions')) return { subscriptions: [], nextCursor: null }
    if (path.endsWith('/invoices')) return { invoices: [{
      reference: 'first', number: 'INV-1', status: 'open', currency: 'usd', amountDue: 1200, amountPaid: 0,
      hostedUrl: 'https://example.test/sensitive',
    }], nextCursor: 'next' }
    if (path.endsWith('/invoices?startingAfter=next')) return { invoices: [], nextCursor: null }
    throw new Error('Unexpected Billing request')
  })
  show(async () => ({ items: [owner], nextCursor: null }), billing)
  fireEvent.click(await screen.findByRole('button', { name: owner.name }))
  fireEvent.click(await screen.findByRole('button', { name: 'View invoices' }))
  expect(await screen.findByText('Invoice INV-1')).toBeTruthy()
  expect(screen.getByText(/Amount due: .* USD smallest units/)).toBeTruthy()
  expect(screen.queryByRole('link', { name: /invoice/i })).toBeNull()
  fireEvent.click(screen.getByRole('button', { name: 'Next invoices' }))
  expect(await screen.findByText('No invoices on this page.')).toBeTruthy()
  fireEvent.click(screen.getByRole('button', { name: 'Previous invoices' }))
  expect(await screen.findByText('Invoice INV-1')).toBeTruthy()
})

it('keeps one payment-method action when Checkout is toggled with invoices open', async () => {
  show(async () => ({ items: [owner], nextCursor: null }), async (path) => {
    if (path.includes('/by-organization/')) return { id: 'account' }
    if (path.endsWith('/subscriptions')) return { subscriptions: [], nextCursor: null }
    if (path.endsWith('/invoices')) return { invoices: [], nextCursor: null }
    if (path.endsWith('/checkout/proposal')) throw new ApiError(404, undefined, 'Not found')
    if (path.endsWith('/checkout/modules')) return { moduleCodes: [], nextCursor: null }
    throw new Error('Unexpected Billing request')
  })
  fireEvent.click(await screen.findByRole('button', { name: owner.name }))
  fireEvent.click(await screen.findByRole('button', { name: 'View invoices' }))
  await screen.findByText('No invoices on this page.')
  expect(screen.getAllByRole('button', { name: 'Update payment method' })).toHaveLength(1)
  fireEvent.click(screen.getByRole('button', { name: 'Initial Checkout' }))
  expect(screen.getAllByRole('button', { name: 'Update payment method' })).toHaveLength(1)
  fireEvent.click(screen.getByRole('button', { name: 'Hide Checkout' }))
  expect(screen.getAllByRole('button', { name: 'Update payment method' })).toHaveLength(1)
})

it('rejects invoice amounts that cannot be represented exactly', async () => {
  show(async () => ({ items: [owner], nextCursor: null }), async (path) => {
    if (path.includes('/by-organization/')) return { id: 'account' }
    if (path.endsWith('/subscriptions')) return { subscriptions: [], nextCursor: null }
    return { invoices: [{ reference: 'first', number: null, status: 'open', currency: 'usd',
      amountDue: Number.MAX_SAFE_INTEGER + 1, amountPaid: 0 }], nextCursor: null }
  })
  fireEvent.click(await screen.findByRole('button', { name: owner.name }))
  fireEvent.click(await screen.findByRole('button', { name: 'View invoices' }))
  expect(await screen.findByText('Invalid invoice response.')).toBeTruthy()
})

it('allows navigation to owner organizations on later pages', async () => {
  const identity = vi.fn(async (path: string) => path.includes('cursor=next')
    ? { items: [owner], nextCursor: null }
    : { items: [member], nextCursor: 'next' })
  show(identity, async () => { throw new Error('Unexpected Billing request') })
  expect(await screen.findByText('No organizations you own on this page.')).toBeTruthy()
  fireEvent.click(screen.getByRole('button', { name: 'Next organizations' }))
  expect(await screen.findByRole('button', { name: owner.name })).toBeTruthy()
  expect(screen.getByRole('button', { name: 'Previous organizations' })).toBeTruthy()
})

it('reports malformed organization data rather than treating it as an empty page', async () => {
  show(async () => ({ items: [] }), async () => { throw new Error('Unexpected Billing request') })
  expect(await screen.findByText('Invalid organization response.')).toBeTruthy()
  expect(screen.queryByText('No organizations you own on this page.')).toBeNull()
})

it('does not retain another organization subscription when selection changes', async () => {
  const second = { ...owner, id: 'other', name: 'Other organization' }
  show(async () => ({ items: [owner, second], nextCursor: null }), async (path) => {
    if (path.endsWith('/owner')) return { id: 'account' }
    if (path.endsWith('/other')) throw new ApiError(404, undefined, 'Not found')
    return { subscriptions: [{ reference: 'first', status: 'active', cancelAtPeriodEnd: false, itemsHaveMore: false, hasPendingUpdate: false }], nextCursor: null }
  })
  fireEvent.click(await screen.findByRole('button', { name: owner.name }))
  expect(await screen.findByText('Status: active')).toBeTruthy()
  fireEvent.click(screen.getByRole('button', { name: second.name }))
  expect(await screen.findByText(/not found or is not accessible/)).toBeTruthy()
  expect(screen.queryByText('Status: active')).toBeNull()
})

it('shows the MFA-required response and does not request subscriptions', async () => {
  const billing = vi.fn(async () => { throw new ApiError(403, 'urn:billing:errors:mfa-required', 'Multi-factor authentication required') })
  show(async () => ({ items: [owner], nextCursor: null }), billing)
  fireEvent.click(await screen.findByRole('button', { name: owner.name }))
  expect(await screen.findByRole('button', { name: 'Sign in again with MFA' })).toBeTruthy()
  expect(billing).toHaveBeenCalledTimes(1)
})

it('rejects malformed subscription data instead of reporting an empty result', async () => {
  show(async () => ({ items: [owner], nextCursor: null }), async (path) =>
    path.includes('/by-organization/') ? { id: 'account' } : { subscriptions: [] })
  fireEvent.click(await screen.findByRole('button', { name: owner.name }))
  expect(await screen.findByText('Invalid subscription response.')).toBeTruthy()
  await waitFor(() => expect(screen.queryByText('No subscriptions on this page.')).toBeNull())
})
