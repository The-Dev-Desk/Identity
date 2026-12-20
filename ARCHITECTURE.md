# Identity first-release architecture

**Status:** This is the target architecture, not a claim of production readiness. The API, worker, migration and local development infrastructure use SQL; disposable-container tests do not establish Azure SQL compatibility. Release depends on target-environment verification and the operational decisions below.

## Scope and shape

Identity is a multi-tenant IAM backend shared by SaaS applications. The first release targets **one API, one Azure SQL Database and one worker**, primarily for invitation email and durable retries. These are deployment components, not separate domain services. Aspire or Docker Compose may support local development; neither changes the production topology. Keep the existing .NET, EF Core and observability foundation where useful, without adding infrastructure solely for architectural symmetry.

Auth0 hosts login, password reset and MFA. The API owns tenant authorization and business data; Auth0 owns authentication credentials and MFA enrollment. The worker sends invitations through SendGrid, and the optional managed verification flow sends through SendGrid directly from the API. Auth0's other email-based workflows have separate delivery requirements. An Azure deployment can use managed secrets and application monitoring. Each deployer must use their own infrastructure and provider accounts.

The code is organized feature-first within the API, application, contracts and persistence projects, while domain rules and shared infrastructure retain their own boundaries. Larger application features group related files by use case, not by a mandatory commands/queries or services layer. Endpoint handlers call application services or reader ports directly; there is no mediator. See the README's feature navigation and contribution pattern for where to add an operation. This organization does not imply that every workflow is already a fully isolated vertical slice or a separate deployable service.

```mermaid
flowchart LR
    User[User / application] -->|Hosted login| Auth0[Auth0]
    User -->|Bearer token| API[Identity API]
    API --> DB[(Azure SQL Database)]
    API -->|Verification tickets and profile checks| Auth0
    API -->|Managed verification emails| Mail[Email provider]
    Worker[Invitation worker] --> DB
    Worker -->|Invitation emails| Mail
    Auth0 --> Logs[Auth0 security logs]
```

API keys, webhooks, impersonation, complex platform HTTP/recovery features and custom audit archive inspection are **deferred**, not first-release capabilities. Existing code or data for deferred features does not imply they are enabled or approved for release. No tenant role implicitly grants platform access.

## Identity and tenant isolation

* Use Auth0 Universal Login and hosted password reset. Public clients use OIDC authorization code with PKCE; do not collect passwords in the API. Validate token signature, allowed algorithms, issuer, audience and lifetime, including signing-key rotation. Map identities by trusted `(issuer, subject)`, never email alone.
* MFA is a release requirement for administrators, including tenant owners and administrators and operators with administrative privileges. Enforce it in Auth0 and require trustworthy provider-issued assurance for administrative access; fail closed when it cannot be verified. Apply the same protection to other users exercising delegated administrative permissions. For test-only MVP development, `Iam:TenantMfaRequired=false` permits allowed human clients without MFA, increasing account-takeover risk; do not use real users or data in that mode.
* Every tenant operation resolves an explicit tenant and checks current user status, organization status, active membership and permission server-side. A client-supplied tenant ID is a selector, not proof of access. Tenant-owned queries and relationships must be tenant-scoped; global query filters alone are insufficient. Prevent cross-tenant disclosure and access.
* Standalone account registration, onboarding, authenticated tenant discovery and invitation acceptance are explicit pre-tenant exceptions and do not grant access to existing tenant data. Registration, onboarding and invitation acceptance require a verified identity/email from a trusted provider signal or server-side verification; failure or absence fails closed.
* Anonymous invitation preparation is a rate-limited pre-authentication exception. It validates the invitation secret and active organization before returning recipient-specific login guidance; it never creates membership or replaces verified-identity checks during acceptance. Previously accepted invitations disclose no email during preparation.
* Managed verification uses a short-lived encrypted handoff and checks Auth0's current profile and any invitation before continuing. The link and handoff are bearer secrets; do not put them in logs, analytics, or email tracking. Verification does not itself grant membership.

