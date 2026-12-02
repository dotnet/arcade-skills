import _support  # noqa: F401  (must precede helper imports)
import json
import os
import re
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import config
from find_existing_draft import find_existing_draft
from prepare_run import resolve_request
from resolve_target_version import DEFAULT_POLICY, VersionResolutionError, policy_from_environment, resolve_target_version
from validate_outcome import OutcomeValidationError, _validate_docs_pr_topology


REPOSITORY_ROOT = _support.ROOT.parents[1]
ORCHESTRATOR = REPOSITORY_ROOT / ".github" / "workflows" / "pr-docs-check-orchestrator.yml"
RUNTIME = {
    **_support.ASPNETCORE,
    "PR_DOCS_CHECK_SOURCE_REPOSITORY": "dotnet/runtime",
    "PR_DOCS_CHECK_DOCS_REPOSITORY": "dotnet/docs",
    "PR_DOCS_CHECK_DOCS_HEAD_REPOSITORY": "dotnet/docs-automation",
    "PR_DOCS_CHECK_DOCS_BRANCH_PREFIX": "docs/runtime-pr-",
}


def docs_pull(number, repository, head_repository, branch):
    return {
        "number": number, "state": "open", "draft": True, "user": {"login": "docs-bot[bot]"},
        "html_url": f"https://github.com/{repository}/pull/{number}",
        "base": {"ref": "main", "repo": {"full_name": repository}},
        "head": {"ref": branch, "sha": "a" * 40, "repo": {"full_name": head_repository}},
    }


class ConfigurationTests(unittest.TestCase):
    def test_missing_or_unsafe_configuration_is_rejected(self):
        for variable, value in (
            ("PR_DOCS_CHECK_DOCS_REPOSITORY", ""),
            ("PR_DOCS_CHECK_DOCS_REPOSITORY", "dotnet"),
            ("PR_DOCS_CHECK_SOURCE_REPOSITORY", "dotnet/aspnetcore;rm"),
            ("PR_DOCS_CHECK_DOCS_BRANCH_PREFIX", "docs/../main"),
            ("PR_DOCS_CHECK_DOCS_BRANCH_PREFIX", "docs/[a-z]"),
        ):
            with self.subTest(variable=variable, value=value), patch.dict(os.environ, {variable: value}):
                with self.assertRaises(ValueError):
                    config.load()

    def test_branch_prefix_is_matched_literally(self):
        with patch.dict(os.environ, {"PR_DOCS_CHECK_DOCS_BRANCH_PREFIX": "docs/app.net-pr-"}):
            pattern = config.load().docs_branch(42)
        self.assertTrue(pattern.fullmatch("docs/app.net-pr-42"))
        self.assertTrue(pattern.fullmatch("docs/app.net-pr-42-abc123"))
        self.assertIsNone(pattern.fullmatch("docs/appXnet-pr-42"))
        self.assertIsNone(pattern.fullmatch("docs/app.net-pr-420"))

    def test_other_consumer_identities_drive_recognition_and_validation(self):
        with patch.dict(os.environ, RUNTIME):
            pull = docs_pull(9, "dotnet/docs", "dotnet/docs-automation", "docs/runtime-pr-42")
            draft = find_existing_draft([pull], "dotnet/runtime", 42, "dotnet/docs", "dotnet/docs-automation", "docs-bot[bot]")
            self.assertTrue(draft["found"])
            self.assertEqual(
                "https://github.com/dotnet/docs/pull/9", _validate_docs_pr_topology(pull, 9, "dotnet/runtime", 42),
            )
            for field, value in (
                ("head", {**pull["head"], "ref": "docs/aspnetcore-pr-42"}),
                ("head", {**pull["head"], "repo": {"full_name": "dotnet/AspNetCore.Docs.Automation"}}),
                ("html_url", "https://github.com/dotnet/AspNetCore.Docs/pull/9"),
            ):
                with self.subTest(field=field, value=value):
                    with self.assertRaises(OutcomeValidationError):
                        _validate_docs_pr_topology({**pull, field: value}, 9, "dotnet/runtime", 42)


