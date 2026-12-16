using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ArcadeSkills.PrDocsCheck;

public static class AuthorBody
{
    private static readonly Regex MarkerIdPattern = new(@"\A[a-z0-9][a-z0-9-]*\z", RegexOptions.Compiled);
    private static readonly Regex LoginPattern = new(@"\A[A-Za-z0-9](?:[A-Za-z0-9-]{0,37}[A-Za-z0-9])?\z", RegexOptions.Compiled);

    public static (string Start, string End) Markers(string? markerId)
    {
        if (string.IsNullOrEmpty(markerId) || !MarkerIdPattern.IsMatch(markerId))
            throw new ArgumentException("Invalid managed section marker id.");
        return ($"<!-- {markerId}-author -->", $"<!-- /{markerId}-author -->");
    }

    public static IReadOnlyList<string> ParseLogins(string? csv)
    {
        if (string.IsNullOrWhiteSpace(csv))
            return [];

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var raw in csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (raw.EndsWith("[bot]", StringComparison.Ordinal))
                continue;
            if (!LoginPattern.IsMatch(raw))
                throw new ArgumentException($"Invalid GitHub login: {raw}.");
            if (seen.Add(raw))
                result.Add(raw);
        }
        return result;
    }

    public static string Build(
        string? body,
        string? authorType,
        string? authorLogin,
        string? sourceRepository,
        int sourcePrNumber,
        string? markerId,
        string? expectedSourceRepository,
        bool createAsDrafts = true,
        IReadOnlyList<string>? reviewerLogins = null)
    {
        var (start, end) = Markers(markerId);
        if (body is null)
            throw new ArgumentException("The validated docs PR must have a body.");
        if (string.IsNullOrEmpty(sourceRepository)
            || string.IsNullOrEmpty(expectedSourceRepository)
            || !string.Equals(sourceRepository, expectedSourceRepository, StringComparison.OrdinalIgnoreCase)
            || sourcePrNumber <= 0)
        {
            throw new ArgumentException("Invalid source identity for docs PR attribution.");
        }

        var blocks = new List<(int First, int Last)>();
        var offset = 0;
        while (body.IndexOf(start, offset, StringComparison.Ordinal) is var first && first != -1)
        {
            var priorEnd = body.IndexOf(end, offset, StringComparison.Ordinal);
            var last = body.IndexOf(end, first + start.Length, StringComparison.Ordinal);
            var next = body.IndexOf(start, first + start.Length, StringComparison.Ordinal);
            if (last == -1 || (next != -1 && next < last) || (priorEnd != -1 && priorEnd < first))
                throw new ArgumentException("Malformed managed author section; the docs PR body was not changed.");
            blocks.Add((first, last + end.Length));
            offset = last + end.Length;
        }
        if (body.IndexOf(end, offset, StringComparison.Ordinal) != -1)
            throw new ArgumentException("Unmatched managed author section; the docs PR body was not changed.");

        var humanAuthor = authorType == "User" && !string.IsNullOrEmpty(authorLogin) && !authorLogin.EndsWith("[bot]", StringComparison.Ordinal);
        if (humanAuthor && !LoginPattern.IsMatch(authorLogin!))
            throw new ArgumentException("Invalid GitHub author login.");

        var reviewers = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (humanAuthor)
            seen.Add(authorLogin!);
        foreach (var reviewer in reviewerLogins ?? [])
        {
            if (string.IsNullOrWhiteSpace(reviewer) || reviewer.EndsWith("[bot]", StringComparison.Ordinal))
                continue;
            if (!LoginPattern.IsMatch(reviewer))
                throw new ArgumentException($"Invalid GitHub reviewer login: {reviewer}.");
            if (seen.Add(reviewer))
                reviewers.Add(reviewer);
        }

        var artifact = createAsDrafts ? "draft" : "pull request";
        string? greeting = null;
        if (humanAuthor && reviewers.Count == 0)
        {
            greeting = $"@{authorLogin}, this {artifact} documents your source change in {sourceRepository}#{sourcePrNumber}.";
        }
        else if (humanAuthor && reviewers.Count > 0)
        {
            var reviewerMentions = string.Join(", ", reviewers.Select(r => $"@{r}"));
            var reviewerLabel = reviewers.Count == 1 ? "reviewer" : "reviewers";
            greeting = $"@{authorLogin} (author) and {reviewerMentions} ({reviewerLabel}), this {artifact} documents the source change in {sourceRepository}#{sourcePrNumber}.";
        }
        else if (reviewers.Count > 0)
        {
            var reviewerMentions = string.Join(", ", reviewers.Select(r => $"@{r}"));
            var reviewerLabel = reviewers.Count == 1 ? "reviewer" : "reviewers";
            greeting = $"{reviewerMentions} ({reviewerLabel}), this {artifact} documents the source change in {sourceRepository}#{sourcePrNumber}.";
        }

        var attribution = greeting is not null
            ? string.Join('\n',
                start,
                greeting,
                "",
                createAsDrafts
                    ? "Please inspect this draft for technical accuracy and confirm that the user impact and recommended guidance match the implementation."
                    : "Please review this pull request for technical accuracy and confirm that the user impact and recommended guidance match the implementation.",
                end)
            : string.Empty;

        if (blocks.Count == 0)
            return string.IsNullOrEmpty(attribution) ? body : $"{body}\n\n{attribution}";

        var result = new System.Text.StringBuilder();
        offset = 0;
        for (var i = 0; i < blocks.Count; i++)
        {
            var (first, last) = blocks[i];
            result.Append(body, offset, first - offset);
            if (i == 0)
                result.Append(attribution);
            offset = last;
        }
        result.Append(body, offset, body.Length - offset);
        return result.ToString();
    }

    public static string PrIdentity(JsonObject pr)
    {
        var head = pr["head"] as JsonObject;
        var @base = pr["base"] as JsonObject;
        var array = new JsonArray(
            pr["number"]?.DeepClone(),
            pr["state"]?.DeepClone(),
            pr["draft"]?.DeepClone(),
            (pr["user"] as JsonObject)?["login"]?.DeepClone(),
            @base?["ref"]?.DeepClone(),
            (@base?["repo"] as JsonObject)?["full_name"]?.DeepClone(),
            head?["ref"]?.DeepClone(),
            (head?["repo"] as JsonObject)?["full_name"]?.DeepClone(),
            head?["sha"]?.DeepClone());
        return array.ToJsonString();
    }

    public static void ApplyToDocsPr(
        JsonObject outcome,
        JsonObject validatedDocsPr,
        int expectedSourcePrNumber,
        string? sourceAuthor,
        string markerId,
        Config settings,
        Func<string, JsonNode?> getApi,
        Action<string, string, JsonNode> sendApi,
        Action<string> warn,
        IReadOnlyList<string>? sourceReviewers = null)
    {
        var renderKind = outcome["render_kind"]?.GetValueKind() == JsonValueKind.String ? outcome["render_kind"]!.GetValue<string>() : "invalid";
        var docsPrNumber = outcome["docs_pr_number"]?.GetValueKind() == JsonValueKind.Number
            && outcome["docs_pr_number"]!.AsValue().TryGetValue<int>(out var n) ? n : 0;

        var participants = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(sourceAuthor) && !sourceAuthor.EndsWith("[bot]", StringComparison.Ordinal) && seen.Add(sourceAuthor))
            participants.Add(sourceAuthor);
        foreach (var reviewer in sourceReviewers ?? [])
        {
            if (!string.IsNullOrEmpty(reviewer) && !reviewer.EndsWith("[bot]", StringComparison.Ordinal) && seen.Add(reviewer))
                participants.Add(reviewer);
        }

        if (renderKind != "drafted" || participants.Count == 0 || docsPrNumber <= 0)
            return;

        var prEndpoint = $"/repos/{settings.DocsRepository}/pulls/{docsPrNumber}";
        var issueEndpoint = $"/repos/{settings.DocsRepository}/issues/{docsPrNumber}";
        if (getApi(prEndpoint) is not JsonObject docsPr)
            throw new InvalidOperationException($"Unable to read docs PR #{docsPrNumber}.");

        if (PrIdentity(docsPr) != PrIdentity(validatedDocsPr))
            throw new InvalidOperationException("The docs PR identity changed after outcome validation.");

        var currentBody = docsPr["body"]?.GetValueKind() == JsonValueKind.String ? docsPr["body"]!.GetValue<string>() : string.Empty;
        var hasAuthor = !string.IsNullOrEmpty(sourceAuthor) && !sourceAuthor.EndsWith("[bot]", StringComparison.Ordinal);
        var updatedBody = Build(
            currentBody,
            hasAuthor ? "User" : "Bot",
            sourceAuthor,
            settings.SourceRepository,
            expectedSourcePrNumber,
            markerId,
            settings.SourceRepository,
            settings.CreateAsDrafts,
            sourceReviewers);

        var originalBody = docsPr["body"]?.GetValueKind() == JsonValueKind.String ? docsPr["body"]!.GetValue<string>() : null;
        if (!string.Equals(updatedBody, originalBody, StringComparison.Ordinal))
            sendApi("PATCH", prEndpoint, new JsonObject { ["body"] = updatedBody });

        var existingReviewers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (docsPr["requested_reviewers"] is JsonArray requestedReviewers)
        {
            foreach (var r in requestedReviewers.OfType<JsonObject>())
            {
                if (r["login"]?.GetValueKind() == JsonValueKind.String)
                    existingReviewers.Add(r["login"]!.GetValue<string>());
            }
        }

        var existingAssignees = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (docsPr["assignees"] is JsonArray assignees)
        {
            foreach (var a in assignees.OfType<JsonObject>())
            {
                if (a["login"]?.GetValueKind() == JsonValueKind.String)
                    existingAssignees.Add(a["login"]!.GetValue<string>());
            }
        }

        foreach (var login in participants)
        {
            if (!existingReviewers.Contains(login))
            {
                try
                {
                    sendApi("POST", $"{prEndpoint}/requested_reviewers", new JsonObject { ["reviewers"] = new JsonArray(login) });
                }
                catch (Exception error)
                {
                    warn($"Unable to request review from @{login} on {settings.DocsRepository}#{docsPrNumber}: {error.Message}");
                }
            }

            if (!existingAssignees.Contains(login))
            {
                try
                {
                    sendApi("POST", $"{issueEndpoint}/assignees", new JsonObject { ["assignees"] = new JsonArray(login) });
                }
                catch (Exception error)
                {
                    warn($"Unable to assign @{login} on {settings.DocsRepository}#{docsPrNumber}: {error.Message}");
                }
            }
        }
    }
}
