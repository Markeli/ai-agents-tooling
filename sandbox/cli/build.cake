// Build, test, pack and install the agent-sandbox tool (docs/adr/0003-port-agent-sandbox-to-a-dotnet-tool.md).
// Task names follow the Curiosus curiosus.cake. Run from sandbox/cli: dotnet tool restore && dotnet cake --target=<Task>

var target = Argument("target", "Default");
var configuration = Argument("configuration", "Release");

const string Solution = "./AgentSandbox.slnx";
const string ToolProject = "./src/AgentSandbox/AgentSandbox.csproj";
const string PackageId = "AgentSandbox";
var artifacts = MakeAbsolute(Directory("./artifacts"));

Task("Clean")
	.Does(() =>
	{
		CleanDirectory(artifacts);
		DotNetClean(Solution, new DotNetCleanSettings { Configuration = configuration });
	});

Task("Build")
	.IsDependentOn("Clean")
	.Does(() => DotNetBuild(Solution, new DotNetBuildSettings { Configuration = configuration }));

// global.json selects Microsoft.Testing.Platform, whose dotnet test takes the solution as --solution
Task("Test")
	.IsDependentOn("Build")
	.Does(() => Dotnet("test", "--solution", Solution, "--configuration", configuration, "--no-build"));

// The tool version is released with its notes: the first "## [x.y.z]" section of CHANGELOG.md is <Version>
Task("Changelog")
	.Does(() =>
	{
		var version = XmlPeek(ToolProject, "/Project/PropertyGroup/Version");
		var released = System.IO.File.ReadLines("./CHANGELOG.md")
			.Select(line => System.Text.RegularExpressions.Regex.Match(line, @"^## \[(\d+\.\d+\.\d+)\]"))
			.FirstOrDefault(match => match.Success)?.Groups[1].Value;
		if (released != version)
		{
			throw new CakeException(
				$"{ToolProject} has version {version}, but CHANGELOG.md starts with {released ?? "no version"}: add a ## [{version}] section");
		}
	});

Task("Default")
	.IsDependentOn("Changelog")
	.IsDependentOn("Build")
	.IsDependentOn("Test");

Task("Format")
	.Does(() => DotNetFormat(Solution, new DotNetFormatSettings { VerifyNoChanges = true }));

Task("Pack")
	.IsDependentOn("Default")
	.Does(() => DotNetPack(ToolProject, new DotNetPackSettings
	{
		Configuration = configuration,
		NoBuild = true,
		OutputDirectory = artifacts,
	}));

// Uninstalls first: dotnet tool update keeps an installed package of the same version, so a rebuilt version with a
// changed kit would never reach the host. Before that the package is installed into a scratch directory, so one that
// can't be installed doesn't cost the host its working agent-sandbox. The only package source is artifacts: unreleased
// changes keep the released <Version>, which nuget.org would otherwise supply (docs/adr/0008).
Task("Install")
	.IsDependentOn("Pack")
	.Does(() =>
	{
		var version = XmlPeek(ToolProject, "/Project/PropertyGroup/Version");
		var config = artifacts.CombineWithFilePath("nuget.install.config");
		System.IO.File.WriteAllText(config.FullPath, $"""
			<?xml version="1.0" encoding="utf-8"?>
			<configuration>
				<packageSources>
					<clear />
					<add key="artifacts" value="{artifacts.FullPath}" />
				</packageSources>
			</configuration>
			""");
		var trial = artifacts.Combine("install-check");
		Dotnet("tool", "install", PackageId, "--tool-path", trial.FullPath, "--configfile", config.FullPath, "--version", version);
		DeleteDirectory(trial, new DeleteDirectorySettings { Recursive = true, Force = true });

		Dotnet(quiet: true, "tool", "uninstall", "--global", PackageId);
		Dotnet("tool", "install", "--global", PackageId, "--configfile", config.FullPath, "--version", version);
	});

// nuget.org through Trusted Publishing (docs/adr/0008-publish-agent-sandbox-on-nuget-org.md). The release-state job of
// agent-sandbox-cli.yml runs ReleaseState on every push to main; the publish job runs Publish with the package the
// build job packed, NUGET_API_KEY from NuGet/login and GH_TOKEN. A version is released once, from the push that set it:
// <Version> differs from the previous commit's, nothing waits under "## [Unreleased]" (changes the version's section
// doesn't describe) and its tag doesn't exist yet.
Task("ReleaseState")
	.Does(() =>
	{
		var (version, publish) = ReleaseState();
		Information(publish ? $"agent-sandbox {version} is ready to publish" : $"Nothing to publish ({version})");
		var output = EnvironmentVariable("GITHUB_OUTPUT");
		if (!string.IsNullOrEmpty(output))
		{
			System.IO.File.AppendAllText(output, $"publish={(publish ? "true" : "false")}\nversion={version}\n");
		}
	});

