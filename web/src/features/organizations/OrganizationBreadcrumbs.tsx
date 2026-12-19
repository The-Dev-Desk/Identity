import ArrowDropDown from '@mui/icons-material/ArrowDropDown'
import BusinessOutlined from '@mui/icons-material/BusinessOutlined'
import Check from '@mui/icons-material/Check'
import { Avatar, Box, Breadcrumbs, Button, ButtonBase, Divider, InputBase, List, ListItem, ListItemButton, ListItemText, Popover, Stack, Typography } from '@mui/material'
import { useQuery } from '@tanstack/react-query'
import { useState } from 'react'
import { Link, useLocation } from 'react-router-dom'
import { brand } from '../../brand'
import { ApiError, type ApiRequest, type Organization, type Page, type Role } from '../../shared/api'
import { ErrorAlert } from '../../shared/ErrorAlert'
import { avatarColor } from '../../shared/avatarColor'
import { organizationInitials } from '../../shared/avatarInitials'
import { usePrivateImage } from '../../shared/usePrivateImage'
import { formatOrganizationId } from './formatOrganizationId'
import { activeOrganizationSection, sectionLabels } from './organizationSections'
import { SearchIndicator } from './SearchIndicator'
import { usePagedSearch } from './usePagedSearch'

export function OrganizationBreadcrumbs({ api, subject, organizationId }: {
  api: ApiRequest; subject: string; organizationId: string
}) {
  const location = useLocation()
  const [switcherAnchor, setSwitcherAnchor] = useState<HTMLElement | null>(null)
  const search = usePagedSearch()
  const basePath = `/organizations/${organizationId}`
  const managing = location.pathname === `${basePath}/manage`
  const organization = useQuery({
    queryKey: ['organizations', subject, 'selected', organizationId],
    queryFn: () => api<Organization>(`/me/organizations/${organizationId}`),
  })
  const logoImage = usePrivateImage(api, organization.data && !organization.error ? subject : undefined, organizationId)
  const roles = useQuery({
    queryKey: ['roles', subject, organizationId],
    queryFn: () => api<Role[]>('/roles', { tenantId: organizationId }),
    enabled: managing && Boolean(organization.data) && !organization.error,
  })
  const organizationList = useQuery({
    queryKey: ['organizations', subject, 'list', '', null],
    queryFn: ({ signal }) => api<Page<Organization>>('/me/organizations?pageSize=25&sort=name&search=', { signal }),
    enabled: Boolean(organization.data) && !organization.error,
    staleTime: 15_000,
  })
  const organizations = useQuery({
    queryKey: ['organizations', subject, 'list', search.search, search.cursor],
    queryFn: ({ signal }) => {
      const params = new URLSearchParams({ pageSize: '25', sort: 'name', search: search.search })
      if (search.cursor) params.set('cursor', search.cursor)
      return api<Page<Organization>>(`/me/organizations?${params}`, { signal })
    },
    enabled: Boolean(switcherAnchor) && !search.isDebouncing,
    staleTime: 15_000,
  })
  const permissions = roles.data?.find((role) => role.code === organization.data?.role)?.permissions ?? []
  const section = activeOrganizationSection(new URLSearchParams(location.search).get('section'), permissions)
  const closeSwitcher = () => { setSwitcherAnchor(null); search.reset() }
  const onlyOrganization = !organizationList.error && organizationList.data?.items.length === 1 &&
    organizationList.data.items[0].id === organizationId && !organizationList.data.nextCursor
  const showDirectLink = !organizationList.error && (organizationList.isPending || onlyOrganization)

  const logo = <Box component={Link} to="/" aria-label={`${brand.name} home`} sx={{
    display: 'flex', alignItems: 'center', gap: 1.5, color: 'text.primary', textDecoration: 'none', borderRadius: 1, p: 0.5,
    '&:hover': { bgcolor: 'action.hover' }, '&:focus-visible': { outline: '3px solid', outlineColor: 'primary.main', outlineOffset: 2 },
  }}>
    <Box component="img" src={logoImage.url ?? brand.markUrl} alt="" sx={{
      display: 'block', width: logoImage.url ? 'auto' : 36, maxWidth: { xs: 112, sm: 220 }, height: 36,
      objectFit: 'contain', objectPosition: 'left center', flexShrink: 0,
    }} />
    {!logoImage.url && <Typography component="span" sx={{ display: { xs: 'none', sm: 'block' }, fontSize: '1.25rem', fontWeight: 700, letterSpacing: '-0.035em', whiteSpace: 'nowrap' }}>{brand.name}</Typography>}
  </Box>

  if (!organization.data || organization.error) return logo
  return (
    <>
    <Breadcrumbs aria-label="Organization breadcrumb" sx={{
      minWidth: 0, overflow: 'hidden',
      '& .MuiBreadcrumbs-ol': { flexWrap: 'nowrap' },
      '& .MuiBreadcrumbs-li': { minWidth: 0 },
      '& .MuiBreadcrumbs-li:first-of-type': { flexShrink: 0 },
      ...(managing ? { '& .MuiBreadcrumbs-li:last-of-type': { flexShrink: 0 } } : {}),
    }}>
      {logo}
      {showDirectLink && !switcherAnchor ? <ButtonBase component={Link} to={basePath}
        aria-current={!managing ? 'page' : undefined} title={organization.data.name} sx={{
          maxWidth: { xs: 120, sm: 240 }, minWidth: 0, borderRadius: 1, px: 0.5, py: 0.75, fontFamily: 'inherit', fontSize: '0.875rem',
          '&:hover': { bgcolor: 'action.hover' },
          '&.Mui-focusVisible': { outline: '3px solid', outlineColor: 'primary.main', outlineOffset: 2 },
        }}>
        <Box component="span" sx={{ overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' }}>{organization.data.name}</Box>
      </ButtonBase> : <ButtonBase aria-label={`Switch organization, current: ${organization.data.name}`} aria-haspopup="dialog"
        aria-expanded={Boolean(switcherAnchor)} aria-controls={switcherAnchor ? 'organization-switcher' : undefined}
        onClick={(event) => setSwitcherAnchor(event.currentTarget)} title={organization.data.name} sx={{
          maxWidth: { xs: 120, sm: 240 }, minWidth: 0, borderRadius: 1, px: 0.5, py: 0.75, fontFamily: 'inherit', fontSize: '0.875rem',
          '&:hover': { bgcolor: 'action.hover' },
        }}>
        <Box component="span" sx={{ overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' }}>{organization.data.name}</Box>
        <ArrowDropDown aria-hidden="true" fontSize="small" sx={{ flexShrink: 0 }} />
      </ButtonBase>}
      {managing && !roles.isLoading && section &&
        <Box component={Link} to={{ pathname: location.pathname, search: location.search }} replace aria-current="page" sx={{
          display: 'block', whiteSpace: 'nowrap', color: 'text.primary', textDecoration: 'none', borderRadius: 1, px: 0.5, py: 0.75, fontSize: '0.875rem',
          '&:hover': { bgcolor: 'action.hover' }, '&:focus-visible': { outline: '3px solid', outlineColor: 'primary.main', outlineOffset: 2 },
        }}>{sectionLabels[section]}</Box>}
    </Breadcrumbs>
    <Popover open={Boolean(switcherAnchor)} anchorEl={switcherAnchor} onClose={closeSwitcher}
      anchorOrigin={{ vertical: 'bottom', horizontal: 'left' }}
      slotProps={{ paper: { id: 'organization-switcher', role: 'dialog', 'aria-modal': true, 'aria-labelledby': 'organization-switcher-title',
        sx: { width: 320, maxWidth: 'calc(100vw - 32px)' } } }}>
      <Stack>
        <Box sx={{ px: 2, pt: 1.5, pb: 1.5 }}>
          <Typography id="organization-switcher-title" component="h2" variant="subtitle1" sx={{ fontWeight: 600, mb: 1 }}>
            Switch organization
          </Typography>
          <Box sx={{
            display: 'flex', alignItems: 'center', gap: 1, px: 1.25, border: 1, borderColor: 'divider', borderRadius: 1,
            bgcolor: 'action.hover', '&:focus-within': { borderColor: 'primary.main', outline: '2px solid', outlineColor: 'primary.main', outlineOffset: 1 },
          }}>
            <SearchIndicator loading={search.isDebouncing || organizations.isFetching} label="Loading organizations" />
            <InputBase autoFocus placeholder="Search organizations" value={search.input}
              onChange={(event) => search.setInput(event.target.value)}
              inputProps={{ 'aria-label': 'Search organizations', maxLength: 320 }} sx={{ flex: 1, minWidth: 0 }} />
          </Box>
        </Box>
        <Divider />
        {!search.isDebouncing && organizations.error && <Stack spacing={1} sx={{ alignItems: 'flex-start', p: 2 }}>
          <ErrorAlert error={organizations.error} onRetry={() => void organizations.refetch()} />
          {!(organizations.error instanceof ApiError && organizations.error.status === 429) &&
            <Button onClick={() => void organizations.refetch()}>Retry</Button>}
        </Stack>}
        {!search.isDebouncing && !organizations.error && organizations.data && (
          organizations.data.items.length ? <List aria-label="Organizations to switch to" sx={{ maxHeight: 320, overflowY: 'auto', py: 0.5 }}>
            {organizations.data.items.map((item) => <ListItem key={item.id} disablePadding><ListItemButton component={Link} to={`/organizations/${item.id}`}
              onClick={closeSwitcher} aria-current={item.id === organizationId ? 'true' : undefined} sx={{ gap: 1.5, px: 2, py: 1 }}>
              <Avatar variant="rounded" aria-hidden="true" sx={{ width: 36, height: 36, flexShrink: 0, bgcolor: avatarColor(item.id), color: '#fff', fontSize: '1rem' }}>
                {organizationInitials(item.name) || <BusinessOutlined fontSize="inherit" />}
              </Avatar>
              <ListItemText primary={item.name} secondary={`${item.role} · ${formatOrganizationId(item.id)}`}
                sx={{ minWidth: 0, my: 0 }}
                slotProps={{ primary: { sx: { overflowWrap: 'anywhere', fontWeight: item.id === organizationId ? 600 : 400 } },
                  secondary: { sx: { fontSize: '0.875rem', overflowWrap: 'anywhere' } } }} />
              {item.id === organizationId && <Check fontSize="small" color="action" aria-hidden="true" />}
            </ListItemButton></ListItem>)}
          </List> : <Typography color="text.secondary" sx={{ px: 2, py: 1.5 }}>No organizations match your search.</Typography>
        )}
        {!search.isDebouncing && !organizations.error && (search.hasPrevious || organizations.data?.nextCursor) && <Stack direction="row" spacing={1} sx={{ px: 1, pb: 0.5 }}>
          {search.hasPrevious && <Button onClick={search.previous}>Previous</Button>}
          {organizations.data?.nextCursor && <Button onClick={() => search.next(organizations.data!.nextCursor!)}>Next</Button>}
        </Stack>}
      </Stack>
    </Popover>
    </>
  )
}
