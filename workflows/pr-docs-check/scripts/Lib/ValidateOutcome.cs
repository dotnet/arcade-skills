using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ArcadeSkills.PrDocsCheck;

public sealed class OutcomeValidationException(string message) : ArgumentException(message);

public static class OutcomeValidator
{
    private static readonly Regex ShaPattern = new(@"\A[a-f0-9]{40}\z", RegexOptions.Compiled);
    private static readonly HashSet<string> ValidResults = ["drafted", "skipped", "draft_failed", "restricted"];
    private static readonly HashSet<string> ValidActions = ["none", "created", "updated", "unchanged"];
    private static readonly HashSet<string> ValidPreflightStatuses = ["eligible", "restricted", "ineligible", "invalid"];

    public static List<JsonObject> Items(JsonNode? payload)
    {
        if (payload is JsonObject obj && obj["items"] is JsonArray arr)
            return arr.OfType<JsonObject>().ToList();
        return [];
    }

    public static int Count(JsonNode? payload, string itemType)
        => Items(payload).Count(item => GetString(item, "type") == itemType);

    public static JsonObject OneItem(JsonNode? payload, string itemType)
    {
        var matches = Items(payload).Where(item => GetString(item, "type") == itemType).ToList();
        if (matches.Count != 1)
            throw new OutcomeValidationException($"Expected exactly one {itemType} item, found {matches.Count}.");
        return matches[0];
    }

    public static int PositiveInt(JsonNode? node, string fieldName)
    {
        if (node is not null && node.GetValueKind() == JsonValueKind.Number)
        {
            if (node.AsValue().TryGetValue<int>(out var intVal) && intVal > 0)
                return intVal;
            if (node.AsValue().TryGetValue<double>(out var dblVal) && Math.Floor(dblVal) == dblVal && dblVal > 0 && dblVal <= int.MaxValue)
                return (int)dblVal;
        }
        throw new OutcomeValidationException($"{fieldName} must be a positive integer; received {node?.ToJsonString() ?? "null"}.");
    }

    public static int Confidence(JsonObject notification)
    {
        var node = notification["docs_needed_confidence"];
        if (node is not null && node.GetValueKind() == JsonValueKind.Number)
        {
            if (node.AsValue().TryGetValue<int>(out var intVal) && intVal is >= 0 and <= 100)
                return intVal;
            if (node.AsValue().TryGetValue<double>(out var dblVal) && Math.Floor(dblVal) == dblVal && dblVal is >= 0 and <= 100)
                return (int)dblVal;
        }
        throw new OutcomeValidationException($"Confidence must be an integer from 0 through 100; received {node?.ToJsonString() ?? "null"}.");
    }

    public static int NonNegativeInt(JsonNode? node, string fieldName)
    {
        if (node is null)
            return 0;
        if (node.GetValueKind() == JsonValueKind.String)
        {
            var text = node.GetValue<string>();
            if (text.Length == 0)
                return 0;
            if (text.All(char.IsAsciiDigit) && int.TryParse(text, out var parsed) && parsed >= 0)
                return parsed;
            throw new OutcomeValidationException($"{fieldName} must be a nonnegative integer; received '{text}'.");
        }
        if (node.GetValueKind() == JsonValueKind.Number && node.AsValue().TryGetValue<int>(out var intVal) && intVal >= 0)
            return intVal;
        throw new OutcomeValidationException($"{fieldName} must be a nonnegative integer; received {node.ToJsonString()}.");
    }

    public static void ValidateLiveDraft(
        JsonNode? expected, JsonNode? pulls, string sourceRepository, int sourcePrNumber, string author, Config? settings = null)
    {
        settings ??= Config.Load();
        var live = ExistingDraftFinder.Find(
            pulls, sourceRepository, sourcePrNumber, settings.DocsRepository,
            settings.DocsHeadRepository, author, settings);
        if (live["blocked"]?.GetValue<bool>() == true)
            throw new OutcomeValidationException("A matching docs PR must not be modified or replaced.");
        if (expected is not JsonObject expectedObj
            || live["found"]?.GetValue<bool>() != GetBool(expectedObj, "found"))
            throw new OutcomeValidationException("Existing docs PR identity changed before publication.");

        if (live["found"]?.GetValue<bool>() == true)
        {
            var selected = expectedObj["selected"] as JsonObject;
            var liveSelected = live["selected"] as JsonObject;
            if (selected is null || liveSelected is null)
                throw new OutcomeValidationException("Existing docs draft identity or head changed before publication.");
            foreach (var field in new[] { "number", "head_ref", "head_sha", "base_ref" })
            {
                if (!JsonNode.DeepEquals(liveSelected[field], selected[field]))
                    throw new OutcomeValidationException("Existing docs draft identity or head changed before publication.");
            }
        }
    }

