#!/usr/bin/env dotnet
#:include ../scripts/Lib/CliArgs.cs
#:include ../scripts/Lib/Config.cs
#:include ../scripts/Lib/GitHubApi.cs
#:include ../scripts/Lib/FindExistingDraft.cs
#:include ../scripts/Lib/AuthorBody.cs
#:include ../scripts/Lib/PrepareContext.cs
#:include ../scripts/Lib/PrepareRun.cs
#:include ../scripts/Lib/ResolveTargetVersion.cs
#:include ../scripts/Lib/ValidateOutcome.cs

using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ArcadeSkills.PrDocsCheck;

var passed = 0;
var failed = 0;

void Run(string name, Action test)
{
    try
    {
        test();
        passed++;
        Console.WriteLine($"  PASS  {name}");
    }
    catch (Exception ex)
    {
        failed++;
        Console.WriteLine($"  FAIL  {name}: {ex.Message}");
    }
}

void Assert(bool condition, string message)
{
    if (!condition)
        throw new Exception(message);
}

void AssertEqual<T>(T expected, T actual, string? label = null)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new Exception($"{label ?? "Value"} mismatch: expected '{expected}', got '{actual}'.");
}

void AssertThrows<TException>(Action action, string? messageSubstring = null) where TException : Exception
{
    try
    {
        action();
    }
    catch (TException ex)
    {
        if (messageSubstring is not null && !ex.Message.Contains(messageSubstring, StringComparison.OrdinalIgnoreCase))
            throw new Exception($"Expected exception containing '{messageSubstring}', got '{ex.Message}'.");
        return;
    }
    throw new Exception($"Expected {typeof(TException).Name} to be thrown.");
}

Config MakeConfig(bool createAsDrafts = true, string sourceRepo = "dotnet/aspnetcore",
    string docsRepo = "dotnet/AspNetCore.Docs", string headRepo = "dotnet/AspNetCore.Docs.Automation",
    string prefix = "docs/aspnetcore-pr-", string sourceBase = "main", string docsBase = "main")
    => new(sourceRepo, sourceBase, docsRepo, headRepo, docsBase, prefix, createAsDrafts);

Dictionary<string, string> BaseEnv(bool createAsDrafts = true) => new(StringComparer.Ordinal)
{
    ["PR_DOCS_CHECK_SOURCE_REPOSITORY"] = "dotnet/aspnetcore",
    ["PR_DOCS_CHECK_SOURCE_BASE_BRANCH"] = "main",
    ["PR_DOCS_CHECK_DOCS_REPOSITORY"] = "dotnet/AspNetCore.Docs",
    ["PR_DOCS_CHECK_DOCS_HEAD_REPOSITORY"] = "dotnet/AspNetCore.Docs.Automation",
    ["PR_DOCS_CHECK_DOCS_BASE_BRANCH"] = "main",
    ["PR_DOCS_CHECK_DOCS_BRANCH_PREFIX"] = "docs/aspnetcore-pr-",
    ["PR_DOCS_CHECK_CREATE_AS_DRAFTS"] = createAsDrafts ? "true" : "false",
};

JsonObject MakeSourcePr(int number = 42, bool merged = true, string baseRef = "main",
    string title = "Add new option", string body = "Adds a user-facing option.",
    string[]? labels = null, int changedFiles = 1)
{
    var labelNodes = new JsonArray();
    foreach (var label in labels ?? [])
        labelNodes.Add(new JsonObject { ["name"] = label });
    return new JsonObject
    {
        ["number"] = number,
        ["html_url"] = $"https://github.com/dotnet/aspnetcore/pull/{number}",
        ["title"] = title,
        ["body"] = body,
        ["state"] = "closed",
        ["merged"] = merged,
        ["merged_at"] = merged ? "2026-01-01T00:00:00Z" : null,
        ["merge_commit_sha"] = "1".PadLeft(40, '1'),
        ["user"] = new JsonObject { ["login"] = "contributor", ["type"] = "User" },
        ["milestone"] = new JsonObject { ["title"] = "12.0-preview1", ["number"] = 1 },
        ["labels"] = labelNodes,
        ["base"] = new JsonObject { ["ref"] = baseRef, ["sha"] = "2".PadLeft(40, '2'), ["repo"] = new JsonObject { ["full_name"] = "dotnet/aspnetcore" } },
        ["head"] = new JsonObject { ["ref"] = "feature", ["sha"] = "3".PadLeft(40, '3'), ["repo"] = new JsonObject { ["full_name"] = "contributor/aspnetcore" } },
        ["changed_files"] = changedFiles,
    };
}

JsonObject MakeDocsPr(int number = 9, string branch = "docs/aspnetcore-pr-42", bool draft = true,
    string repo = "dotnet/AspNetCore.Docs", string headRepo = "dotnet/AspNetCore.Docs.Automation",
    string author = "aspnetcore-docs-bot[bot]", string sha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
    string baseRef = "main", string state = "open", string? body = "Source: dotnet/aspnetcore#42\n\nDetails")
    => new()
    {
        ["number"] = number,
        ["html_url"] = $"https://github.com/{repo}/pull/{number}",
        ["state"] = state,
        ["draft"] = draft,
        ["body"] = body,
        ["title"] = "[docs] Update docs",
        ["user"] = new JsonObject { ["login"] = author },
        ["base"] = new JsonObject { ["ref"] = baseRef, ["repo"] = new JsonObject { ["full_name"] = repo } },
        ["head"] = new JsonObject { ["ref"] = branch, ["sha"] = sha, ["repo"] = new JsonObject { ["full_name"] = headRepo } },
        ["requested_reviewers"] = new JsonArray(),
    };

