# Tasks: Seance Autopsy

Budget: about 36 hours. Each milestone ends with something runnable and `dotnet test` green. Deadline Dec 4, 2026. Order is chosen so the later milestones (marked ✂) can be cut without breaking the demo.

## M0. Scaffold and compliance (≈1.5 h)
- [x] 0.1 `Seance.sln`, four projects (`net9.0`, nullable, `LangVersion 12`), `Directory.Build.props`, `.gitignore` (must not ignore `.kiro/`).
- [x] 0.2 MIT `LICENSE`, stub `README.md`.
- [x] 0.3 Two hooks: `.kiro/hooks/pre-ship-autopsy.kiro.hook` and `.kiro/hooks/sync-skillsmith-steering.kiro.hook`.
- [x] 0.4 `GET /healthz`, static file hosting, placeholder `index.html`.
- Done when: `dotnet build` and `dotnet test` pass; `dotnet run` serves the placeholder page.

## M1. Domain and SsrfGuard (≈3 h)
- [x] 1.1 Domain records and enums (Design §2).
- [x] 1.2 `IpRanges.IsBlocked` with IPv4-mapped normalisation.
- [x] 1.3 `IDnsResolver`, `SafeHttpFetcher` (pinned connect, manual redirects, timeout, streamed 256 KB cap).
- [x] 1.4 `SsrfGuardTests` (all ranges, rebinding fake, redirect re-validation, caps).
- Done when: every blocked range has a test and a hostile redirect is refused.

## M2. Live catalogue (≈4 h)
- [x] 2.1 Probe `skillsmith.tech` and `arm-pz/caffeinity-skills` and record in this file's notes whether a JSON manifest exists (resolves the Design §3 open item).
- [x] 2.2 `ICatalogSource` implementations (site, GitHub tree) and `SkillSmithCatalog` with fresh/stale cache and single-flight refresh.
- [x] 2.3 Rate-limit handling (`Retry-After`, `X-RateLimit-Reset`) and `CatalogStatus`.
- [x] 2.4 `GET /api/catalog`, `/api/catalog/search`; `GetSkillMarkdownAsync`.
- [x] 2.5 Tests with synthetic fixtures: parse, stale-on-429, degraded-on-cold-failure, slug validation.
- Done when: `/api/catalog` returns live data locally, and killing the network returns `Stale`.

## M3. Repo autopsy (≈5 h)
- [x] 3.1 `GitHubClient` (tree, contents, pulls; optional token; typed rate-limit errors).
- [x] 3.2 `IAutopsyCheck` and the eight checks in Design §4, including `PrHealthCheck` stacked-branch detection.
- [x] 3.3 `ScoreWeights` and score calculator; tests.
- [x] 3.4 `POST /api/autopsy/repo` with slug/URL parsing and ProblemDetails errors.
- [x] 3.5 Confirm the `pr-graph` node names from the repo and adjust the planner template table if needed.
- Done when: a real public repo returns a report; a fake-tree test covers each check.

## M4. Planner and bundle compiler (≈5 h)
- [x] 4.1 `GraphValidator` (Kahn, cycle detection).
- [x] 4.2 `DynamicGraphPlanner` with the three templates, pruning, missing-slug bridging, merge by slug.
- [x] 4.3 `POST /api/plan`.
- [x] 4.4 `KiroBundleCompiler` and `POST /api/kiro-bundle` (re-derive from catalogue, deterministic zip, zip-slip safe).
- [x] 4.5 Planner tests and bundle tests (Design §14).
- Done when: report → graph → zip works end to end through curl.

## M5. Web UI, part 1 (≈5 h)
- [x] 5.1 Dark theme shell, repo input, report card (score ring, grouped findings).
- [x] 5.2 `graph.js` layered SVG layout, edge labels, catalogue-status banner.
- [x] 5.3 Node panel (URL, contracts, install copy button, causing findings).
- [x] 5.4 Node toggles with unmet-input marking; export button posts to `/api/kiro-bundle` and downloads.
- Done when: the full repo demo works in the browser, keyboard-operable.

