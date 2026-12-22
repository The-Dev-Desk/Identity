import { Alert, Button, Checkbox, FormControlLabel, Paper, Stack, TextField, Typography } from '@mui/material'
import { useMutation, useQuery } from '@tanstack/react-query'
import { useRef, useState } from 'react'
import { ApiError, type ApiRequest } from '../../shared/api'
import { TransitionLoading } from '../../shared/TransitionLoading'
import { BillingError } from './BillingError'

type Attempt = { version: 1; accountId: string; organizationId: string; operationId: string; moduleCode: string; seats: number }
type Proposal = { operationId: string; sessionRecorded: boolean; items: { organizationId: string; moduleCode: string; seats: number }[] }
type Catalog = { moduleCodes: string[]; nextCursor: string | null }
type Saved = { attempt: Attempt | null; error: string | null }

const guid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i

function readSaved(key: string, accountId: string): Saved {
  try {
    const value = sessionStorage.getItem(key)
    if (value === null) return { attempt: null, error: null }
    const attempt: Attempt = JSON.parse(value)
    if (!attempt || attempt.version !== 1 || attempt.accountId !== accountId ||
      typeof attempt.organizationId !== 'string' || !attempt.organizationId ||
      typeof attempt.operationId !== 'string' || !guid.test(attempt.operationId) ||
      attempt.operationId === '00000000-0000-0000-0000-000000000000' ||
      typeof attempt.moduleCode !== 'string' || !attempt.moduleCode.trim() ||
      attempt.moduleCode !== attempt.moduleCode.trim() || attempt.moduleCode.length > 100 ||
      !Number.isInteger(attempt.seats) || attempt.seats < 1 || attempt.seats > 2147483647)
      return { attempt: null, error: 'The saved Checkout attempt is invalid. Do not start a new attempt; contact an operator.' }
    return { attempt, error: null }
  } catch {
    return { attempt: null, error: 'Checkout recovery storage is unavailable or invalid. Do not start a new attempt; contact an operator.' }
  }
}

async function readProposal(api: ApiRequest, accountId: string, signal?: AbortSignal): Promise<Proposal | null> {
  try {
    const proposal = await api<Proposal>(`/billing-accounts/${encodeURIComponent(accountId)}/checkout/proposal`, { signal })
    if (!proposal || typeof proposal.operationId !== 'string' || !guid.test(proposal.operationId) ||
      proposal.operationId === '00000000-0000-0000-0000-000000000000' ||
      typeof proposal.sessionRecorded !== 'boolean' || !Array.isArray(proposal.items) || proposal.items.length === 0 ||
      proposal.items.some((item) => !item || typeof item.organizationId !== 'string' || !guid.test(item.organizationId) ||
        item.organizationId === '00000000-0000-0000-0000-000000000000' ||
        typeof item.moduleCode !== 'string' || !item.moduleCode.trim() || item.moduleCode !== item.moduleCode.trim() ||
        item.moduleCode.length > 100 || !Number.isInteger(item.seats) || item.seats < 1 || item.seats > 2147483647))
      throw new Error('Invalid Checkout proposal response.')
    return proposal
  } catch (error) {
    if (error instanceof ApiError && error.status === 404) return null
    throw error
  }
}

function checkoutDestination(result: { reference: string; url: string }): string {
  if (!result || typeof result.reference !== 'string' || !/^cs_test_[a-z0-9_]+$/i.test(result.reference) ||
    typeof result.url !== 'string') throw new Error('Invalid Checkout response.')
  let url: URL
  try { url = new URL(result.url) } catch { throw new Error('Invalid Checkout destination.') }
  if (url.protocol !== 'https:' || url.hostname !== 'checkout.stripe.com' || url.username || url.password || url.port)
    throw new Error('Invalid Checkout destination.')
  return url.href
}

