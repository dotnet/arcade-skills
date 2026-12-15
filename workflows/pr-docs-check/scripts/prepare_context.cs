#!/usr/bin/env dotnet
#:include Lib/CliArgs.cs
#:include Lib/Config.cs
#:include Lib/GitHubApi.cs
#:include Lib/PrepareContext.cs

using ArcadeSkills.PrDocsCheck;

var (options, _) = CliArgs.Parse(args);
var sourceRepository = CliArgs.Require(options, "--source-repository");
var sourcePrNumber = CliArgs.Require(options, "--source-pr-number");
var outputDirectory = CliArgs.Require(options, "--output-directory");

ContextPreparer.PrepareContext(sourceRepository, sourcePrNumber, outputDirectory);