    public static string ValidateDocsPrTopology(
        JsonNode? metadataNode, int expectedNumber, string sourceRepository, int sourcePrNumber, Config? settings = null)
    {
        settings ??= Config.Load();
        if (metadataNode is not JsonObject metadata)
            throw new OutcomeValidationException("Docs PR metadata must be a JSON object.");
        var number = PositiveInt(metadata["number"], "Docs PR number");
        if (number != expectedNumber)
            throw new OutcomeValidationException($"Docs PR metadata describes #{number}; expected #{expectedNumber}.");
        var expectedUrl = $"https://github.com/{settings.DocsRepository}/pull/{expectedNumber}";
        if (GetString(metadata, "html_url") != expectedUrl)
            throw new OutcomeValidationException($"Unexpected docs PR URL: {metadata["html_url"]?.ToJsonString() ?? "null"}.");
        if (GetString(metadata, "state") != "open")
            throw new OutcomeValidationException("The documentation pull request must be open.");

        var @base = metadata["base"] as JsonObject;
        var baseRepo = @base?["repo"] as JsonObject;
        if (@base is null
            || GetString(@base, "ref") != settings.DocsBaseBranch
            || baseRepo is null
            || !string.Equals(GetString(baseRepo, "full_name"), settings.DocsRepository, StringComparison.OrdinalIgnoreCase))
        {
            throw new OutcomeValidationException(
                "The documentation pull request must target the configured base branch in the configured docs repository.");
        }

        var head = metadata["head"] as JsonObject;
        var headRepo = head?["repo"] as JsonObject;
        if (headRepo is null
            || !string.Equals(GetString(headRepo, "full_name"), settings.DocsHeadRepository, StringComparison.OrdinalIgnoreCase))
        {
            throw new OutcomeValidationException("The documentation pull request head must belong to the configured automation fork.");
        }

        var headRef = head is not null ? GetString(head, "ref") : null;
        if (headRef is null || !settings.DocsBranchPattern(sourcePrNumber).IsMatch(headRef))
            throw new OutcomeValidationException($"Unexpected documentation branch: {head?["ref"]?.ToJsonString() ?? "null"}.");

        return expectedUrl;
    }

    public static string ValidateDocsPr(
        JsonNode? metadataNode, int expectedNumber, string sourceRepository, int sourcePrNumber, string docsPrAuthor, Config? settings = null)
    {
        settings ??= Config.Load();
        var expectedUrl = ValidateDocsPrTopology(metadataNode, expectedNumber, sourceRepository, sourcePrNumber, settings);
        var metadata = (JsonObject)metadataNode!;
        var draft = GetBool(metadata, "draft");
        if (settings.CreateAsDrafts && draft != true)
            throw new OutcomeValidationException("The documentation pull request must be draft.");
        if (!settings.CreateAsDrafts && draft != false)
            throw new OutcomeValidationException("The documentation pull request must not be draft.");
        if (string.IsNullOrEmpty(docsPrAuthor))
            throw new OutcomeValidationException("The configured documentation pull request author is missing.");
        var author = metadata["user"] as JsonObject;
        if (author is null || GetString(author, "login") != docsPrAuthor)
            throw new OutcomeValidationException("The documentation pull request must be owned by the configured automation identity.");
        return expectedUrl;
    }

