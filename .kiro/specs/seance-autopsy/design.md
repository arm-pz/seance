# Design: Seance Autopsy

## 1. Architecture

```mermaid
flowchart LR
  subgraph Client
    SPA[wwwroot SPA<br/>Tailwind + SVG DAG]
    KIRO[Kiro IDE]
  end
  subgraph Container[AWS Lambda + HTTP API, or any container host]
    API[Seance.Api<br/>Minimal API + static files]
    CORE[Seance.Core]
    API --> CORE
  end
  MCP[Seance.Mcp<br/>stdio + HTTP/SSE] --> CORE
  KIRO -- MCP --> MCP
  SPA -- /api/* --> API
  CORE -- cached --> SS[skillsmith.tech]
  CORE -- cached --> GH[GitHub API / raw<br/>arm-pz/caffeinity-skills + target repo]
  CORE -- SsrfGuard --> SITE[(verified user site)]
  CORE -- SsrfGuard DNS --> DNS[(DNS TXT)]
  CORE -.optional.-> DDB[(DynamoDB tokens)]
```

Remediation never runs here. Graph nodes link out to `skillsmith.tech`; the exported bundle lets Kiro and the user's agent do the work.

## 2. Domain model (Core/Domain)

```csharp
enum Severity { Critical, Warning, Pass, Inconclusive }
record Finding(string Id, string Category, Severity Severity, string Title, string Detail, string? Evidence, IReadOnlyList<string> Signals);
record AutopsyReport(string Target, TargetKind Kind, int VitalityScore, IReadOnlyList<Finding> Findings, DateTimeOffset At, CatalogStatus CatalogStatus);

enum NodeType { Skill, Workflow, Mod, PrGraph }
record ArtifactContract(string Name, string MediaType);          // e.g. review-report.json
record GraphNode(string Slug, NodeType Type, string Title, string SkillsmithUrl, string InstallCommand,
                 ArtifactContract? Input, ArtifactContract? Output, string Brew, IReadOnlyList<string> Reasons);
record GraphEdge(string From, string To, ArtifactContract? Contract);
record ExecutionGraph(IReadOnlyList<GraphNode> Nodes, IReadOnlyList<GraphEdge> Edges,
                      IReadOnlyList<string> TopologicalOrder, IReadOnlyList<string> Warnings, CatalogStatus CatalogStatus);
```

`Signals` are stable strings the planner keys on (for example `discovery.missing-readme`, `seo.no-sitemap`, `web.exposed-env`, `pr.stacked`). The planner never parses titles.

## 3. Live catalogue (`ISkillSmithCatalog`)

```csharp
Task<CatalogSnapshot> GetAsync(CancellationToken ct);
Task<IReadOnlyList<SearchHit>> SearchAsync(string query, CancellationToken ct);
Task<string> GetSkillMarkdownAsync(string slug, CancellationToken ct);
```

- **Sources (in order):** (a) `skillsmith.tech` pages, which are generated from one manifest; (b) GitHub Git Trees API on `arm-pz/caffeinity-skills` (`/git/trees/HEAD?recursive=1`) to enumerate `plugins/*`; (c) `plugins/caffeinity/agents.json` and `.claude-plugin/marketplace.json` for agent to ordered-skill lists; (d) `arm-pz/pr-graph` repo metadata.
- **Open item (verify at M2):** whether `skillsmith.tech` exposes a JSON manifest. If yes, it is primary. If not, the parser uses (b)(c) and treats the HTML only for display names and counts. The parser interface (`ICatalogSource`) lets us swap without touching callers.
- **Cache:** `IMemoryCache` entry `fresh` (TTL 5 min) and `stale` (TTL 1 h). Single-flight refresh via `SemaphoreSlim`. On failure return `stale` with `Status = Stale` and `RetryAfter`.
- **Install commands:** skill: `npx skills add arm-pz/<slug>`; Claude Code plugin: `/plugin install <slug>@caffeinity-skills` after `/plugin marketplace add arm-pz/caffeinity-skills`. Slugs are validated against `^[a-z0-9][a-z0-9-]{0,63}$` before being placed in any command or URL.
- **Artifact contracts:** only the `pr-graph` edge contracts (`review-report.json`, `fix-report.json`) are known up front, from the pr-graph repo. For other nodes, input and output artifacts are read from the skill's own frontmatter or description when present, else typed as `text/markdown` named `<slug>-report`. The UI labels derived contracts as "inferred".
- **Brews:** workflow number and name come from the workflow list (the Claude Code agents list "Workflow 2 · get-found", "Workflow 3 · launch-safely"). The "Bloom" and "Espresso" brew names are matched by workflow number or by name from live data. The planner references workflows by **ordered skill chain**, not by display name, so renames do not break planning.

