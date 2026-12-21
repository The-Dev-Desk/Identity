// @vitest-environment jsdom
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import axe from 'axe-core'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, expect, it, vi } from 'vitest'
import { ApiError, type ApiRequest } from '../../shared/api'
import { MemberTable, OrganizationAdministration } from './OrganizationAdministration'

vi.mock('@auth0/auth0-react', () => ({ useAuth0: () => ({}) }))
afterEach(() => { cleanup(); sessionStorage.clear(); vi.unstubAllGlobals() })

const permissions = ['organization.write', 'membership.read', 'membership.write', 'user.write', 'user.delete', 'invitation.read', 'invitation.write', 'audit.read']
const roles = [{ id: 'owner', code: 'Owner', permissions }, { id: 'user', code: 'User', permissions: [] }, { id: 'admin', code: 'Admin', permissions: [] }]
const users = [{ id: 'user-1', displayName: 'Alex', email: 'alex@example.test', status: 'active', version: 3 }]
const organization = { id: 'org', name: 'Example', membershipId: 'owner-member', role: 'Owner' }

function setup(grants = permissions, mutationError?: ApiError, roleCatalog = roles, currentRole = 'Owner') {
  const mockApi = vi.fn(async (path: string, options?: Parameters<ApiRequest>[1]) => {
    if (options?.method) {
      if (mutationError) throw mutationError
      return {}
    }
    if (path === '/organizations/org') return { id: 'org', name: 'Example', version: 2, description: null }
    if (path.startsWith('/users?')) return { items: users, nextCursor: null }
    if (path.startsWith('/memberships?')) return { items: [{ id: 'member-1', userId: 'user-1', role: 'User', isActive: true, version: 3 }], nextCursor: null }
    if (path.startsWith('/invitations?')) return {
      items: path.includes('view=history')
        ? [
            { id: 'invite-1', email: 'invited@example.test', role: 'Member', status: 'accepted', expiresAt: '2099-01-01T00:00:00Z', version: 5 },
            { id: 'invite-2', email: 'expired@example.test', role: 'User', status: 'expired', expiresAt: '2020-01-01T00:00:00Z', version: 1 },
            { id: 'invite-3', email: 'revoked@example.test', role: 'User', status: 'revoked', expiresAt: '2099-01-01T00:00:00Z', version: 1 },
          ]
        : [{ id: 'invite-1', email: 'invited@example.test', role: 'Member', status: 'pending', expiresAt: '2099-01-01T00:00:00Z', version: 5 }],
      nextCursor: null,
    }
    if (path.startsWith('/audit-records?')) return { items: [
      { id: 'audit-1', action: 'membership.removed', actorType: 'user', actorId: 'actor', targetType: 'membership', targetId: 'target', occurredAt: '2026-01-01T00:00:00Z', reason: null },
      { id: 'audit-2', action: 'future.event', actorType: 'system', actorId: 'worker', targetType: 'organization', targetId: 'org', occurredAt: '2026-01-01T00:00:00Z', reason: null },
    ], nextCursor: null }
    throw new Error(`Unexpected request: ${path}`)
  })
  const api: ApiRequest = async <T,>(path: string, options?: Parameters<ApiRequest>[1]) => await mockApi(path, options) as T
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  render(
    <QueryClientProvider client={client}>
      <MemoryRouter>
        <MemberTable api={api} subject="subject" organization={{ ...organization, role: currentRole }} users={users} roles={roleCatalog} permissions={grants} />
        {(['settings', 'invitations', 'activity'] as const).map((section) => (
          <OrganizationAdministration key={section} api={api} subject="subject" organization={{ ...organization, role: currentRole }} users={users} roles={roleCatalog}
            permissions={grants} invitationsEnabled section={section} />
        ))}
      </MemoryRouter>
    </QueryClientProvider>,
  )
  return mockApi
}

it('renames and transfers ownership with resource versions and confirmation', async () => {
  const api = setup()
  fireEvent.change(await screen.findByRole('textbox', { name: 'Organization name' }), { target: { value: 'New name' } })
  fireEvent.click(screen.getByRole('button', { name: 'Save organization details' }))
  await waitFor(() => expect(api).toHaveBeenCalledWith('/organizations/org', expect.objectContaining({
    method: 'PATCH', tenantId: 'org', expectedVersion: 2, body: { name: 'New name', description: '' },
  })))
  await waitFor(() => expect(screen.getByRole('button', { name: 'Transfer ownership' }).hasAttribute('disabled')).toBe(false))
  fireEvent.click(screen.getByRole('button', { name: 'Transfer ownership' }))
  const dialog = screen.getByRole('dialog', { name: 'Transfer ownership' })
  expect(within(dialog).getByText(/your role becomes Admin/)).toBeTruthy()
  expect(within(dialog).getByRole('combobox', { name: /Find a new owner by email/ }).hasAttribute('required')).toBe(true)
  expect(within(dialog).getByRole('textbox', { name: /Transfer reason/ }).hasAttribute('required')).toBe(true)
  expect(within(dialog).getByRole('button', { name: 'Transfer ownership' }).hasAttribute('disabled')).toBe(true)
  fireEvent.change(within(dialog).getByRole('combobox', { name: 'Find a new owner by email' }), { target: { value: 'alex' } })
  fireEvent.click(await screen.findByRole('option', { name: 'alex@example.test' }))
  fireEvent.change(screen.getByRole('textbox', { name: 'Transfer reason' }), { target: { value: 'New administrator' } })
  expect(api).not.toHaveBeenCalledWith('/organizations/org/ownership-transfers', expect.anything())
  fireEvent.click(within(dialog).getByRole('button', { name: 'Transfer ownership' }))
  await waitFor(() => expect(api).toHaveBeenCalledWith('/organizations/org/ownership-transfers', expect.objectContaining({
    method: 'POST', expectedVersion: 2, body: { newOwnerUserId: 'user-1', reason: 'New administrator' },
  })))
}, 15000)

