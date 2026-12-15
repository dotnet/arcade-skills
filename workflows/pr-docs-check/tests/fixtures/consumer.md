---
# Compile-only fixture consumer used by .github/workflows/pr-docs-check-tests.yml. CI copies the
# shared component to .github/workflows/shared/pr-docs-check-core.md in a scratch repository.
name: "PR Documentation Check (fixture)"
run-name: "PR Documentation Check #${{ github.event.inputs.pr_number }}"
max-turns: 50
timeout-minutes: 20

on:
  workflow_dispatch:
    inputs:
      pr_number:
        description: "Pull request number to analyze"
        required: true
        type: string
      existing_draft:
        description: "Skip or refresh an existing draft"
        required: true
        type: choice
        default: skip
        options:
          - skip
          - refresh
  roles: [admin, maintainer, write]
  bots: [github-actions]
  reaction: none
  status-comment: false

if: ${{ github.repository == 'contoso/product' }}

permissions:
  contents: read
  issues: read
  pull-requests: read
  copilot-requests: none

concurrency:
  group: "pr-docs-check-${{ inputs.pr_number }}"
  cancel-in-progress: false
  job-discriminator: ${{ github.run_id }}

imports:
  - uses: shared/pr-docs-check-core.md
    with:
      source-repository: contoso/product
      product-name: Contoso Product
      docs-owner: contoso
      docs-repository-name: product-docs
      docs-head-repository-name: product-docs-automation
      docs-content-root: docs
      docs-branch-prefix: docs/product-pr-
      create-as-drafts: false
      marker-id: product-pr-docs-check
      docs-app-client-id: ${{ secrets.PRODUCT_DOCS_BOT_CLIENT_ID }}
      docs-app-private-key: ${{ secrets.PRODUCT_DOCS_BOT_PRIVATE_KEY }}
      docs-fork-app-client-id: ${{ secrets.PRODUCT_DOCS_FORK_BOT_CLIENT_ID }}
      docs-fork-app-private-key: ${{ secrets.PRODUCT_DOCS_FORK_BOT_PRIVATE_KEY }}
      docs-moniker-prefix: product-
      migration-directory: docs/migration/{previous_compact}-to-{version_compact}
      breaking-changes-directory: docs/breaking-changes/{major}
      release-notes-directory: docs/release-notes/product-{major}
      helpers-ref: "0000000000000000000000000000000000000000"

engine: copilot
---

## Contoso guidance

- The table of contents is `docs/toc.yml`.