## 4. Repo auditor

`RepoAuditor` runs `IEnumerable<IAutopsyCheck>` in parallel over a `RepoContext` (one tree listing plus lazily fetched files, so the whole audit costs about 4 to 8 GitHub requests).

| Check | Signals | Notes |
|---|---|---|
| ReadmeCheck | `discovery.missing-readme`, `discovery.thin-readme` | thin means under 400 chars or no headings |
| LicenseCheck | `discovery.missing-license` | |
| KiroDirCheck | `discovery.missing-kiro` | |
| SkillFrontmatterCheck | `discovery.bad-skill-frontmatter` | only if `SKILL.md` exists; checks `name`, `description` |
| WebSeoCheck | `seo.no-robots`, `seo.no-sitemap`, `seo.no-og` | only when a web app is detected (`package.json` with a web framework, `index.html`, `wwwroot`, `public/`) |
| CiCheck | `ci.no-workflows` | |
| PrHealthCheck | `pr.many-open`, `pr.stacked` | `pr.stacked` when PR A's `base.ref` equals PR B's `head.ref` |
| SecretsCheck | `secrets.committed-path` | path patterns only; contents never fetched |

**Score:** start at 100. Critical −20, Warning −7, `Inconclusive` −2, floor 0. Weights live in one `ScoreWeights` record and are covered by tests. Secrets are always `Critical`. Report states which checks did not run.

## 5. Ownership verification

```
init(domain) -> token = Base64Url(RandomNumberGenerator.GetBytes(16)); store(domain, token, exp = now+15m)
check(domain) -> DNS TXT "_seance-verify.<domain>" contains "seance=<token>"
                 OR SafeHttpFetcher GET https://<domain>/.well-known/seance-verify.txt body (trimmed) == "seance=<token>"
              -> on success: verified(domain, exp = now+60m); delete token
```

- DNS TXT lookups use `DnsClient` (resolver is injectable; tests use a fake).
- The well-known fetch goes through `SafeHttpFetcher`, so SSRF rules apply to verification too. Redirects only within the same host.
- Domain normalisation: lowercase, IDNA ASCII, reject IP literals, `localhost`, single-label names, and names over 253 chars.
- `ITokenStore` abstracts storage (`InMemoryTokenStore`, `DynamoTokenStore` with `ttl` attribute). The verified state is keyed by domain **and** client IP, so one user's verification does not unlock scans for others.

## 6. SsrfGuard and SafeHttpFetcher

```
Fetch(url):
  validate scheme in {http, https}, port in {80, 443}, host is a DNS name
  loop up to 3 redirects:
    addrs = Dns.GetHostAddresses(host)           // every request, every hop
    if addrs empty or any blocked(addr): throw SsrfBlockedException
    connect via SocketsHttpHandler.ConnectCallback to addrs[0] (validated), SNI = host
    AllowAutoRedirect = false; timeout 5 s (CancellationTokenSource)
    read body via stream up to 256 KB then stop
    if 3xx: resolve Location against current URL, repeat validation
```

`IpRanges.IsBlocked(IPAddress)` normalises IPv4-mapped IPv6 first, then checks: `0.0.0.0/8`, `10/8`, `100.64/10`, `127/8`, `169.254/16`, `172.16/12`, `192.0.0/24`, `192.168/16`, `198.18/15`, `224/4`, `240/4`, `::`, `::1`, `fe80::/10`, `fc00::/7`, `ff00::/8`. Pinning through `ConnectCallback` removes the check-then-connect rebinding window.

Rate limiting: `AddRateLimiter` with a per-remote-IP fixed window (for example 10 scans/min, 60 other requests/min). Behind App Runner the client IP comes from `X-Forwarded-For` only via `ForwardedHeadersOptions` with known proxies configured.

## 7. URL preflight scanner

Checks (each is `IPreflightCheck`): HTTPS redirect (`http://` should 301/308 to `https://` on the same host), security headers (HSTS, CSP, X-Content-Type-Options, X-Frame-Options or frame-ancestors, Referrer-Policy), sensitive paths (`/.env`, `/.git/HEAD`), `robots.txt`, `sitemap.xml`.

Anti-false-positive rule from SkillSmith's `web-preflight` philosophy: a sensitive path is `Critical` only if the body matches the file's signature (for `.git/HEAD`: starts with `ref:`; for `.env`: `KEY=value` lines) and is not the same as the app shell. A blanket 200 or 403 is `Inconclusive`. Evidence is the status code and a 40-char redacted prefix, never the full body.

Signals: `web.no-https-redirect`, `web.missing-headers`, `web.exposed-env`, `web.exposed-git`, `web.no-robots`, `web.no-sitemap`.