    public static JsonObject BuildOutcome(
        JsonNode? payload,
        string sourceRepository,
        int sourcePrNumber,
        string createdPrUrl,
        JsonNode? docsPrMetadata,
        JsonNode? expectedExistingDraft = null,
        string docsPrAuthor = "",
        string safeOutputsResult = "success",
        JsonNode? safeOutputsItemsFailed = null,
        JsonNode? sourcePreflight = null,
        JsonNode? workspaceEvidence = null,
        Config? settings = null)
    {
        settings ??= Config.Load();
        ValidateSourcePreflight(payload, sourcePrNumber, sourcePreflight, settings);
        var notification = OneItem(payload, "notify_source_pr");
        var notificationSourcePrNumber = PositiveInt(notification["source_pr_number"], "Notification source_pr_number");
        if (notificationSourcePrNumber != sourcePrNumber)
            throw new OutcomeValidationException($"Notification targeted PR {notification["source_pr_number"]?.ToJsonString()}; expected {sourcePrNumber}.");

        var result = GetString(notification, "result") ?? string.Empty;
        var action = GetString(notification, "docs_pr_action") ?? string.Empty;
        var confidence = Confidence(notification);
        if (!ValidResults.Contains(result))
            throw new OutcomeValidationException($"Unsupported result: '{result}'.");
        if (!ValidActions.Contains(action))
            throw new OutcomeValidationException($"Unsupported docs_pr_action: '{action}'.");
        var (summary, surfaces) = SummaryAndSurfaces(notification);

        var createCount = Count(payload, "create_pull_request");
        var pushCount = Count(payload, "push_to_pull_request_branch");
        var updateCount = Count(payload, "update_pull_request");
        var codeOutputCount = createCount + pushCount + updateCount;
        createdPrUrl = (createdPrUrl ?? string.Empty).Trim();

        ValidateExpectedDraftContract(result, action, notification, createCount, pushCount, updateCount, expectedExistingDraft);

        var canonical = new JsonObject
        {
            ["allow_comment"] = true,
            ["diagnostic"] = "",
            ["render_kind"] = result,
            ["source_pr_number"] = sourcePrNumber,
            ["summary"] = summary,
            ["confidence"] = confidence,
            ["surfaces"] = surfaces,
            ["docs_pr_action"] = action,
            ["docs_pr_number"] = null,
            ["docs_pr_url"] = "",
        };

        if (result == "restricted")
        {
            if (confidence != 0 || action != "none" || codeOutputCount != 0 || surfaces.OfType<JsonObject>().Any(s => s["required"]!.GetValue<bool>()))
                throw new OutcomeValidationException("Restricted outcomes cannot request documentation or code-writing outputs.");
            canonical["summary"] = "Automated documentation processing is excluded for this change.";
            var restrictedSurfaces = new JsonArray();
            foreach (var surface in surfaces.OfType<JsonObject>())
            {
                restrictedSurfaces.Add(new JsonObject
                {
                    ["name"] = surface["name"]!.GetValue<string>(),
                    ["required"] = false,
                    ["reason"] = "Automated processing is excluded.",
                });
            }
            canonical["surfaces"] = restrictedSurfaces;
            return canonical;
        }

        if (result == "skipped")
        {
            if (confidence >= 60 || action != "none" || codeOutputCount != 0 || !string.IsNullOrEmpty(createdPrUrl))
                throw new OutcomeValidationException("Skipped outcomes require confidence below 60 and no docs PR operation.");
            return canonical;
        }

        if (result == "draft_failed")
        {
            if (confidence < 60 || action != "none" || codeOutputCount != 0 || !string.IsNullOrEmpty(createdPrUrl))
                throw new OutcomeValidationException("draft_failed requires confidence of at least 60 and no docs PR operation.");
            return canonical;
        }

        if (confidence < 60)
            throw new OutcomeValidationException("Drafted outcomes require confidence of at least 60.");

        int? number = null;
        if (action == "created")
        {
            if (createCount != 1 || pushCount != 0 || updateCount != 0)
                throw new OutcomeValidationException("Creating a draft requires one create_pull_request and no update outputs.");
        }
        else if (action is "updated" or "unchanged")
        {
            if (action == "unchanged")
                ValidateUnchanged(payload, expectedExistingDraft, workspaceEvidence);
            else if (createCount != 0 || pushCount != 1 || updateCount != 0)
                throw new OutcomeValidationException("Updating a draft requires exactly one push_to_pull_request_branch and no metadata or create output.");

            number = PositiveInt(notification["existing_docs_pr_number"], "existing_docs_pr_number");
            if (action == "updated")
                ValidateUpdateTargets(payload, number.Value);
            if (!string.IsNullOrEmpty(createdPrUrl))
                throw new OutcomeValidationException("Updating an existing draft must not report a newly created PR URL.");
        }
        else
        {
            throw new OutcomeValidationException("Drafted outcomes must use docs_pr_action created, updated, or unchanged.");
        }

        var safeOutputsFailed = safeOutputsResult != "success"
            || NonNegativeInt(safeOutputsItemsFailed, "Safe-output failed item count") != 0;
        if (safeOutputsFailed)
        {
            canonical["render_kind"] = "draft_failed";
            canonical["docs_pr_action"] = "none";
            canonical["diagnostic"] = "The requested documentation operation did not complete successfully.";
            return canonical;
        }

        if (action == "created")
        {
            if (string.IsNullOrEmpty(createdPrUrl))
            {
                canonical["render_kind"] = "drafted_missing_pr";
                canonical["diagnostic"] = "The agent requested a docs PR, but safe outputs did not create one.";
                return canonical;
            }
            var match = settings.DocsPrUrlPattern().Match(createdPrUrl);
            if (!match.Success)
                throw new OutcomeValidationException($"Unexpected created docs PR URL: {createdPrUrl}.");
            number = int.Parse(match.Groups[1].Value);
        }

        if (number is null)
            throw new OutcomeValidationException("The documentation pull request number could not be determined.");

        canonical["docs_pr_number"] = number.Value;
        canonical["docs_pr_url"] = ValidateDocsPr(docsPrMetadata, number.Value, sourceRepository, sourcePrNumber, docsPrAuthor, settings);

        var metadataObj = (JsonObject)docsPrMetadata!;
        var afterSha = (metadataObj["head"] as JsonObject)?["sha"]?.GetValueKind() == JsonValueKind.String
            ? ((JsonObject)metadataObj["head"]!)["sha"]!.GetValue<string>()
            : null;

        if (action == "updated")
        {
            var selected = (expectedExistingDraft as JsonObject)?["selected"] as JsonObject;
            var beforeSha = selected is not null ? GetString(selected, "head_sha") : null;
            if (beforeSha is null || !ShaPattern.IsMatch(beforeSha)
                || afterSha is null || !ShaPattern.IsMatch(afterSha)
                || beforeSha == afterSha)
            {
                throw new OutcomeValidationException("Updated outcomes require a real push changing the trusted draft head.");
            }
        }

        if (action == "unchanged" && afterSha != GetString((JsonObject)workspaceEvidence!, "base_sha"))
            throw new OutcomeValidationException("The docs draft head changed after workspace validation.");

        return canonical;
    }

