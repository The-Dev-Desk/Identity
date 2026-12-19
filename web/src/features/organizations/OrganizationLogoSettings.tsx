import { Alert, Box, Button, Stack, Typography } from '@mui/material'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import { useRef, useState } from 'react'
import { ApiError, type ApiRequest } from '../../shared/api'
import { ErrorAlert } from '../../shared/ErrorAlert'
import { usePrivateImage } from '../../shared/usePrivateImage'

export function OrganizationLogoSettings({ api, subject, organizationId, version }: {
  api: ApiRequest; subject: string; organizationId: string; version: number
}) {
  const image = usePrivateImage(api, subject, organizationId)
  const queryClient = useQueryClient()
  const input = useRef<HTMLInputElement>(null)
  const [error, setError] = useState<string | null>(null)
  const change = useMutation({
    mutationFn: (file: File | null) => api(`/organizations/${organizationId}/logo`, {
      method: file ? 'PUT' : 'DELETE', body: file ?? undefined, tenantId: organizationId, expectedVersion: version,
    }),
    onSuccess: async () => {
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: ['organization-logo', subject, organizationId] }),
        queryClient.invalidateQueries({ queryKey: ['organization-detail', subject, organizationId] }),
        queryClient.invalidateQueries({ queryKey: ['audit', subject, organizationId] }),
      ])
    },
    onError: (reason) => {
      if (reason instanceof ApiError && reason.status === 412)
        void queryClient.invalidateQueries({ queryKey: ['organization-detail', subject, organizationId] })
    },
  })
  if (!image.enabled && !image.loading && !image.error) return null

  const select = (file: File | undefined) => {
    if (!file) return
    change.reset()
    setError(null)
    if (!['image/jpeg', 'image/png', 'image/webp'].includes(file.type)) {
      setError('Choose a JPG, PNG, or WebP image.')
    } else if (file.size > 5_000_000) {
      setError('Choose an image no larger than 5 MB.')
    } else {
      change.mutate(file)
    }
  }
  return <Stack component="section" aria-labelledby="logo-heading" spacing={1} sx={{ alignItems: 'flex-start', width: '100%' }}>
    <Typography id="logo-heading" component="h3" variant="h6">Organization logo</Typography>
    <Typography variant="body2" color="text.secondary">
      Shown in the header within this organization. A horizontal logo with minimal padding works best.
      JPG, PNG or WebP, up to 5 MB.
    </Typography>
    {image.url && <Box sx={{ maxWidth: '100%', p: 1, border: 1, borderColor: 'divider', borderRadius: 1 }}>
      <Box component="img" src={image.url} alt="Organization logo"
        sx={{ display: 'block', width: 'auto', maxWidth: '100%', height: 72, objectFit: 'contain' }} />
    </Box>}
    <Stack direction="row" spacing={1}>
      <Button variant="outlined" disabled={!image.enabled || image.loading || change.isPending}
        onClick={() => input.current?.click()}>{image.url ? 'Change logo' : 'Upload logo'}</Button>
      {image.url && <Button color="error" disabled={image.loading || change.isPending}
        onClick={() => { setError(null); change.mutate(null) }}>Remove logo</Button>}
    </Stack>
    <input ref={input} type="file" accept="image/jpeg,image/png,image/webp" hidden onChange={(event) => {
      select(event.currentTarget.files?.[0])
      event.currentTarget.value = ''
    }} />
    {image.processing
      ? <Typography role="status" variant="body2">Logo processing is taking longer than usual…</Typography>
      : change.isPending && <Typography role="status" variant="body2">Saving logo…</Typography>}
    {error && <Alert severity="error">{error}</Alert>}
    {image.error && <ErrorAlert error={image.error} onRetry={() => void image.refetch()} />}
    {change.error && <ErrorAlert error={change.error} />}
  </Stack>
}