## 8. DynamicGraphPlanner

Pure function: `Plan(AutopsyReport, CatalogSnapshot) -> ExecutionGraph`.

```
1. activeSignals = report.Findings (Severity != Pass).SelectMany(Signals)
2. templates (ordered chains, slugs; not display names):
     Bloom    : trigger {discovery.*, seo.*}   chain [findable, publish-pipeline, upstream-check, get-indexed]
     Espresso : trigger {web.*}                chain [web-preflight, pre-ship-security-red-team,
                                                      pre-ship-performance-audit, release-gate-chair]
     PrGraph  : trigger {pr.stacked, pr.many-open}
                                               chain [consistent-code-review (pr-reviewer role),
                                                      address-findings (pr-fixer role), merge-gate]
                                               edge contracts: reviewer->fixer review-report.json,
                                                               fixer->gate fix-report.json
3. activate template iff any trigger signal active (pruning = not activating)
4. resolve each slug in snapshot; missing -> warning + remove node + bridge predecessor->successor
   (bridged edge keeps predecessor's output contract, marked inferred)
5. merge shared nodes by slug (a node in two chains gets both reasons, keeps both in-edges)
6. GraphValidator: Kahn's algorithm -> topological order; leftover nodes => CycleException
7. attach Reasons (finding ids) to nodes
```

Trigger prefixes are an explicit table in code, so extending coverage means adding a row and a test. Pruning inside a chain is limited to catalogue-missing nodes and user toggles; Seance does not guess that part of a Brew is unneeded. The `pr-graph` slugs are taken from the pr-graph repo's own reviewer/fixer/gate roles (open item: confirm the exact names at M3 and read them from the repo's tooling directory if possible).

**Toggle semantics (UI and compiler):** disabling a node removes it and its edges. Any node whose input contract was provided only by the removed node is flagged `InputUnmet`. The graph is still exportable, and the generated tasks mark the gap.

## 9. KiroBundleCompiler

Input: `{ nodes: [{slug}], edges: [{from,to}] }`. The server **ignores client-supplied URLs and commands** and re-derives them from the catalogue by slug, so a crafted request cannot inject content into the bundle.

Files (string builders, fixed templates):
- `.kiro/settings/mcp.json`: `{"mcpServers":{"seance":{"command":"dotnet","args":["run","--project","<path>/Seance.Mcp"],"disabled":false}}}` plus an `env` placeholder for `GITHUB_TOKEN` (no value). Path is a documented placeholder; README also shows the published-binary form.
- `.kiro/specs/seance-remediation/tasks.md`: one checkbox task per node in topological order. Each task lists the skill's SkillSmith link, its install command, input artifact (from previous task), and output artifact.
- `.kiro/steering/skillsmith-graph.md`: table of node → live URL → contract → install, with the instruction "fetch current SKILL.md from the link; do not rely on cached copies."
- `.kiro/hooks/seance-pre-ship.kiro.hook`: JSON in Kiro hook format that asks the agent to call `seance_repo_autopsy` before shipping.

Zip created with `ZipArchive` in memory, fixed entry timestamps (`2026-01-01`) so output is byte-deterministic. Entry names come only from a constant list.

## 10. API surface

| Method | Path | Notes |
|---|---|---|
| GET | `/api/catalog` | status, counts (derived), nodes |
| GET | `/api/catalog/search?q=` | |
| POST | `/api/autopsy/repo` | `{repo}` |
| POST | `/api/plan` | `{report}` returns `ExecutionGraph` |
| POST | `/api/verify/init` | `{domain}` |
| POST | `/api/verify/check` | `{domain}` |
| POST | `/api/autopsy/url` | `{url}`, 403 if unverified |
| POST | `/api/kiro-bundle` | returns `application/zip` |
| GET | `/healthz` | App Runner health check |

Errors: `ProblemDetails`. Body limit 64 KB. CORS closed (same origin).

## 11. MCP server

`Seance.Mcp` uses `ModelContextProtocol` attributes (`[McpServerToolType]`, `[McpServerTool]`). Stdio is the default; `--http` maps SSE/HTTP via `ModelContextProtocol.AspNetCore`. Tools return JSON text (and `isError` on failure). `seance_plan_graph` accepts the report JSON as a string argument and validates it against the Core model.

## 12. Frontend

`index.html` + `app.js` (modules: `api.js`, `graph.js`, `panel.js`). Flow: input card → report card (score ring, findings grouped by severity) → graph canvas → node side panel → export button. `graph.js` assigns layers by longest-path depth from the topological order, draws bezier SVG edges labelled with artifact names, nodes are focusable `<g role="button">`. Domain verification wizard shows the token, both methods, and a "Check now" button.

## 13. Deployment

