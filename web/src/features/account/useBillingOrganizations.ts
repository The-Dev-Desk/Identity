import { useQuery } from '@tanstack/react-query'
import { type ApiRequest, type Organization, type Page } from '../../shared/api'

export function useBillingOrganizations(api: ApiRequest, subject: string, cursor: string | null) {
  return useQuery({
    queryKey: ['billing-organizations', subject, cursor],
    queryFn: async ({ signal }) => {
      const params = new URLSearchParams({ pageSize: '25', sort: 'name' })
      if (cursor) params.set('cursor', cursor)
      const result = await api<Page<Organization>>(`/me/organizations?${params}`, { signal })
      if (!result || !Array.isArray(result.items) ||
        (result.nextCursor !== null && (typeof result.nextCursor !== 'string' || !result.nextCursor)) ||
        result.items.some((item) => !item || typeof item.id !== 'string' || !item.id ||
          typeof item.name !== 'string' || !item.name || typeof item.role !== 'string'))
        throw new Error('Invalid organization response.')
      return result
    },
    retry: false,
    gcTime: 0,
  })
}
