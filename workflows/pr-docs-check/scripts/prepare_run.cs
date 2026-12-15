#!/usr/bin/env dotnet
#:include Lib/CliArgs.cs
#:include Lib/Config.cs
#:include Lib/GitHubApi.cs
#:include Lib/FindExistingDraft.cs
#:include Lib/PrepareContext.cs
#:include Lib/ValidateOutcome.cs
#:include Lib/PrepareRun.cs

using System.Text;
using System.Text.Json.Nodes;
using ArcadeSkills.PrDocsCheck;

var (options, _) = CliArgs.Parse(args);
var outputDirectory = CliArgs.Require(options, "--output-directory");
var allowedAuthor = CliArgs.Require(options, "--allowed-author");
var eventPath = CliArgs.Optional(options, "--event-path");
var sourceRepository = CliArgs.Optional(options, "--source-repository");
var sourcePrNumber = CliArgs.Optional(options, "--source-pr-number");
var existingDraft = CliArgs.Optional(options, "--existing-draft", "skip")!;

string repository;
string number;
string mode;

if (eventPath is not null)
{
    if (sourceRepository is not null || sourcePrNumber is not null)
        throw new ArgumentException("Event requests cannot also specify a source PR.");
    var eventName = CliArgs.Require(options, "--event-name");
    var workflowRepository = CliArgs.Require(options, "--workflow-repository");
    var eventJson = (JsonObject)GitHubApi.ParseJsonFile(eventPath)!;
    (repository, number, mode) = RunPreparer.ResolveRequest(eventName, eventJson, workflowRepository);
}
else
{
    if (sourceRepository is null || sourcePrNumber is null)
        throw new ArgumentException("Specify an event request or a source repository and PR number.");
    repository = sourceRepository;
    number = sourcePrNumber;
    mode = existingDraft;
}

var result = RunPreparer.PrepareRun(repository, number, outputDirectory, mode, allowedAuthor);
var githubOutput = Environment.GetEnvironmentVariable("GITHUB_OUTPUT")
    ?? throw new InvalidOperationException("GITHUB_OUTPUT is not set.");
File.AppendAllText(
    githubOutput,
    $"analyze={result.Analyze.ToString().ToLowerInvariant()}\n" +
    $"head_sha={result.HeadSha}\n" +
    $"docs_pr_number={result.DocsPrNumber}\n" +
    $"source_repository={repository}\n" +
    $"source_pr_number={number}\n",
    new UTF8Encoding(false));

if (!string.IsNullOrEmpty(result.Summary))
{
    var githubSummary = Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY")
        ?? throw new InvalidOperationException("GITHUB_STEP_SUMMARY is not set.");
    File.AppendAllText(githubSummary, result.Summary, new UTF8Encoding(false));
}
