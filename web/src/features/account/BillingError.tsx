import { Button, Stack } from '@mui/material'
import { ApiError, isSessionError } from '../../shared/api'
import { ErrorAlert } from '../../shared/ErrorAlert'

export function BillingError({ error, retry }: { error: unknown; retry: () => void }) {
  const signInRequired = isSessionError(error) || (error instanceof ApiError && error.problemType === 'urn:billing:errors:mfa-required')
  return <Stack spacing={1}>
    <ErrorAlert error={error} onRetry={retry} />
    {!signInRequired && !(error instanceof ApiError && error.status === 429) && <Button onClick={retry}>Try again</Button>}
  </Stack>
}
