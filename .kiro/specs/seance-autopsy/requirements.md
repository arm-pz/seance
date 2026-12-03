# Requirements: Seance Autopsy

Terminology: **Autopsy Report** = vitality score + findings. **Catalog** = live SkillSmith data. **Brew** = a SkillSmith chained workflow. **Graph** = DAG of SkillSmith nodes planned from a report.

## R1. Live SkillSmith catalogue (`ISkillSmithCatalog`)
**User story:** As a developer, I want Seance to use the current SkillSmith catalogue so its advice never goes stale.

Acceptance criteria
1. WHEN the catalogue is requested THEN the system SHALL fetch skills, workflows (Brews), mods and `pr-graph` metadata from `skillsmith.tech` and the `arm-pz/caffeinity-skills` GitHub tree API.
2. The system SHALL NOT hardcode skill, workflow or mod counts, and SHALL NOT store copies of `SKILL.md` in the repository.
3. Each node SHALL expose `slug`, `type` (`skill | workflow | mod | pr-graph`), `skillsmithUrl`, `installCommand`, `expectedInputArtifact`, `outputArtifact`.
4. Results SHALL be cached in memory for a short TTL. IF the upstream returns 403/429 or is unreachable THEN the system SHALL serve the last good snapshot and report `catalogStatus = Stale`.
5. IF no snapshot exists and upstream fails THEN the system SHALL report `Degraded` and return the structured error, not an empty success.
6. Brew display names (for example Pour-over, Bloom, Espresso, Cold brew) SHALL be resolved from live data. IF a name cannot be resolved THEN the workflow's slug SHALL be shown.
7. WHEN a skill's `SKILL.md` is requested THEN the system SHALL fetch it live from `arm-pz/caffeinity-skills` (or the skill's source repo) and cache it briefly.

## R2. Public GitHub repo autopsy
**User story:** As a developer, I want to paste a public repo and get a health diagnosis without signing up.

