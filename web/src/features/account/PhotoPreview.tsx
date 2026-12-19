import { Alert, Avatar, Box, Button, Stack, Typography } from '@mui/material'
import AccountCircleOutlined from '@mui/icons-material/AccountCircleOutlined'
import EditOutlined from '@mui/icons-material/EditOutlined'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import { useRef, useState } from 'react'
import { type ApiRequest } from '../../shared/api'
import { avatarColor } from '../../shared/avatarColor'
import { userInitials } from '../../shared/avatarInitials'
import { ErrorAlert } from '../../shared/ErrorAlert'
import { usePrivateImage } from '../../shared/usePrivateImage'

const maxBytes = 5_000_000
const acceptedTypes = ['image/jpeg', 'image/png', 'image/webp']

export function PhotoPreview({ api, subject, name }: { api: ApiRequest; subject: string; name?: string | null }) {
  const image = usePrivateImage(api, subject)
  const queryClient = useQueryClient()
  const input = useRef<HTMLInputElement>(null)
  const [error, setError] = useState<string | null>(null)
  const change = useMutation({
    mutationFn: (file: File | null) => api('/me/photo', { method: file ? 'PUT' : 'DELETE', body: file ?? undefined }),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: ['profile-photo', subject] })
    },
  })

  const selectFile = (file: File | undefined) => {
    if (!file) return
    setError(null)
    change.reset()
    if (!acceptedTypes.includes(file.type)) {
      setError('Choose a JPG, PNG, or WebP image.')
      return
    }
    if (file.size > maxBytes) {
      setError('Choose an image no larger than 5 MB.')
      return
    }
    change.mutate(file)
  }

  return <Stack spacing={1.5}>
    <Stack direction="row" spacing={2} sx={{ alignItems: 'center', minWidth: 0 }}>
      <Box sx={{ position: 'relative', flexShrink: 0, pb: 2 }}>
        <Avatar src={image.url} alt={image.url ? 'Profile photo' : undefined}
          sx={{ width: { xs: 112, sm: 144 }, height: { xs: 112, sm: 144 },
            bgcolor: avatarColor(subject), color: '#fff', fontSize: { xs: 40, sm: 48 } }}>
          {userInitials(name) || <AccountCircleOutlined sx={{ fontSize: '1em' }} />}
        </Avatar>
        <Button variant="outlined" size="small" startIcon={<EditOutlined />} aria-label="Edit photo"
          disabled={!image.enabled || image.loading || change.isPending} onClick={() => input.current?.click()} sx={{
            position: 'absolute', left: 0, bottom: 0, minHeight: 36, bgcolor: 'background.paper', borderColor: 'divider',
            '&:hover': { bgcolor: 'background.default' },
          }}>Edit</Button>
      </Box>
      <Stack spacing={0.5} sx={{ minWidth: 0 }}>
        <Typography component="h2" variant="h6">Profile photo</Typography>
        <Box sx={{ color: 'text.secondary' }}>
          <Typography component="span" variant="caption" sx={{ display: 'block' }}>JPG, PNG or WebP · Up to 5 MB</Typography>
        </Box>
        {image.url && <Button color="error" size="small" sx={{ alignSelf: 'flex-start' }}
          disabled={change.isPending || image.loading}
          onClick={() => { setError(null); change.mutate(null) }}>Remove photo</Button>}
      </Stack>
      <input ref={input} type="file" accept={acceptedTypes.join(',')} hidden onChange={(event) => {
        selectFile(event.currentTarget.files?.[0])
        event.currentTarget.value = ''
      }} />
    </Stack>
    {image.processing
      ? <Typography role="status" variant="body2">Photo processing is taking longer than usual…</Typography>
      : change.isPending && <Typography role="status" variant="body2">Saving photo…</Typography>}
    {!image.enabled && !image.loading && !image.error && <Typography variant="body2">Photo uploads are not available.</Typography>}
    {image.error && <ErrorAlert error={image.error} onRetry={() => void image.refetch()} />}
    {change.error && <ErrorAlert error={change.error} />}
    {error && <Alert severity="error">{error}</Alert>}
  </Stack>
}
