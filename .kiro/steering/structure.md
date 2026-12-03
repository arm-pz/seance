# Seance: Repository Structure

```
/
├── .kiro/
│   ├── steering/           product.md, tech.md, structure.md
│   ├── specs/seance-autopsy/   requirements.md, design.md, tasks.md
│   └── hooks/              pre-ship-autopsy.kiro.hook, sync-skillsmith-steering.kiro.hook (+ .json IDE 1.0 form)
├── src/
│   ├── Seance.Core/        domain, SsrfGuard, auditors, scanner, catalog client, planner, bundle compiler
│   ├── Seance.Api/         Minimal API + wwwroot SPA (one deployable)
│   └── Seance.Mcp/         MCP server (stdio + HTTP/SSE) wrapping Core
├── tests/Seance.Tests/     xUnit
├── deploy/                 template.yaml (SAM: Lambda + HTTP API + DynamoDB), deploy.sh, apprunner.yaml (existing App Runner customers)
├── Dockerfile              multi-stage, chiseled, non-root; builds Api
├── docs/screenshots/       README images
├── Seance.sln
├── LICENSE                 MIT
└── README.md               architecture diagram, AWS steps, demo script
```

## Seance.Core layout
```
Domain/        AutopsyReport, Finding, Severity, GraphNode, GraphEdge, ExecutionGraph, ArtifactContract
Security/      ISsrfGuard, SsrfGuard, SafeHttpFetcher, IpRanges
Catalog/       ISkillSmithCatalog, SkillSmithCatalog, CatalogSnapshot, parsers
Github/        GitHubClient, RepoAuditor, PrChainDetector, check classes (one per check)
Verification/  IOwnershipVerifier, OwnershipVerifier, ITokenStore, InMemoryTokenStore, DynamoTokenStore
Preflight/     UrlPreflightScanner, check classes
Planning/      IDynamicGraphPlanner, DynamicGraphPlanner, GraphValidator
Bundle/        IKiroBundleCompiler, KiroBundleCompiler, templates (string builders, not vendored skills)
```

## Rules
- Dependencies point inward: Api and Mcp reference Core. Core references neither.
- One check per class implementing `IAutopsyCheck`, registered by DI, so adding a check never touches the auditor.
- Endpoint handlers stay under about 20 lines; logic lives in Core.
- `.kiro/` is committed and must never appear in `.gitignore`. `bin/`, `obj/`, `*.user` are ignored.
- No file under the repo may contain a copy of a SkillSmith `SKILL.md`. Test fixtures live in `tests/Seance.Tests/Fixtures/` and are synthetic.
- The `.kiro` bundle templates are the only generator of `.kiro` content for end users. The repo's own `.kiro/` is authored by hand.
