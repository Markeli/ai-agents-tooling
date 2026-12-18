using System.Security;
using System.Text.Json;
using AgentSandbox.Platform;
using AgentSandbox.Processes;

namespace AgentSandbox;

/// <summary>What <c>agent-sandbox reviewer start</c> is asked for.</summary>
internal sealed record ReviewerStartOptions
{
	/// <summary>The workspace on the Mac; <see langword="null"/> means the default one (unless <see cref="NoWorkspace"/>).</summary>
	public string? Workspace { get; init; }

	public bool NoWorkspace { get; init; }

	public bool Recreate { get; init; }

	public bool Yes { get; init; }

	public bool ForcePull { get; init; }
}

/// <summary>Where the reviewer lives on the Mac.</summary>
/// <param name="Home">The owner's home directory.</param>
/// <param name="DataDirectory">The per-user data directory (<c>~/.local/share</c>).</param>
/// <param name="ToolPath">The absolute path of agent-sandbox, run by sbx for the GitHub token and by launchd for ticks.</param>
/// <param name="Launcher">The bot's launcher settings; the reviewer replaces the kit and the secrets.</param>
/// <param name="ResolveKit">Returns the reviewer's kit directory.</param>
/// <param name="GetEnvironmentVariable">Reads the App's ids; empty counts as unset.</param>
internal sealed record ReviewerSettings(
	string Home,
	string DataDirectory,
	string ToolPath,
	LauncherSettings Launcher,
	Func<CancellationToken, Task<string>> ResolveKit,
	Func<string, string?> GetEnvironmentVariable)
{
	public string DefaultWorkspace => Path.Combine(DataDirectory, "agent-sandbox", "reviewer");

	// Outside the workspace, which the sandbox can write
	public string StateFile => Path.Combine(DataDirectory, "agent-sandbox", "reviewer-tick.json");

	public string PlistFile => Path.Combine(Home, "Library", "LaunchAgents", $"{Reviewer.Label}.plist");

	public string LogFile => Path.Combine(Home, "Library", "Logs", "agent-sandbox", "reviewer.log");
}

