#!/usr/bin/env python3
"""Resolve the product version and docs placement for a merged source pull request.

The version policy comes from the shared component's import inputs, exported as
PR_DOCS_CHECK_* environment variables, so consumers configure everything in one wrapper file.
"""

import argparse
import json
import os
import re
from pathlib import Path
from typing import Any, Sequence


class VersionResolutionError(ValueError):
    pass


# Defaults must match the import-schema defaults in pr-docs-check.md.
DEFAULT_POLICY = {
    "main_version": "12.0",
    "release_branch_pattern": r"^release/(?P<version>[0-9]+\.0)$",
    "milestone_version_pattern": r"^(?P<version>[0-9]+\.0)(?:\b|[- ].*)",
    "docs_moniker_prefix": "",
    "migration_directory": "",
    "breaking_changes_directory": "",
    "release_notes_directory": "",
}
REQUIRED = {"main_version", "release_branch_pattern", "milestone_version_pattern"}


def policy_from_environment(environ: dict[str, str] | None = None) -> dict[str, str]:
    environ = os.environ if environ is None else environ
    return {
        key: environ.get(f"PR_DOCS_CHECK_{key.upper()}") or default
        for key, default in DEFAULT_POLICY.items()
    }


def _load_json(path: Path) -> Any:
    try:
        return json.loads(path.read_text(encoding="utf-8"))
    except FileNotFoundError as error:
        raise VersionResolutionError(f"File not found: {path}.") from error
    except json.JSONDecodeError as error:
        raise VersionResolutionError(f"Invalid JSON in {path}: {error}.") from error


def _policy_value(policy: dict[str, Any], name: str) -> str:
    value = policy.get(name, "")
    if not isinstance(value, str) or (name in REQUIRED and not value):
        raise VersionResolutionError(f"Policy value {name} must be a non-empty string.")
    return value


def _pattern(policy: dict[str, Any], name: str, flags: int = 0) -> re.Pattern[str]:
    try:
        pattern = re.compile(_policy_value(policy, name), flags)
    except re.error as error:
        raise VersionResolutionError(f"Policy value {name} is not a valid regular expression: {error}.") from error
    if "version" not in pattern.groupindex:
        raise VersionResolutionError(f"Policy value {name} must define a named version group.")
    return pattern


def _directory(policy: dict[str, Any], name: str, placeholders: dict[str, str]) -> str:
    template = _policy_value(policy, name)
    if not template:
        return ""
    try:
        directory = template.format(**placeholders)
    except (KeyError, IndexError, ValueError) as error:
        raise VersionResolutionError(
            f"Policy value {name} may only use {sorted(placeholders)} placeholders."
        ) from error
    if directory.startswith("/") or ".." in directory.split("/"):
        raise VersionResolutionError(f"Policy value {name} must be a relative path inside the docs repository.")
    return directory


def _parse_version(value: str, field_name: str) -> tuple[int, int]:
    match = re.fullmatch(r"([0-9]+)\.([0-9]+)", value)
    if match is None:
        raise VersionResolutionError(f"{field_name} must be a major.minor version; received {value!r}.")
    return int(match.group(1)), int(match.group(2))


def _extract_branch_names(payload: Any) -> list[str]:
    if not isinstance(payload, list):
        raise VersionResolutionError("Release branch payload must be a JSON array.")

    names: list[str] = []
    for entry in payload:
        if isinstance(entry, str):
            name = entry
        elif isinstance(entry, dict) and isinstance(entry.get("name"), str):
            name = entry["name"]
        else:
            raise VersionResolutionError("Every release branch entry must be a string or an object with a name.")
        names.append(name)
    return names


