# Development and production readiness

This checklist separates **test-only** development choices from work required
before using the product with real users or data. It is not an approval to
release. Check each item against your own environment; a development test or
Terraform mock plan is not production evidence. Keep deployment-specific
inventories, expiry dates, credentials, tokens, invitation links, private
connection strings, and personal data out of this public documentation.

## At a glance

- **Already implemented:** the main account, organization, invitation and
  archive/restore workflows; MFA evidence checks; experimental OIDC SSO setup
  and isolation; Development-only deletion safeguards; and a Development
  image/deployment pipeline. Automated tests cover parts of these flows.
- **Still needs implementation:** production-safe deletion and recovery, and
  end-to-end retention and legal-hold enforcement across application data,
  providers, and backups if permanent deletion is offered. A
  customer-controlled organization MFA policy would also require additional
  design and implementation; MFA is currently operator-configured.
- **Still needs provider and environment verification:** real sign-in,
  invitations and delivery, MFA, SSO isolation and lifecycle, infrastructure,
  monitoring, deployment, and recovery. For SSO, Auth0's answer on lost
  setup-ticket responses is also required before production use.

The checklist below is a release checklist, not a list of unfinished coding.
Keep optional SSO and permanent deletion disabled until their own gates are
met. Use private records to track environment-specific progress.

## Development guidance

- IAM and invitation delivery are disabled by default. If MFA enforcement is
  disabled, use test accounts and data only; MFA remains a production gate.
- Verify your own networking, SQL and Key Vault access, TLS trust, and
  certificate expiry. Development certificates and manual renewal are not a
  substitute for tested production certificate management.
- Scale-to-zero and free service allowances can introduce cold starts,
  availability limits, and costs. Verify your actual configuration and budget.
- Configure and verify the invitation worker, sender, and template before
  enabling delivery. Starting an enabled worker can process all pending
  invitations. Test sign-in, signup, delivery, and acceptance in your own
  environment.

