# Auth0 setup

## Auth0 setup

### 1. Register the API and end-user application

1. In the Auth0 Dashboard, create an **API** with a stable Identifier, such as `https://identity-api.example.com`, and **RS256** signing. The Identifier becomes `Iam:Audience`; it is not necessarily the API's listening URL. Keep an existing Identifier unchanged unless its consumers and provider configuration are migrated together.
2. Create a **Single Page Application** or the appropriate native/web application for your frontend. Configure its exact allowed callback URLs, logout URLs, and web origins. These belong to your frontend, not the Identity API.
3. Use an Auth0 client SDK and **Universal Login** with the authorization code flow and PKCE for public clients. Request an access token for the API Identifier. Use the **access token**, not an ID token, when calling Identity.
4. Require verified email before onboarding or invitation acceptance. The backend retrieves the trusted profile from Auth0; client-submitted email or verification flags are not accepted. Configure delivery as described under [managed verification](#optional-managed-verification-handoff).

### Registration boundary

The SPA offers signup without requiring an organization, as well as through
organization creation and invitation entry points. Universal Login or Auth0
APIs may create a provider identity independently of the application. The API
can create an application user without a membership after checking the trusted
provider profile, or create one during verified onboarding or invitation
acceptance. A provider identity alone does not grant application membership.
Do not equate hiding a signup button with enforcement.

Auth0 documents blocking [pre-registration Actions](https://auth0.com/docs/customize/actions/explore-triggers/pre-user-registration)
for database and passwordless connections. This trigger is not documented for
social or enterprise connections. A [post-login Action](https://auth0.com/docs/customize/actions/explore-triggers/post-login)
can deny access after authentication, but that is not a pre-creation control
and does not establish that no provider identity was created.

The pre-registration [event object](https://auth0.com/docs/actions/reference/pre-user-registration/pre-user-registration-event-object)
does not document a validated application invitation or organization-creation
intent. Browser-supplied state, login hints, and other parameters are not
proof of authorization. An Action could consult a server-side eligibility
service for supported connections, but that would need a secure, expiring,
workflow-bound proof and fail-closed handling; an email address alone is not
proof that the registrant holds an invitation. No such control is implemented
or tested here. Auth0 also supports privileged user creation through its
[Management API](https://auth0.com/docs/authenticate/connection-settings-best-practices);
protect those credentials independently.

Consequently, strict prevention of *all* out-of-workflow provider identities is
not established for this design on Auth0 Free. Restrict enabled connections and
management permissions appropriately, but do not disable self-service signup
without replacing and testing both new-owner and invitation registration.
Application organizations are independent of Auth0 Organizations; Auth0's
[pricing](https://auth0.com/pricing) lists five Auth0 Organizations on Free,
so do not create one for each application organization.

### Enterprise SSO is experimental

Do not enable customer-managed enterprise connections for the Identity SPA
for customer use until the isolation and lifecycle rollout is complete.
Organization-to-connection isolation, federated invitation handling and
hosted OIDC setup have been implemented, but not validated end to end with
the provider. An enterprise identity provider controls its own email and
verification claims; those claims alone do not prove that the identity
belongs to the organization that issued an invitation.

`Iam:EnterpriseSsoEnabled` enables the isolation guard and ticket recovery;
it can be enabled separately in a test-only environment with setup and
enterprise connections disabled. Before enabling any SSO connection, every
environment that trusts the same Auth0 tenant must enforce compatible
connection and client isolation; separate credentials alone do not isolate
environments. An SSO identity needs an invitation for initial registration
rather than uninvited organization onboarding. The invitation guard checks
the email domain against Auth0's current connection aliases, but its setup
and verification lifecycle has not yet been validated end to end.

An Auth0 self-service profile or setup-ticket client alone does not provide
that binding. Management API permissions are tenant-wide, including when
local and development use separate clients in the same Auth0 tenant. Never
expose client secrets to the SPA or put credentials or setup-ticket URLs in
logs or source control. Never link existing accounts solely because their
email addresses match.
Auth0's ticket TTL limits when the setup link can first be opened; an opened
assistant session can remain usable for five hours. A short ticket TTL does
not revoke an already opened session. Domain verification can take longer
than that session; resuming requires a new ticket for the existing connection.

#### Preparing an Entra test identity

You can use an existing Microsoft Entra tenant without moving your website or
email hosting. In the Entra admin center, add a domain you own and follow its
verification instructions. At your current DNS provider, add the TXT record
Entra supplies, wait for propagation, and verify the domain in Entra. This
does not require changing nameservers or existing MX records. Domain
verification alone does not configure SSO or change users' sign-in names.

An eventual test also needs an Entra app registration and a test user allowed
to sign in. Use the exact redirect URI shown by Auth0 when configuring the
OIDC connection. Keep the Entra client secret in Auth0's hosted assistant,
not in this application, its logs, or source control. Confirm the actual
claims received by Auth0 include a trustworthy email and `email_verified`;
do not assume Entra emits every claim the self-service profile requires.

#### SSO rollout prerequisites

The current implementation is experimental. Keep customer setup and enterprise
connections disabled outside a safely isolated controlled test until its
lifecycle and live isolation tests are complete. In particular:

- Shared connections require a compatible API in every environment using the
  Auth0 tenant. The shared-connection migration changes existing SSO tables;
  older API versions cannot run against the migrated schema. Plan a coordinated
  maintenance deployment and keep old replicas stopped after the migration.
  Rollback is blocked while a connection has multiple bindings or no binding.
- Apply and verify the SSO database migrations before deploying this API
  version, even with both SSO flags off. Organization and membership mutation
  paths use the ticket table to queue revocation. Follow the
  [controlled migration process](https://docs.thedevdesk.com/platform/identity/operations/#controlled-development-migrations)
  and do not advance the deployment baseline until the database is verified.
  The deployment workflow changes images, not application settings; verify
  the effective flags in every environment rather than assuming a deploy turns
  them off.
- The separate server-side setup clients need `create:sso_access_tickets` to
  issue links, `delete:sso_access_tickets` to request their revocation, and
  `read:connections` to discover connections and check their domains and
  enabled clients. These permissions apply to the entire Auth0 tenant, not just
  one application's connections. Connection reads can expose sensitive
  settings; restrict credential access and logging.
- `Iam:EnterpriseSsoEnabled` enables the isolation guard, and
  `Iam:EnterpriseSsoSetupEnabled` additionally exposes setup. The guard can
  be enabled on its own for test-only preparation; do not enable setup for
  customers until the rollout gates are met. Setup requires invitations, a
  configured database connection, a self-service profile, server-side
  management credentials, and an allowed SPA client. Never put management
  credentials in frontend configuration. In Terraform, the optional
  `enterprise_sso` object configures the guard and an existing versioned
  Key Vault credential; its optional `setup` object enables hosted setup.
  Terraform does not configure Auth0 or verify tenant isolation.
- Disabling SSO requests revocation of tracked setup tickets. If Auth0 rejects
  the request, application access remains disabled and the administrator must
  retry; an accepted request does not prove asynchronous revocation is complete.
  While isolation is enabled, API replicas retry acknowledged revocations every
  six hours until the ticket record is eligible for cleanup, and retry failed
  attempts after one minute. Repeated acknowledgements still do not prove
  completion. Recovery is not instantaneous and depends on a running API, its
  database, encryption keys, and Auth0. Organization archival, ownership transfers,
  membership removals, and role changes queue revocation even if access is
  subsequently restored. Auth0's endpoint requires `delete:sso_access_tickets`;
  the ticket ID is the sensitive `ticket` parameter in the returned URL. Resolve
  and live-test the complete lifecycle before use.
  Setup and activation also reject an in-flight request if the actor's
  membership or organization version changed while Auth0 was contacted.
  A disabled binding cannot currently be reactivated. Recovery removes encrypted
  ticket records in bounded batches after seven days, regardless of revocation
  acknowledgement. This relies on Auth0's documented maximum five-day ticket
  TTL and five-hour assistant session lifetime; re-evaluate the retention rule
  if those limits change. Ticket creation and cleanup use database UTC time.
  Preserve key versions needed to decrypt records that have not yet expired.
- Before requesting a ticket, the application records an issuance fence. While
  fenced, all organizations sharing that connection lose enterprise sign-in
  routing and API access until the fence is resolved. The fence is
  cleared atomically with encrypted ticket persistence or after a confirmed
  Auth0 rate-limit rejection, allowing a retry. A lost provider response,
  process interruption, or persistence failure can leave it in place and
  require operator intervention. Auth0 generates the ticket ID; the application
  cannot reconstruct or revoke a ticket whose response it never received.
  The database blocks deletion of an unresolved binding, including cascading
  organization deletion, as well as rollback of the fence migration.
  For investigation, read the shared connection's `IssuanceOperationId` from the database
  and search Auth0 tenant logs for its 32-digit, hyphen-free
  `X-Correlation-ID`. This is a local operation ID, not the Auth0 ticket ID or
  an idempotency key; finding a log entry does not recover the ticket.
  Auth0 documents this header in its
  [Management API reference](https://auth0.com/docs/api/management/v2).
  Do not clear an unresolved fence or enable the connection until Auth0 has
  confirmed how to dispose of the outstanding ticket and sessions. Older API
  versions do not enforce this fence and must not serve the shared tenant.
  Once saved, a ticket remains queued for recovery until the final
  authorization check and delivery transaction succeed. Undelivered tickets
  are queued before requesting revocation when encryption and persistence
  succeed; the corresponding fence is cleared atomically with queuing.
  Provider recovery and lifecycle verification remain rollout blockers.
- Deploy compatible isolation to **every** environment and API accepting
  tokens from the shared tenant before enabling an enterprise connection.
  Do not roll back to an unguarded version while a connection remains enabled.
  Application-side disabling alone does not disable the Auth0 connection or
  terminate provider sessions.
- Check the current Auth0 plan limits before testing. Application entity limits
  and enterprise-connection entitlements are separate; an application-limit
  warning alone does not establish whether an enterprise connection can be
  created or enabled. Local and hosted development share both tenant limits
  even when they use different machine-to-machine applications.

See Auth0's [self-service configuration guidance](https://auth0.com/docs/authenticate/enterprise-connections/self-service-enterprise-configuration/manage-self-service-enterprise-config)
and [ticket revocation API](https://auth0.com/docs/api/management/v2/self-service-profiles/post-revoke),
and check its [entity limit policy](https://auth0.com/docs/troubleshoot/customer-support/operational-policies/entity-limit-policy)
and your plan's separate entitlements.

#### Investigating an unresolved issuance

Keep the affected connection disabled and retain the issuance fence. Limit
investigation to authorized operators and do not include credentials, ticket
URLs, or user information in a support request.

1. Read the affected organization's `SsoConnectionId` from
   `dbo.OrganizationSsoConnections`, then read the corresponding
   `IssuanceOperationId` and connection name from `dbo.SsoConnections` using
   an authorized database identity.
   The operation ID is not a ticket ID.
2. Look for its hyphen-free operation ID in Auth0 Management API logs. If needed,
   ask Auth0 support whether the issuance occurred, whether the ticket can be
   identified and revoked, and how to verify that any assistant session and
   subsequent connection changes are no longer effective.
3. Inventory and, where necessary, contain the provider connection and its
   enabled clients. An application-side disable, a ticket's opening TTL, or a
   `202 Accepted` response alone does not establish that all sessions ended.
4. Do not clear the fence, delete the binding, roll back the migration, or
   enable SSO until the provider-side state has been conclusively resolved and
   the complete shared-tenant isolation rollout has been verified.

#### Sharing one connection

An administrator with organization-management permission in both organizations
can attach an unconfigured organization to an active connection. In the new
organization's SSO settings, enter the managing organization's ID (the ID in
its organization URL) and select **Use existing SSO**. The organizations keep
separate memberships, permissions, invitations, and sign-in links. Matching
email addresses do not link identities or grant membership.

Only the managing organization can issue provider setup tickets or change the
provider configuration. Disabling access for one organization does not disable
other bindings, but shared provider changes and issuance fences affect all of
them. To transfer management, an administrator with management permission in
both organizations enters the new managing organization's ID in the current
manager's SSO settings. The destination must already have an active binding.
Transfer is blocked while issuance is unresolved and until seven days have
passed since the current manager's last setup ticket; provider revocation
acknowledgements alone do not prove that earlier sessions have ended. This
waiting period relies on the ticket and session lifetime assumptions above.
Do not delete ticket records early or change management flags manually.

Archiving the managing organization is blocked while other active bindings
depend on it, including bindings belonging to archived organizations that may
be restored; transfer management first. Disabling the manager's SSO binding
does not disable other organizations, and management can still be transferred
using an authorized database-connection administrator. Reactivating a disabled
binding is not currently supported. Keep an authorized database administrator
available for recovery.

An enterprise SSO session cannot create an unbound organization: that would
leave its creator unable to access it through the connection guard. Use an
authorized database-connection account to create the organization, then attach
the shared connection with the required permissions. This restriction is based
on the active sign-in connection, not on whether an email address is corporate.

If you configure a hosted-login logo, use a publicly reachable HTTPS image.
Open the login and signup pages in a browser and confirm the logo loads; an
expired or missing image URL can leave both pages without branding.

The issuer is the exact HTTPS origin ending in `/`, for example `https://your-tenant.us.auth0.com/`. If using a custom domain, verify that token issuer, discovery, audience, and Management API access are consistent. Do not assume similar-looking issuers are interchangeable.

#### Optional custom domain

An Auth0 custom domain, such as `login.example.com`, changes the address of
Auth0's hosted login pages; it does not require deploying a separate login
server. Configure it under **Branding > Custom Domains** in Auth0, add the DNS
records Auth0 provides, and complete its verification. Auth0 can manage the
TLS certificate. Follow the [custom domain instructions](https://auth0.com/docs/customize/custom-domains)
for the selected certificate option.

Auth0 currently includes one custom domain on the Free plan, subject to credit
card verification; the domain name itself may have registration or DNS costs.
Plans and limits can change, so check [Auth0 pricing](https://auth0.com/pricing)
and your tenant's eligibility before making changes.

To use the custom domain, configure `VITE_AUTH0_DOMAIN` with the hostname and
the API's `Iam:Issuer` with the matching HTTPS issuer ending in `/`. Set
`Iam:Auth0ManagementIssuer` to the canonical Auth0 tenant HTTPS origin ending
in `/`, such as `https://your-tenant.us.auth0.com/`. The API uses that origin
for the Management API audience while making token and API requests through
the configured `Iam:Issuer` domain. Keep the
API Identifier (`Iam:Audience` and `VITE_AUTH0_AUDIENCE`) unchanged unless
separately migrating it. When provider log ingestion is enabled, set
`Worker:Auth0Issuer` to the custom issuer and
`Worker:Auth0ManagementIssuer` to the canonical tenant origin. If a management
issuer is omitted, the API or worker uses its configured issuer, preserving
the existing behavior for deployments without a custom domain.
Rebuild and deploy the hosted SPA when its Vite
configuration changes, and update and restart or redeploy affected server
hosts. Verify discovery, token issuer and audience, Management API access,
sign-in, onboarding and invitations in the target environment. See Auth0's
[custom domain API guidance](https://auth0.com/docs/customize/custom-domains/configure-features-to-use-custom-domains#apis).

The domain, SPA client ID and API Identifier are public configuration: Vite
embeds them in the browser bundle. Do not put Management API secrets or other
credentials in `VITE_` variables or source control.

#### Shared local and development tenant

When local and hosted development share a tenant, separate these resources:

| Resource | Local | Hosted development |
|---|---|---|
| SPA | Local SPA application | Hosted development SPA application |
| API / audience | Local API Identifier | Hosted development API Identifier |
| Database connection | Local database connection | Hosted development database connection |
| Profile-read client | Local machine-to-machine application | Hosted development machine-to-machine application |
| Verification-ticket client | Local machine-to-machine application | Hosted development machine-to-machine application |

Auth0 connection names cannot be renamed. Replacing a connection creates new
Auth0 subjects: existing SQL identities and organization memberships do not
transfer, and an existing normalized email can block onboarding. Before any
future connection replacement, plan SQL identity reconciliation or an
authorized reset of the affected data.

Each SPA is authorized only for its own API and connection. Keep its API's
audience and allowed human client list aligned, and restart local hosts after
changing configuration. The two connections separate accounts, not the tenant:
Management API permissions such as `read:users` apply tenant-wide. Separate
credentials limit credential sharing but do not enforce a connection-level
security boundary. Use separate Auth0 tenants where strong isolation is needed.
Auth0 tenant settings and email configuration remain shared.
Auth0 API Identifiers cannot be renamed; use display names to label existing
APIs without changing their identifiers.

For enterprise SSO, inventory every API and deployed version that accepts the
shared issuer before creating an enabled connection. An API that does not
enforce the enterprise guard is not isolated merely because another API does.
Use distinct audiences and allowed browser clients, upgrade or retire all
unguarded consumers, and test that each environment rejects another
environment's token and connection. If tenant-wide Management API access must
also be isolated, move the environments to separate Auth0 tenants; client
credentials and audience restrictions do not isolate tenant administration.
See Auth0's [multiple-environment guidance](https://auth0.com/docs/get-started/auth0-overview/create-tenants/set-up-multiple-environments).

**Existing identities require a migration plan.** This application keys local
external identities by the exact issuer and subject, and also uses the issuer
for idempotency and provider-log state. Switching the login domain changes the
token issuer; changing configuration alone can prevent existing users from
being recognized. The application does not provide an automatic issuer
migration. Plan and test identity, operational-state, rollback and
reconciliation handling before switching an existing environment; do not
assume the old and new issuer are interchangeable. Users may need to sign in
again.

#### Password confirmation

Auth0's standard Universal Login signup does not include a confirm-password
field. Auth0 describes adding one with a [Universal Login partial](https://support.auth0.com/center/s/article/Confirm-re-type-password-field-on-sign-up)
or Advanced Customizations. Partials require a custom domain and page template;
signup customization is plan-dependent, so check current Auth0 pricing and
tenant eligibility. A custom domain alone does not enable the feature. If
implemented, compare passwords in the browser without submitting or storing
the confirmation value, and test the hosted signup flow.

### 2. Create a server-side Management API client

Create a separate **Machine to Machine application**, authorize it for the **Auth0 Management API**, and grant only `read:users` for profile lookup. Store its Client ID in `Iam:Auth0ClientId` and its Client Secret in a secure configuration source. These are **not** your frontend application's credentials, and its secret must never be shipped to a browser.

A machine-to-machine token is used internally for profile lookup; it is not a substitute for the human bearer token required by administrative workflows.

#### Display-name settings

The application database stores the display name, initially the account's email.
Users can change it in My profile. It is not synchronized to Auth0 and does not
require an Auth0 user-write permission or signup-page customization.

#### Invitation account guidance

Set `Iam:Auth0InvitationConnection` to the exact name of the Auth0 **database
connection** used by the SPA in that environment. Keep local and hosted values
separate. With `read:users`, the API validates the invitation secret and then
looks up the email in that connection. Omit the setting to disable account
lookup; provider failures, ambiguous results and disabled lookup return an
unknown status rather than claiming that an account is new. An invitation
holder can learn whether an account exists for the invited address. The
preparation endpoint is rate limited; monitor provider usage. The optional
[shared SQL limiter](https://docs.thedevdesk.com/platform/identity/operations/#shared-rate-limiting) can enforce budgets
across replicas, but does not replace protection at the deployment edge.
For a Windows-hosted local API, set it and then restart the API:

```powershell
dotnet user-secrets set 'Iam:Auth0InvitationConnection' '<local-connection-name>' --project .\src\Identity.Api\Identity.Api.csproj
```

For Compose,
provide `Iam__Auth0InvitationConnection` in the host environment. For Azure
Container Apps, configure `Iam__Auth0InvitationConnection` separately for the
hosted API; the proposed Terraform configuration accepts
`iam.auth0_invitation_connection`. Deploy the API version containing the
preparation endpoint before expecting account guidance to work.

The SPA passes the invited email as `login_hint` and a fixed
`ext-invitation` value of `existing` or `new`. The hint is visible in the
authorization URL and may be changed by the user; it is not an authorization
signal. Avoid recording authorization query strings. The API independently
verifies the authenticated provider email and invitation secret on acceptance.
If an invitation or verification request needs interactive sign-in again, the
SPA also supplies the email as a hint when it is available. If invitation
preparation fails, the invited email may not be available for that recovery.

Hosted contextual messages are deferred and are not deployed by this project.
If you choose to display messages around the hosted widget, add the following
conditional to the existing [Universal Login page template](https://auth0.com/docs/customize/login-pages/universal-login/customize-templates),
scoped to the intended SPA client IDs. Preserve the existing `auth0:head`,
`auth0:widget`, branding and unrelated customizations:

```liquid
{% if application.id == 'REPLACE_WITH_SPA_CLIENT_ID' %}
  {% if prompt.name == 'login' and transaction.params.ext-invitation == 'existing' %}
    <p>An account already exists for this email. Sign in to continue.</p>
  {% elsif prompt.name == 'signup' and transaction.params.ext-invitation == 'new' %}
    <p>Create an account to continue.</p>
  {% endif %}
{% endif %}
```

Page templates require an Auth0 custom domain and apply tenant-wide. Review
and back up the shared template before changing it, include each intended SPA
client explicitly, and test the login, signup, MFA and consent screens in each
environment. The application does not deploy this template automatically.

## Optional managed verification handoff

The managed flow is disabled by default and requires coordinated API, SPA,
Auth0, and SendGrid configuration. It sends a branded verification email from
the API, carries an encrypted, 24-hour handoff in the email URL fragment, and
checks Auth0's current profile before returning the account or invitation.
The invitation is revalidated and remains subject to authenticated acceptance.
The URL fragment, handoff credential, provider ticket, and invitation are
secrets: do not log them or enable email click tracking.

1. Use a dedicated SendGrid key restricted to Mail Send and a verified sender.
   If your SendGrid account cannot issue restricted keys, a full-access key
   grants broader account privileges; use it only after explicitly accepting
   that risk and protect and monitor it accordingly. Create an active dynamic
   template with `verification_url`
   in its HTML and plain-text versions. The sample
   [verification template](https://github.com/The-Dev-Desk/identity/blob/main/infra/sendgrid/verification-template.html) uses
   a placeholder logo: replace it with your own publicly accessible HTTPS logo
   and branding. Use `{{verification_url}}` in HTML and
   `{{{verification_url}}}` in plain text. The application disables click and
   open tracking on each message. Activate the version and test actual delivery.
2. Create a separate server-only Auth0 Management API client for ticket creation
   and grant it only `create:user_tickets`. This is a powerful permission: it
   also permits creating password-reset tickets, so protect and monitor its
   credentials. The existing profile client retains `read:users`; do not grant
   either management permission to the SPA.
   The tenant must support the ticket's fixed `result_url`; test a successful
   verification and reuse in each environment. Use separate ticket clients for
   local and hosted development even if they share an Auth0 tenant. This flow
   does not need `update:users` or an Auth0 email delivery provider.
3. Configure `Iam:ManagedVerificationEnabled=true`,
   `Iam:VerificationSpaOrigin` as that environment's HTTPS SPA origin,
   `Iam:VerificationSenderEmail`, `Iam:VerificationTemplateId`, and
   `Iam:VerificationAuth0ClientId`. Supply `Iam:VerificationAuth0ClientSecret`
   and `Iam:VerificationSendGridApiKey` through a secret store, not source control.
   Configure the existing `Iam:KeyVaultUri`,
   `Iam:KeyVaultInvitationKeySecretName`, and appropriate Key Vault identity
   even when invitations are disabled. Keep old key versions available for at
   least the handoff lifetime during rotation. For hosted secret references,
   give the API identity secret-scoped read access to each referenced credential
   and to the encryption key. Configure and verify the references on the host;
   merely creating secrets and granting access does not inject their values.
4. Build the matching SPA with `VITE_MANAGED_VERIFICATION_ENABLED=true` and
   configure its Auth0 callback, logout URL, and web origin. For local testing,
   use the documented HTTPS Vite setup; a localhost link only works on that
   machine. The API and SPA flags must agree.
5. To avoid duplicate signup messages, disable **Verify email on sign up** for
   the applicable database connection under **Authentication > Database >
   Attributes > Email > Configure** only after coordinating the replacement
   with all affected applications. Disabling automatic delivery is not a
   substitute for the API's verified-email checks. Test owner and invitation
   signup, delivery, resend, another browser tab, different signed-in accounts,
   expired sessions, and reused and expired links in each environment.

The managed SPA requests the first email automatically during signup or
invitation verification and offers resend only when the SPA flag and API
`managedVerification` capability are enabled. Managed delivery uses the ticket
client's `create:user_tickets` permission. If the capability is unavailable,
the SPA directs the user to contact support.

The managed endpoint uses a shared SQL quota: two requests per identity and 100
total per fixed ten-minute window across replicas sharing that database. This
allows an immediate resend after the initial request. Up to four per identity
and 200 total can occur close to a window boundary.
Reservations happen before provider calls, so failures consume budget. Database
failure blocks requests; the worker's existing cleanup removes expired quota
records. A full global budget blocks all identities until the next window.
When limited, the API reports the seconds to the next window in `Retry-After`;
the SPA displays a countdown and enables resend again when it ends. Other
limits or provider failures can still prevent a subsequent request.

The API submits directly to SendGrid; `202` is not proof of inbox delivery and
there is no durable automatic retry. A failed submission consumes the same
shared ten-minute quota described above. The user can retry after the quota
window. Account-switch notifications are limited to app windows in the same
browser profile and origin; previously issued access tokens are not revoked by
the notification.

Auth0's email provider is separate from application-managed SendGrid delivery.
Other Auth0 workflows, including password resets and email-based MFA, may
still need a properly configured provider; disabling it affects those flows.
Auth0's built-in provider is for testing and is subject to provider limitations.
Test account recovery and MFA independently before release.

For local .NET hosting, store the API's two verification credentials using
user secrets (which are unencrypted and development-only), and configure the
non-secret settings in your ignored local configuration. For example, from
the repository root:

```powershell
$secret = Read-Host -MaskInput 'Auth0 verification-ticket client secret'
@{ Iam = @{ VerificationAuth0ClientSecret = $secret } } | ConvertTo-Json | dotnet user-secrets set --project .\src\Identity.Api\Identity.Api.csproj
$secret = Read-Host -MaskInput 'SendGrid verification Mail Send API key'
@{ Iam = @{ VerificationSendGridApiKey = $secret } } | ConvertTo-Json | dotnet user-secrets set --project .\src\Identity.Api\Identity.Api.csproj
$secret = $null
dotnet user-secrets set 'Iam:ManagedVerificationEnabled' 'true' --project .\src\Identity.Api\Identity.Api.csproj
```

Set `VITE_MANAGED_VERIFICATION_ENABLED=true` in the ignored `web\.env.local`
and restart both hosts. Supply the other settings listed above, including the
correct HTTPS local SPA origin and Development-only Key Vault access described
in the [local guide](https://docs.thedevdesk.com/platform/identity/local-development/#configuration-reference).
Compose does not currently pass the managed-verification settings into the API
container; configure a suitable container override and secret injection before
using this flow there. For Terraform-managed Container Apps, set the optional
`managed_verification` object and provide the existing Key Vault secret names
and versions. The API receives access to those credentials and the encryption
key; the worker receives the encryption key only when invitation delivery is
enabled. If both features are enabled, they must use the same encryption key.
Terraform does not create the secrets or configure the matching SPA build,
Auth0, SendGrid, or their templates. Verify the complete flow in the target
environment. Production configuration requires worker maintenance to remove
expired quota records even without invitations; verify that the worker and API
connections target the same database and that maintenance is running and monitored.
Changing a pinned API credential reference triggers a new API revision; keep the
old credential valid until the new revision is healthy.

### 3. Configure the MFA policy

The local Development configuration sets `Iam:TenantMfaRequired` to `false` for test-only MVP development. This allows allowed end-user clients to perform administrative actions without MFA; a stolen password can therefore be sufficient to compromise an organization. Use test accounts and data only. **MFA remains a release gate for real users and data.** The API logs a warning in Development and refuses to start outside Development when IAM is enabled but MFA enforcement is disabled.

Outside that Development configuration, enforcement defaults to `true`. `Iam:TenantMfaClaimNamespace` and `Iam:TenantMfaAllowedClients` remain required in either mode: the latter restricts protected actions to allowed, non-delegated human clients. Disabling MFA does not disable bearer validation, verified-email checks, or tenant authorization. When enforcement is enabled, configure Auth0 as follows:

1. Configure Auth0's hosted MFA policy to require MFA for administrators and users exercising delegated administrative permissions. Verify supported OTP or WebAuthn enrollment and login behavior with your tenant's plan and settings.
2. Create a **Post Login Action** using [step-up-evidence.js](https://github.com/The-Dev-Desk/identity/blob/main/infra/auth0/step-up-evidence.js).
3. Add these Action secrets:

   | Action secret | Value |
   |---|---|
   | `STEP_UP_AUDIENCE` | The exact API Identifier used by `Iam:Audience` |
   | `STEP_UP_NAMESPACE` | A canonical HTTPS namespace ending in `/`, such as `https://claims.example.com/auth/` |
   | `STEP_UP_CLIENT_IDS` | Comma-separated end-user application Client IDs allowed to receive MFA evidence |
   | `STEP_UP_LOCAL_AUDIENCE` | Optional second API Identifier, for example `https://local-api.example.com/` |
   | `STEP_UP_LOCAL_CLIENT_IDS` | Required with `STEP_UP_LOCAL_AUDIENCE`; comma-separated clients for that audience |

4. Deploy the Action and attach it to the **Login flow**. Configure the same namespace and Client IDs in `Iam:TenantMfaClaimNamespace` and `Iam:TenantMfaAllowedClients`.
5. Sign in interactively with MFA and verify the access token contains the Action's namespaced `mfa_at` and `mfa_factor` claims. Do not copy tokens into public JWT inspection sites or logs.

The optional local settings must be provided together. The Action emits evidence
only for a matching audience/client pair; the original settings continue to
work without the local pair. Verify both environments after deploying changes.

The Action records provider-issued evidence; **it does not itself enable or enforce MFA**. When enforcement is enabled, administrative access, organization creation, and administrator invitation acceptance require supported evidence no older than 12 hours. Refresh-token exchanges do not receive these Action claims; reauthenticate interactively when needed. Missing, stale, future, duplicated, or unsupported evidence fails closed. Verify the actual tenant behavior before release.

MFA is configured by the deployment operator, not through an organization
settings switch. Users can enroll when the configured Auth0 experience prompts
them; a customer-managed organization MFA policy would require additional
design and implementation.

References: [Auth0 API registration](https://auth0.com/docs/get-started/apis), [authorization code with PKCE](https://auth0.com/docs/get-started/authentication-and-authorization-flow/authorization-code-flow-with-pkce/call-your-api-using-the-authorization-code-flow-with-pkce), [Management API access tokens](https://auth0.com/docs/secure/tokens/access-tokens/management-api-access-tokens), and [MFA](https://auth0.com/docs/secure/multi-factor-authentication).
