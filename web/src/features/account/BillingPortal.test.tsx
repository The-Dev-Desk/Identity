// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, expect, it, vi } from 'vitest'
import { type ApiRequest } from '../../shared/api'
import { BillingPortal } from './BillingPortal'

vi.mock('@auth0/auth0-react', () => ({ useAuth0: () => ({ loginWithRedirect: vi.fn() }) }))
afterEach(cleanup)

function show(request: (path: string, options?: Parameters<ApiRequest>[1]) => Promise<unknown>,
  action: { kind: 'payment' } | { kind: 'cancellation'; subscriptionReference: string; subscriptionNumber: number }) {
  const api: ApiRequest = async <T,>(path: string, options?: Parameters<ApiRequest>[1]) => await request(path, options) as T
  render(<QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })}>
    <MemoryRouter><BillingPortal billingApi={api} accountId="account" action={action} /></MemoryRouter>
  </QueryClientProvider>)
}

it('creates a restricted payment portal link only after confirmation', async () => {
  const api = vi.fn(async () => ({ reference: 'session', url: 'https://billing.stripe.com/p/session/example' }))
  show(api, { kind: 'payment' })
  fireEvent.click(screen.getByRole('button', { name: 'Update payment method' }))
  expect(api).not.toHaveBeenCalled()
  expect(screen.getByText(/does not mean a payment method was updated/)).toBeTruthy()
  fireEvent.click(screen.getByRole('button', { name: 'Create portal link' }))
  const link = await screen.findByRole('link', { name: 'Open secure Stripe portal' })
  expect(link.getAttribute('href')).toBe('https://billing.stripe.com/p/session/example')
  expect(link.getAttribute('rel')).toContain('noreferrer')
  expect(api).toHaveBeenCalledOnce()
  expect(api).toHaveBeenCalledWith('/billing-accounts/account/payment-method-session', { method: 'POST' })
  fireEvent.click(screen.getByRole('button', { name: 'Close' }))
  fireEvent.click(await screen.findByRole('button', { name: 'Update payment method' }))
  expect(screen.queryByRole('link', { name: 'Open secure Stripe portal' })).toBeNull()
})

it('warns that cancellation affects the entire subscription', async () => {
  const api = vi.fn(async () => ({ reference: 'session', url: 'https://billing.stripe.com/p/session/example' }))
  show(api, { kind: 'cancellation', subscriptionReference: 'sub_test', subscriptionNumber: 1 })
  fireEvent.click(screen.getByRole('button', { name: 'Review cancellation for subscription 1' }))
  expect(screen.getByText(/entire subscription, including all organizations and modules/)).toBeTruthy()
  expect(api).not.toHaveBeenCalled()
  fireEvent.click(screen.getByRole('button', { name: 'Create portal link' }))
  expect(await screen.findByRole('link', { name: 'Open secure Stripe portal' })).toBeTruthy()
  expect(api).toHaveBeenCalledWith('/billing-accounts/account/subscriptions/sub_test/cancellation-session', { method: 'POST' })
})

it.each([
  'https://billing.stripe.com.example.test/p/session/example',
  'http://billing.stripe.com/p/session/example',
  'https://billing.stripe.com:444/p/session/example',
  'https://user@billing.stripe.com/p/session/example',
])('rejects an unsafe hosted destination', async (url) => {
  show(async () => ({ reference: 'session', url }), { kind: 'payment' })
  fireEvent.click(screen.getByRole('button', { name: 'Update payment method' }))
  fireEvent.click(screen.getByRole('button', { name: 'Create portal link' }))
  expect(await screen.findByText('Invalid portal destination.')).toBeTruthy()
  expect(screen.queryByRole('link', { name: 'Open secure Stripe portal' })).toBeNull()
  expect(screen.getByText(/Retrying creates a new link/)).toBeTruthy()
})

it('does not send a second request while a portal session is pending', async () => {
  const api = vi.fn(() => new Promise<unknown>(() => {}))
  show(api, { kind: 'payment' })
  fireEvent.click(screen.getByRole('button', { name: 'Update payment method' }))
  const create = screen.getByRole('button', { name: 'Create portal link' })
  fireEvent.click(create)
  fireEvent.click(create)
  await vi.waitFor(() => expect(api).toHaveBeenCalledOnce())
})