    public static void ValidatePreflight(
        JsonNode? payload,
        int sourcePrNumber,
        JsonNode? expectedExistingDraft,
        JsonNode? sourcePreflight = null,
        JsonNode? workspaceEvidence = null,
        Config? settings = null)
    {
        settings ??= Config.Load();
        ValidateSourcePreflight(payload, sourcePrNumber, sourcePreflight, settings);
        if (sourcePreflight is JsonObject spObj && GetString(spObj, "status") == "invalid")
            return;

        var notification = OneItem(payload, "notify_source_pr");
        var notificationSourcePrNumber = PositiveInt(notification["source_pr_number"], "Notification source_pr_number");
        if (notificationSourcePrNumber != sourcePrNumber)
            throw new OutcomeValidationException($"Notification targeted PR {notificationSourcePrNumber}; expected {sourcePrNumber}.");

        var result = GetString(notification, "result") ?? string.Empty;
        var action = GetString(notification, "docs_pr_action") ?? string.Empty;
        var confidence = Confidence(notification);
        if (!ValidResults.Contains(result))
            throw new OutcomeValidationException($"Unsupported result: '{result}'.");
        if (!ValidActions.Contains(action))
            throw new OutcomeValidationException($"Unsupported docs_pr_action: '{action}'.");
        SummaryAndSurfaces(notification);

        var createCount = Count(payload, "create_pull_request");
        var pushCount = Count(payload, "push_to_pull_request_branch");
        var updateCount = Count(payload, "update_pull_request");
        var expectedDraftNumber = ValidateExpectedDraftContract(
            result, action, notification, createCount, pushCount, updateCount, expectedExistingDraft);

        var codeOutputCount = createCount + pushCount + updateCount;
        if (result == "restricted")
        {
            if (confidence != 0 || action != "none" || codeOutputCount != 0)
                throw new OutcomeValidationException("Restricted outcomes cannot request documentation or code-writing outputs.");
        }
        else if (result == "skipped")
        {
            if (confidence >= 60 || action != "none" || codeOutputCount != 0)
                throw new OutcomeValidationException("Skipped outcomes require confidence below 60 and no docs PR operation.");
        }
        else if (result == "draft_failed")
        {
            if (confidence < 60 || action != "none" || codeOutputCount != 0)
                throw new OutcomeValidationException("draft_failed requires confidence of at least 60 and no docs PR operation.");
        }
        else if (confidence < 60)
        {
            throw new OutcomeValidationException("Drafted outcomes require confidence of at least 60.");
        }
        else if (action == "created")
        {
            if (createCount != 1 || pushCount != 0 || updateCount != 0)
                throw new OutcomeValidationException("Creating a draft requires exactly one create_pull_request output.");
            var branch = GetString(OneItem(payload, "create_pull_request"), "branch");
            if (branch is null || !settings.DocsBranchPattern(sourcePrNumber).IsMatch(branch))
                throw new OutcomeValidationException("New docs PRs require the exact source-specific automation branch.");
        }
        else if (action == "updated")
        {
            if (createCount != 0 || pushCount != 1 || updateCount != 0)
                throw new OutcomeValidationException("Updating a draft requires exactly one push_to_pull_request_branch and no metadata or create output.");
            if (expectedDraftNumber is null)
                throw new OutcomeValidationException("The agent attempted to update a docs PR when no trusted draft was found.");
            ValidateUpdateTargets(payload, expectedDraftNumber.Value);
        }
        else if (action == "unchanged")
        {
            ValidateUnchanged(payload, expectedExistingDraft, workspaceEvidence);
        }
        else
        {
            throw new OutcomeValidationException("Drafted outcomes must use docs_pr_action created, updated, or unchanged.");
        }
    }

