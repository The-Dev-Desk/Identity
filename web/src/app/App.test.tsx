// @vitest-environment jsdom
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import axe from 'axe-core'
import { StrictMode } from 'react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { App } from './App'

const auth = vi.hoisted(() => ({
  loginWithRedirect: vi.fn(),
  getAccessTokenSilently: vi.fn(),
  logout: vi.fn(),
  isLoading: false,
  isAuthenticated: false,
  error: undefined as Error | undefined,
  user: undefined as { sub: string; email: string; email_verified?: boolean } | undefined,
}))
vi.mock('../brand', async (importOriginal) => {
  const actual = await importOriginal<typeof import('../brand')>()
  return { brand: { ...actual.brand, name: 'Example Company', markUrl: '/brand/example.svg' } }
})
vi.mock('@auth0/auth0-react', () => ({
  useAuth0: () => auth,
}))

beforeEach(() => {
  vi.stubEnv('VITE_MANAGED_VERIFICATION_ENABLED', 'false')
  vi.stubEnv('VITE_BILLING_ENABLED', 'false')
  vi.stubEnv('VITE_DEPLOYMENT_ENVIRONMENT', 'production')
  auth.isAuthenticated = false
  auth.isLoading = false
  auth.error = undefined
  auth.user = undefined
  auth.loginWithRedirect.mockReset().mockResolvedValue(undefined)
  auth.getAccessTokenSilently.mockReset()
  auth.logout.mockReset().mockResolvedValue(undefined)
  sessionStorage.clear()
  localStorage.clear()
  vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) =>
    String(input) === '/v1/invitations/prepare'
      ? new Response(JSON.stringify({ email: 'member@example.test', accountStatus: 'unknown', organizationName: 'Example' }), { status: 200 })
      : new Response(null, { status: 404 }))
})
afterEach(() => { cleanup(); vi.restoreAllMocks(); vi.unstubAllEnvs() })

it('navigates organization breadcrumbs and follows the selected section', async () => {
  auth.isAuthenticated = true
  auth.user = { sub: 'test-subject', email: 'member@example.test', email_verified: true }
  auth.getAccessTokenSilently.mockResolvedValue('access-token')
  const organization = { id: 'org', name: 'Example organization', role: 'Owner', membershipId: 'membership' }
  vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) => {
    const path = String(input)
    if (path === '/v1/me/organizations/org') return Response.json(organization)
    if (path === '/v1/organizations/org') return Response.json({ ...organization, version: 1 })
    if (path === '/v1/me') return Response.json({ id: 'user', ownsOrganization: true })
    if (path.startsWith('/v1/me/organizations?')) return Response.json({
      items: [organization, { id: 'other', name: 'Other organization', role: 'Member', membershipId: 'other-membership' }], nextCursor: null,
    })
    if (path.startsWith('/v1/me/archived-organizations?') || path.startsWith('/v1/users?') || path.startsWith('/v1/invitations?') || path.startsWith('/v1/audit-records?'))
      return Response.json({ items: [], nextCursor: null })
    if (path === '/v1/roles') return Response.json([{ code: 'Owner', permissions: ['organization.write', 'invitation.read', 'audit.read'] }])
    if (path === '/v1/capabilities') return Response.json({ invitationsEnabled: true, displayName: false })
    throw new Error(`Unexpected request: ${path}`)
  })
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  render(<QueryClientProvider client={client}>
    <MemoryRouter initialEntries={['/organizations/org/manage?section=settings']}><App /></MemoryRouter>
  </QueryClientProvider>)

  const breadcrumb = await screen.findByRole('navigation', { name: 'Organization breadcrumb' })
  const navigationAvatar = screen.getByRole('group', { name: 'Current organization: Example organization' }).querySelector('.MuiAvatar-root')!
  expect(navigationAvatar.textContent).toBe('EO')
  expect(navigationAvatar.classList.contains('MuiAvatar-rounded')).toBe(true)
  expect((await within(breadcrumb).findByText('General')).getAttribute('aria-current')).toBe('page')
  expect(await within(breadcrumb).findByRole('button', { name: 'Switch organization, current: Example organization' })).toBeTruthy()
  fireEvent.click(await screen.findByRole('link', { name: 'Activity' }))
  expect((await within(breadcrumb).findByText('Activity')).getAttribute('aria-current')).toBe('page')
  act(() => client.setQueryData(['organizations', 'test-subject', 'selected', 'org'], { ...organization, name: 'Renamed organization' }))
  expect(await within(breadcrumb).findByRole('button', { name: 'Switch organization, current: Renamed organization' })).toBeTruthy()
  act(() => client.setQueryData(['organizations', 'test-subject', 'selected', 'org'], organization))
  const switcherButton = await within(breadcrumb).findByRole('button', { name: 'Switch organization, current: Example organization' })
  switcherButton.focus()
  fireEvent.click(switcherButton)
  const switcher = await screen.findByRole('dialog', { name: 'Switch organization' })
  const switcherAvatar = (await within(switcher).findByRole('link', { name: /Example organization/ })).querySelector('.MuiAvatar-root')!
  expect(switcherAvatar.textContent).toBe('EO')
  expect(switcherAvatar.classList.contains('MuiAvatar-rounded')).toBe(true)
  expect(getComputedStyle(switcherAvatar).backgroundColor).toBe(getComputedStyle(navigationAvatar).backgroundColor)
  expect(document.activeElement).toBe(within(switcher).getByRole('textbox', { name: 'Search organizations' }))
  expect((await within(switcher).findByRole('link', { name: /Example organization/ })).getAttribute('aria-current')).toBe('true')
  expect((await axe.run(switcher, { rules: { 'color-contrast': { enabled: false } } })).violations).toEqual([])
  fireEvent.keyDown(document.activeElement!, { key: 'Escape' })
  await waitFor(() => expect(screen.queryByRole('dialog', { name: 'Switch organization' })).toBeNull())
  expect(document.activeElement).toBe(within(breadcrumb).getByRole('button', { name: 'Switch organization, current: Example organization' }))
  fireEvent.click(within(breadcrumb).getByRole('button', { name: 'Switch organization, current: Example organization' }))
  const reopened = await screen.findByRole('dialog', { name: 'Switch organization' })
  fireEvent.click(within(reopened).getByRole('link', { name: /Example organization/ }))
  expect(await screen.findByRole('heading', { name: 'Welcome to Example organization' })).toBeTruthy()
  fireEvent.click(within(breadcrumb).getByRole('link', { name: 'Example Company home' }))
  expect(await screen.findByRole('heading', { name: 'Organizations' })).toBeTruthy()
  expect(screen.queryByRole('navigation', { name: 'Organization breadcrumb' })).toBeNull()
  expect(await screen.findByText('Example organization')).toBeTruthy()
}, 15000)

it('links directly to the organization home when it is the only organization', async () => {
  auth.isAuthenticated = true
  auth.user = { sub: 'test-subject', email: 'member@example.test', email_verified: true }
  auth.getAccessTokenSilently.mockResolvedValue('access-token')
  const organization = { id: 'org', name: 'Example', role: 'Member', membershipId: 'membership' }
  vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) => {
    const path = String(input)
    if (path === '/v1/me/organizations/org') return Response.json(organization)
    if (path === '/v1/roles') return Response.json([{ code: 'Member', permissions: [] }])
    if (path.startsWith('/v1/users?')) return Response.json({ items: [], nextCursor: null })
    if (path.startsWith('/v1/me/organizations?')) return Response.json({ items: [organization], nextCursor: null })
    if (path === '/v1/capabilities') return Response.json({ displayName: false })
    throw new Error(`Unexpected request: ${path}`)
  })
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  render(<QueryClientProvider client={client}>
    <MemoryRouter initialEntries={['/organizations/org/manage']}><App /></MemoryRouter>
  </QueryClientProvider>)
  const breadcrumb = await screen.findByRole('navigation', { name: 'Organization breadcrumb' })
  await waitFor(() => expect(client.getQueryState(['organizations', 'test-subject', 'list', '', null])?.status).toBe('success'))
  const link = within(breadcrumb).getByRole('link', { name: 'Example' })
  expect(screen.queryByRole('button', { name: 'Switch organization, current: Example' })).toBeNull()
  expect(link.getAttribute('href')).toBe('/organizations/org')
  fireEvent.click(link)
  expect(await screen.findByRole('heading', { name: 'Welcome to Example' })).toBeTruthy()
  expect(within(breadcrumb).getByRole('link', { name: 'Example' }).getAttribute('aria-current')).toBe('page')
})