// No build here: the publish job holds the release's credentials and only pushes what the build job packed
Task("Publish")
	.Does(() =>
	{
		var version = XmlPeek(ToolProject, "/Project/PropertyGroup/Version");
		var apiKey = EnvironmentVariable("NUGET_API_KEY");
		var commit = EnvironmentVariable("GITHUB_SHA");
		if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrEmpty(commit))
		{
			throw new CakeException("NUGET_API_KEY and GITHUB_SHA are set by the publish job of agent-sandbox-cli.yml");
		}

		var package = artifacts.CombineWithFilePath($"{PackageId}.{version}.nupkg");
		if (!FileExists(package))
		{
			throw new CakeException($"{package} is missing: the build job packs it");
		}

		// Before the push, which can't be taken back
		var notes = artifacts.CombineWithFilePath("release-notes.md");
		System.IO.File.WriteAllText(notes.FullPath, ReleaseNotes(version)
			+ $"\n\nhttps://www.nuget.org/packages/{PackageId}/{version}\n");

		// A re-run after a failed release finds the package already there and goes on to the release
		DotNetNuGetPush(package.FullPath, new DotNetNuGetPushSettings
		{
			Source = "https://api.nuget.org/v3/index.json",
			ApiKey = apiKey,
			SkipDuplicate = true,
		});

		// The image's releases keep "Latest": they are what the repository's release page is mostly about
		Gh("release", "create", ReleaseTag(version), "--target", commit, "--title", $"agent-sandbox {version}",
			"--notes-file", notes.FullPath, "--latest=false");
	});

RunTarget(target);

string ReleaseTag(string version) => $"agent-sandbox.v{version}";

(string Version, bool Publish) ReleaseState()
{
	var version = XmlPeek(ToolProject, "/Project/PropertyGroup/Version");
	// A failed release is completed by re-running its own run, never by a later push with more changes
	var previous = Git("show", "HEAD^:sandbox/cli/src/AgentSandbox/AgentSandbox.csproj");
	var previousVersion = System.Text.RegularExpressions.Regex.Match(previous, "<Version>([^<]*)</Version>").Groups[1].Value;
	if (previousVersion == version)
	{
		return (version, false);
	}

	// Any line but a ### heading is an entry, so an entry in an unexpected form still blocks the release
	var unreleased = ChangelogSection("Unreleased").Any(line => line.Trim().Length > 0 && !line.StartsWith("### "));
	return (version, !unreleased && !TagExists(ReleaseTag(version)));
}

// Only a tag that is certainly missing counts as missing: any error fails the run
bool TagExists(string tag)
{
	var count = Gh("api", $"repos/{{owner}}/{{repo}}/git/matching-refs/tags/{tag}",
		"--jq", $"map(select(.ref == \"refs/tags/{tag}\")) | length");
	return count.Trim() != "0";
}

// The lines under "## [name]" up to the next "## " heading; the heading must exist
IEnumerable<string> ChangelogSection(string name)
{
	var lines = System.IO.File.ReadLines("./CHANGELOG.md").ToList();
	var start = lines.FindIndex(line => line.StartsWith($"## [{name}]"));
	if (start < 0)
	{
		throw new CakeException($"CHANGELOG.md has no ## [{name}] section");
	}

	return lines.Skip(start + 1).TakeWhile(line => !line.StartsWith("## "));
}

string ReleaseNotes(string version)
{
	var notes = string.Join('\n', ChangelogSection(version)).Trim();
	if (notes.Length == 0)
	{
		throw new CakeException($"CHANGELOG.md has no notes under ## [{version}]");
	}

	return notes;
}

string Git(params string[] arguments) => Run("git", arguments);

string Gh(params string[] arguments) => Run("gh", arguments);

// The standard output; a non-zero exit fails the run
string Run(string tool, string[] arguments)
{
	var builder = new ProcessArgumentBuilder();
	foreach (var argument in arguments)
	{
		builder.AppendQuoted(argument);
	}

	var exitCode = StartProcess(tool, new ProcessSettings { Arguments = builder, RedirectStandardOutput = true },
		out var output);
	if (exitCode != 0)
	{
		throw new CakeException($"{tool} {string.Join(' ', arguments)} exited with {exitCode}");
	}

	return string.Join('\n', output);
}

void Dotnet(params string[] arguments) => Dotnet(quiet: false, arguments);

// quiet: ignore the exit code and the output, e.g. uninstalling a tool that isn't installed
void Dotnet(bool quiet, params string[] arguments)
{
	var builder = new ProcessArgumentBuilder();
	foreach (var argument in arguments)
	{
		builder.AppendQuoted(argument);
	}

	var settings = new ProcessSettings { Arguments = builder, RedirectStandardOutput = quiet, RedirectStandardError = quiet };
	var exitCode = StartProcess("dotnet", settings);
	if (exitCode != 0 && !quiet)
	{
		throw new CakeException($"dotnet {string.Join(' ', arguments)} exited with {exitCode}");
	}
}
