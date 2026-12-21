import { Alert, Button, Dialog, DialogActions, DialogContent, DialogTitle, Paper, Stack, Typography } from '@mui/material'
import { useMutation, useQuery } from '@tanstack/react-query'
import { useState } from 'react'
import { ApiError, type ApiRequest, type Organization } from '../../shared/api'
import { TransitionLoading } from '../../shared/TransitionLoading'
import { BillingError } from './BillingError'
import { BillingInvoices } from './BillingInvoices'
import { BillingPortal } from './BillingPortal'
import { BillingOrganizationLinks } from './BillingOrganizationLinks'
import { BillingCheckout } from './BillingCheckout'
import { useBillingOrganizations } from './useBillingOrganizations'

type Account = { id: string }
type Subscription = { reference: string; status: string; cancelAtPeriodEnd: boolean; itemsHaveMore: boolean; hasPendingUpdate: boolean | null }
type SubscriptionPage = { subscriptions: Subscription[]; nextCursor: string | null }

export function BillingSubscriptions({ api, billingApi, subject }: { api: ApiRequest; billingApi: ApiRequest; subject: string }) {
  const [cursors, setCursors] = useState<(string | null)[]>([null])
  const [selected, setSelected] = useState<Organization | null>(null)
  const cursor = cursors[cursors.length - 1]
  const organizations = useBillingOrganizations(api, subject, cursor)

  if (organizations.isLoading) return <TransitionLoading label="Loading organizations" />
  if (organizations.error) return <BillingError error={organizations.error} retry={() => void organizations.refetch()} />
  if (!organizations.data) return <Alert severity="error">Unable to load organizations.</Alert>
  const owners = organizations.data.items.filter((organization) => organization.role === 'Owner')
  return <Stack spacing={2} sx={{ alignItems: 'flex-start', width: '100%' }}>
    <Typography>Select an organization you own to view its subscriptions.</Typography>
    {owners.length === 0 && <Typography>No organizations you own on this page.</Typography>}
    {owners.map((organization) => <Button key={organization.id} variant={selected?.id === organization.id ? 'contained' : 'outlined'}
      aria-pressed={selected?.id === organization.id} onClick={() => setSelected(organization)}>{organization.name}</Button>)}
    <Stack direction="row" spacing={1}>
      {cursors.length > 1 && <Button onClick={() => { setSelected(null); setCursors((value) => value.slice(0, -1)) }}>Previous organizations</Button>}
      {organizations.data.nextCursor && <Button onClick={() => {
        setSelected(null)
        setCursors((value) => [...value, organizations.data.nextCursor])
      }}>Next organizations</Button>}
    </Stack>
    {selected && <BillingDetails key={selected.id} api={api} billingApi={billingApi} subject={subject} organization={selected} />}
  </Stack>
}