    private static void ValidateUpdateTargets(JsonNode? payload, int expectedNumber)
    {
        const string itemType = "push_to_pull_request_branch";
        var item = OneItem(payload, itemType);
        var actualNumber = PositiveInt(item["pull_request_number"], $"{itemType} pull_request_number");
        if (actualNumber != expectedNumber)
            throw new OutcomeValidationException($"{itemType} targeted {actualNumber}; expected {expectedNumber}.");
    }

    private static void ValidateUnchanged(JsonNode? payload, JsonNode? draftNode, JsonNode? evidenceNode)
    {
        if (draftNode is not JsonObject draft || GetBool(draft, "found") != true || GetBool(draft, "blocked") != false)
            throw new OutcomeValidationException("Unchanged outcomes require a trusted existing draft.");
        var selected = draft["selected"] as JsonObject;
        var sha = selected is not null ? GetString(selected, "head_sha") : null;
        if (sha is null || !ShaPattern.IsMatch(sha)
            || evidenceNode is not JsonObject evidence
            || GetBool(evidence, "clean") != true
            || GetString(evidence, "base_sha") != sha
            || GetString(evidence, "head_sha") != sha)
        {
            throw new OutcomeValidationException("Unchanged outcomes require a clean workspace at the trusted draft head.");
        }
        if (Items(payload).Count != 2 || Count(payload, "noop") != 1 || Count(payload, "notify_source_pr") != 1)
            throw new OutcomeValidationException("Unchanged outcomes require exactly one noop and one notification, with no mutations.");
    }

