using System.Text.RegularExpressions;

namespace ArcadeSkills.PrDocsCheck;

public sealed record Config(
    string SourceRepository,
    string SourceBaseBranch,
    string DocsRepository,
    string DocsHeadRepository,
    string DocsBaseBranch,
    string DocsBranchPrefix,
    bool CreateAsDrafts)
{
    private static readonly Regex RepositoryPattern = new(@"\A[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z", RegexOptions.Compiled);
    private static readonly Regex BranchPattern = new(@"\A[A-Za-z0-9._/-]+\z", RegexOptions.Compiled);

    public bool IsSourceRepository(string? repository)
        => repository is not null && string.Equals(repository, SourceRepository, StringComparison.OrdinalIgnoreCase);

    public Regex DocsBranchPattern(int sourcePrNumber)
        => new($@"\A{Regex.Escape(DocsBranchPrefix)}{sourcePrNumber}(?:-[a-f0-9]+)?\z");

    public Regex DocsPrUrlPattern()
        => new($@"\Ahttps://github\.com/{Regex.Escape(DocsRepository)}/pull/([1-9][0-9]*)\z");

    public static Config Load(Func<string, string?>? getEnv = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;
        var sourceRepo = RequireValue(getEnv, "PR_DOCS_CHECK_SOURCE_REPOSITORY", isRepo: true);
        var sourceBase = RequireValue(getEnv, "PR_DOCS_CHECK_SOURCE_BASE_BRANCH", isRepo: false);
        var docsRepo = RequireValue(getEnv, "PR_DOCS_CHECK_DOCS_REPOSITORY", isRepo: true);
        var docsHeadRepo = RequireValue(getEnv, "PR_DOCS_CHECK_DOCS_HEAD_REPOSITORY", isRepo: true);
        var docsBase = RequireValue(getEnv, "PR_DOCS_CHECK_DOCS_BASE_BRANCH", isRepo: false);
        var docsBranchPrefix = RequireValue(getEnv, "PR_DOCS_CHECK_DOCS_BRANCH_PREFIX", isRepo: false);

        if (string.Equals(docsRepo, docsHeadRepo, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("PR_DOCS_CHECK_DOCS_HEAD_REPOSITORY must be a distinct fork of PR_DOCS_CHECK_DOCS_REPOSITORY.");

        var rawDraft = getEnv("PR_DOCS_CHECK_CREATE_AS_DRAFTS");
        var createAsDrafts = ParseOptionalBool(rawDraft, "PR_DOCS_CHECK_CREATE_AS_DRAFTS", defaultValue: false);

        return new Config(sourceRepo, sourceBase, docsRepo, docsHeadRepo, docsBase, docsBranchPrefix, createAsDrafts);
    }

    private static string RequireValue(Func<string, string?> getEnv, string variable, bool isRepo)
    {
        var value = getEnv(variable) ?? string.Empty;
        if (string.IsNullOrEmpty(value))
            throw new ArgumentException($"Missing required configuration {variable}.");
        var pattern = isRepo ? RepositoryPattern : BranchPattern;
        if (!pattern.IsMatch(value) || value.Contains("..", StringComparison.Ordinal))
            throw new ArgumentException($"Invalid configuration {variable}: '{value}'.");
        return value;
    }

    private static bool ParseOptionalBool(string? value, string variable, bool defaultValue)
    {
        if (string.IsNullOrWhiteSpace(value))
            return defaultValue;
        if (string.Equals(value, "true", StringComparison.OrdinalIgnoreCase))
            return true;
        if (string.Equals(value, "false", StringComparison.OrdinalIgnoreCase))
            return false;
        throw new ArgumentException($"Invalid boolean configuration {variable}: '{value}'.");
    }
}
