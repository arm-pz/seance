# Seance: Product

Seance is a **Pre-Ship Autopsy Room**. A developer points it at a public GitHub repo, or at a live site they own, and gets a diagnosis plus a **dynamic execution graph** of the SkillSmith skills that would fix what it found.

Seance diagnoses and plans. It does **not** remediate. Every fix is routed back to the SkillSmith ecosystem:

- https://skillsmith.tech/ (catalogue, workflows, evidence runs)
- https://github.com/arm-pz/caffeinity-skills (skills, workflow agents, plugin marketplace)
- https://github.com/arm-pz/pr-graph (review, fix and merge-gate workflow for PRs)

Hackathon: Kiroween 2026 ("Frankenstein" category: .NET + AWS + Kiro + MCP stitched together). Deadline: **Dec 4, 2026**.

## Users
- Solo developers and small teams about to ship a repo, skill, plugin or site.
- Kiro users who want a drop-in `/.kiro` bundle (MCP config, remediation spec, steering, hook).

## Core promises
1. **Zero signup** for public repo autopsy.
2. **Ownership-verified** live URL scanning only (DNS TXT or `/.well-known` file). Never scan a site the user has not proven they own.
3. **Live data, never vendored.** Skill, workflow and mod counts and names come from SkillSmith at runtime. This repo contains no copies of `SKILL.md` files and no hardcoded totals.
4. **Honest verdicts.** A check that could not run is reported as `Inconclusive`, never `Pass`. This mirrors SkillSmith's own philosophy.
5. **Every graph node deep-links** to its `skillsmith.tech` page and carries a copy-paste install command.

## Out of scope
- Running skills or building a workflow runtime in C#. Seance plans, validates and compiles graphs only.
- Fixing code, opening PRs, or merging.
- Accounts, billing, persistent user data beyond short-lived verification tokens.

## Success criteria for the demo
- Paste a repo, see a vitality score and findings in under 10 seconds.
- See a pruned DAG; click a node to see its SkillSmith URL, artifact contract and install command.
- Toggle nodes, export a `.zip`, drop it into a project, and have Kiro pick up the MCP server, steering, spec and hook.
