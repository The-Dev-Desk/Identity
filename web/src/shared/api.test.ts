// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from 'vitest'
import { ApiError, createApi, createBillingApi } from './api'

afterEach(() => { vi.restoreAllMocks(); vi.useRealTimers() })

describe('API client', () => {
  it('sends the bearer token and tenant selector without credentials', async () => {
    const fetchMock = vi.spyOn(globalThis, 'fetch').mockResolvedValue(new Response('{}', { status: 200 }))
    const api = createApi(async () => 'access-token')
    await api('/invitations', { method: 'POST', tenantId: 'tenant', idempotencyKey: 'key', body: { email: 'person@example.test' } })
    const [url, options] = fetchMock.mock.calls[0]
    expect(url).toBe('/v1/invitations')
    const headers = options?.headers as Headers
    expect(headers.get('Authorization')).toBe('Bearer access-token')
    expect(headers.get('X-Tenant-Id')).toBe('tenant')
    expect(headers.get('Idempotency-Key')).toBe('key')
    expect(options?.credentials).toBe('omit')
    expect(options?.redirect).toBe('error')
    expect(options?.body).toBe('{"email":"person@example.test"}')
  })

  it('sends Billing requests through the dedicated same-origin route', async () => {
    const fetchMock = vi.spyOn(globalThis, 'fetch').mockResolvedValue(new Response('{}', { status: 200 }))
    await createBillingApi(async () => 'access-token')('/billing-accounts/example')
    const [url, options] = fetchMock.mock.calls[0]
    expect(url).toBe('/billing-api/v1/billing-accounts/example')
    const headers = options?.headers
    expect(headers instanceof Headers ? headers.get('Authorization') : null).toBe('Bearer access-token')
    expect(options?.credentials).toBe('omit')
    expect(options?.cache).toBe('no-store')
    expect(options?.redirect).toBe('error')
  })

  it('retains the problem type for MFA and verification errors', async () => {
    vi.spyOn(globalThis, 'fetch').mockResolvedValue(new Response(
      JSON.stringify({ type: 'urn:identity:errors:mfa-required', title: 'Multi-factor authentication required' }),
      { status: 403, headers: { 'content-type': 'application/problem+json' } },
    ))
    await expect(createApi(async () => 'token')('/me')).rejects.toMatchObject({
      status: 403, problemType: 'urn:identity:errors:mfa-required',
    } satisfies Partial<ApiError>)
  })

  it('sends a versioned DELETE and accepts an empty response', async () => {
    const fetchMock = vi.spyOn(globalThis, 'fetch').mockResolvedValue(new Response(null, { status: 204 }))
    await expect(createApi(async () => 'token')('/memberships/id', {
      method: 'DELETE', tenantId: 'tenant', expectedVersion: 4,
    })).resolves.toBeUndefined()
    const headers = fetchMock.mock.calls[0][1]?.headers as Headers
    expect(headers.get('If-Match')).toBe('"4"')
    expect(headers.get('X-Tenant-Id')).toBe('tenant')
  })

  it('sends authenticated binary uploads and reads binary responses', async () => {
    const result = new Blob(['image'], { type: 'image/png' })
    const fetchMock = vi.spyOn(globalThis, 'fetch').mockResolvedValue(new Response(result, { status: 200 }))
    const upload = new Blob(['upload'], { type: 'image/jpeg' })
    const api = createApi(async () => 'token')
    const response = await api<Blob>('/image', { method: 'PUT', tenantId: 'tenant', body: upload, responseType: 'blob' })
    const options = fetchMock.mock.calls[0][1]
    const headers = options?.headers as Headers
    expect(headers.get('Authorization')).toBe('Bearer token')
    expect(headers.get('X-Tenant-Id')).toBe('tenant')
    expect(headers.get('Content-Type')).toBe('image/jpeg')
    expect(options?.body).toBe(upload)
    expect(response).toBeInstanceOf(Blob)
  })

  it('rejects invalid concurrency versions without making a request', async () => {
    const fetchMock = vi.spyOn(globalThis, 'fetch')
    await expect(createApi(async () => 'token')('/memberships/id', {
      method: 'DELETE', expectedVersion: Number.MAX_SAFE_INTEGER + 1,
    })).rejects.toThrow('Invalid resource version')
    expect(fetchMock).not.toHaveBeenCalled()
  })

  it('keeps read and onboarding policy cooldowns independent', async () => {
    vi.useFakeTimers()
    vi.setSystemTime(new Date('2026-01-01T00:00:00Z'))
    const fetchMock = vi.spyOn(globalThis, 'fetch')
      .mockResolvedValueOnce(new Response(JSON.stringify({ type: 'urn:identity:errors:rate-limited' }), {
        status: 429, headers: { 'Retry-After': '10', 'content-type': 'application/problem+json' },
      }))
      .mockImplementation(async () => new Response('{}', { status: 200 }))
    const api = createApi(async () => 'token')
    await expect(api('/users?search=first')).rejects.toMatchObject({ status: 429, retryAt: Date.now() + 10_000 })
    await expect(api('/memberships?userId=1')).rejects.toMatchObject({ status: 429 })
    await expect(api('/users?search=second')).rejects.toMatchObject({ status: 429 })
    await expect(api('/invitations?email=test')).rejects.toMatchObject({ status: 429 })
    await expect(api('/audit-records?sort=recent')).rejects.toMatchObject({ status: 429 })
    await expect(api('/organizations/1/member-count')).rejects.toMatchObject({ status: 429 })
    expect(fetchMock).toHaveBeenCalledTimes(1)
    await expect(api('/me/organizations?search=test')).rejects.toMatchObject({ status: 429 })
    await api('/invitations', { method: 'POST' })
    await api('/organization-creation-attempt')
    await api('/memberships/1', { method: 'DELETE', expectedVersion: 1 })
    expect(fetchMock).toHaveBeenCalledTimes(4)
    vi.advanceTimersByTime(10_000)
    await api('/users?search=second')
    expect(fetchMock).toHaveBeenCalledTimes(5)
    vi.useRealTimers()
  })

  it('shares member-count rate limits with other reads', async () => {
    const fetchMock = vi.spyOn(globalThis, 'fetch')
      .mockResolvedValueOnce(new Response(JSON.stringify({ type: 'urn:identity:errors:rate-limited' }), {
        status: 429, headers: { 'Retry-After': '10', 'content-type': 'application/problem+json' },
      }))
    const api = createApi(async () => 'token')
    await expect(api('/organizations/1/member-count')).rejects.toMatchObject({ status: 429 })
    await expect(api('/users')).rejects.toMatchObject({ status: 429 })
    expect(fetchMock).toHaveBeenCalledTimes(1)
  })

  it('does not block reads when an onboarding operation is rate limited', async () => {
    const fetchMock = vi.spyOn(globalThis, 'fetch')
      .mockResolvedValueOnce(new Response(JSON.stringify({ type: 'urn:identity:errors:rate-limited' }), {
        status: 429, headers: { 'Retry-After': '10', 'content-type': 'application/problem+json' },
      }))
      .mockResolvedValue(new Response('{}', { status: 200 }))
    const api = createApi(async () => 'token')
    await expect(api('/invitations', { method: 'POST' })).rejects.toMatchObject({ status: 429 })
    await expect(api('/organization-creation-attempt')).rejects.toMatchObject({ status: 429 })
    await api('/invitations?view=pending')
    expect(fetchMock).toHaveBeenCalledTimes(2)
  })

  it('keeps an invitation-specific resend cooldown separate from the shared policy', async () => {
    vi.useFakeTimers()
    const fetchMock = vi.spyOn(globalThis, 'fetch')
      .mockResolvedValueOnce(new Response(JSON.stringify({ type: 'urn:identity:errors:invitation-resend-rate-limited' }), {
        status: 429, headers: { 'Retry-After': '10', 'content-type': 'application/problem+json' },
      }))
      .mockResolvedValue(new Response('{}', { status: 200 }))
    const api = createApi(async () => 'token')
    const options = { method: 'POST' as const }
    await expect(api('/invitations/1/resend', options)).rejects.toMatchObject({ status: 429 })
    await expect(api('/invitations/1/resend', options)).rejects.toMatchObject({ status: 429 })
    await api('/audit-records?sort=recent')
    expect(fetchMock).toHaveBeenCalledTimes(2)
    vi.useRealTimers()
  })

  it('handles HTTP-date and missing Retry-After values', async () => {
    vi.useFakeTimers()
    vi.setSystemTime(new Date('2026-01-01T00:00:00Z'))
    const fetchMock = vi.spyOn(globalThis, 'fetch')
      .mockResolvedValueOnce(new Response('{}', { status: 429, headers: {
        'Retry-After': 'Thu, 01 Jan 2026 00:01:30 GMT', Date: 'Thu, 01 Jan 2026 00:01:00 GMT',
      } }))
      .mockResolvedValueOnce(new Response('{}', { status: 429 }))
    const api = createApi(async () => 'token')
    await expect(api('/users?search=a')).rejects.toMatchObject({ retryAt: Date.now() + 30_000 })
    await expect(api('/me/organizations?search=a')).rejects.toMatchObject({ status: 429, retryAt: undefined })
    expect(fetchMock).toHaveBeenCalledTimes(2)
    vi.useRealTimers()
  })

  it('does not send a search cancelled while obtaining a token', async () => {
    const fetchMock = vi.spyOn(globalThis, 'fetch')
    const controller = new AbortController()
    const api = createApi(async () => { controller.abort(); return 'token' })
    await expect(api('/users?search=a', { signal: controller.signal })).rejects.toMatchObject({ name: 'AbortError' })
    expect(fetchMock).not.toHaveBeenCalled()
  })

  it('does not repeat a rate-limited mutation before its retry time', async () => {
    vi.useFakeTimers()
    const fetchMock = vi.spyOn(globalThis, 'fetch')
      .mockResolvedValueOnce(new Response('{}', { status: 429, headers: { 'Retry-After': '5' } }))
      .mockImplementation(async () => new Response('{}', { status: 200 }))
    const api = createApi(async () => 'token')
    const options = { method: 'POST' as const }
    await expect(api('/invitations/1/resend', options)).rejects.toMatchObject({ status: 429 })
    await expect(api('/invitations/1/resend', options)).rejects.toMatchObject({ status: 429 })
    expect(fetchMock).toHaveBeenCalledTimes(1)
    vi.advanceTimersByTime(5000)
    expect(fetchMock).toHaveBeenCalledTimes(1)
    await api('/invitations/1/resend', options)
    expect(fetchMock).toHaveBeenCalledTimes(2)
  })

})
