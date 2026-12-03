# Seance: Technology

## Stack
- C# 12, .NET 9 (`net9.0`), nullable enabled, warnings as errors in CI.
- ASP.NET Core Minimal APIs, `System.Text.Json` (source-generated contexts for DTOs), `IHttpClientFactory`, `IMemoryCache`.
- Frontend: static SPA in `src/Seance.Api/wwwroot/`. Vanilla JS (ES modules), Tailwind via CDN, SVG for the DAG. No build step, no npm.
- MCP server: official `ModelContextProtocol` C# SDK, stdio and HTTP/SSE transports.
- Tests: xUnit. Use fakes for `HttpMessageHandler` and DNS; tests never hit the network.
- Hosting: AWS Lambda (`provided.al2023`, self-contained build, `Amazon.Lambda.AspNetCoreServer.Hosting`) behind an API Gateway HTTP API, deployed with SAM (`deploy/template.yaml`, `deploy/deploy.sh`). AWS closed App Runner to new customers on 2026-04-30, so `deploy/apprunner.yaml` is kept only for accounts that already use it. A multi-stage `Dockerfile` serves any container host. Verification tokens: in-memory by default, DynamoDB (TTL attribute `ttl`) via `SEANCE_TOKEN_STORE=dynamodb`, which is required on Lambda.

## Architecture rules
- `Seance.Core` has no ASP.NET dependency. Api and Mcp are thin adapters over Core interfaces.
- Core interfaces: `ISkillSmithCatalog`, `IRepoAuditor`, `IOwnershipVerifier`, `IUrlPreflightScanner`, `IDynamicGraphPlanner`, `IKiroBundleCompiler`, `ISsrfGuard`.
- Graph planning is pure and deterministic: same report + same catalog snapshot gives the same graph.
- Every outbound HTTP call to a user-influenced host goes through `SsrfGuard`. Calls to fixed hosts (`skillsmith.tech`, `api.github.com`, `raw.githubusercontent.com`) use named `HttpClient`s with host allow-lists.

## Live catalogue handling
- Sources, in order: `https://skillsmith.tech/llms.txt` (skills by section, plus the "Workflows" list with numbered chains), `https://skillsmith.tech/mods/` (a mod is an entry with a `/plugin install <slug> --marketplace <repo>` line), and `arm-pz/pr-graph` repo metadata. If the site cannot be parsed, fall back to the `arm-pz/caffeinity-skills` Git tree (`plugins/caffeinity/skills/*/SKILL.md`). Parsers must tolerate shape changes; a cold failure is `CatalogStatus.Degraded`, never an empty success.
- Cache with `IMemoryCache`, TTL about 5 minutes, with a longer **stale-while-error** copy (about 1 hour).
- On GitHub 403/429, honour `Retry-After` / `X-RateLimit-Reset`, serve the stale copy, and expose `catalogStatus` (`Live | Stale | Degraded`) in API responses and the UI.
- Never hardcode counts. Never commit fetched `SKILL.md` content. Test fixtures are small synthetic samples we wrote, not copies.
- Install commands follow the documented forms: skills use `npx skills add arm-pz/<skill>`; mods use the exact line from the mods page (`/plugin install <mod> --marketplace <repo>`); the pr-graph merge gate uses the clone + `install.py` steps from its README.

## Security standards
- `SsrfGuard`: resolve DNS before every request, validate **all** resolved addresses, connect to the validated IP (no re-resolve gap, SNI/Host preserved), block loopback, RFC1918, link-local/IMDS (`169.254.0.0/16`, `fe80::/10`), CGNAT, multicast, unspecified, IPv4-mapped IPv6 and ULA. Only `http`/`https`, ports 80/443. No auto-redirects; follow manually (max 3) and re-validate each hop. 5 s timeout, 256 KB cap (streamed, not buffered first).
- Rate limiting: per-IP fixed window on all `/api/*` scan endpoints (`Microsoft.AspNetCore.RateLimiting`).
- Secrets via environment only (`GITHUB_TOKEN`). Never logged, never returned. Redact tokens in error output.
- Secret-file findings report **path only**, never file contents.
- Input validated at the boundary: repo slug regex, domain syntax (IDNA), body size limits.
- Ownership tokens: 128-bit random, URL-safe, 15-minute TTL, single domain, constant-time compare.

## Conventions
- File-scoped namespaces, records for DTOs, `sealed` by default, `CancellationToken` on every async API.
- No static mutable state. Time via `TimeProvider`.
- Errors as RFC 7807 `ProblemDetails`.
- Commands: `dotnet build`, `dotnet test`, `dotnet run --project src/Seance.Api`.
