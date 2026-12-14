#!/usr/bin/env python3
"""Consumer configuration shared by every pr-docs-check helper.

The shared gh-aw component exports these environment variables from its typed
import-schema inputs, so helpers never hardcode a source or documentation repository.
"""

import os
import re
from dataclasses import dataclass
from typing import Any


REPOSITORY = re.compile(r"[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+")
BRANCH = re.compile(r"[A-Za-z0-9._/-]+")

ENVIRONMENT = {
    "source_repository": "PR_DOCS_CHECK_SOURCE_REPOSITORY",
    "source_base_branch": "PR_DOCS_CHECK_SOURCE_BASE_BRANCH",
    "docs_repository": "PR_DOCS_CHECK_DOCS_REPOSITORY",
    "docs_head_repository": "PR_DOCS_CHECK_DOCS_HEAD_REPOSITORY",
    "docs_base_branch": "PR_DOCS_CHECK_DOCS_BASE_BRANCH",
    "docs_branch_prefix": "PR_DOCS_CHECK_DOCS_BRANCH_PREFIX",
}


@dataclass(frozen=True)
class Config:
    source_repository: str
    source_base_branch: str
    docs_repository: str
    docs_head_repository: str
    docs_base_branch: str
    docs_branch_prefix: str

    def is_source_repository(self, repository: Any) -> bool:
        return isinstance(repository, str) and repository.lower() == self.source_repository.lower()

    def docs_branch(self, source_pr_number: int) -> re.Pattern[str]:
        return re.compile(rf"{re.escape(self.docs_branch_prefix)}{source_pr_number}(?:-[a-f0-9]+)?")

    def docs_pr_url(self) -> re.Pattern[str]:
        return re.compile(rf"^https://github\.com/{re.escape(self.docs_repository)}/pull/([1-9][0-9]*)$")


def load() -> Config:
    values = {}
    for field, variable in ENVIRONMENT.items():
        value = os.environ.get(variable, "")
        if not value:
            raise ValueError(f"Missing required configuration {variable}.")
        pattern = REPOSITORY if field.endswith("_repository") else BRANCH
        if not pattern.fullmatch(value) or ".." in value:
            raise ValueError(f"Invalid configuration {variable}: {value!r}.")
        values[field] = value
    return Config(**values)
