# Azure Terraform

> **In progress:** This configuration has only been checked with mock Azure
> providers. It has not been applied, imported, or verified against a real
> deployment. Do not apply it or import existing resources yet.

The configuration models the Azure foundation, API, React SPA, worker,
manual database migration job, and an optional security-failure alert. It
expects an existing resource group, network subnets, and (for production)
linked private DNS zones. It does not create Auth0 or SendGrid accounts,
provision secret values, create SQL logins, or configure a TLS edge other than
the Container Apps ingress.

## Environments and costs

- **Development:** a serverless SQL database uses Azure's free offer and pauses
  when its free allowance is exhausted. Container Apps use an external
  registry and the SQL and vault endpoints use restricted public networking
  and subnet service endpoints. The API and web apps scale to zero, which can
  cause cold-start delays. The development web app and idle worker use
  0.25 vCPU and 0.5 GiB; an active worker uses 0.5 vCPU and 1 GiB.
- **Production:** provisioned SQL with geo-redundant backups, a Premium Azure
  Container Registry, and private SQL, Key Vault, and registry endpoints. The
  public HTTPS SPA and internal API share a VNet-integrated Container Apps
  environment. There is no separate web application firewall.

Internal app ingress alone does not prevent an environment-level HTTP route
from exposing the API. Restrict permission to manage those routes, and verify
that none target the API before release and after routing changes. See
[Azure Container Apps routing](https://learn.microsoft.com/en-us/azure/container-apps/rule-based-routing#routing-and-authorization-model).

Azure resources can incur charges even when the development database is
paused. Container Apps, networking, registry, logs, storage, backup, alerts,
and data transfer can be billable; provider quotas and pricing vary. Estimate
costs for your region and configuration before provisioning. Production
requires an explicit resource-group monthly budget and alert recipients.
Terraform configures actual-cost alerts at 50%, 80%, and 100% of that budget,
plus a 100% forecasted-cost alert. The amount must be set from a reviewed
estimate in the subscription's billing currency; no budget amount is assumed
by the module. These alerts are not a hard spending limit, may arrive after
costs are incurred, and cover only the configured resource group. Separately
budget shared resources and costs outside that group.
Log Analytics retention is 30 days in development and 90 days in production.

### Illustrative production estimate

For orientation, the production Terraform baseline in `westus3` is about
**$295/month USD** before tax, discounts, usage-based charges, or shared
network costs. This uses 730 hours per month and Azure retail rates checked on
2026-12-20; actual subscription prices and currency can differ.

| Component | Assumption | Monthly estimate |
| --- | --- | ---: |
| Azure SQL Database | General Purpose, Gen5, 2 vCores, provisioned compute | $222.24 |
| Azure Container Registry | Premium, one region, average month | $50.69 |
| Private endpoints | SQL, Key Vault, and registry; 730 hours | $21.90 |
| **Baseline subtotal** | Excludes application replicas and variable charges | **$294.83** |

With the API, web app, and active worker each held at the production minimum of
one 0.5-vCPU/1-GiB replica, allow another **$35-$118/month** for Container Apps
compute, depending on idle versus active time and before any unused
subscription-level free grant. This Terraform configuration uses only the
Consumption workload profile, which has no environment management fee. That
gives an indicative **$330-$413/month**
before logs beyond the free allowance, SQL data storage, optional image
storage, private-link data processing, egress, additional replicas, and
shared networking. These exclusions can materially increase the bill.

The estimate uses the [Azure Retail Prices API](https://prices.azure.com/api/retail/prices)
and current [Azure SQL Database](https://azure.microsoft.com/en-us/pricing/details/azure-sql-database/single/),
[Container Apps](https://azure.microsoft.com/en-us/pricing/details/container-apps/),
[Container Apps billing](https://learn.microsoft.com/en-us/azure/container-apps/billing),
[Container Registry](https://azure.microsoft.com/en-us/pricing/details/container-registry/),
[Private Link](https://azure.microsoft.com/en-us/pricing/details/private-link/),
and [Azure Monitor](https://azure.microsoft.com/en-us/pricing/details/monitor/)
pricing pages. Analytics Logs ingestion includes 5 GB/month per billing account,
then is about $2.30/GB in this region; retaining Analytics Logs for 90 days
instead of the included 31 days adds storage charges. Recheck rates and actual
resource choices in the Azure pricing calculator before setting the production
budget. The estimate is not a quote or a spending limit.

## Configuration and prerequisites

Copy [development.tfvars.example](development.tfvars.example) or
[production.tfvars.example](production.tfvars.example) to an ignored
`*.tfvars` file and fill in your own values. `company_prefix`,
`environment`, and `unique_suffix` generate resource names. The optional
`resource_names` map supplies exact existing names when adopting resources.
Never put real values in the examples or commit private variable files.

The Container Apps subnet must be suitable for a workload-profile environment.
For development, enable the SQL and Key Vault service endpoints and specify
only trusted administrator IPs in `development_vault_ip_rules`. Production
requires an endpoint subnet and the SQL, vault, and registry private DNS
zones linked to the client VNet. Private DNS, network reachability, and
appropriate operator access must be verified independently.

Optional `image_storage_enabled` provisions a private image container and
grants the API identity Blob Data Contributor at container scope. Storage uses
Entra authorization, disallows shared keys and anonymous access, and retains
deleted blobs and containers for seven days. Development exposes the
authenticated storage endpoint; production additionally requires a linked
`blob` private DNS zone and a private endpoint. Storage provisioning alone
does not enable uploads: `image_uploads_enabled` defaults to false. Set it
only after applying the image migration, verifying managed-identity data-plane
access and arranging deletion, recovery, retention and restore procedures.
The API requires IAM and receives the storage origin and its own user-assigned
identity client ID. Terraform mock tests do not establish actual Azure
provisioning or access; independently verify the target environment.

### SQL and image recovery preparation

The agreed **24-hour RTO and one-hour RPO are objectives, not verified
capabilities**. No coordinated backup, restore automation, recovery point
monitoring, or recovery drill is implemented here. SQL's automatic backups
use local redundancy in development and requested geo redundancy in
production; the image account uses LRS in both. SQL geo-restore therefore
does not provide a matching regional image recovery path. This configuration
does not protect against loss of the image storage account or its region.
SQL transaction-log backups are managed by Azure, approximately every 10
minutes, not an operator-configured one-hour backup schedule; geo replication
is asynchronous. SQL point-in-time backups are also lost if the server is
deleted. No SQL long-term retention policy is configured.

For an explicitly reviewed deployment, setting
`image_blob_point_in_time_restore_enabled = true` opts the image account into
blob versioning, change feed, and point-in-time restore. It requires
`image_storage_enabled = true`; it does not enable uploads. The configured
six-day restore window is shorter than the
seven-day blob soft-delete and change-feed retention, with seven-day container
soft delete. History starts only after enablement; it is not retroactive.
Versioning and retained change feed increase costs, and versions remain until
explicitly deleted. No lifecycle cleanup is configured: plan and approve
retention, privacy/deletion obligations, cost controls and monitoring
separately. Do not turn off the option or shorten retention without assessing
the loss of recovery history; review any plan against the actual account
before an approved change.

Blob point-in-time restore is an **in-place** operation for supported block
blobs in a standard StorageV2 account. It blocks operations in the restored
range and cannot restore a deleted container or account; container soft delete
is a separate recovery mechanism. Archived blobs, active leases, immutable
blobs, unsupported blob types and other platform limitations can prevent or
complicate a restore. In particular, Azure can report a successful restore
while leaving immutable blobs unchanged; validate those blobs separately rather
than treating success as proof of a consistent point-in-time state. Version-level
immutability is not supported with point-in-time restore, snapshots are not
restored, and customer-managed storage failover resets the earliest restore
point. SQL point-in-time restore creates a *new* database on
the same server, not an overwrite; geo-restore uses the most recent available
replicated backup rather than a user-selected matching timestamp. SQL and
blob recovery have independent histories and are not atomic together.

Before any real recovery, an authorized incident lead must:

1. Stop and verify all API, worker, migration, and other writers are quiesced,
   including in-flight image and database operations. Record the incident
   timeline and preserve the original data and evidence.
2. Select a known application-consistent checkpoint and verify it is available
   in **both** recovery histories. A shared timestamp alone is not proof of
   consistency: a blob operation and its SQL reference may straddle it. This
   repository does not establish such checkpoints or provide cross-store
   reconciliation. If no suitable checkpoint exists, explicitly assess data
   loss and reconcile missing, extra, or mismatched images before resuming.
3. Confirm access, network/DNS, quotas, recovery scope, and separately approved
   restore procedures. Restore SQL to a new database; blob restore affects the
   selected live account/ranges, so protect current data by a separately
   verified backup or isolated recovery approach before proceeding. Never
   assume a geo-restored database aligns with blobs.
4. Validate database integrity, image references and actual blob contents;
   reconcile discrepancies, then separately approve and perform connection
   cutover and resumption of writes. Record the selected recovery point, data
   loss, and elapsed time.

Design and exercise a regional image backup and recovery path, checkpoint or
reconciliation process, restore permissions, monitoring and alerts, and a
full isolated end-to-end drill before treating either objective as achievable.
Measure recovery point age and end-to-end elapsed time, including isolation,
validation, cutover, and external dependencies. Azure restore durations vary.
See Microsoft's [SQL recovery](https://learn.microsoft.com/en-us/azure/azure-sql/database/recovery-using-backups)
and [blob point-in-time restore](https://learn.microsoft.com/en-us/azure/storage/blobs/point-in-time-restore-overview)
documentation for current support and limitations. The
[AzureRM storage account reference](https://registry.terraform.io/providers/hashicorp/azurerm/4.81.0/docs/resources/storage_account#blob_properties-1)
documents the configured provider properties.

`app_images` contains immutable, digest-pinned API, web, worker, and migration
image references. Development additionally requires `development_registry`
with a registry username and a **versioned Key Vault secret reference**, not
the password itself. Production images must be in the private registry; image
publishing requires a runner with network access to that registry.
Setting `app_images` to null omits workloads from the configuration. If they
are already managed in state, Terraform will plan to delete them; null does not
relinquish management while preserving them.

IAM defaults off. Configure `iam` only after verifying the actual immediate
Container Apps proxy trust boundary; do not substitute a broad client network.
Production requires MFA. The optional `worker` can remain idle with all its
processing flags off. Invitation delivery, provider-log ingestion, the manual
`migration` job, and `security_alert` require their respective configuration
objects and separately provisioned credentials or action group. The API and
worker receive only individually scoped Key Vault secret-read grants.
For an Auth0 custom domain, set `iam.auth0_management_issuer` and, when
provider logs are enabled, `worker.provider_logs.management_issuer` to the
canonical Auth0 tenant HTTPS origin ending in `/`. Omit them when the relevant
issuer already uses that origin. See the [Auth0 guide](../../docs/identity/auth0.md).
For invitation account guidance, set `iam.auth0_invitation_connection` to
that environment's exact Auth0 database connection name; omit it to disable
account lookup.
The current Terraform workload configuration does not wire managed-verification
settings or its Auth0 and SendGrid secret references. Provisioning secrets or
setting the SPA build flag alone does not enable the flow; coordinate host
configuration and secret-scoped access separately. See the
[managed verification setup](../../docs/identity/auth0.md#optional-managed-verification-handoff).
Terraform resource ordering does not guarantee that DNS or Azure RBAC
propagation has completed before an image pull or secret lookup.

Create secrets in Key Vault through a secure channel, outside Terraform. The
configuration uses secret names and explicit versions rather than values for
Container Apps secret references. The invitation encryption key is accessed
by name so the application can use the appropriate key version.
After changing a Container App's versioned secret references, deploy a new
revision or restart its active revisions so running replicas pick up the
updated values. Verify the affected API, web, or worker before revoking old
credentials. Changing a secret reference alone does not restart replicas.
Provision the SQL migration and restricted runtime identities and role
memberships separately. Verify actual delivery, monitoring and alert routing;
an alert cannot fire on logs that are not being ingested.

## State and adopting an existing environment

Terraform state and saved plans can contain sensitive data and resource
identifiers, including provider-returned values. This root uses the Azure Blob
(`azurerm`) backend with Entra authentication; it does not support local state
for real plans or applies. Bootstrap the state storage account and container
separately before using the backend. Enable blob versioning and soft delete,
disable shared-key and public access, restrict network access to trusted
operators or runners, and grant the Terraform identity only the required
container-scoped `Storage Blob Data Contributor` role. Blob leases provide
state locking.

Copy [backend.hcl.example](backend.hcl.example) to the ignored `backend.hcl`
and replace its placeholders. Use separate containers or storage accounts and
distinct identities for development and production; the example is for
production. Authenticate locally with Azure CLI and Entra auth, or use
short-lived OIDC credentials in a protected deployment environment. Never put
storage account keys in backend configuration. The runner must be able to
reach the state account's network endpoint.

```powershell
terraform -chdir=infra\terraform init -backend-config=backend.hcl -lockfile=readonly
terraform -chdir=infra\terraform plan -var-file=production.tfvars
```

The `-backend=false` initialization below is only for mock-provider checks; it
does not validate the remote backend or authorize a real plan. Keep backend
settings and variable files private. Ignore rules are a safeguard, not a
substitute for reviewing what is committed. Never store credentials in
frontend build arguments, Terraform variables, plans, or source control.

Before any import, inventory the live environment, back up data and state,
select exact name overrides, and review a resource-by-resource import mapping.
Import changes Terraform state; it does not reconcile the real resource to the
configuration. Review the resulting plan for replacements, deletions, network
changes, privilege changes, and cost changes. Do not run an import or apply
against the existing environment without separate approval. `prevent_destroy`
on the SQL server, database, and vault does not protect against every
potentially disruptive change.

### Development adoption checklist

Existing API and worker configuration may differ from this Terraform
configuration, particularly after changes made outside Terraform. Applying
unreconciled database secret references can redirect a workload. Before
adopting Terraform:

1. Have an authorized operator verify the current live database connections and
   the intended API and worker Key Vault secret versions without sharing secret
   values in documentation, source control, or chat.
2. Provision or update the separate versioned secrets as needed so both target
   the intended database with their respective restricted identities. Verify
   secret access and networking for each workload.
3. Inventory the remaining live configuration and reconcile the Terraform
   inputs and resource mapping. Review a plan for unintended changes, including
   replacement of the live database connection settings.
4. Obtain separate approval before any import or apply. After an approved
   change, verify both workloads and their database access before retiring old
   secret versions or credentials.

The configuration enables vault purge protection, which cannot subsequently be
disabled, and creates distinct identities for each workload. Existing apps may
use different identities or direct Container Apps registry secrets; switching
them to the modeled Key Vault references requires separately provisioned
secrets and reviewed permissions. A targeted plan against some existing
development resources does not establish that the remaining resources can be
safely adopted.

## Checks

These commands require Terraform 1.11 or later, use mock providers, and do not
authenticate to Azure:

```powershell
terraform -chdir=infra\terraform init -backend=false -lockfile=readonly
terraform -chdir=infra\terraform fmt -check -recursive
terraform -chdir=infra\terraform validate
terraform -chdir=infra\terraform test
```

They do not prove live Azure permissions, networking, image pulls, probes,
cost, provider behavior, or safe adoption. IAM, invitations, and production
use remain blocked until the release checks in the repository documentation
have been completed.