1. `POST /api/autopsy/repo` SHALL accept `owner/repo` or a `https://github.com/owner/repo[...]` URL and reject anything else with 400.
2. The system SHALL use `GITHUB_TOKEN` if configured, otherwise unauthenticated requests, and SHALL only perform read operations.
3. Checks SHALL cover:
   - Discovery and docs: `README.md` present and substantive, `LICENSE`, `/.kiro` directory, `SKILL.md` frontmatter validity when present.
   - Web and SEO: `robots.txt`, `sitemap.xml`, OG metadata, evaluated only if a web app is detected.
   - CI and PR health: `.github/workflows/`, open PR count, stacked or dependent PR branches (a PR whose base is another PR's head branch).
   - Committed secrets: `.env`, `*.pem`, `id_rsa` and similar by path. Contents are never fetched or returned.
4. The report SHALL contain a vitality score 0 to 100 and findings categorised `Critical`, `Warning`, `Pass`. A check that could not run SHALL be `Inconclusive` and SHALL not count as a pass.
5. The score SHALL be deterministic and documented (weights in `design.md`).
6. IF the repo is private, missing or rate-limited THEN the system SHALL return a specific, actionable ProblemDetails error.

## R3. Ownership-verified URL preflight
**User story:** As a site owner, I want to preflight my live site, and I want no one else to be able to scan it.

1. `POST /api/verify/init {domain}` SHALL return a token valid for 15 minutes plus both verification instructions: DNS TXT `_seance-verify.<domain>` = `seance=<token>`, or file `https://<domain>/.well-known/seance-verify.txt` containing `seance=<token>`.
2. `POST /api/verify/check {domain}` SHALL verify either method and mark the domain verified for a bounded session (60 minutes).
3. `POST /api/autopsy/url` SHALL refuse (403) any domain that is not currently verified.
4. Scans SHALL only target the verified registered host, not other hosts reached by redirect.
5. Checks: security headers, exposed `/.env` and `/.git/HEAD` (a 200 matching the app shell is catch-all routing, not a finding), `robots.txt`, `sitemap.xml`, HTTP to HTTPS redirect.

### R3a. SSRF defence (`SsrfGuard`)
1. Only `http` and `https`, ports 80 and 443.
2. DNS SHALL be resolved before every request. IF any resolved address is loopback (`127.0.0.0/8`, `::1`), RFC1918, link-local or IMDS (`169.254.0.0/16`, `fe80::/10`), CGNAT, multicast, unspecified, ULA, or an IPv4-mapped form of any of these THEN the request SHALL be blocked.
3. Automatic redirects SHALL be disabled. Each redirect target SHALL be re-validated (max 3 hops).
4. The connection SHALL use the validated IP so DNS cannot change between check and use.
5. Timeout 5 s, response cap 256 KB (enforced while streaming), per-IP rate limiting on scan endpoints.
6. IP-literal hosts and hosts such as `localhost` SHALL be rejected.

## R4. Dynamic workflow and graph planner (`IDynamicGraphPlanner`)
1. The planner SHALL take an Autopsy Report and the current catalogue snapshot and produce a DAG.
2. Mapping rules (node slugs are resolved against the live catalogue):
   - Discovery or SEO gaps: Bloom subgraph `findable → publish-pipeline → upstream-check → get-indexed`.
   - Live URL preflight gaps: Espresso subgraph `web-preflight → pre-ship-security-red-team → pre-ship-performance-audit → release-gate-chair`.
   - Stacked or open PRs: `pr-graph` subgraph with reviewer → fixer → merge gate roles (`consistent-code-review → address-findings → merge-gate`, see design §16), edges typed `review-report.json` then `fix-report.json`.
3. Nodes irrelevant to the findings SHALL be pruned. IF all checks pass THEN the graph SHALL be empty and say so.
4. IF a planned slug is missing from the live catalogue THEN the node SHALL be omitted with a visible warning, and edges SHALL be rewired so the graph stays connected and acyclic.
5. The planner SHALL validate acyclicity and return a topological order. A cycle SHALL be a hard error.
6. Output SHALL be deterministic for identical inputs.

## R5. Interactive graph viewer
1. The SPA SHALL render the DAG as SVG/HTML with layered layout following topological order.
2. Clicking a node SHALL show its SkillSmith URL (link), typed artifact contract (input and output), install command with a copy button, and the finding(s) that caused it.
3. Users SHALL be able to toggle nodes off. Toggling SHALL re-validate the graph and visibly mark dependants whose inputs are now unmet.
4. The UI SHALL show catalogue status (Live, Stale, Degraded) and SHALL NOT display static skill counts.
5. Dark "Autopsy Room" theme, keyboard-accessible nodes, no horizontal-scroll traps on mobile.

## R6. Graph to `/.kiro` bundle (`POST /api/kiro-bundle`)
1. SHALL accept the selected nodes and edges and return a `.zip`.
2. The zip SHALL contain:
   - `.kiro/settings/mcp.json` configuring `Seance.Mcp`
   - `.kiro/specs/seance-remediation/tasks.md`, topologically ordered
   - `.kiro/steering/skillsmith-graph.md`, linking each node to its live URL and artifact handoff
   - `.kiro/hooks/seance-pre-ship.kiro.hook` that re-runs the autopsy
3. The zip SHALL NOT contain `SKILL.md` content.
4. The server SHALL re-validate the submitted graph (acyclic, slugs known, size limits) and SHALL reject paths or names that could escape the archive (zip-slip) or inject markdown or JSON.
5. Output SHALL be deterministic.

## R7. MCP server (`Seance.Mcp`)
SHALL expose over stdio and HTTP/SSE:
1. `skillsmith_search(query)`: live search across skills, workflows, mods.
2. `skillsmith_get_skill(slug)`: live `SKILL.md` from `arm-pz/caffeinity-skills`.
3. `seance_repo_autopsy(repoUrl)`: repo and PR-chain autopsy.
4. `seance_plan_graph(autopsyReport)`: pruned topological DAG with typed edge contracts.
5. `seance_generate_kiro_bundle(graphNodes[])`: compiled spec, steering, hook and MCP config files as text.
Tools SHALL return structured errors, and SHALL NOT expose URL scanning (ownership verification needs a web session).

## R8. Deployment
1. `dotnet run --project src/Seance.Api` SHALL serve UI and API locally on one port with no config.
2. A multi-stage `Dockerfile` SHALL produce a non-root image. One command (`deploy/deploy.sh`) SHALL deploy to AWS (Lambda + HTTP API + DynamoDB via SAM; App Runner is closed to new customers, see design §16). `deploy/apprunner.yaml` SHALL remain for existing App Runner accounts.
3. Token store SHALL default to in-memory, with an optional DynamoDB store (TTL).

## R9. Hackathon compliance
1. `/.kiro/` committed and not git-ignored, with steering, `specs/seance-autopsy/`, and at least two working hooks: `pre-ship-autopsy.kiro.hook`, `sync-skillsmith-steering.kiro.hook`.
2. MIT `LICENSE`. README with architecture diagram, AWS steps, demo instructions.
3. All code newly authored for this repo.

## R10. Tests (xUnit, no network)
`SsrfGuard` (every blocked range, redirects, DNS rebinding simulation), ownership verification (DNS and file, expiry, wrong token), DAG planning and pruning (topological order, cycle detection, missing slug), and bundle generation (contents, ordering, zip-slip, determinism).
