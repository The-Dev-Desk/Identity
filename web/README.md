# Identity web

The earlier MVP scope and stack are in [PLAN.md](PLAN.md); the
[account and organization portal plan](../ORGANIZATION-PORTAL-PLAN.md) records
the later implementation and remaining release checks. This is a pre-release
React SPA; it is not ready to protect real users or data. The API remains the
authority for authentication evidence, permissions, and tenant isolation.

## Branding

The SPA uses an indigo, slate, and sky-blue brand palette. The reusable
desk-shaped SVG marks are in [public/brand](public/brand): `mark.svg` is for
light backgrounds and `mark-dark.svg` is for dark backgrounds. This branding does not change Auth0's hosted
login or SendGrid emails.

To replace the branding:

1. Update the name, mark URL, and palette in [`src/brand.ts`](src/brand.ts).
2. Replace the SVG images in [public/brand](public/brand), or add your own
   images there and update the mark URL. Remove unused original marks if you
   do not want them included in your build.
3. Update the fallback title and favicon in [`index.html`](index.html). The
   running app sets these from `brand.ts`, but the fallback appears before
   JavaScript starts or if it fails.
4. Configure your own logo and colors in Auth0 Universal Login. Update the
   invitation and verification templates and their hosted images separately in SendGrid.
   Use assets you are authorized to distribute and accessible HTTPS URLs for
   provider-hosted pages and email.