function BillingDetails({ api, billingApi, subject, organization }: { api: ApiRequest; billingApi: ApiRequest; subject: string; organization: Organization }) {
  const [cursors, setCursors] = useState<(string | null)[]>([null])
  const [setupOpen, setSetupOpen] = useState(false)
  const [invoicesOpen, setInvoicesOpen] = useState(false)
  const [checkoutOpen, setCheckoutOpen] = useState(false)
  const cursor = cursors[cursors.length - 1]
  const account = useQuery({
    queryKey: ['billing-account', subject, organization.id],
    queryFn: async ({ signal }) => {
      const result = await billingApi<Account>(`/billing-accounts/by-organization/${encodeURIComponent(organization.id)}`, { signal })
      if (!result || typeof result.id !== 'string' || !result.id) throw new Error('Invalid billing account response.')
      return result
    },
    retry: false,
    gcTime: 0,
  })
  const setup = useMutation({
    mutationFn: async () => {
      const result = await billingApi<Account & { authorityOrganizationId: string }>('/billing-accounts', {
        method: 'POST', body: { organizationId: organization.id },
      })
      if (!result || typeof result.id !== 'string' || !result.id ||
        typeof result.authorityOrganizationId !== 'string' ||
        result.authorityOrganizationId.toLowerCase() !== organization.id.toLowerCase())
        throw new Error('Invalid billing account response. Retry setup for the same organization.')
      return result
    },
    retry: false,
    onSuccess: async () => {
      setSetupOpen(false)
      await account.refetch()
    },
  })
  const subscriptions = useQuery({
    queryKey: ['billing-subscriptions', subject, organization.id, account.data?.id, cursor],
    queryFn: async ({ signal }) => {
      if (!account.data) throw new Error('Billing account is unavailable.')
      const params = new URLSearchParams()
      if (cursor) params.set('startingAfter', cursor)
      const result = await billingApi<SubscriptionPage>(`/billing-accounts/${encodeURIComponent(account.data.id)}/subscriptions${cursor ? `?${params}` : ''}`, { signal })
      if (!result || !Array.isArray(result.subscriptions) ||
        (result.nextCursor !== null && (typeof result.nextCursor !== 'string' || !result.nextCursor)) ||
        result.subscriptions.some((item) => !item || typeof item.reference !== 'string' || !item.reference ||
          typeof item.status !== 'string' || !item.status || typeof item.cancelAtPeriodEnd !== 'boolean' ||
          typeof item.itemsHaveMore !== 'boolean' || ![true, false, null].includes(item.hasPendingUpdate)))
        throw new Error('Invalid subscription response.')
      return result
    },
    enabled: account.isSuccess && !account.error,
    retry: false,
    gcTime: 0,
  })

  return <Paper component="section" variant="outlined" sx={{ p: 2, width: '100%' }}>
    <Stack spacing={2} sx={{ alignItems: 'flex-start' }}>
      <Typography component="h2" variant="h6">{organization.name}</Typography>
      {(account.isLoading || (account.isSuccess && subscriptions.isLoading)) && <TransitionLoading label="Loading subscriptions" />}
      {account.error instanceof ApiError && account.error.status === 404
        ? <><Alert severity="info">A billing account was not found or is not accessible. Billing may also be unavailable.</Alert>
          <Stack direction="row" spacing={1}>
            <Button onClick={() => void account.refetch()}>Try again</Button>
            <Button onClick={() => { setup.reset(); setSetupOpen(true) }}>Set up billing account</Button>
          </Stack></>
        : account.error && <BillingError error={account.error} retry={() => void account.refetch()} />}
      <Dialog open={setupOpen} onClose={() => { if (!setup.isPending) setSetupOpen(false) }} aria-labelledby="billing-setup-title">
        <DialogTitle id="billing-setup-title">Set up billing account</DialogTitle>
        <DialogContent>
          <Stack spacing={2}>
            <Typography>This makes {organization.name} the authority organization for a billing account. It does not purchase a subscription.</Typography>
            <Typography>If the organization is already linked to another account, setup may be rejected. Billing checks your current authority.</Typography>
            {setup.error instanceof ApiError && setup.error.status === 409
              ? <Alert severity="error">This organization may already be linked to another billing account.</Alert>
              : setup.error && <BillingError error={setup.error} retry={() => setup.mutate()} />}
          </Stack>
        </DialogContent>
        <DialogActions>
          <Button disabled={setup.isPending} onClick={() => setSetupOpen(false)}>Cancel</Button>
          <Button disabled={setup.isPending} onClick={() => setup.mutate()}>Confirm setup</Button>
        </DialogActions>
      </Dialog>
      {!account.error && subscriptions.error instanceof ApiError && subscriptions.error.problemType === 'urn:billing:errors:customer-not-ready'
        ? <><Alert severity="info">The payment customer is not ready yet.</Alert>
          <Button onClick={() => void subscriptions.refetch()}>Try again</Button></>
        : !account.error && subscriptions.error instanceof ApiError && subscriptions.error.status === 404
          ? <><Alert severity="info">Subscriptions are unavailable or the billing account is no longer accessible.</Alert>
            <Button onClick={() => void subscriptions.refetch()}>Try again</Button></>
          : !account.error && subscriptions.error && <BillingError error={subscriptions.error} retry={() => void subscriptions.refetch()} />}
      {!account.error && account.data && !subscriptions.error && subscriptions.data && <>
        <Typography color="text.secondary">These provider statuses do not confirm payment or access.</Typography>
        {subscriptions.data.subscriptions.length === 0 && <Typography>No subscriptions on this page.</Typography>}
        {subscriptions.data.subscriptions.map((subscription, index) => <Paper key={subscription.reference} variant="outlined" sx={{ p: 2 }}>
          <Typography>Status: {subscription.status}</Typography>
          {subscription.cancelAtPeriodEnd && <Typography>Cancellation is scheduled for the end of the billing period.</Typography>}
          {subscription.hasPendingUpdate === true && <Typography>An update is pending.</Typography>}
          {subscription.hasPendingUpdate === null && <Typography>Update status is unavailable.</Typography>}
          {subscription.itemsHaveMore && <Typography>Additional subscription items are not shown.</Typography>}
          {!['canceled', 'incomplete_expired'].includes(subscription.status) && <BillingPortal key={account.data.id} billingApi={billingApi}
            accountId={account.data.id} action={{ kind: 'cancellation', subscriptionReference: subscription.reference, subscriptionNumber: index + 1 }} />}
        </Paper>)}
        <Stack direction="row" spacing={1}>
          {cursors.length > 1 && <Button onClick={() => setCursors((value) => value.slice(0, -1))}>Previous subscriptions</Button>}
          {subscriptions.data.nextCursor && <Button onClick={() => setCursors((value) => [...value, subscriptions.data.nextCursor])}>Next subscriptions</Button>}
        </Stack>
      </>}
      {!account.error && account.data && <>
        <BillingOrganizationLinks key={`links:${account.data.id}`} api={api} billingApi={billingApi} subject={subject}
          accountId={account.data.id} selectedOrganizationId={organization.id} />
        <Button onClick={() => setCheckoutOpen((value) => !value)}>{checkoutOpen ? 'Hide Checkout' : 'Initial Checkout'}</Button>
        {checkoutOpen && <BillingCheckout key={`checkout:${subject}:${account.data.id}:${organization.id}`} billingApi={billingApi}
          subject={subject} accountId={account.data.id} organizationId={organization.id} />}
        <BillingPortal key={`payment:${account.data.id}`} billingApi={billingApi} accountId={account.data.id} action={{ kind: 'payment' }} />
        <Button onClick={() => setInvoicesOpen((value) => !value)}>{invoicesOpen ? 'Hide invoices' : 'View invoices'}</Button>
        {invoicesOpen && <BillingInvoices key={`invoices:${account.data.id}`} billingApi={billingApi} subject={subject} accountId={account.data.id} />}
      </>}
    </Stack>
  </Paper>
}