it('updates the description without changing the organization name', async () => {
  const api = setup()
  fireEvent.change(await screen.findByRole('textbox', { name: 'Description (optional)' }), { target: { value: 'Our work' } })
  fireEvent.click(screen.getByRole('button', { name: 'Save organization details' }))
  await waitFor(() => expect(api).toHaveBeenCalledWith('/organizations/org', expect.objectContaining({
    method: 'PATCH', tenantId: 'org', expectedVersion: 2, body: { name: 'Example', description: 'Our work' },
  })))
  const confirmation = (await screen.findByText('Changes saved.')).closest<HTMLElement>('[role="alert"]')!
  fireEvent.click(within(confirmation).getByRole('button', { name: 'Close' }))
  await waitFor(() => expect(screen.queryByText('Changes saved.')).toBeNull())
})

it('allows cancelling a transfer and shows transfer errors inside the dialog', async () => {
  const api = setup(permissions, new ApiError(412, 'urn:identity:errors:precondition-failed', 'Resource version changed'))
  fireEvent.click(await screen.findByRole('button', { name: 'Transfer ownership' }))
  let dialog = screen.getByRole('dialog', { name: 'Transfer ownership' })
  fireEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }))
  await waitFor(() => expect(screen.queryByRole('dialog', { name: 'Transfer ownership' })).toBeNull())
  expect(api).not.toHaveBeenCalledWith('/organizations/org/ownership-transfers', expect.anything())
  fireEvent.click(screen.getByRole('button', { name: 'Transfer ownership' }))
  dialog = screen.getByRole('dialog', { name: 'Transfer ownership' })
  fireEvent.change(within(dialog).getByRole('combobox', { name: 'Find a new owner by email' }), { target: { value: 'alex' } })
  fireEvent.click(await screen.findByRole('option', { name: 'alex@example.test' }))
  fireEvent.change(within(dialog).getByRole('textbox', { name: 'Transfer reason' }), { target: { value: 'New administrator' } })
  fireEvent.click(within(dialog).getByRole('button', { name: 'Transfer ownership' }))
  expect(await within(dialog).findByText(/information has changed.*Refresh the page/)).toBeTruthy()
})

it('searches owner candidates after typing pauses without a search button', async () => {
  const api = setup()
  fireEvent.click(await screen.findByRole('button', { name: 'Transfer ownership' }))
  const dialog = screen.getByRole('dialog', { name: 'Transfer ownership' })
  fireEvent.change(within(dialog).getByRole('combobox', { name: 'Find a new owner by email' }), { target: { value: 'ale' } })
  fireEvent.change(within(dialog).getByRole('combobox', { name: 'Find a new owner by email' }), { target: { value: 'alex' } })
  const searchField = within(dialog).getByRole('combobox', { name: 'Find a new owner by email' }).closest<HTMLElement>('.MuiFormControl-root')!
  expect(within(searchField).getByRole('status').textContent).toBe('Loading owner candidates')
  expect(within(dialog).queryByRole('button', { name: 'Search' })).toBeNull()
  expect(api).not.toHaveBeenCalledWith('/users?pageSize=25&sort=email&search=ale', expect.anything())
  await waitFor(() => expect(api).toHaveBeenCalledWith('/users?pageSize=25&sort=email&search=alex', expect.objectContaining({ tenantId: 'org', signal: expect.any(AbortSignal) })))
  expect(await screen.findByRole('option', { name: 'alex@example.test' })).toBeTruthy()
  await waitFor(() => expect(within(searchField).getByRole('status').textContent).toBe(''))
  expect((await axe.run(document.body, { rules: { 'color-contrast': { enabled: false }, region: { enabled: false } } })).violations).toEqual([])
  const input = within(dialog).getByRole('combobox', { name: 'Find a new owner by email' })
  fireEvent.keyDown(input, { key: 'ArrowDown' })
  fireEvent.keyDown(input, { key: 'Enter' })
  expect((input as HTMLInputElement).value).toBe('alex@example.test')
  fireEvent.change(input, { target: { value: 'bet' } })
  await waitFor(() => expect(api).toHaveBeenCalledWith('/users?pageSize=25&sort=email&search=bet', expect.objectContaining({ tenantId: 'org' })))
  fireEvent.change(input, { target: { value: 'alex' } })
  await screen.findByRole('option', { name: 'alex@example.test' })
  expect(api.mock.calls.filter(([path]) => path === '/users?pageSize=25&sort=email&search=alex')).toHaveLength(1)
})

it('updates a member role using the membership version without offering name editing', async () => {
  const api = setup()
  expect(screen.queryByRole('button', { name: 'Edit name' })).toBeNull()
  fireEvent.click(await screen.findByRole('button', { name: 'Edit role for alex@example.test' }))
  fireEvent.mouseDown(await screen.findByRole('combobox', { name: 'Role for alex@example.test' }))
  expect(screen.queryByRole('option', { name: 'Owner' })).toBeNull()
  fireEvent.click(screen.getByRole('option', { name: 'Admin' }))
  fireEvent.click(screen.getByRole('button', { name: 'Change role' }))
  await waitFor(() => expect(api).toHaveBeenCalledWith('/memberships/member-1', expect.objectContaining({
    method: 'PATCH', expectedVersion: 3, body: { roleCode: 'Admin' },
  })))
})