JsonObject MakePayload(string result, string action, JsonObject? extraItem = null, int confidence = 80,
    int sourcePrNumber = 42, int? existingDocsPrNumber = null, bool required = true)
{
    var items = new JsonArray();
    if (extraItem is not null)
        items.Add(extraItem);
    var notification = new JsonObject
    {
        ["type"] = "notify_source_pr",
        ["source_pr_number"] = sourcePrNumber,
        ["result"] = result,
        ["docs_pr_action"] = action,
        ["docs_needed_confidence"] = confidence,
        ["conceptual_required"] = required,
        ["conceptual_reason"] = "Reason",
        ["migration_required"] = false,
        ["migration_reason"] = "Reason",
        ["breaking_change_required"] = false,
        ["breaking_change_reason"] = "Reason",
        ["summary"] = "Summary of decision.",
    };
    if (existingDocsPrNumber is not null)
        notification["existing_docs_pr_number"] = existingDocsPrNumber.Value;
    items.Add(notification);
    return new JsonObject { ["items"] = items };
}

var testsDir = Path.GetFullPath(Directory.GetCurrentDirectory());
var workflowDir = Path.GetFullPath(Path.Combine(testsDir, ".."));
var repoRoot = Path.GetFullPath(Path.Combine(workflowDir, "..", ".."));
var coreWorkflowPath = Path.Combine(workflowDir, "pr-docs-check.md");
var fixtureWrapperPath = Path.Combine(testsDir, "fixtures", "consumer.md");
var orchestratorPath = Path.Combine(repoRoot, ".github", "workflows", "pr-docs-check-orchestrator.yml");
var ciTestsPath = Path.Combine(repoRoot, ".github", "workflows", "pr-docs-check-tests.yml");

Console.WriteLine("Running pr-docs-check C# helper tests...");

// --- Configuration tests ---
Run("Config rejects missing or unsafe values", () =>
{
    foreach (var (k, v) in new[]
    {
        ("PR_DOCS_CHECK_DOCS_REPOSITORY", ""),
        ("PR_DOCS_CHECK_DOCS_REPOSITORY", "dotnet"),
        ("PR_DOCS_CHECK_SOURCE_REPOSITORY", "dotnet/aspnetcore;rm"),
        ("PR_DOCS_CHECK_DOCS_BRANCH_PREFIX", "docs/../main"),
        ("PR_DOCS_CHECK_DOCS_BRANCH_PREFIX", "docs/[a-z]"),
        ("PR_DOCS_CHECK_CREATE_AS_DRAFTS", "maybe"),
    })
    {
        var env = BaseEnv();
        env[k] = v;
        AssertThrows<ArgumentException>(() => Config.Load(key => env.GetValueOrDefault(key)));
    }
});

Run("Config rejects docs_head_repository equal to docs_repository", () =>
{
    var env = BaseEnv();
    env["PR_DOCS_CHECK_DOCS_HEAD_REPOSITORY"] = env["PR_DOCS_CHECK_DOCS_REPOSITORY"];
    AssertThrows<ArgumentException>(() => Config.Load(key => env.GetValueOrDefault(key)), "distinct fork");
});

Run("Config defaults create_as_drafts to false and parses true/false", () =>
{
    var env = BaseEnv();
    env.Remove("PR_DOCS_CHECK_CREATE_AS_DRAFTS");
    AssertEqual(false, Config.Load(key => env.GetValueOrDefault(key)).CreateAsDrafts);
    env["PR_DOCS_CHECK_CREATE_AS_DRAFTS"] = "true";
    AssertEqual(true, Config.Load(key => env.GetValueOrDefault(key)).CreateAsDrafts);
    env["PR_DOCS_CHECK_CREATE_AS_DRAFTS"] = "false";
    AssertEqual(false, Config.Load(key => env.GetValueOrDefault(key)).CreateAsDrafts);
});

Run("Config branch prefix is matched literally", () =>
{
    var cfg = MakeConfig(prefix: "docs/app.net-pr-");
    var pattern = cfg.DocsBranchPattern(42);
    Assert(pattern.IsMatch("docs/app.net-pr-42"), "exact match");
    Assert(pattern.IsMatch("docs/app.net-pr-42-abc123"), "hex suffix");
    Assert(!pattern.IsMatch("docs/appXnet-pr-42"), "regex dot must not match X");
    Assert(!pattern.IsMatch("docs/app.net-pr-420"), "different PR number");
});

