// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { ApiError, type ApiRequest } from '../../shared/api'
import { BillingCheckout } from './BillingCheckout'

vi.mock('@auth0/auth0-react', () => ({ useAuth0: () => ({ loginWithRedirect: vi.fn() }) }))
beforeEach(() => sessionStorage.clear())
afterEach(() => { cleanup(); vi.restoreAllMocks() })

function show(request: (path: string, options?: Parameters<ApiRequest>[1]) => Promise<unknown>) {
  const api: ApiRequest = async <T,>(path: string, options?: Parameters<ApiRequest>[1]) => await request(path, options) as T
  return render(<QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })}>
    <MemoryRouter><BillingCheckout billingApi={api} subject="user" accountId="account" organizationId="org" /></MemoryRouter>
  </QueryClientProvider>)
}

const notFound = () => { throw new ApiError(404, undefined, 'Not found') }

it('retains the exact initial attempt after an uncertain response and retries it after remount', async () => {
  const calls: Parameters<ApiRequest>[1][] = []
  let recorded = false
  const request = vi.fn(async (path: string, options?: Parameters<ApiRequest>[1]) => {
    if (path.endsWith('/proposal')) return recorded ? { operationId: calls[0]?.idempotencyKey, sessionRecorded: false } : notFound()
    if (path.endsWith('/modules')) return { moduleCodes: ['module-a'], nextCursor: null }
    calls.push(options)
    if (calls.length === 1) { recorded = true; throw new Error('Connection interrupted') }
    return { reference: 'cs_test_abc', url: 'https://checkout.stripe.com/c/pay/cs_test_abc' }
  })
  const rendered = show(request)
  fireEvent.change(await screen.findByLabelText('Module'), { target: { value: 'module-a' } })
  fireEvent.change(screen.getByLabelText('Seats'), { target: { value: '2' } })
  fireEvent.click(screen.getByRole('checkbox'))
  fireEvent.click(screen.getByRole('button', { name: 'Create Checkout link' }))
  expect(await screen.findByText('Connection interrupted')).toBeTruthy()
  expect(screen.getByText(/outcome may be uncertain/)).toBeTruthy()
  rendered.unmount()
  show(request)
  fireEvent.click(await screen.findByRole('button', { name: 'Retry saved Checkout' }))
  const link = await screen.findByRole('link', { name: 'Open secure Stripe Checkout' })
  expect(link.getAttribute('href')).toBe('https://checkout.stripe.com/c/pay/cs_test_abc')
  expect(calls).toHaveLength(2)
  expect(calls[1]).toEqual(calls[0])
  expect(calls[0]?.idempotencyKey).toMatch(/^[a-f0-9-]{36}$/i)
  expect(calls[0]?.body).toEqual({ items: [{ organizationId: 'org', moduleCode: 'module-a', seats: 2 }] })
  expect(JSON.stringify(sessionStorage)).not.toContain('checkout.stripe.com')
})

it('does not start a purchase when a recorded attempt cannot be recovered', async () => {
  const request = vi.fn(async () => ({ operationId: '00000000-0000-4000-8000-000000000001', sessionRecorded: false }))
  show(request)
  expect(await screen.findByText(/this tab cannot safely resume it/)).toBeTruthy()
  expect(screen.queryByRole('button', { name: 'Create Checkout link' })).toBeNull()
  expect(request).toHaveBeenCalledOnce()
})

it('blocks invalid saved recovery data and does not request the catalog or create a session', async () => {
  sessionStorage.setItem('billing-checkout:["user","account"]', 'invalid')
  const request = vi.fn(async () => notFound())
  show(request)
  expect(await screen.findByText(/recovery storage is unavailable or invalid/)).toBeTruthy()
  await waitFor(() => expect(request).toHaveBeenCalledOnce())
  expect(screen.queryByRole('button', { name: 'Create Checkout link' })).toBeNull()
})

