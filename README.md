# Seance · Pre-Ship Autopsy Room

Seance examines a public GitHub repo, or a live site you have proven you own. It reports what is wrong, then plans a **pruned execution graph of [SkillSmith](https://skillsmith.tech/) skills** that would fix it. Seance never fixes anything itself. Every graph node links to its skillsmith.tech page and comes with its install command. The graph also compiles into a drop-in `/.kiro` bundle (MCP config, remediation spec, steering, hook).

Built with C# 12 / .NET 9, AWS and Kiro for the Kiroween 2026 hackathon ("Frankenstein": .NET + AWS + Kiro + MCP).

![Autopsy report and remediation graph](docs/screenshots/autopsy.png)

## What it does

| Feature | Where |
|---|---|
| Live SkillSmith catalogue (skills, workflows, mods, pr-graph), cached 5 min, stale copy served for up to 1 h on errors or rate limits | `Seance.Core/Catalog` |
| Zero-signup repo autopsy: README, LICENSE, `/.kiro`, `SKILL.md` frontmatter, robots/sitemap/OG for web apps, CI, open and stacked PRs, committed secret-like paths | `POST /api/autopsy/repo` |
| Ownership-verified live-site preflight (DNS TXT or `/.well-known` file): HTTPS redirect, security headers, exposed `/.env` and `/.git/HEAD`, robots, sitemap | `POST /api/verify/*`, `POST /api/autopsy/url` |
| SSRF guard: DNS checked on every hop, socket pinned to the checked IP, private/loopback/IMDS/CGNAT/ULA/mapped ranges blocked, manual redirects (max 3), 5 s timeout, 256 KB cap, per-IP rate limits | `Seance.Core/Security` |
| Dynamic DAG planner: Bloom (discovery/SEO), Espresso (live site), pr-graph (stacked PRs) subgraphs, pruned, merged, topologically ordered, with typed edges | `POST /api/plan` |
| Interactive graph viewer: click a node for its link, contracts and install command; toggle nodes; unmet inputs are flagged | `wwwroot/` |
| `/.kiro` bundle compiler: `settings/mcp.json`, `specs/seance-remediation/tasks.md`, `steering/skillsmith-graph.md`, `hooks/seance-pre-ship.kiro.hook` | `POST /api/kiro-bundle` |
| MCP server (stdio and Streamable HTTP) with 5 tools | `src/Seance.Mcp` |

Every verdict is one of `Critical`, `Warning`, `Pass` or `Inconclusive`. A check that could not run is `Inconclusive`, never `Pass`. The vitality score is 100 minus 20 per Critical, 7 per Warning and 2 per Inconclusive, floored at 0.

**Live data only.** This repo contains no copies of `SKILL.md` and no hardcoded skill, mod or workflow counts. The UI shows counts derived from the live fetch, plus the catalogue status (`Live`, `Stale` or `Degraded`).

## Architecture

```mermaid
flowchart LR
  subgraph Browser
    UI[SPA<br/>vanilla JS + Tailwind + SVG DAG]
  end
  subgraph Kiro[Kiro IDE]
    K[agent + hooks]
  end
  subgraph AWS
    APIGW[API Gateway HTTP API<br/>throttled] --> L
    subgraph L[Lambda: Seance.Api]
      API[Minimal API + static UI]
      CORE[Seance.Core]
      API --> CORE
    end
    CORE -. tokens, TTL .-> DDB[(DynamoDB)]
  end
  MCP[Seance.Mcp<br/>stdio / HTTP] --> CORE2[Seance.Core]
  UI --> APIGW
  K -- MCP --> MCP
  CORE -- cached --> SS[skillsmith.tech<br/>llms.txt, /mods/]
  CORE -- cached --> GH[GitHub API + raw<br/>target repo, caffeinity-skills, pr-graph]
  CORE -- SsrfGuard --> SITE[(verified site)]
  CORE -- DNS TXT --> DNS[(DNS)]
```

- `Seance.Core` holds all logic and has no ASP.NET dependency. `Seance.Api` and `Seance.Mcp` are thin adapters over it.
- The same `Seance.Api` build runs under `dotnet run`, in the Docker image, and on Lambda. `AddAWSLambdaHosting` does nothing outside Lambda.
- Catalogue sources, in order: `skillsmith.tech/llms.txt` (skills and workflow chains), the `/mods/` page (mods and their install lines), and the `arm-pz/pr-graph` repo metadata. If the site cannot be parsed, Seance falls back to the `arm-pz/caffeinity-skills` Git tree.

### Graph templates

| Subgraph | Triggered by | Chain (resolved live) |
|---|---|---|
| Workflow 2 · Bloom (`get-found`) | `discovery.*`, `seo.*` | `findable → publish-pipeline → upstream-check → get-indexed` |
| Workflow 3 · Espresso (`launch-safely`) | `web.*` | `web-preflight → pre-ship-security-red-team → pre-ship-performance-audit → release-gate-chair` |
| PR Graph | `pr.stacked`, `pr.many-open` | `consistent-code-review` (reviewer) `→ review-report.json →` `address-findings` (fixer) `→ fix-report.json →` `merge-gate` |

If a planned skill is missing from the live catalogue, the planner drops it, warns, and bridges the neighbouring nodes (that edge's contract is marked *inferred*). If the live workflow chain differs from the template, the planner warns too. Findings that no node covers, such as committed secrets, are listed as "fix directly" instead of being dropped silently.

The Brew nicknames ("Bloom", "Espresso") are display-only, set in `CatalogOptions.BrewNicknames`. SkillSmith publishes workflow numbers and slugs, not coffee names.

## Run locally

Requires the .NET 9 SDK.

```bash
dotnet test                                   # offline tests (no network)
dotnet run --project src/Seance.Api           # UI + API on http://localhost:5250
```

Optional: set `GITHUB_TOKEN` to a token with no scopes. It raises the GitHub API limit from 60 to 5000 requests per hour. Seance never logs or returns it.

Docker (any container host):

```bash
docker build -t seance .
docker run --rm -p 8080:8080 -e GITHUB_TOKEN seance   # http://localhost:8080
```

## Deploy to AWS (one command)

AWS closed App Runner to new customers on 30 April 2026, so the default target is **Lambda + API Gateway HTTP API + DynamoDB**, deployed with AWS SAM.

Prerequisites: the .NET 9 SDK, the [AWS SAM CLI](https://docs.aws.amazon.com/serverless-application-model/latest/developerguide/install-sam-cli.html), and AWS credentials (`aws configure` or `aws sso login`).

```bash
./deploy/deploy.sh
# options:
STACK=seance-demo REGION=eu-west-1 GITHUB_TOKEN=ghp_xxx ./deploy/deploy.sh
```

The script:
1. Publishes a self-contained `linux-x64` build to `artifacts/lambda` and renames the executable to `bootstrap` (`provided.al2023` runtime).
2. Runs `sam deploy` with `deploy/template.yaml`, which creates the function (reserved concurrency 10), the HTTP API (throttled to 20 rps, burst 50) and a DynamoDB token table (TTL on `ttl`, encrypted). The function role can only `GetItem`, `PutItem` and `DeleteItem` on that table.
3. Prints the public URL.

To remove everything: `sam delete --stack-name seance`.

**Already an App Runner customer?** Push the Docker image to ECR and deploy `deploy/apprunner.yaml` (a CloudFormation template with the service, least-privilege roles and the optional DynamoDB table):

```bash
aws cloudformation deploy --stack-name seance --template-file deploy/apprunner.yaml \
  --capabilities CAPABILITY_IAM --parameter-overrides ImageUri=<account>.dkr.ecr.<region>.amazonaws.com/seance:<tag>
```

Environment variables:

| Variable | Default | Meaning |
|---|---|---|
| `GITHUB_TOKEN` | unset | Optional GitHub token for higher rate limits |
| `SEANCE_TOKEN_STORE` | `memory` | `dynamodb` to share verification tokens across instances |
| `SEANCE_TOKEN_TABLE` | `seance-tokens` | DynamoDB table name |
| `SEANCE_BEHIND_PROXY` | unset | `true` behind one trusted proxy (App Runner, ALB) so the client IP comes from `X-Forwarded-For` |

## MCP server

```bash
dotnet run --project src/Seance.Mcp                  # stdio
dotnet run --project src/Seance.Mcp -- --http        # Streamable HTTP on http://127.0.0.1:5280/mcp
```

| Tool | Does |
|---|---|
| `skillsmith_search(query)` | Live search over skills, workflows and mods |
| `skillsmith_get_skill(slug)` | Live `SKILL.md` from `arm-pz/caffeinity-skills` |
| `seance_repo_autopsy(repoUrl)` | Repo and PR-chain autopsy |
| `seance_plan_graph(autopsyReport)` | Pruned topological DAG with typed edge contracts |
| `seance_generate_kiro_bundle(graphNodes[], edges?, target?, seanceHome?)` | The four `/.kiro` files as JSON |

To use Seance in this repo with Kiro, copy [`docs/kiro-mcp.json`](docs/kiro-mcp.json) to `.kiro/settings/mcp.json` (the two hooks call these tools). The exported bundle already ships a `.kiro/settings/mcp.json` with this shape, pointing at your Seance checkout:

```json
{
  "mcpServers": {
    "seance": {
      "command": "dotnet",
      "args": ["run", "--project", "/path/to/seance/src/Seance.Mcp", "-c", "Release"],
      "disabled": false
    }
  }
}
```

The HTTP transport binds to loopback by default because it has no authentication. URL scanning is not exposed over MCP, since ownership verification is tied to a web client.

## Demo video

[docs/demo/seance-demo.webm](docs/demo/seance-demo.webm) (60 s, recorded from the running app: live catalogue, repo autopsy, graph, bundle export, ownership refusal).

## Demo script (about 3 minutes)

1. Open the app. The header shows **Catalogue Live** and the live skill, mod and workflow counts from skillsmith.tech.
2. Enter `kirodotdev/Kiro` (or any public repo) and click **Begin autopsy**. Point out the score ring, the findings sorted worst first, and that Inconclusive is never a pass.
3. Scroll to **Remediation graph**. A stacked-PR repo gets the PR Graph subgraph with `review-report.json → fix-report.json` edges, and docs gaps get Bloom.
4. Click `publish-pipeline` to see its skillsmith.tech link, its contracts and `npx skills add arm-pz/publish-pipeline`. Press **T** to toggle it off; `upstream-check` turns amber ("needs input").
5. Click **Download .kiro bundle**, unzip it into a project, and open it in Kiro. The MCP server, steering, spec and hook are picked up.
6. Switch to **Live site**, enter a domain you own, and show the DNS and file instructions. Then try a domain you don't own: the scan returns `403 Domain not verified`.
7. In Kiro, run the **Pre-Ship Autopsy** hook. It calls `seance_repo_autopsy` and `seance_plan_graph` over MCP.

## How Kiro was used

- `.kiro/steering/` (`product.md`, `tech.md`, `structure.md`) set the rules the code follows: no vendored skills, SSRF standards, layering.
- `.kiro/specs/seance-autopsy/` holds the requirements, design and the milestone task list that drove the build.
- `.kiro/hooks/`:
  - `pre-ship-autopsy.kiro.hook` (manual) runs the autopsy and graph through the Seance MCP server.
  - `sync-skillsmith-steering.kiro.hook` (on edit of `.kiro/steering/skillsmith-graph.md`) re-checks every slug and link against the live catalogue.

  Both use the `.kiro.hook` format named in the hackathon rules. Kiro IDE 1.0 still runs manual `.kiro.hook` hooks and labels them legacy. For the file-edit hook, `sync-skillsmith-steering.json` is the same hook in the IDE 1.0 schema (`PostFileSave`).

## Repository layout

```
.kiro/                 steering, spec, hooks (committed on purpose)
src/Seance.Core/       domain, security, catalogue, GitHub auditor, verification, preflight, planner, bundle
src/Seance.Api/        Minimal API + wwwroot UI
src/Seance.Mcp/        MCP server
tests/Seance.Tests/    xUnit, fully offline (fake DNS, HTTP and GitHub)
deploy/                template.yaml (SAM, default), apprunner.yaml (existing App Runner customers), deploy.sh
Dockerfile             multi-stage, chiseled, non-root
```

## License

MIT. See [LICENSE](LICENSE). Skills, workflows and mods belong to their authors at [skillsmith.tech](https://skillsmith.tech/) and [arm-pz/caffeinity-skills](https://github.com/arm-pz/caffeinity-skills). Seance links to them and does not copy them.