// --- Request resolution tests ---
Run("ResolveRequest accepts only workflow_dispatch in configured repository", () =>
{
    var cfg = MakeConfig();
    var (repo, num, mode) = RunPreparer.ResolveRequest(
        "workflow_dispatch", new JsonObject { ["inputs"] = new JsonObject { ["pr_number"] = "42" } }, "DotNet/AspNetCore", cfg);
    AssertEqual("DotNet/AspNetCore", repo);
    AssertEqual("42", num);
    AssertEqual("skip", mode);

    AssertThrows<ArgumentException>(() => RunPreparer.ResolveRequest("pull_request_target", new JsonObject(), "dotnet/aspnetcore", cfg));
    AssertThrows<ArgumentException>(() => RunPreparer.ResolveRequest("workflow_dispatch", new JsonObject { ["inputs"] = new JsonObject { ["pr_number"] = "42" } }, "other/repo", cfg));
    AssertThrows<ArgumentException>(() => RunPreparer.ResolveRequest("workflow_dispatch", new JsonObject { ["inputs"] = new JsonObject { ["pr_number"] = "0" } }, "dotnet/aspnetcore", cfg));
    AssertThrows<ArgumentException>(() => RunPreparer.ResolveRequest("workflow_dispatch", new JsonObject { ["inputs"] = new JsonObject { ["pr_number"] = "42", ["existing_draft"] = "replace" } }, "dotnet/aspnetcore", cfg));
});

// --- Source preflight & signals ---
Run("SourcePreflight enforces eligibility and security restriction gate", () =>
{
    var cfg = MakeConfig();
    AssertEqual("eligible", ContextPreparer.SourcePreflight("dotnet/aspnetcore", "42", MakeSourcePr(), cfg)["status"]!.GetValue<string>());
    AssertEqual("ineligible", ContextPreparer.SourcePreflight("dotnet/aspnetcore", "42", MakeSourcePr(merged: false), cfg)["status"]!.GetValue<string>());
    AssertEqual("ineligible", ContextPreparer.SourcePreflight("dotnet/aspnetcore", "42", MakeSourcePr(baseRef: "release/11.0"), cfg)["status"]!.GetValue<string>());
    AssertEqual("restricted", ContextPreparer.SourcePreflight("dotnet/aspnetcore", "42", MakeSourcePr(title: "Fix CVE-2026-1234"), cfg)["status"]!.GetValue<string>());
    AssertEqual("eligible", ContextPreparer.SourcePreflight("dotnet/aspnetcore", "42", MakeSourcePr(title: "Add authentication option"), cfg)["status"]!.GetValue<string>());
    AssertEqual("invalid", ContextPreparer.SourcePreflight("other/repo", "42", null, cfg)["status"]!.GetValue<string>());
});

Run("ComputeSignals detects public API, defaults, and breaking-change labels", () =>
{
    var cfg = MakeConfig();
    var pr = MakeSourcePr(labels: ["breaking-change"], changedFiles: 1);
    var files = new JsonArray(new JsonObject
    {
        ["filename"] = "src/Hosting/HostingOptions.cs",
        ["additions"] = 1,
        ["deletions"] = 0,
        ["patch"] = "@@ -1,1 +1,2 @@\n public class HostingOptions\n+public bool EnableFeature { get; set; } = true;",
    });
    var signals = ContextPreparer.ComputeSignals(pr, files, cfg);
    AssertEqual("review_evidence", signals["recommendation"]!.GetValue<string>());
    AssertEqual(true, signals["file_list_complete"]!.GetValue<bool>());
    var kinds = signals["evidence"]!.AsArray().OfType<JsonObject>().Select(e => e["kind"]!.GetValue<string>()).ToHashSet();
    Assert(kinds.Contains("defaults_configuration"), "defaults_configuration expected");
    Assert(kinds.Contains("explicit_breaking"), "explicit_breaking expected");
});

// --- Target version resolution ---
Run("TargetVersionResolver resolves main and release branches and supports legacy Python regex", () =>
{
    var policy = new Dictionary<string, string>(TargetVersionResolver.DefaultPolicy)
    {
        ["docs_moniker_prefix"] = "aspnetcore-",
        ["migration_directory"] = "aspnetcore/migration/{previous_compact}-to-{version_compact}",
        ["breaking_changes_directory"] = "aspnetcore/breaking-changes/{major}",
        ["release_notes_directory"] = "aspnetcore/release-notes/aspnetcore-{major}",
    };
    var result = TargetVersionResolver.Resolve(
        policy,
        new JsonObject { ["base"] = new JsonObject { ["ref"] = "main" }, ["milestone"] = new JsonObject { ["title"] = "12.0-preview1" } },
        new JsonArray("release/10.0", "release/11.0", "other"),
        "main", "main");
    AssertEqual("12.0", result["target_version"]!.GetValue<string>());
    AssertEqual(">= aspnetcore-12.0", result["docs_moniker_range"]!.GetValue<string>());
    AssertEqual("aspnetcore/migration/110-to-120", result["migration_directory"]!.GetValue<string>());
    AssertEqual(true, result["milestone_corroborated"]!.GetValue<bool>());

    // Legacy Python (?P<version>...) syntax still works
    policy["release_branch_pattern"] = @"^release/(?P<version>[0-9]+\.0)$";
    var releaseResult = TargetVersionResolver.Resolve(
        policy,
        new JsonObject { ["base"] = new JsonObject { ["ref"] = "release/11.0" } },
        new JsonArray("release/10.0", "release/11.0"),
        "main", "main");
    AssertEqual("11.0", releaseResult["target_version"]!.GetValue<string>());

    AssertThrows<VersionResolutionException>(() => TargetVersionResolver.Resolve(
        policy,
        new JsonObject { ["base"] = new JsonObject { ["ref"] = "main" }, ["milestone"] = new JsonObject { ["title"] = "11.0" } },
        new JsonArray("release/11.0"),
        "main", "main"), "resolves to 11.0");
});

