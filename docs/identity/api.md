# Using the API

## Calling the API

### Authentication and headers

All `/v1` routes require HTTPS. Except for `POST /v1/invitations/prepare` and
the optional `POST /v1/verification-handoffs/resolve`, they require a valid
end-user bearer token. These anonymous endpoints require their respective
bearer credentials and do not grant membership. Tenant routes additionally
require `X-Tenant-Id`; the header selects a tenant and does **not** grant access.
Bearer authentication also checks the current local account status: a linked
disabled account is rejected even when its token has not expired. A provider
identity not yet linked to an account may still register, onboard, or accept
an invitation.

`POST /v1/me/registration` creates or retrieves the authenticated verified
account without an organization. It uses the trusted provider profile, is
safe to retry, and does not link identities by email. A pending initial
organization attempt must be resumed or cancelled first. This endpoint is
rate-limited and may return `403` for an unverified identity or a restricted
connection, `409` for an email conflict or pending attempt, and `503` when
the identity provider is unavailable.

`GET /v1/me/display-name` and `PUT /v1/me/display-name`
read and update the current account's application-database display name. The
initial value is the account's email address. PUT accepts
`{"displayName":"Example name"}`, trims whitespace, and rejects empty names,
control characters, and values longer than 100 UTF-16 code units. The target
is derived from the bearer token; client-supplied identity fields are ignored.
These operations require an active local account and are rate-limited.
`GET /v1/capabilities` reports `displayName`. Updates are last-write-wins
across clients. A failed or interrupted request may have been saved; read again
before retrying. The name is not synchronized to Auth0.

| Header | When to supply it |
|---|---|
| `Authorization: Bearer <access-token>` | Every `/v1` request except invitation preparation and verification handoff resolution |
| `X-Tenant-Id: <organization-id>` | Tenant-scoped operations |
| `Idempotency-Key` | Onboarding, organization creation, and invitation creation; reuse the original key and request on retries |
| `If-Match: <ETag>` | Versioned mutations; use the quoted strong ETag from a read or previous response |
| `X-Correlation-Id` | Optional non-sensitive correlation identifier, at most 64 characters |
| `Content-Type: application/json` | Requests with JSON bodies |

List endpoints use `pageSize` (1-100) and opaque `cursor` values. Pass a returned `nextCursor` unchanged; do not construct or decode your own cursor. Inspect `/openapi/v1.json` in Development for exact schemas, response statuses, and header requirements.

### 1. Onboard the authenticated user

Obtain an access token through your frontend's interactive Auth0 login with verified email and, when enforcement is enabled, MFA. Enter it without putting it in command history:

```powershell
$baseUri = 'https://localhost:7225'
$accessToken = Read-Host -MaskInput 'End-user Auth0 access token'
$headers = @{ Authorization = "Bearer $accessToken" }
$createHeaders = $headers.Clone()
$createHeaders['Idempotency-Key'] = 'first-organization-setup'
$created = Invoke-RestMethod -Method Post -Uri "$baseUri/v1/onboarding/organizations" -Headers $createHeaders -ContentType 'application/json' -Body '{"organizationName":"Example organization"}'
```

The response includes `userId`, `organizationId`, and `membershipId`. Onboarding creates the user, trusted external-identity mapping, organization, owner membership, audit, and idempotency result atomically. The same key and request replay the result; changing the request with that key conflicts. A registered user creates organizations through `POST /v1/organizations`, not repeated onboarding with a new key. Any active registered user, including an existing member, can create an independent organization.

Both creation routes accept an optional `description` of up to 1,000 UTF-16
code units. Organization detail and current-user organization responses include
it. On `PATCH /v1/organizations/{organizationId}`, an omitted or null
`description` preserves the existing value; an empty or whitespace-only
description clears it. The usual authorization and `If-Match` version apply.
`GET /v1/capabilities` reports `organizationDescriptions` when the API supports
the field.

#### Recoverable organization creation

The SPA uses authenticated `GET` and `POST /v1/organization-creation-attempt`
and `DELETE /v1/organization-creation-attempt/{key}?completed={true|false}`.
These routes require the same MFA policy and rate limit as creation. A `GET`
returns `{ "attempt": null }` or the current attempt. `POST` accepts
`organizationName` and optional `description`, and returns the attempt plus `started`: if false, the
caller must review the existing attempt rather than assume it started a new
one. The attempt includes the name, description, key, initial-onboarding flag, expiry, and
the organization ID after a successful commit.

