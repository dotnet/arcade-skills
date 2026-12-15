using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ArcadeSkills.PrDocsCheck;

public sealed class VersionResolutionException(string message) : ArgumentException(message);

public static class TargetVersionResolver
{
    public static readonly IReadOnlyDictionary<string, string> DefaultPolicy = new Dictionary<string, string>
    {
        ["main_version"] = "12.0",
        ["release_branch_pattern"] = @"^release/(?<version>[0-9]+\.0)$",
        ["milestone_version_pattern"] = @"^(?<version>[0-9]+\.0)(?:\b|[- ].*)",
        ["docs_moniker_prefix"] = "",
        ["migration_directory"] = "",
        ["breaking_changes_directory"] = "",
        ["release_notes_directory"] = "",
    };

    private static readonly HashSet<string> RequiredKeys =
    [
        "main_version",
        "release_branch_pattern",
        "milestone_version_pattern",
    ];

    private static readonly Regex VersionPattern = new(@"\A([0-9]+)\.([0-9]+)\z", RegexOptions.Compiled);
    private static readonly Regex PythonNamedGroupPattern = new(@"\(\?P<([A-Za-z_][A-Za-z0-9_]*)>", RegexOptions.Compiled);
    private static readonly Regex PlaceholderPattern = new(@"\{([^{}]*)\}", RegexOptions.Compiled);

