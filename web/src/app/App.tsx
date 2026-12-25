import { useAuth0 } from '@auth0/auth0-react'
import AccountCircleOutlined from '@mui/icons-material/AccountCircleOutlined'
import LogoutOutlined from '@mui/icons-material/LogoutOutlined'
import PersonOutlined from '@mui/icons-material/PersonOutlined'
import { Alert, AppBar, Avatar, Box, Button, Container, Dialog, DialogActions, DialogContent, DialogTitle, Divider, FormControl, FormControlLabel, FormLabel, IconButton, Link as MuiLink, ListItemIcon, Menu, MenuItem, Radio, RadioGroup, Stack, Toolbar, Typography } from '@mui/material'
import { useIsFetching, useIsMutating, useQueryClient } from '@tanstack/react-query'
import { useEffect, useMemo, useRef, useState } from 'react'
import { Link, Navigate, Route, Routes, useLocation, useMatch, useNavigate } from 'react-router-dom'
import { brand } from '../brand'
import { AccountDeletion } from '../features/account/AccountDeletion'
import { Subscriptions } from '../features/account/Subscriptions'
import { DisplayNameSettings } from '../features/account/DisplayNameSettings'
import { PhotoPreview } from '../features/account/PhotoPreview'
import { useDisplayName } from '../features/account/useDisplayName'
import { InvitationAccountGate } from '../features/invitations/InvitationAccountGate'
import { InvitationSignIn } from '../features/invitations/InvitationSignIn'
import { clearInvitation, consumeInvitationSwitch, getInvitation } from '../features/invitations/invitationToken'
import { OrganizationPage } from '../features/organizations/OrganizationPage'
import { OrganizationHome } from '../features/organizations/OrganizationHome'
import { OrganizationBreadcrumbs } from '../features/organizations/OrganizationBreadcrumbs'
import { AccountNavigation, OrganizationNavigation } from '../features/organizations/OrganizationNavigation'
import { Organizations } from '../features/organizations/Organizations'
import { SsoSignIn } from '../features/organizations/SsoSignIn'
import { ApiError, createApi, createBillingApi } from '../shared/api'
import { avatarColor } from '../shared/avatarColor'
import { userInitials } from '../shared/avatarInitials'
import { TransitionLoading } from '../shared/TransitionLoading'
import { usePrivateImage } from '../shared/usePrivateImage'
import { notifySessionSwitch, watchSessionSwitch } from '../shared/sessionSwitch'
import { clearVerifiedHandoff, getVerifiedHandoff, type VerifiedHandoff } from '../features/onboarding/verificationHandoff'
import { AppearanceProvider } from './AppearanceProvider'
import { useAppearance } from './appearanceContext'

export function App() {
  return <AppearanceProvider><AppContent /></AppearanceProvider>
}

