# Local development

## Prerequisites

- A supported [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).
- PowerShell 7 for the commands and validation scripts below.
- Windows SQL Server LocalDB or another SQL Server instance for local development; Docker with Linux containers is required for integration tests and the container-based hosts.
- An Auth0 tenant and a separate browser/native application to obtain end-user tokens.
- For invitations or managed verification: a SendGrid account, an HTTPS frontend, and access to Azure Key Vault using managed identity or the explicitly enabled Development-only Azure CLI option.
- For infrastructure checks: the Terraform CLI version pinned in [CI](https://github.com/The-Dev-Desk/identity/blob/main/.github/workflows/ci.yml).

## Local setup

Run commands from the repository root. Open `Identity.sln` in Visual Studio, or use the CLI:


```powershell
dotnet restore .\Identity.sln
dotnet tool restore
dotnet build .\Identity.sln
dotnet dev-certs https --trust
dotnet run --project .\src\Identity.Api\Identity.Api.csproj --launch-profile https
```

The HTTPS development API listens at `https://localhost:7225`. The generated OpenAPI document is at `/openapi/v1.json` in Development; no Swagger UI is configured. IAM is disabled by default, so `/v1` feature routes are absent until [SQL](#sql-database-setup) and [Auth0](auth0.md#auth0-setup) are configured. `/health` and `/alive` are available in Development; readiness includes SQL connectivity when IAM is enabled.

Two optional development hosts are provided. Both use a SQL Server container, not Windows LocalDB:

- **Aspire:** select `src\Identity.AppHost` as the startup project. It models SQL Server, migration, API, and worker resources. Local AppHost startup, API health, and database access have been verified; worker delivery requires separate configuration.
- In the Development AppHost profile, the worker runs in Development and reads
  its own .NET user secrets. Restart AppHost after changing its resource
  configuration; restart the worker after changing its user secrets.
- **Compose:** [compose.yml](https://github.com/The-Dev-Desk/identity/blob/main/compose.yml) models the same baseline. `docker compose up --build` requires `MSSQL_SA_PASSWORD` and `IDENTITY_MIGRATION_CONNECTION` from an untracked secret source. The migration connection uses server `database`, database `Identity`, and local migration credentials. API and database ports are bound to localhost; IAM and worker processing are off by default. The HTTP-only API container requires a separately configured TLS edge before using `/v1` routes.

For an existing development setup, the old `Auth` configuration keys and `AUTH_MIGRATION_*` variables have no automatic fallback: use the `Identity` keys and `IDENTITY_MIGRATION_*` variables documented below. Changing the database or Compose project name does not migrate existing data. Verify the target database and volume and preserve migration history and catalog seed IDs before changing them.

## Local blob storage emulator

Start the standalone Azurite Blob service without starting SQL Server:

```powershell
docker compose -f compose.storage.yml up -d
docker compose -f compose.storage.yml ps
```

The emulator listens only on `127.0.0.1:10000` by default. Set
`AZURITE_BLOB_PORT` before starting it to use another local port. Its data is
kept in a Docker volume; `docker compose -f compose.storage.yml stop` stops it
without deleting that data. Use the emulator's well-known development account
only locally, never for Azure resources or real credentials.

For the API image feature, use the default port and create a private container
named `images` using Azure Storage Explorer's local emulator connection, or
use Azure CLI with the emulator's published development-only account key:

```powershell
$emulatorKey = docker exec identity-storage-azurite-1 node -e "const c=require('/opt/azurite/dist/src/common/utils/constants.js'); console.log(Buffer.isBuffer(c.EMULATOR_ACCOUNT_KEY) ? c.EMULATOR_ACCOUNT_KEY.toString('base64') : c.EMULATOR_ACCOUNT_KEY)"
az storage container create --name images --account-name devstoreaccount1 --account-key $emulatorKey --blob-endpoint 'http://127.0.0.1:10000/devstoreaccount1' --public-access off
Remove-Variable emulatorKey
```

Apply the image-slot database migration before enabling the API; see
[SQL Database setup](#sql-database-setup). Aspire applies migrations through
its migration resource before starting the API. IAM must also be enabled.
For a directly run API or Aspire, configure the API project's user secrets:

```powershell
dotnet user-secrets set 'Images:Enabled' 'true' --project .\src\Identity.Api\Identity.Api.csproj
dotnet user-secrets set 'Images:UseAzurite' 'true' --project .\src\Identity.Api\Identity.Api.csproj
```

Restart the API after changing either image setting; image routes are selected
at startup. For Aspire, stop and restart the debugging session so the API
resource starts with the new settings. Refresh the SPA afterwards. The API
fails startup if the container is public or required SQL procedure permissions
are missing. The built-in Azurite client uses port 10000; a custom compose
port is not supported by this application setting.

When using enrolled development deletion or purge, configure the same
`Images:Enabled` and `Images:UseAzurite` settings for the worker and keep the
worker's account/organization deletion connections configured. Start recovery
under its exclusive host lock before the API. Disabling image settings on the
worker while image rows exist prevents safe deletion; SQL barriers fail closed.
See [image storage operations](operations.md#profile-and-organization-images).

## SQL Database setup

### 1. Start a development SQL Server

#### Option A: Windows LocalDB

Run the API and worker directly on Windows under the Windows account that owns or can access the LocalDB instance. Check the instance and start it if necessary:

```powershell
SqlLocalDB.exe info MSSQLLocalDB
SqlLocalDB.exe start MSSQLLocalDB
```

A local Windows-authenticated connection string for a database named `Identity` is:

```text
Server=(localdb)\MSSQLLocalDB;Database=Identity;Integrated Security=True;Encrypt=True;TrustServerCertificate=True
```

Substitute your database name if needed. LocalDB is Windows-only and is not reachable as `(localdb)\MSSQLLocalDB` from the Linux containers used by Compose or the Aspire migration resource. Those hosts use their own containerized SQL Server instead. Docker is still required for the integration tests.

#### Option B: SQL Server in Compose

The default host port in Compose is `14333`. Set both required variables before starting only the database, because Compose interpolates the complete file:

```powershell
$env:MSSQL_SA_PASSWORD = Read-Host -MaskInput 'Choose a strong local SQL administrator password'
$env:IDENTITY_MIGRATION_CONNECTION = Read-Host -MaskInput 'Compose migration connection string (server database,1433; database Identity)'
docker compose up -d database
docker compose ps database
```

The Compose migration connection has this shape; replace the placeholder only in your secret source:

```text
Server=database,1433;Database=Identity;User ID=sa;Password=<local-password>;Encrypt=True;TrustServerCertificate=True
```

Use the local SQL administrator only for development database setup and migration, not as the API or worker runtime identity. If using another SQL Server instance, skip the container and substitute its server and port.

#### Option C: Aspire SQL Server

Before starting AppHost, store the local SQL Server administrator password in
AppHost user secrets. For an existing Aspire data volume, use its current
administrator password: setting a different container password does not change
the password stored in an existing SQL Server database.

```powershell
$password = Read-Host -MaskInput 'Local SQL Server administrator password'
@{ 'Parameters:sql-password' = $password } | ConvertTo-Json -Compress |
    dotnet user-secrets set --project .\src\Identity.AppHost\Identity.AppHost.csproj
Remove-Variable password
```

Choose a strong SQL Server-compatible password for a new volume. Keep it
private and do not commit it. AppHost creates a SQL Server container with an
`Identity` database and a persistent Docker data volume. It uses local port
`14334`, which must be available. The data is separate from LocalDB and hosted
databases. AppHost runs its migration resource before starting the API and
worker; the manual migration steps below are for setups managed independently.

To inspect this database from a local SQL client:

1. Connect to `tcp:127.0.0.1,14334`. Choose SQL Server Authentication,
   enter `sa` as the user, and select the `Identity` database.
2. Use the local SQL administrator password stored in AppHost user secrets. If
   needed, run the following in a private PowerShell window, replacing
   `YOUR_SQL_CONTAINER` with the name shown by `docker ps`:

   ```powershell
   docker inspect --format '{{range .Config.Env}}{{println .}}{{end}}' YOUR_SQL_CONTAINER | Select-String '^(MSSQL_SA_PASSWORD|SA_PASSWORD)='
   ```

   The password is the value after `=`. This command displays a secret; do not
   share its output, screenshots, or connection strings. Use the administrator
   account only for local setup, migration, or database inspection.
3. Enable encryption and trust the server certificate for this local
   self-signed SQL container. Do not use certificate trust bypasses for hosted
   or production databases.

Restarting or removing the container does not itself remove its data volume;
deleting the volume deletes the stored database. Avoid modifying or deleting
data unless intended.

### 2. Apply migrations

EF tooling reads **`IDENTITY_MIGRATION_CONNECTION`**, not the API's appsettings connection. For Windows LocalDB, the following uses Windows authentication and the `Identity` database:

```powershell
$env:IDENTITY_MIGRATION_CONNECTION = 'Server=(localdb)\MSSQLLocalDB;Database=Identity;Integrated Security=True;Encrypt=True;TrustServerCertificate=True'
$env:IDENTITY_MIGRATION_REQUIRE_VERIFY_FULL = 'false'
dotnet ef database update --project .\src\Identity.Infrastructure\Identity.Infrastructure.csproj --context Identity.Infrastructure.Persistence.Database.IdentityDbContext --no-build
Remove-Item Env:\IDENTITY_MIGRATION_CONNECTION
Remove-Item Env:\IDENTITY_MIGRATION_REQUIRE_VERIFY_FULL
```

For a CLI migration against the Compose database from your machine, use server `127.0.0.1,14333` instead:

```powershell
$env:IDENTITY_MIGRATION_CONNECTION = Read-Host -MaskInput 'Host migration connection string (server 127.0.0.1,14333; database Identity)'
$env:IDENTITY_MIGRATION_REQUIRE_VERIFY_FULL = 'false'
dotnet ef database update --project .\src\Identity.Infrastructure\Identity.Infrastructure.csproj --context Identity.Infrastructure.Persistence.Database.IdentityDbContext --no-build
Remove-Item Env:\IDENTITY_MIGRATION_CONNECTION
Remove-Item Env:\IDENTITY_MIGRATION_REQUIRE_VERIFY_FULL
```

`TrustServerCertificate=True` and the disabled verification requirement are **only for local development**, such as LocalDB or the self-signed SQL container. For Azure or other non-development environments, set `IDENTITY_MIGRATION_REQUIRE_VERIFY_FULL=true`, use `Encrypt=True;TrustServerCertificate=False`, and use a separately privileged migration identity. The API does not automatically apply production migrations. The initial migration is intended for a new database; never reset an applied production migration history.

### 3. Provision runtime identities

The migration creates `ApiRuntime`, `WorkerRuntime`, and `ProviderLogRuntime` roles. `ApiRuntime` includes the shared `CoreRuntime` role. Provision distinct database users and grant only the corresponding runtime role; do not grant `db_owner` or direct protected-table mutation rights.

For Windows LocalDB, the instance owner normally has administrative privileges. Using that same Windows account for migration, API, and worker is convenient for local development but does **not** validate the restricted runtime roles or separation of identities. Use separately provisioned identities on SQL Server or Azure SQL to verify those security boundaries; the integration tests also exercise restricted database identities.

For local SQL authentication, create separate logins in `master` using your SQL administration tool, then users in `Identity`. The following is a template, not a script with usable credentials:

```sql
USE [master];
CREATE LOGIN [identity_api_local] WITH PASSWORD = '<unique-api-password>';
CREATE LOGIN [identity_worker_local] WITH PASSWORD = '<unique-worker-password>';
USE [Identity];
CREATE USER [identity_api_local] FOR LOGIN [identity_api_local];
CREATE USER [identity_worker_local] FOR LOGIN [identity_worker_local];
ALTER ROLE ApiRuntime ADD MEMBER [identity_api_local];
ALTER ROLE WorkerRuntime ADD MEMBER [identity_worker_local];
```

Keep passwords in a secure local source, not committed SQL files. Add a distinct `ProviderLogRuntime` user only if log ingestion is enabled.

For **Azure SQL**, configure an Entra administrator and managed identities. An authorized administrator must separately create each contained user, verify that it maps to the intended identity, and grant its role:

```sql
CREATE USER [<api-managed-identity-name>] FROM EXTERNAL PROVIDER;
ALTER ROLE ApiRuntime ADD MEMBER [<api-managed-identity-name>];
```

Repeat with distinct worker and provider-log identities and their roles. Resolve duplicate Entra display names using Azure SQL's supported object-ID syntax. Migration privileges are separate and should be time-limited. Azure management-plane RBAC alone does not provision SQL users or grant database permissions.

A user-assigned managed-identity runtime connection has this shape:

```text
Server=tcp:<server>.database.windows.net,1433;Database=Identity;Authentication=Active Directory Managed Identity;User ID=<identity-client-id>;Encrypt=True;TrustServerCertificate=False
```

Verify private networking, DNS, effective database permissions, backups, and restore before release. See [Azure SQL managed identity authentication](https://learn.microsoft.com/en-us/sql/connect/ado-net/sql/azure-active-directory-authentication?view=sql-server-ver17).

## API configuration

.NET configuration uses `Section:Key` names in JSON and user secrets, or `Section__Key` names in environment variables. Environment variables override JSON. Keep real credentials out of every tracked appsettings file; user secrets are development-only and are not encrypted.

Merge this **non-secret example** into `src\Identity.Api\appsettings.Development.json`, replacing the public identifiers:

```json
{
  "Iam": {
    "Enabled": true,
    "Issuer": "https://your-tenant.us.auth0.com/",
    "Audience": "https://identity-api.example.com",
    "Auth0ClientId": "YOUR_MANAGEMENT_CLIENT_ID",
    "TenantMfaRequired": false,
    "TenantMfaClaimNamespace": "https://claims.example.com/auth/",
    "TenantMfaAllowedClients": ["YOUR_BROWSER_CLIENT_ID"],
    "InvitationsEnabled": false
  }
}
```

This example leaves `ConnectionStrings:Identity` unchanged. The development appsettings already points to Windows-authenticated LocalDB. If a user secret or environment variable overrides that connection, update or remove the override to use LocalDB. The LocalDB owner account does not verify restricted runtime permissions.

For a separate SQL Server connection, such as the restricted `identity_api_local` login created earlier, store the complete connection string in user secrets:

```powershell
dotnet user-secrets set 'ConnectionStrings:Identity' (Read-Host -MaskInput 'Full API SQL connection string') --project .\src\Identity.Api\Identity.Api.csproj
```

For the Compose SQL Server accessed from a Windows-hosted API, that connection has this shape:

```text
Server=127.0.0.1,14333;Database=Identity;User ID=identity_api_local;Password=<api-password>;Encrypt=True;TrustServerCertificate=True
```

For either database option, set the Auth0 secret and start the API:

```powershell
dotnet user-secrets set 'Iam:Auth0ClientSecret' (Read-Host -MaskInput 'Auth0 Management client secret') --project .\src\Identity.Api\Identity.Api.csproj
dotnet run --project .\src\Identity.Api\Identity.Api.csproj --launch-profile https
```

Outside Development, require verified SQL TLS and a separate management listener. For example, configure `Health__ManagementPort=8081` and `ASPNETCORE_URLS=http://+:8080;http://+:8081` **behind a controlled TLS-terminating edge**. Restrict port 8081 to platform probes, configure only the actual trusted proxy networks, and do not expose it to clients. A management port alone is not authentication. `/health` readiness and `/alive` liveness are available only there; application routes are unavailable there. The [Terraform configuration](https://github.com/The-Dev-Desk/identity/blob/main/infra/terraform/README.md) has not been verified live.

## Configuration reference

The API and worker are separate hosts: configure each independently. Feature flags default to `false`; MFA enforcement defaults to `true` except in the checked-in Development configuration. An idle worker logs a warning when no processing is enabled.

| Setting | Purpose |
|---|---|
| `ConnectionStrings:Identity` | The host's restricted SQL connection |
| `Iam:Enabled` | Enables authenticated `/v1` features |
| `Iam:Issuer`, `Iam:Audience` | Exact trusted Auth0 issuer and API Identifier |
| `Iam:Auth0ManagementIssuer` | Canonical Auth0 tenant HTTPS origin for the Management API audience; omit when it matches `Iam:Issuer` |
| `Iam:Auth0ClientId`, `Iam:Auth0ClientSecret` | Server-only Management API profile-read credentials |
| `Iam:Auth0InvitationConnection` | Optional exact Auth0 database connection name for invitation account guidance; for Compose, set `Iam__Auth0InvitationConnection` in the host environment |
| `Iam:ManagedVerificationEnabled` | Enables application-managed verification endpoints; defaults to `false` |
| `Iam:VerificationSpaOrigin` | Exact HTTPS SPA origin for managed links and ticket returns |
| `Iam:VerificationAuth0ClientId`, `Iam:VerificationAuth0ClientSecret` | Server-only ticket-client credentials; grant `create:user_tickets` |
| `Iam:VerificationSendGridApiKey`, `Iam:VerificationSenderEmail`, `Iam:VerificationTemplateId` | Managed verification sending key, verified sender, and active SendGrid dynamic template ID |
| `Iam:TenantMfaRequired` | Enforces MFA for protected actions; defaults to `true`, but is `false` in local Development |
| `Iam:TenantMfaClaimNamespace`, `Iam:TenantMfaAllowedClients` | Action namespace and allowed end-user Client IDs |
| `Iam:InvitationsEnabled` | Enables invitation routes and services |
| `Iam:SharedRateLimitingEnabled` | Enables the optional SQL-backed multi-replica limiter; defaults to `false` |
| `Iam:SharedRateLimitHashKey` | Base64-encoded 32-byte secret shared by replicas when shared limiting is enabled |
| `Iam:SharedGlobalPermitLimit` | Shared per-policy requests per minute, default 1000; range 1-10000 |
| `Iam:KeyVaultUri`, `Iam:KeyVaultInvitationKeySecretName` | Encryption key location for invitations and managed verification |
| `Iam:KeyVaultManagedIdentityClientId` | Optional user-assigned Key Vault identity; omitted means system-assigned |
| `Iam:KeyVaultUseAzureCliCredential` | Explicitly use Azure CLI for the encryption key in Development only; defaults to `false` |
| `Health:ManagementPort` | Required outside Development when IAM is enabled; configure its listener and network isolation separately |
| `Worker:InvitationDeliveryEnabled` | Enables the invitation delivery processor |
| `Worker:KeyVaultUri`, `Worker:InvitationKeySecretName` | Same invitation key location as the API |
| `Worker:KeyVaultManagedIdentityClientId` | Optional worker-specific user-assigned Key Vault identity |
| `Worker:KeyVaultUseAzureCliCredential` | Explicitly use Azure CLI for the invitation key in Development only; defaults to `false` |
| `Worker:AcceptanceUri` | Trusted HTTPS frontend acceptance URL |
| `Worker:SendGridApiKey`, `Worker:SendGridSenderEmail` | Restricted sending credentials and verified sender |
| `Worker:SendGridTemplateId` | Active SendGrid dynamic invitation template ID |
| `Worker:InvitationMaxAttempts` | Delivery retry limit, default 5; range 1-100 |
| `Worker:MaintenanceEnabled` | Expire pending invitations and clean expired idempotency records; does not delete audit |
| `Worker:MonitoringEnabled` | Monitor queue health, audit storage, and append-only trigger metadata |
| `Worker:MonitoringIntervalSeconds` | Default 60; range 5-3600 |
| `Worker:OldestDueWarningSeconds` | Default 300; range 1-604800; failed deliveries also warn |

For the shared local/development Auth0 tenant, use the local connection, SPA,
audience and Management API client as described in the [Auth0 guide](auth0.md#shared-local-and-development-tenant).
Restart both the API and Vite after changing their settings. Local invitation
delivery additionally needs a local worker, the local SQL database, a suitable
HTTPS acceptance URL, and its own configured access to the invitation key and
SendGrid. Separating Auth0 connections alone does not require a different
SendGrid template. Managed verification uses a separate active verification
template and API-side configuration; see the [managed verification setup](auth0.md#optional-managed-verification-handoff).

The API and worker in each deployment must point to the same provisioned SQL
database using their respective restricted identities. If
Terraform manages these hosts, ensure its versioned database connection secrets
also target that database before applying; otherwise an apply can replace an
out-of-band correction.

Use double underscores in environment variables, for example `Iam__Enabled=true`, `ConnectionStrings__Identity`, and `Iam__TenantMfaAllowedClients__0`. Do not store passwords, provider secrets, or invitation keys in committed JSON, Compose files, scripts, telemetry, or container images.

### Browser CORS and trusted proxies

- `Iam:CorsOrigins` accepts at most 32 **exact HTTPS origins**, without paths, trailing slashes, wildcards, credentials, query, or fragment. Example: `["https://console.example.com"]`. It applies only to `/v1`, allows GET/POST/PATCH/DELETE and documented headers, exposes ETag/Location/Retry-After/X-Correlation-Id, and does not enable credentialed cookies. CORS is not authorization.
- `Iam:TrustedProxyNetworks` accepts only the controlled edge's CIDRs; `/0` is prohibited. Forwarded headers are ignored by default. Configure proxies to overwrite untrusted incoming headers and supply symmetric `X-Forwarded-For` and `X-Forwarded-Proto` chains; forwarded host headers are not trusted. Restrict direct access to the backend.
- `Iam:ForwardLimit` defaults to 1 and permits 1-5 hops. Do not broaden trust merely to make a test request work.
- The default onboarding and mutation rate limits are per API instance, partitioned by source and authenticated subject. `Iam:AnonymousPermitLimit` and `Iam:AuthenticatedPermitLimit` default to 10 and 20 requests/minute. Separate `Iam:MutationAnonymousPermitLimit` and `Iam:MutationAuthenticatedPermitLimit` have the same defaults. Routine portal reads use a separate budget, configured with `Iam:ReadAnonymousPermitLimit` (default 10) and `Iam:ReadAuthenticatedPermitLimit` (default 120). Each setting accepts 1-10000 requests/minute.
- An optional SQL-backed limiter adds shared budgets across replicas. It is disabled by default and requires the new migration and a shared secret. See [shared rate-limit operation and rollout](operations.md#shared-rate-limiting) before enabling it. An edge limiter remains necessary for traffic before authentication and for DDoS protection.

### Optional Auth0 log ingestion

Use a separate Auth0 Management API client with only `read:logs`, plus a distinct `ProviderLogRuntime` database identity. Configure:

```text
Worker:ProviderLogsEnabled = true
Worker:Auth0Issuer = https://your-tenant.us.auth0.com/
Worker:Auth0ManagementIssuer = https://your-tenant.us.auth0.com/
Worker:Auth0ClientId = <log-reader-client-id>
Worker:Auth0ClientSecret = <securely-supplied-secret>
Worker:Auth0InitialLogId = <known-starting-log-id>
ConnectionStrings:IdentityProviderLogs = <restricted-provider-log-connection>
```

`Identity` and `IdentityProviderLogs` must target the same SQL server/database with distinct explicit identities and verified TLS outside Development. On Azure, attach both identities to the single worker and select the provider identity in its SQL connection. Both credentials remain in one process; database role separation is not process isolation.

Polling starts **after** the initial log ID unless a checkpoint already exists. `Worker:ProviderLogPollSeconds` defaults to 15 (5-3600), `Worker:ProviderLogAgeWarningSeconds` to 300 (1-604800), and `Worker:ProviderLogCheckpointAgeWarningSeconds` to 600 (1-604800). Set checkpoint-age thresholds above the polling interval. `Worker:MonitorProviderCheckpoints=true` additionally requires `Worker:MonitoringEnabled=true`.

Pages, receipts, checkpoint changes, and applicable audit are atomic. URLs are restricted to the configured Auth0 HTTPS log endpoint with only one `from` and one numeric `take` parameter; filtered or malformed checkpoints fail closed. Event age is only a lag indicator, not proof of completeness. Checkpoint age cannot detect a stopped worker by itself. Monitor failed and missing successful polls, and reconcile outages within Auth0's finite retention. Receipts currently have no cleanup policy. Real-provider pagination and retention still require verification.

## Testing

Build first, then run the suites individually. Integration tests require a running Docker daemon and apply the migration to disposable SQL Server containers; they do not target your configured application database.

```powershell
dotnet build .\Identity.sln
dotnet test .\tests\Identity.UnitTests\Identity.UnitTests.csproj --no-build
dotnet test .\tests\Identity.IntegrationTests\Identity.IntegrationTests.csproj --no-build
node --test .\infra\auth0\step-up-evidence.test.js
```

The Action test command requires Node.js; CI uses Node 26. Additional checks use the built Debug worker and restored EF tooling:

```powershell
& .\infra\solution-rename.test.ps1
& .\infra\compose-scope.test.ps1
& .\infra\operational-monitor-worker.test.ps1
& .\infra\operational-cleanup-worker.test.ps1
& .\infra\single-worker.test.ps1
```

The worker checks create and clean up their own disposable containers and validate failure isolation, recovery, and restricted database identities. [CI](https://github.com/The-Dev-Desk/identity/blob/main/.github/workflows/ci.yml) also builds Release artifacts, validates Terraform, and builds/scans container images. Successful local checks are not evidence that GitHub CI, Azure SQL, real providers, or production image scans have passed.

To test the migration image against a disposable SQL Server, build it and run:

```powershell
docker build --file .\infra\Dockerfile.migrate --tag identity-ci:migrate .
& .\infra\migration-image.test.ps1 -Image identity-ci:migrate
```

The image contains an EF Core migration bundle rather than the SDK; it uses the same migration environment variables and validates them at startup. The test verifies migration application, repeat execution, and connection validation.

## Troubleshooting

| Symptom | Check |
|---|---|
| `/v1` routes return 404 | Enable `Iam:Enabled`; invitation routes additionally require `Iam:InvitationsEnabled`. Restart after configuration changes. |
| Photo edit is unavailable or upload returns 404 | Check `Images:Enabled`, `Images:UseAzurite`, the private container, and the migration for the API's actual database. Restart the API or Aspire debugging session after changing settings, then refresh the SPA. A mapped image route can also return 404 for an absent image or inaccessible account or organization. |
| Startup rejects configuration | Replace placeholders, supply required secrets/SQL connection, and check issuer trailing slash, MFA client array, and production management port. |
| 400 HTTPS required | Use the HTTPS development profile or a correctly configured trusted TLS edge; do not spoof forwarded headers. |
| 401 | Use an unexpired RS256 **access token** for the exact configured issuer/audience, not an ID token or Management API token. |
| 403 / MFA required | Check the allowed human client and, when MFA enforcement is enabled, trusted Action-issued evidence; sign in interactively with supported MFA. |
| Tenant operation returns 404 | Verify selected organization, active user/organization/membership, and resource scope; intentional non-disclosure may hide an inaccessible tenant. |
| SQL login or certificate failure | Check migrations, the host's own runtime identity/role, host-vs-container server name, TLS, and certificate trust. Never disable verification in production. |
| 412 / 428 | Read the current strong ETag and supply `If-Match`; do not blindly retry a stale mutation. |
| 429 | Respect `Retry-After` and review per-instance, shared, and edge quotas. |
| 503 from shared request protection | Check SQL connectivity, lock contention, and matching shared-limiter configuration across replicas. |
| 503 during onboarding/acceptance | Check Auth0 Management client permission/connectivity and verified email without logging provider response bodies. |
| 503 or retrying invitation delivery | Check vault identity, secret version/format, networking, verified SendGrid sender, restricted API key, and worker logs. Desktop `az login` works only when the Development-only Azure CLI option is explicitly enabled on the relevant host. |
| No invitation email | Ensure worker processing is enabled and its SQL connection is configured; investigate due work, retries, and failed deliveries. A SendGrid 202 is not delivery confirmation. |
| SQL integration tests cannot start | Ensure Docker's Linux-container daemon is running and the pinned SQL Server image can be pulled. |

Report issues with sanitized reproduction steps and configuration **key names**, never tokens, invitation links, credentials, private connection strings, or personal data.