it('does not offer an untrusted Checkout destination', async () => {
  const request = vi.fn(async (path: string) => {
    if (path.endsWith('/proposal')) return notFound()
    if (path.endsWith('/modules')) return { moduleCodes: ['module-a'], nextCursor: null }
    return { reference: 'cs_test_abc', url: 'https://checkout.stripe.com.example.test/c/pay' }
  })
  show(request)
  fireEvent.change(await screen.findByLabelText('Module'), { target: { value: 'module-a' } })
  fireEvent.click(screen.getByRole('checkbox'))
  fireEvent.click(screen.getByRole('button', { name: 'Create Checkout link' }))
  expect(await screen.findByText('Invalid Checkout destination.')).toBeTruthy()
  expect(screen.queryByRole('link', { name: 'Open secure Stripe Checkout' })).toBeNull()
})

it('rechecks the proposal immediately before submission and blocks a different recorded operation', async () => {
  let checks = 0
  const request = vi.fn(async (path: string) => {
    if (path.endsWith('/proposal')) {
      checks++
      return checks === 1 ? notFound() : { operationId: '00000000-0000-4000-8000-000000000001', sessionRecorded: false }
    }
    if (path.endsWith('/modules')) return { moduleCodes: ['module-a'], nextCursor: null }
    throw new Error('Unexpected Checkout request')
  })
  show(request)
  fireEvent.change(await screen.findByLabelText('Module'), { target: { value: 'module-a' } })
  fireEvent.click(screen.getByRole('checkbox'))
  fireEvent.click(screen.getByRole('button', { name: 'Create Checkout link' }))
  expect(await screen.findByText(/Another Checkout attempt is recorded/)).toBeTruthy()
  expect(request.mock.calls.filter(([path]) => path.endsWith('/checkout'))).toHaveLength(0)
})

it('reads provider status only when requested and does not infer access', async () => {
  const request = vi.fn(async (path: string) => {
    if (path.endsWith('/proposal')) return notFound()
    if (path.endsWith('/modules')) return { moduleCodes: ['module-a'], nextCursor: null }
    return { reference: 'cs_test_example', status: 'complete', paymentStatus: 'paid', subscriptionReference: 'sub_example' }
  })
  show(request)
  await screen.findByLabelText('Module')
  expect(request.mock.calls.filter(([path]) => path.endsWith('/checkout'))).toHaveLength(0)
  fireEvent.click(screen.getByRole('button', { name: 'Check recorded Checkout status' }))
  expect(await screen.findByText('Stripe session status: complete')).toBeTruthy()
  expect(screen.getByText('Stripe payment status: paid')).toBeTruthy()
  expect(screen.getByText(/do not establish reconciliation or access/)).toBeTruthy()
  expect(screen.queryByText('cs_test_example')).toBeNull()
  expect(request.mock.calls.filter(([path]) => path.endsWith('/checkout'))).toHaveLength(1)
})

it('reports missing status without claiming that no provider session exists', async () => {
  show(async (path) => path.endsWith('/modules') ? { moduleCodes: [], nextCursor: null } : notFound())
  fireEvent.click(screen.getByRole('button', { name: 'Check recorded Checkout status' }))
  expect(await screen.findByText(/Recorded Checkout status is unavailable or the account is inaccessible/)).toBeTruthy()
  expect(screen.getByText(/This does not prove that no provider session exists/)).toBeTruthy()
})

it('rejects unrecognized provider status values', async () => {
  show(async (path) => {
    if (path.endsWith('/proposal')) return notFound()
    if (path.endsWith('/modules')) return { moduleCodes: [], nextCursor: null }
    return { status: 'unexpected', paymentStatus: 'paid' }
  })
  fireEvent.click(screen.getByRole('button', { name: 'Check recorded Checkout status' }))
  expect(await screen.findByText('Invalid Checkout status response.')).toBeTruthy()
  expect(screen.queryByText('Stripe payment status: paid')).toBeNull()
})