it('retries, pages and searches the organization switcher before opening another organization', async () => {
  auth.isAuthenticated = true
  auth.user = { sub: 'test-subject', email: 'member@example.test', email_verified: true }
  auth.getAccessTokenSilently.mockResolvedValue('access-token')
  let listRequests = 0
  const other = { id: 'other', name: 'Other organization', role: 'Member', membershipId: 'other-membership' }
  let listUnavailable = true
  vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) => {
    const path = String(input)
    if (path === '/v1/me/organizations/org') return Response.json({ id: 'org', name: 'Example', role: 'Member' })
    if (path === '/v1/me/organizations/other') return Response.json(other)
    if (path === '/v1/capabilities') return Response.json({ displayName: false })
    if (path.startsWith('/v1/me/organizations?')) {
      listRequests++
      if (listUnavailable) return new Response(null, { status: 500 })
      if (path.includes('search=Other') || path.includes('cursor=next')) return Response.json({ items: [other], nextCursor: null })
      return Response.json({ items: [{ id: 'org', name: 'Example', role: 'Member' }], nextCursor: 'next' })
    }
    throw new Error(`Unexpected request: ${path}`)
  })
  render(<QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
    <MemoryRouter initialEntries={['/organizations/org']}><App /></MemoryRouter>
  </QueryClientProvider>)
  fireEvent.click(await screen.findByRole('button', { name: 'Switch organization, current: Example' }))
  const switcher = await screen.findByRole('dialog', { name: 'Switch organization' })
  expect(await within(switcher).findByRole('alert')).toBeTruthy()
  listUnavailable = false
  fireEvent.click(within(switcher).getByRole('button', { name: 'Retry' }))
  expect(await within(switcher).findByRole('link', { name: /Example/ })).toBeTruthy()
  fireEvent.click(within(switcher).getByRole('button', { name: 'Next' }))
  expect(await within(switcher).findByRole('link', { name: /Other organization/ })).toBeTruthy()
  fireEvent.change(within(switcher).getByRole('textbox', { name: 'Search organizations' }), { target: { value: 'Other' } })
  expect(within(switcher).getByRole('status').textContent).toBe('Loading organizations')
  const beforeSearch = listRequests
  await waitFor(() => expect(listRequests).toBeGreaterThan(beforeSearch))
  await waitFor(() => expect(within(switcher).getByRole('status').textContent).toBe(''))
  expect(within(switcher).queryByRole('button', { name: 'Previous' })).toBeNull()
  fireEvent.click(await within(switcher).findByRole('link', { name: /Other organization/ }))
  expect(await screen.findByRole('heading', { name: 'Welcome to Other organization' })).toBeTruthy()
  expect(screen.queryByRole('dialog', { name: 'Switch organization' })).toBeNull()
})

it('returns members to organization home for unavailable management sections', async () => {
  auth.isAuthenticated = true
  auth.user = { sub: 'test-subject', email: 'member@example.test', email_verified: true }
  auth.getAccessTokenSilently.mockResolvedValue('access-token')
  vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) => {
    const path = String(input)
    if (path === '/v1/me/organizations/org') return Response.json({ id: 'org', name: 'Example', role: 'Member' })
    if (path === '/v1/roles') return Response.json([{ code: 'Member', permissions: ['organization.read'] }])
    if (path === '/v1/organizations/org/member-count') return Response.json({ memberCount: 1 })
    if (path === '/v1/capabilities') return Response.json({ displayName: false })
    throw new Error(`Unexpected request: ${path}`)
  })
  render(<QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
    <MemoryRouter initialEntries={['/organizations/org/manage?section=settings']}><App /></MemoryRouter>
  </QueryClientProvider>)
  expect(await screen.findByRole('heading', { name: 'Welcome to Example' })).toBeTruthy()
  expect(within(screen.getByRole('navigation', { name: 'Organization navigation' })).queryByRole('link', { name: 'Members' })).toBeNull()
})

it('keeps organization SSO available as a secondary sign-in link', () => {
  render(<QueryClientProvider client={new QueryClient()}><MemoryRouter><App /></MemoryRouter></QueryClientProvider>)

  fireEvent.click(screen.getByRole('link', { name: 'single sign-on (SSO)' }))
  expect(screen.getByRole('heading', { name: 'Sign in with SSO' })).toBeTruthy()
  expect(screen.getByRole('textbox', { name: /Organization ID/ })).toBeTruthy()
})

it('explains an unauthorized sign-in and retries the invitation flow', async () => {
  auth.error = Object.assign(new Error('User did not authorize the request'), {
    error: 'access_denied', appState: { returnTo: '/invitations/accept' },
  })
  sessionStorage.setItem('identity.invitation', 'secret')
  render(<QueryClientProvider client={new QueryClient()}><MemoryRouter><App /></MemoryRouter></QueryClientProvider>)

  expect(screen.getByRole('heading', { name: 'Sign-in not completed' })).toBeTruthy()
  expect(screen.getByText('The request was not authorized. You can try signing in again.')).toBeTruthy()
  expect(screen.queryByText('User did not authorize the request')).toBeNull()
  fireEvent.click(screen.getByRole('button', { name: 'Sign in again' }))
  await waitFor(() => expect(auth.loginWithRedirect).toHaveBeenCalledExactlyOnceWith({
    appState: { returnTo: '/invitations/accept' },
  }))
  expect(sessionStorage.getItem('identity.invitation')).toBe('secret')
})

it('shows other sign-in errors and reports a failed retry', async () => {
  auth.error = new Error('Identity provider unavailable')
  auth.loginWithRedirect.mockRejectedValue(new Error('Redirect failed'))
  render(<QueryClientProvider client={new QueryClient()}><MemoryRouter><App /></MemoryRouter></QueryClientProvider>)

  expect(screen.getByText('Identity provider unavailable')).toBeTruthy()
  fireEvent.click(screen.getByRole('button', { name: 'Sign in again' }))
  expect(await screen.findByText('Unable to start sign-in. Please try again.')).toBeTruthy()
  expect(auth.loginWithRedirect).toHaveBeenCalledExactlyOnceWith({ appState: { returnTo: '/' } })
  expect(screen.getByRole<HTMLButtonElement>('button', { name: 'Sign in again' }).disabled).toBe(false)
})

it('allows an existing provider session to continue with the verified email and invitation after a handoff', async () => {
  sessionStorage.setItem('identity.verification-result', JSON.stringify({
    subject: 'verified-subject', email: 'verified@example.test', invitation: 'invitation-secret',
  }))
  sessionStorage.setItem('identity.invitation', 'invitation-secret')
  render(<QueryClientProvider client={new QueryClient()}><MemoryRouter initialEntries={['/invitations/accept?verification=complete']}>
    <App />
  </MemoryRouter></QueryClientProvider>)
  await waitFor(() => expect(auth.loginWithRedirect).toHaveBeenCalledExactlyOnceWith({
    appState: { returnTo: '/invitations/accept?verification=complete' },
    authorizationParams: { login_hint: 'verified@example.test' },
  }))
  expect(auth.logout).not.toHaveBeenCalled()
})

it('switches a different signed-in account and notifies other app windows', async () => {
  auth.isAuthenticated = true
  auth.user = { sub: 'other-subject', email: 'other@example.test' }
  sessionStorage.setItem('identity.verification-result', JSON.stringify({
    subject: 'verified-subject', email: 'verified@example.test', invitation: null,
  }))
  render(<QueryClientProvider client={new QueryClient()}><MemoryRouter initialEntries={['/?verification=complete']}>
    <App />
  </MemoryRouter></QueryClientProvider>)
  await waitFor(() => expect(auth.logout).toHaveBeenCalledExactlyOnceWith({
    logoutParams: { returnTo: window.location.origin },
  }))
  expect(localStorage.getItem('identity.session-switch')).toBeTruthy()
  expect(sessionStorage.getItem('identity.verification-result')).toBeTruthy()
})