it('confirms removal and explains owner protection', async () => {
  const api = setup(permissions, new ApiError(409, 'urn:identity:errors:membership-protected', 'Membership cannot be removed'))
  fireEvent.click(await screen.findByRole('button', { name: 'Remove alex@example.test' }))
  expect(api).not.toHaveBeenCalledWith('/memberships/member-1', expect.anything())
  fireEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Remove member' }))
  await waitFor(() => expect(api).toHaveBeenCalledWith('/memberships/member-1', expect.objectContaining({
    method: 'DELETE', tenantId: 'org', expectedVersion: 3,
  })))
  expect(await screen.findByText(/organization owner cannot be removed/)).toBeTruthy()
})

it('lists audit events and confirms invitation revocation', async () => {
  const api = setup()
  expect(await screen.findByText('Membership removed')).toBeTruthy()
  expect(screen.queryByText('Dates use your local time.')).toBeNull()
  expect(api).toHaveBeenCalledWith('/audit-records?pageSize=25&sort=recent', expect.objectContaining({ tenantId: 'org', signal: expect.any(AbortSignal) }))
  expect(screen.getByText('future.event', { selector: 'span' })).toBeTruthy()
  const member = screen.getByText('Membership removed').closest('li')!
  const timestamp = member.querySelector('time')!
  const instant = new Date('2026-01-01T00:00:00Z')
  const timeZone = new Intl.DateTimeFormat(undefined, { timeZoneName: 'short' }).formatToParts(instant)
    .find((part) => part.type === 'timeZoneName')!.value
  expect(timestamp.dateTime).toBe('2026-01-01T00:00:00Z')
  expect(timestamp.textContent).toContain(timeZone)
  const summary = within(member).getByText('Technical details')
  const details = summary.closest('details')!
  const userId = within(member).getByLabelText('User ID: actor')
  expect(details.open).toBe(false)
  expect(details.contains(userId)).toBe(true)
  expect(details.contains(within(member).getByLabelText('Membership ID: target'))).toBe(true)
  fireEvent.click(summary)
  expect(details.open).toBe(true)
  expect(within(details).getByText('Event')).toBeTruthy()
  expect(within(details).getByText('membership.removed')).toBeTruthy()
  expect(within(details).getByText('By (user ID)')).toBeTruthy()
  expect(within(details).getByLabelText('Membership ID: target')).toBeTruthy()
  expect(within(member).getByLabelText('User ID: actor')).toBe(userId)
  fireEvent.click(summary)
  expect(details.open).toBe(false)
  expect(within(member).getByLabelText('User ID: actor')).toBe(userId)
  fireEvent.click(await screen.findByRole('button', { name: 'Revoke invited@example.test' }))
  fireEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Revoke invitation' }))
  await waitFor(() => expect(api).toHaveBeenCalledWith('/invitations/invite-1/revoke', expect.objectContaining({
    method: 'POST', tenantId: 'org', expectedVersion: 5,
  })))
  expect(await screen.findByText('Invitation revoked.')).toBeTruthy()
  fireEvent.click(await screen.findByRole('button', { name: 'History' }))
  expect(screen.queryByText('Invitation revoked.')).toBeNull()
  fireEvent.click(screen.getByRole('button', { name: 'Pending' }))
  expect(screen.queryByText('Invitation revoked.')).toBeNull()
})

it('clears the resend confirmation when changing invitation views', async () => {
  setup()
  fireEvent.click(await screen.findByRole('button', { name: 'Resend invited@example.test' }))
  fireEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Resend invitation' }))
  expect(await screen.findByText('Replacement invitation queued. Email delivery is not guaranteed.')).toBeTruthy()
  fireEvent.click(await screen.findByRole('button', { name: 'History' }))
  expect(screen.queryByText('Replacement invitation queued. Email delivery is not guaranteed.')).toBeNull()
  fireEvent.click(screen.getByRole('button', { name: 'Pending' }))
  expect(screen.queryByText('Replacement invitation queued. Email delivery is not guaranteed.')).toBeNull()
})

it('keeps revocation errors visible when changing invitation views', async () => {
  setup(permissions, new ApiError(500, undefined, 'Unable to revoke invitation'))
  fireEvent.click(await screen.findByRole('button', { name: 'Revoke invited@example.test' }))
  fireEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Revoke invitation' }))
  expect(await screen.findByText('Unable to revoke invitation')).toBeTruthy()
  fireEvent.click(await screen.findByRole('button', { name: 'History' }))
  expect(screen.getByText('Unable to revoke invitation')).toBeTruthy()
})

it('does not show a late revocation confirmation after changing views', async () => {
  const api = setup()
  const original = api.getMockImplementation()!
  let finish: (() => void) | undefined
  api.mockImplementation((path, options) => path.endsWith('/revoke')
    ? new Promise(resolve => { finish = () => resolve({}) })
    : original(path, options))
  fireEvent.click(await screen.findByRole('button', { name: 'Revoke invited@example.test' }))
  fireEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Revoke invitation' }))
  await waitFor(() => expect(finish).toBeDefined())
  fireEvent.click(await screen.findByRole('button', { name: 'History' }))
  await act(async () => { finish!() })
  expect(screen.queryByText('Invitation revoked.')).toBeNull()
  fireEvent.click(screen.getByRole('button', { name: 'Pending' }))
  await waitFor(() => expect(screen.getByRole('button', { name: 'Revoke invited@example.test' }).hasAttribute('disabled')).toBe(false))
  expect(screen.queryByText('Invitation revoked.')).toBeNull()
})