    private static void ValidateSourcePreflight(JsonNode? payload, int sourcePrNumber, JsonNode? preflightNode, Config settings)
    {
        if (preflightNode is null)
            return;
        if (preflightNode is not JsonObject preflight
            || !settings.IsSourceRepository(GetString(preflight, "source_repository"))
            || preflight["source_pr_number"]?.GetValueKind() != JsonValueKind.Number
            || preflight["source_pr_number"]!.GetValue<int>() != sourcePrNumber
            || GetString(preflight, "status") is not { } status
            || !ValidPreflightStatuses.Contains(status))
        {
            throw new OutcomeValidationException("Source preflight does not match the requested pull request.");
        }

        if (status == "eligible")
            return;
        if (status == "invalid")
        {
            if (Items(payload).Count != 1 || Count(payload, "noop") != 1)
                throw new OutcomeValidationException("Invalid source requests require only one noop.");
            return;
        }

        var notification = OneItem(payload, "notify_source_pr");
        var expectedResult = status == "restricted" ? "restricted" : "skipped";
        if (GetString(notification, "result") != expectedResult
            || GetString(notification, "docs_pr_action") != "none"
            || Confidence(notification) != 0
            || GetBool(notification, "conceptual_required") != false
            || GetBool(notification, "migration_required") != false
            || GetBool(notification, "breaking_change_required") != false
            || Count(payload, "noop") != 1
            || Items(payload).Any(item => GetString(item, "type") is not ("noop" or "notify_source_pr")))
        {
            throw new OutcomeValidationException($"Source preflight requires the {expectedResult} no-documentation outcome.");
        }
    }

    private static int? ValidateExpectedDraftContract(
        string result,
        string action,
        JsonObject notification,
        int createCount,
        int pushCount,
        int updateCount,
        JsonNode? expectedExistingDraft)
    {
        if (expectedExistingDraft is null)
            return null;
        if (expectedExistingDraft is not JsonObject draftObj)
            throw new OutcomeValidationException("Expected existing draft data must be a JSON object.");

        var found = GetBool(draftObj, "found");
        var blocked = GetBool(draftObj, "blocked");
        if (found is null || blocked is null)
            throw new OutcomeValidationException("Expected existing draft data must contain boolean found and blocked fields.");
        if (found.Value && blocked.Value)
            throw new OutcomeValidationException("Expected existing draft data cannot be both found and blocked.");

        var codeOutputCount = createCount + pushCount + updateCount;
        if (blocked.Value && codeOutputCount != 0)
            throw new OutcomeValidationException("A matching non-draft or untrusted docs PR exists and must not be modified or replaced.");
        if (result != "drafted")
            return null;
        if (blocked.Value)
            throw new OutcomeValidationException("A drafted outcome is not allowed while a matching non-draft or untrusted docs PR exists.");

        if (found.Value)
        {
            var selected = draftObj["selected"] as JsonObject;
            var expectedNumber = PositiveInt(selected?["number"], "Selected existing docs PR number");
            if (action is not ("updated" or "unchanged"))
                throw new OutcomeValidationException($"Existing docs PR #{expectedNumber} must be updated instead of creating a duplicate.");
            var actualNumber = PositiveInt(notification["existing_docs_pr_number"], "existing_docs_pr_number");
            if (actualNumber != expectedNumber)
                throw new OutcomeValidationException($"Existing docs PR #{expectedNumber} must be updated instead of creating a duplicate.");
            return expectedNumber;
        }

        if (action is "updated" or "unchanged")
            throw new OutcomeValidationException("The agent attempted to update a docs PR when no trusted draft was found.");
        return null;
    }

    private static (string Summary, JsonArray Surfaces) SummaryAndSurfaces(JsonObject notification)
    {
        var summary = (GetString(notification, "summary") ?? string.Empty).Trim();
        if (summary.Length is 0 or > 2000)
            throw new OutcomeValidationException("Summary must contain between 1 and 2000 characters.");

        var surfaces = new JsonArray();
        foreach (var (key, name) in new[]
        {
            ("conceptual", "Conceptual article"),
            ("migration", "Migration guidance"),
            ("breaking_change", "Breaking change"),
        })
        {
            var required = GetBool(notification, $"{key}_required");
            var reason = (GetString(notification, $"{key}_reason") ?? string.Empty).Trim();
            if (required is null)
                throw new OutcomeValidationException($"{name} required flag must be a boolean.");
            if (string.IsNullOrEmpty(reason))
                throw new OutcomeValidationException($"{name} reason must not be empty.");
            surfaces.Add(new JsonObject
            {
                ["name"] = name,
                ["required"] = required.Value,
                ["reason"] = reason,
            });
        }

        return (summary, surfaces);
    }

    private static string? GetString(JsonObject obj, string key)
        => obj[key]?.GetValueKind() == JsonValueKind.String ? obj[key]!.GetValue<string>() : null;

    private static bool? GetBool(JsonObject obj, string key)
        => obj[key]?.GetValueKind() switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        };
}
