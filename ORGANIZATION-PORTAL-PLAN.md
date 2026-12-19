# Account and organization portal plan

## Historical status

This plan records the portal work as of December 17, 2026. Later changes include
profile photos, organization logos, and browser-local appearance settings. For
current behavior and release requirements, use the [SPA guide](web/README.md),
[API guide](docs/identity/api.md), and
[readiness checklist](docs/identity/production-readiness.md).

**Status at that checkpoint: implemented locally; not ready to deploy.** Standalone
verified account registration, the Owner/Admin/Member role transition, the
organization navigation, and database-backed display-name settings have
been implemented locally. Release verification and provider validation remain
unfinished. No live Auth0 settings or user databases have been changed as part
of this work.

The role migration removes legacy role rows and refuses legacy memberships and
invitations of any status until a reviewed transition is performed. Its rollback refuses any `Member`
membership or invitation; test rollback and protected catalog restoration
before release. Do not assume a target database is empty or reset it. Mixed
old/new application versions require explicit deployment coordination.

Final automated checks passed: 438 backend unit tests, 385 integration tests
in two sequential subsets (384 and 1), and 193 SPA tests. The SPA build and
lint also passed; 19 focused verification UI tests passed after the final UI
change. An earlier unsplit integration run passed 382 tests and failed one
case-sensitive SQL Server container setup assertion; the failing test passed
in isolation and in the final separate subset. This intermittent container
limitation remains unresolved. Live Auth0 behavior, deployment compatibility,
and manual accessibility checks remain unverified. Preserve unrelated local
HTTPS work.

This plan reflects the discussion through December 17, 2026. It supersedes
conflicting workflow assumptions in [IMPLEMENTATION-PLAN.md](IMPLEMENTATION-PLAN.md);
that file remains a historical record. The current code and technical
documentation describe the implementation; this plan also retains design
context and unchecked release work.

On resumption: inspect the current branch, worktree, existing implementation,
tests, deployment configuration, and this checklist. Do not discard unrelated
changes. At plan creation, local HTTPS work was uncommitted in
`web/vite.config.ts`, `web/vite.config.test.ts`, and `web/README.md`; preserve
it. Do not assume it remains unchanged in a later session. Resume with the
unchecked verification and handoff work, and record actual validation results
and blockers rather than claiming release readiness.

## Direction and scope

- Identity is shared account and organization infrastructure for a reusable
  SaaS starter kit, not a marketing site. Preserve contributor-owned
  infrastructure and provider setup; do not put deployment-specific details or
  secrets into the public repository. Retain branding-replacement guidance.
- A person can register without creating or joining an organization, create an
  organization later, and belong to multiple organizations. Do **not**
  automatically create a personal organization. Joining by invitation does not
  confer ownership; one organization has one designated Owner.
- Continue using Auth0 Free and hosted Universal Login. Do not require a paid
  feature or collect passwords in this application. The separate marketing
  site is outside this repository; document an integration contract rather
  than assuming access to it.
- Keep organization selection and switching separate from organization
  administration. Use the plain label **Organizations**, not “Organization
  Center.” A person's account settings are global, not organization-specific.
- Product-specific roles and access, custom roles, billing, subscriptions,
  seat counting, and billing-account ownership are deferred. Do not assume
  organization administrators automatically access product content.
- A user may own multiple organizations; no organization-count limit has been
  agreed. Different email domains do not automatically imply different
  organizations or permission to join one.

## Implemented behavior and design context

- The application creates a local user during verified organization onboarding,
  valid invitation acceptance, or standalone registration. An Auth0 identity
  can exist without a local user.
- The current organization roles are **Owner, Admin, and Member**; Manager and
  product-specific roles do not govern organization administration. Old role
  codes are not assignable; migration history and existing references still
  require care.
- Role and permission definitions are code-defined and seeded into protected
  database tables; live authorization consults persisted grants. Ownership
  and other sensitive operations also have explicit safeguards. Changing
  defaults requires a reviewed migration and updates to dependent behavior,
  not just changing a UI label.
- Users start at a searchable Organizations list, even with one active
  organization. Explicit invitation flows and authorized
  deep links take precedence. With no active organizations, the chooser offers
  creation and keeps archived-owner recovery discoverable.
- The list provides distinct **Open** and permission-gated **Manage** actions
  and a creation action. The organization header links back to the list;
  collapsible navigation is account-wide on the list and organization-specific
  inside an organization. The global account menu includes sign-out.
  Accessibility and mobile behavior still require manual verification.
- Include a user-controlled, global **Display name** in My profile,
  stored in the application database and initialized to the account email.
  Offer it after authentication in the portal, including for invited users,
  rather than requiring it to register or accept an invitation. Optional
  image uploads and browser-local appearance settings were added later.