it('shows available people, system actions, and unavailable people in activity summaries', async () => {
  const api: ApiRequest = async <T,>() => ({ items: [
    { id: 'one', action: 'membership.created', actorType: 'user', actorId: 'actor', actorEmail: 'owner@example.test',
      targetType: 'membership', targetId: 'member', affectedEmail: 'member@example.test', occurredAt: '2026-01-01T00:00:00Z', reason: null },
    { id: 'two', action: 'invitation.expired', actorType: 'system', actorId: 'maintenance', actorEmail: null,
      targetType: 'invitation', targetId: 'invite', affectedEmail: null, occurredAt: '2026-01-01T00:00:00Z', reason: null },
    { id: 'three', action: 'organization.created', actorType: 'user', actorId: 'unknown',
      targetType: 'organization', targetId: 'org', occurredAt: '2026-01-01T00:00:00Z', reason: null },
    { id: 'four', action: 'organization.ownership_transferred', actorType: 'user', actorId: 'actor', actorEmail: 'owner@example.test',
      targetType: 'organization', targetId: 'org', affectedEmail: 'new-owner@example.test', occurredAt: '2026-01-01T00:00:00Z', reason: null },
    { id: 'five', action: 'user.created', actorType: 'user', actorId: 'actor', actorEmail: 'owner@example.test',
      targetType: 'user', targetId: 'user-1', affectedEmail: 'member@example.test', occurredAt: '2026-01-01T00:00:00Z', reason: null },
  ], nextCursor: null }) as T
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  render(<QueryClientProvider client={client}><MemoryRouter>
    <OrganizationAdministration api={api} subject="subject" organization={organization} users={users} roles={roles}
      permissions={permissions} invitationsEnabled section="activity" />
  </MemoryRouter></QueryClientProvider>)
  const member = (await screen.findByText('Membership created')).closest('li')!
  const by = within(member).getByText('owner@example.test').closest('p')!
  expect(by.textContent).toBe('By: owner@example.test')
  expect(within(member).getByText('Membership created').closest('p')?.textContent).toBe('Membership created')
  expect(within(member).getByText('member@example.test').closest('p')?.textContent).toBe('For: member@example.test')
  const actorId = within(member).getByLabelText('User ID: actor')
  expect(actorId.textContent).toBe('actor')
  expect(by.contains(actorId)).toBe(false)
  fireEvent.click(within(member).getByText('Technical details'))
  const memberDetails = within(member).getByText('Technical details').closest('details')!
  expect(within(memberDetails).getAllByRole('term').map((term) => term.textContent)).toEqual(['Event', 'By (user ID)', 'Membership ID'])
  expect(memberDetails.contains(actorId)).toBe(true)
  expect(within(memberDetails).getByText('Membership ID')).toBeTruthy()
  expect(within(memberDetails).getByLabelText('Membership ID: member').textContent).toBe('member')
  expect(within(memberDetails).queryByText('member@example.test')).toBeNull()
  const expired = screen.getByText('Invitation expired').closest('li')!
  expect(within(expired).getByText('System').closest('p')?.textContent).toBe('By: System')
  fireEvent.click(within(expired).getByText('Technical details'))
  expect(within(expired).getByText('Not available').closest('p')?.textContent).toBe('For: Not available')
  expect(within(expired).getByText('By (system)')).toBeTruthy()
  expect(within(expired).getByText('maintenance')).toBeTruthy()
  expect(within(expired).getByText('Invitation ID')).toBeTruthy()
  expect(within(expired).getByLabelText('Invitation ID: invite').textContent).toBe('invite')
  const created = screen.getByText('Organization created').closest('li')!
  expect(within(created).getByText('Not available').closest('p')?.textContent).toBe('By: Not available')
  expect(within(created).queryByText('Affected person')).toBeNull()
  fireEvent.click(within(created).getByText('Technical details'))
  expect(within(created).getByText('Organization ID')).toBeTruthy()
  expect(within(created).getByLabelText('Organization ID: org').textContent).toBe('org')
  const transfer = screen.getByText('Ownership transferred').closest('li')!
  fireEvent.click(within(transfer).getByText('Technical details'))
  expect(within(transfer).getByText('Ownership transferred').closest('p')?.textContent).toBe('Ownership transferred')
  expect(within(transfer).getByText('new-owner@example.test').closest('p')?.textContent).toBe('To: new-owner@example.test')
  expect(within(transfer).getByText('owner@example.test').closest('p')?.textContent).toBe('By: owner@example.test')
  expect(within(transfer).getByText('Organization ID')).toBeTruthy()
  expect(within(transfer).getByLabelText('Organization ID: org').textContent).toBe('org')
  const user = screen.getByText('User account created').closest('li')!
  fireEvent.click(within(user).getByText('Technical details'))
  expect(within(user).getByText('User account created').closest('p')?.textContent).toBe('User account created')
  expect(within(user).getByText('member@example.test').closest('p')?.textContent).toBe('For: member@example.test')
  expect(within(user).getByText('By (user ID)')).toBeTruthy()
  expect(within(user).getByText('User ID')).toBeTruthy()
  expect(within(user).getByLabelText('User ID: user-1').textContent).toBe('user-1')
  expect(screen.getByText('Email addresses shown are current and may have changed.')).toBeTruthy()
  expect((await axe.run(document.body, { rules: { 'color-contrast': { enabled: false }, region: { enabled: false } } })).violations).toEqual([])
})

