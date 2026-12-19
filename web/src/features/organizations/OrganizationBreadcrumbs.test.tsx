// @vitest-environment jsdom
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { Link, MemoryRouter, Route, Routes, useParams } from 'react-router-dom'
import { afterEach, expect, it, vi } from 'vitest'
import { type ApiRequest } from '../../shared/api'
import { OrganizationBreadcrumbs } from './OrganizationBreadcrumbs'

afterEach(() => { cleanup(); vi.unstubAllGlobals(); vi.clearAllMocks() })

it('uses the selected organization logo and releases it on organization changes', async () => {
  const create = vi.fn().mockReturnValueOnce('blob:first').mockReturnValueOnce('blob:second')
  const revoke = vi.fn()
  vi.stubGlobal('URL', class extends URL { static createObjectURL = create; static revokeObjectURL = revoke })
  const api = vi.fn(async (path: string) => {
    if (path === '/capabilities') return { images: true }
    if (path.startsWith('/me/organizations?')) return { items: [], nextCursor: null }
    if (path.startsWith('/me/organizations/')) return { id: path.endsWith('first') ? 'first' : 'second', name: 'Organization', role: 'Member' }
    if (path.endsWith('/logo')) return new Blob(['logo'], { type: 'image/png' })
    throw new Error(`Unexpected request: ${path}`)
  }) as ApiRequest
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  function Page() {
    const { organizationId = '' } = useParams()
    return <><OrganizationBreadcrumbs api={api} subject="user" organizationId={organizationId} /><Link to="/organizations/second">Next</Link></>
  }
  const { unmount } = render(<QueryClientProvider client={client}><MemoryRouter initialEntries={['/organizations/first']}>
    <Routes><Route path="/organizations/:organizationId" element={<Page />} /></Routes>
  </MemoryRouter></QueryClientProvider>)
  const breadcrumb = await screen.findByRole('navigation', { name: 'Organization breadcrumb' })
  await waitFor(() => expect(within(breadcrumb).getByRole('link', { name: /home/ }).querySelector('img')?.getAttribute('src')).toBe('blob:first'))
  const logo = within(breadcrumb).getByRole('link', { name: /home/ }).querySelector('img')!
  expect(getComputedStyle(logo).width).toBe('auto')
  expect(getComputedStyle(logo).height).toBe('36px')
  expect(getComputedStyle(logo).objectFit).toBe('contain')
  fireEvent.click(screen.getByRole('link', { name: 'Next' }))
  await waitFor(() => expect(within(screen.getByRole('navigation', { name: 'Organization breadcrumb' }))
    .getByRole('link', { name: /home/ }).querySelector('img')?.getAttribute('src')).toBe('blob:second'))
  expect(revoke).toHaveBeenCalledWith('blob:first')
  unmount()
  expect(revoke).toHaveBeenCalledWith('blob:second')
})
