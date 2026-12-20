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
the [operations guide](https://the-dev-desk.github.io/platform/identity/operations/) for costs, monitoring, and recovery.
The [Terraform guide](https://the-dev-desk.github.io/platform/azure/terraform/) describes a proposed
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
| Profile photos and organization logos | Optional private image endpoints validate and normalize uploads; authorized clients retrieve images through the API. [Image HTTP tests](https://github.com/The-Dev-Desk/identity/blob/main/tests/Identity.IntegrationTests/Features/ImageHttpTests.cs) use disposable SQL Server and Azurite. | Verify authenticated upload, read, and removal, role restrictions, storage permissions, and recovery in each target environment. Production deletion and consistent SQL/blob restore remain unresolved; see [image operations](https://the-dev-desk.github.io/platform/identity/operations/#profile-and-organization-images). |
| Invitations | An authorized member can invite a non-Owner role; no membership is created before acceptance. A new or existing user with the matching verified email can accept. Wrong-email, unverified, expired, and revoked invitations cannot grant access; retries cannot create duplicate memberships. An email must actually arrive and its link must work. | [Invitation workflow](https://github.com/The-Dev-Desk/identity/blob/main/tests/Identity.IntegrationTests/Features/Invitations/DatabaseInvitationWorkflowTests.cs) and [HTTP tests](https://github.com/The-Dev-Desk/identity/blob/main/tests/Identity.IntegrationTests/Features/Invitations/InvitationHttpTests.cs) use fake providers and delivery. Real SendGrid delivery, Auth0 verification, and the end-to-end browser flow remain to be verified for each deployment. A SendGrid `202` alone is not delivery. |
| Tenant access and MFA | An authenticated user can access only active organizations where they hold an active membership and the required permission. Changing a tenant ID or role in the client cannot grant access. Administrative operations reject missing or stale MFA evidence when enforcement is enabled. MFA is operator-configured, not a customer organization setting. | [Tenant authorization tests](https://github.com/The-Dev-Desk/identity/blob/main/tests/Identity.IntegrationTests/Features/Users/UserTenantAuthorizationTests.cs) and [MFA token tests](https://github.com/The-Dev-Desk/identity/blob/main/tests/Identity.IntegrationTests/Authorization/Auth0StepUpTokenTests.cs) cover representative cases with test identities. Verify the complete role matrix, real Auth0 MFA enrollment, recovery, and claim behavior in the target environment. MFA may be disabled only for test-only Development use. |
| Enterprise OIDC SSO | Experimental hosted setup and isolation have [HTTP tests](https://github.com/The-Dev-Desk/identity/blob/main/tests/Identity.IntegrationTests/Features/Organizations/SsoSetupHttpTests.cs) using test providers. | Complete the [SSO gates](#optional-enterprise-oidc-sso); do not offer it to customers yet. |
| Organization and members | An authorized user can list and update members and eligible roles, and remove an eligible membership. The Owner cannot be removed or assigned by ordinary role editing. Only the current Owner can transfer ownership to an eligible member; concurrent changes must not create two Owners. Final-membership removal leaves the account intact. | [Membership removal tests](https://github.com/The-Dev-Desk/identity/blob/main/tests/Identity.IntegrationTests/Features/Memberships/MembershipRemovalTests.cs) and [ownership transfer tests](https://github.com/The-Dev-Desk/identity/blob/main/tests/Identity.IntegrationTests/Features/Organizations/OwnershipTransferTests.cs) cover restrictions, concurrent changes, and audit rollback. The complete role matrix and browser journey still need environment-specific verification. |
| Archive and restore | Only the Owner can archive or restore the organization. Archive blocks ordinary tenant access while retaining memberships and audit; restore, before purge, returns access without losing those records. Stale versions must not overwrite newer changes. | [Organization HTTP tests](https://github.com/The-Dev-Desk/identity/blob/main/tests/Identity.IntegrationTests/Features/Organizations/OrganizationHttpTests.cs) exercise owner restrictions, versions, archive, and recovery. Confirm behavior in the deployed environment. |
| Invitation worker | A committed invitation can be delivered after a worker restart; expired leases are reclaimed, transient failures are retried, and failed jobs can be investigated and replayed without creating duplicate memberships. Invitation secrets and links must not appear in logs. | [Delivery tests](https://github.com/The-Dev-Desk/identity/blob/main/tests/Identity.IntegrationTests/Features/Invitations/InvitationDeliveryStoreTests.cs) cover claims and processing with a fake sender. Actual delivery, unattended operation, alerting, recovery, and controlled replay remain to be verified; the development worker may be manually stopped to save costs. |
| Account deletion | An owner must transfer every active or archived organization before deleting their account. An accepted deletion blocks application access, including existing tokens; retries reconcile linked provider identities and do not silently claim completion after provider failure. | The guarded workflow is explicitly **Development-only**, default-off, and requires strong recent MFA and a live worker. [Coordinator tests](https://github.com/The-Dev-Desk/identity/blob/main/tests/Identity.IntegrationTests/Features/Users/AccountDeletionCoordinatorTests.cs) cover retries and recovery with test providers. Production coordination, independently protected deletion evidence, audit/retention handling, and safe restore remain unimplemented; see [lifecycle policy](https://the-dev-desk.github.io/platform/identity/operations/#organization-and-identity-lifecycle-policy). |
| Organization purge and recovery | An archived organization is eligible for purge no earlier than 30 days after its recorded archive time, subject to approved holds. Deletion preserves required audit and a restore cannot reintroduce deleted access or data. Archives without a recorded time are not silently assigned a deletion date. | The opt-in purge and local journal are **Development-only**. [Purge and recovery tests](https://github.com/The-Dev-Desk/identity/blob/main/tests/Identity.IntegrationTests/Operations/DevelopmentDeletionRecoveryGuardTests.cs) exercise local guard behavior. Production-safe journal integrity and freshness, coordinated restore, legal holds, and retention are not implemented. Do not enable production purge. |
| Audit and privacy | Relevant actions and their database audit records commit together; runtime identities cannot change historical audit records. Authorized tenant users can view permitted records without receiving secrets. Retention and deletion respect approved policy and holds. | [Database role tests](https://github.com/The-Dev-Desk/identity/blob/main/tests/Identity.IntegrationTests/Persistence/DatabaseRuntimeRoleTests.cs) and [membership HTTP tests](https://github.com/The-Dev-Desk/identity/blob/main/tests/Identity.IntegrationTests/Features/Memberships/MembershipHttpTests.cs) cover representative restrictions and viewing. The configurable audit-retention policy and 90-day backup-deletion target are not automated guarantees; independent privileged-access audit, legal holds, and restoration require implementation or operational controls and target-environment verification. |
| Traffic protection | Sensitive operations enforce an agreed request budget across all API replicas and clients without trusting forged client addresses. Demonstrate the limit using at least two replicas and document behavior when the shared control is unavailable. | Default limits are **per replica**. An opt-in shared SQL limiter has local two-host tests, but requires migration, coordinated configuration, edge protection, load testing, and verification on actual replicas. Verification-email resend has a separate shared SQL budget and does not replace general rate limiting. |
| Setup and deployment | An IT-capable operator can follow the guides to configure Auth0, SendGrid, Azure, secrets, database roles, images, migration, and rollback without writing application code. A clean deployment can be repeated and its health, delivery, and alerts verified. | The guides and Terraform provide a starting point, not a verified no-code handoff. Terraform has only mock-provider validation; roles, secret values, networking, and other prerequisites are separately provisioned. CI can deploy development workloads but not infrastructure or production, and migration execution requires separate setup and approval. Validate and improve the handoff before claiming completion. |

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
  [shared rate limiting](https://the-dev-desk.github.io/platform/identity/operations/#shared-rate-limiting).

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
- [ ] Implement and validate the [recovery and retention targets](https://the-dev-desk.github.io/platform/identity/operations/#organization-and-identity-lifecycle-policy),
  including the 24-hour RTO, one-hour RPO and configurable audit retention. Test database and
  key restoration, preserve existing audit records, and independently audit
  privileged access. Verify actions and their audit records commit together,
  runtime identities cannot change historical audit, and tenant audit views
  exclude secrets. Keep Azure SQL's default 7-day point-in-time recovery for
  now; consider 35 days for production after evaluating recovery needs and
  additional storage costs. This database recovery window is separate from
  the 30-day organization recovery period. Audit retention and the 90-day
  backup-deletion target are not automated guarantees.
- [ ] Before enabling permanent deletion, complete legal and privacy review and implement the
  [organization and identity lifecycle policy](https://the-dev-desk.github.io/platform/identity/operations/#organization-and-identity-lifecycle-policy),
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
but neither is authoritative across hosts, database restore, or loss of the
SQL session. The SQL hold registry is in the same recoverable database as the
data it protects; an older restore can therefore lose a later hold or deletion
record. Do not treat a successful local reconciliation as proof that restored
production state is current.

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

Before any production deletion or coordinated restore is enabled, the design
must add independently protected and freshness-verifiable hold/deletion
evidence, define how it is reconciled after every restore, and fence stale
hosts and in-flight SQL, blob, and provider operations across recovery
generations. It must also prove the provider identities are safe to delete,
preserve audit and legal obligations, and demonstrate failure, retry, and
restore behavior in a production-like environment. Until then, keep production
deletion disabled; do not describe the read-only verifier, blob versioning, or
local journal as a coordinated recovery guarantee.

### Deployment and operations

- [ ] Verify production SQL behavior, migrations, monitoring, alert delivery,
  provider-log availability, and the controlled operator procedures in the
  target environment.
- [ ] Establish reviewed deployment automation, protected state,
  least-privilege credentials, immutable scanned images, rollback procedures,
  and access-controlled deployment approvals. Verify actual CI and deployment
  results.
- [ ] Estimate production costs and set budgets and alerts for compute,
  networking, storage, backups, logs, provider services, and operations.
  Budget alerts are not spending caps.

Use the [architecture](https://github.com/The-Dev-Desk/identity/blob/main/ARCHITECTURE.md) and
[operations release checklist](https://the-dev-desk.github.io/platform/identity/operations/#release-checklist) for the full
security invariants and procedures; this checklist does not replace them.
