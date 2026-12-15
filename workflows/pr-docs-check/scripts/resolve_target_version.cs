#!/usr/bin/env dotnet
#:include Lib/CliArgs.cs
#:include Lib/Config.cs
#:include Lib/GitHubApi.cs
#:include Lib/ResolveTargetVersion.cs

using System.Text.Json.Nodes;
using ArcadeSkills.PrDocsCheck;

var (options, _) = CliArgs.Parse(args);
var pullRequestPath = CliArgs.Require(options, "--pull-request");
var releaseBranchesPath = CliArgs.Require(options, "--release-branches");
var outputPath = CliArgs.Require(options, "--output");

try
{
    var pullRequest = GitHubApi.ParseJsonFile(pullRequestPath) as JsonObject
        ?? throw new VersionResolutionException("Pull request payload must be a JSON object.");
    var releaseBranches = GitHubApi.ParseJsonFile(releaseBranchesPath);
    var result = TargetVersionResolver.Resolve(
        TargetVersionResolver.PolicyFromEnvironment(),
        pullRequest,
        releaseBranches);
    GitHubApi.WriteJson(outputPath, result);
}
catch (Exception error) when (error is VersionResolutionException or FileNotFoundException or System.Text.Json.JsonException)
{
    Console.WriteLine($"::error::{error.Message}");
    Environment.Exit(1);
}