Run("TargetVersionResolver defaults match pr-docs-check.md import-schema defaults", () =>
{
    var coreText = File.ReadAllText(coreWorkflowPath);
    var schema = coreText.Split("\nenv:\n", 2)[0];
    foreach (var (key, expectedDefault) in TargetVersionResolver.DefaultPolicy)
    {
        var inputName = key.Replace('_', '-');
        var afterKey = schema.Split($"\n  {inputName}:\n", 2)[1];
        var block = Regex.Split(afterKey, @"\n  (?=\S)")[0];
        var match = Regex.Match(block, @"(?m)^    default: (.+)$");
        Assert(match.Success, $"Missing default for {inputName}");
        var raw = match.Groups[1].Value.Trim();
        var unquoted = raw.Length >= 2 && ((raw[0] == '"' && raw[^1] == '"') || (raw[0] == '\'' && raw[^1] == '\''))
            ? raw[1..^1] : raw;
        AssertEqual(expectedDefault, unquoted, $"Default mismatch for {inputName}");
    }
});

// --- Existing PR recognition & create-as-drafts ---
Run("ExistingDraftFinder respects create-as-drafts true vs false", () =>
{
    var draftCfg = MakeConfig(createAsDrafts: true);
    var readyCfg = MakeConfig(createAsDrafts: false);
    var draftPr = MakeDocsPr(draft: true);
    var readyPr = MakeDocsPr(draft: false);

    // When create-as-drafts is true: draft PR is found, ready PR is blocked as not draft
    AssertEqual(true, ExistingDraftFinder.Find(new JsonArray(draftPr.DeepClone()), "dotnet/aspnetcore", 42, "dotnet/AspNetCore.Docs", "dotnet/AspNetCore.Docs.Automation", "aspnetcore-docs-bot[bot]", draftCfg)["found"]!.GetValue<bool>());
    var nonDraftBlocked = ExistingDraftFinder.Find(new JsonArray(readyPr.DeepClone()), "dotnet/aspnetcore", 42, "dotnet/AspNetCore.Docs", "dotnet/AspNetCore.Docs.Automation", "aspnetcore-docs-bot[bot]", draftCfg);
    AssertEqual(true, nonDraftBlocked["blocked"]!.GetValue<bool>());
    AssertEqual("matching_pull_request_is_not_draft", nonDraftBlocked["blocked_reason"]!.GetValue<string>());

    // When create-as-drafts is false: ready PR is found, draft PR is blocked as draft
    AssertEqual(true, ExistingDraftFinder.Find(new JsonArray(readyPr.DeepClone()), "dotnet/aspnetcore", 42, "dotnet/AspNetCore.Docs", "dotnet/AspNetCore.Docs.Automation", "aspnetcore-docs-bot[bot]", readyCfg)["found"]!.GetValue<bool>());
    var draftBlocked = ExistingDraftFinder.Find(new JsonArray(draftPr.DeepClone()), "dotnet/aspnetcore", 42, "dotnet/AspNetCore.Docs", "dotnet/AspNetCore.Docs.Automation", "aspnetcore-docs-bot[bot]", readyCfg);
    AssertEqual(true, draftBlocked["blocked"]!.GetValue<bool>());
    AssertEqual("matching_pull_request_is_draft", draftBlocked["blocked_reason"]!.GetValue<string>());
});

Run("PrepareRun refresh skips unchanged on both draft-state mismatches", () =>
{
    foreach (var (createAsDrafts, existingIsDraft, expectedReason) in new[]
    {
        (false, true, "matching_pull_request_is_draft"),
        (true, false, "matching_pull_request_is_not_draft"),
    })
    {
        var cfg = MakeConfig(createAsDrafts: createAsDrafts);
        var tmpDir = Path.Combine(Path.GetTempPath(), $"pr-docs-check-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var docsPr = MakeDocsPr(draft: existingIsDraft);
            var res = RunPreparer.PrepareRun(
                "dotnet/aspnetcore",
                "42",
                tmpDir,
                "refresh",
                "aspnetcore-docs-bot[bot]",
                sourceApi: ep => ep.EndsWith("/files?per_page=100", StringComparison.Ordinal) ? new JsonArray() : MakeSourcePr(),
                docsApi: ep => ep.Contains("/pulls?", StringComparison.Ordinal) ? new JsonArray(docsPr.DeepClone()) : docsPr.DeepClone(),
                settings: cfg);
            AssertEqual(false, res.Analyze, $"Expected skip for {expectedReason}");
            Assert(res.Summary.Contains(expectedReason, StringComparison.Ordinal), $"Summary should include {expectedReason}");
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }
    }
});

