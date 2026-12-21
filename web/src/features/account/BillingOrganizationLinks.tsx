import { Alert, Button, Dialog, DialogActions, DialogContent, DialogTitle, Stack, Typography } from '@mui/material'
import { useMutation } from '@tanstack/react-query'
import { useState } from 'react'
import { ApiError, type ApiRequest, type Organization } from '../../shared/api'
import { ErrorAlert } from '../../shared/ErrorAlert'
import { TransitionLoading } from '../../shared/TransitionLoading'
import { BillingError } from './BillingError'
import { useBillingOrganizations } from './useBillingOrganizations'

export function BillingOrganizationLinks({ api, billingApi, subject, accountId, selectedOrganizationId }: {
  api: ApiRequest; billingApi: ApiRequest; subject: string; accountId: string; selectedOrganizationId: string
}) {
  const [open, setOpen] = useState(false)
  return <>
    <Button onClick={() => setOpen((value) => !value)}>{open ? 'Hide organization linking' : 'Link another organization'}</Button>
    {open && <LinkOptions api={api} billingApi={billingApi} subject={subject} accountId={accountId} selectedOrganizationId={selectedOrganizationId} />}
  </>
}

function LinkOptions({ api, billingApi, subject, accountId, selectedOrganizationId }: {
  api: ApiRequest; billingApi: ApiRequest; subject: string; accountId: string; selectedOrganizationId: string
}) {
  const [cursors, setCursors] = useState<(string | null)[]>([null])
  const [selected, setSelected] = useState<Organization | null>(null)
  const [linked, setLinked] = useState<string | null>(null)
  const organizations = useBillingOrganizations(api, subject, cursors[cursors.length - 1])
  const link = useMutation({
    mutationFn: async (organization: Organization) => {
      await billingApi<void>(`/billing-accounts/${encodeURIComponent(accountId)}/organizations`, {
        method: 'POST', body: { organizationId: organization.id },
      })
    },
    retry: false,
    onSuccess: (_, organization) => {
      setLinked(organization.name)
      setSelected(null)
    },
  })
  if (organizations.isLoading) return <TransitionLoading label="Loading organizations" />
  if (organizations.error) return <BillingError error={organizations.error} retry={() => void organizations.refetch()} />
  if (!organizations.data) return <Alert severity="error">Unable to load organizations.</Alert>
  const candidates = organizations.data.items.filter((item) => item.role === 'Owner' && item.id !== selectedOrganizationId)
  return <Stack spacing={2} sx={{ alignItems: 'flex-start' }}>
    <Typography>Select another organization you own. Billing checks your authority for both organizations.</Typography>
    {linked && <Alert severity="success">{linked} was linked or was already linked. This does not establish a subscription or access.</Alert>}
    {candidates.length === 0 && <Typography>No other organizations you own on this page.</Typography>}
    {candidates.map((item) => <Button key={item.id} variant="outlined" onClick={() => { link.reset(); setSelected(item) }}>{item.name}</Button>)}
    <Stack direction="row" spacing={1}>
      {cursors.length > 1 && <Button onClick={() => setCursors((value) => value.slice(0, -1))}>Previous link organizations</Button>}
      {organizations.data.nextCursor && <Button onClick={() => setCursors((value) => [...value, organizations.data.nextCursor])}>Next link organizations</Button>}
    </Stack>
    <Dialog open={selected !== null} onClose={() => { if (!link.isPending) setSelected(null) }} aria-labelledby="billing-link-title">
      <DialogTitle id="billing-link-title">Link organization</DialogTitle>
      <DialogContent>
        <Stack spacing={2}>
          <Typography>Link {selected?.name} to this billing account? There is currently no unlink or authority-transfer flow.</Typography>
          {link.error instanceof ApiError && link.error.status === 409
            ? <Alert severity="error">This organization is already linked to another billing account.</Alert>
            : link.error && <ErrorAlert error={link.error} />}
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button disabled={link.isPending} onClick={() => setSelected(null)}>Cancel</Button>
        <Button disabled={link.isPending || !selected} onClick={() => { if (selected) link.mutate(selected) }}>Confirm link</Button>
      </DialogActions>
    </Dialog>
  </Stack>
}