## Organizations, membership and permissions

The active fixed roles are `Owner`, `Admin`, and `Member`; there are no tenant-defined roles. `Manager`, `User`, and `ReadOnly` are not returned by the current role catalog or assignable. The role transition requires a reviewed migration and coordinated rollout, not an automatic conversion; see [operations](https://the-dev-desk.github.io/platform/identity/operations/#azure-infrastructure). Authorization uses permission keys and current membership, not untrusted token role claims. The tenant permission catalog is:

| Permission | Owner | Admin | Member |
|---|:---:|:---:|:---:|
| `organization.read` | ✓ | ✓ | ✓ |
| `organization.write` | ✓ | ✓ | |
| `user.read` | ✓ | ✓ | |
| `user.write`, `user.delete` | ✓ | ✓ | |
| `membership.read` | ✓ | ✓ | |
| `membership.write` | ✓ | ✓ | |
| `invitation.read`, `invitation.write` | ✓ | ✓ | |
| `audit.read` | ✓ | ✓ | |

`audit.write` is internal only. `user.delete` is required to remove a user's membership from an organization; it permits tenant-scoped removal or disabling, not physical deletion of a global identity or audit history. `membership.write` covers other membership administration, including permitted role changes, but does not permit removal. Ordinary tenant operations cannot globally disable a user across organizations. Grants must not exceed the actor's effective permissions; `Owner` cannot be assigned by ordinary role editing.

* An organization has exactly one designated owner with an active owner membership. Ownership transfer is initiated by the current owner, locks and checks the relevant state, atomically changes the previous owner to `Admin`, assigns the new owner `Owner`, updates the organization and records the action. Transfer to the current owner is rejected.
* Membership is unique per organization and user. The owner cannot be removed. Removing a user's final membership leaves their account and external identity intact; it does not delete the account. Archiving or disabling an organization preserves ownership, memberships and audit history while blocking ordinary tenant access.
* Onboarding atomically creates the local user and external-identity mapping, organization, owner membership and audit record. Creating another organization similarly creates its owner membership. Retriable creation is idempotent; database and Auth0 operations cannot share a transaction, so handle failures and reconciliation explicitly.
* An invitation specifies an organization, normalized email, non-owner role, expiry, state and single-use secret hash. Creating it does not create membership. Acceptance requires the secret and an authenticated, verified identity matching the invitation email; acceptance, membership creation and audit are atomic. Existing and new users may accept. Expiry, revocation and concurrent acceptance must be handled safely.
* Display names belong to the application account, default to its email address, and can be changed only by the authenticated account holder. They are stored in the application database, not synchronized to Auth0, and cleared during account deletion.
* Optional profile photos and organization logos use authenticated API reads from private Blob Storage. Validated, metadata-stripped images are staged in SQL and applied under per-slot blob leases with bounded recovery; deletion and restore require coordinated SQL, blob and journal handling. See [image storage operations](https://the-dev-desk.github.io/platform/identity/operations/#profile-and-organization-images). Production deletion and cross-store restore remain unresolved.

Enforce these invariants transactionally and with appropriate Azure SQL Database controls, including concurrent and direct-SQL paths accessible to runtime identities. Core mutations use stored procedures and a transaction-owned database-wide application lock; runtime roles cannot directly mutate protected core tables. Procedures reject snapshot-isolation transactions. Database administrators and migration credentials remain a separately controlled trust boundary.

The SQL schema uses C# property names for mapped columns. Ordinal-sensitive identities and idempotency keys are stored as UTF-8 bytes with a sentinel so case, trailing spaces and trailing zero bytes remain distinct. Queue operations use SQL locking and fenced leases; local tests cover concurrent claims, rollback, replay, audit safeguards and restricted roles. Verify these semantics, effective permissions and monitoring against Azure SQL before release.

## Invitations and worker

Commit invitation state, audit and durable delivery work in the same database transaction; make no external call inside it. The worker claims available jobs with a lease, records attempts and outcomes, and retries transient failures with bounded exponential backoff and jitter. Reclaim abandoned leases; after a configured retry limit, alert and use a controlled, audited operator replay procedure. Email delivery may occur more than once after a timeout or crash; single-use acceptance prevents duplicate membership. Do not promise exactly-once delivery.

Store invitation secrets only as hashes for validation. If delivery requires retaining the original token, encrypt the short-lived delivery material at rest using a managed, rotation-capable key accessible only to the API and worker; remove it after successful delivery or expiry. Never log invitation tokens or links. Operational cleanup must not delete audit records.

## Audit, security and operations

* Record meaningful security and business changes, including onboarding, membership and role changes, invitations, ownership changes and operator actions. Audit records include actor or explicit system identity, action, target, time, tenant where applicable, correlation ID and a reason where required; sanitize before/after details. Never record credentials, tokens, invitation links or unnecessary personal data. Persist an action and its audit record atomically where they share the database; record external-operation outcomes only after confirmation.
* Audit records are append-only for runtime identities. Restrict privileged database access and monitor it. Preserve existing audit records and make retained records available through the approved tenant-scoped `audit.read` capability. Auth0 security logs remain available through Auth0 or a supported secure log export; configure retention, monitor access and failures, and distinguish actual login events from ordinary API requests. Do not depend on custom archive inspection for release.
* Use TLS for public traffic and protected service connections, least-privilege identities and database roles, managed secrets and key rotation. Do not place secrets in source control or telemetry. Separate runtime and migration privileges. Protect administrative access, rate-limit sensitive endpoints, validate inputs and return non-disclosing errors.
* Configure database backups and an appropriate recovery policy. Perform and document a restore test, including the keys and access needed to recover protected data. Set retention and recovery objectives before release; backups alone do not replace audit retention.
* Monitor API and worker health, authentication/authorization failures, invitation queue age, retries and dead letters, email failures, database health and Auth0 security-log availability. Alert responsible operators, use correlation IDs and sanitized structured logs, and test alert routing. Public CI runs unit and SQL Server integration tests, checks migrations, and builds and scans images. After successful checks on `main`, it can publish all images and deploy the development worker, API, and SPA. Database migrations require a separately approved operation; production and infrastructure are not deployed. Azure SQL-specific behavior must also be verified in the target environment before release.

There is no first-release platform administration or recovery HTTP surface. Exceptional support and recovery use a documented, controlled operator procedure with individually attributable human identity, MFA, least-privilege/time-limited access, an explicit reason, approval appropriate to the action and an audit record of the request and outcome. The procedure must preserve tenant isolation and ownership/membership invariants, avoid shared operator accounts and be tested before reliance on it. It is not a bypass for untracked direct database changes.

## Safe transition and release verification

The initial SQL migration can be applied to a new, empty database without a data migration. Before changing an existing database or deployment, verify the target, preserve its migration history and data, and review the transition. Local tests use disposable SQL Server containers. The Terraform configuration, managed identities, role provisioning, networking, monitoring procedures and migration job require validation in each target environment before deployment or release.

For every deployment, preserve audit records, applied migration history, backups and data required for recovery, investigation or retention. Use additive, compatible migrations and verified backfills where needed. Any data disposition requires an explicit approved retention and legal/operational review.

Keep any existing audit archive and its records until an alternative has demonstrably equivalent retention, integrity, access controls, recoverability and operational access for the required retention period. Verify migration/reconciliation and restore or retrieval before a separately approved retirement; never discard the sole retained copy. Custom archive inspection is deferred, not permission to stop preserving or accessing historical records.

Before release, verify the role matrix and tenant isolation, Auth0 MFA and verified-email behavior, onboarding and invitation atomicity, ownership and membership-removal invariants under concurrency, durable retry and replay, audit restrictions and retention, Auth0 log access, backup restore, operator procedure and monitoring. Exercise real provider integrations separately from deterministic tests. Record unresolved risks and approvals; successful testing or this architecture does not promise an audit outcome.