class RequestTests(unittest.TestCase):
    def test_source_repository_matching_is_case_insensitive(self):
        from prepare_context import source_preflight
        from test_prepare_context import pull_request

        with patch.dict(os.environ, {"PR_DOCS_CHECK_SOURCE_REPOSITORY": "deaglegross/aspnetcore"}):
            self.assertEqual(
                ("DeagleGross/aspnetcore", "42", "skip"),
                resolve_request("workflow_dispatch", {"inputs": {"pr_number": "42"}}, "DeagleGross/aspnetcore"),
            )
            pr = pull_request()
            pr["base"]["repo"]["full_name"] = "DeagleGross/aspnetcore"
            self.assertEqual("eligible", source_preflight("DeagleGross/aspnetcore", "42", pr)["status"])
            with self.assertRaises(ValueError):
                resolve_request("workflow_dispatch", {"inputs": {"pr_number": "42"}}, "DeagleGross/aspnetcore2")

    def test_only_workflow_dispatch_in_the_configured_repository_is_accepted(self):
        self.assertEqual(
            ("dotnet/aspnetcore", "42", "skip"),
            resolve_request("workflow_dispatch", {"inputs": {"pr_number": "42"}}, "dotnet/aspnetcore"),
        )
        self.assertEqual(
            ("dotnet/aspnetcore", "42", "refresh"),
            resolve_request(
                "workflow_dispatch", {"inputs": {"pr_number": "42", "existing_draft": "refresh"}}, "dotnet/aspnetcore",
            ),
        )
        merged = {"action": "closed", "pull_request": {"number": 42, "merged": True, "base": {"ref": "main"}}}
        for event_name, event, repository in (
            ("pull_request_target", merged, "dotnet/aspnetcore"),
            ("pull_request", merged, "dotnet/aspnetcore"),
            ("workflow_dispatch", {"inputs": {"pr_number": "42"}}, "contributor/aspnetcore"),
            ("workflow_dispatch", {"inputs": {"pr_number": "0"}}, "dotnet/aspnetcore"),
            ("workflow_dispatch", {"inputs": {"pr_number": "42", "existing_draft": "replace"}}, "dotnet/aspnetcore"),
        ):
            with self.subTest(event_name=event_name, event=event, repository=repository):
                with self.assertRaises(ValueError):
                    resolve_request(event_name, event, repository)


def frontmatter_scalars(text: str, indent: str) -> dict[str, str]:
    values = {}
    for key, value in re.findall(rf"(?m)^{indent}([a-z-]+): (.+)$", text):
        values[key] = value[1:-1] if value[:1] in "'\"" and value[-1:] == value[:1] else value
    return values


