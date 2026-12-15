#!/usr/bin/env dotnet
#:include Lib/CliArgs.cs
#:include Lib/Config.cs
#:include Lib/GitHubApi.cs
#:include Lib/FindExistingDraft.cs
#:include Lib/ValidateOutcome.cs

using System.Text.Json;
using System.Text.Json.Nodes;
using ArcadeSkills.PrDocsCheck;

var (options, flags) = CliArgs.Parse(args, new HashSet<string>(StringComparer.Ordinal) { "--preflight", "--validate-live" });
var agentOutputPath = CliArgs.Require(options, "--agent-output");
var sourceRepository = CliArgs.Require(options, "--source-repository");
var sourcePrNumberText = CliArgs.Require(options, "--source-pr-number");
var createdPrUrl = CliArgs.Optional(options, "--created-pr-url", "")!;
var docsPrMetadataPath = CliArgs.Optional(options, "--docs-pr-metadata");
var docsPrAuthor = CliArgs.Optional(options, "--docs-pr-author", "")!;
var safeOutputsResult = CliArgs.Optional(options, "--safe-outputs-result", "success")!;
var safeOutputsItemsFailed = CliArgs.Optional(options, "--safe-outputs-items-failed", "0")!;
var expectedExistingDraftPath = CliArgs.Optional(options, "--expected-existing-draft");
var sourcePreflightPath = CliArgs.Optional(options, "--source-preflight");
var workspaceEvidencePath = CliArgs.Optional(options, "--workspace-evidence");
var outputPath = CliArgs.Optional(options, "--output");
var isPreflight = flags.Contains("--preflight");
var validateLive = flags.Contains("--validate-live");

JsonObject? outcome = null;

try
{
    var payload = LoadJson(agentOutputPath);
    var sourcePreflight = sourcePreflightPath is not null ? LoadJson(sourcePreflightPath) : null;

    if (sourcePreflight is JsonObject spObj && spObj["status"]?.GetValueKind() == JsonValueKind.String && spObj["status"]!.GetValue<string>() == "invalid")
    {
        if (!isPreflight)
            throw new OutcomeValidationException("Invalid source requests cannot notify a source PR.");
        if (spObj["source_repository"]?.GetValue<string>() != sourceRepository
            || spObj["requested_pr_number"]?.GetValue<string>() != sourcePrNumberText)
            throw new OutcomeValidationException("Invalid source preflight does not match the request.");
        if (OutcomeValidator.Items(payload).Count != 1 || OutcomeValidator.Count(payload, "noop") != 1)
            throw new OutcomeValidationException("Invalid source requests require only one noop.");
        return 0;
    }

    var parsedNumber = sourcePrNumberText.All(char.IsAsciiDigit) && int.TryParse(sourcePrNumberText, out var n)
        ? JsonValue.Create(n)
        : null;
    var sourcePrNumber = OutcomeValidator.PositiveInt(parsedNumber, "Source PR number");
    var settings = Config.Load();
    if (!settings.IsSourceRepository(sourceRepository))
        throw new OutcomeValidationException("Unexpected source repository.");

    var expectedExistingDraft = expectedExistingDraftPath is not null ? LoadJson(expectedExistingDraftPath) : null;
    var workspaceEvidence = workspaceEvidencePath is not null ? LoadJson(workspaceEvidencePath) : null;

    if (isPreflight)
    {
        if (expectedExistingDraft is null)
            throw new OutcomeValidationException("--expected-existing-draft is required with --preflight.");
        OutcomeValidator.ValidatePreflight(payload, sourcePrNumber, expectedExistingDraft, sourcePreflight, workspaceEvidence, settings);
        if (validateLive && (OutcomeValidator.Count(payload, "create_pull_request") > 0 || OutcomeValidator.Count(payload, "push_to_pull_request_branch") > 0))
        {
            var pulls = GitHubApi.Get($"/repos/{settings.DocsRepository}/pulls?state=open&per_page=100");
            OutcomeValidator.ValidateLiveDraft(expectedExistingDraft, pulls, sourceRepository, sourcePrNumber, docsPrAuthor, settings);
        }
        return 0;
    }

    if (outputPath is null)
        throw new OutcomeValidationException("--output is required unless --preflight is used.");

    var metadata = docsPrMetadataPath is not null ? LoadJson(docsPrMetadataPath) : null;
    outcome = OutcomeValidator.BuildOutcome(
        payload,
        sourceRepository,
        sourcePrNumber,
        createdPrUrl,
        metadata,
        expectedExistingDraft,
        docsPrAuthor,
        safeOutputsResult,
        JsonValue.Create(safeOutputsItemsFailed),
        sourcePreflight,
        workspaceEvidence,
        settings);
}
catch (OutcomeValidationException error)
{
    if (isPreflight)
    {
        Console.WriteLine($"::error::{error.Message}");
        return 1;
    }
    outcome = new JsonObject
    {
        ["allow_comment"] = false,
        ["diagnostic"] = error.Message,
        ["render_kind"] = "invalid",
        ["source_pr_number"] = sourcePrNumberText,
    };
}

if (outputPath is null)
    throw new OutcomeValidationException("--output is required unless --preflight is used.");
GitHubApi.WriteJson(outputPath, outcome!);
return 0;

static JsonNode? LoadJson(string path)
{
    try
    {
        return GitHubApi.ParseJsonFile(path);
    }
    catch (FileNotFoundException error)
    {
        throw new OutcomeValidationException(error.Message);
    }
    catch (JsonException error)
    {
        throw new OutcomeValidationException($"Invalid JSON in {path}: {error.Message}.");
    }
}