Run("ExistingDraftFinder blocks ambiguous open PRs and ignores closed or same-repo PRs", () =>
{
    var cfg = MakeConfig(createAsDrafts: false);
    var pr1 = MakeDocsPr(number: 1, branch: "docs/aspnetcore-pr-42", draft: false);
    var pr2 = MakeDocsPr(number: 2, branch: "docs/aspnetcore-pr-42-abcd", draft: false);
    var ambiguous = ExistingDraftFinder.Find(new JsonArray(pr1, pr2), "dotnet/aspnetcore", 42, "dotnet/AspNetCore.Docs", "dotnet/AspNetCore.Docs.Automation", "aspnetcore-docs-bot[bot]", cfg);
    AssertEqual(true, ambiguous["blocked"]!.GetValue<bool>());
    AssertEqual("ambiguous_open_pull_requests", ambiguous["blocked_reason"]!.GetValue<string>());

    var closedPr = MakeDocsPr(number: 3, draft: false, state: "closed");
    var sameRepoPr = MakeDocsPr(number: 4, draft: false, headRepo: "dotnet/AspNetCore.Docs");
    var ignored = ExistingDraftFinder.Find(new JsonArray(closedPr, sameRepoPr), "dotnet/aspnetcore", 42, "dotnet/AspNetCore.Docs", "dotnet/AspNetCore.Docs.Automation", "aspnetcore-docs-bot[bot]", cfg);
    AssertEqual(false, ignored["found"]!.GetValue<bool>());
    AssertEqual(false, ignored["blocked"]!.GetValue<bool>());
});

// --- Outcome validation ---
Run("OutcomeValidator validates draft vs ready-for-review PR creation", () =>
{
    var readyCfg = MakeConfig(createAsDrafts: false);
    var draftCfg = MakeConfig(createAsDrafts: true);
    var payload = MakePayload("drafted", "created", new JsonObject { ["type"] = "create_pull_request", ["branch"] = "docs/aspnetcore-pr-42" });
    var absent = new JsonObject { ["found"] = false, ["blocked"] = false };

    OutcomeValidator.ValidatePreflight(payload, 42, absent, settings: readyCfg);
    var readyOutcome = OutcomeValidator.BuildOutcome(
        payload, "dotnet/aspnetcore", 42, "https://github.com/dotnet/AspNetCore.Docs/pull/9",
        MakeDocsPr(draft: false), absent, "aspnetcore-docs-bot[bot]", settings: readyCfg);
    AssertEqual("drafted", readyOutcome["render_kind"]!.GetValue<string>());
    AssertEqual(9, readyOutcome["docs_pr_number"]!.GetValue<int>());

    // Ready config rejects draft PR
    AssertThrows<OutcomeValidationException>(() => OutcomeValidator.BuildOutcome(
        payload, "dotnet/aspnetcore", 42, "https://github.com/dotnet/AspNetCore.Docs/pull/9",
        MakeDocsPr(draft: true), absent, "aspnetcore-docs-bot[bot]", settings: readyCfg), "must not be draft");

    // Draft config rejects ready PR
    AssertThrows<OutcomeValidationException>(() => OutcomeValidator.BuildOutcome(
        payload, "dotnet/aspnetcore", 42, "https://github.com/dotnet/AspNetCore.Docs/pull/9",
        MakeDocsPr(draft: false), absent, "aspnetcore-docs-bot[bot]", settings: draftCfg), "must be draft");
});

Run("OutcomeValidator requires changed remote head on updated and clean workspace on unchanged", () =>
{
    var cfg = MakeConfig(createAsDrafts: false);
    var shaA = new string('a', 40);
    var shaB = new string('b', 40);
    var existing = new JsonObject { ["found"] = true, ["blocked"] = false, ["selected"] = new JsonObject { ["number"] = 9, ["head_sha"] = shaA } };

    var updatePayload = MakePayload("drafted", "updated", new JsonObject { ["type"] = "push_to_pull_request_branch", ["pull_request_number"] = 9 }, existingDocsPrNumber: 9);
    AssertThrows<OutcomeValidationException>(() => OutcomeValidator.BuildOutcome(
        updatePayload, "dotnet/aspnetcore", 42, "", MakeDocsPr(draft: false, sha: shaA), existing, "aspnetcore-docs-bot[bot]", settings: cfg), "real push");
    var updated = OutcomeValidator.BuildOutcome(
        updatePayload, "dotnet/aspnetcore", 42, "", MakeDocsPr(draft: false, sha: shaB), existing, "aspnetcore-docs-bot[bot]", settings: cfg);
    AssertEqual("updated", updated["docs_pr_action"]!.GetValue<string>());

    var unchangedPayload = MakePayload("drafted", "unchanged", new JsonObject { ["type"] = "noop" }, existingDocsPrNumber: 9);
    var proof = new JsonObject { ["base_sha"] = shaA, ["head_sha"] = shaA, ["clean"] = true };
    OutcomeValidator.ValidatePreflight(unchangedPayload, 42, existing, workspaceEvidence: proof, settings: cfg);
    var unchanged = OutcomeValidator.BuildOutcome(
        unchangedPayload, "dotnet/aspnetcore", 42, "", MakeDocsPr(draft: false, sha: shaA), existing, "aspnetcore-docs-bot[bot]", workspaceEvidence: proof, settings: cfg);
    AssertEqual("unchanged", unchanged["docs_pr_action"]!.GetValue<string>());
});

