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
| `docs-app-client-id` | yes | `${{ secrets.ASPNETCORE_DOCS_BOT_CLIENT_ID }}` (docs App installed on both destination and fork repos: `Contents: write`, `Pull requests: write` while `gh-aw` omits `maintainer_can_modify: false`) |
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

### Author and reviewer notifications

When a documentation PR is created or updated, the post-publish step `@mentions` both the human source PR author and the human approving reviewer(s) (falling back to the human merger if no formal approval review exists) in a managed section of the docs PR description. Formal review requests (`requested_reviewers`) and assignments (`assignees`) are attempted individually per user on a best-effort basis — GitHub requires write/triage access on the destination docs repository, so if a community contributor cannot be requested or assigned, the `@mention` is kept, a warning is logged, and the maintainer reviewer is still formally requested and assigned.

### Automation fork sync and GitHub App setup

For new docs PRs, `safe_outputs` checks that the docs base commit recorded before the agent ran is an ancestor of the current docs base branch in its local checkout. If the shallow checkout already has that ancestry, there is no extra fetch. Otherwise, the workflow deepens only the docs base branch by up to 500 additional generations so gh-aw can apply the bundle and replay only the agent's commits. If ancestry is still missing (for example after a force-push), the run stops before publishing; rerun it against the current docs base. Existing-PR updates and no-op runs do not use this recovery.

Before pushing to the automation fork, `safe_outputs` runs a best-effort `POST /repos/<docs-owner>/<docs-head-repository-name>/merge-upstream` call to keep the fork's `docs-base-branch` synced with upstream. Note that if upstream modified `.github/workflows/**`, syncing via an App token without `Workflows: write` logs a warning and requires a manual **Sync fork** (or granting `Workflows: write` on the fork-only App).

In `gh-aw` `v1.4.8`, `pulls.create` omits `maintainer_can_modify: false`, so GitHub requires the PR-creating token (`docs-token`) to have `Contents: write` on the head fork to grant `fork_collab`. As a temporary workaround until `gh-aw` supports `maintainer_can_modify: false` with split tokens, `safe_outputs` mints `docs-token` for both `<docs-repository-name>` and `<docs-head-repository-name>` with `Contents: write` and `Pull requests: write` — consumers must ensure the App behind `docs-app-client-id` is installed on both repositories with `Contents: write` approved. Once `gh-aw` fixes `fork_collab`, `docs-token` can return to strict two-App isolation (`Contents: read` + `Pull requests: write` on `<docs-repository-name>` only, and `Contents: write` on `<docs-head-repository-name>` only).

## Updating consumers

gh-aw resolves remote imports at compile time and inlines them into each consumer's `.lock.yml`. A change here reaches a consumer only after it bumps the three pinned SHAs and recompiles with `gh aw compile --strict` (`gh-aw` `v1.4.8+`). That step can be automated with a scheduled update workflow later.

## Local testing

```bash
cd workflows/pr-docs-check/tests
dotnet run Tests.cs
```
