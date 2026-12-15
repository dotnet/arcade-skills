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

    public static string Build(
        string? body,
        string? authorType,
        string? authorLogin,
        string? sourceRepository,
        int sourcePrNumber,
        string? markerId,
        string? expectedSourceRepository,
        bool createAsDrafts = true)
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

        var human = authorType == "User" && !string.IsNullOrEmpty(authorLogin) && !authorLogin.EndsWith("[bot]", StringComparison.Ordinal);
        if (human && !LoginPattern.IsMatch(authorLogin!))
            throw new ArgumentException("Invalid GitHub author login.");

        var attribution = human
            ? string.Join('\n',
                start,
                createAsDrafts
                    ? $"@{authorLogin}, this draft documents your source change in {sourceRepository}#{sourcePrNumber}."
                    : $"@{authorLogin}, this pull request documents your source change in {sourceRepository}#{sourcePrNumber}.",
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
        Action<string> warn)
    {
        var renderKind = outcome["render_kind"]?.GetValueKind() == JsonValueKind.String ? outcome["render_kind"]!.GetValue<string>() : "invalid";
        var docsPrNumber = outcome["docs_pr_number"]?.GetValueKind() == JsonValueKind.Number
            && outcome["docs_pr_number"]!.AsValue().TryGetValue<int>(out var n) ? n : 0;

        if (renderKind != "drafted" || string.IsNullOrEmpty(sourceAuthor) || docsPrNumber <= 0)
            return;

        var prEndpoint = $"/repos/{settings.DocsRepository}/pulls/{docsPrNumber}";
        if (getApi(prEndpoint) is not JsonObject docsPr)
            throw new InvalidOperationException($"Unable to read docs PR #{docsPrNumber}.");

        if (PrIdentity(docsPr) != PrIdentity(validatedDocsPr))
            throw new InvalidOperationException("The docs PR identity changed after outcome validation.");

        var currentBody = docsPr["body"]?.GetValueKind() == JsonValueKind.String ? docsPr["body"]!.GetValue<string>() : string.Empty;
        var updatedBody = Build(
            currentBody,
            "User",
            sourceAuthor,
            settings.SourceRepository,
            expectedSourcePrNumber,
            markerId,
            settings.SourceRepository,
            settings.CreateAsDrafts);

        var originalBody = docsPr["body"]?.GetValueKind() == JsonValueKind.String ? docsPr["body"]!.GetValue<string>() : null;
        if (!string.Equals(updatedBody, originalBody, StringComparison.Ordinal))
            sendApi("PATCH", prEndpoint, new JsonObject { ["body"] = updatedBody });

        var alreadyRequested = docsPr["requested_reviewers"] is JsonArray reviewers
            && reviewers.OfType<JsonObject>().Any(r =>
                r["login"]?.GetValueKind() == JsonValueKind.String
                && string.Equals(r["login"]!.GetValue<string>(), sourceAuthor, StringComparison.OrdinalIgnoreCase));

        if (!alreadyRequested)
        {
            try
            {
                sendApi("POST", $"{prEndpoint}/requested_reviewers", new JsonObject { ["reviewers"] = new JsonArray(sourceAuthor) });
            }
            catch (Exception error)
            {
                warn($"Unable to request review from @{sourceAuthor} on {settings.DocsRepository}#{docsPrNumber}: {error.Message}");
            }
        }
    }
}
