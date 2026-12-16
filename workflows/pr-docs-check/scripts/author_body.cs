#!/usr/bin/env dotnet
#:include Lib/CliArgs.cs
#:include Lib/Config.cs
#:include Lib/GitHubApi.cs
#:include Lib/AuthorBody.cs

using System.Text.Json.Nodes;
using ArcadeSkills.PrDocsCheck;

var (options, _) = CliArgs.Parse(args);
var outcomePath = CliArgs.Require(options, "--outcome");
var validatedPrPath = CliArgs.Require(options, "--validated-docs-pr");
var sourcePrNumberText = CliArgs.Require(options, "--source-pr-number");
var sourceAuthor = CliArgs.Optional(options, "--source-author", "")!;
var sourceReviewersCsv = CliArgs.Optional(options, "--source-reviewers", "")!;
var markerId = CliArgs.Require(options, "--marker-id");

if (!int.TryParse(sourcePrNumberText, out var sourcePrNumber) || sourcePrNumber <= 0)
    throw new ArgumentException($"Invalid source PR number: {sourcePrNumberText}.");

var sourceReviewers = AuthorBody.ParseLogins(sourceReviewersCsv);
var settings = Config.Load();
var token = Environment.GetEnvironmentVariable("DOCS_GITHUB_TOKEN");
if (string.IsNullOrEmpty(token))
    throw new InvalidOperationException("DOCS_GITHUB_TOKEN is not set.");

var outcome = (JsonObject)GitHubApi.ParseJsonFile(outcomePath)!;
var validatedDocsPr = (JsonObject)GitHubApi.ParseJsonFile(validatedPrPath)!;

AuthorBody.ApplyToDocsPr(
    outcome,
    validatedDocsPr,
    sourcePrNumber,
    sourceAuthor,
    markerId,
    settings,
    endpoint => GitHubApi.Get(endpoint, token),
    (method, endpoint, body) => GitHubApi.Send(method, endpoint, body, token),
    message => Console.WriteLine($"::warning::{message}"),
    sourceReviewers);
