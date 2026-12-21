# Identity

A pre-release, multi-tenant SaaS identity API and React SPA. Auth0 provides
hosted authentication; the API owns organizations, memberships, permissions,
invitations, and audit records. A SQL-backed worker delivers invitations
through SendGrid; the optional managed verification flow also sends directly
through SendGrid.

> **Do not use with real users or data yet.** Production controls and the
> complete invitation flow must be verified in each deployment. IAM and
> invitation delivery are disabled by default; environment settings can
> differ. See [production readiness](docs/identity/production-readiness.md).

## Get started

1. Configure your own [Auth0 tenant](docs/identity/auth0.md).
2. Set up SQL and the API using the [local development guide](https://the-dev-desk.github.io/platform/identity/local-development/).
3. Configure and run the [React SPA](web/README.md).
4. Configure [managed verification](docs/identity/auth0.md#optional-managed-verification-handoff)
   and, for invitations, [SendGrid and Key Vault](docs/identity/invitations.md).
5. For Azure, review the [Terraform guide](https://the-dev-desk.github.io/platform/azure/terraform/). It is
   not yet verified for deployment or adoption.

For optional profile photos and organization logos, configure
[local image storage](https://the-dev-desk.github.io/platform/identity/local-development/#local-blob-storage-emulator)
and review the [image operations guidance](https://the-dev-desk.github.io/platform/identity/operations/#profile-and-organization-images).

## Documentation

Browse the [documentation site](https://docs.thedevdesk.com/) or use the guides below.

| Guide | Contents |
|---|---|
| [Architecture](ARCHITECTURE.md) | Boundaries, roles, invariants, and release gates |
| [Local development](https://the-dev-desk.github.io/platform/identity/local-development/) | Prerequisites, SQL, API configuration, tests, and troubleshooting |
| [Auth0](docs/identity/auth0.md) | API, application, managed verification, and MFA setup |
| [SendGrid and invitations](docs/identity/invitations.md) | Sender verification, encryption, and worker setup |
| [API usage](docs/identity/api.md) | Authentication, onboarding, organizations, invitations, and images |
| [Operations and deployment](https://the-dev-desk.github.io/platform/identity/operations/) | Azure, monitoring, recovery, and release checklist |
| [Development and production readiness](docs/identity/production-readiness.md) | Development limitations and production release tasks |
| [Terraform](https://the-dev-desk.github.io/platform/azure/terraform/) | Azure configuration, state, adoption, and costs |
| [Contributing](docs/identity/contributing.md) | Project structure and development conventions |
| [SPA plan](web/PLAN.md) | Earlier frontend MVP scope |
| [Portal plan](ORGANIZATION-PORTAL-PLAN.md) | Implemented account and organization portal work and remaining release checks |

## Security and costs

Use your own Auth0, SendGrid, Azure, and registry accounts. Never commit
credentials, private configuration, Terraform state, or plans. Frontend
Auth0 identifiers are embedded in the browser bundle and are **not secrets**;
authorization and provider configuration must protect your resources.
Replace the example branding using the [web branding guide](web/README.md#branding).

Azure resources, networking, registry storage, logs, backups, alerts, and
provider services may incur charges. Estimate costs and set budgets before
provisioning; budgets are not spending limits. The development pipeline builds,
scans, and publishes all four images, and can deploy the API, SPA, and idle
worker after successful checks on `main`. Database migrations require a separate
approved operation; see [deployment](https://the-dev-desk.github.io/platform/identity/operations/#deployment-automation).
Verify invitation delivery and acceptance separately in each environment.
