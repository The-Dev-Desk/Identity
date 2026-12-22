import { readFileSync } from 'node:fs'
import { fileURLToPath } from 'node:url'
import { afterEach, expect, it, vi } from 'vitest'
import config from './vite.config'

afterEach(() => vi.unstubAllEnvs())

it.each([
  ['', '', false],
  ['certificate.pem', '', false],
  ['', 'certificate.key', false],
  ['', '', true],
  ['certificate.pem', '', true],
  ['', 'certificate.key', true],
])('requires both local HTTPS files before starting the server', (certificate, key, isPreview) => {
  vi.stubEnv('VITEST', '')
  vi.stubEnv('LOCAL_HTTPS_CERT_PATH', certificate)
  vi.stubEnv('LOCAL_HTTPS_KEY_PATH', key)

  expect(() => config({ command: 'serve', mode: 'development', isSsrBuild: false, isPreview }))
    .toThrow('Local HTTPS requires LOCAL_HTTPS_CERT_PATH and LOCAL_HTTPS_KEY_PATH')
})

it('configures HTTPS and the same strict port for development and preview', () => {
  const file = fileURLToPath(import.meta.url)
  vi.stubEnv('VITEST', '')
  vi.stubEnv('LOCAL_HTTPS_CERT_PATH', file)
  vi.stubEnv('LOCAL_HTTPS_KEY_PATH', file)

  const result = config({ command: 'serve', mode: 'development', isSsrBuild: false, isPreview: false })
  expect(result.server).toMatchObject({
    port: 5174,
    strictPort: true,
    https: { cert: expect.any(Buffer), key: expect.any(Buffer) },
  })
  expect(result.preview).toMatchObject({ port: 5174, strictPort: true })
})

it('allows the test runner to start without development certificates', () => {
  vi.stubEnv('VITEST', 'true')
  vi.stubEnv('LOCAL_HTTPS_CERT_PATH', '')
  vi.stubEnv('LOCAL_HTTPS_KEY_PATH', '')

  const result = config({ command: 'serve', mode: 'test', isSsrBuild: false, isPreview: false })
  expect(result.server?.https).toBeUndefined()
})

it('routes Billing separately to the verified local HTTPS API', () => {
  vi.stubEnv('BILLING_API_URL', '')
  vi.stubEnv('IDENTITY_API_URL', '')
  const result = config({ command: 'serve', mode: 'test', isSsrBuild: false, isPreview: false })
  const billing = result.server.proxy['^/billing-api/v1(?:/|$)']
  expect(billing.target).toBe('https://localhost:7228')
  expect(billing.rewrite('/billing-api/v1/billing-accounts/example?startingAfter=cursor'))
    .toBe('/v1/billing-accounts/example?startingAfter=cursor')
  expect(result.server.proxy['/v1'].target).toBe('https://localhost:7225')
})

it('uses orchestrated API endpoints when provided', () => {
  vi.stubEnv('IDENTITY_API_URL', 'https://localhost:12345')
  vi.stubEnv('BILLING_API_URL', 'https://localhost:23456')
  const result = config({ command: 'serve', mode: 'test', isSsrBuild: false, isPreview: false })
  expect(result.server.proxy['/v1'].target).toBe('https://localhost:12345')
  expect(result.server.proxy['^/billing-api/v1(?:/|$)'].target).toBe('https://localhost:23456')
})

it('uses an explicitly configured CA for both API proxies', () => {
  const file = fileURLToPath(import.meta.url)
  vi.stubEnv('LOCAL_API_CA_PATH', file)
  const result = config({ command: 'serve', mode: 'test', isSsrBuild: false, isPreview: false })
  expect(result.server.proxy['/v1'].ca).toBe(readFileSync(file, 'utf8'))
  expect(result.server.proxy['^/billing-api/v1(?:/|$)'].ca).toBe(readFileSync(file, 'utf8'))
})

it('allows the configured local hostname for the hot-reload connection', () => {
  vi.stubEnv('LOCAL_HTTPS_HOST', 'identity-dev.example.com')
  const result = config({ command: 'serve', mode: 'test', isSsrBuild: false, isPreview: false })
  expect(result.server).toMatchObject({
    allowedHosts: ['identity-dev.example.com'],
    hmr: { host: 'identity-dev.example.com' },
  })
})

it.each(['.example.com', '*.example.com', 'example.com:5174', 'https://example.com'])(
  'rejects a broad or invalid local hostname: %s', (hostname) => {
    vi.stubEnv('LOCAL_HTTPS_HOST', hostname)
    expect(() => config({ command: 'serve', mode: 'test', isSsrBuild: false, isPreview: false }))
      .toThrow('LOCAL_HTTPS_HOST must be an exact DNS hostname.')
  },
)