// --- AuthorBody & reviewer tagging ---
Run("AuthorBody builds idempotent attribution for author, reviewers, and draft/ready PRs", () =>
{
    var original = "Source: dotnet/aspnetcore#42\n\nGenerated explanation\n";
    var readyBody = AuthorBody.Build(original, "User", "contributor", "dotnet/aspnetcore", 42, "aspnetcore-pr-docs-check", "dotnet/aspnetcore", createAsDrafts: false);
    Assert(readyBody.Contains("@contributor, this pull request documents your source change in dotnet/aspnetcore#42."), "ready wording");
    Assert(readyBody.Contains("Please review this pull request"), "ready review prompt");
    AssertEqual(readyBody, AuthorBody.Build(readyBody, "User", "contributor", "dotnet/aspnetcore", 42, "aspnetcore-pr-docs-check", "dotnet/aspnetcore", createAsDrafts: false));

    var draftBody = AuthorBody.Build(original, "User", "contributor", "dotnet/aspnetcore", 42, "aspnetcore-pr-docs-check", "dotnet/aspnetcore", createAsDrafts: true);
    Assert(draftBody.Contains("@contributor, this draft documents your source change in dotnet/aspnetcore#42."), "draft wording");

    // Author + reviewer(s)
    var withReviewer = AuthorBody.Build(original, "User", "contributor", "dotnet/aspnetcore", 42, "aspnetcore-pr-docs-check", "dotnet/aspnetcore", createAsDrafts: true, reviewerLogins: ["maintainer", "contributor", "bot[bot]"]);
    Assert(withReviewer.Contains("@contributor (author) and @maintainer (reviewer), this draft documents the source change in dotnet/aspnetcore#42."), "author + single reviewer wording");
    AssertEqual(withReviewer, AuthorBody.Build(withReviewer, "User", "contributor", "dotnet/aspnetcore", 42, "aspnetcore-pr-docs-check", "dotnet/aspnetcore", createAsDrafts: true, reviewerLogins: ["maintainer"]));

    var withReviewers = AuthorBody.Build(original, "User", "contributor", "dotnet/aspnetcore", 42, "aspnetcore-pr-docs-check", "dotnet/aspnetcore", createAsDrafts: false, reviewerLogins: ["rev1", "rev2"]);
    Assert(withReviewers.Contains("@contributor (author) and @rev1, @rev2 (reviewers), this pull request documents the source change in dotnet/aspnetcore#42."), "author + multiple reviewers wording");

    // Bot author with human reviewer still mentions reviewer
    var botAuthorWithReviewer = AuthorBody.Build(original, "Bot", "dependabot[bot]", "dotnet/aspnetcore", 42, "aspnetcore-pr-docs-check", "dotnet/aspnetcore", createAsDrafts: false, reviewerLogins: ["maintainer"]);
    Assert(botAuthorWithReviewer.Contains("@maintainer (reviewer), this pull request documents the source change in dotnet/aspnetcore#42."), "reviewer-only wording");

    // ParseLogins deduplicates, ignores bots, and rejects invalid logins
    var parsed = AuthorBody.ParseLogins(" rev1, REV1 , helper[bot], rev2 ");
    AssertEqual(2, parsed.Count);
    AssertEqual("rev1", parsed[0]);
    AssertEqual("rev2", parsed[1]);
    AssertThrows<ArgumentException>(() => AuthorBody.ParseLogins("bad/login"));

    // Bots with no human reviewers are excluded
    AssertEqual(original, AuthorBody.Build(original, "Bot", "service[bot]", "dotnet/aspnetcore", 42, "aspnetcore-pr-docs-check", "dotnet/aspnetcore", createAsDrafts: false));
    AssertThrows<ArgumentException>(() => AuthorBody.Build(original + "<!-- aspnetcore-pr-docs-check-author -->", "User", "contributor", "dotnet/aspnetcore", 42, "aspnetcore-pr-docs-check", "dotnet/aspnetcore"));
});