See the [invitation guide](invitations.md) for development worker operation and
the [operations guide](https://docs.thedevdesk.com/platform/identity/operations/) for costs, monitoring, and recovery.
The [Terraform guide](https://docs.thedevdesk.com/platform/azure/terraform/) describes a proposed
configuration, not a reconciled inventory of the live environment. Do not
import or apply it without a complete reviewed plan and separate approval.

## Identity acceptance criteria and gap assessment

The scope includes the [earlier identity plan](https://github.com/The-Dev-Desk/identity/blob/main/web/PLAN.md) and later
[account and organization portal work](https://github.com/The-Dev-Desk/identity/blob/main/ORGANIZATION-PORTAL-PLAN.md): registration, sign-in,
organization and member administration, invitations, audit viewing, and the
documented lifecycle. Product features such as reviews and billing are not
part of this assessment. The criteria below describe the desired outcome;
they are not a claim that the product is ready for real data.

**Evidence levels:** automated tests use fake providers and, where needed, a
disposable SQL Server container. They do not prove that the configured Auth0
tenant, SendGrid sender, Key Vault, hosted Azure SQL, or deployment works.
An implemented feature is not accepted for an environment until its relevant
criteria have been exercised there. Record test evidence privately without
tokens, invitation links, credentials, or personal data.

Review the CI results for the exact revision being deployed and rerun relevant
checks after changes. Local and CI results do not replace testing with controlled
accounts and an inbox in the target environment.

The optional [managed verification flow](auth0.md#optional-managed-verification-handoff)
requires matching API and SPA settings, provider credentials, and an active
email template in each environment. Deploying images or provisioning secrets
alone does not verify delivery or the end-to-end owner and invitation journeys.
Test expired sessions and links, account switching, provider failures, and
resends. Auth0's email provider is a separate dependency for other workflows
such as password reset and email MFA; verify those independently.

### Functional criteria and current gaps
| Area | Implementation and automated coverage | Still needed |
|---|---|---|
| Sign-in and registration | A new user can sign up, verify their email, and register without an organization, then create one as Owner or accept an invitation. An unverified identity cannot register or onboard. Retries must not create duplicates; a changed onboarding request with the same key conflicts. Password reset uses Auth0's hosted flow. | [Current-user HTTP tests](https://github.com/The-Dev-Desk/identity/blob/main/tests/Identity.IntegrationTests/Features/Users/UserHttpTests.cs) and [onboarding HTTP tests](https://github.com/The-Dev-Desk/identity/blob/main/tests/Identity.IntegrationTests/Features/Onboarding/OnboardingHttpTests.cs) exercise a fake provider and idempotency. Verify signup, standalone registration, verification, organization creation, reset, and recovery in each target environment. |
| Account and organization portal | Zero-, one-, and multiple-organization journeys, invitations and authorized deep links work without bypassing server authorization. Display-name settings update only the caller's application account. | Local automated checks are recorded in the portal plan. Verify manual accessibility, browser flows, and real provider behavior before deploying. |
| Profile photos and organization logos | Optional private image endpoints validate and normalize uploads; authorized clients retrieve images through the API. [Image HTTP tests](https://github.com/The-Dev-Desk/identity/blob/main/tests/Identity.IntegrationTests/Features/ImageHttpTests.cs) use disposable SQL Server and Azurite. | Verify authenticated upload, read, and removal, role restrictions, storage permissions, and recovery in each target environment. Production deletion and consistent SQL/blob restore remain unresolved; see [image operations](https://docs.thedevdesk.com/platform/identity/operations/#profile-and-organization-images). |
| Invitations | An authorized member can invite a non-Owner role; no membership is created before acceptance. A new or existing user with the matching verified email can accept. Wrong-email, unverified, expired, and revoked invitations cannot grant access; retries cannot create duplicate memberships. An email must actually arrive and its link must work. | [Invitation workflow](https://github.com/The-Dev-Desk/identity/blob/main/tests/Identity.IntegrationTests/Features/Invitations/DatabaseInvitationWorkflowTests.cs) and [HTTP tests](https://github.com/The-Dev-Desk/identity/blob/main/tests/Identity.IntegrationTests/Features/Invitations/InvitationHttpTests.cs) use fake providers and delivery. Real SendGrid delivery, Auth0 verification, and the end-to-end browser flow remain to be verified for each deployment. A SendGrid `202` alone is not delivery. |
| Tenant access and MFA | An authenticated user can access only active organizations where they hold an active membership and the required permission. Changing a tenant ID or role in the client cannot grant access. Administrative operations reject missing or stale MFA evidence when enforcement is enabled. MFA is operator-configured, not a customer organization setting. | [Tenant authorization tests](https://github.com/The-Dev-Desk/identity/blob/main/tests/Identity.IntegrationTests/Features/Users/UserTenantAuthorizationTests.cs) and [MFA token tests](https://github.com/The-Dev-Desk/identity/blob/main/tests/Identity.IntegrationTests/Authorization/Auth0StepUpTokenTests.cs) cover representative cases with test identities. Verify the complete role matrix, real Auth0 MFA enrollment, recovery, and claim behavior in the target environment. MFA may be disabled only for test-only Development use. |
| Enterprise OIDC SSO | Experimental hosted setup and isolation have [HTTP tests](https://github.com/The-Dev-Desk/identity/blob/main/tests/Identity.IntegrationTests/Features/Organizations/SsoSetupHttpTests.cs) using test providers. | Complete the [SSO gates](#optional-enterprise-oidc-sso); do not offer it to customers yet. |
| Organization and members | An authorized user can list and update members and eligible roles, and remove an eligible membership. The Owner cannot be removed or assigned by ordinary role editing. Only the current Owner can transfer ownership to an eligible member; concurrent changes must not create two Owners. Final-membership removal leaves the account intact. | [Membership removal tests](https://github.com/The-Dev-Desk/identity/blob/main/tests/Identity.IntegrationTests/Features/Memberships/MembershipRemovalTests.cs) and [ownership transfer tests](https://github.com/The-Dev-Desk/identity/blob/main/tests/Identity.IntegrationTests/Features/Organizations/OwnershipTransferTests.cs) cover restrictions, concurrent changes, and audit rollback. The complete role matrix and browser journey still need environment-specific verification. |
| Archive and restore | Only the Owner can archive or restore the organization. Archive blocks ordinary tenant access while retaining memberships and audit; restore, before purge, returns access without losing those records. Stale versions must not overwrite newer changes. | [Organization HTTP tests](https://github.com/The-Dev-Desk/identity/blob/main/tests/Identity.IntegrationTests/Features/Organizations/OrganizationHttpTests.cs) exercise owner restrictions, versions, archive, and recovery. Confirm behavior in the deployed environment. |
| Invitation worker | A committed invitation can be delivered after a worker restart; expired leases are reclaimed, transient failures are retried, and failed jobs can be investigated and replayed without creating duplicate memberships. Invitation secrets and links must not appear in logs. | [Delivery tests](https://github.com/The-Dev-Desk/identity/blob/main/tests/Identity.IntegrationTests/Features/Invitations/InvitationDeliveryStoreTests.cs) cover claims and processing with a fake sender. Actual delivery, unattended operation, alerting, recovery, and controlled replay remain to be verified; the development worker may be manually stopped to save costs. |
| Account deletion | An owner must transfer every active or archived organization before deleting their account. An accepted deletion blocks application access, including existing tokens; retries reconcile linked provider identities and do not silently claim completion after provider failure. | The guarded workflow is explicitly **Development-only**, default-off, and requires strong recent MFA and a live worker. The SQL deletion role is denied unchecked finalization. An opt-in Blob journal records deletion transitions and active holds; a recovery-generation fence rejects stale hosts at the next guarded deletion barrier and has local integration coverage. Production provider deletion, in-flight cross-service fencing, and restore behavior are not proven. Active holds block deletion while startup consistency verification can still run. [Coordinator tests](https://github.com/The-Dev-Desk/identity/blob/main/tests/Identity.IntegrationTests/Features/Users/AccountDeletionCoordinatorTests.cs) cover retries and recovery with test providers. The Auth0 adapter currently calls the [Delete a User endpoint](https://auth0.com/docs/api/management/v2/users/delete-users-by-id), which removes the whole Auth0 user record, not an application-scoped identity; verify the user is not shared across products or implement a scoped deletion contract before enabling this workflow. See [lifecycle policy](https://docs.thedevdesk.com/platform/identity/operations/#organization-and-identity-lifecycle-policy). |
| Organization purge and recovery | An archived organization is eligible for purge no earlier than 30 days after its recorded archive time, subject to approved holds. Deletion preserves required audit and a restore cannot reintroduce deleted access or data. Archives without a recorded time are not silently assigned a deletion date. | The opt-in purge remains **Development-only**. [Purge and recovery tests](https://github.com/The-Dev-Desk/identity/blob/main/tests/Identity.IntegrationTests/Operations/DevelopmentDeletionRecoveryGuardTests.cs) exercise guard behavior, and the recovery-generation fence rejects stale hosts at the next guarded deletion barrier. The fence and immutable hold/deletion evidence have local integration coverage; production wiring and full SQL/Blob/provider restore recovery remain unverified. |
| Audit and privacy | Relevant actions and their database audit records commit together; runtime identities cannot change historical audit records. Authorized tenant users can view permitted records without receiving secrets. Retention and deletion respect approved policy and holds. | [Database role tests](https://github.com/The-Dev-Desk/identity/blob/main/tests/Identity.IntegrationTests/Persistence/DatabaseRuntimeRoleTests.cs) and [membership HTTP tests](https://github.com/The-Dev-Desk/identity/blob/main/tests/Identity.IntegrationTests/Features/Memberships/MembershipHttpTests.cs) cover representative restrictions and viewing. The configurable audit-retention policy and 90-day backup-deletion target are not automated guarantees; independent privileged-access audit, legal holds, and restoration require implementation or operational controls and target-environment verification. |
| Traffic protection | Sensitive operations enforce an agreed request budget across all API replicas and clients without trusting forged client addresses. Demonstrate the limit using at least two replicas and document behavior when the shared control is unavailable. | Default limits are **per replica**. An opt-in shared SQL limiter has local two-host tests, but requires migration, coordinated configuration, edge protection, load testing, and verification on actual replicas. Verification-email resend has a separate shared SQL budget and does not replace general rate limiting. |
| Setup and deployment | An IT-capable operator can follow the guides to configure Auth0, SendGrid, Azure, secrets, database roles, images, migration, and rollback without writing application code. A clean deployment can be repeated and its health, delivery, and alerts verified. | The guides and Terraform provide a starting point, not a verified no-code handoff. Terraform has only mock-provider validation; roles, secret values, networking, and other prerequisites are separately provisioned. CI deploys development workloads; a separately gated production release workflow now exists, but protected environments, runner networking, OIDC, target values, and live deployment still require authorized setup and acceptance. |

Development image publication and deployment use separate GitHub
environments, `development-image-publish` and `development-worker`. Configure
both with required reviewers, disabled administrator bypass, and a main-only
branch policy before enabling the workflow. Set the development SPA build
variables on `development-image-publish`; deployment credentials and migration
baseline remain on `development-worker`. Worker and application image jobs
share the publication environment; its approval does not approve the later
deployment job. The publication jobs attest the scanned API, SPA, and worker
images as well as the tested migration image. Verify each exact digest against
the expected repository, workflow, revision and runner before deployment;
images published before this change need to be republished. An attestation is
not proof that application configuration or the workflow itself is safe.

The `Review development Terraform plan` workflow is plan-only. It requires the
protected `development-terraform-plan` environment, with required approval,
administrator bypass disabled, and only `main` allowed. It checks out the
selected current-main source, runs its Terraform validation and mock tests,
and stores the binary plan, readable plan, and binding metadata in restricted
Azure Blob storage. It never uploads plans or diagnostics as public Actions
artifacts. The separate `Apply reviewed development Terraform plan` workflow
uses `development-terraform-apply` and requires approval. It checks the
reviewed plan and metadata hashes, source and workflow commits, backend, inputs,
provider lock, and plan age, and rejects protected foundation deletion. Plan,
apply, development image deployment, and migration jobs share a queued
concurrency group; the Terraform workflows also serialize across all five
roots. GitHub's queue is bounded at 100 pending jobs. The pinned actionlint
release does not yet recognize `queue`, so CI narrowly ignores that syntax
diagnostic while tests verify the intended group and queue settings.

#### Development capacity

Dispatch **Change development capacity** and select an explicit
`capacity_mode`:

- `testing` keeps one worker replica when at least one worker function is
  configured. It does not enable functions that are disabled in the private
  configuration.
- `idle` sets the worker minimum to zero without removing its configured
  functions, identities, or secrets. With no worker ingress or scale rule, it
  cannot restart itself; select `testing` to resume configured work.

The workflow first runs the protected plan job, then waits for the separate
apply-environment approval. Review the complete restricted plan, including
changes unrelated to capacity, and approve only if all changes are intended.
The apply job is bound to the exact plan, inputs, and hashes produced by that
run; it does not apply if the plan fails or approval is denied.

The existing plan and apply workflows can also be dispatched separately. For
Identity, choose the same mode for both; for other components select
`not-applicable`. Every Identity plan requires an explicit mode, including
unrelated changes, so an operator cannot silently resume the worker by
omitting the choice. Keep
`development_capacity_mode` out of the private Terraform variables; the
workflow supplies it. The Terraform output records the selected mode, not the
actual worker health or replica count.

Before idling, check for in-flight work and recovery requirements. Invitation
delivery, maintenance, monitoring, and provider-log processing stop while the
worker is down; pending work and alerts may require attention on restart.
Verify zero replicas after idling, and verify worker health and processing after
resuming. Existing worker image-deployment safety checks still apply; capacity
mode does not bypass them. API and web scale-to-zero behavior is unchanged.
SQL availability and auto-pause are separate; an exhausted free SQL allowance
can leave a database unavailable until the next month. VNet load balancer,
public IP, and other fixed or usage-based charges do not disappear in idle mode.
These controls require the workflow changes, protected environments, and
deployment prerequisites to be set up and verified before use.

For an approved no-overlap development cutover, the separately dispatched
`Remove reviewed legacy development environment` workflow uses the same apply
environment and deployment queue. Confirm DNS provider access, downtime,
recovery, and foundation preservation before dispatch. Store a privately
reviewed `LEGACY_INVENTORY` JSON object with `environmentId` and arrays `apps`,
`jobs`, and `certificates` containing the exact resource IDs. Supply the
SHA-256 of those exact UTF-8 bytes when dispatching, and manually approve the
protected job. Never place inventory or private identifiers in public logs.
Before setting `INVENTORY_ACCESS_CONFIRMED` to `true`, verify that the apply
identity can enumerate **all** Container Apps and jobs across the subscription:
Azure can silently omit resources outside its permissions. Grant only the
necessary read permissions and verify their scope. The workflow compares the
live inventory, managed certificates, and visible environment child resources
with the reviewed inventory, refuses an existing replacement, and writes
preflight and result diagnostics only to
private storage. It removes only the reviewed apps, jobs, certificates, and
old environment; SQL, Key Vault, and managed identities are not targeted.
Azure environment deletion is asynchronous and can take time; the job waits for
confirmed absence. If it fails after deletion begins, inspect its private
diagnostic and Azure state, then re-inventory and review the remainder before
retrying. The Azure-managed network resources are cleaned up by Azure.

Independent review is the default. For a temporary development-only exception,
allow self-review in each environment's protection settings and set its
`ALLOW_DEVELOPMENT_SELF_REVIEW` variable to `true`. A configured reviewer must
still manually approve each protected job; administrator bypass stays disabled.
Remove the variable and restore self-review prevention when an independent
reviewer is available.

Configure the plan environment with scoped OIDC credentials as secrets
`AZURE_CLIENT_ID`, `AZURE_TENANT_ID`, and `AZURE_SUBSCRIPTION_ID`; restricted
state backend settings `STATE_ACCOUNT`, `STATE_CONTAINER`, and the distinct
`STATE_BACKEND_GROUP_STATE_KEY`, `STATE_BACKEND_STATE_KEY`, `FOUNDATION_STATE_KEY`, `ACCOUNTS_STATE_KEY`,
`IDENTITY_STATE_KEY`, and `BILLING_STATE_KEY`; and private
plan storage settings `PLAN_ACCOUNT` and `PLAN_CONTAINER`. Configure each
federated credential for its exact protected-environment subject. GitHub may
include immutable owner and repository IDs in that subject; use the actual
subject format configured for your repository rather than assuming a
name-only subject. See
[Microsoft's immutable subject guidance](https://learn.microsoft.com/en-us/entra/workload-id/workload-identities-github-immutable-subjects).

Use separate state keys, Entra data-plane access, state locking, and
appropriately restricted storage containers. The plan identity needs
state-locking access and write
access to the private plan container; it must not have Azure resource-write
permissions. Configure a separate, narrowly scoped apply identity with read
access to the plan container, state-locking access, and only the Azure resource
permissions required by the reviewed changes. Its `DIAGNOSTIC_ACCOUNT` and
`DIAGNOSTIC_CONTAINER` must identify separate restricted writable storage.

Provide `STATE_BACKEND_GROUP_TFVARS`, `STATE_BACKEND_TFVARS`, `FOUNDATION_TFVARS`, `ACCOUNTS_TFVARS`,
`IDENTITY_TFVARS`, and `BILLING_TFVARS` as private JSON objects, and
`STATE_BACKEND_GROUP_IMPORTS`, `STATE_BACKEND_IMPORTS`, `FOUNDATION_IMPORTS`, `ACCOUNTS_IMPORTS`,
`IDENTITY_IMPORTS`, and `BILLING_IMPORTS` as JSON arrays of objects with
`address` and `id` fields. Use `[]` when no
additional imports are needed. Inputs must use versioned secret references,
not credential values. Database adoption already declared in Terraform must
not be duplicated in the import array. Review state ownership and every
import before planning; a saved plan is sensitive even when inputs contain
only references.

For an independently managed recovery account, `state-recovery-group` and
`state-recovery` reuse the same roots and guards with separate
`STATE_RECOVERY_GROUP_*` and `STATE_RECOVERY_*` source commit, state key,
variables, and import secrets. Use distinct unused state keys and empty import
arrays. A separate account in the same subscription does not protect against
subscription-wide loss or compromised administration; maintain and test an
independently controlled recovery copy as well.

When a separate group must be created before group-scoped permissions can be
granted, `state-backend-group` creates only that new group with its own unused
state key and `STATE_BACKEND_GROUP_SOURCE_COMMIT`. Its import array must be
`[]`; apply accepts exactly one new resource group and no other changes. After
reviewed group-scoped grants, set the state-backend root to use the existing
group, not create it again. The two roots must never own the same group.

Before using conditional delegation, an independent administrator can use
the protected `state-backend-rbac-probe` workflow to test role-assignment
writes and deletes as the apply identity. It requires the dedicated group to
contain no resources, an exact conditional delegation limited to the reviewed
blob-role/principal pairs, and temporary group-level decoys: Reader for the
apply identity and Blob Data Reader for the plan identity. The normal Reader
grant for the plan identity and Storage Account Contributor grant for the
apply identity identify those principals. The workflow tests an allowed
disposable assignment and rejects disallowed role and principal combinations.
An administrator must remove the decoys and investigate any reported
assignment requiring cleanup, even after a failure. Review the continuing
need for the delegation and other bootstrap grants after provisioning.
For `state-recovery`, the probe requires exactly one reviewed Blob Data
Contributor assignment for an operator other than the plan and apply
identities. Its plan-identity decoy uses Blob Data Contributor to test that
the approved role cannot be granted to a different principal. Add a temporary
Reader assignment for the reviewed operator to test a disallowed role for the
approved principal. The apply identity's Reader decoy is still required to
identify the apply identity. Remove all three decoys after every probe outcome.

After provisioning, `state-backend-data-probe` checks the reviewed replacement
account using each protected plan and apply identity. It verifies the expected
container reads, disposable writes and denied operations. The plan identity
leaves a non-sensitive canary for the apply identity to read and test for
denied deletion. After cutover, select `verify_backend_configuration` to
require both identities' active account settings and the apply diagnostic
container to match the reviewed replacement. Inspect the log after every
outcome and remove the canary,
all disposable blobs and their versions; deleting the current blob alone
leaves versions behind when versioning is enabled. Temporary elevated cleanup
access must be removed immediately afterward.

The `state-backend` component creates a new, separately owned state account
using an existing backend and a distinct unused state key. Its plan refuses an
existing state blob, deleted blob, snapshot, or version with that name; even an
empty blob from a failed attempt requires separate recovery review before
replanning. The check does not inventory uncommitted blocks. Use a unique key
and coordinate all writers to avoid a race between this check and state
initialization. It does not import
an existing account, copy data, or move any backend; its import array must be
`[]`, and apply rejects updates,
deletions, and state-forget actions. Review its network settings, scoped role
assignments, exact protected plan, and costs before applying. Moving its state
and other states to the new account requires a separately reviewed writer
freeze, recovery, migration and rollback procedure. Do not delete the old
account or assume that blob versions transfer with their original IDs.

Identity can opt into a separately managed development workspace, Key Vault,
and SQL server with `external_development_foundation`. It reads vault and SQL
metadata but does not manage those resources or the external vault's network
ACL. Ensure the vault allows the actual clients and has separately managed
secret versions and RBAC. Workspace IDs are supplied directly; verify the
workspace and its ownership before planning. Identity manages its SQL subnet
rule by default; set `manage_external_development_sql_network_rule` to false
only when another root owns it, after reviewing any existing rule's state
transition. Database adoption remains separately opt-in.

To stage a replacement Identity input set without overwriting existing secrets,
set `IDENTITY_STAGED_TFVARS` and `IDENTITY_STAGED_IMPORTS` in both protected
Terraform environments, then set the environment variable
`IDENTITY_INPUT_PROFILE` to `staged` in both. The imports secret is a JSON
array, including `[]` when no imports are needed. An unset profile retains
the original inputs; an unknown profile or missing selected secret fails closed.
Plan and apply bind the selected inputs by hash. A staged input set is a full
configuration, not a patch: omitting workloads can plan their deletion, so
review all changes and state ownership before applying.

For a separate Identity migration-stage configuration, use
`IDENTITY_MIGRATION_TFVARS`, `IDENTITY_MIGRATION_IMPORTS`, and
`IDENTITY_INPUT_PROFILE=migration` in both protected environments. These
inputs are independent of the original and staged profiles and must define
the complete desired configuration. Review the full plan, existing state,
permissions, and recovery before applying.

Billing supports the same independent staging mechanism using
`BILLING_STAGED_TFVARS`, `BILLING_STAGED_IMPORTS`,
`BILLING_STAGED_SOURCE_REPOSITORY`, `BILLING_STAGED_SOURCE_COMMIT`, and
`BILLING_INPUT_PROFILE=staged` in both protected environments. Billing's
staged inputs are also a complete configuration; inspect any workload or
role-assignment removal and reconcile state ownership before applying.
Selecting one component's profile never selects another component's inputs.
The source repository and commit are required for each profile independently;
a missing staged pin never falls back to the original.

For a separate Billing migration-stage configuration, use
`BILLING_MIGRATION_TFVARS`, `BILLING_MIGRATION_IMPORTS`,
`BILLING_MIGRATION_SOURCE_REPOSITORY`, `BILLING_MIGRATION_SOURCE_COMMIT`, and
`BILLING_INPUT_PROFILE=migration` in both protected environments. These are
independent of the original and staged inputs and fail closed when missing.
Like staged inputs, they define the complete configuration and may plan
deletions; review the full plan, ownership, permissions and recovery first.

For a new development deployment that does not use a migration job, leave
`migration` unset, omit `app_images.migration`, and explicitly set
`omit_development_migration_identity = true`. This setting defaults to false
and is rejected for production or when a migration job is configured. It
would remove an existing managed migration identity from the plan, so inspect
the state and review any deletion before enabling it.

To prepare only a development migration job, leave `app_images` unset and
provide an immutable `development_migration_image`, `development_registry`,
and the versioned `migration` database-secret reference. The migration
identity must not be omitted. This creates a manual job and its scoped secret
grants, not the API, web app, or worker; it does not run a migration. Verify
the image, SQL permissions, Key Vault access, network connectivity, and
recovery before starting it. If workloads are already managed, omitting
`app_images` plans their removal; review the full plan before applying.
When moving to application deployment, remove
`development_migration_image` and use `app_images.migration` instead.

The development image publication job attests the tested migration image.
The migration workflow requires that attestation to match the exact image
digest, repository, CI workflow identity, current main revision and a
GitHub-hosted runner. An image published before this attestation was added
must be republished for the current main revision. Provenance does not replace
review of the workflow, migration, job configuration, backup or permissions.

Before using the development migration workflow, use a separately reviewed
Terraform plan to stage the exact attested image in the job. The workflow no
longer updates job images. In the protected
`development-migration` environment, set `MIGRATION_TRUSTED_IMAGE` to the
reviewed immutable digest and `MIGRATION_IDENTITY_RESOURCE_ID` to the job's
separate user-assigned migration identity resource ID.

First exclude other job starters, job configuration writers, and other
database migration mechanisms, and retain that freeze throughout review and
execution. In a secure PowerShell 7 operator session, capture the complete job
snapshot without logging it:

```powershell
$json = az containerapp job show --resource-group $ResourceGroup --name $JobName --query '{id:id,location:location,environmentId:properties.environmentId,workloadProfileName:properties.workloadProfileName,identity:identity,configuration:properties.configuration,template:properties.template}' --output json
if ($LASTEXITCODE -ne 0) { throw 'Unable to read the migration job.' }
$job = $json -join "`n" | ConvertFrom-Json
```

In that secure session, inspect and review `$job`, including its database
secret target, identity, registry, networking and permissions. Without fetching
the job again, calculate the fingerprint from that same reviewed snapshot and
set the environment variable `MIGRATION_TRUSTED_JOB_SHA256` to its lowercase
value:

```powershell
$canonical = $job | ConvertTo-Json -Depth 100 -Compress
[Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData([System.Text.Encoding]::UTF8.GetBytes($canonical))).ToLowerInvariant()
```

Review and update the fingerprint whenever the job changes;
CLI output or serialization changes can also cause a safe rejection.
Restrict changes to these trusted variables, their repository-level fallbacks,
the workflow, and the protected environment. The starter needs only job and
execution reads and job start, not job write. Azure start permission itself
allows sensitive execution overrides, so the starter identity must be trusted.
The workflow requires a recorded approval from a named reviewer configured
for the environment and rejects reruns; dispatch a new run for another attempt.
GitHub concurrency and an execution-list check are not a distributed lock.

The managed workspace, vault, and SQL server now use indexed Terraform
addresses; update any explicit import addresses accordingly. Their moved
blocks preserve existing state addresses. All three are protected from
destruction while configured: switching a state that already owns them to an
external foundation requires a separately reviewed state-ownership migration,
not an ordinary apply. Back up state and data, verify the destination owner,
and do not remove the protection or allow duplicate ownership. The workspace
destruction guard also applies to the default configuration.

The private Platform repository requires a narrowly scoped GitHub App with
read-only Contents and Actions access. Configure its credentials and source as environment
secrets `PLATFORM_READER_APP_ID`, `PLATFORM_READER_PRIVATE_KEY`,
`PLATFORM_SOURCE_OWNER`, and `PLATFORM_SOURCE_NAME`. Set
`STATE_BACKEND_SOURCE_COMMIT`, `FOUNDATION_SOURCE_COMMIT`, `ACCOUNTS_SOURCE_COMMIT`,
`BILLING_SOURCE_REPOSITORY`, and
`BILLING_SOURCE_COMMIT` to the exact source repositories and current-main
commits. The Identity source is the workflow's own current-main commit. Refresh
these settings when source changes and never place private configuration,
source identifiers, or plan contents in public logs or repository files.
The apply environment needs the same source, state, plan, variable, import,
and GitHub App settings, but its own Azure identity credentials.

Both environments also require private `LEGACY_ENVIRONMENT_ID` and
`EXPECTED_ENVIRONMENT_ID` settings. They must match the reviewed metadata and
the selected Terraform inputs. Apply verifies that the old environment is
absent; Identity and Billing additionally require the replacement to exist.
These checks do not delete the old environment or restore its custom domain.
Review the exact plan and metadata in private storage, and supply their hashes
and the plan run ID when dispatching apply. Plans expire after 24 hours.

Before any cutover, review real-state plans, ownership, imports, and costs;
approve the exact apply; arrange the web custom-domain and
certificate restoration; and use a separately reviewed, protected process to
remove the old environment before creating the replacement. A failed apply
can have made partial changes: inspect the restricted diagnostic and actual
state before replanning. Successful mocked tests do not prove deployment,
connectivity, or the Billing lifecycle.

For a development web custom-domain cutover, first confirm access to the
authoritative DNS provider and record the current DNS and certificate settings
in a private operations record. Do not remove the old environment until DNS
access, the exact teardown plan, and a recovery path have been reviewed.

After the replacement web app is healthy, use its Azure portal **Custom
domains** pane to obtain its generated hostname and domain-verification value.
For a subdomain, update the authoritative CNAME to point directly to that
generated hostname and set the corresponding `asuid` TXT record to the new
verification value. Follow Azure's instructions for apex domains instead.
Check DNS propagation and any CAA policy; keep the web app running, add the
domain with a managed certificate, and verify both the secured status and HTTPS
from an external client. DNS values and environment identifiers belong in
private operations records, not this repository or public workflow logs.

This manual binding is not managed by the current Terraform roots. Review a
subsequent real Terraform plan and verify that routine application updates
preserve the domain and certificate before relying on this procedure. See
[Azure's managed-certificate requirements](https://learn.microsoft.com/azure/container-apps/custom-domains-managed-certificates)
for issuance, renewal, and DNS details.

### Local work versus environment-specific release gates

1. **Local, without new paid infrastructure:** maintain the criteria above;
   run frontend, unit, and disposable SQL integration tests; investigate
   failures; develop and test production-safe deletion/recovery and
   multi-replica safeguards; and improve setup and deployment documentation.
   Development-only deletion code and local tests already exist, but local
   tests cannot establish actual provider behavior, Azure SQL behavior, or a
   production-safe restore.
2. **Existing development services, with cost and safety review:** use
   dedicated test accounts to verify Auth0, SendGrid, Key Vault, the browser,
   worker, and hosted deployment. Check the invitation queue before starting
   a worker: it can process all pending invitations. Provider usage may incur
   charges. Do not test provider deletion against real identities.
3. **Production environment:** complete the unchecked gates below, including
   networking, MFA, restricted identities, durable deployment, monitoring,
   restore rehearsal, audit and backup retention, and any deletion workflow.
   Provider-wide Auth0 session revocation remains deferred because the
   Management API session endpoints require an Enterprise plan; application
   access blocking remains required regardless.

No set of local checks proves every possible failure or establishes compliance
certification. Reassess the checklist when a test, deployment, requirement, or
provider behavior reveals a gap.

## Before production

Leave items unchecked until the named control has been implemented and
verified in the target environment. Record the date, owner, result, and a
pointer to protected evidence in the appropriate private operations records.

### Identity and tenant isolation

- [ ] Enable and verify Auth0 MFA and backend MFA enforcement for owners,
  administrators, operators, and users exercising delegated administrative
  permissions. Test enrollment, missing and stale assurance, claim behavior,
  and account recovery. The provider policy must require MFA; deploying the
  evidence Action alone does not enforce it.
- [ ] Verify signup, email verification, sign-in, and invitation acceptance
  with real provider integrations and authorized test accounts. Confirm
  unverified identities cannot register or onboard, the invited address matches the
  verified identity, invalid invitations cannot grant access, and retries do
  not create duplicate organizations or memberships. A changed onboarding
  request using the same idempotency key must conflict.
- [ ] Decide whether provider identities created outside the application
  workflows are acceptable. Auth0 Universal Login signup is not currently
  restricted to a validated creation or invitation intent. If strict
  provider-side enforcement is required, validate an approach for every
  enabled connection and the deployed Auth0 plan before release.
- [ ] Configure the API, ticket client, SendGrid sender and active verification
  template, key access, and matching SPA build for each environment. Test
  resend, another tab, different accounts, expired sessions, reused, expired
  and revoked links, provider failures, and actual email delivery. Verify Auth0
  password recovery and email MFA separately where used.
- [ ] Verify the role matrix and tenant isolation, ownership and membership removal
  rules, invitation authorization, and concurrency behavior using restricted
  identities. Verify Owner-only archive, restore and ownership transfer;
  archive blocks ordinary access, restore preserves memberships and audit, and
  stale versions cannot overwrite newer changes. Ordinary role editing cannot
  assign or remove an Owner, concurrent transfers cannot create two Owners,
  and removing the final membership must not delete the account.

### Optional enterprise OIDC SSO

These gates apply before offering enterprise SSO in production. Keep setup
and enterprise connections disabled outside a controlled test until they are
met; the isolation guard can be enabled separately in a test-only environment.
Follow the detailed [SSO rollout guidance](auth0.md#sso-rollout-prerequisites).

- [ ] Apply and verify SSO migrations and deploy compatible isolation to every
  API and environment that accepts tokens from the shared Auth0 tenant. Verify
  effective settings, allowed clients, and connection boundaries; separate
  Management API credentials do not isolate tenant-wide permissions.
- [ ] Check Auth0 application and enterprise-connection entitlements. In a
  safely isolated test with dedicated accounts, verify the hosted setup flow,
  domain aliases, actual email and verification claims, invitations, sign-in,
  cross-organization and cross-environment isolation, disablement, and ticket
  revocation. A revocation acknowledgement does not prove completion.
- [ ] Obtain and assess Auth0's guidance for a lost setup-ticket response and
  validate an operational recovery procedure. The issuance fence fails closed,
  but cannot reconstruct or revoke a ticket whose response was lost. Do not
  clear an unresolved fence without investigation.
- [ ] Live-test shared-connection management transfer, its waiting period,
  archival protection, and recovery after disabling a managing binding. Verify
  the provider's ticket and assistant-session lifetime assumptions first.

### Networking and traffic protection

- [ ] Establish and test the production ingress and network trust boundaries,
  including private connectivity and DNS for protected services, restricted
  egress, route-management permissions, and isolated health probes. Confirm no
  environment-level HTTP route exposes the API.
- [ ] Use appropriate trusted TLS certificates for browser and service traffic;
  automate expiry monitoring and renewal, and rehearse rotation and rollback.
  Do not rely on manually rotated development certificates.
- [ ] Validate shared rate limiting across actual replicas and clients, including
  trusted addresses, SQL failure, contention, and realistic load. The default
  development limits are per replica and anonymous callers can share a source
  bucket; verification-email resend has a separate budget. See
  [shared rate limiting](https://docs.thedevdesk.com/platform/identity/operations/#shared-rate-limiting).
  Terraform's optional `shared_rate_limiting` object configures the API and a
  versioned, secret-scoped Key Vault reference. Provision a base64-encoded
  32-byte random key separately and use the same key and limits across all
  replicas; coordinate rotations. Apply the required SQL migration and validate
  the agreed limits and failure behavior before relying on the control.

### Invitations, secrets, and data

- [ ] Deploy the template-capable worker and configure the production sender,
  restricted SendGrid key, active template, acceptance URL, and managed
  invitation key. Test actual delivery, acceptance, retries, expiry, and
  controlled replay; SendGrid acceptance is not proof of delivery.
- [ ] Provide reliable unattended worker operation and alerting. Verify
  recovery after restarts, abandoned leases, queue growth, failed delivery,
  and provider outages; do not rely on manually starting the development
  worker. Invitation secrets and links must not appear in logs.
- [ ] Verify least-privilege managed identities, SQL runtime and migration
  roles, secret access, and key rotation. Retain historical encryption keys for
  as long as recovery and retention require them.
- [ ] Implement and validate the [recovery and retention targets](https://docs.thedevdesk.com/platform/identity/operations/#organization-and-identity-lifecycle-policy).
  **MVP decision baseline:** retain the 24-hour RTO and one-hour RPO targets;
  do not relax the RPO without an explicit policy decision. A day of identity,
  membership, or invitation changes lost is not an acceptable default. These
  are targets, not guarantees, until SQL, Blob, and provider recovery are
  rehearsed together. Keep Azure SQL's current 7-day point-in-time recovery
  window and the 90-day backup-deletion target; do not extend backup retention
  or add recovery services without reviewing their cost. Keep audit events
  configurable with a 12-calendar-month default and manual cleanup. Active
  holds do not expire automatically. Keep released hold metadata for 12
  months and deletion/provider tombstones for at least 120 days after
  completion, subject to the longer backup/restore horizon. These metadata
  cleanup rules are policy targets, not implemented guarantees. Test database
  and key restoration, preserve existing audit records, and independently audit
  privileged access. Verify actions and their audit records commit together,
  runtime identities cannot change historical audit, and tenant audit views
  exclude secrets. This database recovery window is separate from
  the 30-day organization recovery period. Audit retention and the 90-day
  backup-deletion target are not automated guarantees.
- [ ] Before enabling permanent deletion, complete legal and privacy review and implement the
  [organization and identity lifecycle policy](https://docs.thedevdesk.com/platform/identity/operations/#organization-and-identity-lifecycle-policy),
  including audit retention, legal holds, Auth0 identity scope, backup handling,
  and access-token invalidation. An Owner must transfer all active or archived
  organizations before account deletion. Purge must respect the recovery
  period and holds, and restoring a backup must not resurrect deleted access
  or data.
- [ ] Deny application access for deleted accounts, including requests using
  already-issued access tokens. Provider-wide session revocation is deferred:
  Auth0's Management API session endpoints require an Enterprise plan.

### Lifecycle architecture and irreversible-operation boundary

The current deletion workflow is deliberately Development-only. Its local
journal and SQL session lock are useful safeguards for disposable test data,
but the local journal is not authoritative across hosts. When the optional
immutable Blob journal is configured, it retains deletion and hold evidence
outside SQL and provides the high-water mark used by the recovery-generation
fence. A host started before the generation advances is rejected at its next
guarded deletion barrier. This code and its local integration tests do not
establish that production storage, retention, SQL permissions, restore
procedures, or provider operations are configured or verified. Do not treat a
successful local reconciliation as proof that restored production state is
current.

The storage and provider boundaries are also independent:

- SQL transactions cannot atomically commit with blob writes or Auth0 identity
  deletion. Blob leases serialize operations on one image slot only; they do
  not fence SQL writers, other slots, or stale application hosts. Auth0
  deletion is external and cannot be rolled back if a later SQL step fails.
- Image version IDs and content fingerprints provide useful evidence, and the
  worker's image verifier is read-only. It checks current namespaced blobs and
  recorded versions against SQL and flags listed historical versions,
  snapshots and soft-deleted items without a SQL slot. It does not restore
  versions, verify unrecorded retained data for existing slots, inspect other
  namespaces, or prevent a stale writer from changing data after verification.
- The database hold lock protects normal hold changes only while its SQL
  session remains alive. It does not protect direct privileged changes,
  restore-time loss of registry state, or external systems that do not consult
  the registry. Provider identity use outside this database cannot be proven
  from local membership records alone.

Local integration tests simulate stale SQL state against pending and committed
Blob deletion evidence for both accounts and organizations; retries and the
recovery guard refuse to replay or expose that state. The recovery-generation
tests also verify that a host holding an earlier generation is rejected at a
guarded deletion barrier after the external generation advances. These tests
are not a target-environment SQL restore rehearsal and do not prove fencing of
in-flight Blob or provider operations.

Before any production deletion or coordinated restore is enabled, the optional
immutable hold/deletion evidence must be connected to a production runtime,
checked for freshness, and synchronized after every restore. Verify the
recovery-generation fence against stale hosts in the target environment and
provide safeguards for in-flight SQL, Blob, and provider operations across
recovery generations. The system must also prove provider identities are safe
to delete, preserve audit and legal obligations, and demonstrate failure,
retry, and restore behavior in a production-like environment. Until then, keep
production deletion disabled; do not describe the Development fence, hold
replay, or restore-generation commands alone as a coordinated
deletion-recovery guarantee.

Terraform also has opt-in private deletion, control, and provider-response
evidence containers with locked append-write policies. It requires explicitly
configured retention, image storage,
IAM, worker configuration, and an operator object ID; it may provision storage
resources when enabled. API and worker identities can write deletion evidence
but can only read hold and recovery-generation evidence. The API can only read
provider-response evidence; the deletion worker and the trusted storage operator
can write it. Only the operator can write hold and operator-resolution evidence.
Check for inherited roles that grant broader access; scoped Terraform assignments cannot
prove isolation. When enabled, hosts validate all three locked policies and the
configured retention at startup and require an active container-level Azure
legal hold on control evidence for every evidence operation. This conservative
hold also retains released-hold and recovery-generation evidence until a
reviewed cleanup mechanism exists. No infrastructure has been applied.

The one-shot Worker commands `--place-audit-hold`, `--release-audit-hold`, and
`--reconcile-audit-holds` use the operator's Azure CLI login for Blob and a
separate `ConnectionStrings:IdentityAuditHoldOperator` SQL identity. Provision
the operator Entra principal as a member of the database role
`AuditHoldOperator`; Terraform scopes its Blob Data Contributor roles to all three
evidence containers using `deletion_evidence_operator_object_id`. In the target
database, a DBA can provision the contained principal with:

```sql
CREATE USER [operator@tenant.example] FROM EXTERNAL PROVIDER;
ALTER ROLE AuditHoldOperator ADD MEMBER [operator@tenant.example];
```

Set `ConnectionStrings__IdentityAuditHoldOperator` to an Entra-authenticated SQL
connection with verified TLS, and set `DeletionEvidence__Enabled`,
`DeletionEvidence__ServiceUri`, `DeletionEvidence__ContainerName`,
`DeletionEvidence__ControlContainerName`,
`DeletionEvidence__ProviderResponsesContainerName`, and
`DeletionEvidence__MinimumRetentionDays` in the operator's local environment.
Use `az login` for the same Entra principal. After provisioning and before
starting evidence-enabled hosts, an appropriately authorized storage operator
must set a container-level Azure legal hold on the configured control container.
For example, after independently verifying the subscription and target:

```text
az storage container legal-hold set --resource-group <resource-group> --account-name <storage-account> --container-name deletion-control --tags identitycontrol
```

Wait at least 35 seconds for policy activation and verify the hold. When
`operations_alert` is configured, Terraform also creates a resource-group
activity-log alert for attempts to clear any container legal hold, including
failed attempts; verify event matching and delivery in the target environment.
Do not clear the control hold while any host is running
or a hold is active or unreconciled. Clearing and eventual cleanup require a
separately reviewed procedure and legal/privacy approval. Then initialize and
verify all three retention policies with
`dotnet run --project src/Identity.Worker -- --initialize-deletion-evidence`.
Initialization also creates the shared coordination blob. Stop all deletion
and recovery hosts before initialization or reinitialization; never recreate a
missing coordination blob or break its lease while a host or external request
may still be active. Repeat initialization if the configured minimum changes.
Supply the audit reason interactively for hold operations. For example:

```text
dotnet run --project src/Identity.Worker -- --place-audit-hold HOLD_GUID organization ORGANIZATION_GUID
dotnet run --project src/Identity.Worker -- --release-audit-hold HOLD_GUID
dotnet run --project src/Identity.Worker -- --reconcile-audit-holds
```

Reuse the same hold ID when retrying a partial placement or release. After
restoring SQL, run `--reconcile-audit-holds` before exposing the database; it
replays protected hold states but does not reconcile deletion markers or
synchronize the deletion recovery generation. Follow the separate restore
runbook for the generation-fence steps.

### Deployment and operations

- [ ] Before enabling a production worker, set `worker.monitoring_enabled` and
  provide `operations_alert` in the private Terraform variables. Use an
  existing Azure Monitor action group and explicitly choose the health window,
  queue-age threshold, and failure count with the operators who will respond.
  The resulting Log Analytics alerts cover missing queue-health records,
  overdue/dead-lettered queue work, and the worker's logged invitation,
  provider-log, and operational-check failures. The heartbeat is only emitted
  when worker monitoring is enabled; log-based alerts do not prove delivery or
  end-to-end health. Verify query matches and action-group receipt in a
  controlled target-environment test before relying on them.
- [ ] Configure the repository variable `PRODUCTION_CUSTOM_DOMAIN` to the
  public hostname actually serving production HTTPS, and configure GitHub
  failure notifications to reach the on-call operators. The daily
  `Monitor production TLS certificate` workflow verifies the public
  certificate chain, hostname, and a 30-day expiry window. An unset or
  unreachable hostname fails visibly. This check neither provisions nor
  renews certificates; choose and verify the certificate issuer, renewal
  ownership, and emergency rotation procedure separately.
- [ ] Set `cost_budget` in private production variables only after the owner
  approves the monthly amount in the subscription billing currency, the
  current/future month start date, and accountable recipient addresses. The
  example intentionally contains invalid placeholders. Terraform rejects a
  missing/non-positive amount or missing/invalid recipients. Its resource-group
  budget creates actual and forecast notifications; it is not a spending cap
  and does not include every provider or operational cost.
- [ ] Before production use, create the protected GitHub environments named
  `production-build`, `production-migration`, and `production-deployment`. Require reviewers,
  prevent self-review, and restrict both environments to protected branches
  (with `main` protected). The workflow checks these settings and fails closed
  if an approval rule is missing. In `production-build`, configure the public
  `VITE_AUTH0_DOMAIN`, `VITE_AUTH0_CLIENT_ID`, `VITE_AUTH0_AUDIENCE`, and
  `VITE_MANAGED_VERIFICATION_ENABLED` variables for production.
- [ ] Configure the `production-migration` environment with secrets
  `AZURE_MIGRATION_CLIENT_ID`, `AZURE_TENANT_ID`, and
  `AZURE_SUBSCRIPTION_ID`; configure variables
  `PRODUCTION_MIGRATION_RESOURCE_GROUP`, `PRODUCTION_ACR_NAME`,
  `PRODUCTION_ACR_LOGIN_SERVER`, and `PRODUCTION_MIGRATION_JOB_NAME`.
  Configure `production-deployment` with secrets
  `AZURE_DEPLOYMENT_CLIENT_ID`, `AZURE_TENANT_ID`, and
  `AZURE_SUBSCRIPTION_ID`; configure variables `PRODUCTION_APP_RESOURCE_GROUP`,
  `PRODUCTION_ACR_NAME`, `PRODUCTION_ACR_LOGIN_SERVER`,
  `PRODUCTION_API_APP_NAME`, `PRODUCTION_WEB_APP_NAME`, and
  `PRODUCTION_WORKER_APP_NAME`. Set actual target values and the same ACR name
  and login server in both environments; the workflow contains no resource
  IDs, names, credentials, or fallback values for an environment.
- [ ] Configure the migration job in Azure ahead of time with its production
  database connection, manual trigger, one completion, zero retries, and no
  command overrides. The workflow verifies the job shape but cannot read or
  attest the target of its stored database secret; an authorized operator must
  verify that separately before approving the migration.
- [ ] Set up a restricted ephemeral self-hosted runner with the
  `identity-production-network` label and Docker, Azure CLI, and GitHub CLI.
  It must reach the private production ACR and Azure management endpoints;
  limit its runner group to the protected release workflow and do not run
  untrusted pull-request code on it. Configure OIDC federation and least-
  privilege Azure roles separately for the migration and deployment
  identities. The migration identity needs only the configured migration job
  and ACR promotion rights; the deployment identity needs only the configured
  applications and ACR promotion rights.
- [ ] Dispatch `Production release` from `main` with the full source commit SHA,
  API, worker, and migration GHCR digest references from successful CI, and `APPLY` only
  after migration review and backup confirmation. The workflow verifies a
  successful CI run and source-commit labels, builds and scans the web image
  using production-build settings, promotes each image to the
  explicitly configured production ACR without changing its digest, runs the
  manual migration job under the first environment approval, then waits for a
  separate deployment-environment approval before updating API, worker, and
  web. It checks the existing single-revision applications and verifies each
  new revision's health and, for ingress-enabled apps, traffic. Do not retry a failed migration without
  investigation.
- [ ] Test rollback and partial-deployment recovery before authorizing a live
  release. The workflow stops on a failed health check and does not perform an
  automatic rollback; application rollback after a schema migration remains
  an operator-approved, compatibility-dependent action.
- [ ] Verify production SQL behavior, migrations, monitoring, alert delivery,
  provider-log availability, and the controlled operator procedures in the
  target environment.

#### Incident triage and recovery handoff

These are first-response steps, not evidence that restore has been rehearsed.
Keep environment names, approved contacts, and evidence locations in private
operations records. Follow the separate [deletion and restore recovery
runbook](deletion-recovery.md) for recovery and cutover steps.

1. Open an incident record with UTC start time, reporter, affected environment,
   alert/workflow URL, and current application image digests. Assign an
   incident lead and a separate operator for changes. Preserve relevant
   Azure/GitHub activity and application logs; redact credentials, tokens,
   invitation links, and personal data from shared notes.
2. Freeze unrelated releases, migrations, and infrastructure changes. In
   Azure Portal, inspect the affected Container Apps, active revision,
   replica/restart state, and Log Analytics records. For worker incidents,
   inspect queue-health, delivery, provider-log, and database-operation
   messages around the incident time. Check the configured action group and
   provider status independently. Do not manually replay or clear queued work
   until its idempotency and impact are understood.
3. If recovery is required, verify that the database owner and approved
   restore operator are available, and follow the separate restore runbook.
   Keep any restored database isolated until the documented checks and
   separately approved cutover are complete. Terraform backup settings are
   configuration intent, not proof of a restorable live backup.

After restore, the operator synchronization command is:

```text
dotnet run --project src/Identity.Worker -- --synchronize-deletion-recovery-generation
```

Run it with the restricted `ConnectionStrings:DeletionRecoveryOperator`
connection targeting the restored database. The command synchronizes the
database fence from the immutable evidence journal; it is not itself a complete
restore validation or cutover. See the [deletion and restore recovery
runbook](deletion-recovery.md).

For service incidents that do not require data restore, keep the deployment
frozen until the active failure is understood and a rollback/recovery action
has been reviewed. The manual production workflow is repository code only;
production environments, required reviewers, OIDC, runner networking, resource
names, Azure roles, alert recipients, and live acceptance still require
authorized environment setup. The Development migration workflow's reviewer
gate does not approve production work. The workflow does not apply Terraform,
and its existence is not production release authorization or proof of a live
deployment.

Use the [architecture](https://github.com/The-Dev-Desk/identity/blob/main/ARCHITECTURE.md) and
[operations release checklist](https://docs.thedevdesk.com/platform/identity/operations/#release-checklist) for the full
security invariants and procedures; this checklist does not replace them.
