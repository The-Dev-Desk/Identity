# Operations and deployment

## Operations and deployment

The [Terraform configuration](https://github.com/The-Dev-Desk/Identity/blob/main/infra/terraform/README.md) defines the proposed
Azure resources but has not been verified live. Do not apply it or import existing
resources until its deployment behavior and plan have been reviewed.

### Azure infrastructure

Provision existing subnets/private DNS, database users and role memberships, secret values, image access, backups, and alert destinations separately. Principal IDs are used for role assignments; Client IDs select user-assigned identities. Review obsolete grants, egress, regional availability, cost, and effective permissions. Serialize migration executions and restrict migration-job permissions. Mock-plan checks do not verify Azure identity, networking, permissions, or probe isolation.

The user-name removal migration permanently drops stored names and cannot be
rolled back. Verify a restorable backup before applying it. The subsequent
normalized-email uniqueness migration stops with error 51111 if non-redacted
accounts have duplicate normalized emails. Resolve duplicates through a
verified administrative recovery process before retrying; do not merge
identities based on email alone or put email addresses in logs or tickets.

Apply the membership-removal migration before deploying an API that permits
removing a user's final membership. Rolling that migration back is blocked
while any user has no memberships; reconcile those users before attempting a
downgrade. Do not delete user accounts or data merely to make rollback possible.

The Owner/Admin/Member role migration stops with error 51220 when legacy
`Manager`, `User`, or `ReadOnly` memberships or invitations of any status exist.
Inventory each target database and migration history, preserve audit data and
backups, and establish a reviewed transition before retrying; do not assume a
database is empty or discard assignments. The migration removes the legacy
role rows and their grants; historical migrations remain intact. Rollback stops
with error 51221
if any membership or invitation references `Member`; a reviewed transition is
required. Coordinate deployment so old and new application versions do not
serve traffic against the catalog concurrently. Verify backup, migration,
runtime permissions, and deployment order in the target environment.

The `RestrictMemberDirectory` migration removes `user.read` and
`membership.read` from the Member role. Apply it before relying on directory
privacy; rolling it back restores those grants. Coordinate the API and SPA
rollout so the member-count endpoint is available to the updated dashboard.

The API, web, worker, and migration images update their OS packages during the build. Rebuild all images regularly with fresh base images and without cached package-update layers (for example, `docker build --pull --no-cache` with the appropriate Dockerfile), then scan and review each resulting image before deploying its digest. Previously built images are not patched automatically.

### Deployment automation

After CI checks succeed on a push to `main`, the development workflow builds,
scans, and publishes immutable API, SPA, worker, and migration images to GHCR.
It then deploys the worker, API, and SPA in that order. The worker remains
stopped. The migration image is published but never executed by the push
workflow. Production and infrastructure are not deployed.

Configure the `development-worker` GitHub environment to allow only protected
`main`. Set environment secrets `AZURE_CLIENT_ID`, `AZURE_TENANT_ID`,
`AZURE_SUBSCRIPTION_ID`, `WORKER_RESOURCE_GROUP`, `WORKER_NAME`, `API_NAME`,
and `WEB_NAME`. The apps must be in the same resource group. Configure public
environment variables `VITE_AUTH0_DOMAIN`, `VITE_AUTH0_CLIENT_ID`,
`VITE_AUTH0_AUDIENCE`, and `VITE_MANAGED_VERIFICATION_ENABLED` (`true` or
`false`). These values are embedded in the SPA; never put credentials there.
Set the verification flag to match the configured API. Identifiers stored as
secrets are masked only on a best-effort basis.

The Azure federated identity must trust only this repository and environment.
Give it Container App read/write and revision read permissions scoped separately
to the three development apps, plus revision deactivate for the worker. App
write permits more than an image change: protect workflow and environment
changes. All four GHCR packages must grant this repository's Actions token
write access; grant Actions read access to the migration package for the
manual workflow. The apps and migration job also need their own pull access.
Existing unlinked packages require an explicit Actions access grant. Verify
permissions and the first run; authentication retries once.

Before enabling deployment, independently verify that the development database
has the expected migrations and set the `development-worker` environment
variable `MIGRATION_BASELINE_TREE` to the migration directory's Git tree hash:

```powershell
git rev-parse HEAD:src/Identity.Infrastructure/Persistence/Database/Migrations
```

The deployment refuses a missing or different hash, even on a later unrelated
push. This is an operator attestation, not a database inspection: do not update
it until the database and migration outcome are verified. It detects changes in
that directory, not every possible schema-affecting change. Review schema
compatibility on every release and coordinate breaking changes separately.

Deployment refuses an active worker, command overrides, or any of its four
processing flags not explicitly `false`; deletion flags must be absent or
`false`. It waits for the new worker revision and attempts to stop all worker
revisions, including after update failure. The API and SPA must be
single-revision apps; deployment waits for each new digest to become healthy
and receive all traffic. Existing images are not restarted. A new push can
still occur during a deployment. Inspect revisions after failure or cancellation:
runner termination, Azure errors, or asynchronous updates can prevent cleanup.
Never enable invitation delivery as part of automation.

#### Controlled development migrations

The separate `Migrate development database` workflow is manually dispatched on
`main` and requires the `development-migration` environment. Configure that
environment to allow only protected `main` and require a reviewer. Where a
second qualified operator is available, prevent self-review; otherwise the
initiating operator can provide the separate approval. Disallow administrator
bypass.
Create a separate Azure OIDC identity for that exact environment and configure
its `AZURE_CLIENT_ID`, `AZURE_TENANT_ID`, `AZURE_SUBSCRIPTION_ID`,
`MIGRATION_RESOURCE_GROUP`, and `MIGRATION_JOB_NAME` environment secrets.
The federated credential subject must match the GitHub token's exact subject;
repositories using immutable OIDC subjects include the owner and repository IDs.
Provision a manual, single-replica Container Apps job named `migrate` at the
container level, with no retries, init containers, or command overrides, and
with its own restricted migration SQL identity, secrets, registry access, and
network access. No job is created by the workflow.

Scope the migration identity's Azure permissions to that job: job read, write,
start, and execution read, plus managed-environment read if required. Job write
can change its configuration. Do not grant wildcard job actions: they can
expose secrets. Even job start permits overriding the execution template and
can expose the job's secrets and managed identities; treat this identity and
its workflow as privileged.

Review the migration and old/new application compatibility, verify a
restorable backup, and stop conflicting operators or jobs. Select the migration
image digest published by the successful release-image job for the current
`main`, dispatch the workflow with that digest and `APPLY`, and obtain the
required approval. The workflow checks the image revision, refuses an active
execution, updates the job image, starts its configured template without an
execution override, and reports the result. A failed or timed-out run may
have partially changed the database: inspect it before any retry. Workflow
concurrency does not prevent someone starting a job outside GitHub.

For the currently reviewed lifecycle migrations only, a temporary one-time
development exception permits an explicitly approved run without a verified
restorable backup. The exception requires the exact migration tree, a
`development-migration` environment variable named
`MIGRATION_BACKUP_WAIVER_RUN_ID` matching the dispatched run ID, the first run
attempt, and confirmation `APPLY-WITHOUT-VERIFIED-BACKUP`. It records the
exception in the run log and summary and still requires environment approval.
Remove the variable after the run and remove this temporary exception from the
workflow. Do not retry a failed or uncertain migration under the exception.

After success, independently verify the target database and schema, update
`MIGRATION_BASELINE_TREE` to the reviewed commit's tree hash, and rerun the
failed development deployment job. A successful job alone does not establish
backup recoverability, data correctness, or application compatibility. The
manual job and first real migration must be verified in each environment.

Production deployment still requires reviewed code, immutable image digests,
least-privilege short-lived credentials, protected state, a reviewed saved plan,
and a separately verified private-network runner and image publication path.
Never run untrusted public pull requests on a privileged self-hosted runner.

### Profile and organization images

Image operations are opt-in. Before deploying the version-aware API, apply the
image-slot migrations, then `ImageBlobVersionColumns` followed by
`ImageBlobVersions`, using the controlled process.
Before setting `Images:Enabled=true`, deploy a compatible API
and provision a private `images` container. Configure `Images:ServiceUri` as
the HTTPS Blob service origin and `Images:ManagedIdentityClientId` as the API's
user-assigned identity client ID (omit the latter only for a system-assigned
identity). Grant that identity Blob Data Contributor at container scope.
Require TLS and Entra authentication; disable anonymous access and shared keys.
The development Terraform option `image_uploads_enabled` supplies these API
settings when storage and IAM are enabled. Verify the identity can actually
read, write and lease blobs from the deployed API network before enabling
traffic; a role assignment or successful ARM deployment alone is not proof.
The API checks container privacy and SQL execution permissions, then creates,
leases and deletes an empty uniquely named probe blob at startup. Its deleted
probe may be retained by blob soft-delete policy.

Uploads are normalized before transactional SQL staging. A recovery host
replays pending writes with a blob lease; a pending slot is not readable.
Monitor image recovery errors and 503 responses, and do not disable recovery
while image operations remain pending. The development deletion worker must
use the same image container as the API: account deletion and eligible
organization purge fence concurrent writers, clear the blob and remove the SQL
slot before completion. If a separate worker uses managed identity, configure
its own client ID and grant it container-scoped access; the API identity's
assignment does not grant access to the worker. Terraform configures the API
identity only because the Azure worker does not run the local deletion workflow.
Image cleanup is part of the existing **local, enrolled Development-only**
deletion workflow; production-safe account and organization deletion is not
implemented. Do not claim production deletion or compliance readiness based on
this feature.

The local external deletion journal protects against exposing a restored
database inconsistent with recorded deletions. Stop all enrolled hosts before
recovery; startup can replay organization purges only when a matching SQL
reservation and journal intent prove the operation. An intent without a
reservation is ambiguous and fails closed: do not cancel it or expose the
database without an operator-led investigation and verified recovery evidence.
Apply the existing [deletion recovery procedure](#opt-in-local-development-deletion-and-purge).
SQL backups can contain pending image bytes; blob soft delete retains previous
content for seven days in the provided infrastructure. Neither removal nor
overwrite guarantees immediate physical erasure. Set and document retention,
access, costs and legal requirements for SQL backups, blob soft deletion and
emulator volumes.

SQL restore and blob state are not an atomic backup. A database restore can
make slot state disagree with a later blob version; the journal alone does not
reconstruct arbitrary image versions. When storage returns a blob version ID,
image finalization records it with the SQL slot. Finalization also records a
SHA-256 hash of the staged bytes so a future restore can verify the exact
content; treat this fingerprint as sensitive metadata. Older writes, writes by
older API versions, and writes without blob versioning can have no recorded ID.
Older writes can also lack a hash. A pending slot still refers to its previous
completed write, and a deleted slot retains neither value. These values alone do
not prove that the version still exists,
is safe to restore, or matches current deletion and hold requirements. Keep
services stopped, evaluate both
stores and deletion evidence, and reconcile or restore a tested consistent
image set before serving traffic. Establish and test a production restore and
erasure procedure before production use.

#### Read-only image recovery evidence check

After restoring images and SQL, an operator can check current blob bytes and
the recorded historical blob version against SQL fingerprints. Stop all image
writers and keep them stopped through the check and subsequent recovery
decisions. Apply the
The restored database must include both `ImageBlobVersionColumns` and
`ImageBlobVersions`; neither migration backfills old fingerprints. Pending
slots or slots without a fingerprint fail the check.

Grant the unassigned `ImageRecoveryEvidenceReader` SQL role temporarily to an
approved, individually attributable operator identity. Grant the managed
identity used by the verification process read access to the private image
container, and independently audit who runs it. Use a separate SQL
connection in `ConnectionStrings:ImageRecoveryVerification`; configure
`ImageRecoveryVerification:ExpectedDatabase` with the exact database name and
`ImageRecoveryVerification:ExpectedContainerUri` with the exact container URI
without a query or credentials, for example
`https://<storage-account>.blob.core.windows.net/images`. Configure `Images:ServiceUri` and, when needed,
`Images:ManagedIdentityClientId` for that same container. Run:

```powershell
dotnet run --project src\Identity.Worker -- --verify-image-restore
```

The command reads SQL, current blobs, and each SQL-recorded blob version without
changing them. It fails when there are no slots or on a pending slot, missing
fingerprint, missing current blob, unexpected length, or current content
mismatch. It reports recorded historical versions that are missing or do not
match the SQL fingerprint, and exits with code 2 when any slot lacks a
verified version or an empty untracked blob needs review. A matching historical
version is evidence that the version's bytes match SQL; it is not an approval
or an automated restore. Empty untracked current blobs may be
deletion-fence tombstones and can still contain linkable names; do not remove
them without a reviewed fencing procedure. The
failure reports a SQL slot's ordinal, not its identifier; use
`dbo.usp_ListImageRecoveryEvidence` with bounded pages for an authorized
investigation. Protect identifiers and fingerprints. This check downloads
every current image and every recorded version, and queries SQL for every
current namespaced blob; it may incur data-transfer and operational costs.
Revoke temporary access when
finished. If images were never used, independently verify that inventory rather
than treating an empty database as a successful check.

This is **not** a coordinated restore or release approval. It does not fence
writers, restore versions, inspect unrecorded historical versions, deleted
blobs or other namespaces, prove the current hold or deletion inventory,
prevent resurrection, or verify backup freshness. Matching
results are meaningful only for the selected, quiesced stores and do not replace
independently protected evidence or a production-like restore rehearsal.

### Credential rotation and expiry

Maintain an environment-specific inventory for each credential in use. Record
its purpose, owner, where it is managed, expiry status, next review or
rotation, affected services, and verification and rollback results. Keep actual
expiry and rotation dates in private operations records, not this public guide.
Never record credential values, private keys, or key IDs in the inventory. A
rotation date is not necessarily a provider-enforced expiry. Reconcile the
inventory with each environment; the list below is not proof that every live
credential has been found.

| Credential or key | Expiry to check | Rotation and verification |
|---|---|---|
| Internal API TLS certificate and private key | Certificates have an expiry. | Monitor expiry, update web trust before changing the API certificate, verify TLS and rollback, then retire old trust. |
| Public web and other external TLS certificates | Certificates have an expiry. | Identify provider-managed and custom certificates, monitor renewal, and verify browser and service TLS after renewal. |
| Auth0 token-signing keys and certificates | Check provider certificate expiry and the active/next key status. | Test rotation in development; verify JWKS refresh and validation of still-valid tokens before retiring an old key. |
| Auth0 Management API application credentials | Provider settings may include credential expiry. Check profile lookup, verification-ticket, and provider-log clients separately where used. | Replace the affected client credential, update its consumers securely, verify the integration, then revoke the old credential. |
| SendGrid API keys | Check the provider and any secret-store expiry metadata. Inventory invitation delivery, managed verification, and Auth0 email credentials separately where configured. | Replace each key with appropriately restricted access, update its consumers, and verify the corresponding email flow before revoking the old key. |
| Registry pull credentials | GitHub tokens can have an expiry. | Replace and update affected registry references; verify image pulls before revoking the old credential. |
| Invitation and verification encryption key | Key Vault secret expiry is optional. An expiry attribute does not by itself guarantee that retrieval is blocked. | Rotate with a new version while retaining old versions needed for queued invitations, unexpired verification handoffs, and backups. Test delivery and recovery before retiring historical keys. |
| SQL passwords or other database credentials | Check expiry wherever password authentication is used; local and migration credentials may differ. | Rotate each applicable credential and verify the affected connection and permissions. Do not introduce passwords where managed identity is used. |
| Other provider, deployment, backup, or recovery credentials | Check each configured service for expiry. | Assign an owner and review date, document the affected systems, and rehearse replacement and recovery. |

Also track expiration and renewal ownership for any domains used by the
application, Auth0, and email.

The GitHub-to-Azure deployment identity uses OIDC rather than a stored client
secret. Managed identities and short-lived access tokens do not require manual
rotation of a stored client secret, but their trust and permissions still need
review. A SendGrid template ID is configuration, not a credential.

An authorized operator should check Key Vault expiry metadata without
retrieving or copying secret values. For versioned Container Apps secret
references, update the reference and restart or deploy the affected revision,
then verify it before revoking the old credential; see the
[Terraform guide](https://github.com/The-Dev-Desk/Identity/blob/main/infra/terraform/README.md#azure-terraform). Verify expiry
monitoring and establish reminders for your environment.

### Cost planning

- **Azure:** Container Apps compute and networking, SQL compute and storage,
  private endpoints and DNS, Premium registry, Key Vault operations,
  observability, backups, state/plan storage, a private runner, and data
  transfer can be billable. Development scale-to-zero does not remove all
  network or storage charges; production SQL and registry have paid baselines.
- **Auth0:** review your tenant's plan, active-user allowances, MFA features,
  and any applicable add-ons.
- **SendGrid:** review sending limits, paid email plans, and domain-related
  costs. Acceptance by SendGrid does not guarantee delivery.
- **GitHub:** private-runner infrastructure and GitHub plan features may cost
  extra; environment approval features vary by repository visibility and plan.

Estimate for your actual region and usage, set budget alerts, and monitor
spending. Alerts are not hard spending caps.

For test-only Azure development, an internal TCP ingress can carry TLS directly
to the API, avoiding reliance on forwarded headers. The web proxy must verify
the API certificate and hostname, and the API's management port must not be
exposed through ingress. A private development certificate needs a tested
rotation procedure and expiry monitoring. Internal TCP scaling from zero
requires a TCP scale rule. With no trusted client address, anonymous callers
can share a rate-limit bucket; the default limits remain per replica.

Health checks and the invitation worker can keep a serverless SQL database
awake. A free-tier database configured to pause at its allowance limit becomes
unavailable until the allowance resets; scale-to-zero does not guarantee
availability or a fixed Azure bill.

### Shared rate limiting

The default in-memory onboarding, mutation, and routine-read limits apply independently on each
API instance. The optional SQL-backed limiter adds one-minute UTC fixed-window
budgets shared by all API replicas using the same database. It applies the
onboarding policy to other `/v1` routes without a recognized policy. Routine
authenticated reads default to 120 requests per minute; anonymous reads default
to 10. Set `Iam:ReadAuthenticatedPermitLimit` and `Iam:ReadAnonymousPermitLimit`
to adjust them. Sensitive onboarding and mutation limits remain separate. Each
policy has a global budget, a source-address budget, and, for authenticated
callers with a `sub` claim, a separate subject budget. The source and subject
budgets use the corresponding anonymous or authenticated policy limit. Requests
must satisfy every applicable budget; all three policies are independent.
Existing per-instance limits still run first and can reject earlier.

To enable, set `Iam:SharedRateLimitingEnabled=true`, supply
`Iam:SharedRateLimitHashKey` as a base64-encoded cryptographically random
32-byte secret, and optionally set `Iam:SharedGlobalPermitLimit` (1-10000,
default 1000 requests per policy per minute). All replicas must use the same
secret, all six policy limits, and the same global limit. Apply the
`ReadRateLimitPolicy` database migration before deploying API instances that use
the read policy. Coordinate the rollout and settings across replicas.
Supply secrets through the deployment's secret manager, never committed
configuration or logs. Source addresses and subjects are stored as keyed hashes,
not plaintext. Expired buckets older than the preceding window are deleted on
the first successful reservation of a new window for that policy; if no further
requests arrive, those hashes remain until that policy receives traffic again.

The shared limiter returns `429` and `Retry-After` when a budget is exhausted.
SQL errors, lock timeouts, and conflicting replica settings fail closed with
`503` and `Retry-After`; monitor these failures and SQL health. The database
checks the key fingerprint and relevant limits within each policy window, but
cannot detect a replica with shared limiting disabled or using another database.
Use coordinated rollout and key rotation: avoid serving traffic from mixed
configurations, wait for the prior window to expire, and verify all replicas.
The source is only trustworthy when the ingress overwrites forwarded headers,
the API trusts only the correct proxy networks, and direct access is restricted.
Otherwise clients may share a proxy/unknown bucket or spoof their addresses.

Before enabling, review and apply the new database migration through the
separately approved migration process, verify the restricted API role can
execute the procedure, and deploy identical configuration to all replicas.
The development deployment's migration baseline guard must not be bypassed.

Local tests use two independent in-process hosts and disposable SQL Server;
they are not an Azure multi-replica or production load test. Each reservation
serializes on a per-policy SQL lock and adds a database round trip. Measure
latency, contention, availability, scale-to-zero behavior, and the agreed
limits under realistic load before rollout. Authentication and CORS preflights
run before this limiter, so an appropriately configured edge control is still
required for those requests and for DDoS protection.

### Monitoring, audit, and retries

- Monitor queue age, failed deliveries, email-provider failures, individual failed checks, missing worker activity, database health, and Auth0 log availability. Monitoring checks are independent but run sequentially, so timeouts can delay subsequent checks. Tune thresholds to the workload and test actual alert delivery.
- The API emits fixed `IDENTITY_SECURITY_FAILURE` markers for `/v1` authentication failures, forbidden responses, and intentional tenant-inaccessible 404s. Ordinary 404s and rate-limited 429s are not counted; these are API response signals, not Auth0 login events. Do not enable request scopes or attach identity/request data through other logging providers.
- The alert example starts at 20 matching responses in five minutes with one-minute evaluation. It expects resource-specific `ContainerAppConsoleLogs`, the configured environment/app, and an existing action group. Verify fresh log ingestion before deployment; missing logs cannot trigger a count alert. Monitor alert and ingestion health separately.
- Audit is append-only for runtime identities and must be retained. The trigger metadata check does not prove historical integrity, privileged-activity coverage, or recoverability. Establish retention and recovery objectives, independently audit privileged access, and perform a documented restore test including encryption keys.
- The [audit retention procedure](audit-retention.md) permits explicitly authorized, bounded audit cleanup only when no registered hold is active. It is not scheduled. Coordinated Development-only account and organization deletion also block on registered holds, but the registry does not establish a production-safe hold or recovery guarantee.
- Invitation hashes validate acceptance; encrypted delivery material is removed after successful send or expiry. Keep required historical encryption keys until recovery and retention needs are satisfied. Maintenance does not delete audit records. Idempotency records expire after 24 hours but remain reserved until cleanup removes them.
- EF automatic SQL retries are **not enabled**. Any future retry must repeat the whole transaction with a fresh context and reacquired authorization/locks, not individual commands. An uncertain commit must be reconciled using the original idempotency key or a current-state read. Never automatically repeat external email or Key Vault operations as part of a SQL retry.
- Auth0 profile and log adapters have separate bounded token caches; a 401 invalidates the relevant token for the next request without replaying the failed request. Provider requests refuse redirects. Sensitive provider requests and `/v1` server requests are excluded from existing OpenTelemetry tracing; other instrumentation must preserve redaction.

### Controlled operator procedures

There is no runtime platform-recovery HTTP surface. Use individually attributable, MFA-protected, approved, time-limited database access with an explicit reason and independent database auditing. Do not use shared operator accounts or runtime credentials. Operator privileges can permit direct changes outside application audit; restrict, monitor, and promptly revoke them.

**Invitation replay:**

1. Investigate and resolve the delivery failure; verify tenant, active organization, pending invitation, and unexpired encrypted material.
2. Call `dbo.usp_ReplayFailedInvitationDelivery` with parameterized `@OrganizationId`, `@ResourceId`, `@Kind`, and `@Reason`. The resource is **`OutboxSecrets.MessageId`**, not the invitation ID. Kind must be `invitation`; reason must be non-sensitive, nonempty, and at most 1,000 characters.
3. Check the returned bit and commit any enclosing transaction even when it is `false`, so the request audit is retained. An exception rolls back and does not establish success; record and investigate it independently.
4. Verify committed audit and eventual outcome, record the result, and revoke access. Replay schedules work; it does not prove delivery.

**Provider-log reconciliation/replay:** use `dbo.usp_ReconcileProviderReceipts` with issuer, a `dbo.ProviderEventIds` table-valued parameter of 1-100 distinct IDs, and reason. It returns audited counts; a match does not prove completeness. For replay, pause pollers, verify retention, and select a known receipt preceding the interval. Call `dbo.usp_ReplayProviderLogs` with issuer, receipt ID, expected checkpoint version, and reason. Verify the committed checkpoint, restart polling, and reconcile; receipts and last successful commit time are preserved. A known anchor may still be too late, and expired provider logs cannot be recovered. Runtime roles are not granted either procedure. Protect provider identifiers and SQL parameters from logging.

These procedures require target-environment provisioning and rehearsal. Preserve any existing audit archive until a separately approved replacement demonstrates equivalent retention, integrity, access, and recovery.

### Organization and identity lifecycle policy

The following is the agreed MVP policy baseline, subject to legal and privacy
review and recovery feasibility and cost validation. A limited Development-only
implementation is described below; production deletion and retention enforcement
are not implemented:

- **Organization closure:** Only the Owner can close an organization. Access
  stops immediately and the Owner can restore it during a 30-day recovery period.
  After that period, its data is eligible for permanent deletion, subject to
  applicable legal holds and other approved exceptions.
- **Account deletion:** A user must transfer ownership of every owned
  organization before deleting their account. An archived organization must be
  restored before ownership can be transferred; otherwise the user must wait
  until the organization is permanently deleted. Deletion removes remaining
  memberships, disables application access, signs the user out of this
  application, and coordinates any provider identity deletion. Before deleting
  an Auth0 identity, verify that it is not needed by another application; if
  its use cannot be established, retain it until an approved resolution.
  Removing an individual membership or closing one organization must not delete
  the user's account or identity. Provider-wide session revocation is deferred
  because it requires an Auth0 Enterprise plan.
- **Holds and exceptions:** Authorized operators place and release legal holds.
  Preserve data subject to a hold or documented legal obligation, including
  applicable audit records and backups, until the exception is released.
  Holds must take precedence over scheduled deletion and retention cleanup.
  The audit cleanup procedure blocks on any registered hold, but other deletion
  paths do not. Production hold controls and an approved end-to-end operator
  procedure are still required.
- **Backups:** Target removal of deleted data from backups within 90 days after
  deletion from the primary system, subject to approved holds and exceptions.
  A restored backup must not resurrect previously deleted data or access.
- **Audit:** Retain records for 12 months from the event by default, configurable
  by the deployment operator from 90 days to seven years, subject to legal
  review, approved holds and other applicable requirements. The database policy
  and hold-blocked, operator-invoked audit cleanup are implemented; automated
  cleanup and hold enforcement for other deletion paths are not.
  Retain only what is needed for security,
  compliance, and operations; prefer pseudonymous identifiers and avoid names
  and email addresses where they are not needed. Pseudonymous identifiers can
  still be personal data. Existing runtime audit records remain append-only;
  handling of existing personal data and the legal-hold process must be
  designed and reviewed before production deletion or audit cleanup is enabled.
- **Disaster recovery:** Target a recovery time objective (RTO) of 24 hours
  and a recovery point objective (RPO) of one hour, subject to feasibility and
  cost validation. Coordinate SQL and blob recovery, including required keys
  and deletion evidence. These are targets, not verified guarantees; test
  restoration and prevent deleted data or access from being resurrected.
- **MFA:** Require MFA for owners, administrators, operators and users
  exercising delegated administrative permissions. MFA is configured by the
  deployment operator; customer-managed organization MFA is deferred from
  the MVP. Live provider verification is deferred from the policy-baseline
  work, but remains a release gate for real users and data. A supported
  provider arrangement must be confirmed.

By default, archived organizations and memberships are retained without automatic
purge. A development-only coordinator,
`OrganizationDeletionCoordinator`, takes an independent database context, an
injected clock, and the enrolled user's fixed journal path. Never initialize a
missing journal after enrollment or restore. `DeleteAsync` takes a stable unique operation ID,
organization ID, expected version, and cancellation token. It requires a connection
assigned only to `OrganizationDeletionRuntime`; no runtime identity is assigned
that role by the migration. It removes memberships, invitations, outbox secrets,
and the organization after at least 30 days, but keeps users and audit records.
An audit-only key retains the original organization ID; existing audit content
may still identify people or the organization. Both the injected and SQL Server
clocks must pass the deadline, and organizations without an archive time are ineligible.
EF callers inserting organizations directly must save them before inserting
their audit events, so the database trigger can create the audit key first.
The purge and operation marker commit in the same SQL transaction. The journal
is committed only after SQL confirms success. A confirmed no-op cancels the
intent; an exception or request cancellation after recording intent leaves it
pending. Its `EnsureSafeAsync` checks organization journal entries and SQL markers and commits a pending entry only
when the matching marker and deleted state are proven. Missing or conflicting
evidence blocks further deletions; never cancel an uncertain intent.

Integration must prevent all database exposure and uncoordinated deletion or
restore while reconciliation runs, and every coordinator must use the same
canonical journal path and its `.lock` file. The lock only coordinates
cooperating callers; it does not block direct SQL or external restores. Keep
the journal independently protected from database backup/restore and loss;
the local file is neither tamper-proof nor a production deletion journal.
If both the database and journal are reverted to an earlier consistent state,
this coordinator cannot detect the loss; independent integrity and freshness
controls are required.
The `DevelopmentDeletionRecoveryGuard` takes independent
organization-verification and account-recovery contexts for the same database
and the existing journal path. Its `EnsureSafeAsync` holds the same sidecar lock,
compares both marker inventories with the journal, and verifies all non-cancelled
entries before committing proven pending entries. A blocked but unfinalized
account remains unresolved even if its journal says committed. Account recovery
reads include sensitive provider identifiers; do not log them. Local completion
does not prove provider-side deletion. The organization purge worker uses the
shared guard with a separately authorized account-recovery connection.
The organization-verification context can use the unassigned
`OrganizationDeletionRecoveryRuntime` role, which can execute only
`dbo.usp_ListOrganizationDeletionMarkers` and `dbo.usp_VerifyOrganizationDeletion`,
not the deletion procedure or underlying tables. The mutation role can also
execute these read procedures for coordinator compatibility; no identity is
assigned either role by the migrations.
Do not use the organization-only check or `LocalDeletionRecoveryGuard` alone as
the cross-kind exposure gate.
Enrolled API and worker hosts run the shared guard before starting. These
primitives alone are not a production deletion workflow. Migrations refuse unsafe marker or audit downgrade.
The unregistered, unscheduled SQL primitive `AccountDeletionStore` does not
itself write or reconcile the deletion journal.
`PrepareAsync(issuer, subject, operationId, correlationId, cancellationToken)`
requires a stable caller-supplied operation ID and atomically checks ownership,
blocks the account and records the request. `CompleteAsync(userId, operationId,
correlationId, cancellationToken)` removes memberships and anonymizes the local
profile. The disabled user and provider identity links remain as a blocking
tombstone, including for invitation foreign keys. Historical audits and
invitations may still contain personal information; idempotency records can
retain principal hashes and response data, and provider-event receipts,
provider logs, operational logs, and backups may also contain identifying
information. The migrations grant mutation only to the unassigned
`AccountDeletionRuntime` role. The separate, unassigned
`AccountDeletionRecoveryRuntime` role can only execute
`ListRequestsAsync(cancellationToken)` and
`VerifyAsync(operationId, userId, cancellationToken)` through their SQL
procedures; it cannot modify or directly read the underlying tables. The list
includes every linked issuer and subject, which must be protected from logs and
API responses. Identity-link evidence also retains issuer and subject; existing
requests are backfilled from their links at migration time, so earlier link loss
cannot be detected by this evidence. Verification rejects
inconsistent state and missing, changed, or newly added identity links;
completed requests additionally require an anonymized profile and no memberships.
The `AccountDeletionCoordinator` accepts separate mutation,
account-read, and organization-verification contexts for the same database,
a provider, and the canonical journal path. `PrepareAsync(operationId, userId,
issuer, subject, correlationId, cancellationToken)` records intent and checks
the identity and user together under the core lock. Its
`RetryAsync(operationId, userId, correlationId, cancellationToken)` retries all linked provider
identities before finalizing and committing the journal. Both use the shared
journal sidecar lock. Once a durable request exists, a later processor can
resume without the original client; missing provider identities must be treated
as success by the provider adapter. A pending intent without a matching SQL
request remains blocked for manual reconciliation: it could represent an
uncertain commit or a database restored before that commit. It must not be
cancelled or automatically replayed solely because the marker is absent.
Neither the coordinator nor local completion proves provider session revocation.

### Opt-in local development deletion and purge

This protocol is for one local machine and one OS user only. It is not a production
backup, restore, deletion, or isolation guarantee. The API and worker must run as
the same user, use the same local profile and database, and retain the same
`<user-profile>\.identity\development-deletion` directory. All hosts must use
this version of the enrollment-aware application. Do not copy or
redirect it between users or machines. **Stop every API, worker, and direct SQL
client before enrollment or any database restore**, and keep them stopped until
the restore completes. Forced online restores and uncoordinated direct SQL are
unsupported. The local locks cannot stop SQL Server or non-cooperating clients.
Protect this directory independently of database backups. Loss or rollback of
both its sentinel and journal is unsupported and can allow data resurrection.
The journal rejects new deletion intents if it cannot also reserve space for
all pending outcomes; it does not automatically roll over. Account coordination
and organization purge retry transient journal-lock contention for up to 60
seconds or until cancellation.

With all hosts stopped, explicitly initialize once in a Development shell:

```powershell
$env:DOTNET_ENVIRONMENT = 'Development'
dotnet run --project src\Identity.Worker -- --initialize-development-deletion
```

The command creates a fixed enrollment sentinel and journal and refuses existing
files; startup never creates either. A partially initialized enrollment fails
closed. Do not rerun initialization or replace a missing file after a restore.
Once enrolled, all API and worker starts inspect the sentinel regardless of
feature flags; a missing journal, invalid state, or non-Development environment
blocks startup. Enrollment is not a per-process switch.

Configure `ConnectionStrings:Identity`, `IdentityOrganizationRecovery`, and
`IdentityAccountRecovery` on every enrolled host, all targeting the same
loopback SQL Server database (`localhost` or a loopback IP, optionally with a
port or instance). Remote SQL, failover partners, tunnels, proxies, and SQL
routing to remote servers are unsupported. The latter two connections must use the separately granted, unassigned
`OrganizationDeletionRecoveryRuntime` and `AccountDeletionRecoveryRuntime`
roles. Before either host exposes the database, the shared guard compares all
markers with the fixed journal. If the journal contains a pending account
intent, first start the worker with `ConnectionStrings:IdentityAccountDeletion`
using the dedicated account mutation role and explicit **development Auth0
tenant** credentials in `Worker:Auth0Issuer`, `Worker:Auth0ClientId`,
`Worker:Auth0ClientSecret`, and, if required, `Worker:Auth0ManagementIssuer`.
This stage can delete identities in that tenant: use a dedicated test tenant,
never production credentials or real user identities. After independently
verifying that the tenant is dedicated to disposable testing, set
`Worker:AccountDeletionConfirmedTestIssuer` to exactly the same issuer as
`Worker:Auth0Issuer`. If `Worker:Auth0ManagementIssuer` differs, independently
verify that canonical tenant too and set
`Worker:AccountDeletionConfirmedManagementIssuer` to its exact value. These
acknowledgements are not proof that identities are unshared; they are required
both for normal deletion and pending-request recovery.
It attempts bounded,
non-listening recovery of
proven requests before the shared guard. Any failure, missing or conflicting
marker, unresolved operation, or excessive backlog prevents startup; never
cancel an uncertain intent. Recovery takes the enrollment lock exclusively:
stop every enrolled API and worker before restarting the worker, then restart
the API after recovery. If another host remains open, recovery fails closed.

The migrations create these roles but do not grant them to any database user.
A database administrator must create separate development-only principals and
grant the corresponding roles before configuring their connection strings.
For example, after creating the named database users:

```sql
ALTER ROLE OrganizationDeletionRecoveryRuntime ADD MEMBER [identity_dev_org_recovery];
ALTER ROLE AccountDeletionRecoveryRuntime ADD MEMBER [identity_dev_account_recovery];
ALTER ROLE OrganizationDeletionRuntime ADD MEMBER [identity_dev_org_deletion];
ALTER ROLE AccountDeletionRuntime ADD MEMBER [identity_dev_account_deletion];
```

Use the recovery principals for the two recovery connections and the mutation
principals only for their respective deletion connections. Do not assign these
roles to the ordinary API or worker database principals.

Account deletion is separately opt-in: set `Iam:AccountDeletionEnabled` on the
Development API and `Worker:AccountDeletionEnabled` on the Development worker,
and configure `ConnectionStrings:IdentityAccountDeletion` on both hosts.
The worker uses the explicit development Auth0 settings above; its issuer must
match `Iam:Issuer`. The API advertises `accountDeletion` only while the matching
worker holds a fresh per-database lease. A stopped or failed worker makes the
route return `503`; a stalled worker's lease expires after two minutes without
progress. A request already durably accepted remains pending.
Never point these settings at production identities. Test provider replacements
do not activate the worker lease. Account deletion leasing is unavailable on macOS.

Organization purge remains off unless `Worker:OrganizationDeletionEnabled` is
explicitly true in Development. The worker also requires
`ConnectionStrings:IdentityOrganizationDeletion` using the dedicated
`OrganizationDeletionRuntime` role. It checks at most
`Worker:OrganizationDeletionBatchSize` candidates per pass (default 25, range
1–100), at `Worker:OrganizationDeletionIntervalSeconds` intervals (default 60,
range 5–3600). SQL independently rechecks version, archive status, and both
clocks before each purge. It may delete only after at least 30 days; there is no
guarantee of deletion at the deadline. The authenticated `/v1/capabilities`
response's `organizationDeletion` is true only while a matching local purge
worker holds its lease; it is not a deadline or health guarantee.
An already-running purge worker defers its remaining batch until the next interval
when all evidence is valid but a pending account deletion is proven blocked.
It rechecks under the journal lock before each organization; missing, conflicting,
or otherwise unproven evidence still stops the worker. Lock contention is retried
for at most 125 seconds before failing closed. Startup verification remains strict.
New archives record their UTC archival time; organizations archived
before timestamp tracking have no assumed timestamp. Bearer authentication
rejects tokens linked to a disabled local account, but disabling an account
does not itself delete it or revoke provider sessions. Authentication requires
the identity database to check account status and fails closed if that check
cannot be completed. Before enabling deletion,
review the audit/foreign-key strategy, backup
retention and restore process, and legal-hold handling. Verify that deleting an
Auth0 identity cannot unexpectedly affect other applications, and ensure
existing access tokens cannot continue to grant application access. Define a
safe, communicated transition for organizations archived before recovery
deadlines are tracked; do not retroactively purge them based on an assumed date.

### Release checklist

For a development-versus-production comparison and trackable tasks, see
[development and production readiness](production-readiness.md).

Before protecting real data, verify:

- Tenant isolation and the role matrix, including MFA and delegated permissions.
- Ownership, membership removal, invitation, and audit behavior under concurrency and restricted SQL identities.
- Live Auth0 verified-email/MFA behavior, SendGrid delivery, Key Vault rotation, and real-provider log pagination.
- Azure SQL semantics, private networking, TLS, effective permissions, and isolated health probes.
- Automated certificate renewal and rotation, and rate limiting that remains effective across clients and replicas.
- Container Apps environment-level HTTP routes do not directly expose the internal API, and route-management permissions are restricted.
- Backup restoration, required keys, audit retention, operator procedures, and end-to-end alerts.
- Controlled migrations, deployable images, image scans, and actual CI results.

See [ARCHITECTURE.md](https://github.com/The-Dev-Desk/Identity/blob/main/ARCHITECTURE.md) for the full scope, deferred capabilities, and release gates.