- `Dockerfile`: `mcr.microsoft.com/dotnet/sdk:9.0` build, `aspnet:9.0` runtime (`-noble-chiseled` if compatible), non-root, `ASPNETCORE_URLS=http://+:8080`.
- `deploy/apprunner.yaml`: source-image config, port 8080, health check `/healthz`, env `GITHUB_TOKEN` from Secrets Manager reference.
- README: `docker build` → ECR push → `aws apprunner create-service`.
- DynamoDB optional: table `seance-tokens`, PK `pk` (string), TTL attribute `ttl`; the task role needs `GetItem/PutItem/DeleteItem` on that table only.

## 14. Test strategy

All tests offline with fake `HttpMessageHandler`, fake `IDnsResolver`, and `FakeTimeProvider`.
- `SsrfGuardTests`: theory over every blocked CIDR (v4, v6, mapped), allowed public IP, rebinding fake (first answer public, second private), redirect to private, redirect loop, oversize body, timeout.
- `OwnershipVerifierTests`: DNS path, file path, wrong token, expired token, other-domain token, redirect off-host.
- `DynamicGraphPlannerTests`: each template alone, combined, pruned-empty, missing slug bridging, cycle rejection, determinism.
- `KiroBundleCompilerTests`: file list, topological task order, no injected content from hostile slugs, byte-identical on rerun, JSON validity of `mcp.json` and the hook.
- Auditor checks: one small test per check using a fake tree.

## 15. Risks

| Risk | Mitigation |
|---|---|
| SkillSmith has no stable JSON API | `ICatalogSource` with GitHub-tree fallback; parse failure becomes `Degraded` |
| Unauthenticated GitHub limit (60/h) | Aggressive caching, stale-while-error, `GITHUB_TOKEN`, UI banner |
| Slug names in the prompt differ from live catalogue | Planner warns and bridges rather than failing; confirmed in M2/M3 |
| 36-hour budget | Milestones are ordered so every milestone ends demoable; MCP and DynamoDB are last and cuttable |

## 16. Decisions made during implementation

These replace earlier statements in this document where they differ.

1. **Catalogue source (closes the §3 open item).** skillsmith.tech has no JSON skills manifest. `/skills.json` and `/manifest.json` both return 404. It does publish `llms.txt`, which lists every skill under a section heading and every workflow as `(Workflow N · slug): a -> b or c -> d`. Seance parses that file. Mods come from the `/mods/` page install lines, which also name each mod's marketplace (for example `ship-sentinel` installs from `arm-pz/ship-sentinel`). `/.well-known/agent-skills/index.json` exists but carries only names and archives, so it is not used.
2. **pr-graph node slugs.** The pr-graph repo's reviewer skill is `consistent-code-review` and its fixer skill is `address-findings`. Both are SkillSmith skills with live pages. The gate is pr-graph's Python merge gate, which has no SkillSmith slug, so Seance models it as the synthetic node `merge-gate` linked to `https://skillsmith.tech/pr-graph/`. The roles `pr-reviewer` and `pr-fixer` appear in node titles.
3. **Brew names.** SkillSmith names workflows by number and slug (`get-found`, `launch-safely`), not by coffee names. "Bloom" and "Espresso" are display nicknames in `CatalogOptions.BrewNicknames`. Planning keys on the chain, never on the nickname. No source maps "Pour-over" or "Cold brew" to a workflow, so Seance does not show those names.
4. **Hosting.** AWS closed App Runner to new customers on 2026-04-30, and its managed .NET runtime stops at .NET 6. The default deploy is therefore Lambda (`provided.al2023`, self-contained, invariant globalization) behind an HTTP API, with DynamoDB tokens, through SAM. The rate limiter is per instance, so the HTTP API throttle and reserved concurrency (10) provide the global bound.
5. **Body limit on Lambda.** Kestrel's 64 KB limit does not apply on Lambda, so middleware also rejects `Content-Length > 64 KB`.
6. **Pruning of `pr.many-open`.** Three or more open PRs also trigger the pr-graph subgraph, because PR Graph handles queues as well as stacks.
7. **Unmapped findings.** Signals with no template (for example `secrets.committed-path`, `ci.no-workflows`) produce a planner warning that tells the user to fix them directly.
8. **MCP HTTP transport.** Seance uses Streamable HTTP (SSE responses). The SDK's legacy SSE endpoint is disabled because it is marked unsafe for untrusted clients. The server binds to loopback by default.
9. **Hook format.** The required `.kiro.hook` files use the legacy `when`/`then` schema. Kiro IDE 1.0 replaced that schema with `.kiro/hooks/*.json`, so the file-edit hook also ships as `sync-skillsmith-steering.json`. IDE 1.0 still runs manual `.kiro.hook` hooks.