/// <summary>
/// The reviewer bot's sandbox and the launchd job that runs its review skill every 30 seconds
/// (docs/specs/2026-12-18-reviewer-bot.md).
/// </summary>
internal sealed class Reviewer(
	IProcessRunner runner,
	ISecretStore secrets,
	IBotSshAgent sshAgent,
	Launcher launcher,
	TimeProvider time,
	TextWriter output,
	TextWriter error)
{
	public const string Name = "markeli-reviewer";
	public const string Label = "com.github.markeli.agent-sandbox.reviewer";
	public const string AppIdVariable = "AGENT_REVIEWER_GITHUB_APP_ID";
	public const string InstallationIdVariable = "AGENT_REVIEWER_GITHUB_INSTALLATION_ID";
	public const string GitHubKeyItem = "agent/reviewer-github-app";
	public const string GitLabItem = "agent/reviewer-gitlab";

	/// <summary>Where the skill keeps its files in a sandbox without a workspace.</summary>
	public const string SandboxDirectory = "/home/agent/reviewer";

	public const int IntervalSeconds = 30;

	private const string Appendix = "see the Appendix of docs/specs/2026-12-18-reviewer-bot.md";
	public const int FailuresBeforeNotice = 3;
	public const int BootstrapAttempts = 3;

	// The image ships the reviewer's deny rules; Claude Code merges managed-settings.d after managed-settings.json
	private const string RoleSettings = "/etc/claude-code/roles/reviewer.json";
	private const string ManagedDropIn = "/etc/claude-code/managed-settings.d/50-reviewer.json";
	private const string Skill = "/etc/claude-code/.claude/skills/continious-code-review/scripts/watch.py";

	public async Task<int> StartAsync(ReviewerStartOptions options, ReviewerSettings settings, CancellationToken cancellationToken)
	{
		var appId = RequireNumber(settings, AppIdVariable);
		var installationId = RequireNumber(settings, InstallationIdVariable);

		string? workspace = null;
		if (!options.NoWorkspace)
		{
			// Only the default is created: a directory the owner names must exist, and not end up inside a repository
			if (options.Workspace is null)
			{
				Directory.CreateDirectory(settings.DefaultWorkspace);
			}

			// The path sbx mounts, symlinks resolved as the launcher resolves them: the job must cd into the same one
			workspace = await launcher.ResolveDirectoryAsync(options.Workspace ?? settings.DefaultWorkspace, cancellationToken);
		}

		SecretBinding[] reviewerSecrets =
		[
			new(
				"github",
				GitHubKeyItem,
				$"{Quote(settings.ToolPath)} github-app-token --app-id {appId} --installation-id {installationId} "
				+ $"--key-item {GitHubKeyItem}",
				"50m",
				Appendix),
			new("gitlab", GitLabItem, Hint: Appendix),
		];

		// The old job must not tick into a sandbox that is being replaced, nor keep polling if replacing it fails; it is
		// loaded again at the end. Only after the checks that can stop a recreate before it removes anything
		if (options.Recreate)
		{
			foreach (var secret in reviewerSecrets)
			{
				if (!await secrets.ContainsAsync(secret.KeychainItem, cancellationToken))
				{
					throw new LauncherException($"keychain item {secret.KeychainItem} not found: {secret.Hint}");
				}
			}

			await UnloadJobAsync(settings, cancellationToken);
		}

		var created = await launcher.RunAsync(
			new LauncherOptions
			{
				Path = workspace ?? ".",
				Direct = workspace is not null,
				NoWorkspace = workspace is null,
				Name = Name,
				NoAttach = true,
				Recreate = options.Recreate,
				Yes = options.Yes,
				ForcePull = options.ForcePull,
			},
			settings.Launcher with { ResolveKit = settings.ResolveKit, Secrets = reviewerSecrets },
			cancellationToken);
		if (created != 0)
		{
			return created;
		}

		var directory = workspace ?? SandboxDirectory;
		await PrepareSandboxAsync(directory, cancellationToken);
		await LoadJobAsync(settings, directory, cancellationToken);

		await output.WriteLineAsync(
			$"agent-sandbox: the reviewer runs every {IntervalSeconds} s in {directory}; log {settings.LogFile}; "
			+ "agent-sandbox reviewer status");
		return 0;
	}

	public async Task<int> StopAsync(ReviewerSettings settings, CancellationToken cancellationToken)
	{
		var wasLoaded = await UnloadJobAsync(settings, cancellationToken);
		await output.WriteLineAsync(wasLoaded
			? $"agent-sandbox: the reviewer job is stopped; the sandbox {Name} is kept"
			: $"agent-sandbox: the reviewer job wasn't loaded; the sandbox {Name} is kept");
		return 0;
	}

	public async Task<int> StatusAsync(ReviewerSettings settings, CancellationToken cancellationToken)
	{
		var loaded = await runner.RunAsync(
			new ProcessSpec("launchctl", ["print", $"{await GuiDomainAsync(cancellationToken)}/{Label}"]), cancellationToken);
		await output.WriteLineAsync($"job: {(loaded.Succeeded ? "loaded" : "not loaded")} ({settings.PlistFile})");

		var state = await ReadStateAsync(settings, cancellationToken);
		await output.WriteLineAsync(state.LastRun is { } lastRun
			? $"last run: {lastRun:yyyy-MM-dd HH:mm:ss zzz}, exit {state.ExitCode}; failed runs in a row: {state.Failures}"
			: "last run: none yet");

		if (File.Exists(settings.LogFile))
		{
			await output.WriteLineAsync($"log ({settings.LogFile}), last lines:");
			// The sandbox writes the log: its escape sequences must not reach the owner's terminal
			foreach (var line in File.ReadLines(settings.LogFile).TakeLast(10))
			{
				await output.WriteLineAsync($"  {string.Concat(line.Select(c => char.IsControl(c) && c != '\t' ? '?' : c))}");
			}
		}

		return 0;
	}

	/// <summary>
	/// One pass of the review skill, run by launchd. launchd doesn't start a job again while it still runs, and the skill
	/// exits at once while another pass holds its lock, so passes never pile up.
	/// </summary>
	public async Task<int> TickAsync(string directory, ReviewerSettings settings, CancellationToken cancellationToken)
	{
		int exitCode;
		try
		{
			// After a restart launchd ticks before anyone runs agent-sandbox: the bot's agent, which the reviewer fetches
			// through, may be gone while its socket file is left
			await sshAgent.EnsureLoadedAsync(settings.Launcher.SshSocket, settings.Launcher.SshKey, cancellationToken);
			exitCode = await runner.RunInteractiveAsync(
				new ProcessSpec(
					"sbx",
					["exec", Name, "sh", "-c", $"cd -- \"$1\" && exec python3 {Skill} run --once --publish", "sh", directory]),
				cancellationToken);
		}
		catch (LauncherException e)
		{
			await error.WriteLineAsync($"agent-sandbox: {e.Message}");
			exitCode = e.ExitCode == 0 ? 1 : e.ExitCode;
		}

		var state = await ReadStateAsync(settings, cancellationToken);
		var failures = exitCode == 0 ? 0 : state.Failures + 1;
		var notify = failures >= FailuresBeforeNotice && !state.Notified;
		if (notify)
		{
			await NotifyAsync(
				$"{failures} failed runs in a row, the last with exit code {exitCode}; see {settings.LogFile}",
				cancellationToken);
		}

		await WriteStateAsync(
			settings,
			new TickState(time.GetUtcNow(), exitCode, failures, failures >= FailuresBeforeNotice && (notify || state.Notified)),
			cancellationToken);
		return exitCode;
	}

	private static string RequireNumber(ReviewerSettings settings, string variable)
	{
		var value = settings.GetEnvironmentVariable(variable)
			?? throw new LauncherException(
				$"{variable} is not set: {Appendix} for the GitHub App");
		return value.All(char.IsAsciiDigit)
			? value
			: throw new LauncherException($"{variable} must be a number, got '{value}'");
	}

	private async Task PrepareSandboxAsync(string directory, CancellationToken cancellationToken)
	{
		var result = await runner.RunAsync(
			new ProcessSpec(
				"sbx",
				["exec", Name, "sh", "-c",
					$"sudo install -D -m 0644 {RoleSettings} {ManagedDropIn} && mkdir -p -- \"$1\"", "sh", directory]),
			cancellationToken);
		if (!result.Succeeded)
		{
			throw new LauncherException(
				$"cannot install the reviewer's managed settings in {Name} (its image needs {RoleSettings}): "
				+ $"{result.StdOut}{result.StdErr}".TrimEnd());
		}
	}

	private async Task LoadJobAsync(ReviewerSettings settings, string directory, CancellationToken cancellationToken)
	{
		Directory.CreateDirectory(Path.GetDirectoryName(settings.PlistFile)!);
		Directory.CreateDirectory(Path.GetDirectoryName(settings.LogFile)!);
		await File.WriteAllTextAsync(settings.PlistFile, Plist(settings, directory), cancellationToken);

		// A job loaded before keeps its old arguments until it is unloaded
		await UnloadJobAsync(settings, cancellationToken, keepPlist: true);
		var domain = await GuiDomainAsync(cancellationToken);

		// Right after a bootout launchd may still be tearing the old job down ("Bootstrap failed: 5: Input/output error")
		var loaded = await runner.RunAsync(new ProcessSpec("launchctl", ["bootstrap", domain, settings.PlistFile]), cancellationToken);
		for (var attempt = 1; !loaded.Succeeded && attempt < BootstrapAttempts; attempt++)
		{
			await Task.Delay(TimeSpan.FromSeconds(1), time, cancellationToken);
			loaded = await runner.RunAsync(new ProcessSpec("launchctl", ["bootstrap", domain, settings.PlistFile]), cancellationToken);
		}

		if (!loaded.Succeeded)
		{
			throw new LauncherException(
				$"cannot load {settings.PlistFile} (launchctl bootstrap, exit {loaded.ExitCode}): "
				+ $"{loaded.StdOut}{loaded.StdErr}".TrimEnd());
		}
	}

	/// <summary>Unloads the job and, unless asked not to, removes its file so it doesn't come back at the next login.</summary>
	/// <returns>Whether the job was loaded.</returns>
	/// <exception cref="LauncherException">The job is still loaded after <c>launchctl bootout</c>.</exception>
	private async Task<bool> UnloadJobAsync(ReviewerSettings settings, CancellationToken cancellationToken, bool keepPlist = false)
	{
		var job = $"{await GuiDomainAsync(cancellationToken)}/{Label}";
		var wasLoaded = (await runner.RunAsync(new ProcessSpec("launchctl", ["print", job]), cancellationToken)).Succeeded;
		if (wasLoaded)
		{
			var bootout = await runner.RunAsync(new ProcessSpec("launchctl", ["bootout", job]), cancellationToken);
			if ((await runner.RunAsync(new ProcessSpec("launchctl", ["print", job]), cancellationToken)).Succeeded)
			{
				throw new LauncherException(
					$"the reviewer job {Label} is still loaded (launchctl bootout, exit {bootout.ExitCode}): "
					+ $"{bootout.StdOut}{bootout.StdErr}".TrimEnd());
			}
		}

		if (!keepPlist && File.Exists(settings.PlistFile))
		{
			File.Delete(settings.PlistFile);
		}

		return wasLoaded;
	}

	private static string Plist(ReviewerSettings settings, string directory)
	{
		static string String(string value) => $"<string>{SecurityElement.Escape(value)}</string>";

		// launchd starts jobs with a minimal PATH: sbx comes from Homebrew or /usr/local/bin
		var path = string.Join(':', "/opt/homebrew/bin", "/usr/local/bin", "/usr/bin", "/bin", Path.Combine(settings.Home, ".dotnet", "tools"));
		string[] arguments = [settings.ToolPath, "reviewer", "tick", "--directory", directory];
		return $"""
			<?xml version="1.0" encoding="UTF-8"?>
			<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
			<plist version="1.0">
			<dict>
				<key>Label</key>
				{String(Label)}
				<key>ProgramArguments</key>
				<array>
					{string.Join("\n\t\t", arguments.Select(String))}
				</array>
				<key>StartInterval</key>
				<integer>{IntervalSeconds}</integer>
				<key>RunAtLoad</key>
				<true/>
				<key>EnvironmentVariables</key>
				<dict>
					<key>PATH</key>
					{String(path)}
				</dict>
				<key>StandardOutPath</key>
				{String(settings.LogFile)}
				<key>StandardErrorPath</key>
				{String(settings.LogFile)}
			</dict>
			</plist>

			""";
	}

	private async Task<string> GuiDomainAsync(CancellationToken cancellationToken)
	{
		var id = await runner.RunAsync(new ProcessSpec("id", ["-u"]), cancellationToken);
		return id.Succeeded ? $"gui/{id.StdOut.Trim()}" : throw new LauncherException("cannot read the user id (id -u)");
	}

	private async Task NotifyAsync(string message, CancellationToken cancellationToken)
	{
		// The message as an argument, not inside the script: no quoting to get wrong
		var result = await runner.RunAsync(
			new ProcessSpec(
				"osascript",
				["-e", "on run argv", "-e", "display notification (item 1 of argv) with title \"agent-sandbox reviewer\"",
					"-e", "end run", message]),
			cancellationToken);
		if (!result.Succeeded)
		{
			await error.WriteLineAsync($"agent-sandbox: cannot show a notification: {result.StdErr}".TrimEnd());
		}
	}

	private static async Task<TickState> ReadStateAsync(ReviewerSettings settings, CancellationToken cancellationToken)
	{
		try
		{
			await using var stream = File.OpenRead(settings.StateFile);
			return await JsonSerializer.DeserializeAsync<TickState>(stream, cancellationToken: cancellationToken)
				?? TickState.Empty;
		}
		catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or JsonException)
		{
			return TickState.Empty;
		}
	}

	private static async Task WriteStateAsync(ReviewerSettings settings, TickState state, CancellationToken cancellationToken)
	{
		Directory.CreateDirectory(Path.GetDirectoryName(settings.StateFile)!);
		var temporary = $"{settings.StateFile}.{Environment.ProcessId}.tmp";
		await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(state), cancellationToken);
		File.Move(temporary, settings.StateFile, overwrite: true);
	}

	private static string Quote(string value) => $"'{value.Replace("'", "'\\''")}'";

	internal sealed record TickState(DateTimeOffset? LastRun, int? ExitCode, int Failures, bool Notified)
	{
		public static readonly TickState Empty = new(null, null, 0, false);
	}
}