it('identifies people in member and invitation events and labels SSO events without hiding unknown events', async () => {
  const peopleEvents = [
    ['membership.created', 'membership', 'Membership created'],
    ['membership.removed', 'membership', 'Membership removed'],
    ['membership.role_changed', 'membership', 'Membership role changed'],
    ['invitation.created', 'invitation', 'Invitation created'],
    ['invitation.accepted', 'invitation', 'Invitation accepted'],
    ['invitation.revoked', 'invitation', 'Invitation revoked'],
    ['invitation.resent', 'invitation', 'Invitation resent'],
    ['invitation.expired', 'invitation', 'Invitation expired'],
  ] as const
  const ssoEvents = [
    ['organization.sso_setup_reserved', 'SSO setup initialized'],
    ['organization.sso_setup_requested', 'SSO setup requested'],
    ['organization.sso_active', 'SSO enabled'],
    ['organization.sso_disabled', 'SSO disabled'],
  ] as const
  const items = [
    ...peopleEvents.map(([action, targetType], index) => ({
      id: action, action, actorType: 'user', actorId: 'actor', targetType, targetId: 'target',
      affectedEmail: index === 1 ? null : `${index}@example.test`, occurredAt: '2026-01-01T00:00:00Z', reason: null,
    })),
    ...ssoEvents.map(([action]) => ({
      id: action, action, actorType: 'user', actorId: 'actor', targetType: 'organization', targetId: 'org',
      occurredAt: '2026-01-01T00:00:00Z', reason: null,
    })),
    { id: 'future', action: 'future.event', actorType: 'user', actorId: 'actor', targetType: 'membership', targetId: 'target',
      affectedEmail: 'future@example.test', occurredAt: '2026-01-01T00:00:00Z', reason: null },
    { id: 'mismatch', action: 'organization.updated', actorType: 'user', actorId: 'actor', targetType: 'membership', targetId: 'target',
      occurredAt: '2026-01-01T00:00:00Z', reason: null },
  ]
  const api: ApiRequest = async <T,>() => ({ items, nextCursor: null }) as T
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  render(<QueryClientProvider client={client}><MemoryRouter>
    <OrganizationAdministration api={api} subject="subject" organization={organization} users={users} roles={roles}
      permissions={permissions} invitationsEnabled section="activity" />
  </MemoryRouter></QueryClientProvider>)

  await screen.findByText('Membership created')
  peopleEvents.forEach(([, , label], index) => {
    const heading = screen.getByText(label).closest('p')!
    expect(heading.textContent).toBe(label)
    const entry = heading.closest('li')!
    const affected = within(entry).getAllByText(index === 1 ? 'Not available' : `${index}@example.test`)
      .find((element) => element.closest('p')?.textContent?.startsWith('For: '))!
    expect(affected.closest('p')?.textContent).toBe(`For: ${index === 1 ? 'Not available' : `${index}@example.test`}`)
  })
  ssoEvents.forEach(([, label]) => {
    expect(screen.getByText(label).closest('p')?.textContent).toBe(label)
  })
  const future = screen.getByText('future.event', { selector: 'span' }).closest('li')!
  const details = within(future).getByText('Technical details').closest('details')!
  expect(details.contains(within(future).getByText('future@example.test'))).toBe(true)
  expect(within(details).getByText('Membership ID')).toBeTruthy()
  expect(within(details).getByLabelText('Membership ID: target').textContent).toBe('target')
  const mismatch = screen.getByText('Organization updated').closest('li')!
  expect(within(mismatch).getByText('Membership ID')).toBeTruthy()
  expect(within(mismatch).getByLabelText('Membership ID: target').textContent).toBe('target')
  const sso = screen.getByText('SSO enabled').closest('li')!
  expect(within(sso).getByText('Organization ID')).toBeTruthy()
  expect(within(sso).getByLabelText('Organization ID: org').textContent).toBe('org')
})

it('shortens and copies audit IDs without shortening system actors', async () => {
  const actorId = '12345678-1234-1234-1234-123456789abc'
  const targetId = 'abcdef12-1234-1234-1234-123456789def'
  const systemId = 'scheduled-maintenance-worker'
  const writeText = vi.fn().mockResolvedValueOnce(undefined).mockRejectedValueOnce(new Error('denied'))
  vi.stubGlobal('navigator', { clipboard: { writeText } })
  const api: ApiRequest = async <T,>() => ({ items: [
    { id: 'one', action: 'membership.created', actorType: 'user', actorId, targetType: 'membership', targetId, occurredAt: '2026-01-01T00:00:00Z', reason: null },
    { id: 'two', action: 'organization.created', actorType: 'system', actorId: systemId, targetType: 'organization', targetId, occurredAt: '2026-01-01T00:00:00Z', reason: null },
  ], nextCursor: null }) as T
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  render(<QueryClientProvider client={client}><MemoryRouter>
    <OrganizationAdministration api={api} subject="subject" organization={organization} users={users} roles={roles}
      permissions={permissions} invitationsEnabled section="activity" />
  </MemoryRouter></QueryClientProvider>)

  const summaries = await screen.findAllByText('Technical details')
  const details = summaries[0].closest('li')!
  expect(within(details).getByLabelText(`User ID: ${actorId}`)).toBeTruthy()
  fireEvent.click(summaries[0])
  expect(within(details).getByLabelText(`Membership ID: ${targetId}`)).toBeTruthy()
  expect(within(details).getByText('12345678…9abc')).toBeTruthy()
  expect(within(details).getByText('abcdef12…9def')).toBeTruthy()
  fireEvent.click(within(details).getByRole('button', { name: `Copy user ID ${actorId}` }))
  expect((await within(details).findByRole('status')).textContent).toBe('Copied')
  expect(writeText).toHaveBeenNthCalledWith(1, actorId)
  fireEvent.click(within(details).getByRole('button', { name: `Copy membership ID ${targetId}` }))
  expect((await within(details).findByRole('alert')).textContent).toContain(targetId)
  expect(writeText).toHaveBeenNthCalledWith(2, targetId)
  const systemDetails = summaries[1].closest('li')!
  expect(within(systemDetails).getByText('By (system)')).toBeTruthy()
  expect(within(systemDetails).getByText(systemId)).toBeTruthy()
  expect(within(systemDetails).queryByRole('button', { name: /copy user ID/i })).toBeNull()
})

