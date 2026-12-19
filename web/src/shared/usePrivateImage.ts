import { useQuery } from '@tanstack/react-query'
import { useEffect, useState } from 'react'
import { ApiError, type ApiRequest } from './api'

export function usePrivateImage(api: ApiRequest, subject: string | undefined, organizationId?: string) {
  const capability = useQuery({
    queryKey: ['images-capability', subject],
    queryFn: async () => (await api<{ images?: unknown }>('/capabilities')).images === true,
    enabled: Boolean(subject),
    staleTime: 60_000,
  })
  const key = organizationId ? ['organization-logo', subject, organizationId] : ['profile-photo', subject]
  const image = useQuery({
    queryKey: key,
    queryFn: async ({ signal }) => {
      try {
        return await api<Blob>(organizationId ? `/organizations/${organizationId}/logo` : '/me/photo',
          { tenantId: organizationId, responseType: 'blob', signal })
      } catch (error) {
        if (error instanceof ApiError && error.status === 404) return null
        throw error
      }
    },
    enabled: Boolean(subject) && capability.data === true,
    retry: (count, error) => error instanceof ApiError && error.status === 503 && count < 6,
    retryDelay: 5000,
    staleTime: 60_000,
  })
  const [resource, setResource] = useState<{ blob: Blob; url: string } | null>(null)
  useEffect(() => {
    if (!image.data) return
    const url = URL.createObjectURL(image.data)
    // The effect owns this browser resource and publishes it only after creation.
    // oxlint-disable-next-line react/set-state-in-effect
    setResource({ blob: image.data, url })
    return () => URL.revokeObjectURL(url)
  }, [image.data])
  return {
    enabled: capability.data === true,
    url: !image.isFetching && !image.error && image.data && resource?.blob === image.data ? resource.url : undefined,
    error: capability.error || image.error,
    loading: capability.isLoading || (capability.data === true && image.isFetching),
    processing: image.isFetching && image.failureReason instanceof ApiError && image.failureReason.status === 503,
    refetch: capability.error ? capability.refetch : image.refetch,
    key,
  }
}