Submit the attempt's exact name, description, and key to the indicated onboarding or
additional-organization endpoint. Creation and its idempotency result commit
atomically; the attempt and result are recoverable by the same issuer and
subject from another device for 30 days. Close a completed attempt with
`completed=true` before starting another. The SPA closes it only when another
organization is submitted and displays the completed result with a confirmation
requirement for a matching name. A concurrent attempt found during submission
is shown before another attempt can be submitted. Use `completed=false` to cancel an
unfinished attempt. A concurrent completion causes cancellation to return
`409`, requiring a fresh read. Closing fences delayed submissions. After
closure a new attempt may deliberately use the same name. The API retains
attempt, closure, and result records, including the requested organization
name and description, until they become eligible for cleanup after 30 days; account blocking
prevents further access but does not immediately erase these operational
records. The worker's normal idempotency cleanup deletes expired records when
it runs, so retention can exceed 30 days if cleanup is delayed.

After expiry, automatic recovery is unavailable: check accessible and archived
organizations before starting again. Direct creation requests do not participate
in this coordination; clients must use attempt keys for recoverable creation.
Keys beginning `organization-attempt.` are reserved for this protocol.

### 2. Discover and select a tenant

```powershell
$me = Invoke-RestMethod -Uri "$baseUri/v1/me" -Headers $headers
$organizations = Invoke-RestMethod -Uri "$baseUri/v1/me/organizations?pageSize=20" -Headers $headers
$tenantHeaders = $headers.Clone()
$tenantHeaders['X-Tenant-Id'] = [string]$created.organizationId
$organizationUri = "$baseUri/v1/organizations/$($created.organizationId)"
$organizationResponse = Invoke-WebRequest -Uri $organizationUri -Headers $tenantHeaders
```

Discovery and onboarding are pre-tenant exceptions; they do not authorize access to other tenants. Current user status, organization status, membership, permission, and required MFA are checked server-side.

`GET /v1/me` includes `ownsOrganization`, true when the user owns an active or
archived organization. It does not confer tenant permissions or restrict
organization creation.

### 3. Update using the current ETag

```powershell
$updateHeaders = $tenantHeaders.Clone()
$updateHeaders['If-Match'] = $organizationResponse.Headers['ETag'] -join ''
$updated = Invoke-RestMethod -Method Patch -Uri $organizationUri -Headers $updateHeaders -ContentType 'application/json' -Body '{"name":"Renamed organization"}'
```

A stale version returns `412`; a missing required precondition returns `428`. Read current state before retrying a versioned mutation, especially after an uncertain network failure. Archiving blocks tenant access but preserves ownership, memberships, and audit.

Tenant-user endpoints do not expose or update another user's display name.
The earlier tenant-user name-removal migration permanently deletes its old
stored names and cannot be rolled back; back up the database before applying
it. The current account display name is stored separately as described above.

Non-redacted users must have distinct normalized emails. Migration fails rather than
merging existing duplicates; resolve duplicates through a verified administrative
recovery process before retrying. A different provider identity with the same email
receives `409 email-already-registered` and is never linked automatically. Sign in
with the original account or contact support. Redacted accounts do not reserve emails.

### 4. Create an invitation

After enabling invitations and verifying worker access:

```powershell
$roles = Invoke-RestMethod -Uri "$baseUri/v1/roles" -Headers $tenantHeaders
$role = $roles | Where-Object { $_.code -eq 'Member' }
$invitationHeaders = $tenantHeaders.Clone()
$invitationHeaders['Idempotency-Key'] = 'invite-example-user'
$body = @{ email = 'invited-user@example.com'; roleId = $role.id; expiresAt = [DateTimeOffset]::UtcNow.AddDays(1).ToString('O') } | ConvertTo-Json
$invitation = Invoke-RestMethod -Method Post -Uri "$baseUri/v1/invitations" -Headers $invitationHeaders -ContentType 'application/json' -Body $body
```

Expiry must be in the future and no more than seven days away. Invitations cannot assign `Owner`, and grants cannot exceed the actor's current permissions. Creation returns metadata, not the secret. The worker emails the acceptance link; acceptance requires a matching provider-verified identity. Use the returned/current ETag when revoking an invitation.