    public static Dictionary<string, string> PolicyFromEnvironment(Func<string, string?>? getEnv = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, defaultValue) in DefaultPolicy)
        {
            var envVal = getEnv($"PR_DOCS_CHECK_{key.ToUpperInvariant()}");
            result[key] = !string.IsNullOrEmpty(envVal) ? envVal : defaultValue;
        }
        return result;
    }

    public static JsonObject Resolve(
        IReadOnlyDictionary<string, string> policy,
        JsonObject pullRequest,
        JsonNode? releaseBranches,
        string? sourceBaseBranch = null,
        string? docsBaseBranch = null)
    {
        if (sourceBaseBranch is null || docsBaseBranch is null)
        {
            var settings = Config.Load();
            sourceBaseBranch ??= settings.SourceBaseBranch;
            docsBaseBranch ??= settings.DocsBaseBranch;
        }

        var mainVersion = PolicyValue(policy, "main_version");
        var releasePattern = CompilePattern(policy, "release_branch_pattern", RegexOptions.None);
        var milestonePattern = CompilePattern(policy, "milestone_version_pattern", RegexOptions.IgnoreCase);
        var monikerPrefix = PolicyValue(policy, "docs_moniker_prefix");

        var baseRef = (pullRequest["base"] as JsonObject)?["ref"]?.GetValueKind() == JsonValueKind.String
            ? ((JsonObject)pullRequest["base"]!)["ref"]!.GetValue<string>()
            : null;
        if (string.IsNullOrEmpty(baseRef))
            throw new VersionResolutionException("Pull request base.ref must be a non-empty string.");

        var observedVersions = new List<(int Major, int Minor)>();
        var observedReleaseBranches = new List<string>();
        foreach (var branchName in ExtractBranchNames(releaseBranches))
        {
            var match = FullMatch(releasePattern, branchName);
            if (match is null)
                continue;
            observedVersions.Add(ParseVersion(match.Groups["version"].Value, $"Version from {branchName}"));
            observedReleaseBranches.Add(branchName);
        }

        if (observedVersions.Count == 0)
            throw new VersionResolutionException("No release branches matched the configured release-branch-pattern.");

        var highestRelease = observedVersions.Max();
        var configuredMain = ParseVersion(mainVersion, "main-version");
        var expectedMain = (Major: highestRelease.Major + 1, Minor: 0);
        if (configuredMain != expectedMain)
        {
            throw new VersionResolutionException(
                $"Configured main-version {mainVersion} disagrees with the highest release branch " +
                $"{highestRelease.Major}.{highestRelease.Minor}; expected {expectedMain.Major}.{expectedMain.Minor}.");
        }

        (int Major, int Minor) resolved;
        string resolution;
        if (baseRef == sourceBaseBranch)
        {
            resolved = configuredMain;
            resolution = "configured_main_verified_by_release_branches";
        }
        else
        {
            var baseMatch = FullMatch(releasePattern, baseRef);
            if (baseMatch is null)
                throw new VersionResolutionException($"Unsupported pull request base branch: {baseRef}.");
            resolved = ParseVersion(baseMatch.Groups["version"].Value, "Pull request base version");
            resolution = "source_release_branch";
        }

        var milestoneTitle = (pullRequest["milestone"] as JsonObject)?["title"]?.GetValueKind() == JsonValueKind.String
            ? ((JsonObject)pullRequest["milestone"]!)["title"]!.GetValue<string>()
            : null;
        (int Major, int Minor)? milestoneVersion = null;
        if (!string.IsNullOrEmpty(milestoneTitle))
        {
            var milestoneMatch = milestonePattern.Match(milestoneTitle);
            if (milestoneMatch.Success && milestoneMatch.Index == 0)
            {
                var version = milestoneMatch.Groups["version"].Value;
                milestoneVersion = ParseVersion(version, "Milestone version");
                if (milestoneVersion != resolved)
                {
                    throw new VersionResolutionException(
                        $"Milestone '{milestoneTitle}' resolves to {version}, but base branch '{baseRef}' " +
                        $"resolves to {resolved.Major}.{resolved.Minor}.");
                }
            }
        }

        var versionText = $"{resolved.Major}.{resolved.Minor}";
        var previousVersion = $"{resolved.Major - 1}.0";
        var placeholders = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["version"] = versionText,
            ["version_compact"] = versionText.Replace(".", "", StringComparison.Ordinal),
            ["previous_version"] = previousVersion,
            ["previous_compact"] = previousVersion.Replace(".", "", StringComparison.Ordinal),
            ["major"] = resolved.Major.ToString(),
        };

        observedReleaseBranches.Sort(StringComparer.Ordinal);
        var observedArray = new JsonArray();
        foreach (var branch in observedReleaseBranches)
            observedArray.Add(branch);

        return new JsonObject
        {
            ["schema_version"] = 1,
            ["source_pr_base"] = baseRef,
            ["target_version"] = versionText,
            ["previous_version"] = previousVersion,
            ["docs_moniker"] = !string.IsNullOrEmpty(monikerPrefix) ? $"{monikerPrefix}{versionText}" : "",
            ["docs_moniker_range"] = !string.IsNullOrEmpty(monikerPrefix) ? $">= {monikerPrefix}{versionText}" : "",
            ["docs_base_branch"] = docsBaseBranch,
            ["migration_directory"] = RenderDirectory(policy, "migration_directory", placeholders),
            ["breaking_changes_directory"] = RenderDirectory(policy, "breaking_changes_directory", placeholders),
            ["release_notes_directory"] = RenderDirectory(policy, "release_notes_directory", placeholders),
            ["resolution"] = resolution,
            ["configured_main_version"] = mainVersion,
            ["highest_observed_release_version"] = $"{highestRelease.Major}.{highestRelease.Minor}",
            ["observed_release_branches"] = observedArray,
            ["milestone"] = milestoneTitle,
            ["milestone_corroborated"] = milestoneVersion is not null,
        };
    }

    private static string PolicyValue(IReadOnlyDictionary<string, string> policy, string name)
    {
        var value = policy.TryGetValue(name, out var v) ? v : string.Empty;
        if (value is null || (RequiredKeys.Contains(name) && string.IsNullOrEmpty(value)))
            throw new VersionResolutionException($"Policy value {name} must be a non-empty string.");
        return value;
    }

    private static Regex CompilePattern(IReadOnlyDictionary<string, string> policy, string name, RegexOptions options)
    {
        var raw = PythonNamedGroupPattern.Replace(PolicyValue(policy, name), "(?<$1>");
        Regex regex;
        try
        {
            regex = new Regex(raw, options);
        }
        catch (ArgumentException error)
        {
            throw new VersionResolutionException($"Policy value {name} is not a valid regular expression: {error.Message}.");
        }
        if (!regex.GetGroupNames().Contains("version", StringComparer.Ordinal))
            throw new VersionResolutionException($"Policy value {name} must define a named version group.");
        return regex;
    }

    private static Match? FullMatch(Regex regex, string input)
    {
        var match = regex.Match(input);
        return match.Success && match.Index == 0 && match.Length == input.Length ? match : null;
    }

    private static string RenderDirectory(
        IReadOnlyDictionary<string, string> policy, string name, Dictionary<string, string> placeholders)
    {
        var template = PolicyValue(policy, name);
        if (string.IsNullOrEmpty(template))
            return string.Empty;

        var stripped = PlaceholderPattern.Replace(template, string.Empty);
        if (stripped.Contains('{') || stripped.Contains('}'))
        {
            var keys = string.Join(", ", placeholders.Keys.OrderBy(k => k, StringComparer.Ordinal));
            throw new VersionResolutionException($"Policy value {name} may only use [{keys}] placeholders.");
        }

        var directory = PlaceholderPattern.Replace(template, m =>
        {
            var key = m.Groups[1].Value;
            if (!placeholders.TryGetValue(key, out var replacement))
            {
                var keys = string.Join(", ", placeholders.Keys.OrderBy(k => k, StringComparer.Ordinal));
                throw new VersionResolutionException($"Policy value {name} may only use [{keys}] placeholders.");
            }
            return replacement;
        });

        if (directory.StartsWith('/') || directory.Split('/').Contains("..", StringComparer.Ordinal))
            throw new VersionResolutionException($"Policy value {name} must be a relative path inside the docs repository.");
        return directory;
    }

    private static (int Major, int Minor) ParseVersion(string value, string fieldName)
    {
        var match = VersionPattern.Match(value);
        if (!match.Success)
            throw new VersionResolutionException($"{fieldName} must be a major.minor version; received '{value}'.");
        return (int.Parse(match.Groups[1].Value), int.Parse(match.Groups[2].Value));
    }

    private static List<string> ExtractBranchNames(JsonNode? payload)
    {
        if (payload is not JsonArray array)
            throw new VersionResolutionException("Release branch payload must be a JSON array.");

        var names = new List<string>();
        foreach (var entry in array)
        {
            if (entry?.GetValueKind() == JsonValueKind.String)
                names.Add(entry.GetValue<string>());
            else if (entry is JsonObject obj && obj["name"]?.GetValueKind() == JsonValueKind.String)
                names.Add(obj["name"]!.GetValue<string>());
            else
                throw new VersionResolutionException("Every release branch entry must be a string or an object with a name.");
        }
        return names;
    }
}