- Do not add a name field to invitations for now. An inviter's suggestion may
  be wrong or expose personal information, and must never overwrite an
  existing user's global profile. A display name is not necessarily a legal
  full name; the user controls it.

### Display-name and Auth0 signup constraints

The preferred signup experience would collect a display name directly at
Auth0, but its documented Universal Login custom fields require a custom
domain and custom page template. The tenant's partials screen currently
reports missing domain and page-template prerequisites; a custom domain was
previously shown as verified elsewhere, so that discrepancy is unresolved.
Earlier plan comparison showed the necessary template customization was not
available on the current Free plan. Do not upgrade or change Auth0
configuration to work around this without confirming availability and impact.
No signup-field configuration has been changed.

The portal stores the display name in the application database, initially
the account email, and does not synchronize it to Auth0. Display it in profile
settings and beside the signed-in user's avatar, not in organization member
views. An email address should not be exposed where the viewer is not
authorized to see it.

Only the authenticated account holder may update their own value: derive the
target from the trusted identity, never from a client-supplied user ID. Apply
reasonable length and whitespace validation, output-encode it as text, surface
failures, and avoid logging its value. Handle profile edits, concurrent updates,
and existing users without requiring an invitation or a new sign-in.

References: [Auth0 signup and login prompt customization](https://auth0.com/docs/customize/login-pages/universal-login/customize-signup-and-login-prompts)
and [identity-provider profile synchronization](https://auth0.com/docs/manage-users/user-accounts/user-profiles/configure-connection-sync-with-auth0).

## Decisions and release work

- The implemented roles and permission matrix are documented in
  [architecture](ARCHITECTURE.md#organizations-membership-and-permissions);
  verify edge cases and tenant isolation in the target environment. Product
  permissions are separate and deferred.
- The Organizations list, scoped navigation, and global account menu are
  implemented; verify their accessibility and real browser journeys. Billing
  remains deferred.
- Verify standalone account creation, recovery, invitation and deep-link
  precedence, and account deletion or blocking states with real integrations.
  An Auth0 identity remains distinct from a local account.
- Establish a reviewed transition for existing role codes, memberships,
  invitations, historical records, and clients. The user says databases are
  empty and they are the only developer/tester, but verify each target and
  migration history before choosing a transition. Never reset a database,
  rewrite applied migrations, or discard audit data merely on that assumption.
- Verify database-backed display-name updates and upgrades in the target
  environment. Verify optional image storage and browser-local appearance
  separately; see the current guides linked above.

## Implementation phases and checkpoints

- [x] **1. Baseline and design (local).** Inspect the current feature-first backend,
  SPA, routes, migrations, tests, and technical docs. Record the approved
  permission matrix and state transitions, and identify API/SPA rollout
  compatibility. Remaining environment-specific decisions and checks are
  tracked above and below.
- [x] **2. Independent accounts (local).** Design and implement verified local account
  provisioning independent of organization creation. Make retries and
  concurrent first sign-ins safe, preserve identity uniqueness by trusted
  issuer and subject, handle blocked/deleted accounts explicitly, and ensure
  existing onboarding and invitation journeys remain compatible. Do not
  automatically link identities based only on matching email.
- [x] **3. Roles and authorization (local).** Implement the approved organization
  permission matrix end to end: catalog, seed data, migration, API
  contracts, permission checks, explicit Owner rules, database protections,
  UI permissions, and tests. Preserve transactional authorization rechecks,
  delegation limits, MFA requirements, audit, and the one-Owner invariant.
  Avoid replacing server authorization with hidden controls or token role
  claims. Keep product roles out of the organization catalog.
- [x] **4. Navigation and administration (local).** Implement zero/one/multiple
  organization journeys, selection and switching, explicit Open versus Manage,
  create-organization access for eligible users, global account actions, and
  responsive, keyboard-accessible collapsible navigation. Keep search and
  sorting server-side across all pages; do not infer a single organization
  from only the current page. Preserve invitation and authorized deep-link
  destinations and existing administration, archive, and recovery flows.
- [x] **4a. Global display name (local).** Implement the user-controlled
  database-backed profile flow described above, accessible without an
  organization and after accepting an invitation. Apply server-side authorization,
  validation, explicit errors, restricted database access, and tests.
  Neither signup nor invitation acceptance depends on setting a name.
- [ ] **5. Verification and documentation.** Complete the remaining acceptance and
  environment checks below; local implementation and technical documentation
  updates do not establish release readiness. Exercise the acceptance cases
  below; fix regressions. Update affected technical architecture, API contracts,
  Auth0 and local setup, contributor guidance, and existing plans to distinguish
  implemented behavior from deferred work. Keep deployer-specific information
  out of public docs. Update deployment/pipeline documentation or code only
  where required by verified changes; migrations remain separately approved
  unless a later decision changes that policy.
- [ ] **6. Release handoff.** Record actual checks and results, unresolved decisions,
  provider limitations, migration/rollout order, worktree status, and next
  steps here. Do not claim production readiness, provider enforcement, a
  completed deployment, or a passing test without evidence.

## Engineering standards

- Apply SOLID and DRY pragmatically, with clear responsibilities and minimal
  abstractions. Follow `.editorconfig`, proper spacing, strong folder-aligned
  namespaces, and existing feature-first boundaries. Use one appropriately
  named type per file where the established pattern calls for it. Endpoints
  call application services/readers directly; do not introduce a mediator or
  unnecessary architectural layers.
- Document C# public, protected, and internal types **and their members**,
  including constructors, properties, parameters, type parameters, and return
  values as applicable. Use accurate XML documentation and `inheritdoc`
  where appropriate; do not add meaningless boilerplate. Follow existing
  build and formatting rules.
- Use idiomatic, maintainable React and TypeScript with the existing Vite,
  Material UI, React Router, Auth0 SDK, and feature-first/shared-client
  patterns. Preserve type safety, accessibility, responsive behavior, clear
  loading/empty/error states, and existing test conventions. Comments should
  clarify non-obvious intent, not narrate code.
- Use explicit errors and meaningful logs without leaking secrets or personal
  data. Preserve server-side tenant isolation, current membership and
  permission checks, verified email and identity requirements, least
  privilege, atomic mutations/audit, idempotency, rate limits, and MFA policy.
  Invitation secrets must not leak into logs, analytics, or referrers.
- Review repository-wide standards and patterns as requested, using existing
  formatters, linters, builds, and targeted inspection. Record the scope and
  findings honestly; a tool pass alone does not prove all practices are
  correct. Avoid unrelated rewrites. Update affected technical documentation.

## Acceptance and release checks

- [ ] Verified signup and sign-in create or retrieve the same eligible local
  account safely without an organization; unverified, blocked, deleted, and
  failed-provider cases fail safely. Retrying or simultaneous requests do not
  create duplicate local identities.
- [ ] A user with no active organization sees the intended empty state and can
  create an organization or sign out; an owner of archived organizations can
  find the authorized recovery path. Users can choose and switch organizations
  across paged results, including when there is only one active organization.
- [ ] New and existing users can review and accept a valid invitation only
  after trusted email verification and matching checks. Verify invalid,
  expired, revoked, replayed, concurrent, and mismatched-account cases.
  Authorized deep links and invitations survive authentication appropriately;
  inaccessible destinations never disclose tenant data.
- [ ] Test the approved matrix for Owner, Admin, and Member at the API and UI,
  including denied operations, escalation attempts, multi-organization
  isolation, ownership transfer, archive/restore, removal, and transactional
  rechecks. Role changes in one organization must not change another.
- [ ] Validate keyboard, screen-reader semantics, focus management, mobile
  navigation, loading/error states, and accessible names for icon-only
  collapsed navigation. Run existing automated accessibility checks and
  appropriate manual checks.
- [ ] Verify a user can set, change, and view their own display name with zero
  or multiple memberships. Existing/invited users retain control of their
  profile; missing or failed profile data does not break signup or invitation
  acceptance. Test unauthorized cross-user edits, invalid input, safe display,
  database failures, and account deletion cleanup.
- [ ] Run focused backend and frontend tests first, then the relevant broader
  suites, build, lint, formatting/documentation checks, and migration tests.
  Verify clean database provisioning and supported upgrades without destroying
  existing data. Verify actual deployment compatibility and Auth0 behavior
  separately; retain existing production gates where not demonstrated.

## Progress log

- December 17, 2026: Plan created from the design discussion. No implementation
  or deployment performed for this plan; all implementation phases remain open.
- December 17, 2026: Added the Auth0-backed display-name direction. Auth0's
  partials screen reports unmet prerequisites, so no provider setting was
  changed. Invitation-name collection and SendGrid changes are not currently
  needed; reevaluate only if requirements change.
- December 18, 2026: Implemented standalone accounts, the guarded role
  transition, chooser and navigation, and opt-in display-name editing. The
  latter requires a separate Auth0 Management API client with tenant-wide
  permissions; no credentials or provider settings were changed. Auth0
  behavior across supported connections and the real configuration remain
  unverified. The final automated suites passed as recorded above; perform
  the remaining release checks before deploying. Display-name editing remains
  disabled until a separately reviewed client is configured and real provider
  behavior has been verified in a non-production tenant. No deployment was
  performed.
- December 18, 2026: Replaced the Auth0-backed name with an application
  database value defaulting to email; no Auth0 write credentials are required.
- Removed obsolete role entries, cross-version lock and browser recovery
  compatibility, and the Auth0 verification-job endpoint. Managed verification
  resend remains available when enabled in both the API and SPA.