it('continues without signing out when the verified account is already signed in', async () => {
  auth.isAuthenticated = true
  auth.user = { sub: 'verified-subject', email: 'verified@example.test', email_verified: true }
  auth.getAccessTokenSilently.mockResolvedValue('access-token')
  sessionStorage.setItem('identity.verification-result', JSON.stringify({
    subject: 'verified-subject', email: 'verified@example.test', invitation: null,
  }))
  render(<QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
    <MemoryRouter initialEntries={['/?verification=complete']}><App /></MemoryRouter>
  </QueryClientProvider>)
  await waitFor(() => expect(sessionStorage.getItem('identity.verification-result')).toBeNull())
  expect(auth.logout).not.toHaveBeenCalled()
  expect(auth.loginWithRedirect).not.toHaveBeenCalled()
})

it('offers signup recovery on the verification waiting page without a continue or sign-out button', async () => {
  auth.isAuthenticated = true
  auth.user = { sub: 'test-subject', email: 'member@example.test', email_verified: false }
  auth.getAccessTokenSilently.mockResolvedValue('access-token')
  const fetchMock = vi.spyOn(globalThis, 'fetch').mockResolvedValue(new Response(
    JSON.stringify({ type: 'urn:identity:errors:user-inaccessible' }),
    { status: 404, headers: { 'Content-Type': 'application/problem+json' } },
  ))
  try {
    render(
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter initialEntries={['/']}><App /></MemoryRouter>
      </QueryClientProvider>,
    )

    expect(await screen.findByRole('heading', { name: 'Verify your email' })).toBeTruthy()
    await waitFor(() => expect(screen.queryByRole('button', { name: /Account menu/ })).toBeNull())
    expect(screen.queryByRole('link', { name: 'Continue' })).toBeNull()
    expect(screen.queryByRole('button', { name: 'Resend verification email' })).toBeNull()
    expect(screen.getByText(/contact support for help verifying your email/i)).toBeTruthy()
    fireEvent.click(screen.getByRole('button', { name: 'Sign up with a different email' }))
    await waitFor(() => expect(auth.logout).toHaveBeenCalledWith({
      logoutParams: { returnTo: `${window.location.origin}?signup=restart` },
    }))
    expect(auth.loginWithRedirect).not.toHaveBeenCalled()
  } finally {
    fetchMock.mockRestore()
  }
})

it('shows a branded transition before determining whether email verification is needed', async () => {
  auth.isAuthenticated = true
  auth.user = { sub: 'test-subject', email: 'member@example.test', email_verified: false }
  auth.getAccessTokenSilently.mockResolvedValue('access-token')
  let finish: ((response: Response) => void) | undefined
  const fetchMock = vi.spyOn(globalThis, 'fetch').mockImplementation(() => new Promise((resolve) => { finish = resolve }))
  try {
    render(<QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
      <MemoryRouter initialEntries={['/']}><App /></MemoryRouter>
    </QueryClientProvider>)
    expect(await screen.findByText('Getting things ready…')).toBeTruthy()
    expect(screen.getByRole('status').textContent).toContain('Getting things ready…')
    expect(screen.getByRole('main').querySelector('img')?.getAttribute('src')).toBe('/brand/example.svg')
    expect(screen.queryByRole('banner')).toBeNull()
    expect(screen.queryByRole('button', { name: /Account menu/ })).toBeNull()
    await waitFor(() => expect(finish).toBeDefined())
    await act(async () => finish?.(new Response(JSON.stringify({ type: 'urn:identity:errors:user-inaccessible' }), {
      status: 404, headers: { 'Content-Type': 'application/problem+json' },
    })))
    expect(await screen.findByRole('heading', { name: 'Verify your email' })).toBeTruthy()
    expect(screen.queryByRole('button', { name: /Account menu/ })).toBeNull()
  } finally {
    fetchMock.mockRestore()
  }
})

it('hides profile controls on an account registration error and allows returning to sign in', async () => {
  auth.isAuthenticated = true
  auth.user = { sub: 'test-subject', email: 'member@example.test', email_verified: true }
  auth.getAccessTokenSilently.mockResolvedValue('access-token')
  vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) =>
    String(input) === '/v1/me'
      ? new Response(JSON.stringify({ type: 'urn:identity:errors:user-inaccessible' }), {
        status: 404, headers: { 'Content-Type': 'application/problem+json' },
      })
      : new Response(JSON.stringify({ type: 'urn:identity:errors:email-already-registered' }), {
        status: 409, headers: { 'Content-Type': 'application/problem+json' },
      }))
  auth.logout.mockRejectedValueOnce(new Error('sign-out failed'))
  render(<QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
    <MemoryRouter><App /></MemoryRouter>
  </QueryClientProvider>)

  expect(await screen.findByRole('heading', { name: "We couldn't connect your account" })).toBeTruthy()
  expect(screen.getByText(/this email is already linked to an account/i)).toBeTruthy()
  expect(screen.queryByRole('button', { name: /Account menu/ })).toBeNull()
  expect(screen.queryByText('member@example.test')).toBeNull()
  expect(screen.queryByRole('button', { name: 'Sign out' })).toBeNull()
  fireEvent.click(screen.getByRole('button', { name: 'Return to sign in' }))
  expect(await screen.findByText('Unable to return to sign in. Please try again.')).toBeTruthy()
  fireEvent.click(await screen.findByRole('button', { name: 'Return to sign in' }))
  await waitFor(() => expect(auth.logout).toHaveBeenLastCalledWith({
    logoutParams: { returnTo: window.location.origin },
  }))
})

it('opens signup after returning from sign-out', async () => {
  render(
    <QueryClientProvider client={new QueryClient()}>
      <MemoryRouter initialEntries={['/?signup=restart']}><App /></MemoryRouter>
    </QueryClientProvider>,
  )

  await waitFor(() => expect(auth.loginWithRedirect).toHaveBeenCalledExactlyOnceWith({
    appState: { returnTo: '/' },
    authorizationParams: { screen_hint: 'signup' },
  }))
})

it('reports when restarting signup after sign-out fails', async () => {
  auth.loginWithRedirect.mockRejectedValue(new Error('redirect failed'))
  render(
    <QueryClientProvider client={new QueryClient()}>
      <MemoryRouter initialEntries={['/?signup=restart']}><App /></MemoryRouter>
    </QueryClientProvider>,
  )

  expect(await screen.findByText(/unable to start signup/i)).toBeTruthy()
  expect(screen.getByRole('button', { name: 'Create account' })).toBeTruthy()
})

it('explains which account to use and retains the invitation route for sign-in and signup', async () => {
  sessionStorage.setItem('identity.invitation', 'secret')
  vi.spyOn(globalThis, 'fetch').mockResolvedValue(new Response(
    JSON.stringify({ email: 'member@example.test', accountStatus: 'unknown', organizationName: 'Example' }), { status: 200 },
  ))
  auth.loginWithRedirect.mockRejectedValueOnce(new Error('redirect failed'))
  render(
    <QueryClientProvider client={new QueryClient()}>
      <MemoryRouter initialEntries={['/invitations/accept']}><App /></MemoryRouter>
    </QueryClientProvider>,
  )

  expect(screen.getByRole('link', { name: 'Example Company home' }).getAttribute('href')).toBe('/')
  expect(await screen.findByRole('heading', { name: 'You’ve been invited' })).toBeTruthy()
  expect(screen.getByText(/use the email address that received this invitation/i)).toBeTruthy()
  expect(screen.getByRole('link', { name: 'Example Company home' }).querySelector('img')?.getAttribute('src')).toBe('/brand/example.svg')
  expect(screen.queryByText('Your account')).toBeNull()
  expect(screen.queryByText('Identity')).toBeNull()
  fireEvent.click(screen.getByRole('button', { name: 'Sign in' }))
  expect(auth.loginWithRedirect).toHaveBeenCalledWith({
    appState: { returnTo: '/invitations/accept' },
    authorizationParams: { login_hint: 'member@example.test' },
  })
  await screen.findByRole('button', { name: 'Create account' })
  fireEvent.click(screen.getByRole('button', { name: 'Create account' }))
  expect(auth.loginWithRedirect).toHaveBeenCalledWith({
    appState: { returnTo: '/invitations/accept' },
    authorizationParams: { login_hint: 'member@example.test', screen_hint: 'signup' },
  })
  vi.restoreAllMocks()
})

