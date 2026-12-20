# SendGrid and invitations

## SendGrid and invitation delivery

### 1. Configure SendGrid

1. Create a SendGrid account and protect administrative access with MFA.
2. Under **Settings > Sender Authentication**, complete Domain Authentication for your sending domain. Single Sender Verification is suitable for initial testing only; complete its verification email before sending.
3. Create a **Restricted Access API key** with **Mail Send > Full Access** only. Store it as `Worker:SendGridApiKey` through a secure source. If restricted keys are unavailable on your account, a full-access key has broader account privileges; use it only after explicitly accepting that risk and protect and monitor it accordingly.
4. Set `Worker:SendGridSenderEmail` to the verified sender address. Review provider tracking, retention, and logging settings. The adapter disables click/open tracking per message.
5. In **Email API > Dynamic Templates**, create a template and an active version. Set its subject, for example `Your invitation`, and include the worker's `organization_name` and `invitation_url` variables in the HTML and plain-text versions. For example, in HTML:

   ```html
   <p>{{#if organization_name}}You have been invited to join {{organization_name}}.{{else}}You have been invited.{{/if}}</p>
   <p><a href="{{invitation_url}}">Accept your invitation</a></p>
   <p>If the button does not work, open {{invitation_url}}.</p>
   ```

   In the plain-text version:

   ```text
   {{#if organization_name}}You have been invited to join {{{organization_name}}}.{{else}}You have been invited.{{/if}}
   Accept your invitation: {{{invitation_url}}}
   ```

   The name is read from the organization shortly before the worker sends the
   email, not snapshotted when the invitation was created. Organization names are
   user-controlled: in HTML, use the escaped `{{organization_name}}`, never
   triple braces or an HTML attribute. Triple braces above are only for plain
   text, where HTML is not interpreted. Preview names containing `&` and `<`
   to check both versions, and use only fictitious links and names in previews.
   Do not enable link tracking or place invitation links in analytics. Copy the
   dynamic template ID (beginning with `d-`) to `Worker:SendGridTemplateId`.

   Deploy the updated worker before relying on `organization_name`. The
   conditional fallback also keeps messages readable while older workers are
   still running or during rollback. Template versions are activated separately
   from application deployments; review and test each version before activation.
   A SendGrid preview alone does not verify actual delivery.

A SendGrid HTTP `202` means accepted for processing, **not delivered**. The worker retries transient failures with bounded backoff. Crashes and timeouts can produce duplicate emails; invitation acceptance remains single-use. Revocation cannot recall an email already in flight.

