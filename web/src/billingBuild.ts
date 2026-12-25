export function validateBillingBuild(env: Record<string, string | undefined>): void {
  const deployment = env.VITE_DEPLOYMENT_ENVIRONMENT || 'production'
  const enabled = env.VITE_BILLING_ENABLED || 'false'
  if (deployment !== 'development' && deployment !== 'production')
    throw new Error('VITE_DEPLOYMENT_ENVIRONMENT must be development or production.')
  if (enabled !== 'true' && enabled !== 'false')
    throw new Error('VITE_BILLING_ENABLED must be true or false.')
  if (enabled === 'true' && deployment !== 'development')
    throw new Error('Billing can be enabled only for an explicitly development build.')
}