it('uses a neutral branded screen while the authentication session initializes', () => {
    auth.isLoading = true
    render(<QueryClientProvider client={new QueryClient()}><MemoryRouter><App /></MemoryRouter></QueryClientProvider>)
    expect(screen.getByRole('status').textContent).toContain('Getting things ready…')
    expect(screen.queryByRole('banner')).toBeNull()
    expect(screen.queryByText(/signing you in/i)).toBeNull()
  })

  it.each([
    ['Sign in', 'Opening sign-in…'],
    ['Create account', 'Starting signup…'],
  ])('shows the correct transition when starting %s and recovers from failure', async (button, label) => {
    let fail: ((reason: Error) => void) | undefined
    auth.loginWithRedirect.mockImplementation(() => new Promise((_resolve, reject) => { fail = reject }))
    render(<QueryClientProvider client={new QueryClient()}><MemoryRouter initialEntries={[button === 'Create account' ? '/create-organization' : '/']}><App /></MemoryRouter></QueryClientProvider>)
    fireEvent.click(screen.getByRole('button', { name: button }))
    expect(screen.getByRole('status').textContent).toContain(label)
    expect(screen.queryByRole('banner')).toBeNull()
    await act(async () => fail?.(new Error('redirect failed')))
    expect(await screen.findByText('Unable to continue. Please try again.')).toBeTruthy()
    expect(screen.getByRole('button', { name: button })).toBeTruthy()
  })

  it('shows an invitation transition and restores the invitation if acceptance fails', async () => {
    auth.isAuthenticated = true
    auth.user = { sub: 'test-subject', email: 'member@example.test', email_verified: true }
    auth.getAccessTokenSilently.mockResolvedValue('access-token')
    sessionStorage.setItem('identity.invitation', 'secret')
    let finish: ((response: Response) => void) | undefined
    const fetchMock = vi.spyOn(globalThis, 'fetch').mockImplementation((input) =>
      String(input) === '/v1/invitations/prepare'
        ? Promise.resolve(new Response(JSON.stringify({ email: 'member@example.test', accountStatus: 'unknown', organizationName: 'Example' }), { status: 200 }))
        : new Promise((resolve) => { finish = resolve }))
    try {
      render(<QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter initialEntries={['/invitations/accept']}><App /></MemoryRouter>
      </QueryClientProvider>)
      fireEvent.click(await screen.findByRole('button', { name: 'Accept invitation' }))
      expect(await screen.findByText('Accepting your invitation…')).toBeTruthy()
      expect(screen.queryByRole('banner')).toBeNull()
      await waitFor(() => expect(finish).toBeDefined())
      await act(async () => finish?.(new Response('{}', { status: 404, headers: { 'Content-Type': 'application/problem+json' } })))
      expect(await screen.findByText(/this invitation could not be accepted/i)).toBeTruthy()
      expect(screen.getByRole('button', { name: 'Try again' })).toBeTruthy()
      expect(sessionStorage.getItem('identity.invitation')).toBe('secret')
    } finally {
      fetchMock.mockRestore()
    }
  })

it('shows a transition when switching invitation accounts and restores errors', async () => {
  auth.isAuthenticated = true
  auth.user = { sub: 'test-subject', email: 'member@example.test', email_verified: false }
  sessionStorage.setItem('identity.invitation', 'secret')
  let fail: ((reason: Error) => void) | undefined
  auth.logout.mockImplementation(() => new Promise((_resolve, reject) => { fail = reject }))
  render(<QueryClientProvider client={new QueryClient()}><MemoryRouter initialEntries={['/invitations/accept']}>
    <App />
  </MemoryRouter></QueryClientProvider>)
  fireEvent.click(await screen.findByRole('button', { name: 'Sign in with another account' }))
  expect(await screen.findByText('Switching accounts…')).toBeTruthy()
  await waitFor(() => expect(screen.queryByRole('banner')).toBeNull())
  await act(async () => fail?.(new Error('redirect failed')))
  expect(await screen.findByText('Unable to switch accounts. Please try again.')).toBeTruthy()
  expect(screen.getByRole('button', { name: 'Sign in with another account' })).toBeTruthy()
  expect(sessionStorage.getItem('identity.invitation')).toBe('secret')
})

it('keeps the normal welcome screen outside the invitation route', () => {
  render(
    <QueryClientProvider client={new QueryClient()}>
      <MemoryRouter initialEntries={['/']}><App /></MemoryRouter>
    </QueryClientProvider>,
  )

  expect(screen.getByRole('heading', { name: 'Welcome to Example Company' })).toBeTruthy()
  expect(screen.getByText(/sign in or create an account to get started/i)).toBeTruthy()
  expect(screen.getByRole('button', { name: 'Create account' })).toBeTruthy()
})

it('preserves an organization deep link through sign-in', async () => {
  render(<QueryClientProvider client={new QueryClient()}><MemoryRouter initialEntries={['/organizations/example/manage']}>
    <App />
  </MemoryRouter></QueryClientProvider>)
  fireEvent.click(screen.getByRole('button', { name: 'Sign in' }))
  await waitFor(() => expect(auth.loginWithRedirect).toHaveBeenCalledWith({
    appState: { returnTo: '/organizations/example/manage' },
  }))
})

it('preserves the selected organization settings section through sign-in', () => {
  render(<QueryClientProvider client={new QueryClient()}><MemoryRouter initialEntries={['/organizations/example/manage?section=settings']}>
    <App />
  </MemoryRouter></QueryClientProvider>)
  fireEvent.click(screen.getByRole('button', { name: 'Sign in' }))
  expect(auth.loginWithRedirect).toHaveBeenCalledWith({
    appState: { returnTo: '/organizations/example/manage?section=settings' },
  })
})

it('ends this tab session after an account switch and requires interactive sign-in', async () => {
  auth.isAuthenticated = true
  auth.user = { sub: 'test-subject', email: 'member@example.test', email_verified: true }
  render(<QueryClientProvider client={new QueryClient()}><MemoryRouter><App /></MemoryRouter></QueryClientProvider>)
  act(() => {
    localStorage.setItem('identity.session-switch', 'another-tab')
    window.dispatchEvent(new StorageEvent('storage', { key: 'identity.session-switch' }))
  })

  expect(screen.getByRole('heading', { name: "You've been signed out" })).toBeTruthy()
  expect(screen.getByText('A sign-in with another account was started. Sign in to continue.')).toBeTruthy()
  fireEvent.click(screen.getByRole('button', { name: 'Sign in' }))
  await waitFor(() => expect(auth.loginWithRedirect).toHaveBeenCalledWith({
    appState: { returnTo: '/' }, authorizationParams: { prompt: 'login' },
  }))
})

it('resumes the invitation after the account-switch logout returns to the app origin', async () => {
  sessionStorage.setItem('identity.invitation', 'secret')
  sessionStorage.setItem('identity.invitation-switch', '1')
  vi.spyOn(globalThis, 'fetch').mockResolvedValue(new Response(
    JSON.stringify({ email: 'member@example.test', accountStatus: 'unknown', organizationName: 'Example' }), { status: 200 },
  ))
  render(<QueryClientProvider client={new QueryClient()}><MemoryRouter><App /></MemoryRouter></QueryClientProvider>)
  expect(await screen.findByRole('heading', { name: 'You’ve been invited' })).toBeTruthy()
  expect(sessionStorage.getItem('identity.invitation')).toBe('secret')
  expect(sessionStorage.getItem('identity.invitation-switch')).toBeNull()
})