it('explains empty pending and history views without treating them as errors', async () => {
  const api: ApiRequest = async <T,>() => ({ items: [], nextCursor: null }) as T
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  render(<QueryClientProvider client={client}><MemoryRouter>
    <OrganizationAdministration api={api} subject="subject" organization={organization} users={users} roles={roles}
      permissions={permissions} invitationsEnabled section="invitations" />
  </MemoryRouter></QueryClientProvider>)
  expect(await screen.findByRole('heading', { name: 'No pending invitations.' })).toBeTruthy()
  expect(screen.getByText('Invitations awaiting a response will appear here.')).toBeTruthy()
  fireEvent.click(screen.getByRole('button', { name: 'History' }))
  expect(await screen.findByRole('heading', { name: 'No invitation history.' })).toBeTruthy()
  expect(screen.getByText('Accepted, expired, and revoked invitations will appear here.')).toBeTruthy()
  expect((await axe.run(document.body, { rules: { 'color-contrast': { enabled: false }, region: { enabled: false } } })).violations).toEqual([])
})

it('requests pending invitations by default and switches to history', async () => {
  const api = setup()
  await screen.findByRole('button', { name: 'Revoke invited@example.test' })
  expect(screen.getByRole('button', { name: 'Pending' }).getAttribute('aria-pressed')).toBe('true')
  expect(within(screen.getByText('invited@example.test').closest<HTMLElement>('.MuiPaper-root')!).getByText('Pending')).toBeTruthy()
  expect(screen.getByText(/Role: Member · Expires:/)).toBeTruthy()
  expect(api).toHaveBeenCalledWith('/invitations?pageSize=25&view=pending', expect.objectContaining({ tenantId: 'org', signal: expect.any(AbortSignal) }))
  fireEvent.click(screen.getByRole('button', { name: 'History' }))
  expect(screen.getByRole('button', { name: 'History' }).getAttribute('aria-pressed')).toBe('true')
  await waitFor(() => expect(api).toHaveBeenCalledWith('/invitations?pageSize=25&view=history', expect.objectContaining({ tenantId: 'org', signal: expect.any(AbortSignal) })))
  expect(await screen.findByText('Accepted')).toBeTruthy()
  const accepted = screen.getByText('invited@example.test').closest<HTMLElement>('.MuiPaper-root')!
  const expired = screen.getByText('expired@example.test').closest<HTMLElement>('.MuiPaper-root')!
  const revoked = screen.getByText('revoked@example.test').closest<HTMLElement>('.MuiPaper-root')!
  expect(within(accepted).getByText('Role: Member')).toBeTruthy()
  expect(within(accepted).queryByText(/Expires|expiration/i)).toBeNull()
  expect(within(expired).getByText(/Expired:/)).toBeTruthy()
  expect(within(revoked).queryByText(/Expires|expiration/i)).toBeNull()
})

it('filters invitations on the server and resets paging when email or status changes', async () => {
  const mockApi = vi.fn(async (path: string) => {
    if (!path.startsWith('/invitations?')) throw new Error(`Unexpected request: ${path}`)
    const params = new URLSearchParams(path.split('?')[1])
    return { items: [], nextCursor: params.has('cursor') ? null : 'next' }
  })
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  render(<QueryClientProvider client={client}><MemoryRouter>
    <OrganizationAdministration api={mockApi as ApiRequest} subject="subject" organization={organization} users={users} roles={roles}
      permissions={permissions} invitationsEnabled section="invitations" />
  </MemoryRouter></QueryClientProvider>)
  fireEvent.click(await screen.findByRole('button', { name: 'Next invitations' }))
  await waitFor(() => expect(mockApi).toHaveBeenCalledWith(expect.stringContaining('cursor=next'), expect.anything()))
  const searchInput = screen.getByRole('textbox', { name: 'Search invitations by email' })
  const searchField = searchInput.closest<HTMLElement>('.MuiFormControl-root')!
  fireEvent.change(searchInput, { target: { value: 'ale' } })
  fireEvent.change(searchInput, { target: { value: 'alex' } })
  expect(within(searchField).getByRole('status').textContent).toBe('Loading invitations')
  expect(mockApi).not.toHaveBeenCalledWith(expect.stringContaining('email=ale'), expect.anything())
  await waitFor(() => expect(mockApi).toHaveBeenCalledWith('/invitations?pageSize=25&view=pending&email=alex', expect.anything()))
  await waitFor(() => expect(within(searchField).getByRole('status').textContent).toBe(''))
  expect(screen.queryByRole('button', { name: 'Previous invitations' })).toBeNull()
  fireEvent.click(screen.getByRole('button', { name: 'History' }))
  await waitFor(() => expect(mockApi).toHaveBeenCalledWith('/invitations?pageSize=25&view=history&email=alex', expect.anything()))
  fireEvent.click(await screen.findByRole('button', { name: 'Next invitations' }))
  await waitFor(() => expect(mockApi).toHaveBeenCalledWith(expect.stringContaining('view=history&email=alex&cursor=next'), expect.anything()))
  fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Invitation status' }))
  fireEvent.click(screen.getByRole('option', { name: 'Accepted' }))
  await waitFor(() => expect(mockApi).toHaveBeenCalledWith('/invitations?pageSize=25&view=history&email=alex&status=accepted', expect.anything()))
  expect(screen.queryByRole('button', { name: 'Previous invitations' })).toBeNull()
  expect(await screen.findByText('No invitations match your filters.')).toBeTruthy()
  expect((await axe.run(document.body, { rules: { 'color-contrast': { enabled: false }, region: { enabled: false } } })).violations).toEqual([])
})

