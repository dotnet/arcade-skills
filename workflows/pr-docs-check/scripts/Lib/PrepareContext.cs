using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ArcadeSkills.PrDocsCheck;

public static class ContextPreparer
{
    private static readonly Regex Restricted = new(
        @"\b(?:vulnerabilit\w*|exploit\w*|CVE(?:-\d{4}-\d+)?|GHSA(?:-[\w-]+)?|advisory|coordinated[- ]disclosure|MSRC|security[- ]fix(?:es)?|reported[- ]weakness)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex NonShipping = new(
        @"(?:^|/)(?:tests?|testassets|samples|benchmarks|perf|obj|bin)(?:/|$)|(?:Tests|Test|FunctionalTests|E2ETests|E2E\.Tests)/",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex Hunk = new(@"^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@", RegexOptions.Compiled);
    private static readonly Regex PositiveIntPattern = new(@"\A[1-9][0-9]*\z", RegexOptions.Compiled);
    private static readonly Regex PublicApiPathPattern = new(@"/ref/[^/]+\.cs$|/PublicAPI\.(?:Shipped|Unshipped)\.txt$", RegexOptions.Compiled);
    private static readonly Regex DefaultsPathPattern = new(@"(?:Options|Defaults|Configuration|Constants)\.cs$", RegexOptions.Compiled);
    private static readonly Regex AnalyzersPathPattern = new(@"/(?:Analyzers|Diagnostics)/|(?:DiagnosticDescriptors|DiagnosticIds)\.cs$", RegexOptions.Compiled);
    private static readonly Regex TargetFrameworkPattern = new(@"<TargetFrameworks?>", RegexOptions.Compiled);
    private static readonly Regex DefaultsLinePattern = new(
        @"\[DefaultValue(?:Attribute)?\s*\(|\b(?:Default\w*|Configure\w*|GetSection|GetValue|GetConnectionString)\s*(?:<[^>]+>)?\s*[=(]|\bpublic\s+.*\{\s*get;\s*(?:set;|init;)\s*\}\s*=",
        RegexOptions.Compiled);
    private static readonly Regex PublicTypeLinePattern = new(
        @"\A\s*(?:public|protected)\s+(?:(?:static|sealed|abstract|partial|readonly)\s+)*(?:class|interface|struct|record|enum|delegate)\b",
        RegexOptions.Compiled);
    private static readonly Regex BreakingLabelPattern = new(@"\Abreaking[- ]change\z", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly (string Kind, Regex Pattern)[] BodySignals =
    [
        ("explicit_breaking", new Regex(@"\bbreaking[- ]change\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("explicit_user_facing", new Regex(@"\b(?:user[- ]facing|new default|configuration behavior|migration (?:guidance|required))\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
    ];

    public static JsonObject SourcePreflight(string repository, string number, JsonNode? prNode, Config? settings = null)
    {
        settings ??= Config.Load();
        int? parsedNumber = PositiveIntPattern.IsMatch(number) ? int.Parse(number) : null;
        var result = new JsonObject
        {
            ["schema_version"] = 1,
            ["source_repository"] = repository,
            ["requested_pr_number"] = number,
            ["source_pr_number"] = parsedNumber,
            ["status"] = "invalid",
            ["reason"] = "The request does not identify an existing source pull request.",
        };

        if (!settings.IsSourceRepository(repository) || parsedNumber is null || prNode is null)
            return result;

        if (prNode is not JsonObject pr
            || pr["number"]?.GetValueKind() != JsonValueKind.Number
            || !pr["number"]!.AsValue().TryGetValue<int>(out var prNum)
            || prNum != parsedNumber.Value)
        {
            throw new ArgumentException("Source PR metadata does not match the requested pull request.");
        }

        var @base = pr["base"] as JsonObject;
        var baseRepoName = (@base?["repo"] as JsonObject)?["full_name"]?.GetValueKind() == JsonValueKind.String
            ? (@base!["repo"] as JsonObject)!["full_name"]!.GetValue<string>()
            : null;
        if (!settings.IsSourceRepository(baseRepoName))
            throw new ArgumentException("Source PR metadata describes another repository.");

        var parts = new List<string>
        {
            GetString(pr, "title") ?? string.Empty,
            GetString(pr, "body") ?? string.Empty,
        };
        if (pr["labels"] is JsonArray labels)
        {
            foreach (var label in labels.OfType<JsonObject>())
            {
                if (GetString(label, "name") is { Length: > 0 } name)
                    parts.Add(name);
            }
        }

        var metadata = string.Join('\n', parts);
        var merged = pr["merged"]?.GetValueKind() == JsonValueKind.True;
        var mergedAt = GetString(pr, "merged_at");
        var baseRef = @base is not null ? GetString(@base, "ref") : null;

        if (Restricted.IsMatch(metadata))
        {
            result["status"] = "restricted";
            result["reason"] = "Automated documentation processing is excluded for this change.";
        }
        else if (!merged || string.IsNullOrEmpty(mergedAt))
        {
            result["status"] = "ineligible";
            result["reason"] = "The source pull request is not merged.";
        }
        else if (baseRef != settings.SourceBaseBranch)
        {
            result["status"] = "ineligible";
            result["reason"] = $"The source pull request was not merged into {settings.SourceBaseBranch}.";
        }
        else
        {
            result["status"] = "eligible";
            result["reason"] = $"The source pull request was merged into {settings.SourceBaseBranch}.";
        }

        return result;
    }

    public static List<(string Side, int Line, string Text)> ChangedLines(string patch)
    {
        var lines = new List<(string Side, int Line, string Text)>();
        var oldLine = 0;
        var newLine = 0;
        var inHunk = false;

        foreach (var text in SplitLines(patch))
        {
            var match = Hunk.Match(text);
            if (match.Success)
            {
                oldLine = int.Parse(match.Groups[1].Value);
                newLine = int.Parse(match.Groups[3].Value);
                inHunk = true;
            }
            else if (inHunk && text.StartsWith('+'))
            {
                lines.Add(("new", newLine, text[1..]));
                newLine++;
            }
            else if (inHunk && text.StartsWith('-'))
            {
                lines.Add(("old", oldLine, text[1..]));
                oldLine++;
            }
            else if (inHunk && text.StartsWith(' '))
            {
                oldLine++;
                newLine++;
            }
        }

        return lines;
    }

    public static string PatchStatus(JsonObject file)
    {
        var patch = GetString(file, "patch");
        if (string.IsNullOrEmpty(patch))
            return "missing";

        var lines = ChangedLines(patch);
        var additions = file["additions"]?.GetValue<int>() ?? -1;
        var deletions = file["deletions"]?.GetValue<int>() ?? -1;
        if (lines.Count(l => l.Side == "new") != additions || lines.Count(l => l.Side == "old") != deletions)
            return "incomplete";

        int? expectedOld = null, expectedNew = null;
        int actualOld = 0, actualNew = 0;
        foreach (var text in SplitLines(patch))
        {
            var match = Hunk.Match(text);
            if (match.Success)
            {
                if (expectedOld is not null && (actualOld != expectedOld || actualNew != expectedNew))
                    return "incomplete";
                expectedOld = match.Groups[2].Success ? int.Parse(match.Groups[2].Value) : 1;
                expectedNew = match.Groups[4].Success ? int.Parse(match.Groups[4].Value) : 1;
                actualOld = 0;
                actualNew = 0;
            }
            else if (expectedOld is not null)
            {
                if (text.StartsWith(' ') || text.StartsWith('-'))
                    actualOld++;
                if (text.StartsWith(' ') || text.StartsWith('+'))
                    actualNew++;
            }
        }

        if (expectedOld is null || actualOld != expectedOld || actualNew != expectedNew)
            return "incomplete";
        return "available";
    }

    public static JsonObject ComputeSignals(JsonObject pr, JsonArray files, Config? settings = null)
    {
        settings ??= Config.Load();
        var evidence = new JsonArray();
        var missing = new JsonArray();

        foreach (var file in files.OfType<JsonObject>())
        {
            var filename = file["filename"]!.GetValue<string>();
            var previous = GetString(file, "previous_filename") ?? filename;
            string[] paths = [filename, previous];

            if (NonShipping.IsMatch(filename) || !(filename.StartsWith("src/", StringComparison.Ordinal) || filename is "Directory.Build.props" or "Directory.Build.targets"))
                continue;

            var categories = new SortedSet<string>(StringComparer.Ordinal);
            if (paths.Any(p => PublicApiPathPattern.IsMatch(p)))
                categories.Add("public_api");
            if (paths.Any(p => p.StartsWith("src/ProjectTemplates/", StringComparison.Ordinal) && (p.Contains("/content/", StringComparison.Ordinal) || p.Contains("/.template.config/", StringComparison.Ordinal))))
                categories.Add("project_template");
            if (paths.Any(p => DefaultsPathPattern.IsMatch(p)))
                categories.Add("defaults_configuration");
            if (paths.Any(p => AnalyzersPathPattern.IsMatch(p)))
                categories.Add("analyzers_diagnostics");

            var lines = ChangedLines(GetString(file, "patch") ?? string.Empty);
            foreach (var (side, line, text) in lines)
            {
                if ((filename.EndsWith(".csproj", StringComparison.Ordinal) || filename.EndsWith(".props", StringComparison.Ordinal) || filename.EndsWith(".targets", StringComparison.Ordinal))
                    && TargetFrameworkPattern.IsMatch(text))
                {
                    evidence.Add(new JsonObject
                    {
                        ["kind"] = "target_framework",
                        ["file"] = filename,
                        ["side"] = side,
                        ["line"] = line,
                        ["text"] = text,
                    });
                }

                if (filename.EndsWith(".cs", StringComparison.Ordinal) && DefaultsLinePattern.IsMatch(text))
                    categories.Add("defaults_configuration");

                if (filename.EndsWith(".cs", StringComparison.Ordinal) && PublicTypeLinePattern.IsMatch(text))
                    categories.Add("public_api");
            }

            foreach (var kind in categories)
            {
                var relevant = lines
                    .Where(l => !string.IsNullOrWhiteSpace(l.Text) && !IsCommentLine(l.Text))
                    .ToList();
                var lineNodes = new JsonArray();
                foreach (var item in relevant.Take(8))
                {
                    lineNodes.Add(new JsonObject
                    {
                        ["side"] = item.Side,
                        ["line"] = item.Line,
                        ["text"] = item.Text,
                    });
                }
                evidence.Add(new JsonObject
                {
                    ["kind"] = kind,
                    ["file"] = filename,
                    ["basis"] = "candidate_requires_review",
                    ["lines"] = lineNodes,
                    ["more_matching_lines"] = relevant.Count > 8,
                });
            }

            var status = PatchStatus(file);
            if (status != "available")
            {
                missing.Add(new JsonObject
                {
                    ["file"] = filename,
                    ["patch_status"] = status,
                });
            }
        }

        foreach (var field in new[] { "title", "body" })
        {
            var fieldText = GetString(pr, field) ?? string.Empty;
            var fieldLines = SplitLines(fieldText);
            foreach (var (kind, pattern) in BodySignals)
            {
                for (var i = 0; i < fieldLines.Count; i++)
                {
                    if (pattern.IsMatch(fieldLines[i]))
                    {
                        evidence.Add(new JsonObject
                        {
                            ["kind"] = kind,
                            ["field"] = field,
                            ["line"] = i + 1,
                            ["text"] = fieldLines[i],
                        });
                    }
                }
            }
        }

        if (pr["labels"] is JsonArray labels)
        {
            foreach (var label in labels.OfType<JsonObject>())
            {
                var name = GetString(label, "name") ?? string.Empty;
                if (BreakingLabelPattern.IsMatch(name))
                {
                    evidence.Add(new JsonObject
                    {
                        ["kind"] = "explicit_breaking",
                        ["field"] = "labels",
                        ["text"] = name,
                    });
                }
            }
        }

        var changedFilesCount = pr["changed_files"]?.GetValueKind() == JsonValueKind.Number
            ? pr["changed_files"]!.GetValue<int>()
            : -1;
        var complete = files.Count == changedFilesCount;

        return new JsonObject
        {
            ["schema_version"] = 1,
            ["source_repository"] = settings.SourceRepository,
            ["source_pr_number"] = pr["number"]!.GetValue<int>(),
            ["recommendation"] = evidence.Count > 0 || missing.Count > 0 || !complete ? "review_evidence" : "no_signal",
            ["evidence"] = evidence,
            ["missing_patches"] = missing,
            ["file_list_complete"] = complete,
            ["confidence_floors_when_confirmed"] = new JsonObject
            {
                ["public_api"] = 70,
                ["project_template"] = 70,
                ["defaults_configuration"] = 75,
                ["explicit_breaking"] = 80,
            },
        };
    }

    public static JsonObject BuildContext(JsonObject pr, JsonArray files, Config? settings = null)
    {
        settings ??= Config.Load();
        var user = pr["user"] as JsonObject;
        var milestone = pr["milestone"] as JsonObject;
        var @base = pr["base"] as JsonObject;
        var head = pr["head"] as JsonObject;

        var labelArray = new JsonArray();
        if (pr["labels"] is JsonArray labels)
        {
            foreach (var label in labels.OfType<JsonObject>())
            {
                if (GetString(label, "name") is { Length: > 0 } name)
                    labelArray.Add(name);
            }
        }

        var changedFilesArray = new JsonArray();
        foreach (var file in files.OfType<JsonObject>())
        {
            changedFilesArray.Add(new JsonObject
            {
                ["filename"] = file["filename"]?.DeepClone(),
                ["previous_filename"] = file["previous_filename"]?.DeepClone(),
                ["status"] = file["status"]?.DeepClone(),
                ["additions"] = file["additions"]?.DeepClone(),
                ["deletions"] = file["deletions"]?.DeepClone(),
                ["changes"] = file["changes"]?.DeepClone(),
                ["sha"] = file["sha"]?.DeepClone(),
                ["patch_status"] = PatchStatus(file),
            });
        }

        return new JsonObject
        {
            ["schema_version"] = 1,
            ["source_repository"] = settings.SourceRepository,
            ["number"] = pr["number"]?.DeepClone(),
            ["html_url"] = pr["html_url"]?.DeepClone(),
            ["title"] = pr["title"]?.DeepClone(),
            ["body"] = pr["body"]?.DeepClone(),
            ["state"] = pr["state"]?.DeepClone(),
            ["merged"] = pr["merged"]?.DeepClone(),
            ["merged_at"] = pr["merged_at"]?.DeepClone(),
            ["merge_commit_sha"] = pr["merge_commit_sha"]?.DeepClone(),
            ["author"] = new JsonObject
            {
                ["login"] = user?["login"]?.DeepClone(),
                ["type"] = user?["type"]?.DeepClone(),
            },
            ["milestone"] = new JsonObject
            {
                ["title"] = milestone?["title"]?.DeepClone(),
                ["number"] = milestone?["number"]?.DeepClone(),
            },
            ["labels"] = labelArray,
            ["base"] = new JsonObject
            {
                ["ref"] = @base?["ref"]?.DeepClone(),
                ["sha"] = @base?["sha"]?.DeepClone(),
                ["repository"] = (@base?["repo"] as JsonObject)?["full_name"]?.DeepClone(),
            },
            ["head"] = new JsonObject
            {
                ["ref"] = head?["ref"]?.DeepClone(),
                ["sha"] = head?["sha"]?.DeepClone(),
                ["repository"] = (head?["repo"] as JsonObject)?["full_name"]?.DeepClone(),
            },
            ["changed_file_count"] = pr["changed_files"]?.DeepClone(),
            ["cached_file_count"] = files.Count,
            ["changed_files"] = changedFilesArray,
        };
    }

    public static JsonObject PrepareContext(
        string repository,
        string number,
        string directory,
        Func<string, JsonNode?>? api = null,
        bool metadataOnly = false,
        Config? settings = null)
    {
        settings ??= Config.Load();
        api ??= endpoint => GitHubApi.Get(endpoint);
        Directory.CreateDirectory(directory);

        var pr = settings.IsSourceRepository(repository) && PositiveIntPattern.IsMatch(number)
            ? api($"/repos/{repository}/pulls/{number}")
            : null;

        var gate = SourcePreflight(repository, number, pr, settings);
        GitHubApi.WriteJson(Path.Combine(directory, "source-preflight.json"), gate);
        GitHubApi.WriteJson(Path.Combine(directory, "existing-draft.json"), new JsonObject
        {
            ["found"] = false,
            ["blocked"] = false,
        });

        if (GetString(gate, "status") != "eligible")
            return gate;

        var prObject = (JsonObject)pr!;
        GitHubApi.WriteJson(Path.Combine(directory, "source-pr.json"), prObject);
        if (metadataOnly)
            return gate;

        PrepareAnalysis(repository, number, directory, prObject, api, settings);
        return gate;
    }

    public static void PrepareAnalysis(
        string repository,
        string number,
        string directory,
        JsonObject pr,
        Func<string, JsonNode?>? api = null,
        Config? settings = null)
    {
        settings ??= Config.Load();
        api ??= endpoint => GitHubApi.Get(endpoint);
        var filesNode = api($"/repos/{repository}/pulls/{number}/files?per_page=100");
        if (filesNode is not JsonArray files || files.Any(item => item is not JsonObject))
            throw new ArgumentException("Changed-file metadata must be a JSON array of objects.");

        GitHubApi.WriteJson(Path.Combine(directory, "pr.json"), BuildContext(pr, files, settings));
        GitHubApi.WriteJson(Path.Combine(directory, "files.json"), files);
        GitHubApi.WriteJson(Path.Combine(directory, "signals.json"), ComputeSignals(pr, files, settings));
    }

    private static bool IsCommentLine(string text)
    {
        var trimmed = text.TrimStart();
        return trimmed.StartsWith("//", StringComparison.Ordinal)
            || trimmed.StartsWith("#nullable", StringComparison.Ordinal)
            || trimmed.StartsWith("# Public API", StringComparison.Ordinal)
            || trimmed.StartsWith("/*", StringComparison.Ordinal)
            || trimmed.StartsWith("*", StringComparison.Ordinal);
    }

    private static List<string> SplitLines(string text)
    {
        var result = new List<string>();
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
            result.Add(line);
        return result;
    }

    private static string? GetString(JsonObject obj, string key)
        => obj[key]?.GetValueKind() == JsonValueKind.String ? obj[key]!.GetValue<string>() : null;
}