it('offers sign-in after verification when there is no session', async () => {
  render(
    <QueryClientProvider client={new QueryClient()}>
      <MemoryRouter initialEntries={['/?verification=complete']}><App /></MemoryRouter>
    </QueryClientProvider>,
  )

  expect(screen.getByRole('heading', { name: 'Continue to sign in' })).toBeTruthy()
  expect(screen.getByText(/open the invitation email again/i)).toBeTruthy()
  fireEvent.click(screen.getByRole('button', { name: 'Sign in' }))
  await waitFor(() => expect(auth.loginWithRedirect).toHaveBeenCalledWith({ appState: { returnTo: '/?verification=complete' } }))
})

it('returns to an existing invitation instead of organization setup after verification', async () => {
  auth.isAuthenticated = true
  auth.user = { sub: 'test-subject', email: 'member@example.test', email_verified: false }
  sessionStorage.setItem('identity.invitation', 'secret')
  render(
    <QueryClientProvider client={new QueryClient()}>
      <MemoryRouter initialEntries={['/?verification=complete']}><App /></MemoryRouter>
    </QueryClientProvider>,
  )

  expect(await screen.findByRole('heading', { name: 'Accept invitation' })).toBeTruthy()
  expect(screen.queryByRole('heading', { name: 'Set up your organization' })).toBeNull()
  expect(sessionStorage.getItem('identity.invitation')).toBe('secret')
})

it('opens the invited organization after acceptance', async () => {
  auth.isAuthenticated = true
  auth.user = { sub: 'test-subject', email: 'member@example.test', email_verified: false }
  auth.getAccessTokenSilently.mockResolvedValue('access-token')
  sessionStorage.setItem('identity.invitation', 'secret')
  const json = (body: object) => new Response(JSON.stringify(body), {
    status: 200, headers: { 'Content-Type': 'application/json' },
  })
  const fetchMock = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) => {
    const path = String(input)
    if (path === '/v1/invitations/prepare') return json({ email: 'member@example.test', accountStatus: 'unknown', organizationName: 'Invited organization' })
    if (path === '/v1/invitations/accept') return json({ organizationId: 'invited-org' })
    if (path === '/v1/me/organizations/invited-org') return json({ id: 'invited-org', name: 'Invited organization', role: 'User' })
    throw new Error(`Unexpected request: ${path}`)
  })
  try {
    render(<QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
      <MemoryRouter initialEntries={['/invitations/accept?verification=complete']}><App /></MemoryRouter>
    </QueryClientProvider>)
    fireEvent.click(await screen.findByRole('button', { name: 'Accept invitation' }))
    expect(await screen.findByRole('heading', { name: 'Welcome to Invited organization' })).toBeTruthy()
    expect(sessionStorage.getItem('identity.invitation')).toBeNull()
    expect(screen.queryByRole('heading', { name: 'Set up your organization' })).toBeNull()
  } finally {
    fetchMock.mockRestore()
  }
})