Run("AuthorBody.ApplyToDocsPr mentions, requests review, and assigns author and reviewers individually", () =>
{
    var cfg = MakeConfig(createAsDrafts: false);
    var outcome = new JsonObject { ["render_kind"] = "drafted", ["docs_pr_number"] = 9 };
    var docsPr = MakeDocsPr(draft: false);
    docsPr["assignees"] = new JsonArray();
    var calls = new List<(string Method, string Endpoint, JsonNode Body)>();
    var warnings = new List<string>();

    AuthorBody.ApplyToDocsPr(
        outcome, docsPr, 42, "contributor", "aspnetcore-pr-docs-check", cfg,
        _ => docsPr.DeepClone(),
        (m, e, b) => calls.Add((m, e, b)),
        w => warnings.Add(w),
        sourceReviewers: ["maintainer"]);

    AssertEqual(5, calls.Count, "PATCH body + 2x POST requested_reviewers + 2x POST assignees");
    AssertEqual("PATCH", calls[0].Method);
    AssertEqual("/repos/dotnet/AspNetCore.Docs/pulls/9", calls[0].Endpoint);
    Assert(calls[0].Body["body"]!.GetValue<string>().Contains("@contributor (author) and @maintainer (reviewer)"), "both mentioned");
    AssertEqual("/repos/dotnet/AspNetCore.Docs/pulls/9/requested_reviewers", calls[1].Endpoint);
    AssertEqual("contributor", calls[1].Body["reviewers"]![0]!.GetValue<string>());
    AssertEqual("/repos/dotnet/AspNetCore.Docs/issues/9/assignees", calls[2].Endpoint);
    AssertEqual("contributor", calls[2].Body["assignees"]![0]!.GetValue<string>());
    AssertEqual("/repos/dotnet/AspNetCore.Docs/pulls/9/requested_reviewers", calls[3].Endpoint);
    AssertEqual("maintainer", calls[3].Body["reviewers"]![0]!.GetValue<string>());
    AssertEqual("/repos/dotnet/AspNetCore.Docs/issues/9/assignees", calls[4].Endpoint);
    AssertEqual("maintainer", calls[4].Body["assignees"]![0]!.GetValue<string>());
    AssertEqual(0, warnings.Count);

    // Non-collaborator author failure does not block maintainer reviewer request or assignment
    calls.Clear();
    AuthorBody.ApplyToDocsPr(
        outcome, docsPr, 42, "contributor", "aspnetcore-pr-docs-check", cfg,
        _ => docsPr.DeepClone(),
        (m, e, b) =>
        {
            if (m == "POST" && b.ToJsonString().Contains("contributor", StringComparison.Ordinal))
                throw new InvalidOperationException("HTTP 422");
            calls.Add((m, e, b));
        },
        w => warnings.Add(w),
        sourceReviewers: ["maintainer"]);
    AssertEqual(2, warnings.Count, "warning for review request + warning for assignee on non-collaborator author");
    Assert(warnings[0].Contains("@contributor"), "warning names author");
    AssertEqual(3, calls.Count, "PATCH body + maintainer reviewer + maintainer assignee succeeded");

    // Skips POST if already requested and assigned
    var alreadySetPr = (JsonObject)docsPr.DeepClone();
    alreadySetPr["requested_reviewers"] = new JsonArray(new JsonObject { ["login"] = "contributor" }, new JsonObject { ["login"] = "maintainer" });
    alreadySetPr["assignees"] = new JsonArray(new JsonObject { ["login"] = "contributor" }, new JsonObject { ["login"] = "maintainer" });
    calls.Clear();
    AuthorBody.ApplyToDocsPr(
        outcome, alreadySetPr, 42, "contributor", "aspnetcore-pr-docs-check", cfg,
        _ => alreadySetPr.DeepClone(),
        (m, e, b) => calls.Add((m, e, b)),
        _ => { },
        sourceReviewers: ["maintainer"]);
    AssertEqual(1, calls.Count, "only PATCH body, no duplicate review requests or assignees");
    AssertEqual("PATCH", calls[0].Method);

    // Bot author still notifies human reviewer
    calls.Clear();
    AuthorBody.ApplyToDocsPr(
        outcome, docsPr, 42, "", "aspnetcore-pr-docs-check", cfg,
        _ => docsPr.DeepClone(),
        (m, e, b) => calls.Add((m, e, b)),
        _ => { },
        sourceReviewers: ["maintainer"]);
    AssertEqual(3, calls.Count, "PATCH body + maintainer reviewer + maintainer assignee");

    // Rejects changed PR identity
    var changedPr = (JsonObject)docsPr.DeepClone();
    changedPr["draft"] = true;
    AssertThrows<InvalidOperationException>(() => AuthorBody.ApplyToDocsPr(
        outcome, docsPr, 42, "contributor", "aspnetcore-pr-docs-check", cfg,
        _ => changedPr,
        (_, _, _) => { },
        _ => { }), "identity changed");
});

// --- Workflow policy invariants ---
Run("Workflow policy: no pull_request triggers, scoped tokens, fork sync, create-as-drafts default false, gh-aw v1.4.8", () =>
{
    var core = File.ReadAllText(coreWorkflowPath);
    var frontmatter = core.Split("\n---\n", 2)[0];
    var wrapper = File.ReadAllText(fixtureWrapperPath);
    var orchestrator = File.ReadAllText(orchestratorPath);
    var ciTests = File.ReadAllText(ciTestsPath);

    foreach (var (name, text) in new[] { ("core", core), ("wrapper", wrapper), ("orchestrator", orchestrator) })
        Assert(!Regex.IsMatch(text, @"(?m)^\s+pull_request(?:_target)?:"), $"{name} must not have pull_request trigger");
    Assert(!Regex.IsMatch(frontmatter, @"(?m)^on:"), "core must not define on:");

    // Token scoping: non-safe_outputs destination tokens never request permission-contents: write or fork access;
    // fork App tokens only target docs-head-repository-name.
    var tokenSteps = Regex.Matches(frontmatter, @"- name: ([^\n]+)\n\s+id: ([^\n]+)\n\s+uses: actions/create-github-app-token@v3\.4\.0\n((?:\s+.+\n)+?)(?=\s+- name:|\s{0,2}\S)");
    Assert(tokenSteps.Count >= 4, $"Expected at least 4 named create-github-app-token@v3.4.0 steps, found {tokenSteps.Count}");
    foreach (Match m in tokenSteps)
    {
        var stepId = m.Groups[2].Value.Trim();
        var block = m.Groups[3].Value;
        if (block.Contains("docs-app-client-id", StringComparison.Ordinal) && stepId != "docs-token")
        {
            Assert(!block.Contains("permission-contents: write", StringComparison.Ordinal), $"{stepId} must not request permission-contents: write");
            Assert(!block.Contains("docs-head-repository-name", StringComparison.Ordinal), $"{stepId} must not target the fork repo");
        }
        if (block.Contains("docs-fork-app-client-id", StringComparison.Ordinal))
        {
            Assert(block.Contains("docs-head-repository-name", StringComparison.Ordinal), "Fork App must target docs-head-repository-name");
            Assert(!block.Contains("docs-repository-name", StringComparison.Ordinal), "Fork App must NEVER target docs-repository-name");
        }
    }

    // Best-effort automation fork merge-upstream sync in safe_outputs
    Assert(frontmatter.Contains("/merge-upstream", StringComparison.Ordinal), "safe_outputs must sync automation fork via merge-upstream");
    Assert(frontmatter.Contains("--source-reviewers", StringComparison.Ordinal), "notify-source-pr must pass --source-reviewers to author_body.cs");

    // create-as-drafts defaults to false and is wired to create-pull-request.draft
    Assert(frontmatter.Contains("draft: ${{ github.aw.import-inputs.create-as-drafts }}", StringComparison.Ordinal), "draft must be wired to create-as-drafts");
    var draftBlock = Regex.Split(frontmatter.Split("\n  create-as-drafts:\n", 2)[1], @"\n  (?=\S)")[0];
    Assert(Regex.IsMatch(draftBlock, @"(?m)^    default: false\s*$"), "create-as-drafts must default to false");

    // 3 pinned helper checkouts with persist-credentials: false and C# dotnet run invocations
    var helperCheckouts = Regex.Matches(frontmatter, @"sparse-checkout: workflows/pr-docs-check/scripts");
    AssertEqual(3, helperCheckouts.Count, "3 helper checkouts");
    Assert(!frontmatter.Contains("python3 ", StringComparison.Ordinal), "No python3 invocations in workflow");
    Assert(!frontmatter.Contains("author_body.cjs", StringComparison.Ordinal), "No author_body.cjs in workflow");
    Assert(frontmatter.Contains("dotnet run ", StringComparison.Ordinal), "Uses dotnet run for C# helpers");

    // CI workflow pins gh-aw v1.4.8
    Assert(ciTests.Contains("--pin v1.4.8", StringComparison.Ordinal), "CI must pin gh-aw v1.4.8");
});