## M6. Ownership and URL preflight (≈5 h)
- [x] 6.1 Domain normalisation; `ITokenStore` + `InMemoryTokenStore`.
- [x] 6.2 `OwnershipVerifier` (DNS TXT with `DnsClient`, well-known file via `SafeHttpFetcher`).
- [x] 6.3 `POST /api/verify/init`, `/check`; verified state keyed by domain and client IP.
- [x] 6.4 Preflight checks with catch-all detection; `POST /api/autopsy/url` (403 when unverified).
- [x] 6.5 Per-IP rate limiter on scan endpoints; forwarded-headers config.
- [x] 6.6 UI verification wizard and URL report; planner Espresso subgraph via `web.*` signals.
- [x] 6.7 `OwnershipVerifierTests` and preflight tests.
- Done when: an unverified domain is refused, and a verified test domain yields findings and an Espresso graph.

## M7. AWS packaging (≈2.5 h)
- [x] 7.1 Multi-stage `Dockerfile` (non-root, port 8080); build and run locally.
- [x] 7.2 AWS deploy: `deploy/template.yaml` (SAM, Lambda + HTTP API + DynamoDB) and `deploy/deploy.sh` as the one-command path; `deploy/apprunner.yaml` kept for existing App Runner accounts (App Runner closed to new customers 2026-04-30). README steps.
- [x] 7.3 ✂ `DynamoTokenStore` behind `SEANCE_TOKEN_STORE=dynamodb`, with table definition.
- [ ] 7.4 Deploy once and record the URL in the README.
- Done when: the container runs locally, and the App Runner URL serves the demo.

## M8. MCP server (≈3.5 h) ✂ (cut only if behind; it is a headline requirement, so cut M7.3 first)
- [x] 8.1 `Seance.Mcp` stdio host with the five tools.
- [x] 8.2 HTTP/SSE transport behind `--http`.
- [x] 8.3 Tool tests (call tool methods directly); verify with Kiro using the generated `mcp.json`.
- Done when: Kiro lists and calls all five tools.

## M9. Polish and submission (≈3 h)
- [x] 9.1 README: Mermaid architecture diagram, AWS steps, demo script (about 3 minutes), screenshots.
- [x] 9.2 Run the compliance checklist: `.kiro` committed and not ignored, 2+ hooks valid, MIT license, no vendored `SKILL.md`, no hardcoded counts (grep).
- [ ] 9.3 Record the demo video. (Kiro usage notes are in the README.)
- [x] 9.4 Final `dotnet test` and fresh-clone `dotnet run` check. (Tag the release after pushing.)
- Done when: the submission checklist is complete before Dec 4, 2026.

## Notes from implementation
- 2.1: no JSON manifest on skillsmith.tech; `llms.txt` + `/mods/` are the primary sources (design §16.1).
- 3.5: pr-graph roles map to `consistent-code-review` and `address-findings`, plus the synthetic `merge-gate` (design §16.2).
- 7.1: the Docker image is not built in the authoring sandbox (no container runtime); the Lambda artifact was built and exercised through an emulated Lambda Runtime API.
- 7.4 is pending until AWS credentials are available.

## Timeline
| Block | Milestones | Hours |
|---|---|---|
| Day 1 AM | M0, M1, M2 | ≈8.5 |
| Day 1 PM | M3, M4 | ≈10 |
| Day 2 AM | M5, M6 | ≈10 |
| Day 2 PM | M7, M8, M9 | ≈9 |
| **Total** | | **≈37.5** |

That is slightly over 36 h; the buffer comes from cutting M7.3 (DynamoDB) and trimming M6.6 UI polish.

## Test and verification gate (every milestone)
`dotnet build -warnaserror` and `dotnet test` pass, and the milestone's "Done when" is demonstrated, not assumed.
