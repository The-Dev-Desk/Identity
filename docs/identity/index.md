# Identity Platform

Identity is an open-source identity and organization-management foundation for
your applications. It includes a .NET API and React account portal, and uses
Auth0 for hosted authentication.

!!! warning "Pre-release"

    Identity is not ready for real users or data. Review
    [production readiness](production-readiness.md) before planning a deployment.

## Find your starting point

<div class="grid cards portal-guides" markdown>

-   **[Run locally](https://the-dev-desk.github.io/platform/identity/local-development/)**

    Set up the application and its development dependencies.

-   **[Configure authentication](auth0.md)**

    Set up Auth0 and review identity workflow requirements.

-   **[Use the API](api.md)**

    Explore API requests, authentication, and response conventions.

-   **[Operate and deploy](https://the-dev-desk.github.io/platform/identity/operations/)**

    Review deployment, monitoring, recovery, and safeguards.

</div>

## More guides

- [Invitations](invitations.md): configure invitation delivery.
- [Production readiness](production-readiness.md): review release gates.
- [Contributing](contributing.md): work on the codebase.

Identity supports registration, email verification, organizations, invitations,
and memberships. Some workflows are optional or disabled by default. It is not
an identity provider or a replacement for Auth0.

The [repository](https://github.com/The-Dev-Desk/identity) also contains the
[architecture](https://github.com/The-Dev-Desk/identity/blob/main/ARCHITECTURE.md),
[frontend](https://github.com/The-Dev-Desk/identity/blob/main/web/README.md),
and [Terraform](https://the-dev-desk.github.io/platform/azure/terraform/)
guides.