Run("Workflow policy: new docs PR replay uses the trusted pre-agent base and bounded ancestry recovery", () =>
{
    var core = File.ReadAllText(coreWorkflowPath);
    var checkout = core.Split("\n  - name: Check out the trusted existing draft head\n", 2)[1]
        .Split("\npost-steps:\n", 2)[0];
    var evidence = core.Split("\n  - name: Record workspace evidence after analysis\n", 2)[1]
        .Split("\n  - name: Preserve trusted workspace evidence\n", 2)[0];
    Assert(checkout.Contains("id: docs-checkout", StringComparison.Ordinal) &&
        Regex.IsMatch(checkout, @"else\s+CHECKOUT_BASE_SHA=""\$\(git rev-parse HEAD\)""\s+echo ""checkout_base_sha=\$\{CHECKOUT_BASE_SHA\}"" >> ""\$\{GITHUB_OUTPUT\}"""),
        "Capture the new-PR base in a runner step output before the agent, not from the agent's final HEAD");
    Assert(evidence.Contains("CHECKOUT_BASE_SHA: ${{ steps.docs-checkout.outputs.checkout_base_sha }}", StringComparison.Ordinal) &&
        evidence.Contains("checkout_base_sha: $checkout_base_sha", StringComparison.Ordinal) &&
        evidence.Contains("--arg base_sha \"${EXPECTED_DOCS_HEAD_SHA}\"", StringComparison.Ordinal),
        "Record the checkout base separately without changing the existing draft evidence base");

    var safeOutputs = core.Split("\nsafe-outputs:\n", 2)[1].Split("\n  create-pull-request:", 2)[0];
    const string recoveryStep = "\n    - name: Recover docs checkout ancestry for new pull requests\n";
    var recovery = safeOutputs.Split(recoveryStep, 2)[1].Split("\n    - name:", 2)[0];
    Assert(safeOutputs.IndexOf("--workspace-evidence", StringComparison.Ordinal) <
        safeOutputs.IndexOf(recoveryStep, StringComparison.Ordinal),
        "Recover ancestry only after validating the safe outputs against trusted artifacts");
    Assert(recovery.Contains("any(.items[]?; .type == \"create_pull_request\")", StringComparison.Ordinal) &&
        recovery.Contains("'.checkout_base_sha | select(", StringComparison.Ordinal),
        "Only a new PR needs ancestry recovery; use the trusted evidence artifact");
    var ancestryCheck = "git merge-base --is-ancestor \"${CHECKOUT_BASE_SHA}\" \"${BASE_REF}\"";
    var boundedFetch = "for DEPTH in 50 150 300; do";
    Assert(recovery.Contains(ancestryCheck, StringComparison.Ordinal) &&
        recovery.IndexOf(ancestryCheck, StringComparison.Ordinal) < recovery.IndexOf(boundedFetch, StringComparison.Ordinal) &&
        recovery.LastIndexOf(ancestryCheck, StringComparison.Ordinal) > recovery.IndexOf(boundedFetch, StringComparison.Ordinal),
        "Check ancestry before fetching and again after each deepen");
    Assert(recovery.Contains("fetch --no-tags --deepen=\"${DEPTH}\" origin", StringComparison.Ordinal) &&
        recovery.Contains("\"+refs/heads/${PR_DOCS_CHECK_DOCS_BASE_BRANCH}:${BASE_REF}\"", StringComparison.Ordinal) &&
        !core.Contains("allow-full-history-fetch: true", StringComparison.Ordinal),
        "Deepen only the configured docs base ref, never opt in to full-history recovery");
});

Console.WriteLine($"\nResult: {passed} passed, {failed} failed.");
return failed == 0 ? 0 : 1;