it('filters activity by type and local date boundaries, resetting pages and blocking invalid ranges', async () => {
  const mockApi = vi.fn(async (path: string) => {
    if (!path.startsWith('/audit-records?')) throw new Error(`Unexpected request: ${path}`)
    const params = new URLSearchParams(path.split('?')[1])
    return { items: [], nextCursor: params.has('cursor') ? null : 'next' }
  })
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  render(<QueryClientProvider client={client}><MemoryRouter>
    <OrganizationAdministration api={mockApi as ApiRequest} subject="subject" organization={organization} users={users} roles={roles}
      permissions={permissions} invitationsEnabled section="activity" />
  </MemoryRouter></QueryClientProvider>)
  fireEvent.click(await screen.findByRole('button', { name: 'Next activity' }))
  await waitFor(() => expect(mockApi).toHaveBeenCalledWith(expect.stringContaining('cursor=next'), expect.anything()))
  fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Event type' }))
  fireEvent.click(screen.getByRole('option', { name: 'Membership removed' }))
  await waitFor(() => expect(mockApi).toHaveBeenCalledWith('/audit-records?pageSize=25&sort=recent&action=membership.removed', expect.anything()))
  expect(screen.queryByRole('button', { name: 'Previous activity' })).toBeNull()
  fireEvent.change(screen.getByLabelText('From date'), { target: { value: '2026-03-08' } })
  fireEvent.change(screen.getByLabelText('To date'), { target: { value: '2026-03-08' } })
  const from = new Date('2026-03-08T00:00:00').toISOString()
  const until = new Date('2026-03-09T00:00:00').toISOString()
  await waitFor(() => expect(mockApi).toHaveBeenCalledWith(
    `/audit-records?${new URLSearchParams({ pageSize: '25', sort: 'recent', action: 'membership.removed', from, until })}`, expect.anything(),
  ))
  expect((await axe.run(document.body, { rules: { 'color-contrast': { enabled: false }, region: { enabled: false } } })).violations).toEqual([])
  fireEvent.change(screen.getByLabelText('To date'), { target: { value: '2026-03-07' } })
  expect(screen.getByText('Enter valid dates with the start on or before the end.')).toBeTruthy()
  const note = screen.getByText('Email addresses shown are current and may have changed.')
  expect(note.compareDocumentPosition(screen.getByRole('combobox', { name: 'Event type' })) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy()
  expect(screen.queryByRole('button', { name: 'Next activity' })).toBeNull()
})

it('confirms that resend replaces the link and uses a versioned idempotent request', async () => {
  const api = setup()
  fireEvent.click(await screen.findByRole('button', { name: 'Resend invited@example.test' }))
  const dialog = screen.getByRole('dialog')
  expect(within(dialog).getByText(/previous link will stop working/i)).toBeTruthy()
  expect(within(dialog).getByText(/delivery, which is not guaranteed/i)).toBeTruthy()
  fireEvent.click(within(dialog).getByRole('button', { name: 'Resend invitation' }))
  await waitFor(() => expect(api).toHaveBeenCalledWith('/invitations/invite-1/resend', expect.objectContaining({
    method: 'POST', tenantId: 'org', expectedVersion: 5, idempotencyKey: expect.any(String),
  })))
  expect(await screen.findByText(/Replacement invitation queued/)).toBeTruthy()
})

it('warns about conditional permanent deletion before confirming an archive', async () => {
  const api = setup()
  expect(await screen.findByText(/Disable access for members.*may be permanently deleted after 30 days/)).toBeTruthy()
  fireEvent.click(await screen.findByRole('button', { name: 'Archive organization' }))
  const dialog = screen.getByRole('dialog')
  expect(within(dialog).getByText(/may be permanently deleted after 30 days/)).toBeTruthy()
  expect(within(dialog).getByText('Organization name: Example')).toBeTruthy()
  expect(within(dialog).getByRole('button', { name: 'Archive organization' }).hasAttribute('disabled')).toBe(true)
  fireEvent.change(within(dialog).getByRole('textbox', { name: 'Type the organization name to confirm' }), { target: { value: 'Example' } })
  fireEvent.click(within(dialog).getByRole('button', { name: 'Archive organization' }))
  await waitFor(() => expect(api).toHaveBeenCalledWith('/organizations/org/archive', expect.objectContaining({
    method: 'POST', tenantId: 'org', expectedVersion: 2,
  })))
})

it('formats a read-only membership role without changing its code', async () => {
  const api: ApiRequest = async <T,>() => ({ items: [{ id: 'member-1', userId: 'user-1', role: 'Member', isActive: true, version: 3 }], nextCursor: null }) as T
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  render(<QueryClientProvider client={client}><MemoryRouter>
    <MemberTable api={api} subject="subject" organization={organization} users={users} roles={[]} permissions={['membership.read']} />
  </MemoryRouter></QueryClientProvider>)
  expect(await screen.findByText('Member')).toBeTruthy()
})

it('provides accessible labels for member and invitation action dialogs', async () => {
  setup()
  const options = { rules: { 'color-contrast': { enabled: false }, region: { enabled: false } } }
  fireEvent.click(await screen.findByRole('button', { name: 'Edit role for alex@example.test' }))
  expect((await axe.run(document.body, options)).violations).toEqual([])
  fireEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Cancel' }))
  fireEvent.click(await screen.findByRole('button', { name: 'Resend invited@example.test' }))
  expect((await axe.run(document.body, options)).violations).toEqual([])
  fireEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Cancel' }))
  fireEvent.click(await screen.findByRole('button', { name: 'Revoke invited@example.test' }))
  expect((await axe.run(document.body, options)).violations).toEqual([])
}, 15_000)

it('does not request or show administration without the relevant grants', () => {
  const api = setup([])
  expect(screen.queryByRole('heading', { name: 'Organization details' })).toBeNull()
  expect(screen.queryByRole('heading', { name: 'Manage members' })).toBeNull()
  expect(screen.queryByRole('heading', { name: 'Invitations' })).toBeNull()
  expect(screen.queryByRole('region', { name: 'Audit history' })).toBeNull()
  expect(screen.queryByRole('button', { name: /Remove alex/ })).toBeNull()
  expect(api).not.toHaveBeenCalled()
})

it('preserves the version when editing and disables roles that cease to be delegable', async () => {
  const roleCatalog = [
    { id: 'user', code: 'User', permissions: [] },
    { id: 'admin', code: 'Admin', permissions: ['user.delete'] },
  ]
  const mockApi = vi.fn(async (path: string, options?: Parameters<ApiRequest>[1]) => {
    if (options?.method) return {}
    if (path.startsWith('/memberships?')) return { items: [{ id: 'member-1', userId: 'user-1', role: 'User', isActive: true, version: 3 }], nextCursor: null }
    throw new Error(`Unexpected request: ${path}`)
  })
  const api: ApiRequest = async <T,>(path: string, options?: Parameters<ApiRequest>[1]) => await mockApi(path, options) as T
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  const renderTable = (grants: string[]) => <QueryClientProvider client={client}><MemoryRouter>
    <MemberTable api={api} subject="subject" organization={organization} users={users} roles={roleCatalog} permissions={grants} />
  </MemoryRouter></QueryClientProvider>
  const { rerender } = render(renderTable(['membership.read', 'membership.write', 'user.delete']))
  fireEvent.click(await screen.findByRole('button', { name: 'Edit role for alex@example.test' }))
  fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Role for alex@example.test' }))
  fireEvent.click(screen.getByRole('option', { name: 'Admin' }))
  act(() => client.setQueryData(['memberships', 'subject', 'org', ['user-1']], {
    items: [{ id: 'member-1', userId: 'user-1', role: 'User', isActive: true, version: 4 }], nextCursor: null,
  }))
  rerender(renderTable(['membership.read', 'membership.write']))
  expect(screen.getByRole('button', { name: 'Change role' }).hasAttribute('disabled')).toBe(true)
  rerender(renderTable(['membership.read', 'user.delete']))
  expect(screen.getByRole('button', { name: 'Change role' }).hasAttribute('disabled')).toBe(true)
  rerender(renderTable(['membership.read', 'membership.write', 'user.delete']))
  fireEvent.click(screen.getByRole('button', { name: 'Change role' }))
  await waitFor(() => expect(mockApi).toHaveBeenCalledWith('/memberships/member-1', expect.objectContaining({ expectedVersion: 3 })))
})

it('shows role change failures inside the dialog', async () => {
  setup(permissions, new ApiError(412, 'urn:identity:errors:precondition-failed', 'Resource version changed'))
  fireEvent.click(await screen.findByRole('button', { name: 'Edit role for alex@example.test' }))
  fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Role for alex@example.test' }))
  fireEvent.click(screen.getByRole('option', { name: 'Admin' }))
  fireEvent.click(screen.getByRole('button', { name: 'Change role' }))
  expect(await within(screen.getByRole('dialog')).findByText(/information has changed.*Refresh the page/)).toBeTruthy()
})

it('allows an Admin to rename but does not offer archival', async () => {
  setup(['organization.write'], undefined, roles, 'Admin')
  expect(await screen.findByRole('textbox', { name: 'Organization name' })).toBeTruthy()
  expect(screen.queryByRole('button', { name: 'Archive organization' })).toBeNull()
  expect(screen.queryByRole('button', { name: 'Transfer ownership' })).toBeNull()
})

it('only offers roles whose permissions the actor can delegate', async () => {
  setup(['membership.read', 'membership.write'], undefined, [
    { id: 'user', code: 'User', permissions: [] },
    { id: 'admin', code: 'Admin', permissions: ['user.delete'] },
    { id: 'owner', code: 'Owner', permissions: [] },
  ])
  fireEvent.click(await screen.findByRole('button', { name: 'Edit role for alex@example.test' }))
  fireEvent.mouseDown(await screen.findByRole('combobox', { name: 'Role for alex@example.test' }))
  expect(screen.getByRole('option', { name: 'User' })).toBeTruthy()
  expect(screen.queryByRole('option', { name: 'Admin' })).toBeNull()
  expect(screen.queryByRole('option', { name: 'Owner' })).toBeNull()
})

it('explains a concurrent update instead of silently retrying', async () => {
  const api = setup(permissions, new ApiError(412, 'urn:identity:errors:precondition-failed', 'Resource version changed'))
  fireEvent.change(await screen.findByRole('textbox', { name: 'Organization name' }), { target: { value: 'New name' } })
  fireEvent.click(screen.getByRole('button', { name: 'Save organization details' }))
  expect(await screen.findByText(/information has changed.*Refresh the page/)).toBeTruthy()
  expect(api.mock.calls.filter(([path, options]) => path === '/organizations/org' && options?.method === 'PATCH')).toHaveLength(1)
})