5. Run the [checks](#checks) and verify the sign-in page, app header, browser
   title, favicon, and both email template previews.

## Local setup

Prerequisites: Node.js 26 and npm, the Identity API running at
`https://localhost:7225`, and the API's SQL and Auth0 configuration described
in the [local development guide](https://the-dev-desk.github.io/platform/identity/local-development/) and
[Auth0 guide](../docs/identity/auth0.md). IAM routes are disabled until the
API is configured.

1. In your own Auth0 tenant, create a **Single Page Application** for this
   frontend. Set Allowed Callback URLs, Allowed Logout
   URLs, and Allowed Web Origins to `https://localhost:5174`. Enable the
   appropriate database connection and Universal Login sign-up.
2. Copy `.env.example` to `.env.local` and fill in your Auth0 domain, local SPA client
   ID, and local Identity API Identifier (audience). For a shared development
   tenant, see the [environment mapping](../docs/identity/auth0.md#shared-local-and-development-tenant).
   These values are public client
   configuration, not secrets. Never put a client secret or Management API
   credential in any `VITE_` variable.
3. Configure the API's issuer and audience to match the tenant and API
   Identifier. Add the SPA client ID to the API's allowed MFA clients. For
   test-only local MVP development, MFA enforcement is disabled; verified email
   remains required. See the [Auth0 guide](../docs/identity/auth0.md#3-configure-the-mfa-policy) for the security risk and the
   MFA release gate. The SPA does not itself enforce or manufacture MFA evidence.
4. Trust the .NET development certificate and create a private directory
   outside the repository. Check its permissions and restrict access before
   exporting the unencrypted key:

   ```powershell
   dotnet dev-certs https --trust
   $certDir = Join-Path $env:LOCALAPPDATA 'Identity\https'
   New-Item -ItemType Directory -Force $certDir | Out-Null
   Get-Acl $certDir | Format-List
   ```

   Once access is restricted, export the certificate and key. Remove the files
   when no longer needed:

   ```powershell
   dotnet dev-certs https --export-path "$certDir\localhost.pem" --format PEM --no-password
   ```

5. From `web`, run `npm ci` once. In each terminal used to start the SPA, set
   the certificate paths and start Vite:

   ```powershell
   $certDir = Join-Path $env:LOCALAPPDATA 'Identity\https'
   $env:LOCAL_HTTPS_CERT_PATH = "$certDir\localhost.pem"
   $env:LOCAL_HTTPS_KEY_PATH = "$certDir\localhost.key"
   $env:NODE_USE_SYSTEM_CA = '1'
   npm run dev
   ```

   Open `https://localhost:5174`. `npm run preview` also requires the
   certificate paths and serves HTTPS on the same port.

Vite proxies `/v1` to the HTTPS API, so the browser uses the same local origin.
The shared platform AppHost can also start the web app and supplies its API
proxy endpoints; see the [AppHost guide](https://the-dev-desk.github.io/platform/apphost/).
The proxy verifies the API certificate; if Node does not use the Windows trust
store, set `NODE_USE_SYSTEM_CA=1` in the shell before starting Vite. Do not
disable certificate verification. If Node still rejects the local API
certificate, set `LOCAL_API_CA_PATH` to a PEM file containing the certificate
or CA trusted for both APIs (for the .NET development certificate exported
above, use `$certDir\localhost.pem`). This explicitly selects the trusted
certificates for the API proxies. The local HTTPS address is for loopback
development only. Deployments need HTTPS, an SPA fallback for deep links, and
a same-origin `/v1` reverse proxy; the Vite development proxy is not a
production server.

### Development Billing experiment

The Subscriptions page has an opt-in experiment for local Vite
development. Start the Billing API separately with its documented development
prerequisites, then set `VITE_BILLING_ENABLED=true` in the Vite process
environment and start the web app. Vite routes `/billing-api/v1` to the local
Billing HTTPS API, separately from Identity's `/v1` proxy. Trust the local
development certificate; do not disable upstream certificate verification.

The experiment lists organizations on which Identity reports the Owner role,
discovers an accessible payer, and allows explicit billing-account setup and
organization linking. It shows provider subscription statuses and invoice
amounts in the currency's smallest unit. Missing or inaccessible accounts
cannot be distinguished from an unavailable Billing route. Subscription and
invoice statuses do not prove payment or access.

The payment-method and cancellation actions create short-lived hosted portal
links only after confirmation. Each request creates a new session; failure
does not prove none was created. The links are sensitive; the UI discards them
when the dialog closes, although the browser or Stripe may retain them. For
now, the UI accepts only the
standard `billing.stripe.com` HTTPS host, not custom domains. Cancellation
concerns the entire subscription, including all billed organizations and
modules; opening a link does not establish that it was completed.

Initial test-mode Checkout supports one module for the selected organization.
The catalog does not show prices; review them in Stripe before paying. An
attempt's operation and purchase parameters are retained in tab-scoped session
storage so a retry in the same tab reuses them. Do not clear that storage or
start another purchase while the outcome is uncertain. A missing proposal or
session does not prove that no provider session exists. If the tab is closed,
storage is lost, an authorized owner can review a recorded proposal and
explicitly resume its existing operation when the Billing API supports the
resume endpoint. This does not start a new operation. If the proposal is
missing, inaccessible, conflicts with a saved attempt, or cannot be resumed,
contact an operator rather than starting a replacement. The tab stores the
recovery operation ID to prevent a new purchase if its outcome is uncertain
and the proposal later disappears; do not clear that storage to work around
the safeguard. Creating replacement
Checkout attempts is not implemented in the UI. Checkout links are
sensitive and are not intentionally saved in browser storage; opening a link
does not establish payment or access. The optional status check reads the
recorded session's current Stripe status, but a missing result does not prove
there is no provider session, and a reported status does not establish
reconciliation or access.

The experiment does not grant entitlements. Billing still requires recent MFA and independently checks
authorization; this flag does not enable or bypass MFA. Use only a dedicated
test environment.

For Azure development, build the web image with both
`--build-arg VITE_DEPLOYMENT_ENVIRONMENT=development` and
`--build-arg VITE_BILLING_ENABLED=true`. The public development image workflow
uses the `development-image-publish` variable `VITE_BILLING_ENABLED`, defaulting
to `false`; its deployment environment is fixed to `development`. These
arguments are public build-time configuration, not secrets or runtime toggles.
A preview of an explicitly enabled development build also includes the UI.
Default and production builds keep it disabled; setting the flag to `true`
without an explicit development build fails the build. The production release
workflow always builds with `VITE_DEPLOYMENT_ENVIRONMENT=production` and
`VITE_BILLING_ENABLED=false`; never promote a development web image to
production. The authenticated browser lifecycle remains unverified.

The web container also supports a separately opt-in Billing proxy for future
deployment testing. It is disabled by default and returns 404 for Billing paths.
After reviewing the deployment and network access, an operator can set
`BILLING_PROXY_ENABLED=true` and `BILLING_API_UPSTREAM` to an authorized Billing
DNS hostname, optionally followed by a port. Use deployment configuration,
not source control, for environment-specific values. The proxy rewrites only
`/billing-api/v1` and its descendants to `/v1`, keeps Identity's `/v1` route
separate, and verifies the Billing upstream's TLS certificate and hostname.
It uses the system CA bundle by default; `BILLING_API_UPSTREAM_CA_FILE` can
name an absolute path to a mounted CA bundle. Do not disable TLS verification.

The development image flag and runtime proxy must both be enabled for Azure
testing. Neither bypasses Billing authentication or recent-MFA authorization.
The proxy, routing, token audience, and authenticated lifecycle still require
validation in the actual deployment; do not enable Auth0 MFA as part of this
build configuration change.

### Session restoration

The SPA keeps Auth0 tokens in memory. After a page refresh, the Auth0 SDK
attempts to restore the session using a hidden iframe; it can return a signed-out
state if that attempt fails. Check that the exact SPA origin is in the Auth0
application's **Allowed Web Origins** and that the Auth0 session is still
active. Browser restrictions on third-party cookies can also prevent the iframe
from accessing that session, including when using localhost with an Auth0
domain. Consent or another required interaction can prevent silent sign-in.
In particular, Auth0 treats localhost callbacks as non-verifiable and can
require user confirmation on each authorization, resulting in
`consent_required` during a silent check even after an interactive sign-in.
Enabling **Allow Skipping User Consent** alone does not necessarily remove
that confirmation. See [Auth0's application impersonation guidance](https://auth0.com/docs/secure/security-guidance/measures-against-app-impersonation).

#### Optional local hostname

For silent restoration in local development, use a dedicated hostname under a
domain you control, such as `identity-dev.example.com` (replace this example
throughout). This requires local DNS, a trusted certificate for that hostname,
and changes to your own Auth0 application; it does not change the default
localhost setup.

1. Make the hostname resolve to `127.0.0.1` on your development machine, for
   example with a specific entry in the Windows hosts file. Editing that file
   requires administrator access and affects all users of the machine. Check
   for an existing entry before changing it; do not override a hostname used by
   another service.
2. Obtain a development certificate and private key for the hostname and store
   them in a private directory outside the repository. For example, with
   [mkcert](https://github.com/FiloSottile/mkcert) installed, run the following
   in that directory:

   ```powershell
   mkcert -install
   mkcert -cert-file identity-dev.pem -key-file identity-dev-key.pem identity-dev.example.com
   ```

   `mkcert -install` adds a local certificate authority to your trust stores.
   Protect its CA private key: anyone with that key can impersonate sites
   trusted by your browser. Review mkcert's security guidance and remove the
   authority when it is no longer needed. Do not use these development keys in
   deployed environments.
3. In the **local** Auth0 SPA application's settings, add
   `https://identity-dev.example.com:5174` to **Allowed Callback URLs**,
   **Allowed Logout URLs**, and **Allowed Web Origins**. Use a first-party
   application and, where appropriate, enable **Allow Skipping User Consent**
   for the API. Do not disable Auth0's non-verifiable-callback confirmation for
   production.
4. In the terminal used to start Vite, point the existing certificate variables
   to the new files and bind the server to loopback:

   ```powershell
   $env:LOCAL_HTTPS_CERT_PATH = 'C:\path\to\private\identity-dev.pem'
   $env:LOCAL_HTTPS_KEY_PATH = 'C:\path\to\private\identity-dev-key.pem'
   $env:LOCAL_HTTPS_HOST = 'identity-dev.example.com'
   Remove-Item Env:\NODE_USE_SYSTEM_CA -ErrorAction SilentlyContinue
   $env:NODE_EXTRA_CA_CERTS = "$env:LOCALAPPDATA\Identity\https\localhost.pem"
   npm run dev -- --host 127.0.0.1
   ```

   The extra CA file is the public .NET development certificate exported in
   the local setup above; it lets Node verify the HTTPS API when system trust
   alone is insufficient. Update the path if you exported it elsewhere.
   The exact hostname also allows Vite's hot-reload WebSocket; do not use a
   wildcard or a hostname you do not control. Open
   `https://identity-dev.example.com:5174`, sign in, and test refresh on an
   organization page. Also test sign-out, account switching, and invitations;
   local invitation and verification links must use the intended app origin.
   Browser third-party-cookie restrictions can still block restoration if the
   app and Auth0 domains are not same-site. A custom hostname alone does not
   guarantee silent authentication.

The SDK suppresses errors from this startup check. When troubleshooting, use
the browser's developer tools and Auth0 logs to identify the error code without
sharing authorization codes, tokens, cookies, or full request URLs. See
[Auth0 silent authentication](https://auth0.com/docs/authenticate/login/configure-silent-authentication).
Refresh-token rotation with persistent browser storage is an alternative, but
requires Auth0 configuration and changes the exposure of tokens to injected
scripts; it is not enabled by this SPA.

New users must verify their Auth0 email before registering a local account,
creating their first organization, or accepting an invitation. An explicitly
unverified new user sees **Verify your email**, with an option to sign up with a
different address. Resend is offered only when managed verification is enabled
in the SPA and API; otherwise check spam or contact support for help. Signing up
with a different address signs out first; it does not delete the original
account. The logout redirect uses the configured SPA
origin with a `signup=restart` query parameter to resume signup. For owner
onboarding, a successful verification link returns to the app without requiring
the original tab. If no session is available, the user signs in before
continuing. The API checks the provider's current verified
email when registration, onboarding, or invitation acceptance is submitted; neither the
redirect nor the SPA's email claim grants access.

Sign-in and onboarding transitions use a branded, header-free loading screen
with a message appropriate to the current step. Email verification itself
remains an instruction screen while the user checks their inbox.

With [managed verification](../docs/identity/auth0.md#optional-managed-verification-handoff)
enabled in both SPA and API, signup and invitation verification request the
first email automatically and offer resend through SendGrid. A request accepted
by the provider does not confirm delivery. Requests are limited per identity
and by a shared SQL budget across API replicas. The SPA checks the authenticated
API capability before sending; if the capability cannot be checked, retry or
contact support. A localhost link works only on the computer running the
local SPA. A failed or ambiguous result offers a path back to the app rather
than claiming success.

In the default Auth0-managed flow, invitations are kept in the original tab's session storage. If verification
opens in that tab, the app resumes the invitation. If it opens
in another tab, return to the invitation tab and select **I’ve verified my
email**, or reopen the invitation email. The verification redirect cannot
reliably identify an invitation in another tab or device; it does not exchange
cross-tab notifications or invitation secrets. **Sign in with another account**
on the invitation page preserves the invitation while switching accounts.
After a successful acceptance, the app opens the invited organization.
The optional managed verification flow
can carry the invitation securely to the verification window, prefill sign-in,
and switch an unrelated signed-in account. It requires coordinated API, SPA,
Auth0, and SendGrid setup and is disabled by default.
For a valid invitation, the API can check the configured Auth0 database
connection and direct a recipient to sign-in or signup with the email prefilled.
If account detection is disabled, unavailable, or inconclusive, the SPA offers
both choices. The email in `login_hint` is visible in the Auth0 authorization
request and must not be logged by intermediaries. Hosted contextual messages are deferred; an optional Universal Login
customization is described in the [Auth0 guide](../docs/identity/auth0.md).

When a validated invitation names a different account from the signed-in user,
the SPA offers an account switch. If selected, it starts Auth0 logout, retains
the invitation in that tab, and signals
other app tabs on the same origin, browser profile and browsing mode. Those tabs
end their local UI session and require interactive sign-in. This signal contains
no invitation secret or email; suspended tabs notice it when they resume.
Auth0 logout can affect other applications sharing its SSO session and does not
instantly revoke already-issued access tokens. If browser storage is unavailable,
the SPA reports the limitation. When preparation fails, an unauthenticated user
gets a choice; an authenticated user must retry preparation before acceptance.

## Invitations

Invitation creation requires `Iam:InvitationsEnabled` and the configured
worker, SendGrid and Key Vault described in the [invitations guide](../docs/identity/invitations.md).
The invitation and member-role forms offer only non-Owner roles whose permissions
the current user can delegate; the API rechecks authorization when submitting.
Point `Worker:AcceptanceUri` to the HTTPS SPA's `/invitations/accept` route;
the SPA must use the same API and database where the invitation was created.
The SPA removes the secret from the
URL immediately, retains it in tab-scoped session storage across Auth0
redirects, and clears it after acceptance or sign-out. No analytics or
third-party scripts should be added to the acceptance page.
The invited user must sign in or register with the address that received the
invitation. After verification, the user confirms acceptance; the API checks
the invitation secret and current verified provider email before granting
membership. If acceptance fails, the invitation is retained for recovery.

The marketing site can link to `/create-organization` on the SPA origin. The
route continues through Universal Login and uses the existing onboarding or
organization-creation API according to whether the account is registered.
The Organizations page offers a creation action to registered
users, including members and users with no active organization. The marketing
site is a public entry point, not an authorization boundary. A role in an
existing organization does not control creation of an independent organization.

The invitation form uses the authenticated `/v1/capabilities` response to
check whether invitation routes are enabled. Deploy or restart the updated API
before the updated SPA; an older API cannot answer that check, so the SPA
shows an availability error instead of offering a form that may not work.
This capability reports route configuration, not guaranteed email delivery.

## Organization administration

After registration, users see a searchable, paged Organizations list, including
when they belong to only one organization. Users with no active organizations
can create one or use an invitation; archived-owner recovery remains available.
The Create organization action is beside the page heading and is emphasized
when the active organization list is empty.
Invitations and authorized deep links take precedence. Organization cards show
the name, optional description, and role. Role badges use the same style on
organization pages and in the members table. Account navigation provides
Organizations and a **Subscriptions** placeholder; it does not yet display real
subscription data by default. The opt-in local read-only experiment is described
above. Inside an organization, **Home**
is separate from organization administration. The left navigation offers
**General**, **Members**, and **Activity** according to the member's
permissions. Members and Invitations are grouped as tabs under Members. The header breadcrumb links the logo to the organization list and
provides a searchable organization switcher. Selecting an organization opens
its Home page. Invitations are created from Members.
The Home page shows the active member count for every role. The organization-wide
member directory is available to Owners and Admins, not Members.
The avatar menu shows the signed-in identity and provides **My profile** and
sign-out. Without a photo, user avatars use the first and last name initials,
or the email's first character when no display name is available. Organization
avatars use up to two initials after removing leading articles and legal
suffixes where possible; their colors remain stable for the same identity.
Selected left-navigation items have a visible bar in both expanded and
collapsed layouts. Account deletion, when enabled, is available in **My profile**.
The former `/account` link returns to Organizations. Display-name
editing is available when enabled by the API. The application database stores
the name, initially set to the account email; it is not synchronized to Auth0.
My profile also provides light and dark appearance, saved in the current
browser rather than synchronized across devices. When image storage is enabled,
My profile uploads or removes the account photo, and organization
administrators can manage the logo under General. The logo replaces the suite
mark inside that organization; the suite mark remains on account pages and is
the fallback when no organization logo is available. Horizontal logos with
minimal surrounding padding make the best use of the header; the displayed
logo scales to fit the available space. As a starting point, consider an image
at least 512 pixels wide, consistent with [Shopify's brand asset guidance](https://help.shopify.com/en/manual/promoting-marketing/managing-brand-assets#brand-logos);
smaller images are also accepted.
Images are fetched privately through the API. Uploads accept JPG, PNG and
WebP up to 5,000,000 bytes; the server validates and normalizes them. To bound
decoding, the server also limits each side to 8,192 pixels and the total to
16 million pixels for photos or 8 million pixels for logos. Images exceeding
those safety limits must be resized before uploading. For local setup and restart instructions, see
[local blob storage](https://the-dev-desk.github.io/platform/identity/local-development/#local-blob-storage-emulator).
See also [image storage operations](https://the-dev-desk.github.io/platform/identity/operations/#profile-and-organization-images).

Both appearances use the same typography scale: 16px body text and at least
14px for navigation, field labels, and supporting controls at the browser's
default font size.

Descriptions are optional, accept up to 1,000 UTF-16 code units, and can be
added during creation or edited in General. Creation recovery retains the
original description. Apply the organization-description database migration
using the deployment's migration process and deploy the updated API before the
SPA; the migration refuses rollback while descriptions exist.
The SPA reports when an older API does not support descriptions.

The organization page shows actions according to the current role's permissions.
On the **Members** page, authorized users can edit roles or remove eligible
members from their table rows. The **Invitations** tab contains pending invitations,
history, and available resend and revoke actions. **General** contains name and description editing,
ownership transfer, and a separately identified archival action; **Activity** contains audit records. Ownership
transfer opens a dialog to select a member, provide a reason, and confirm.
Invitations can be filtered by email and history status; activity can be filtered
by event type and an inclusive range of local calendar dates. Both lists are
filtered by the API before pagination, and changing a filter returns to the
first page. Deploy or restart the updated API before using these filters: older
API versions may ignore them.
Search fields show a loading indicator in place of the search icon while results
are being updated. Organization, member, invitation, and ownership-candidate
searches update after typing pauses; each new search starts on the first page. Ownership candidates are selected from
the search suggestions. Recent search and membership results are cached in memory
for 15 seconds and invalidated after changes; the API still checks eligibility.
When the API supplies `Retry-After` with a rate-limit response, the client displays
the wait and avoids early requests sharing the affected API policy. Invitation-specific
resend cooldowns remain separate. Search retries are
explicit; mutations are never replayed automatically. Limits remain enforced by
the API, and missing retry timing is reported without assuming a wait duration.
Member details stack on narrow screens, and activity entries show a readable
event name alongside the original event code and identifiers.
Only the current Owner can transfer
ownership, archive an organization, or restore it from the organization list.
Archiving disables member access but retains the organization and its data.
Automatic deletion is disabled by default; when the guarded local-development
worker is active, organizations with a recorded archive date become eligible
for permanent deletion after 30 days. Older archives without a recorded archive
date are retained. The SPA checks the API capability before describing its status.

Account deletion is offered only when the API reports that its guarded
local-development workflow is available. The confirmation explains that the
user must transfer ownership first. An accepted request blocks access and
can continue processing after sign-out; it does not guarantee provider-wide
session revocation. The API remains authoritative for permissions and
concurrency checks.

The API prevents removing the organization Owner. Removing a membership,
including a user's last one, does not delete the user's account or their
memberships in other organizations. If a change is
rejected because its version is stale, refresh and review it before retrying.

### Local HTTPS for invitation testing

Use the [local HTTPS setup](#local-setup) and configure
`https://localhost:5174/invitations/accept` as the local worker's acceptance
URI. This loopback URL only works in a browser on the same computer and must
not be used for invitations to other devices.

For hosted development, [Dockerfile](Dockerfile) builds the SPA with the three
public `VITE_AUTH0_*` build arguments and serves it on port 8080. Rebuild the
image when these values change. Set the optional
`VITE_MANAGED_VERIFICATION_ENABLED=true` build argument only when the API's
managed verification flow is also configured and enabled. Set `API_UPSTREAM` to the
internal API's hostname, with a port if needed and no scheme; the server proxies
`/v1/` over HTTPS with certificate and hostname validation. It trusts the system
CA bundle by default. The protected development deployment can optionally set
the `WEB_API_UPSTREAM` environment secret to update this value; leaving it unset
preserves the existing value. It verifies the requested configuration and
revision health but does not verify end-to-end connectivity. Only change it after
reviewing network access, DNS, and the upstream certificate. For a private
development CA, mount its public certificate
and set `API_UPSTREAM_CA_FILE` to that file; never disable verification or mount
the API's private key in the web container. Coordinate certificate rotation so
the trusted bundle includes both old and new certificates during the change.
Place the web app behind an HTTPS-terminating
ingress and configure Auth0 for the resulting SPA origin. The container does
not expose an API or provide HTTPS by itself. Use test data only.
By default the proxy overwrites `X-Forwarded-For` with its immediate client's
address. When the API is behind Azure Container Apps HTTP ingress, set
`API_FORWARDED_FOR_HEADER` to the two-character value `""` (as Terraform
does). Nginx then omits the header, allowing Container Apps to add its own
single forwarded address. Otherwise Container Apps appends another address,
which is incompatible with the API's symmetric forwarded-header requirement.
The API consequently sees the web app's address, not the browser's, for
source-based rate limiting. This does not establish a trusted proxy boundary:
verify the immediate proxy and restrict environment routing before enabling IAM.
When the API terminates TLS itself behind internal TCP ingress, it can leave
forwarded-header processing disabled instead. In that case the API uses the
connection's source address, not the browser address, for rate limiting.
Each deployment must supply its own Auth0 values. GitHub Actions can provide
these public values as environment variables at build time; they are embedded
in the browser bundle and are not secrets. Keep server credentials in a secret
manager, not in frontend build arguments or source control. CI tests with
example values; the development release uses separately configured public
environment variables. See [deployment automation](https://the-dev-desk.github.io/platform/identity/operations/#deployment-automation).

Organization setup uses a server-persisted attempt associated with the signed-in
provider identity. For 30 days, an unfinished setup or a completed result is
recoverable on another tab or device. Starting another organization closes a
completed attempt; a matching name displays the existing organization and
requires explicit confirmation. A concurrent setup found during submission is
shown before another attempt can be submitted.
An unfinished setup must be resumed or discarded first. The
server fences late requests after closure; it does not deduplicate separate
direct API requests that bypass the attempt protocol. After 30 days, check active
and archived organizations before starting again. Do not assume a network
error means creation failed. Deploy the updated API before the SPA.

## Checks

Run `npm run test`, `npm run lint`, and `npm run build`. The build requires the
three public Auth0 values from `.env.local` or the build environment. These
checks do not verify the live Auth0 configuration, MFA, email delivery, or the
end-to-end API workflow.
