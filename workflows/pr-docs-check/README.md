# pr-docs-check

Shared [gh-aw](https://github.github.com/gh-aw/) (`v1.4.8+`) workflow that analyzes merged source pull requests and opens or refreshes fork-backed documentation pull requests (ready for review by default, or draft when `create-as-drafts: true`), automatically tagging and requesting review from the engineer who created the source PR. Originally built in [dotnet/aspnetcore](https://github.com/dotnet/aspnetcore/blob/main/.github/workflows/pr-docs-check.md) and generalized here per [dotnet/aspnetcore#70321](https://github.com/dotnet/aspnetcore/issues/70321), so every consuming repository uses one reviewed definition.

## How it works

```mermaid
flowchart LR
    cron["schedule (consumer)"] --> orch["pr-docs-check-orchestrator.yml<br>(reusable, no agent, GITHUB_TOKEN only)"]
    orch -- "workflow_dispatch pr_number" --> worker["consumer pr-docs-check.md<br>(thin wrapper)"]
    worker -- "imports" --> core["pr-docs-check.md<br>(this shared component)"]
    core --> ctx["docs_context: trusted preflight,<br>version + existing-draft lookup"]
    ctx --> agent["agent: sandboxed analysis + docs edits"]
    agent --> so["safe_outputs: validated draft PR<br>in docs repo via automation fork"]
    so --> notify["notify_source_pr: outcome comment<br>on the source PR"]
```

A [polling orchestrator](../../.github/workflows/pr-docs-check-orchestrator.yml) finds pull requests merged into the source branch and dispatches the worker, following recommended workflow trigger practices and the `holistic-review-orchestrator` pattern used in dotnet/runtime.

The orchestrator treats a pull request as handled when it carries the worker's outcome comment (`<!-- <marker-id> -->`) posted by `github-actions[bot]`, or when a worker run for it within the lookback window (7 days by default) is in flight, succeeded, or failed `max-attempts` times. Use the orchestrator's `pr-numbers` input, or dispatch the worker directly, to retry; raise `lookback_hours` once to catch up after a longer outage.

## Contents

| Path | Purpose |
|---|---|
| `pr-docs-check.md` | Shared gh-aw component (no `on:`). Typed `import-schema` contract, trusted jobs, safe outputs, and the generic prompt. |
| `scripts/` | .NET 10 C# file-based app helpers checked out at the pinned `helpers-ref` by trusted jobs: preflight, existing-PR lookup, version resolution, outcome validation, and author attribution/reviewer tagging. `Lib/Config.cs` reads consumer identities from `PR_DOCS_CHECK_*` environment variables set by the component. |
| `tests/` | C# file-based test suite (`Tests.cs`) plus a compile fixture consumer. Run by [`pr-docs-check-tests.yml`](../../.github/workflows/pr-docs-check-tests.yml). |
| [`../../.github/workflows/pr-docs-check-orchestrator.yml`](../../.github/workflows/pr-docs-check-orchestrator.yml) | Reusable `workflow_call` orchestrator. It must live in `.github/workflows` to be callable. |

## Adopting it in a repository

A consumer needs two files in `.github/workflows/`. Use one arcade-skills commit SHA for all three pins (the import `@ref`, `helpers-ref`, and the orchestrator `uses:`).

**`pr-docs-check.md`**: the runner wrapper. Keep `run-name` ending with `#<pr_number>` (the orchestrator parses it) and `bots: [github-actions]` (the orchestrator dispatches with `GITHUB_TOKEN`).

```markdown
---
name: "PR Documentation Check"
run-name: "PR Documentation Check #${{ github.event.inputs.pr_number }}"
max-turns: 50
timeout-minutes: 20
on:
  workflow_dispatch:
    inputs:
      pr_number: { description: "Pull request number to analyze", required: true, type: string }
      existing_draft: { description: "skip or refresh an existing draft", required: true, type: choice, default: skip, options: [skip, refresh] }
  roles: [admin, maintainer, write]
  bots: [github-actions]
  reaction: none
  status-comment: false
if: ${{ github.repository == 'dotnet/aspnetcore' }}
permissions: { contents: read, issues: read, pull-requests: read, copilot-requests: none }
concurrency:
  group: "pr-docs-check-${{ inputs.pr_number }}"
  cancel-in-progress: false
  job-discriminator: ${{ github.run_id }}
imports:
  - uses: dotnet/arcade-skills/workflows/pr-docs-check/pr-docs-check.md@<sha>
    with:
      source-repository: dotnet/aspnetcore
      product-name: ASP.NET Core
      docs-owner: dotnet
      docs-repository-name: AspNetCore.Docs
      docs-head-repository-name: AspNetCore.Docs.Automation
      docs-content-root: aspnetcore
      docs-branch-prefix: docs/aspnetcore-pr-
      create-as-drafts: true
      marker-id: aspnetcore-pr-docs-check
      docs-app-client-id: ${{ secrets.ASPNETCORE_DOCS_BOT_CLIENT_ID }}
      docs-app-private-key: ${{ secrets.ASPNETCORE_DOCS_BOT_PRIVATE_KEY }}
      docs-fork-app-client-id: ${{ secrets.ASPNETCORE_DOCS_FORK_BOT_CLIENT_ID }}
      docs-fork-app-private-key: ${{ secrets.ASPNETCORE_DOCS_FORK_BOT_PRIVATE_KEY }}
      main-version: "12.0"
      docs-moniker-prefix: aspnetcore-
      migration-directory: aspnetcore/migration/{previous_compact}-to-{version_compact}
      breaking-changes-directory: aspnetcore/breaking-changes/{major}
      release-notes-directory: aspnetcore/release-notes/aspnetcore-{major}
      helpers-ref: "<sha>"
engine: copilot
---

Optional product-specific guidance for the agent, appended after the shared prompt.
```

**`pr-docs-check-orchestrator.yml`**: the scheduled caller. `marker-id` must match the wrapper.

```yaml
name: PR docs check orchestrator
on:
  schedule:
    - cron: '17,47 * * * *'
  workflow_dispatch:
    inputs:
      pr_numbers: { description: 'Merged PR numbers to dispatch regardless of prior outcomes', required: false, type: string }
      dry_run: { description: 'Report without dispatching', required: false, type: boolean, default: false }
      lookback_hours: { description: 'Raise to catch up after an outage', required: false, type: number, default: 168 }
permissions: {}
concurrency:
  group: pr-docs-check-orchestrator
  cancel-in-progress: false
jobs:
  orchestrate:
    if: ${{ github.repository == 'dotnet/aspnetcore' }}
    permissions: { actions: write, contents: read, issues: read, pull-requests: read }
    uses: dotnet/arcade-skills/.github/workflows/pr-docs-check-orchestrator.yml@<sha>
    with:
      marker-id: aspnetcore-pr-docs-check
      pr-numbers: ${{ inputs.pr_numbers || '' }}
      dry-run: ${{ inputs.dry_run || false }}
      lookback-hours: ${{ fromJSON(inputs.lookback_hours || '168') }}
```

Then:

1. Set the version inputs when the defaults don't fit: `main-version` (default `12.0`, bump yearly), `docs-moniker-prefix`, and the `*-directory` templates, which support `{version}`, `{version_compact}`, `{previous_version}`, `{previous_compact}`, and `{major}`.
2. Run `gh aw compile pr-docs-check --strict`. The remote import is cached under `.github/aw/imports/`.
3. Validate before relying on the schedule: dispatch the runner manually for one merged PR, then run the orchestrator with `dry_run: true`.

### Import inputs

| Input | Required | Example (aspnetcore) |
|---|---|---|
| `source-repository` | yes | `dotnet/aspnetcore` (must be lowercase; gh-aw requires it) |
| `source-base-branch` | no (`main`) | `main` |
| `product-name` | yes | `ASP.NET Core` |
| `docs-owner` | yes | `dotnet` (use the exact casing GitHub shows; it is compared with PR URLs) |
| `docs-repository-name` | yes | `AspNetCore.Docs` |
| `docs-head-repository-name` | yes | `AspNetCore.Docs.Automation` |
| `docs-base-branch` | no (`main`) | `main` |
| `docs-content-root` | yes | `aspnetcore` (the only folder the agent may change) |
| `docs-branch-prefix` | yes | `docs/aspnetcore-pr-` |
| `docs-title-prefix` | no (`[docs] `) | `[docs] ` |
| `docs-labels` | no (`[documentation]`) | `[documentation]` |
| `create-as-drafts` | no (`false`) | `true` (opt-in to draft PRs; defaults to ready-for-review PRs) |
| `marker-id` | yes | `aspnetcore-pr-docs-check` (keeps existing comment and description markers) |
| `docs-app-client-id` | yes | `${{ secrets.ASPNETCORE_DOCS_BOT_CLIENT_ID }}` (destination docs App: `Contents: read`, `Pull requests: write`) |
| `docs-app-private-key` | yes | `${{ secrets.ASPNETCORE_DOCS_BOT_PRIVATE_KEY }}` |
| `docs-fork-app-client-id` | yes | `${{ secrets.ASPNETCORE_DOCS_FORK_BOT_CLIENT_ID }}` (automation fork App: `Contents: write` on fork only) |
| `docs-fork-app-private-key` | yes | `${{ secrets.ASPNETCORE_DOCS_FORK_BOT_PRIVATE_KEY }}` |
| `main-version` | no (`12.0`) | `12.0`; must be one major above the highest `release/*` branch |
| `release-branch-pattern` | no (`^release/(?<version>[0-9]+\.0)$`) | default |
| `milestone-version-pattern` | no (`^(?<version>[0-9]+\.0)(?:\b\|[- ].*)`) | default |
| `docs-moniker-prefix` | no (empty, no moniker guidance) | `aspnetcore-` |
| `migration-directory` | no (empty, follow docs repo conventions) | `aspnetcore/migration/{previous_compact}-to-{version_compact}` |
| `breaking-changes-directory` | no (empty) | `aspnetcore/breaking-changes/{major}` |
| `release-notes-directory` | no (empty) | `aspnetcore/release-notes/aspnetcore-{major}` |
| `helpers-repository` | no (`dotnet/arcade-skills`) | must match the import's repository |
| `helpers-ref` | yes | must match the import's `@ref` |
| `runs-on` | no (`ubuntu-latest`) | `ubuntu-26.04` |

### Least-privilege GitHub App setup

To avoid granting `Contents: write` on the destination docs repository (such as `dotnet/docs`), configure two GitHub Apps:

1. **Destination docs App** (`docs-app-client-id` / `docs-app-private-key`): installed only on `<docs-owner>/<docs-repository-name>` with `Contents: read` and `Pull requests: write`. It never receives `Contents: write`.
2. **Automation fork App** (`docs-fork-app-client-id` / `docs-fork-app-private-key`): installed only on `<docs-owner>/<docs-head-repository-name>` with `Contents: write`. It is never installed on the destination docs repository.

## Updating consumers

gh-aw resolves remote imports at compile time and inlines them into each consumer's `.lock.yml`. A change here reaches a consumer only after it bumps the three pinned SHAs and recompiles with `gh aw compile --strict` (`gh-aw` `v1.4.8+`). That step can be automated with a scheduled update workflow later.

## Local testing

```bash
cd workflows/pr-docs-check/tests
dotnet run Tests.cs
```