it('uses provider verification to register after a verification link with a stale email claim', async () => {
  auth.isAuthenticated = true
  auth.user = { sub: 'test-subject', email: 'member@example.test', email_verified: false }
  auth.getAccessTokenSilently.mockResolvedValue('access-token')
  let registered = false
  const fetchMock = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) => {
    const path = String(input)
    if (path === '/v1/me') return registered ? Response.json({ id: 'user', ownsOrganization: false }) :
      new Response(JSON.stringify({ type: 'urn:identity:errors:user-inaccessible' }),
        { status: 404, headers: { 'Content-Type': 'application/problem+json' } })
    if (path === '/v1/me/registration') {
      registered = true
      return Response.json({ id: 'user', ownsOrganization: false })
    }
    if (path.startsWith('/v1/me/organizations?') || path.startsWith('/v1/me/archived-organizations?'))
      return Response.json({ items: [], nextCursor: null })
    if (path === '/v1/capabilities') return Response.json({ accountDeletion: false, displayName: false })
    throw new Error(`Unexpected request: ${path}`)
  })
  try {
    render(
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter initialEntries={['/?verification=complete']}><App /></MemoryRouter>
      </QueryClientProvider>,
    )
    expect(await screen.findByRole('heading', { name: 'Organizations' })).toBeTruthy()
    expect(await screen.findByText(/Create your first organization, or open an invitation email/)).toBeTruthy()
    fireEvent.click(screen.getByRole('button', { name: /Account menu/ }))
    expect(within(screen.getByRole('menu', { name: /Account menu/ })).getAllByText('member@example.test')).toHaveLength(1)
    expect(screen.getByRole('menuitem', { name: 'Sign out' })).toBeTruthy()
    fireEvent.click(screen.getByRole('menuitem', { name: 'My profile' }))
    expect(await screen.findByRole('dialog', { name: 'My profile' })).toBeTruthy()
    fireEvent.click(screen.getByRole('button', { name: 'Close' }))
    fireEvent.click(screen.getByRole('link', { name: 'Subscriptions' }))
    expect(await screen.findByRole('heading', { name: 'Subscriptions' })).toBeTruthy()
    expect(screen.getByText(/Subscription management is coming soon/)).toBeTruthy()
    expect(screen.getByRole('link', { name: 'Subscriptions' }).getAttribute('aria-current')).toBe('page')
    fireEvent.click(screen.getByRole('link', { name: 'Organizations' }))
    expect(await screen.findByRole('heading', { name: 'Organizations' })).toBeTruthy()
    expect(auth.loginWithRedirect).not.toHaveBeenCalled()
  } finally {
    fetchMock.mockRestore()
  }
})

  it('redirects an account settings deep link to organizations', async () => {
    auth.isAuthenticated = true
    auth.user = { sub: 'test-subject', email: 'member@example.test', email_verified: true }
    auth.getAccessTokenSilently.mockResolvedValue('access-token')
    let registered = false
    const fetchMock = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init) => {
      const path = String(input)
      if (path === '/v1/me') return registered
        ? Response.json({ id: 'user', ownsOrganization: false })
        : new Response(JSON.stringify({ type: 'urn:identity:errors:user-inaccessible' }),
          { status: 404, headers: { 'Content-Type': 'application/problem+json' } })
      if (path === '/v1/me/registration' && init?.method === 'POST') {
        registered = true
        return Response.json({ id: 'user', ownsOrganization: false })
      }
      if (path.startsWith('/v1/me/organizations?') || path.startsWith('/v1/me/archived-organizations?'))
        return Response.json({ items: [], nextCursor: null })
      if (path === '/v1/capabilities') return Response.json({ accountDeletion: false, displayName: false })
      throw new Error(`Unexpected request: ${path}`)
    })
    render(<QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
      <MemoryRouter initialEntries={['/account']}><App /></MemoryRouter>
    </QueryClientProvider>)
    expect(await screen.findByRole('heading', { name: 'Organizations' })).toBeTruthy()
    expect(screen.queryByRole('heading', { name: 'Account settings' })).toBeNull()
    expect(fetchMock).toHaveBeenCalledWith('/v1/me/registration', expect.objectContaining({ method: 'POST' }))
    expect(screen.queryByText(/user not found/i)).toBeNull()
  })

  it('opens subscriptions directly without making subscription requests', async () => {
    auth.isAuthenticated = true
    auth.user = { sub: 'test-subject', email: 'member@example.test', email_verified: true }
    auth.getAccessTokenSilently.mockResolvedValue('access-token')
    const fetchMock = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) => {
      const path = String(input)
      if (path === '/v1/me') return Response.json({ id: 'user', ownsOrganization: false })
      if (path === '/v1/capabilities') return Response.json({ accountDeletion: false, displayName: false })
      throw new Error(`Unexpected request: ${path}`)
    })
    render(<QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
      <MemoryRouter initialEntries={['/subscriptions']}><App /></MemoryRouter>
    </QueryClientProvider>)
    expect(await screen.findByRole('heading', { name: 'Subscriptions' })).toBeTruthy()
    expect(screen.getByText(/Subscription management is coming soon/)).toBeTruthy()
    expect(screen.getByRole('link', { name: 'Subscriptions' }).getAttribute('aria-current')).toBe('page')
    expect(fetchMock.mock.calls.some(([input]) => String(input).includes('/subscriptions'))).toBe(false)
  })

  it.each([
    { label: 'local Vite', dev: true, deployment: 'production' },
    { label: 'Azure development build', dev: false, deployment: 'development' },
  ])('uses the opt-in $label Billing route for the selected organization', async ({ dev, deployment }) => {
    vi.stubEnv('DEV', dev)
    vi.stubEnv('VITE_DEPLOYMENT_ENVIRONMENT', deployment)
    vi.stubEnv('VITE_BILLING_ENABLED', 'true')
    auth.isAuthenticated = true
    auth.user = { sub: 'test-subject', email: 'member@example.test', email_verified: true }
    auth.getAccessTokenSilently.mockResolvedValue('access-token')
    const fetchMock = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) => {
      const path = String(input)
      if (path === '/v1/me') return Response.json({ id: 'user', ownsOrganization: true })
      if (path === '/v1/capabilities') return Response.json({ accountDeletion: false, displayName: false })
      if (path.startsWith('/v1/me/organizations?')) return Response.json({
        items: [{ id: 'org', name: 'Example organization', role: 'Owner', membershipId: 'membership' }], nextCursor: null,
      })
      if (path === '/billing-api/v1/billing-accounts/by-organization/org') return Response.json({ id: 'account' })
      if (path === '/billing-api/v1/billing-accounts/account/subscriptions') return Response.json({ subscriptions: [], nextCursor: null })
      throw new Error(`Unexpected request: ${path}`)
    })
    render(<QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
      <MemoryRouter initialEntries={['/subscriptions']}><App /></MemoryRouter>
    </QueryClientProvider>)
    fireEvent.click(await screen.findByRole('button', { name: 'Example organization' }))
    expect(await screen.findByText('No subscriptions on this page.')).toBeTruthy()
    const call = fetchMock.mock.calls.find(([input]) => String(input).includes('/billing-api/v1/billing-accounts/by-organization/'))
    const headers = call?.[1]?.headers
    expect(headers instanceof Headers ? headers.get('Authorization') : null).toBe('Bearer access-token')
  })

  it.each([
    { deployment: 'production', billing: 'true' },
    { deployment: '', billing: 'true' },
    { deployment: 'development', billing: 'false' },
  ])('keeps Billing disabled for deployment=$deployment and flag=$billing', async ({ deployment, billing }) => {
    vi.stubEnv('DEV', false)
    vi.stubEnv('VITE_DEPLOYMENT_ENVIRONMENT', deployment)
    vi.stubEnv('VITE_BILLING_ENABLED', billing)
    auth.isAuthenticated = true
    auth.user = { sub: 'test-subject', email: 'member@example.test', email_verified: true }
    auth.getAccessTokenSilently.mockResolvedValue('access-token')
    const fetchMock = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) => {
      if (String(input) === '/v1/me') return Response.json({ id: 'user', ownsOrganization: false })
      if (String(input) === '/v1/capabilities') return Response.json({ accountDeletion: false, displayName: false })
      throw new Error('Unexpected request')
    })
    render(<QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
      <MemoryRouter initialEntries={['/subscriptions']}><App /></MemoryRouter>
    </QueryClientProvider>)
    expect(await screen.findByText(/Subscription management is coming soon/)).toBeTruthy()
    expect(fetchMock.mock.calls.some(([input]) => String(input).startsWith('/billing-api/'))).toBe(false)
  })

  it('returns an unregistered subscription visitor to account setup', async () => {
    auth.isAuthenticated = true
    auth.user = { sub: 'test-subject', email: 'member@example.test', email_verified: false }
    auth.getAccessTokenSilently.mockResolvedValue('access-token')
    const fetchMock = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) => {
      if (String(input) === '/v1/me') return new Response(JSON.stringify({ type: 'urn:identity:errors:user-inaccessible' }),
        { status: 404, headers: { 'Content-Type': 'application/problem+json' } })
      throw new Error(`Unexpected request: ${String(input)}`)
    })
    render(<QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
      <MemoryRouter initialEntries={['/subscriptions']}><App /></MemoryRouter>
    </QueryClientProvider>)
    expect(await screen.findByRole('heading', { name: 'Verify your email' })).toBeTruthy()
    expect(screen.queryByRole('heading', { name: 'Subscriptions' })).toBeNull()
    expect(fetchMock).not.toHaveBeenCalledWith('/v1/me/registration', expect.anything())
  })

  it('keeps enabled account deletion in My profile', async () => {
    auth.isAuthenticated = true
    auth.user = { sub: 'test-subject', email: 'member@example.test', email_verified: true }
    auth.getAccessTokenSilently.mockResolvedValue('access-token')
    vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) => {
      const path = String(input)
      if (path === '/v1/me') return Response.json({ id: 'user', ownsOrganization: false })
      if (path.startsWith('/v1/me/organizations?') || path.startsWith('/v1/me/archived-organizations?'))
        return Response.json({ items: [], nextCursor: null })
      if (path === '/v1/capabilities') return Response.json({ accountDeletion: true, displayName: false })
      throw new Error(`Unexpected request: ${path}`)
    })
    render(<QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
      <MemoryRouter><App /></MemoryRouter>
    </QueryClientProvider>)
    fireEvent.click(await screen.findByRole('button', { name: /Account menu/ }))
    fireEvent.click(screen.getByRole('menuitem', { name: 'My profile' }))
    const profile = await screen.findByRole('dialog', { name: 'My profile' })
    fireEvent.click(await within(profile).findByRole('button', { name: 'Delete account' }))
    expect(await screen.findByRole('dialog', { name: 'Delete your account?' })).toBeTruthy()
  })

  it('keeps an unverified account on the verification screen until the provider confirms it', async () => {
    auth.isAuthenticated = true
    auth.user = { sub: 'test-subject', email: 'member@example.test', email_verified: false }
    auth.getAccessTokenSilently.mockResolvedValue('access-token')
    const fetchMock = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) => {
      const path = String(input)
      if (path === '/v1/me') return new Response(JSON.stringify({ type: 'urn:identity:errors:user-inaccessible' }),
          { status: 404, headers: { 'Content-Type': 'application/problem+json' } })
      if (path === '/v1/capabilities') return Response.json({ accountDeletion: false, displayName: false })
      throw new Error(`Unexpected request: ${path}`)
    })
    render(<QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
      <MemoryRouter initialEntries={['/account']}><App /></MemoryRouter>
    </QueryClientProvider>)
    expect(await screen.findByRole('heading', { name: 'Verify your email' })).toBeTruthy()
    expect(fetchMock).not.toHaveBeenCalledWith('/v1/me/display-name', expect.anything())
    expect(fetchMock).not.toHaveBeenCalledWith('/v1/me/registration', expect.anything())
  })

  it('directs a new account with pending organization setup to resume it', async () => {
    auth.isAuthenticated = true
    auth.user = { sub: 'test-subject', email: 'member@example.test', email_verified: true }
    auth.getAccessTokenSilently.mockResolvedValue('access-token')
    vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) => {
      const path = String(input)
      if (path === '/v1/me') return new Response(JSON.stringify({ type: 'urn:identity:errors:user-inaccessible' }),
        { status: 404, headers: { 'Content-Type': 'application/problem+json' } })
      if (path === '/v1/me/registration') return new Response(JSON.stringify({ type: 'urn:identity:errors:organization-attempt-pending' }),
        { status: 409, headers: { 'Content-Type': 'application/problem+json' } })
      throw new Error(`Unexpected request: ${path}`)
    })
    render(<QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
      <MemoryRouter initialEntries={['/account']}><App /></MemoryRouter>
    </QueryClientProvider>)
    expect(await screen.findByText(/unfinished organization setup/)).toBeTruthy()
    expect(screen.getByRole('link', { name: 'Continue setup' }).getAttribute('href')).toBe('/create-organization')
  })

  it('updates the account avatar immediately after saving a display name', async () => {
    auth.isAuthenticated = true
    auth.user = { sub: 'test-subject', email: 'member@example.test', email_verified: true }
    auth.getAccessTokenSilently.mockResolvedValue('access-token')
    vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init) => {
      const path = String(input)
      if (path === '/v1/me') return Response.json({ id: 'user', ownsOrganization: false })
      if (path.startsWith('/v1/me/organizations?') || path.startsWith('/v1/me/archived-organizations?')) return Response.json({ items: [], nextCursor: null })
      if (path === '/v1/capabilities') return Response.json({ accountDeletion: false, displayName: true })
      if (path === '/v1/me/display-name') return Response.json({ displayName: init?.method === 'PUT' ? 'New name' : 'Old name' })
      throw new Error(`Unexpected request: ${path}`)
    })
    render(<QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
      <MemoryRouter initialEntries={['/']}><App /></MemoryRouter>
    </QueryClientProvider>)
    await screen.findByText('Old name')
    const accountButton = screen.getByRole('button', { name: 'Old name ON, Account menu' })
    const avatar = accountButton.querySelector('.MuiAvatar-root')!
    const originalColor = getComputedStyle(avatar).backgroundColor
    fireEvent.click(screen.getByText('Old name'))
    const menu = screen.getByRole('menu', { name: /Account menu/ })
    expect(menu.querySelector('.MuiAvatar-root')?.textContent).toBe('ON')
    expect(getComputedStyle(menu.querySelector('.MuiAvatar-root')!).backgroundColor).toBe(originalColor)
    expect(within(menu).getByText('Old name')).toBeTruthy()
    expect(within(menu).getByText('member@example.test')).toBeTruthy()
    expect((await axe.run(menu, { rules: { 'color-contrast': { enabled: false } } })).violations).toEqual([])
    fireEvent.click(screen.getByRole('menuitem', { name: 'My profile' }))
    const field = await screen.findByRole('textbox', { name: 'Display name' })
    fireEvent.click(screen.getByRole('radio', { name: 'Dark' }))
    expect(localStorage.getItem('identity.appearance')).toBe('dark')
    expect((screen.getByRole('radio', { name: 'Dark' }) as HTMLInputElement).checked).toBe(true)
    await waitFor(() => expect(screen.getByRole('button', { name: /Account menu/, hidden: true }).querySelector('.MuiAvatar-root')?.textContent).toBe('ON'))
    fireEvent.change(field, { target: { value: 'New name' } })
    fireEvent.click(screen.getByRole('button', { name: 'Save display name' }))
    await waitFor(() => expect(screen.getByRole('button', { name: 'New name NN, Account menu', hidden: true }).querySelector('.MuiAvatar-root')?.textContent).toBe('NN'))
    expect(getComputedStyle(screen.getByRole('button', { name: /Account menu/, hidden: true }).querySelector('.MuiAvatar-root')!).backgroundColor).toBe(originalColor)
    fireEvent.click(within(screen.getByRole('dialog', { name: 'My profile' })).getByRole('button', { name: 'Close' }))
    await waitFor(() => expect(screen.getAllByText('New name')).toHaveLength(1))
    expect(screen.getByText('New name').closest('header')).toBeTruthy()
  })

  it('loads the display name for the avatar on an organization deep link', async () => {
    auth.isAuthenticated = true
    auth.user = { sub: 'test-subject', email: 'member@example.test', email_verified: true }
    auth.getAccessTokenSilently.mockResolvedValue('access-token')
    vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) => {
      const path = String(input)
      if (path === '/v1/capabilities') return Response.json({ displayName: true })
      if (path === '/v1/me/display-name') return Response.json({ displayName: 'Personal name' })
      if (path === '/v1/me/organizations/org') return Response.json({ id: 'org', name: 'Example', role: 'Member' })
      if (path.startsWith('/v1/me/organizations?')) return Response.json({ items: [], nextCursor: null })
      throw new Error(`Unexpected request: ${path}`)
    })
    render(<QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
      <MemoryRouter initialEntries={['/organizations/org']}><App /></MemoryRouter>
    </QueryClientProvider>)
    await waitFor(() => expect(screen.getByRole('button', { name: /Account menu/ }).querySelector('.MuiAvatar-root')?.textContent).toBe('PN'))
  })

  it('uses the email initial when the display name is empty', async () => {
    auth.isAuthenticated = true
    auth.user = { sub: 'test-subject', email: 'member@example.test', email_verified: true }
    auth.getAccessTokenSilently.mockResolvedValue('access-token')
    vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) => {
      const path = String(input)
      if (path === '/v1/me') return Response.json({ id: 'user', ownsOrganization: false })
      if (path.startsWith('/v1/me/organizations?') || path.startsWith('/v1/me/archived-organizations?')) return Response.json({ items: [], nextCursor: null })
      if (path === '/v1/capabilities') return Response.json({ displayName: true })
      if (path === '/v1/me/display-name') return Response.json({ displayName: null })
      throw new Error(`Unexpected request: ${path}`)
    })
    render(<QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
      <MemoryRouter initialEntries={['/']}><App /></MemoryRouter>
    </QueryClientProvider>)
    const account = await screen.findByRole('button', { name: /Account menu/ })
    await waitFor(() => expect(account.querySelector('.MuiAvatar-root')?.textContent).toBe('M'))
    fireEvent.click(account)
    const menu = screen.getByRole('menu', { name: /Account menu/ })
    expect(menu.querySelector('.MuiAvatar-root')?.textContent).toBe('M')
    fireEvent.click(within(menu).getByRole('menuitem', { name: 'My profile' }))
    const profile = await screen.findByRole('dialog', { name: 'My profile' })
    expect(profile.querySelector('.MuiAvatar-root')?.textContent).toBe('M')
  })