Managed verification sends directly from the API, not this worker. It needs a
separate active verification template and API settings; see the
[managed verification setup](auth0.md#optional-managed-verification-handoff).
An operator may share a verified sender or template across environments where
appropriate, but should use distinct credentials and verify the configured
destination and access for each environment.

The invitation list defaults to pending, unexpired invitations. Its history view
shows accepted, revoked, and expired invitations without deleting them. The API
supports `view=pending` and `view=history`; omitting `view` continues to return
all statuses for existing clients. Expiry is evaluated when each page is read.
An authorized administrator can resend an unexpired pending invitation. Resend
rotates the link and extends its expiration to six days; previous links become
invalid immediately, although an email already in flight cannot be recalled.
Resends are idempotent and limited to one per invitation per minute. A queued
replacement does not guarantee delivery.

References: [sender verification](https://www.twilio.com/docs/sendgrid/ui/sending-email/sender-verification), [domain authentication](https://www.twilio.com/docs/sendgrid/ui/account-and-settings/how-to-set-up-domain-authentication), [dynamic templates](https://www.twilio.com/docs/sendgrid/ui/sending-email/how-to-send-an-email-with-dynamic-templates), and [API keys](https://www.twilio.com/docs/sendgrid/ui/account-and-settings/api-keys).

### 2. Provision the invitation encryption key

1. Create a dedicated Azure Key Vault **secret** containing base64-encoded cryptographically random data of **exactly 32 bytes**. It is an encryption key, not the SendGrid API key or an invitation token.
2. Give separate API and worker managed identities access only to this secret. The [Terraform configuration](https://github.com/The-Dev-Desk/identity/blob/main/infra/terraform/README.md) models secret-scoped grants; provision the value separately.
3. Configure the same vault and secret name in the API and worker. For user-assigned identities, set each host's `KeyVaultManagedIdentityClientId` to its own identity Client ID.
4. Keep old secret versions enabled and recoverable until every delivery secret encrypted with them has been removed and all managed verification handoffs have expired. Include key recovery in backup/restore planning.

For local development, the API and worker can explicitly use the signed-in
Azure CLI identity instead of managed identity. Set
`Iam:KeyVaultUseAzureCliCredential` and `Worker:KeyVaultUseAzureCliCredential`
to `true` on their respective hosts, and use the same dedicated development
secret in both. The signed-in identity needs secret-scoped Key Vault Secrets
User access, and vault networking must allow the developer's connection. The
option is rejected outside the `Development` environment and cannot be combined
with a managed identity client ID. It is off by default; there is no automatic
credential fallback. Use managed identity for deployed environments.

Local delivery also needs a restricted SendGrid Mail Send key, sender and
template, a running worker against the same local database, and a trusted
HTTPS acceptance URL served by the local frontend. Start a worker only after
checking the queue: it processes all eligible invitations, not just one test.
See [web setup](https://github.com/The-Dev-Desk/identity/blob/main/web/README.md#local-https-for-invitation-testing).

### 3. Configure the worker, then enable API invitations

The worker loads .NET appsettings from its working directory. Create a non-secret `src\Identity.Worker\appsettings.Development.json` for a managed-identity-enabled development host, or supply equivalent environment variables:

```json
{
  "Worker": {
    "InvitationDeliveryEnabled": true,
    "MaintenanceEnabled": true,
    "MonitoringEnabled": true,
    "KeyVaultUri": "https://your-vault.vault.azure.net/",
    "InvitationKeySecretName": "invitation-encryption-key",
    "AcceptanceUri": "https://console.example.com/invitations/accept",
    "SendGridSenderEmail": "invitations@example.com",
    "SendGridTemplateId": "d-f43daeeaef504760851f727007e0b5d0",
    "InvitationMaxAttempts": 5
  },
  "ConnectionStrings": {
    "Identity": ""
  }
}
```

The empty worker connection is intentional: supply the full restricted connection and SendGrid key separately, then start from the worker directory so the JSON file is discovered:

```powershell
$env:DOTNET_ENVIRONMENT = 'Development'
$env:ConnectionStrings__Identity = Read-Host -MaskInput 'Full restricted worker SQL connection string'
$env:Worker__SendGridApiKey = Read-Host -MaskInput 'SendGrid Mail Send API key'
Push-Location .\src\Identity.Worker
try { dotnet run } finally { Pop-Location }
```

Use the `WorkerRuntime` identity for that SQL connection, not the API or migration identity. For Azure hosting, use your platform's secure configuration/secret references and managed-identity SQL connection instead of development credentials.

For local Development, the worker also supports .NET user secrets. They are
stored unencrypted in the current user's profile and are not a production
secret store. For example, set the SendGrid key without putting it in the
repository or command history:

```powershell
$key = Read-Host -MaskInput 'SendGrid Mail Send API key'
@{ Worker = @{ SendGridApiKey = $key } } | ConvertTo-Json | dotnet user-secrets set --project .\src\Identity.Worker\Identity.Worker.csproj
$key = $null
```

After verifying the worker's configuration, add the following API settings and restart the API:

```json
{
  "Iam": {
    "InvitationsEnabled": true,
    "KeyVaultUri": "https://your-vault.vault.azure.net/",
    "KeyVaultInvitationKeySecretName": "invitation-encryption-key"
  }
}
```

These JSON snippets are merged examples, not replacements for the other required settings. Do not commit secrets or environment-specific private configuration. SQL and Key Vault identity selection are separate settings.

For a low-use development Container App, a worker with no ingress or scale rule
does not wake automatically from zero replicas. Start one replica when testing
delivery, then scale it back to zero. While running, the worker polls SQL every
five seconds and can keep a serverless database awake, consuming its free
allowance; pending invitations are not delivered while the worker is stopped.
Use a tested event-driven delivery setup before relying on unattended delivery.

For a manually operated development worker, activate its latest revision only
after deploying a template-capable image, configuring its template and sender,
and enabling delivery. Start it only when you are ready to process **all pending
invitations**, then deactivate it:

```powershell
$group = '<resource-group>'
$app = '<worker-container-app>'
$revision = az containerapp show -g $group -n $app --query properties.latestRevisionName -o tsv
az containerapp revision activate -g $group -n $app --revision $revision -o none
# After delivery testing:
az containerapp revision deactivate -g $group -n $app --revision $revision -o none
az containerapp revision list -g $group -n $app --query "[].{revision:name,active:properties.active,replicas:properties.replicas}" -o table
```

Confirm no worker revisions remain active. Updating the Container App can
reactivate revisions, so check and stop them again after configuration changes.
An active worker may send queued emails immediately.

### 4. Configure the acceptance frontend

`Worker:AcceptanceUri` must be a controlled HTTPS URL without credentials, query, or fragment. See [web setup](https://github.com/The-Dev-Desk/identity/blob/main/web/README.md) for the SPA's acceptance route. The email places the invitation token in the URL **fragment**, not a query string.

Your frontend must securely read the fragment, remove it from browser history, authenticate the invited user through Auth0, and send the token in the JSON body of `POST /v1/invitations/accept` with that user's access token. The provider-verified email must match the invitation; accepting an administrator invitation also requires MFA when enforcement is enabled. Do not put invitation links/tokens in logs, analytics, query strings, or referrers. Creation responses never return the secret.

The SPA may first POST the token to `/v1/invitations/prepare` to validate the
pending invitation and obtain its email and connection-scoped account guidance.
Previously accepted invitations return an `accepted` status without the email,
so the SPA explains that the invitation was accepted and lets the recipient
sign in and retry authenticated acceptance without switching accounts automatically.
This anonymous, rate-limited response is `no-store`; it does not accept the
invitation or replace the authenticated acceptance checks. See
[Auth0 invitation guidance](auth0.md#invitation-account-guidance) for its
configuration, privacy considerations, and unknown-account fallback.
