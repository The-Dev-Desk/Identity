import { describe, expect, it } from 'vitest'
import { validateBillingBuild } from './billingBuild'

describe('Billing build configuration', () => {
  it('defaults to disabled and permits explicit development opt-in', () => {
    expect(() => validateBillingBuild({})).not.toThrow()
    expect(() => validateBillingBuild({
      VITE_DEPLOYMENT_ENVIRONMENT: 'development',
      VITE_BILLING_ENABLED: 'true',
    })).not.toThrow()
  })

  it.each([
    { VITE_BILLING_ENABLED: 'true' },
    { VITE_DEPLOYMENT_ENVIRONMENT: 'production', VITE_BILLING_ENABLED: 'true' },
    { VITE_DEPLOYMENT_ENVIRONMENT: 'staging', VITE_BILLING_ENABLED: 'true' },
    { VITE_DEPLOYMENT_ENVIRONMENT: 'development', VITE_BILLING_ENABLED: 'yes' },
  ])('rejects unsafe configuration %#', (env) => {
    expect(() => validateBillingBuild(env)).toThrow()
  })
})
