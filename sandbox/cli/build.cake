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
// can't be installed doesn't cost the host its working agent-sandbox. The version is pinned so that no other source
// can supply the package.
Task("Install")
	.IsDependentOn("Pack")
	.Does(() =>
	{
		var version = XmlPeek(ToolProject, "/Project/PropertyGroup/Version");
		var trial = artifacts.Combine("install-check");
		Dotnet("tool", "install", PackageId, "--tool-path", trial.FullPath, "--add-source", artifacts.FullPath, "--version", version);
		DeleteDirectory(trial, new DeleteDirectorySettings { Recursive = true, Force = true });

		Dotnet(quiet: true, "tool", "uninstall", "--global", PackageId);
		Dotnet("tool", "install", "--global", PackageId, "--add-source", artifacts.FullPath, "--version", version);
	});

// nuget.org through Trusted Publishing (docs/adr/0008-publish-agent-sandbox-on-nuget-org.md): the publish job of
// agent-sandbox-cli.yml runs ReleaseState on every push to main and Publish when it says so, with NUGET_API_KEY from
// NuGet/login and GH_TOKEN. A version is released once: when its tag doesn't exist yet and nothing waits under
// "## [Unreleased]", which otherwise holds changes the version's section doesn't describe.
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

Task("Publish")
	.IsDependentOn("Pack")
	.Does(() =>
	{
		var (version, publish) = ReleaseState();
		if (!publish)
		{
			throw new CakeException($"agent-sandbox {version} isn't ready to publish: see ReleaseState");
		}

		var apiKey = EnvironmentVariable("NUGET_API_KEY");
		var commit = EnvironmentVariable("GITHUB_SHA");
		if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrEmpty(commit))
		{
			throw new CakeException("NUGET_API_KEY and GITHUB_SHA are set by the publish job of agent-sandbox-cli.yml");
		}

		// A re-run after a failed release finds the package already there and goes on to the release
		DotNetNuGetPush(artifacts.CombineWithFilePath($"{PackageId}.{version}.nupkg").FullPath, new DotNetNuGetPushSettings
		{
			Source = "https://api.nuget.org/v3/index.json",
			ApiKey = apiKey,
			SkipDuplicate = true,
		});

		var notes = artifacts.CombineWithFilePath("release-notes.md");
		System.IO.File.WriteAllText(notes.FullPath, ReleaseNotes(version)
			+ $"\n\nhttps://www.nuget.org/packages/{PackageId}/{version}\n");
		// The image's releases keep "Latest": they are what the repository's release page is mostly about
		Gh("release", "create", ReleaseTag(version), "--target", commit, "--title", $"agent-sandbox {version}",
			"--notes-file", notes.FullPath, "--latest=false");
	});

RunTarget(target);

string ReleaseTag(string version) => $"agent-sandbox.v{version}";

(string Version, bool Publish) ReleaseState()
{
	var version = XmlPeek(ToolProject, "/Project/PropertyGroup/Version");
	var unreleased = ChangelogSection("Unreleased").Any(line => line.TrimStart().StartsWith("- "));
	return (version, !unreleased && !Gh(quiet: true, "release", "view", ReleaseTag(version)));
}

// The lines under "## [name]" up to the next "## " heading
IEnumerable<string> ChangelogSection(string name) => System.IO.File.ReadLines("./CHANGELOG.md")
	.SkipWhile(line => !line.StartsWith($"## [{name}]"))
	.Skip(1)
	.TakeWhile(line => !line.StartsWith("## "));

string ReleaseNotes(string version)
{
	var notes = string.Join('\n', ChangelogSection(version)).Trim();
	if (notes.Length == 0)
	{
		throw new CakeException($"CHANGELOG.md has no notes under ## [{version}]");
	}

	return notes;
}

void Gh(params string[] arguments) => Gh(quiet: false, arguments);

// quiet: the exit code answers a question (true when 0), and the output stays out of the log
bool Gh(bool quiet, params string[] arguments)
{
	var builder = new ProcessArgumentBuilder();
	foreach (var argument in arguments)
	{
		builder.AppendQuoted(argument);
	}

	var settings = new ProcessSettings { Arguments = builder, RedirectStandardOutput = quiet, RedirectStandardError = quiet };
	var exitCode = StartProcess("gh", settings);
	if (exitCode != 0 && !quiet)
	{
		throw new CakeException($"gh {string.Join(' ', arguments)} exited with {exitCode}");
	}

	return exitCode == 0;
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
