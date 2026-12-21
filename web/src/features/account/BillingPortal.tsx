import { Alert, Button, Dialog, DialogActions, DialogContent, DialogTitle, Stack, Typography } from '@mui/material'
import { useMutation } from '@tanstack/react-query'
import { useId, useRef, useState } from 'react'
import { type ApiRequest } from '../../shared/api'
import { ErrorAlert } from '../../shared/ErrorAlert'

type PortalAction =
  | { kind: 'payment' }
  | { kind: 'cancellation'; subscriptionReference: string; subscriptionNumber: number }

export function BillingPortal({ billingApi, accountId, action }: { billingApi: ApiRequest; accountId: string; action: PortalAction }) {
  const [open, setOpen] = useState(false)
  const titleId = useId()
  const starting = useRef(false)
  const cancellation = action.kind === 'cancellation'
  const session = useMutation({
    mutationFn: async () => {
      const base = `/billing-accounts/${encodeURIComponent(accountId)}`
      const path = action.kind === 'payment' ? `${base}/payment-method-session`
        : `${base}/subscriptions/${encodeURIComponent(action.subscriptionReference)}/cancellation-session`
      const result = await billingApi<{ reference: string; url: string }>(path, { method: 'POST' })
      if (!result || typeof result.reference !== 'string' || !result.reference || typeof result.url !== 'string')
        throw new Error('Invalid portal response.')
      let url: URL
      try { url = new URL(result.url) } catch { throw new Error('Invalid portal destination.') }
      if (url.protocol !== 'https:' || url.hostname !== 'billing.stripe.com' || url.username || url.password || url.port)
        throw new Error('Invalid portal destination.')
      return url.href
    },
    retry: false,
    gcTime: 0,
    onSettled: () => { starting.current = false },
  })
  const create = () => {
    if (starting.current) return
    starting.current = true
    session.mutate()
  }
  const close = () => {
    if (session.isPending) return
    setOpen(false)
    session.reset()
  }
  return <>
    <Button onClick={() => setOpen(true)} aria-label={action.kind === 'cancellation' ? `Review cancellation for subscription ${action.subscriptionNumber}` : undefined}>
      {cancellation ? 'Review cancellation' : 'Update payment method'}
    </Button>
    <Dialog open={open} onClose={close} aria-labelledby={titleId}>
      <DialogTitle id={titleId}>{cancellation ? 'Review subscription cancellation' : 'Update payment method'}</DialogTitle>
      <DialogContent>
        <Stack spacing={2}>
          <Typography>{cancellation
            ? 'This flow concerns the entire subscription, including all organizations and modules billed through it. Creating a link does not cancel it.'
            : 'This opens a Stripe-hosted payment-method update. Creating a link does not mean a payment method was updated or an invoice was paid.'}</Typography>
          {session.error && <>
            <Alert severity="warning">A link may have been created even if the request failed. Retrying creates a new link.</Alert>
            <ErrorAlert error={session.error} />
          </>}
          {session.data && <Button component="a" href={session.data} target="_blank" rel="noopener noreferrer" referrerPolicy="no-referrer">
            Open secure Stripe portal
          </Button>}
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button disabled={session.isPending} onClick={close}>Close</Button>
        {!session.data && <Button disabled={session.isPending} onClick={create}>
          {session.error ? 'Create a new link' : 'Create portal link'}
        </Button>}
      </DialogActions>
    </Dialog>
  </>
}
