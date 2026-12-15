using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ArcadeSkills.PrDocsCheck;

public sealed record RunPreparationResult(
    bool Analyze,
    string HeadSha,
    string DocsPrNumber,
    string Summary);

public static class RunPreparer
{
    private static readonly Regex PositiveIntPattern = new(@"\A[1-9][0-9]*\z", RegexOptions.Compiled);
    private static readonly Regex ShaPattern = new(@"\A[a-f0-9]{40}\z", RegexOptions.Compiled);

    public static (string Repository, string Number, string Mode) ResolveRequest(
        string eventName, JsonObject @event, string repository, Config? settings = null)
    {
        settings ??= Config.Load();
        if (!settings.IsSourceRepository(repository))
            throw new ArgumentException($"Documentation checks must run in {settings.SourceRepository}.");

        if (eventName == "workflow_dispatch")
        {
            var inputs = @event["inputs"] as JsonObject;
            var numberNode = inputs?["pr_number"];
            var number = numberNode?.GetValueKind() == JsonValueKind.String ? numberNode.GetValue<string>() : null;
            var modeNode = inputs?["existing_draft"];
            var mode = modeNode?.GetValueKind() == JsonValueKind.String && !string.IsNullOrEmpty(modeNode.GetValue<string>())
                ? modeNode.GetValue<string>()
                : "skip";

            if (number is null || !PositiveIntPattern.IsMatch(number))
                throw new ArgumentException($"The dispatch must identify a source PR in {settings.SourceRepository}.");
            if (mode is not ("skip" or "refresh"))
                throw new ArgumentException("Existing draft mode must be skip or refresh.");
            return (repository, number, mode);
        }

        throw new ArgumentException($"Unsupported documentation check event: {eventName}.");
    }

    public static RunPreparationResult PrepareRun(
        string repository,
        string number,
        string directory,
        string existingDraft,
        string author,
        Func<string, JsonNode?>? sourceApi = null,
        Func<string, JsonNode?>? docsApi = null,
        Config? settings = null)
    {
        if (existingDraft is not ("skip" or "refresh"))
            throw new ArgumentException("Existing draft mode must be skip or refresh.");

        settings ??= Config.Load();
        sourceApi ??= endpoint => GitHubApi.Get(endpoint);
        var gate = ContextPreparer.PrepareContext(repository, number, directory, sourceApi, metadataOnly: true, settings: settings);
        var analyze = true;
        var headSha = string.Empty;
        var docsPrNumber = string.Empty;
        var summary = string.Empty;

        if (gate["status"]?.GetValue<string>() != "eligible")
            return new RunPreparationResult(analyze, headSha, docsPrNumber, summary);

        if (docsApi is null)
        {
            var token = Environment.GetEnvironmentVariable("DOCS_GITHUB_TOKEN");
            if (string.IsNullOrEmpty(token))
                throw new ArgumentException("The documentation lookup token is missing.");
            docsApi = endpoint => GitHubApi.Get(endpoint, token);
        }

        var pages = docsApi($"/repos/{settings.DocsRepository}/pulls?state=open&per_page=100");
        var prNum = int.Parse(number);
        var draft = ExistingDraftFinder.Find(
            pages, repository, prNum, settings.DocsRepository,
            settings.DocsHeadRepository, author, settings);

        var found = draft["found"]?.GetValue<bool>() == true;
        var blocked = draft["blocked"]?.GetValue<bool>() == true;
        if (found || blocked)
        {
            var selected = (JsonObject)(draft["selected"] ?? draft["blocked_pull_request"])!;
            var selectedNumber = selected["number"]!.GetValue<int>();
            var metadata = docsApi($"/repos/{settings.DocsRepository}/pulls/{selectedNumber}");
            OutcomeValidator.ValidateDocsPrTopology(metadata, selectedNumber, repository, prNum, settings);

            var metadataHeadRef = ((metadata as JsonObject)?["head"] as JsonObject)?["ref"]?.GetValue<string>();
            if (metadataHeadRef != selected["head_ref"]!.GetValue<string>())
                throw new ArgumentException("Existing docs draft head changed during lookup.");

            var blockedReason = draft["blocked_reason"]?.GetValueKind() == JsonValueKind.String
                ? draft["blocked_reason"]!.GetValue<string>()
                : null;

            if (existingDraft == "skip" || blockedReason is "matching_pull_request_is_not_draft" or "matching_pull_request_is_draft")
            {
                var links = new List<string> { FormatLink(selected["url"]!.GetValue<string>()) };
                if (draft["other_matching_pull_requests"] is JsonArray others)
                {
                    foreach (var other in others.OfType<JsonObject>())
                        links.Add(FormatLink(other["url"]!.GetValue<string>()));
                }
                var reason = blockedReason ?? "existing documentation draft";
                analyze = false;
                summary = $"Skipped analysis ({reason}): {string.Join(", ", links)}. No pull requests were modified.\n";
            }
            else if (blocked)
            {
                throw new ArgumentException($"Documentation refresh is blocked: {blockedReason}. No replacement is allowed.");
            }
            else
            {
                OutcomeValidator.ValidateDocsPr(metadata, selectedNumber, repository, prNum, author, settings);
                var sha = ((metadata as JsonObject)?["head"] as JsonObject)?["sha"]?.GetValueKind() == JsonValueKind.String
                    ? ((JsonObject)metadata!)["head"]!["sha"]!.GetValue<string>()
                    : null;
                if (sha is null || !ShaPattern.IsMatch(sha))
                    throw new ArgumentException("Existing docs draft has an invalid head SHA.");
                selected["head_sha"] = sha;
                headSha = sha;
                docsPrNumber = selectedNumber.ToString();
            }
        }

        GitHubApi.WriteJson(Path.Combine(directory, "existing-draft.json"), draft);
        if (analyze)
        {
            var pr = (JsonObject)GitHubApi.ParseJsonFile(Path.Combine(directory, "source-pr.json"))!;
            ContextPreparer.PrepareAnalysis(repository, number, directory, pr, sourceApi, settings);
        }

        return new RunPreparationResult(analyze, headSha, docsPrNumber, summary);
    }

    private static string FormatLink(string url) => $"[{url}]({url})";
}