export function BillingCheckout({ billingApi, subject, accountId, organizationId }: {
  billingApi: ApiRequest; subject: string; accountId: string; organizationId: string
}) {
  const key = `billing-checkout:${JSON.stringify([subject, accountId])}`
  const recoveryKey = `billing-checkout-recovery:${JSON.stringify([subject, accountId])}`
  const [saved, setSaved] = useState<Saved>(() => readSaved(key, accountId))
  const [recoveryLock, setRecoveryLock] = useState<string | null>(() => {
    try {
      const value = sessionStorage.getItem(recoveryKey)
      return value === null || (guid.test(value) && value !== '00000000-0000-0000-0000-000000000000') ? value : 'unavailable'
    } catch { return 'unavailable' }
  })
  const [moduleCode, setModuleCode] = useState('')
  const [seats, setSeats] = useState('1')
  const [acknowledged, setAcknowledged] = useState(false)
  const [reviewedProposal, setReviewedProposal] = useState<string | null>(null)
  const [cursors, setCursors] = useState<(string | null)[]>([null])
  const cursor = cursors[cursors.length - 1]
  const starting = useRef(false)
  const resuming = useRef(false)
  const proposal = useQuery({
    queryKey: ['billing-checkout-proposal', subject, accountId],
    queryFn: ({ signal }) => readProposal(billingApi, accountId, signal),
    retry: false,
    gcTime: 0,
  })
  const status = useQuery({
    queryKey: ['billing-checkout-status', subject, accountId],
    queryFn: async ({ signal }) => {
      const result = await billingApi<{ status: string; paymentStatus: string }>(
        `/billing-accounts/${encodeURIComponent(accountId)}/checkout`, { signal })
      if (!result || !['open', 'complete', 'expired'].includes(result.status) ||
        !['paid', 'unpaid', 'no_payment_required'].includes(result.paymentStatus))
        throw new Error('Invalid Checkout status response.')
      return { status: result.status, paymentStatus: result.paymentStatus }
    },
    enabled: false,
    retry: false,
    gcTime: 0,
  })
  const catalog = useQuery({
    queryKey: ['billing-checkout-catalog', subject, accountId, cursor],
    queryFn: async ({ signal }) => {
      const params = new URLSearchParams()
      if (cursor) params.set('startingAfter', cursor)
      const result = await billingApi<Catalog>(`/billing-accounts/${encodeURIComponent(accountId)}/checkout/modules${cursor ? `?${params}` : ''}`, { signal })
      if (!result || !Array.isArray(result.moduleCodes) ||
        (result.nextCursor !== null && (typeof result.nextCursor !== 'string' || !result.nextCursor)) ||
        result.moduleCodes.some((code) => typeof code !== 'string' || !code.trim() || code !== code.trim() || code.length > 100))
        throw new Error('Invalid Checkout catalog response.')
      return result
    },
    enabled: proposal.isSuccess && proposal.data === null && !saved.attempt && !saved.error && !recoveryLock,
    retry: false,
    gcTime: 0,
  })
  const checkout = useMutation({
    mutationFn: async (attempt: Attempt) => {
      const current = await readProposal(billingApi, accountId)
      if (current && current.operationId.toLowerCase() !== attempt.operationId.toLowerCase())
        throw new Error('Another Checkout attempt is recorded. Do not start a new attempt; contact an operator.')
      const result = await billingApi<{ reference: string; url: string }>(`/billing-accounts/${encodeURIComponent(accountId)}/checkout`, {
        method: 'POST', idempotencyKey: attempt.operationId,
        body: { items: [{ organizationId: attempt.organizationId, moduleCode: attempt.moduleCode, seats: attempt.seats }] },
      })
      return checkoutDestination(result)
    },
    retry: false,
    gcTime: 0,
    onSettled: () => { starting.current = false },
  })
  const recovery = useMutation({
    mutationFn: async (reviewed: Proposal) => {
      const current = await readProposal(billingApi, accountId)
      if (!current || current.operationId.toLowerCase() !== reviewed.operationId.toLowerCase() ||
        current.sessionRecorded !== reviewed.sessionRecorded || JSON.stringify(current.items) !== JSON.stringify(reviewed.items))
        throw new Error('The recorded proposal changed or is unavailable. Refresh and review it again; do not start a new purchase.')
      const result = await billingApi<{ reference: string; url: string }>(
        `/billing-accounts/${encodeURIComponent(accountId)}/checkout/operations/${encodeURIComponent(reviewed.operationId)}/resume`,
        { method: 'POST' })
      return checkoutDestination(result)
    },
    retry: false,
    gcTime: 0,
    onSettled: () => { resuming.current = false },
  })
  const start = () => {
    if (starting.current) return
    let attempt = saved.attempt
    if (!attempt) {
      const count = Number(seats)
      if (!catalog.data?.moduleCodes.includes(moduleCode) || !Number.isInteger(count) || count < 1 || count > 2147483647 || !acknowledged)
        return
      try {
        if (sessionStorage.getItem(key) !== null) {
          setSaved({ attempt: null, error: 'A saved Checkout attempt already exists. Reload this page before continuing.' })
          return
        }
        attempt = { version: 1, accountId, organizationId, operationId: crypto.randomUUID(), moduleCode, seats: count }
        const serialized = JSON.stringify(attempt)
        sessionStorage.setItem(key, serialized)
        if (sessionStorage.getItem(key) !== serialized) throw new Error('Checkout attempt was not saved.')
        setSaved({ attempt, error: null })
      } catch {
        setSaved({ attempt: null, error: 'Unable to save the Checkout attempt. No Checkout request was sent.' })
        return
      }
    }
    starting.current = true
    checkout.mutate(attempt)
  }
  const mismatch = saved.attempt && saved.attempt.organizationId !== organizationId
  const otherProposal = proposal.data && (!saved.attempt ||
    proposal.data.operationId.toLowerCase() !== saved.attempt.operationId.toLowerCase())
  const recoveryMismatch = recoveryLock && (saved.attempt || !proposal.data || recoveryLock.toLowerCase() !== proposal.data.operationId.toLowerCase())
  const count = Number(seats)
  const valid = !!catalog.data?.moduleCodes.includes(moduleCode) && Number.isInteger(count) && count > 0 && count <= 2147483647

  return <Paper component="section" variant="outlined" sx={{ p: 2, width: '100%' }} aria-labelledby="billing-checkout-title">
    <Stack spacing={2} sx={{ alignItems: 'flex-start' }}>
      <Typography id="billing-checkout-title" component="h3" variant="h6">Initial Checkout</Typography>
      <Typography>This local experiment purchases one module for the selected organization. Prices are shown by Stripe, not this catalog.</Typography>
      <Alert severity="warning">A missing proposal or session does not prove that no Checkout exists. Do not start another purchase while an outcome is uncertain.</Alert>
      <Button disabled={status.isFetching} onClick={() => void status.refetch()}>Check recorded Checkout status</Button>
      {status.isFetching && <TransitionLoading label="Checking Checkout status" />}
      {status.error instanceof ApiError && status.error.status === 404
        ? <Alert severity="info">Recorded Checkout status is unavailable or the account is inaccessible. This does not prove that no provider session exists.</Alert>
        : status.error && <BillingError error={status.error} retry={() => void status.refetch()} />}
      {!status.error && status.data && <>
        <Typography>Stripe session status: {status.data.status}</Typography>
        <Typography>Stripe payment status: {status.data.paymentStatus}</Typography>
        <Typography color="text.secondary">These point-in-time statuses do not establish reconciliation or access.</Typography>
      </>}
      {saved.error && <Alert severity="error">{saved.error}</Alert>}
      {recoveryMismatch && <Alert severity="error">A previous recovery attempt cannot be matched to the current proposal. Contact an operator; do not start a new purchase.</Alert>}
      {proposal.isLoading && <TransitionLoading label="Checking Checkout" />}
      {proposal.error && <BillingError error={proposal.error} retry={() => void proposal.refetch()} />}
      {mismatch && <Alert severity="error">A saved attempt belongs to another organization. Return to it to retry the same attempt.</Alert>}
      {otherProposal && saved.attempt && <Alert severity="warning">A different Checkout attempt is recorded. Contact an operator; do not start a new attempt.</Alert>}
      {otherProposal && !saved.attempt && !saved.error && !recoveryMismatch && proposal.data && <>
        <Alert severity="warning">Review the recorded proposal before resuming. A missing provider session does not prove that none exists.</Alert>
        {proposal.data.items.map((item, index) => <Typography key={`${item.organizationId}:${item.moduleCode}:${index}`}>
          Organization {item.organizationId}: {item.moduleCode}, {item.seats} seats
        </Typography>)}
        <Typography>Provider session recorded: {proposal.data.sessionRecorded ? 'yes' : 'no'}. This is not proof of payment or access.</Typography>
        <FormControlLabel control={<Checkbox checked={reviewedProposal === JSON.stringify(proposal.data)}
          onChange={(event) => setReviewedProposal(event.target.checked ? JSON.stringify(proposal.data) : null)} />}
          label="I reviewed this recorded proposal and want to resume this same Checkout attempt." />
        {recovery.error && <Alert severity="error">Recovery failed or its outcome is uncertain. Refresh and review the proposal again; do not start a new purchase. {recovery.error instanceof Error ? recovery.error.message : ''}</Alert>}
        {recovery.error && <Button onClick={() => { recovery.reset(); setReviewedProposal(null); void proposal.refetch() }}>Refresh proposal</Button>}
        {recovery.data && <Button component="a" href={recovery.data} target="_blank" rel="noopener noreferrer" referrerPolicy="no-referrer">
          Open secure Stripe Checkout
        </Button>}
        {!recovery.data && !recovery.error && <Button disabled={reviewedProposal !== JSON.stringify(proposal.data) || recovery.isPending || proposal.isFetching}
          onClick={() => {
            if (!resuming.current && proposal.data && reviewedProposal === JSON.stringify(proposal.data)) {
              try {
                sessionStorage.setItem(recoveryKey, proposal.data.operationId)
                if (sessionStorage.getItem(recoveryKey) !== proposal.data.operationId) throw new Error('Recovery attempt was not saved.')
                setRecoveryLock(proposal.data.operationId)
              } catch {
                setRecoveryLock('unavailable')
                return
              }
              resuming.current = true
              recovery.mutate(proposal.data)
            }
          }}>Resume recorded Checkout</Button>}
      </>}
      {proposal.isSuccess && !saved.error && !mismatch && !otherProposal && !recoveryLock && <>
        {saved.attempt ? <>
          <Typography>Saved attempt: {saved.attempt.moduleCode}, {saved.attempt.seats} seats. Retry uses the same operation and parameters.</Typography>
          <Typography>If the outcome remains uncertain, do not create a replacement.</Typography>
        </> : <>
          {catalog.isLoading && <TransitionLoading label="Loading modules" />}
          {catalog.error && <BillingError error={catalog.error} retry={() => void catalog.refetch()} />}
          {catalog.data && <>
            <TextField select label="Module" value={moduleCode} onChange={(event) => setModuleCode(event.target.value)} slotProps={{ select: { native: true } }}>
              <option value="" />
              {catalog.data.moduleCodes.map((code) => <option key={code} value={code}>{code}</option>)}
            </TextField>
            <Stack direction="row" spacing={1}>
              {cursors.length > 1 && <Button onClick={() => { setModuleCode(''); setCursors((value) => value.slice(0, -1)) }}>Previous modules</Button>}
              {catalog.data.nextCursor && <Button onClick={() => { setModuleCode(''); setCursors((value) => [...value, catalog.data.nextCursor]) }}>Next modules</Button>}
            </Stack>
            <TextField label="Seats" type="number" value={seats} onChange={(event) => setSeats(event.target.value)}
              slotProps={{ htmlInput: { min: 1, max: 2147483647, step: 1 } }} />
            <FormControlLabel control={<Checkbox checked={acknowledged} onChange={(event) => setAcknowledged(event.target.checked)} />}
              label="I understand that a missing proposal does not rule out an existing or in-flight Checkout." />
          </>}
        </>}
        {checkout.error && <>
          <Alert severity="warning">The outcome may be uncertain. Only retry this same saved attempt; do not start a different purchase.</Alert>
          <BillingError error={checkout.error} retry={start} />
        </>}
        {checkout.data && <Button component="a" href={checkout.data} target="_blank" rel="noopener noreferrer" referrerPolicy="no-referrer">
          Open secure Stripe Checkout
        </Button>}
        {!checkout.data && !checkout.error && <Button disabled={checkout.isPending || (!saved.attempt && (!valid || !acknowledged))} onClick={start}>
          {saved.attempt ? 'Retry saved Checkout' : 'Create Checkout link'}
        </Button>}
      </>}
      <Typography color="text.secondary">Creating or opening a Checkout session does not establish payment or access.</Typography>
    </Stack>
  </Paper>
}