it('shows organization creation progress and offers recovery if creation fails', async () => {
  auth.isAuthenticated = true
  auth.user = { sub: 'test-subject', email: 'member@example.test', email_verified: true }
  auth.getAccessTokenSilently.mockResolvedValue('access-token')
  let finish: ((response: Response) => void) | undefined
  const fetchMock = vi.spyOn(globalThis, 'fetch').mockImplementation((input, init) => {
    if (String(input) === '/v1/me') return Promise.resolve(new Response(
      JSON.stringify({ type: 'urn:identity:errors:user-inaccessible' }),
      { status: 404, headers: { 'Content-Type': 'application/problem+json' } },
    ))
    if (String(input) === '/v1/organization-creation-attempt') return Promise.resolve(new Response(JSON.stringify({
      attempt: init?.method === 'POST' ? {
        key: 'organization-attempt.test', organizationName: 'Example', onboarding: true,
        expiresAt: '2099-01-01T00:00:00Z', organizationId: null,
      } : null,
      started: init?.method === 'POST',
    }), { status: 200, headers: { 'Content-Type': 'application/json' } }))
    if (String(input) === '/v1/onboarding/organizations') return new Promise((resolve) => { finish = resolve })
    throw new Error(`Unexpected request: ${String(input)}`)
  })
  try {
    render(<QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
      <MemoryRouter initialEntries={['/create-organization']}><App /></MemoryRouter>
    </QueryClientProvider>)
    fireEvent.change(await screen.findByRole('textbox', { name: /Organization name/ }), { target: { value: 'Example' } })
    fireEvent.click(screen.getByRole('button', { name: 'Create organization' }))
    expect(await screen.findByText('Creating your organization…')).toBeTruthy()
    await waitFor(() => expect(screen.queryByRole('banner')).toBeNull())
    await waitFor(() => expect(finish).toBeDefined())
    await act(async () => finish?.(new Response('{}', { status: 500, headers: { 'Content-Type': 'application/problem+json' } })))
    expect(await screen.findByText('Request failed (500)')).toBeTruthy()
    expect(screen.getByText(/Continue your existing setup: Example/)).toBeTruthy()
    expect(screen.getByRole('button', { name: 'Resume setup' })).toBeTruthy()
  } finally {
    fetchMock.mockRestore()
  }
})