def resolve_target_version(
    policy: dict[str, Any],
    pull_request: dict[str, Any],
    release_branches: Any,
    source_base_branch: str | None = None,
    docs_base_branch: str | None = None,
) -> dict[str, Any]:
    if source_base_branch is None or docs_base_branch is None:
        import config

        settings = config.load()
        source_base_branch = source_base_branch or settings.source_base_branch
        docs_base_branch = docs_base_branch or settings.docs_base_branch

    main_version = _policy_value(policy, "main_version")
    release_pattern = _pattern(policy, "release_branch_pattern")
    milestone_pattern = _pattern(policy, "milestone_version_pattern", re.IGNORECASE)
    moniker_prefix = _policy_value(policy, "docs_moniker_prefix")

    base = pull_request.get("base")
    base_ref = base.get("ref") if isinstance(base, dict) else None
    if not isinstance(base_ref, str) or not base_ref:
        raise VersionResolutionError("Pull request base.ref must be a non-empty string.")

    observed_versions: list[tuple[int, int]] = []
    observed_release_branches: list[str] = []
    for branch_name in _extract_branch_names(release_branches):
        match = release_pattern.fullmatch(branch_name)
        if match is None:
            continue
        observed_versions.append(_parse_version(match.group("version"), f"Version from {branch_name}"))
        observed_release_branches.append(branch_name)

    if not observed_versions:
        raise VersionResolutionError("No release branches matched the configured release-branch-pattern.")

    highest_release = max(observed_versions)
    configured_main = _parse_version(main_version, "main-version")
    expected_main = (highest_release[0] + 1, 0)
    if configured_main != expected_main:
        raise VersionResolutionError(
            f"Configured main-version {main_version} disagrees with the highest release branch "
            f"{highest_release[0]}.{highest_release[1]}; expected {expected_main[0]}.{expected_main[1]}."
        )

    if base_ref == source_base_branch:
        resolved = configured_main
        resolution = "configured_main_verified_by_release_branches"
    else:
        base_match = release_pattern.fullmatch(base_ref)
        if base_match is None:
            raise VersionResolutionError(f"Unsupported pull request base branch: {base_ref}.")
        resolved = _parse_version(base_match.group("version"), "Pull request base version")
        resolution = "source_release_branch"

    milestone = pull_request.get("milestone")
    milestone_title = milestone.get("title") if isinstance(milestone, dict) else None
    milestone_version: tuple[int, int] | None = None
    if isinstance(milestone_title, str) and milestone_title:
        milestone_match = milestone_pattern.match(milestone_title)
        if milestone_match is not None:
            version = milestone_match.group("version")
            milestone_version = _parse_version(version, "Milestone version")
            if milestone_version != resolved:
                raise VersionResolutionError(
                    f"Milestone {milestone_title!r} resolves to {version}, but base branch {base_ref!r} "
                    f"resolves to {resolved[0]}.{resolved[1]}."
                )

    version_text = f"{resolved[0]}.{resolved[1]}"
    previous_version = f"{resolved[0] - 1}.0"
    placeholders = {
        "version": version_text,
        "version_compact": version_text.replace(".", ""),
        "previous_version": previous_version,
        "previous_compact": previous_version.replace(".", ""),
        "major": str(resolved[0]),
    }
    return {
        "schema_version": 1,
        "source_pr_base": base_ref,
        "target_version": version_text,
        "previous_version": previous_version,
        "docs_moniker": f"{moniker_prefix}{version_text}" if moniker_prefix else "",
        "docs_moniker_range": f">= {moniker_prefix}{version_text}" if moniker_prefix else "",
        "docs_base_branch": docs_base_branch,
        "migration_directory": _directory(policy, "migration_directory", placeholders),
        "breaking_changes_directory": _directory(policy, "breaking_changes_directory", placeholders),
        "release_notes_directory": _directory(policy, "release_notes_directory", placeholders),
        "resolution": resolution,
        "configured_main_version": main_version,
        "highest_observed_release_version": f"{highest_release[0]}.{highest_release[1]}",
        "observed_release_branches": sorted(observed_release_branches),
        "milestone": milestone_title,
        "milestone_corroborated": milestone_version is not None,
    }


def main(argv: Sequence[str] | None = None) -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--pull-request", required=True, type=Path)
    parser.add_argument("--release-branches", required=True, type=Path)
    parser.add_argument("--output", required=True, type=Path)
    args = parser.parse_args(argv)

    try:
        result = resolve_target_version(
            policy_from_environment(),
            _load_json(args.pull_request),
            _load_json(args.release_branches),
        )
    except VersionResolutionError as error:
        print(f"::error::{error}")
        return 1

    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
