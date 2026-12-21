import { Stack, Typography } from '@mui/material'
import { useQuery } from '@tanstack/react-query'
import { Navigate } from 'react-router-dom'
import { ApiError, isEmailNotVerified, type ApiRequest } from '../../shared/api'
import { ErrorAlert } from '../../shared/ErrorAlert'
import { TransitionLoading } from '../../shared/TransitionLoading'
import { getAccountProfile } from './accountProfile'
import { BillingSubscriptions } from './BillingSubscriptions'

export function Subscriptions({ api, billingApi, subject }: { api: ApiRequest; billingApi?: ApiRequest; subject: string }) {
  const profile = useQuery({
    queryKey: ['profile', subject],
    queryFn: () => getAccountProfile(api, false),
    retry: false,
  })

  if (profile.isLoading) return <TransitionLoading label="Getting things ready" />
  if (isEmailNotVerified(profile.error) || (profile.error instanceof ApiError &&
    (profile.error.problemType === 'urn:identity:errors:user-inaccessible' ||
      profile.error.problemType === 'urn:identity:errors:organization-attempt-pending'))) return <Navigate to="/" replace />
  if (profile.error) return <ErrorAlert error={profile.error} />

  return <Stack spacing={2} sx={{ alignItems: 'flex-start' }}>
    <Typography component="h1" variant="h4">Subscriptions</Typography>
    {billingApi
      ? <BillingSubscriptions api={api} billingApi={billingApi} subject={subject} />
      : <Typography color="text.secondary">Subscription management is coming soon. Your subscriptions will appear here when available.</Typography>}
  </Stack>
}
