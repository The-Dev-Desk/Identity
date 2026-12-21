export class ApiError extends Error {
  readonly status: number
  readonly problemType: string | undefined
  readonly retryAt: number | undefined

  constructor(
    status: number,
    problemType: string | undefined,
    message: string,
    retryAt?: number,
  ) {
    super(message)
    this.status = status
    this.problemType = problemType
    this.retryAt = retryAt
  }
}

export function isEmailNotVerified(error: unknown): boolean {
  return error instanceof ApiError && error.status === 403 &&
    error.problemType === 'urn:identity:errors:identity-not-verified'
}

export function isSessionError(error: unknown): boolean {
  if (error instanceof ApiError && error.status === 401) return true
  return error instanceof Error && 'error' in error && typeof error.error === 'string' &&
    ['login_required', 'consent_required', 'interaction_required', 'timeout', 'missing_refresh_token', 'invalid_grant'].includes(error.error)
}

export type Page<T> = { items: T[]; nextCursor: string | null }
export type Organization = { id: string; name: string; membershipId: string; role: string; description?: string | null; membershipVersion?: number | null }
export type TenantUser = { id: string; email: string; status: string; version: number }
export type Role = { id: string; code: string; permissions: string[] }

type RequestOptions = {
  method?: 'GET' | 'POST' | 'PUT' | 'PATCH' | 'DELETE'
  body?: object
  tenantId?: string
  idempotencyKey?: string
  expectedVersion?: number
  signal?: AbortSignal
  responseType?: 'blob'
}

export type ApiRequest = <T>(path: string, options?: RequestOptions) => Promise<T>

export function retryTime(response: Response): number | undefined {
  const value = response.headers.get('Retry-After')?.trim()
  if (!value) return undefined
  const now = Date.now()
  if (/^\d+$/.test(value)) {
    const time = now + Number(value) * 1000
    return Number.isSafeInteger(time) ? time : undefined
  }
  const date = Date.parse(value)
  if (!Number.isFinite(date)) return undefined
  const serverDate = Date.parse(response.headers.get('Date') ?? '')
  return now + Math.max(0, date - (Number.isFinite(serverDate) ? serverDate : now))
}

function policyGroup(path: string, method: string): string | undefined {
  const endpoint = path.split('?')[0]
  if (method === 'GET' && (
    endpoint === '/me' || endpoint === '/me/display-name' || endpoint === '/me/photo' || endpoint === '/me/organizations' ||
    endpoint.startsWith('/me/organizations/') || endpoint === '/me/archived-organizations' ||
    endpoint === '/capabilities' || endpoint === '/invitations' || endpoint === '/users' ||
    endpoint.startsWith('/users/') || endpoint === '/memberships' ||
    endpoint === '/audit-records' || endpoint === '/roles' || endpoint === '/permissions' ||
    /^\/organizations\/[^/]+(?:\/member-count|\/logo)?$/.test(endpoint)
  )) return 'read-policy'
  if (endpoint === '/me/display-name' || endpoint === '/me/photo') return 'onboarding-policy'
  if (endpoint === '/invitations' || endpoint.startsWith('/invitations/')) return 'onboarding-policy'
  if (endpoint === '/organization-creation-attempt' || endpoint.startsWith('/organization-creation-attempt/')) return 'onboarding-policy'
  if (method === 'POST' && (endpoint === '/organizations' || endpoint === '/onboarding/organizations' || endpoint === '/me/registration')) return 'onboarding-policy'
  return undefined
}

export function createApi(getToken: () => Promise<string>): ApiRequest {
  return createServiceApi(getToken, 'identity')
}

export function createBillingApi(getToken: () => Promise<string>): ApiRequest {
  return createServiceApi(getToken, 'billing')
}

function createServiceApi(getToken: () => Promise<string>, service: 'identity' | 'billing'): ApiRequest {
  const limits = new Map<string, ApiError>()
  return async <T>(path: string, options: RequestOptions = {}): Promise<T> => {
    const method = options.method ?? 'GET'
    const group = service === 'identity' ? policyGroup(path, method) : undefined
    const localGroup = `${method}:${path}`
    for (const key of [group, localGroup]) {
      if (!key) continue
      const limit = limits.get(key)
      if (limit?.retryAt && limit.retryAt > Date.now()) throw limit
      if (limit) limits.delete(key)
    }
    const token = await getToken()
    options.signal?.throwIfAborted()
    const headers = new Headers({ Authorization: `Bearer ${token}` })
    const body = options.body
    const binaryBody = body instanceof Blob
    if (body) headers.set('Content-Type', binaryBody ? body.type || 'application/octet-stream' : 'application/json')
    if (options.tenantId) headers.set('X-Tenant-Id', options.tenantId)
    if (options.idempotencyKey) headers.set('Idempotency-Key', options.idempotencyKey)
    if (options.expectedVersion !== undefined) {
      if (!Number.isSafeInteger(options.expectedVersion) || options.expectedVersion < 0) throw new Error('Invalid resource version')
      headers.set('If-Match', `"${options.expectedVersion}"`)
    }
    const prefix = service === 'identity' ? '/v1' : '/billing-api/v1'
    const response = await fetch(`${prefix}${path}`, {
      method: options.method ?? 'GET',
      headers,
      body: body ? (binaryBody ? body : JSON.stringify(body)) : undefined,
      cache: 'no-store',
      credentials: 'omit',
      redirect: 'error',
      signal: options.signal,
    })
    if (!response.ok) {
      const problem: { type?: string; title?: string } =
        response.headers.get('content-type')?.includes('application/problem+json')
          ? await response.json()
          : {}
      const error = new ApiError(response.status, problem.type, problem.title || `Request failed (${response.status})`,
        response.status === 429 ? retryTime(response) : undefined)
      const key = group && error.problemType === 'urn:identity:errors:rate-limited' ? group : localGroup
      if (error.retryAt && error.retryAt > Date.now() && error.retryAt > (limits.get(key)?.retryAt ?? 0)) limits.set(key, error)
      throw error
    }
    if (response.status === 204) return undefined as T
    if (options.responseType === 'blob') return await response.blob() as T
    return await response.json() as T
  }
}