The active catalog contains `Owner`, `Admin`, and `Member`. The old
`Manager`, `User`, and `ReadOnly` roles are not returned or assignable. See
[migration precautions](https://the-dev-desk.github.io/platform/identity/operations/#azure-infrastructure) before upgrading
or rolling back a database.

For a valid pending invitation, preparation returns its organization name along
with authentication guidance so the recipient can review it before accepting.
An accepted invitation does not disclose its organization name or invited email.

### Endpoint overview

| Area | Routes |
|---|---|
| Onboarding | `POST /v1/onboarding/organizations`; `GET/POST /v1/organization-creation-attempt`; `DELETE /v1/organization-creation-attempt/{key}` |
| Current user | `GET /v1/me`, `POST /v1/me/registration`, `GET/PUT /v1/me/display-name`, `GET /v1/me/organizations`, `GET /v1/me/organizations/{organizationId}`, `GET /v1/me/archived-organizations`, optional `POST /v1/me/verification-handoff`, optional `DELETE /v1/me` |
| Images | Optional `GET/PUT/DELETE /v1/me/photo` and `/v1/organizations/{organizationId}/logo` |
| Verification | Optional `POST /v1/verification-handoffs/resolve` |
| Organizations | `POST /v1/organizations`; `GET/PATCH /v1/organizations/{organizationId}`; `GET .../{organizationId}/member-count`; `POST .../{organizationId}/archive`; `POST .../{organizationId}/restore`; `POST .../{organizationId}/ownership-transfers` |
| Catalog | `GET /v1/capabilities`, `GET /v1/roles`, `GET /v1/permissions` |
| Users | `GET /v1/users`; `GET /v1/users/{userId}` |
| Memberships | `GET /v1/memberships`; `PATCH/DELETE /v1/memberships/{membershipId}`; `DELETE /v1/memberships/{membershipId}/self` |
| Invitations | `GET/POST /v1/invitations`; `POST /v1/invitations/{invitationId}/revoke`; `POST /v1/invitations/{invitationId}/resend`; `POST /v1/invitations/prepare`; `POST /v1/invitations/accept` |
| Audit | `GET /v1/audit-records` |

`GET /v1/capabilities` reports whether invitation routes, display-name
settings, `images`, and `managedVerification` are enabled and whether the guarded account and organization deletion
workflows are currently available. Image availability reflects whether the
routes were mapped at API startup; restart the API after changing image
settings. A capability is not proof that external services are accessible.

When `images` is enabled, uploads use a raw `image/jpeg`, `image/png`, or
`image/webp` request body, limited to 5,000,000 bytes and 8,192 pixels per side.
The decoded input must also contain at most 16 million pixels for a photo or
8 million pixels for a logo; exceeding these safety limits returns a 400
`image-dimensions-exceeded` problem asking the user to resize.
Images are validated, stripped of metadata and normalized to PNG, bounded to
512 pixels for photos and 1024 pixels for logos. Multi-frame images are
rejected. GET returns private PNG bytes with `Cache-Control: no-store`; a 404
means absent or inaccessible. Use bearer-authenticated requests, not blob URLs.
Logo reads require active tenant access and `organization.read`; changes require
`organization.write`, tenant MFA, `X-Tenant-Id`, and a current `If-Match`
version. A successful PUT or DELETE returns 202 after durable staging, with the
new organization version in the JSON body and ETag for logo changes. Reads may
return 503 with `Retry-After` while processing is pending. The 30-second upload
timeout can return 408; an accepted operation may still be recovered if the
client disconnects after staging. Do not retry blindly after an ambiguous
response; refresh image state and the organization version first.
When managed verification is enabled, `POST /v1/me/verification-handoff` sends
to the authenticated provider identity and optionally associates a matching
invitation. `POST /v1/verification-handoffs/resolve` accepts the opaque
credential in its JSON body and checks the provider before returning account
or invitation details. The first request and resends share a SQL quota across
API replicas. See the [managed verification guide](auth0.md#optional-managed-verification-handoff)
for configuration, limits, and delivery limitations. Treat the handoff and
invitation as secrets; never log request bodies, email links, or provider tickets.

Removing a member requires `user.delete` and the tenant's MFA rules; other membership administration uses `membership.write`. An Admin may remove their own membership using `DELETE /v1/memberships/{membershipId}`; the `/self` variant accepts only the caller's own Admin membership and has the same permission requirements. Members cannot remove themselves. The owner cannot leave, be removed, or be assigned through ordinary role editing; ownership must first be transferred to an eligible active member. Removing the final membership leaves the account and external identity intact.

`GET /v1/organizations/{organizationId}/member-count` requires active tenant access and `organization.read` and returns only `memberCount`, the number of active memberships. Owners and Admins can read the directory; the Member role has neither `user.read` nor `membership.read`. Apply the directory restriction migration before relying on these permissions.

For membership details for a visible set of users, `GET /v1/memberships` accepts
up to 25 repeated `userId` parameters. This tenant-scoped lookup requires the
usual membership-read permission and cannot be combined with `pageSize` or
`cursor`; omit `userId` to use the existing paged listing.

For alphabetical, server-side search, use `GET /v1/me/organizations?sort=name&search=...`
to search organization names or IDs, or `GET /v1/users?sort=email&search=...` to
search member emails within the authorized tenant. Both accept `pageSize` and
the returned `nextCursor`. Repeat the same `sort` and `search` on subsequent
pages; cursors are specific to the resource and search. Ordering uses the
database collation and the ID as a tie-breaker. Concurrent renames can move
items between pages. Omitting these parameters preserves existing ID ordering.

For activity history, `GET /v1/audit-records?sort=recent` returns the newest
events first, with ID as a tie-breaker. Include `sort=recent` on subsequent
pages; an unavailable or cross-organization continuation record is rejected.
Omitting `sort` retains the existing ID ordering.

Audit responses also include nullable `actorEmail` and `affectedEmail` display
values. These are resolved from current records, not snapshots in the audit log,
and may differ from the addresses at the time of the event. User emails require
`user.read` and an active membership in the selected organization; resolving a
membership target also requires `membership.read`. Invitation recipients require
`invitation.read`. Unavailable, deleted, inaccessible, or unresolvable people
remain null; the original actor and target identifiers are unchanged.
The Activity view shows affected addresses under **For** in membership,
invitation, and account-creation summaries, and under **To** for ownership
transfers. The actor appears under **By**; unavailable addresses are shown as
such. Technical details identify the actor under **By (user ID)** or
**By (system)** and label the target by its type, such as **Membership ID**.
The selected
organization name and displayed email addresses are current values, not
historical snapshots.

An account and an organization membership are distinct. Standalone account
registration has no organization; onboarding or accepting an invitation as a
new user can create both an account and a membership. Accepting an invitation
with an existing account creates a membership without creating another account.
One workflow can therefore produce multiple audit events.
Optionally filter recent activity using an exact `action` code, inclusive
`from` instant and exclusive `until` instant. Instants must include a timezone;
repeat all filters unchanged when paging.

Invitation lists accept a case-insensitive `email` substring and an effective
`status` of `pending`, `accepted`, `revoked`, or `expired`, in addition to
`view`. A pending invitation past its expiry matches `expired`. Filters apply
before pagination; repeat the same view and filters on subsequent pages.

`DELETE /v1/me` is available only in explicitly enabled, enrolled Development deployments. `GET /v1/capabilities` reports `accountDeletion: true` only while a matching retry worker is active. Recent strong MFA is required; ownership of any active or archived organization produces `409`. A durable request returns `202` with `{"status":"pending"}`. A lost guard or retry worker produces `503`. The worker deletes linked identities in its configured Auth0 tenant; use a dedicated test tenant and test accounts only. See [operations](https://the-dev-desk.github.io/platform/identity/operations/#opt-in-local-development-deletion-and-purge) for configuration and recovery limitations.

Only the current Owner with `organization.write` can archive an organization. Archiving retains members and data but blocks tenant access. The Owner can find archived organizations using the paginated current-user endpoint and restore them with `If-Match` set to the listed version; restore does not use `X-Tenant-Id` and follows the configured tenant MFA policy. Both actions are audited.

Automatic organization deletion is disabled by default. When an explicitly enabled local-development worker is active, organizations with a recorded archive date become eligible for deletion after 30 days; older archives without a recorded date are retained. The `organizationDeletion` capability indicates whether a matching worker holds its lease, not a guaranteed deletion deadline. The lifecycle policy and its limitations are documented in [operations](https://the-dev-desk.github.io/platform/identity/operations/#organization-and-identity-lifecycle-policy).
