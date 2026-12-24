import { readFileSync } from 'node:fs'
import react from '@vitejs/plugin-react'
import { defineConfig, loadEnv } from 'vite'
import { validateBillingBuild } from './src/billingBuild.ts'

// https://vite.dev/config/
export default defineConfig(({ command, mode }) => {
  const env = loadEnv(mode, process.cwd(), 'VITE_')
  if (command === 'build') validateBillingBuild(env)
  if (command === 'build' && (!env.VITE_AUTH0_DOMAIN || !env.VITE_AUTH0_CLIENT_ID || !env.VITE_AUTH0_AUDIENCE)) {
    throw new Error('Set VITE_AUTH0_DOMAIN, VITE_AUTH0_CLIENT_ID, and VITE_AUTH0_AUDIENCE before building.')
  }
  const certificate = process.env.LOCAL_HTTPS_CERT_PATH
  const key = process.env.LOCAL_HTTPS_KEY_PATH
  const apiCaPath = process.env.LOCAL_API_CA_PATH
  const apiCa = apiCaPath ? readFileSync(apiCaPath, 'utf8') : undefined
  const localHost = process.env.LOCAL_HTTPS_HOST
  const useHttps = command === 'serve' && !process.env.VITEST
  if (useHttps && (!certificate || !key)) {
    throw new Error('Local HTTPS requires LOCAL_HTTPS_CERT_PATH and LOCAL_HTTPS_KEY_PATH. See web/README.md.')
  }
  if (localHost && (localHost.length > 253 ||
    !/^(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$/i.test(localHost))) {
    throw new Error('LOCAL_HTTPS_HOST must be an exact DNS hostname.')
  }

  return {
    plugins: [react()],
    server: {
      port: 5174,
      strictPort: true,
      https: useHttps && certificate && key ? { cert: readFileSync(certificate), key: readFileSync(key) } : undefined,
      ...(localHost ? { allowedHosts: [localHost], hmr: { host: localHost } } : {}),
      proxy: {
        '^/billing-api/v1(?:/|$)': {
          target: process.env.BILLING_API_URL || 'https://localhost:7228',
          changeOrigin: true,
          ...(apiCa ? { ca: apiCa } : {}),
          rewrite: (path) => path.replace(/^\/billing-api\/v1/, '/v1'),
        },
        '/v1': {
          target: process.env.IDENTITY_API_URL || 'https://localhost:7225',
          changeOrigin: true,
          ...(apiCa ? { ca: apiCa } : {}),
        },
      },
    },
    preview: {
      port: 5174,
      strictPort: true,
    },
  }
})