function AppContent() {
  const { appearance, setAppearance, error: appearanceError } = useAppearance()
  const { isLoading, isAuthenticated, error, getAccessTokenSilently, loginWithRedirect, logout, user } = useAuth0()
  const location = useLocation()
  const navigate = useNavigate()
  const organizationRoute = useMatch('/organizations/:organizationId/*')
  const [signInError, setSignInError] = useState(false)
  const [signOutError, setSignOutError] = useState<string | null>(null)
  const [signupRestartError, setSignupRestartError] = useState(false)
  const [authTransition, setAuthTransition] = useState<'signin' | 'signup' | null>(null)
  const [waitingForVerification, setWaitingForVerification] = useState(false)
  const [onboardingTransition, setOnboardingTransition] = useState(false)
  const [invitationTransition, setInvitationTransition] = useState(false)
  const [signedOutElsewhere, setSignedOutElsewhere] = useState(false)
  const [sessionCoordinationError, setSessionCoordinationError] = useState(false)
  const [accountMenu, setAccountMenu] = useState<HTMLElement | null>(null)
  const [profileOpen, setProfileOpen] = useState(false)
  const [verificationHandoff, setVerificationHandoff] = useState<VerifiedHandoff | null | 'invalid'>(() => {
    try { return getVerifiedHandoff() } catch { return 'invalid' }
  })
  const [handoffError, setHandoffError] = useState(false)
  const [handoffAttempt, setHandoffAttempt] = useState(0)
  const handoffStarted = useRef(false)
  const signupRestartStarted = useRef(false)
  useEffect(() => {
    if (location.pathname === '/' && consumeInvitationSwitch())
      void navigate('/invitations/accept', { replace: true })
  }, [location.pathname, navigate])
  const queryClient = useQueryClient()
  useEffect(() => {
    if (!verificationHandoff || verificationHandoff === 'invalid' || isLoading || error || handoffStarted.current) return
    if (isAuthenticated && !user?.sub) return
    handoffStarted.current = true
    void (async () => {
      try {
        if (isAuthenticated && user?.sub === verificationHandoff.subject) {
          clearVerifiedHandoff()
          setVerificationHandoff(null)
          return
        }
        const returnTo = verificationHandoff.invitation
          ? '/invitations/accept?verification=complete' : '/?verification=complete'
        if (isAuthenticated) {
          notifySessionSwitch()
          queryClient.clear()
          await logout({ logoutParams: { returnTo: window.location.origin } })
        } else {
          await loginWithRedirect({
            appState: { returnTo },
            authorizationParams: { login_hint: verificationHandoff.email },
          })
        }
      } catch {
        setHandoffError(true)
      }
    })()
  }, [error, handoffAttempt, isAuthenticated, isLoading, loginWithRedirect, logout, queryClient, user?.sub, verificationHandoff])
  useEffect(() => {
    try {
      return watchSessionSwitch(() => {
        clearInvitation()
        queryClient.clear()
        setSignedOutElsewhere(true)
      }, () => setSessionCoordinationError(true))
    } catch {
      queueMicrotask(() => setSessionCoordinationError(true))
    }
  }, [queryClient])
  const profileFetching = useIsFetching({ queryKey: ['profile', user?.sub], exact: true }) > 0
  const selectedKey = ['organizations', user?.sub, 'selected', organizationRoute?.params.organizationId]
  const selectedFetching = useIsFetching({ queryKey: selectedKey, exact: true }) > 0
  const creatingOrganization = useIsMutating({ mutationKey: ['organization-create', user?.sub], exact: true }) > 0
  const acceptingInvitation = useIsMutating({ mutationKey: ['invitation-accept', user?.sub], exact: true }) > 0
  const { api, billingApi } = useMemo(() => {
    const getToken = async () => {
      const token = await getAccessTokenSilently({ timeoutInSeconds: 10 })
      if (!token) throw new ApiError(401, undefined, 'Unable to obtain an API access token')
      return token
    }
    return {
      api: createApi(getToken),
      billingApi: (import.meta.env.DEV || import.meta.env.VITE_DEPLOYMENT_ENVIRONMENT === 'development') &&
        import.meta.env.VITE_BILLING_ENABLED === 'true'
        ? createBillingApi(getToken) : undefined,
    }
  }, [getAccessTokenSilently])
  const profileState = user?.sub ? queryClient.getQueryState(['profile', user.sub]) : undefined
  const displayNameQuery = useDisplayName(api, user?.sub,
    isAuthenticated && !signedOutElsewhere && !verificationHandoff &&
    (!!organizationRoute || !!profileState?.data))
  const photo = usePrivateImage(api, isAuthenticated && !signedOutElsewhere && !verificationHandoff &&
    (!!organizationRoute || !!profileState?.data) ? user?.sub : undefined)

  const restartSignup = location.pathname === '/' && new URLSearchParams(location.search).get('signup') === 'restart'
  useEffect(() => {
    if (isLoading || error || !restartSignup || isAuthenticated || signupRestartStarted.current) return
    signupRestartStarted.current = true
    void loginWithRedirect({ appState: { returnTo: '/' }, authorizationParams: { screen_hint: 'signup' } })
      .catch(() => setSignupRestartError(true))
  }, [error, isAuthenticated, isLoading, loginWithRedirect, restartSignup])

  if (isLoading) return <TransitionLoading label="Getting things ready" />
  if (error) {
    const denied = 'error' in error && error.error === 'access_denied'
    const appState = 'appState' in error ? error.appState : undefined
    const requestedReturn = appState && typeof appState === 'object' && 'returnTo' in appState
      ? appState.returnTo : undefined
    const returnTo = typeof requestedReturn === 'string' && requestedReturn.startsWith('/') &&
      !requestedReturn.startsWith('//') && !requestedReturn.includes('\\') ? requestedReturn : '/'
    return (
      <Box sx={{ minHeight: '100vh', bgcolor: 'background.default', py: { xs: 6, sm: 9 } }}>
        <Container maxWidth="sm">
          <Box component="main" sx={{ bgcolor: 'background.paper', border: 1, borderColor: 'divider', borderRadius: 2, p: { xs: 3, sm: 5 } }}>
            <Stack spacing={3} sx={{ alignItems: 'flex-start' }}>
              <Stack direction="row" spacing={1.5} sx={{ alignItems: 'center' }}>
                <Box component="img" src={brand.markUrl} alt="" sx={{ width: 36, height: 36 }} />
                <Typography variant="h6">{brand.name}</Typography>
              </Stack>
              <Typography component="h1" variant="h4">Sign-in not completed</Typography>
              <Typography>{denied
                ? 'The request was not authorized. You can try signing in again.'
                : 'We couldn’t complete sign-in. Please try again.'}</Typography>
              {!denied && <Alert severity="error">{error.message}</Alert>}
              {signInError && <Alert severity="error">Unable to start sign-in. Please try again.</Alert>}
              <Button variant="contained" disabled={authTransition !== null} onClick={() => {
                setSignInError(false)
                setAuthTransition('signin')
                void loginWithRedirect({ appState: { returnTo } })
                  .catch(() => setSignInError(true))
                  .finally(() => setAuthTransition(null))
              }}>Sign in again</Button>
            </Stack>
          </Box>
        </Container>
      </Box>
    )
  }
  if (verificationHandoff === 'invalid') return (
    <Container component="main" maxWidth="sm" sx={{ py: 6 }}>
      <Alert severity="error">Unable to read the verification result. Open your verification email again.</Alert>
    </Container>
  )
  if (verificationHandoff && isAuthenticated && !user?.sub)
    return <Container sx={{ py: 6 }}><Alert severity="error">Your authenticated identity has no subject.</Alert></Container>
  if (verificationHandoff && handoffError) return (
    <Container component="main" maxWidth="sm" sx={{ py: 6 }}>
      <Stack spacing={2} sx={{ alignItems: 'flex-start' }}>
        <Alert severity="error">Unable to continue with the verified account. Please try again.</Alert>
        <Button onClick={() => { handoffStarted.current = false; setHandoffError(false); setHandoffAttempt(value => value + 1) }}>Try again</Button>
      </Stack>
    </Container>
  )
  if (verificationHandoff) return <TransitionLoading label="Continuing with your verified account" />
  if (signedOutElsewhere) return (
    <Box sx={{ minHeight: '100vh', bgcolor: 'background.default', py: { xs: 6, sm: 9 } }}>
      <Container maxWidth="sm">
        <Box component="main" sx={{ bgcolor: 'background.paper', border: 1, borderColor: 'divider', borderRadius: 2, p: { xs: 3, sm: 5 } }}>
          <Stack spacing={3} sx={{ alignItems: 'flex-start' }}>
            <Stack direction="row" spacing={1.5} sx={{ alignItems: 'center' }}>
              <Box component="img" src={brand.markUrl} alt="" sx={{ width: 36, height: 36 }} />
              <Typography variant="h6">{brand.name}</Typography>
            </Stack>
            <Typography component="h1" variant="h4">You've been signed out</Typography>
            <Typography>A sign-in with another account was started. Sign in to continue.</Typography>
            {signInError && <Alert severity="error">Unable to start sign-in. Please try again.</Alert>}
            <Button variant="contained" onClick={() => {
              setSignInError(false)
              void loginWithRedirect({ appState: { returnTo: '/' }, authorizationParams: { prompt: 'login' } })
                .catch(() => setSignInError(true))
            }}>Sign in</Button>
          </Stack>
        </Box>
      </Container>
    </Box>
  )

  const organizationSection = new URLSearchParams(location.search).get('section')
  const returnPath = location.pathname === '/invitations/accept' || location.pathname === '/create-organization' || location.pathname === '/subscriptions' ||
    /^\/organizations\/[^/]+(?:\/manage)?$/.test(location.pathname) ? location.pathname : '/'
  const returnTo = returnPath.endsWith('/manage') && organizationSection && ['members', 'invitations', 'settings', 'activity'].includes(organizationSection)
    ? `${returnPath}?section=${organizationSection}` : returnPath
  const displayName = displayNameQuery.profile.data?.displayName
  const avatarName = displayName?.trim() || user?.email?.trim()
  const avatarInitials = userInitials(avatarName)
  const profileLoading = (location.pathname === '/' || location.pathname === '/subscriptions') && isAuthenticated && !!user?.sub &&
    (profileFetching || !profileState || profileState.status === 'pending')
  const initialProfileLoading = (location.pathname === '/' || location.pathname === '/subscriptions') && isAuthenticated && !!user?.sub &&
    (!profileState || profileState.status === 'pending')
  const selectedState = queryClient.getQueryState(selectedKey)
  const organizationLoading = !!organizationRoute && isAuthenticated && !!user?.sub &&
    (selectedFetching || !selectedState || selectedState.status === 'pending')
  const unverifiedInvitation = returnTo === '/invitations/accept' && user?.email_verified !== true
  const verificationSignIn = location.pathname === '/' && new URLSearchParams(location.search).get('verification') === 'complete'
  const unverifiedOnboarding = location.pathname === '/' && !verificationSignIn && user?.email_verified === false &&
    profileState?.error instanceof ApiError && profileState.error.problemType === 'urn:identity:errors:user-inaccessible'
  const profileLoadError = (location.pathname === '/' || location.pathname === '/create-organization' || location.pathname === '/subscriptions') &&
    profileState?.status === 'error' && !(profileState.error instanceof ApiError &&
      profileState.error.problemType === 'urn:identity:errors:user-inaccessible')
  const isRestartingSignup = restartSignup && !isAuthenticated && !signupRestartError
  const fullPageTransition = initialProfileLoading || onboardingTransition || invitationTransition ||
    (returnTo === '/invitations/accept' && acceptingInvitation)
  const signInAfterVerification = async () => {
    setSignInError(false)
    setAuthTransition('signin')
    try {
      await loginWithRedirect({ appState: { returnTo: '/?verification=complete' } })
    } catch {
      setSignInError(true)
    } finally {
      setAuthTransition(null)
    }
  }
  const startAuthorization = async (signup: boolean) => {
    setSignInError(false)
    setAuthTransition(signup ? 'signup' : 'signin')
    try {
      await loginWithRedirect({
        appState: { returnTo },
        ...(signup ? { authorizationParams: { screen_hint: 'signup' } } : {}),
      })
    } catch {
      setSignInError(true)
    } finally {
      setAuthTransition(null)
    }
  }
  const signOut = async (failureMessage: string) => {
    setSignOutError(null)
    try {
      clearInvitation()
      queryClient.clear()
      await logout({ logoutParams: { returnTo: window.location.origin } })
    } catch {
      setSignOutError(failureMessage)
    }
  }
  if (isRestartingSignup) return <TransitionLoading label="Starting signup" />
  if (authTransition) return <TransitionLoading label={authTransition === 'signup' ? 'Starting signup' : 'Opening sign-in'} />

  return (
    <Box sx={{ minHeight: '100vh', bgcolor: 'background.default' }}>
      {!fullPageTransition && <AppBar position="static" color="transparent" elevation={0} sx={{ bgcolor: 'background.paper', borderBottom: 1, borderColor: 'divider' }}>
        <Container maxWidth={false} sx={{ px: { xs: 2, sm: 3 } }}>
          <Toolbar disableGutters sx={{ minHeight: { xs: 72, sm: 80 } }}>
            {isAuthenticated && user?.sub && organizationRoute?.params.organizationId
              ? <OrganizationBreadcrumbs api={api} subject={user.sub} organizationId={organizationRoute.params.organizationId} />
              : <Box component={Link} to="/" aria-label={`${brand.name} home`} sx={{ display: 'flex', alignItems: 'center', gap: 1.5, minWidth: 0, color: 'text.primary', textDecoration: 'none', borderRadius: 1, p: 0.5, '&:hover': { bgcolor: 'action.hover' }, '&:focus-visible': { outline: '3px solid', outlineColor: 'primary.main', outlineOffset: 2 } }}>
              <Box component="img" src={brand.markUrl} alt="" sx={{ display: 'block', width: 36, height: 36, flexShrink: 0 }} />
              <Typography component="span" sx={{ fontSize: { xs: '1.1rem', sm: '1.25rem' }, fontWeight: 700, letterSpacing: '-0.035em' }}>{brand.name}</Typography>
            </Box>}
            <Box sx={{ flexGrow: 1 }} />
            {isAuthenticated && !waitingForVerification && !profileLoading && !organizationLoading &&
              !creatingOrganization && !acceptingInvitation && !unverifiedInvitation && !unverifiedOnboarding && !profileLoadError && <>
                <IconButton id="account-menu-trigger" aria-label={avatarName ? `${avatarName}${avatarInitials ? ` ${avatarInitials}` : ''}, Account menu` : 'Account menu'} aria-haspopup="menu" aria-expanded={Boolean(accountMenu)}
                  onClick={(event) => setAccountMenu(event.currentTarget)} sx={{ borderRadius: 1, ml: 0.5, gap: 1 }}>
                  {avatarName && <Typography variant="body2" sx={{ fontSize: '0.875rem', maxWidth: { xs: organizationRoute ? 64 : 120, sm: 240 }, overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' }}>{avatarName}</Typography>}
                  {' '}
                  <Avatar aria-hidden="true" src={photo.url} sx={{ width: 32, height: 32, bgcolor: avatarColor(user?.sub), color: '#fff', fontSize: 14 }}>
                    {avatarInitials || <AccountCircleOutlined />}
                  </Avatar>
                </IconButton>
                <Menu anchorEl={accountMenu} open={Boolean(accountMenu)} onClose={() => setAccountMenu(null)}
                  anchorOrigin={{ vertical: 'bottom', horizontal: 'right' }} transformOrigin={{ vertical: 'top', horizontal: 'right' }}
                  slotProps={{ list: { 'aria-labelledby': 'account-menu-trigger' }, paper: { sx: { minWidth: 260, maxWidth: 'calc(100vw - 32px)' } } }}>
                  <Box component="li" role="presentation" sx={{ px: 2, py: 1.5 }}>
                    <Stack direction="row" spacing={1.5} sx={{ alignItems: 'center', minWidth: 0 }}>
                      <Avatar aria-hidden="true" src={photo.url} sx={{ width: 40, height: 40, bgcolor: avatarColor(user?.sub), color: '#fff', fontSize: 18 }}>
                        {avatarInitials || <AccountCircleOutlined />}
                      </Avatar>
                      <Box sx={{ minWidth: 0, overflowWrap: 'anywhere' }}>
                        <Typography variant="body2" sx={{ fontWeight: 600 }}>{avatarName || 'Signed in'}</Typography>
                        {user?.email?.trim() && user.email.trim() !== avatarName &&
                          <Typography variant="body2" color="text.secondary">{user.email.trim()}</Typography>}
                      </Box>
                    </Stack>
                  </Box>
                  <Divider />
                  <MenuItem onClick={() => { setAccountMenu(null); setProfileOpen(true) }}>
                    <ListItemIcon><PersonOutlined fontSize="small" /></ListItemIcon>My profile
                  </MenuItem>
                  <MenuItem onClick={() => {
                    setAccountMenu(null)
                    void signOut('Unable to sign out. Please try again.')
                  }}><ListItemIcon><LogoutOutlined fontSize="small" /></ListItemIcon>Sign out</MenuItem>
                </Menu>
              </>}
          </Toolbar>
        </Container>
      </AppBar>}
      <Box sx={{ display: 'flex', minHeight: 'calc(100vh - 80px)' }}>
      {!fullPageTransition && isAuthenticated && user?.sub && organizationRoute?.params.organizationId &&
        <OrganizationNavigation api={api} subject={user.sub} organizationId={organizationRoute.params.organizationId} />}
      {!fullPageTransition && isAuthenticated && (location.pathname === '/' || location.pathname === '/subscriptions') && !!profileState?.data && !waitingForVerification &&
        <AccountNavigation />}
      <Container component="div" role={fullPageTransition ? undefined : 'main'} maxWidth={fullPageTransition ? false : profileLoadError ? 'sm' : 'md'}
        sx={{ minWidth: 0, px: fullPageTransition ? '0 !important' : { xs: 2, sm: 3 }, py: fullPageTransition ? 0 : { xs: 3, sm: 7 } }}>
        <Box sx={fullPageTransition ? { minWidth: 0 } : { bgcolor: 'background.paper', border: 1, borderColor: 'divider', borderRadius: 2, p: { xs: 2, sm: 5 }, minWidth: 0 }}>
          {verificationSignIn && getInvitation() ? <Navigate to="/invitations/accept?verification=complete" replace /> : verificationSignIn && !isAuthenticated ? (
            <Stack spacing={2} sx={{ alignItems: 'flex-start' }}>
              <Typography component="h1" variant="h4">Continue to sign in</Typography>
              <Typography>Sign in to continue setting up your account.</Typography>
              <Typography color="text.secondary">Have an invitation? Open the invitation email again to join your organization.</Typography>
              {signInError && <Alert severity="error">Unable to start sign-in. Please try again.</Alert>}
              <Button variant="contained" onClick={() => void signInAfterVerification()}>Sign in</Button>
            </Stack>
          ) : !isAuthenticated && returnTo === '/invitations/accept' ? <InvitationSignIn />
            : !isAuthenticated && location.pathname === '/sso' ? <SsoSignIn /> : !isAuthenticated ? (
            <Stack spacing={3} sx={{ alignItems: 'flex-start', maxWidth: 620 }}>
              <Typography component="h1" variant="h4" sx={{ fontSize: { xs: '2rem', sm: '2.75rem' }, lineHeight: 1.15, letterSpacing: '-0.04em' }}>
                {returnTo === '/invitations/accept' ? "You've been invited" : `Welcome to ${brand.name}`}
              </Typography>
              <Typography sx={{ color: 'text.secondary', fontSize: '1.125rem', maxWidth: 480 }}>
                {returnTo === '/invitations/accept'
                  ? 'Use the email address that received this invitation. Sign in if you already have an account, or create one.'
                  : returnTo === '/create-organization' ? 'Sign in or create an account to set up your organization.' : 'Sign in or create an account to get started.'}
              </Typography>
              {signupRestartError && <Alert severity="error">Unable to start signup. Please try again.</Alert>}
              {signInError && <Alert severity="error">Unable to continue. Please try again.</Alert>}
              <Stack direction={{ xs: 'column', sm: 'row' }} spacing={1.5} sx={{ width: { xs: '100%', sm: 'auto' }, pt: 1 }}>
                <Button variant="contained" size="large" onClick={() => void startAuthorization(false)}>Sign in</Button>
                <Button variant="outlined" size="large" onClick={() => void startAuthorization(true)}>Create account</Button>
              </Stack>
              <Typography variant="body2" color="text.secondary">
                Use your work or school’s <MuiLink component={Link} to="/sso">single sign-on (SSO)</MuiLink>.
              </Typography>
            </Stack>
          ) : !user?.sub ? <Alert severity="error">Your authenticated identity has no subject.</Alert> : (
            <>
            {signOutError && <Alert severity="error">{signOutError}</Alert>}
            {sessionCoordinationError && <Alert severity="warning">This browser cannot notify other tabs when accounts change.</Alert>}
            {restartSignup && <Alert severity="error">Unable to start signup. Sign out and try again.</Alert>}
            <Routes>
              <Route path="/" element={<>
                <Organizations api={api} subject={user.sub} email={user.email} emailVerified={user.email_verified} verificationContinued={verificationSignIn} onVerificationWaitChange={setWaitingForVerification} onOnboardingTransitionChange={setOnboardingTransition} />
              </>} />
              <Route path="/account" element={<Navigate to="/" replace />} />
              <Route path="/subscriptions" element={<Subscriptions api={api} billingApi={billingApi} subject={user.sub} />} />
              <Route path="/organizations/:organizationId" element={<OrganizationHome api={api} subject={user.sub} />} />
              <Route path="/organizations/:organizationId/manage" element={<OrganizationPage key={organizationRoute?.params.organizationId} api={api} subject={user.sub} />} />
              <Route path="/create-organization" element={<Organizations api={api} subject={user.sub} email={user.email}
                emailVerified={user.email_verified} createRequested onVerificationWaitChange={setWaitingForVerification}
                onOnboardingTransitionChange={setOnboardingTransition} />} />
              <Route path="/invitations/accept" element={<InvitationAccountGate api={api} subject={user.sub} email={user.email} emailVerified={user.email_verified} onTransitionChange={setInvitationTransition} />} />
              <Route path="*" element={<Navigate to="/" replace />} />
            </Routes>
            {profileLoadError && <Button variant="contained" sx={{ mt: 3 }} onClick={() => void signOut('Unable to return to sign in. Please try again.')}>Return to sign in</Button>}
            </>
          )}
        </Box>
      </Container>
      </Box>
      {isAuthenticated && user?.sub && profileOpen && (
        <Dialog open onClose={() => setProfileOpen(false)} aria-labelledby="profile-title" fullWidth maxWidth="sm"
          sx={{ '& .MuiDialog-paper': { width: 'calc(100% - 32px)', maxWidth: 512 } }}>
          <Box sx={{ px: 3, pt: 3, pb: 2 }}>
            <DialogTitle id="profile-title" component="h1" sx={{ p: 0 }}>My profile</DialogTitle>
            {user.email && <Typography variant="body2" sx={{ color: 'text.secondary', overflowWrap: 'anywhere', mt: 0.5 }}>{user.email}</Typography>}
          </Box>
          <DialogContent sx={{ px: 3, pb: 1 }}>
            <Stack spacing={2}>
              <PhotoPreview api={api} subject={user.sub} name={avatarName} />
              <Divider />
              <DisplayNameSettings api={api} subject={user.sub} />
              <Divider />
              <FormControl>
                <FormLabel id="appearance-label" sx={{ typography: 'h6', color: 'text.primary' }}>Appearance</FormLabel>
                <RadioGroup row aria-labelledby="appearance-label" value={appearance} onChange={(event) => {
                  if (event.target.value === 'light' || event.target.value === 'dark') setAppearance(event.target.value)
                }}>
                  <FormControlLabel value="light" control={<Radio />} label="Light" />
                  <FormControlLabel value="dark" control={<Radio />} label="Dark" />
                </RadioGroup>
                <Typography variant="caption" sx={{ color: 'text.secondary' }}>Saved on this browser.</Typography>
              </FormControl>
              {appearanceError && <Alert severity="warning">{appearanceError}</Alert>}
              <AccountDeletion api={api} subject={user.sub} signOut={async () => {
                clearInvitation()
                queryClient.clear()
                await logout({ logoutParams: { returnTo: window.location.origin } })
              }} />
            </Stack>
          </DialogContent>
          <DialogActions sx={{ pt: 1, pb: 2 }}><Button onClick={() => setProfileOpen(false)}>Close</Button></DialogActions>
        </Dialog>
      )}
    </Box>
  )
}
