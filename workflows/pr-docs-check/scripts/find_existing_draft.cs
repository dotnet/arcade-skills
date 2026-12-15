#!/usr/bin/env dotnet
#:include Lib/CliArgs.cs
#:include Lib/Config.cs
#:include Lib/GitHubApi.cs
#:include Lib/FindExistingDraft.cs

using ArcadeSkills.PrDocsCheck;

var (options, _) = CliArgs.Parse(args);
var pullsPath = CliArgs.Require(options, "--pulls");
var sourceRepository = CliArgs.Require(options, "--source-repository");
var sourcePrNumberText = CliArgs.Require(options, "--source-pr-number");
var targetRepository = CliArgs.Require(options, "--target-repository");
var headRepository = CliArgs.Require(options, "--head-repository");
var allowedAuthor = CliArgs.Require(options, "--allowed-author");
var outputPath = CliArgs.Require(options, "--output");

try
{
    if (!int.TryParse(sourcePrNumberText, out var sourcePrNumber))
        throw new DraftResolutionException($"Invalid source PR number: {sourcePrNumberText}.");
    var pulls = GitHubApi.ParseJsonFile(pullsPath);
    var result = ExistingDraftFinder.Find(
        pulls, sourceRepository, sourcePrNumber, targetRepository, headRepository, allowedAuthor);
    GitHubApi.WriteJson(outputPath, result);
}
catch (Exception error) when (error is DraftResolutionException or FileNotFoundException or System.Text.Json.JsonException)
{
    Console.WriteLine($"::error::{error.Message}");
    Environment.Exit(1);
}
