# Identity workflow implementation plan

> **Historical plan:** Later account, organization-navigation, and role design
> discussions supersede parts of the scope below. For the implemented portal
> work and remaining release checks, see
> [ORGANIZATION-PORTAL-PLAN.md](ORGANIZATION-PORTAL-PLAN.md).

This is a historical implementation record, not current product workflow
documentation. The later portal supports verified standalone registration and
optional display names; the former proposed restriction of signup to creation
or invitation flows is no longer the current product scope. Provider-side
signup-origin enforcement was not implemented. This is not a production approval.

## Agreed scope

- Use Auth0's existing free Universal Login; do not upgrade subscriptions.
- Users have one application identity and organization-specific memberships and
  roles. Each organization has exactly one Owner. A user can own multiple
  organizations and belong to others.
- The marketing site initiates creation of a first organization. An existing
  Member may use that entry point to create an organization they own, without
  changing their other memberships. An existing Owner may create additional
  organizations in the portal. There is no billing, subscription, or
  organization-count limit.
- Invitations allow new or existing users to join after authenticating and
  verifying the invited email. Honor existing invitation permissions; joining
  does not grant ownership.
- Create an organization and its initial Owner membership atomically after
  authentication and email verification. Handle interrupted operations and
  retries safely.
- Automatically select the sole active organization after sign-in; otherwise
  show a selector. A specifically authorized invitation or deep link takes
  precedence. Provide a persistent organization switcher, account sign-out,
  a generic welcome, and authorized organization and member administration.
- Do not collect display names, addresses, phone numbers, billing details, or
  introduce dashboards or modules as part of this work.
- New registration is intended only through organization creation or a valid
  invitation. Evaluate provider-side enforcement on Auth0 Free. Do not present
  application-side checks as preventing Auth0 identity creation, and do not
  silently weaken a restriction if provider enforcement is unavailable.
- A marketing link or client flag is not an authorization boundary. Protect
  tenant access, creation, and invitation acceptance server-side. Do not link
  provider identities solely on matching email.

## Implementation checklist

- [x] Inspect existing API, SPA, tests, provider configuration, and current
  changes; identify existing functionality and integration constraints.
- [x] Verify Auth0 Free signup and invitation enforcement options with official
  documentation and, where possible, the configured environment. Record any
  unverified capability or production gate.
- [x] Implement creation and invitation workflows with recoverable handoffs,
  verified identity, appropriate permission checks, and idempotency, subject
  to the provider and 30-day recovery limitations recorded below.
- [x] Implement role-appropriate organization selection, switching, account
  navigation, welcome screen, and organization/member administration.
- [x] Add focused tests for new behavior and security boundaries.
- [x] Update affected technical documentation, including provider limitations;
  do not create product workflow documentation.
- [x] Scan repository files for applicable standards violations and address
  them, including editorconfig, C# XML documentation for public, protected,
  and internal types and members, parameters and returns, and React patterns.
- [x] Run appropriate build, tests, lint, and other relevant validation; record
  unresolved failures and production constraints here.

## Historical resumption notes

- Repository: `The-Dev-Desk/identity`; work started on
  `docs/improve-portal-readiness` at `fa5950a`.
- The existing `web/PLAN.md` describes the earlier agreed MVP; this request
  authorizes the scope changes listed above.
- The API already supports onboarding, multiple organizations, and invitation
  acceptance. Inspect implementation and tests before replacing existing
  behavior.
- The user has requested broad standards cleanup as well as the workflow work.
  Do not undo unrelated work or make subscription changes.

### Progress and next steps

- Added an organization welcome page, header switcher, sole-organization
  auto-selection, and navigation to the invited organization. The SPA suite
  passes (171 tests) with a 20-second timeout; build and lint pass. Vite reports
  a non-blocking bundle-size warning.
- The SPA now exposes `/create-organization` for marketing links and shows
  Owner-only creation shortcuts. Members can create independent organizations
  through the public creation entry. The API intentionally permits any active
  user to create an independent organization: a public marketing origin cannot
  distinguish callers securely. Invitations require explicit acceptance after
  showing the organization name; mismatched accounts require a user-initiated
  switch. Organization deep links survive interactive sign-in.
- Provider-identity signup-origin enforcement was not implemented. At this
  phase, the API created local users only during verified onboarding or valid
  invitation acceptance; standalone registration was added later. An Auth0
  identity can still exist without an application user or organization.
  Recoverable organization creation attempts were persisted for
  30 days and scoped to the authenticated issuer and subject. Returning devices
  can resume an unfinished request or review its atomic committed result.
  Closing a reviewed or cancelled attempt fences delayed submissions. Existing
  clients using direct creation APIs do not participate, and expired attempts
  require manual reconciliation. See `docs/identity/api.md`.
- Auth0 documents pre-registration Actions for database and passwordless
  connections, but secure propagation and verification of a workflow intent
  in this tenant and on its free plan has not been demonstrated. The official
  pre-registration event reference does not establish that arbitrary
  authorization parameters provide a trusted intent; the installed Auth0 SPA
  SDK generates its own OAuth state. Social and enterprise signups need
  separate handling. Do not claim provider-side enforcement until tested end
  to end. The free plan has limited Actions and Auth0 Organizations; do not
  make application organization counts depend on Auth0 Organizations.
- Research update: Auth0's documented pre-registration trigger is limited to
  database and passwordless connections; a post-login denial is not a
  pre-creation guarantee for social or enterprise identities. The documented
  event does not establish a validated application invitation or creation
  intent. An external eligibility check is a possible partial control, not a
  verified solution for every connection. Auth0's pricing lists five Auth0
  Organizations on Free; do not model each application tenant as one. No Auth0
  tenant or subscription changes were made. See `docs/identity/auth0.md`.
- Attempt, result, and closure records use the existing idempotency table and
  expire after 30 days. They include the requested organization name and are
  retained through account blocking until normal cleanup; this is not immediate
  erasure, and delayed cleanup can extend retention. API replicas sharing a
  database must all support attempt fencing. The SPA and SQL-backed tests cover
  recovery, concurrency, expiry, authorization, and restricted API permissions.
- `dotnet format whitespace` corrected the pre-existing formatting baseline.
  `dotnet format style` corrected import ordering; whitespace, style, and
  analyzer verification now pass.
  An AST-based XML scan currently reports zero missing summaries, parameters,
  or returns within its syntactic scope. Short generic parameter descriptions
  have been reviewed and made more specific, but the scan is not a proof of
  semantic correctness for every existing XML comment.
- .NET unit tests pass (439). Focused integration tests for invitation
  preparation, current-user discovery, and JSON response mapping pass (5).
  Local development secrets initially enabled SSO in tests expecting it off;
  with SSO disabled in the test process, 370 integration tests pass. The
  case-sensitive SQL migration test initially saw the wrong collation but
  subsequently passed in an isolated retry after Docker became available.
- Recovery validation: 174 SPA tests passed, with lint and production build
  passing. All 439 .NET unit tests passed. The full integration run passed
  373 of 376 tests; two route-inventory expectations were updated for the
  new endpoints and passed on rerun, and the unrelated case-sensitive
  collation test passed when retried separately. The solution builds with no
  warnings or errors. Vite still reports its bundle-size warning.
- Deploy the API before the SPA because the portal expects the new
  `ownsOrganization` profile field. No deployment or tenant configuration change
  was performed as part of this implementation.
- The separate marketing site is not in this repository. Define a public
  integration contract and document it without assuming access to that site.