it('opens the first organization without fetching the list during verification onboarding', async () => {
  auth.isAuthenticated = true
  auth.user = { sub: 'test-subject', email: 'member@example.test', email_verified: true }
  auth.getAccessTokenSilently.mockResolvedValue('access-token')
  let created = false
  let finishProfile: (() => void) | undefined
  const json = (body: object, status = 200) => new Response(JSON.stringify(body), {
    status, headers: { 'Content-Type': status === 404 ? 'application/problem+json' : 'application/json' },
  })
  const fetchMock = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init) => {
    const path = String(input)
    if (path === '/v1/me') {
      if (!created) return json({ type: 'urn:identity:errors:user-inaccessible' }, 404)
      await new Promise<void>((resolve) => { finishProfile = resolve })
      return json({ id: 'user' })
    }
    if (path === '/v1/organization-creation-attempt') return json({
      attempt: init?.method === 'POST' ? {
        key: 'organization-attempt.test', organizationName: 'Example', onboarding: true,
        expiresAt: '2099-01-01T00:00:00Z', organizationId: null,
      } : null,
      started: init?.method === 'POST',
    })
    if (path === '/v1/onboarding/organizations') {
      created = true
      return json({ organizationId: 'new-org' })
    }
    if (path === '/v1/me/organizations/new-org') return json({ id: 'new-org', name: 'Example', role: 'Owner' })
    if (path.startsWith('/v1/me/organizations?') || path.startsWith('/v1/me/archived-organizations?') || path.startsWith('/v1/users?'))
      return json({ items: [], nextCursor: null })
    if (path === '/v1/roles') return json([])
    if (path === '/v1/capabilities') return json({ accountDeletion: false })
    throw new Error(`Unexpected request: ${path}`)
  })
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, refetchOnWindowFocus: false } } })
  try {
    render(<StrictMode><QueryClientProvider client={client}>
      <MemoryRouter initialEntries={['/create-organization']}><App /></MemoryRouter>
    </QueryClientProvider></StrictMode>)
    fireEvent.change(await screen.findByRole('textbox', { name: /Organization name/ }), { target: { value: 'Example' } })
    fireEvent.click(screen.getByRole('button', { name: 'Create organization' }))
    await waitFor(() => expect(finishProfile).toBeDefined())
    act(() => { client.setQueryData(['profile', 'test-subject'], { id: 'user' }) })
    expect(await screen.findByText('Opening your organization…')).toBeTruthy()
    expect(fetchMock.mock.calls.map(([path]) => String(path))).not.toEqual(expect.arrayContaining([
      expect.stringMatching(/^\/v1\/me\/(archived-)?organizations\?/),
    ]))
    await act(async () => { finishProfile?.() })
    expect(await screen.findByRole('heading', { name: 'Welcome to Example' })).toBeTruthy()
  } finally {
    fetchMock.mockRestore()
  }
})

it('reports when sign-in after verification cannot start', async () => {
  auth.loginWithRedirect.mockRejectedValue(new Error('redirect failed'))
  render(
    <QueryClientProvider client={new QueryClient()}>
      <MemoryRouter initialEntries={['/?verification=complete']}><App /></MemoryRouter>
    </QueryClientProvider>,
  )
  fireEvent.click(screen.getByRole('button', { name: 'Sign in' }))
  expect(await screen.findByText(/unable to start sign-in/i)).toBeTruthy()
})

it.each([false, undefined])('shows an invitation verification waiting page for an unverified claim (%s)', async (emailVerified) => {
  auth.isAuthenticated = true
  auth.user = { sub: 'test-subject', email: 'member@example.test', email_verified: emailVerified }
  sessionStorage.setItem('identity.invitation', 'secret')
  render(
    <QueryClientProvider client={new QueryClient()}>
      <MemoryRouter initialEntries={['/invitations/accept']}><App /></MemoryRouter>
    </QueryClientProvider>,
  )

  expect(await screen.findByRole('heading', { name: 'Verify your email' })).toBeTruthy()
  expect(screen.queryByRole('button', { name: 'Resend verification email' })).toBeNull()
  expect(screen.getByText(/contact support for help verifying your email/i)).toBeTruthy()
  expect(screen.queryByRole('button', { name: 'Accept invitation' })).toBeNull()
  expect(screen.queryByRole('button', { name: /Account menu/ })).toBeNull()
  expect(auth.getAccessTokenSilently).not.toHaveBeenCalled()
  expect(sessionStorage.getItem('identity.invitation')).toBe('secret')
})

it('offers interactive recovery from a token timeout while retaining the invitation', async () => {
  auth.isAuthenticated = true
  auth.user = { sub: 'test-subject', email: 'member@example.test', email_verified: false }
  auth.getAccessTokenSilently.mockRejectedValue(Object.assign(new Error('Timeout'), { error: 'timeout' }))
  sessionStorage.setItem('identity.invitation', 'secret')
  render(
    <QueryClientProvider client={new QueryClient()}>
      <MemoryRouter initialEntries={['/invitations/accept']}><App /></MemoryRouter>
    </QueryClientProvider>,
  )

  fireEvent.click(await screen.findByRole('button', { name: 'I’ve verified my email' }))
  fireEvent.click(await screen.findByRole('button', { name: 'Accept invitation' }))
  fireEvent.click(await screen.findByRole('button', { name: 'Sign in again' }))
  await waitFor(() => expect(auth.loginWithRedirect).toHaveBeenCalledWith({
    appState: { returnTo: '/invitations/accept' },
    authorizationParams: { login_hint: 'member@example.test' },
  }))
  expect(auth.getAccessTokenSilently).toHaveBeenCalledWith({ timeoutInSeconds: 10 })
  expect(sessionStorage.getItem('identity.invitation')).toBe('secret')
})

it('offers sign-in recovery when no access token is available', async () => {
  auth.isAuthenticated = true
  auth.user = { sub: 'test-subject', email: 'member@example.test', email_verified: true }
  auth.getAccessTokenSilently.mockResolvedValue('')
  sessionStorage.setItem('identity.invitation', 'secret')
  render(
    <QueryClientProvider client={new QueryClient()}>
      <MemoryRouter initialEntries={['/invitations/accept']}><App /></MemoryRouter>
    </QueryClientProvider>,
  )

  fireEvent.click(await screen.findByRole('button', { name: 'Accept invitation' }))
  expect(await screen.findByRole('button', { name: 'Sign in again' })).toBeTruthy()
  expect(sessionStorage.getItem('identity.invitation')).toBe('secret')
})

it('reports when interactive recovery cannot start, without losing the invitation', async () => {
  auth.isAuthenticated = true
  auth.user = { sub: 'test-subject', email: 'member@example.test', email_verified: true }
  auth.getAccessTokenSilently.mockRejectedValue(Object.assign(new Error('Login required'), { error: 'login_required' }))
  auth.loginWithRedirect.mockRejectedValue(new Error('redirect failed'))
  sessionStorage.setItem('identity.invitation', 'secret')
  render(
    <QueryClientProvider client={new QueryClient()}>
      <MemoryRouter initialEntries={['/invitations/accept']}><App /></MemoryRouter>
    </QueryClientProvider>,
  )

  fireEvent.click(await screen.findByRole('button', { name: 'Accept invitation' }))
  fireEvent.click(await screen.findByRole('button', { name: 'Sign in again' }))
  expect(await screen.findByText(/unable to start sign-in/i)).toBeTruthy()
  expect(sessionStorage.getItem('identity.invitation')).toBe('secret')
})

it('allows changing accounts without losing the invitation', async () => {
  auth.isAuthenticated = true
  auth.user = { sub: 'test-subject', email: 'member@example.test', email_verified: false }
  sessionStorage.setItem('identity.invitation', 'secret')
  render(
    <QueryClientProvider client={new QueryClient()}>
      <MemoryRouter initialEntries={['/invitations/accept']}><App /></MemoryRouter>
    </QueryClientProvider>,
  )

  fireEvent.click(await screen.findByRole('button', { name: 'Sign in with another account' }))
  await waitFor(() => expect(auth.logout).toHaveBeenCalledWith({ logoutParams: { returnTo: window.location.origin } }))
  expect(localStorage.getItem('identity.session-switch')).toBeTruthy()
  expect(sessionStorage.getItem('identity.invitation')).toBe('secret')
})
