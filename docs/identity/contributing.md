# Contributing

## Contributing

### Documentation site

With Python 3.11 installed, create a virtual environment and build or preview
the site from the repository root:

```powershell
python -m venv .venv
.\.venv\Scripts\python -m pip install -r requirements-docs.txt
.\.venv\Scripts\zensical build --clean --strict
.\.venv\Scripts\zensical serve
```

Pull requests build the site; pushes to `main` deploy it through GitHub Pages.
For a fork, update `site_url` and `repo_url` in `zensical.toml` and repository
links in the guides, then configure Pages to use GitHub Actions. Configure a
custom domain in Pages and DNS if desired; a CNAME file is not needed for an
Actions deployment. Deployment uses the `github-pages` environment, whose
protection rules must allow the workflow. Do not commit generated `site/` files.

The root `docs/index.md` is the open-source portal homepage; Identity guides
live in `docs/identity/`. To add a released project later, add its directory,
navigation entry in `zensical.toml`, and a homepage card. The same Pages workflow
publishes the whole portal. When moving a published page, add a redirect to
`zensical.toml`; Zensical's built-in redirects preserve heading fragments when JavaScript
is enabled. Keep the `docs/assets/mark.svg` copy in sync with the web brand mark
or replace it with your own branding. Update the site name and logo in
`zensical.toml` and the documentation colors in `docs/assets/portal.css` when
adapting the portal.

### Project map

| Location | Responsibility |
|---|---|
| `src\Identity.Api\Features` | Feature endpoints and response mapping |
| `src\Identity.Contracts\V1` | Versioned HTTP request and response contracts |
| `src\Identity.Application\Features` | Use cases, provider-neutral ports, and results |
| `src\Identity.Domain` | Pure membership/ownership rules and fixed permission catalog |
| `src\Identity.Infrastructure\Persistence` | Feature stores/readers, EF entities/configuration, and SQL safeguards |
| `src\Identity.Infrastructure\Security`, `src\Identity.Infrastructure\Email` | Key Vault encryption and SendGrid adapters |
| `src\Identity.Auth0` | Auth0-specific identity, MFA evidence, and log adapters |
| `src\Identity.Worker` | Background-service host |
| `src\Identity.ServiceDefaults` | Shared hosting and telemetry; local orchestration is in [platform](https://github.com/The-Dev-Desk/platform) |
| `tests\Identity.UnitTests`, `tests\Identity.IntegrationTests` | Feature tests, HTTP/SQL tests, and composition checks |

Features are organized within architectural boundaries. Endpoints call services or readers directly; there is **no mediator**. Larger features use meaningful use-case subfolders, not mandatory commands/queries/services layers. Shared types stay at the narrowest scope that needs them; use one type per matching file and folder-aligned namespaces.

For example, invitation creation runs from `src\Identity.Api\Features\Invitations\Create` through `src\Identity.Application\Features\Invitations\Create` to `src\Identity.Infrastructure\Persistence\Invitations\Create`, with wire contracts in `src\Identity.Contracts\V1\Invitations`.

### Adding an operation

1. Add the endpoint and versioned HTTP contract under the corresponding feature.
2. Add application orchestration and ports; keep domain invariants independent of persistence.
3. Implement the persistence port. Preserve transactional authorization rechecks, locks, expected versions, idempotency, and atomic audit. An earlier HTTP authorization check is not a substitute.
4. Register application services in `IamHosting`, persistence ports in `DatabasePersistenceRegistration`, and routes in `Program.cs`. Apply the required flags, authentication, tenant permissions, MFA, rate limits, and request limits.
5. Document real response schemas/statuses and applicable header/pagination requirements using `Produces`, `ProducesProblem`, and the existing OpenAPI metadata helpers. Metadata does not enforce behavior.
6. Add focused unit and HTTP/SQL integration tests, including authorization and failure paths; update generated-document contract tests and relevant documentation.

Persistence entities are separate from domain models and HTTP contracts. Application tables/columns use PascalCase; SQL procedures use `usp_`, triggers `TR_`, and constraints/indexes the existing `PK_`, `AK_`, `FK_`, `IX_`, `CK_`, and `DF_` conventions. EF migration files retain their generated partial-type conventions. After deployment, use compatible reviewed migrations; do not replace the applied baseline or discard retained audit.

### XML documentation and formatting

`Directory.Build.props` generates an XML documentation file for **every project** and treats missing public/protected documentation and malformed or mismatched documentation tags as build errors. Document public/protected types and members, including constructors, interfaces, enum values, constants, delegates, events, and operators. Document important internal types and their public, protected, and internal members too; CS1591 does not enforce internal documentation.

Use meaningful summaries and applicable `param`, `typeparam`, `returns`, and `exception` tags. Use `inheritdoc` when an implementation shares its interface/base contract. Document positional record and primary-constructor parameters on the type declaration. Generated source does not require hand-maintained comments. The root `.editorconfig` defines formatting preferences; formatting is not currently enforced by CI.
