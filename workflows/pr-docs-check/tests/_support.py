"""Test bootstrap: expose scripts/ on sys.path and configure the aspnetcore example consumer.

Import this module before any helper module.
"""

import os
import sys
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
SCRIPTS = ROOT / "scripts"
CORE_WORKFLOW = ROOT / "pr-docs-check.md"
FIXTURE_WRAPPER = ROOT / "tests" / "fixtures" / "consumer.md"

ASPNETCORE = {
    "PR_DOCS_CHECK_SOURCE_REPOSITORY": "dotnet/aspnetcore",
    "PR_DOCS_CHECK_SOURCE_BASE_BRANCH": "main",
    "PR_DOCS_CHECK_DOCS_REPOSITORY": "dotnet/AspNetCore.Docs",
    "PR_DOCS_CHECK_DOCS_HEAD_REPOSITORY": "dotnet/AspNetCore.Docs.Automation",
    "PR_DOCS_CHECK_DOCS_BASE_BRANCH": "main",
    "PR_DOCS_CHECK_DOCS_BRANCH_PREFIX": "docs/aspnetcore-pr-",
}

if str(SCRIPTS) not in sys.path:
    sys.path.insert(0, str(SCRIPTS))
os.environ.update(ASPNETCORE)