class VersionPolicyTests(unittest.TestCase):
    def resolve(self, environ, base="main", branches=("release/10.0", "release/11.0")):
        with patch.dict(os.environ, environ):
            return resolve_target_version(policy_from_environment(), {"base": {"ref": base}}, list(branches))

    def test_wrapper_inputs_produce_configured_placement(self):
        inputs = frontmatter_scalars(_support.FIXTURE_WRAPPER.read_text(encoding="utf-8"), " {6}")
        environ = {
            f"PR_DOCS_CHECK_{key.upper()}": inputs[key.replace("_", "-")]
            for key in DEFAULT_POLICY if key.replace("_", "-") in inputs
        }
        result = self.resolve(environ)
        self.assertEqual(">= product-12.0", result["docs_moniker_range"])
        self.assertEqual("docs/migration/110-to-120", result["migration_directory"])
        self.assertEqual("docs/breaking-changes/12", result["breaking_changes_directory"])
        self.assertEqual("docs/release-notes/product-12", result["release_notes_directory"])

    def test_python_defaults_match_import_schema_defaults(self):
        schema = _support.CORE_WORKFLOW.read_text(encoding="utf-8").split("\nenv:\n", 1)[0]
        for key, default in DEFAULT_POLICY.items():
            with self.subTest(key=key):
                block = re.split(r"\n  (?=\S)", schema.split(f"\n  {key.replace('_', '-')}:\n", 1)[1], maxsplit=1)[0]
                self.assertEqual(default, frontmatter_scalars("\n" + block, " {4}")["default"])

    def test_unconfigured_moniker_and_directories_are_empty(self):
        result = self.resolve({})
        self.assertEqual("12.0", result["target_version"])
        for key in ("docs_moniker", "docs_moniker_range", "migration_directory", "release_notes_directory"):
            self.assertEqual("", result[key], key)

    def test_configured_source_branch_resolves_to_main_version(self):
        self.assertEqual("12.0", self.resolve({"PR_DOCS_CHECK_SOURCE_BASE_BRANCH": "master"}, "master")["target_version"])
        with self.assertRaisesRegex(VersionResolutionError, "Unsupported pull request base branch"):
            self.resolve({"PR_DOCS_CHECK_SOURCE_BASE_BRANCH": "master"}, "main")

    def test_invalid_templates_and_patterns_are_rejected(self):
        for environ in (
            {"PR_DOCS_CHECK_MIGRATION_DIRECTORY": "docs/{unknown}"},
            {"PR_DOCS_CHECK_MIGRATION_DIRECTORY": "/abs/{major}"},
            {"PR_DOCS_CHECK_MIGRATION_DIRECTORY": "docs/../{major}"},
            {"PR_DOCS_CHECK_MIGRATION_DIRECTORY": "docs/{0}"},
            {"PR_DOCS_CHECK_RELEASE_BRANCH_PATTERN": "^release/([0-9]+)$"},
            {"PR_DOCS_CHECK_RELEASE_BRANCH_PATTERN": "^release/(?P<version>[0-9]+"},
            {"PR_DOCS_CHECK_MAIN_VERSION": "13.0"},
        ):
            with self.subTest(environ=environ), self.assertRaises(VersionResolutionError):
                self.resolve(environ)


class WorkflowPolicyTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.core = _support.CORE_WORKFLOW.read_text(encoding="utf-8")
        cls.wrapper = _support.FIXTURE_WRAPPER.read_text(encoding="utf-8")
        cls.orchestrator = ORCHESTRATOR.read_text(encoding="utf-8")
        cls.core_frontmatter = cls.core.split("\n---\n", 1)[0]

    def test_no_pull_request_event_triggers(self):
        for name, text in (("core", self.core), ("wrapper", self.wrapper), ("orchestrator", self.orchestrator)):
            with self.subTest(name=name):
                self.assertNotRegex(text, r"(?m)^\s+pull_request(?:_target)?:")
        self.assertNotRegex(self.core_frontmatter, r"(?m)^on:")
        wrapper_on = self.wrapper.split("\non:\n", 1)[1].split("\n\n", 1)[0]
        self.assertEqual(["workflow_dispatch"], re.findall(r"(?m)^  ([a-z_]+):\s*$", wrapper_on))

    def test_helpers_come_from_the_pinned_shared_revision_without_credentials(self):
        checkouts = re.findall(r"uses: actions/checkout@\S+\n((?:\s+.+\n)+?)(?=\s+- name:|\S)", self.core_frontmatter)
        helper_checkouts = [block for block in checkouts if "sparse-checkout: workflows/pr-docs-check/scripts" in block]
        self.assertEqual(3, len(helper_checkouts))
        for block in helper_checkouts:
            self.assertIn('repository: "${{ github.aw.import-inputs.helpers-repository }}"', block)
            self.assertIn('ref: "${{ github.aw.import-inputs.helpers-ref }}"', block)
            self.assertIn("persist-credentials: false", block)
        configured = "\n".join(
            line for line in self.core_frontmatter.splitlines()
            if not line.lstrip().startswith(("#", "description:"))
        )
        self.assertNotIn("aspnetcore", configured.lower())
        self.assertNotIn("AspNetCore", self.core.split("\n---\n", 1)[1])

    def test_documentation_writes_stay_drafted_and_scoped(self):
        for safe_output in ("create-pull-request:", "push-to-pull-request-branch:"):
            block = self.core_frontmatter.split(f"\n  {safe_output}\n", 1)[1].split("\n  jobs:\n", 1)[0]
            block = block.split("\n  push-to-pull-request-branch:\n", 1)[0]
            with self.subTest(safe_output=safe_output):
                self.assertIn("protected-files: blocked", block)
                self.assertIn('- "${{ github.aw.import-inputs.docs-content-root }}/**"', block)
        self.assertIn("draft: true", self.core_frontmatter)
        self.assertIn("min-integrity: merged", self.core_frontmatter)

    def test_orchestrator_dispatches_the_wrapper_contract(self):
        self.assertIn("workflow_call:", self.orchestrator)
        self.assertIn("permissions: {}", self.orchestrator)
        self.assertIn('-f "inputs[pr_number]=${pr}"', self.orchestrator)
        self.assertIn('-f "inputs[existing_draft]=skip"', self.orchestrator)
        self.assertIn('capture("#(?<n>[0-9]+)$")', self.orchestrator)
        self.assertRegex(self.wrapper, r'(?m)^run-name: ".*#\$\{\{ github\.event\.inputs\.pr_number \}\}"$')
        self.assertIn("bots: [github-actions]", self.wrapper)
        self.assertIn('select(.user.login == "github-actions[bot]"', self.orchestrator)
        self.assertRegex(self.orchestrator, r"lookback-hours:\n(?:\s+.*\n)*?\s+default: 168\n")
        readme = (_support.ROOT / "README.md").read_text(encoding="utf-8")
        # workflow_dispatch passes number inputs as strings; workflow_call expects a number.
        self.assertIn("lookback-hours: ${{ fromJSON(inputs.lookback_hours || '168') }}", readme)

    def test_artifacts_survive_rerunning_failed_jobs(self):
        self.assertNotIn("run_attempt", self.core)
        uploads = re.findall(r"uses: actions/upload-artifact@\S+\n((?:\s+.+\n)+?)(?=\s*- name:|\S)", self.core)
        names = sorted(re.search(r"name: (\S+)", upload)[1] for upload in uploads)
        self.assertEqual(["pr-docs-check-context", "pr-docs-check-workspace"], names)
        for upload in uploads:
            self.assertIn("overwrite: true", upload)

    def test_notification_requires_successful_threat_detection(self):
        notify = self.core_frontmatter.split("    notify-source-pr:\n", 1)[1]
        first_step = notify.split("      steps:\n", 1)[1].split("        - name: ", 2)[1]
        self.assertTrue(first_step.startswith("Require successful threat detection"))
        self.assertIn("DETECTION_RESULT: ${{ needs.detection.result }}", first_step)
        self.assertIn("DETECTION_CONCLUSION: ${{ needs.detection.outputs.detection_conclusion }}", first_step)
        self.assertIn("DETECTION_SUCCESS: ${{ needs.detection.outputs.detection_success }}", first_step)
        self.assertIn('"${DETECTION_SUCCESS}" != "true"', first_step)
        self.assertIn('!= "success"', first_step)

    def test_orchestrator_discovery_pages_without_a_cap_and_defers_only_eligible_prs(self):
        self.assertNotIn("--limit", self.orchestrator)
        self.assertIn('"repos/${repo}/pulls"', self.orchestrator)
        loop = self.orchestrator.split('for pr in $(jq -r', 1)[1]
        self.assertLess(loop.index("outcome comment present"), loop.index("max-dispatch reached"))

    def test_orchestrator_run_parser_extracts_pull_request_numbers(self):
        jq = shutil.which("jq")
        if jq is None:
            self.skipTest("jq is required to execute the orchestrator filter.")
        program = re.search(r"jq -c '(\[ \.\[\] \| \.workflow_runs\[\].*?)'\)\"", self.orchestrator, re.S)[1]
        pages = [{"workflow_runs": [
            {"status": "completed", "conclusion": "success", "created_at": "t1", "display_title": "PR Documentation Check #42"},
            {"status": "in_progress", "conclusion": None, "created_at": "t2", "display_title": "PR Documentation Check #7"},
            {"status": "completed", "conclusion": "failure", "created_at": "t3", "display_title": "Merged: fix #12 in title"},
            {"status": "completed", "conclusion": "failure", "created_at": "t4", "display_title": "Some other title"},
            {"status": "completed", "conclusion": "failure", "created_at": "t5", "display_title": None},
        ]}]
        result = subprocess.run(
            [jq, "-c", program], input=json.dumps(pages), capture_output=True, text=True, check=True,
        )
        self.assertEqual(
            [
                {"status": "completed", "conclusion": "success", "created_at": "t1", "pr": 42},
                {"status": "in_progress", "conclusion": None, "created_at": "t2", "pr": 7},
            ],
            json.loads(result.stdout),
        )

    def test_orchestrator_ignores_runs_and_comments_from_before_the_merge(self):
        bash, jq = shutil.which("bash"), shutil.which("jq")
        if bash is None or jq is None or os.name == "nt":
            self.skipTest("Linux bash and jq are required to execute the orchestrator script.")
        script = self.orchestrator.split("        run: |\n", 1)[1]
        script = "\n".join(line.removeprefix("          ") for line in script.splitlines())
        marker = "<!-- aspnetcore-pr-docs-check -->"
        pulls = [
            {"number": 1, "user": {"login": "a"}, "merged_at": "2099-01-01T10:00:00Z", "updated_at": "2099-01-01T10:00:00Z"},
            {"number": 2, "user": {"login": "b"}, "merged_at": "2099-01-01T10:00:00Z", "updated_at": "2099-01-01T10:00:00Z"},
        ]
        runs = [{"workflow_runs": [
            {"status": "completed", "conclusion": "success", "created_at": "2099-01-01T09:00:00Z", "display_title": "PR Documentation Check #1"},
            {"status": "completed", "conclusion": "success", "created_at": "2099-01-01T11:00:00Z", "display_title": "PR Documentation Check #2"},
        ]}]
        comments = {
            "1": [[{"user": {"login": "github-actions[bot]"}, "created_at": "2099-01-01T09:05:00Z", "body": marker}]],
            "2": [[]],
        }
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            for name, payload in (("pulls", pulls), ("runs", runs), ("c1", comments["1"]), ("c2", comments["2"])):
                (root / f"{name}.json").write_text(json.dumps(payload))
            fake_gh = root / "gh"
            fake_gh.write_text(
                "#!/usr/bin/env bash\n"
                'args="$*"; jqf=""; prev=""\n'
                'for a in "$@"; do [ "$prev" = "--jq" ] && jqf="$a"; prev="$a"; done\n'
                'emit() { if [ -n "$jqf" ]; then jq -c "$jqf" "$1"; else cat "$1"; fi; }\n'
                'case "$args" in\n'
                f'  *"repos/o/r --jq .default_branch"*) echo main ;;\n'
                f'  *"/pulls "*) emit "{root.as_posix()}/pulls.json" ;;\n'
                f'  *"/runs"*) emit "{root.as_posix()}/runs.json" ;;\n'
                f'  *"issues/1/comments"*) emit "{root.as_posix()}/c1.json" ;;\n'
                f'  *"issues/2/comments"*) emit "{root.as_posix()}/c2.json" ;;\n'
                '  *) echo "unexpected gh $args" >&2; exit 1 ;;\n'
                "esac\n",
                newline="\n",
            )
            fake_gh.chmod(0o755)
            env = {
                **os.environ, "PATH": f"{root}{os.pathsep}{os.environ['PATH']}", "GITHUB_REPOSITORY": "o/r",
                "GITHUB_STEP_SUMMARY": str(root / "summary.md"), "GITHUB_RUN_ID": "1", "GITHUB_WORKFLOW_REF": "x",
                "WORKER": "w.lock.yml", "BASE_BRANCH": "main", "MARKER_ID": "aspnetcore-pr-docs-check",
                "LOOKBACK_HOURS": "1", "MAX_DISPATCH": "10", "MAX_ATTEMPTS": "2", "EXCLUDE_AUTHORS": "",
                "PR_NUMBERS": "", "DRY_RUN": "true",
            }
            result = subprocess.run([bash, "-c", script], env=env, capture_output=True, text=True)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIn("#1: would dispatch (dry run)", result.stdout)
        self.assertIn("#2: skipped (worker run succeeded)", result.stdout)


if __name__ == "__main__":
    unittest.main()
