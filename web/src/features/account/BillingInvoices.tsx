import { Alert, Button, Paper, Stack, Typography } from '@mui/material'
import { useQuery } from '@tanstack/react-query'
import { useState } from 'react'
import { ApiError, type ApiRequest } from '../../shared/api'
import { TransitionLoading } from '../../shared/TransitionLoading'
import { BillingError } from './BillingError'

type Invoice = { reference: string; number: string | null; status: string; currency: string; amountDue: number; amountPaid: number }
type InvoicePage = { invoices: Invoice[]; nextCursor: string | null }

export function BillingInvoices({ billingApi, subject, accountId }: { billingApi: ApiRequest; subject: string; accountId: string }) {
  const [cursors, setCursors] = useState<(string | null)[]>([null])
  const cursor = cursors[cursors.length - 1]
  const invoices = useQuery({
    queryKey: ['billing-invoices', subject, accountId, cursor],
    queryFn: async ({ signal }) => {
      const params = new URLSearchParams()
      if (cursor) params.set('startingAfter', cursor)
      const result = await billingApi<InvoicePage>(`/billing-accounts/${encodeURIComponent(accountId)}/invoices${cursor ? `?${params}` : ''}`, { signal })
      if (!result || !Array.isArray(result.invoices) ||
        (result.nextCursor !== null && (typeof result.nextCursor !== 'string' || !result.nextCursor)) ||
        result.invoices.some((invoice) => !invoice || typeof invoice.reference !== 'string' || !invoice.reference ||
          (invoice.number !== null && typeof invoice.number !== 'string') ||
          typeof invoice.status !== 'string' || !invoice.status ||
          typeof invoice.currency !== 'string' || !/^[a-z]{3}$/i.test(invoice.currency) ||
          !Number.isSafeInteger(invoice.amountDue) || !Number.isSafeInteger(invoice.amountPaid)))
        throw new Error('Invalid invoice response.')
      return result
    },
    retry: false,
    gcTime: 0,
  })

  return <Paper component="section" variant="outlined" sx={{ p: 2, width: '100%' }} aria-labelledby="billing-invoices-title">
    <Stack spacing={2} sx={{ alignItems: 'flex-start' }}>
      <Typography id="billing-invoices-title" component="h3" variant="h6">Invoices</Typography>
      {invoices.isLoading && <TransitionLoading label="Loading invoices" />}
      {invoices.error instanceof ApiError && invoices.error.problemType === 'urn:billing:errors:customer-not-ready'
        ? <><Alert severity="info">The payment customer is not ready yet.</Alert>
          <Button onClick={() => void invoices.refetch()}>Try again</Button></>
        : invoices.error instanceof ApiError && invoices.error.status === 404
          ? <><Alert severity="info">Invoices are unavailable or the billing account is no longer accessible.</Alert>
            <Button onClick={() => void invoices.refetch()}>Try again</Button></>
          : invoices.error && <BillingError error={invoices.error} retry={() => void invoices.refetch()} />}
      {!invoices.error && invoices.data && <>
        <Typography color="text.secondary">Amounts are shown in the currency's smallest unit. Invoice status does not establish access.</Typography>
        {invoices.data.invoices.length === 0 && <Typography>No invoices on this page.</Typography>}
        {invoices.data.invoices.map((invoice) => <Paper key={invoice.reference} variant="outlined" sx={{ p: 2 }}>
          <Typography>{invoice.number ? `Invoice ${invoice.number}` : 'Invoice without a number'}</Typography>
          <Typography>Status: {invoice.status}</Typography>
          <Typography>Amount due: {invoice.amountDue.toLocaleString()} {invoice.currency.toUpperCase()} smallest units</Typography>
          <Typography>Amount paid: {invoice.amountPaid.toLocaleString()} {invoice.currency.toUpperCase()} smallest units</Typography>
        </Paper>)}
        <Stack direction="row" spacing={1}>
          {cursors.length > 1 && <Button onClick={() => setCursors((value) => value.slice(0, -1))}>Previous invoices</Button>}
          {invoices.data.nextCursor && <Button onClick={() => setCursors((value) => [...value, invoices.data.nextCursor])}>Next invoices</Button>}
        </Stack>
      </>}
    </Stack>
  </Paper>
}
