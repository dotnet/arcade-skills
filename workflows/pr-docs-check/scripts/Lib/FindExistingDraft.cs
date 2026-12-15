using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ArcadeSkills.PrDocsCheck;

public sealed class DraftResolutionException(string message) : ArgumentException(message);

public static class ExistingDraftFinder
{
    private static readonly Regex RepoPattern = new(@"\A[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z", RegexOptions.Compiled);

    public static JsonObject Find(
        JsonNode? pulls,
        string sourceRepository,
        int sourcePrNumber,
        string targetRepository,
        string headRepository,
        string allowedAuthor,
        Config? settings = null)
    {
        settings ??= Config.Load();
        if (pulls is not JsonArray pullArray)
            throw new DraftResolutionException("Pull request payload must be a JSON array.");
        if (!RepoPattern.IsMatch(sourceRepository))
            throw new DraftResolutionException($"Invalid source repository: {sourceRepository}.");
        if (sourcePrNumber <= 0)
            throw new DraftResolutionException($"Invalid source PR number: {sourcePrNumber}.");

        var marker = $"Source: {sourceRepository}#{sourcePrNumber}";
        var expectedBranch = settings.DocsBranchPattern(sourcePrNumber);
        var matches = new List<(int Number, JsonObject Pull)>();

        foreach (var node in pullArray)
        {
            if (node is not JsonObject pull)
                continue;
            var state = pull["state"]?.GetValueKind() == JsonValueKind.String ? pull["state"]!.GetValue<string>() : null;
            var head = pull["head"] as JsonObject;
            var headRepo = head?["repo"] as JsonObject;
            var headFullName = headRepo?["full_name"]?.GetValueKind() == JsonValueKind.String ? headRepo["full_name"]!.GetValue<string>() : null;
            var headRef = head?["ref"]?.GetValueKind() == JsonValueKind.String ? head["ref"]!.GetValue<string>() : null;

            if (state == "open"
                && headFullName is not null
                && string.Equals(headFullName, headRepository, StringComparison.OrdinalIgnoreCase)
                && headRef is not null
                && expectedBranch.IsMatch(headRef))
            {
                var numberNode = pull["number"];
                if (numberNode is null || numberNode.GetValueKind() != JsonValueKind.Number
                    || !numberNode.AsValue().TryGetValue<int>(out var number) || number <= 0)
                    throw new DraftResolutionException("Matching docs PR has an invalid number or URL.");
                var htmlUrl = pull["html_url"]?.GetValueKind() == JsonValueKind.String ? pull["html_url"]!.GetValue<string>() : null;
                if (htmlUrl != $"https://github.com/{targetRepository}/pull/{number}")
                    throw new DraftResolutionException("Matching docs PR has an invalid number or URL.");
                matches.Add((number, pull));
            }
        }

        matches.Sort((a, b) => a.Number.CompareTo(b.Number));
        var candidate = matches.Count == 1 ? matches[0].Pull : null;
        string? blockedReason = null;

        if (matches.Count > 1)
        {
            blockedReason = "ambiguous_open_pull_requests";
        }
        else if (candidate is not null)
        {
            var baseObj = candidate["base"] as JsonObject;
            var baseRef = baseObj?["ref"]?.GetValueKind() == JsonValueKind.String ? baseObj["ref"]!.GetValue<string>() : null;
            var baseRepo = baseObj?["repo"] as JsonObject;
            var baseFullName = baseRepo?["full_name"]?.GetValueKind() == JsonValueKind.String ? baseRepo["full_name"]!.GetValue<string>() : null;
            var draft = candidate["draft"]?.GetValueKind() == JsonValueKind.True
                ? true
                : candidate["draft"]?.GetValueKind() == JsonValueKind.False
                    ? false
                    : (bool?)null;
            var user = candidate["user"] as JsonObject;
            var userLogin = user?["login"]?.GetValueKind() == JsonValueKind.String ? user["login"]!.GetValue<string>() : null;

            if (baseRef != settings.DocsBaseBranch || !string.Equals(baseFullName, targetRepository, StringComparison.OrdinalIgnoreCase))
                blockedReason = "matching_pull_request_has_wrong_base";
            else if (settings.CreateAsDrafts && draft != true)
                blockedReason = "matching_pull_request_is_not_draft";
            else if (!settings.CreateAsDrafts && draft != false)
                blockedReason = "matching_pull_request_is_draft";
            else if (userLogin != allowedAuthor)
                blockedReason = "matching_pull_request_is_untrusted";
        }

        var blocked = blockedReason is not null ? matches[0].Pull : null;
        var selected = blocked is null ? candidate : null;

        var others = new JsonArray();
        for (var i = 1; i < matches.Count; i++)
        {
            others.Add(new JsonObject
            {
                ["number"] = matches[i].Number,
                ["url"] = matches[i].Pull["html_url"]!.GetValue<string>(),
            });
        }

        return new JsonObject
        {
            ["schema_version"] = 1,
            ["source"] = marker,
            ["found"] = selected is not null,
            ["blocked"] = blocked is not null,
            ["blocked_reason"] = blockedReason,
            ["blocked_pull_request"] = blocked is null ? null : new JsonObject
            {
                ["number"] = blocked["number"]!.GetValue<int>(),
                ["url"] = blocked["html_url"]!.GetValue<string>(),
                ["head_ref"] = blocked["head"]!["ref"]!.GetValue<string>(),
            },
            ["selected"] = selected is null ? null : new JsonObject
            {
                ["number"] = selected["number"]!.GetValue<int>(),
                ["url"] = selected["html_url"]!.GetValue<string>(),
                ["head_ref"] = selected["head"]!["ref"]!.GetValue<string>(),
                ["base_ref"] = selected["base"]!["ref"]!.GetValue<string>(),
                ["head_sha"] = selected["head"]!["sha"]?.DeepClone(),
            },
            ["other_matching_pull_requests"] = others,
        };
    }
}
