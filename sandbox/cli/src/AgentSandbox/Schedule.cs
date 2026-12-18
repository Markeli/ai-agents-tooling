using System.Security;
using System.Text.Json;
using AgentSandbox.Platform;
using AgentSandbox.Processes;

namespace AgentSandbox;

/// <summary>What <c>agent-sandbox schedule start</c> is asked for.</summary>
/// <param name="Every">Seconds between runs; <see langword="null"/>: the kit's.</param>
/// <param name="Command">The shell command; <see langword="null"/>: the kit's.</param>
internal sealed record ScheduleStartOptions(string Name, int? Every = null, string? Command = null);

/// <summary>Where the jobs live on the Mac.</summary>
/// <param name="Home">The owner's home directory.</param>
/// <param name="DataDirectory">The per-user data directory (<c>~/.local/share</c>), for the jobs' state.</param>
/// <param name="ToolPath">The absolute path of agent-sandbox, which launchd runs.</param>
/// <param name="SshSocket">The bot's ssh-agent socket, restored before each run.</param>
/// <param name="SshKey">The bot's private key.</param>
/// <param name="LoadKit">Reads a kit's profile by name, for its default schedule.</param>
internal sealed record ScheduleSettings(
	string Home,
	string DataDirectory,
	string ToolPath,
	string SshSocket,
	string SshKey,
	Func<string, CancellationToken, Task<ResolvedKit>> LoadKit)
{
	public string LaunchAgents => Path.Combine(Home, "Library", "LaunchAgents");

	public string PlistFile(string name) => Path.Combine(LaunchAgents, $"{Schedule.LabelPrefix}{name}.plist");

	public string LogFile(string name) => Path.Combine(Home, "Library", "Logs", "agent-sandbox", $"{name}.log");

	// Outside any workspace, which a sandbox can write
	public string StateFile(string name) => Path.Combine(DataDirectory, "agent-sandbox", "schedule", $"{name}.json");

	public string JobFile(string name) => Path.Combine(DataDirectory, "agent-sandbox", "schedule", $"{name}.job.json");
}

/// <summary>
/// Runs a command in a sandbox on a schedule: a launchd job per sandbox whose every run is
/// <c>agent-sandbox schedule tick</c>, which restores the bot's SSH agent and runs the command through <c>sbx exec</c>.
/// A crashed run costs one interval; three failed runs in a row raise one macOS notification.
/// </summary>
internal sealed class Schedule(IProcessRunner runner, IBotSshAgent sshAgent, TimeProvider time, TextWriter output, TextWriter error)
{
	public const string LabelPrefix = "com.github.markeli.agent-sandbox.schedule.";
	public const int FailuresBeforeNotice = 3;
	public const int BootstrapAttempts = 3;

	public async Task<int> StartAsync(ScheduleStartOptions options, ScheduleSettings settings, CancellationToken cancellationToken)
	{
		var inspect = await runner.RunAsync(new ProcessSpec("sbx", ["inspect", options.Name, "--json"]), cancellationToken);
		if (!inspect.Succeeded)
		{
			throw new LauncherException($"no sandbox {options.Name} (sbx inspect, exit {inspect.ExitCode}); create it first");
		}

		var kitName = SandboxInspect.Kit(inspect.StdOut);
		var directory = WorkingDirectory(inspect.StdOut, options.Name);
		var kit = kitName is null ? null : await settings.LoadKit(kitName, cancellationToken);
		var defaults = kit?.Profile.Schedule;
		var every = options.Every ?? defaults?.Every
			?? throw new LauncherException($"the kit of {options.Name} has no schedule: give --every");
		var command = options.Command ?? defaults?.Command
			?? throw new LauncherException($"the kit of {options.Name} has no schedule: give the command after --");
		if (every <= 0)
		{
			throw new LauncherException("--every must be a positive number of seconds");
		}

		// The kit's deny rules are in place before the first run, whatever happened to the sandbox since its creation
		if (kit?.ManagedSettings is { } managed)
		{
			await ManagedSettings.InstallAsync(runner, options.Name, kit.Name, managed, cancellationToken);
		}

		await LoadAsync(settings, options.Name, new Job(every, command), directory, cancellationToken);
		await output.WriteLineAsync(
			$"agent-sandbox: {options.Name} runs `{command}` every {every} s in {directory}; log {settings.LogFile(options.Name)}");
		return 0;
	}

	public async Task<int> StopAsync(string name, ScheduleSettings settings, CancellationToken cancellationToken)
	{
		var wasLoaded = await UnloadAsync(name, settings, cancellationToken);
		foreach (var file in new[] { settings.PlistFile(name), settings.JobFile(name) }.Where(File.Exists))
		{
			File.Delete(file);
		}

		await output.WriteLineAsync(wasLoaded
			? $"agent-sandbox: the schedule of {name} is stopped; the sandbox is kept"
			: $"agent-sandbox: {name} had no loaded schedule");
		return 0;
	}

	public async Task<int> StatusAsync(string name, ScheduleSettings settings, CancellationToken cancellationToken)
	{
		await output.WriteLineAsync(
			$"job: {(await IsLoadedAsync(name, cancellationToken) ? "loaded" : "not loaded")} ({settings.PlistFile(name)})");
		var state = await ReadStateAsync(settings.StateFile(name), cancellationToken);
		await output.WriteLineAsync(state.LastRun is { } lastRun
			? $"last run: {lastRun:yyyy-MM-dd HH:mm:ss zzz}, exit {state.ExitCode}; failed runs in a row: {state.Failures}"
			: "last run: none yet");

		var log = settings.LogFile(name);
		if (File.Exists(log))
		{
			await output.WriteLineAsync($"log ({log}), last lines:");

			// The sandbox writes the log: its escape sequences must not reach the owner's terminal
			foreach (var line in File.ReadLines(log).TakeLast(10))
			{
				await output.WriteLineAsync($"  {Terminal.Safe(line)}");
			}
		}

		return 0;
	}

	public async Task<int> ListAsync(ScheduleSettings settings, CancellationToken cancellationToken)
	{
		IEnumerable<string> names = Directory.Exists(settings.LaunchAgents)
			? Directory.GetFiles(settings.LaunchAgents, $"{LabelPrefix}*.plist")
				.Select(f => Path.GetFileNameWithoutExtension(f)[LabelPrefix.Length..])
				.Order(StringComparer.Ordinal)
			: [];
		foreach (var name in names)
		{
			await output.WriteLineAsync($"{name}\t{(await IsLoadedAsync(name, cancellationToken) ? "loaded" : "not loaded")}");
		}

		return 0;
	}

	/// <summary>One run, by launchd. launchd doesn't start a job again while it still runs, so runs never pile up.</summary>
	public async Task<int> TickAsync(
		string name, string directory, string command, ScheduleSettings settings, CancellationToken cancellationToken)
	{
		int exitCode;
		try
		{
			// After a restart launchd runs before anyone runs agent-sandbox: the bot's agent, which sandboxes fetch through,
			// may be gone while its socket file is left
			await sshAgent.EnsureLoadedAsync(settings.SshSocket, settings.SshKey, cancellationToken);
			exitCode = await runner.RunInteractiveAsync(
				new ProcessSpec("sbx", ["exec", name, "sh", "-c", "cd -- \"$1\" && eval \"$2\"", "sh", directory, command]),
				cancellationToken);
		}
		catch (LauncherException e)
		{
			await error.WriteLineAsync($"agent-sandbox: {e.Message}");
			exitCode = e.ExitCode == 0 ? 1 : e.ExitCode;
		}

		var stateFile = settings.StateFile(name);
		var state = await ReadStateAsync(stateFile, cancellationToken);
		var failures = exitCode == 0 ? 0 : state.Failures + 1;
		var notify = failures >= FailuresBeforeNotice && !state.Notified;
		if (notify)
		{
			await NotifyAsync(
				name,
				$"{failures} failed runs in a row, the last with exit code {exitCode}; see {settings.LogFile(name)}",
				cancellationToken);
		}

		await WriteStateAsync(
			stateFile,
			new TickState(time.GetUtcNow(), exitCode, failures, failures >= FailuresBeforeNotice && (notify || state.Notified)),
			cancellationToken);
		return exitCode;
	}

	/// <summary>Unloads the job of <paramref name="name"/>, keeping its file.</summary>
	/// <returns>Whether it was loaded.</returns>
	/// <exception cref="LauncherException">The job is still loaded after <c>launchctl bootout</c>.</exception>
	public async Task<bool> UnloadAsync(string name, ScheduleSettings settings, CancellationToken cancellationToken)
	{
		if (!await IsLoadedAsync(name, cancellationToken))
		{
			return false;
		}

		var bootout = await runner.RunAsync(
			new ProcessSpec("launchctl", ["bootout", $"{await GuiDomainAsync(cancellationToken)}/{LabelPrefix}{name}"]),
			cancellationToken);
		if (await IsLoadedAsync(name, cancellationToken))
		{
			throw new LauncherException(
				$"the schedule of {name} is still loaded (launchctl bootout, exit {bootout.ExitCode}): "
				+ $"{bootout.StdOut}{bootout.StdErr}".TrimEnd());
		}

		return true;
	}

	/// <summary>
	/// Loads the job of <paramref name="name"/> again after <see cref="UnloadAsync"/>, for the sandbox as it is now: a
	/// recreated sandbox may work in another directory, while the command and the interval stay the owner's.
	/// </summary>
	public async Task ResumeAsync(string name, ScheduleSettings settings, CancellationToken cancellationToken)
	{
		var job = await ReadJobAsync(settings.JobFile(name), cancellationToken)
			?? throw new LauncherException($"the schedule of {name} has no {settings.JobFile(name)}; run schedule start again");
		var inspect = await runner.RunAsync(new ProcessSpec("sbx", ["inspect", name, "--json"]), cancellationToken);
		if (!inspect.Succeeded)
		{
			throw new LauncherException($"cannot resume the schedule of {name}: sbx inspect, exit {inspect.ExitCode}");
		}

		await LoadAsync(settings, name, job, WorkingDirectory(inspect.StdOut, name), cancellationToken);
	}

	private async Task LoadAsync(ScheduleSettings settings, string name, Job job, string directory, CancellationToken cancellationToken)
	{
		Directory.CreateDirectory(settings.LaunchAgents);
		Directory.CreateDirectory(Path.GetDirectoryName(settings.LogFile(name))!);
		Directory.CreateDirectory(Path.GetDirectoryName(settings.JobFile(name))!);

		// A job loaded before keeps its old arguments until it is unloaded
		await UnloadAsync(name, settings, cancellationToken);
		await File.WriteAllTextAsync(settings.JobFile(name), JsonSerializer.Serialize(job), cancellationToken);
		await File.WriteAllTextAsync(
			settings.PlistFile(name), Plist(settings, name, directory, job.Command, job.Every), cancellationToken);
		await BootstrapAsync(settings.PlistFile(name), cancellationToken);
	}

	private static string WorkingDirectory(string json, string name) =>
		SandboxInspect.WorkingDirectory(json) ?? throw new LauncherException($"sbx inspect doesn't say where {name} works");

	private static async Task<Job?> ReadJobAsync(string file, CancellationToken cancellationToken)
	{
		try
		{
			await using var stream = File.OpenRead(file);
			return await JsonSerializer.DeserializeAsync<Job>(stream, cancellationToken: cancellationToken);
		}
		catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or JsonException)
		{
			return null;
		}
	}

	private async Task BootstrapAsync(string plistFile, CancellationToken cancellationToken)
	{
		var domain = await GuiDomainAsync(cancellationToken);

		// Right after a bootout launchd may still be tearing the old job down ("Bootstrap failed: 5: Input/output error")
		var loaded = await runner.RunAsync(new ProcessSpec("launchctl", ["bootstrap", domain, plistFile]), cancellationToken);
		for (var attempt = 1; !loaded.Succeeded && attempt < BootstrapAttempts; attempt++)
		{
			await Task.Delay(TimeSpan.FromSeconds(1), time, cancellationToken);
			loaded = await runner.RunAsync(new ProcessSpec("launchctl", ["bootstrap", domain, plistFile]), cancellationToken);
		}

		if (!loaded.Succeeded)
		{
			throw new LauncherException(
				$"cannot load {plistFile} (launchctl bootstrap, exit {loaded.ExitCode}): {loaded.StdOut}{loaded.StdErr}".TrimEnd());
		}
	}

	private async Task<bool> IsLoadedAsync(string name, CancellationToken cancellationToken) =>
		(await runner.RunAsync(
			new ProcessSpec("launchctl", ["print", $"{await GuiDomainAsync(cancellationToken)}/{LabelPrefix}{name}"]),
			cancellationToken)).Succeeded;

	private static string Plist(ScheduleSettings settings, string name, string directory, string command, int every)
	{
		static string String(string value) => $"<string>{SecurityElement.Escape(value)}</string>";

		// launchd starts jobs with a minimal environment: sbx comes from Homebrew or /usr/local/bin, and the SSH agent and
		// the state directory are the ones the schedule was started with, not the defaults
		var path = string.Join(
			':', "/opt/homebrew/bin", "/usr/local/bin", "/usr/bin", "/bin", Path.Combine(settings.Home, ".dotnet", "tools"));
		string[] arguments = [settings.ToolPath, "schedule", "tick", name, "--directory", directory, "--command", command];
		return $"""
			<?xml version="1.0" encoding="UTF-8"?>
			<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
			<plist version="1.0">
			<dict>
				<key>Label</key>
				{String(LabelPrefix + name)}
				<key>ProgramArguments</key>
				<array>
					{string.Join("\n\t\t", arguments.Select(String))}
				</array>
				<key>StartInterval</key>
				<integer>{every}</integer>
				<key>RunAtLoad</key>
				<true/>
				<key>EnvironmentVariables</key>
				<dict>
					<key>PATH</key>
					{String(path)}
					<key>AGENT_SSH_SOCK</key>
					{String(settings.SshSocket)}
					<key>AGENT_SSH_KEY</key>
					{String(settings.SshKey)}
					<key>XDG_DATA_HOME</key>
					{String(settings.DataDirectory)}
				</dict>
				<key>StandardOutPath</key>
				{String(settings.LogFile(name))}
				<key>StandardErrorPath</key>
				{String(settings.LogFile(name))}
			</dict>
			</plist>

			""";
	}

	private async Task<string> GuiDomainAsync(CancellationToken cancellationToken)
	{
		var id = await runner.RunAsync(new ProcessSpec("id", ["-u"]), cancellationToken);
		return id.Succeeded ? $"gui/{id.StdOut.Trim()}" : throw new LauncherException("cannot read the user id (id -u)");
	}

	private async Task NotifyAsync(string name, string message, CancellationToken cancellationToken)
	{
		// The message as an argument, not inside the script: no quoting to get wrong
		var result = await runner.RunAsync(
			new ProcessSpec(
				"osascript",
				["-e", "on run argv", "-e", "display notification (item 1 of argv) with title (item 2 of argv)", "-e", "end run",
					message, $"agent-sandbox {name}"]),
			cancellationToken);
		if (!result.Succeeded)
		{
			await error.WriteLineAsync($"agent-sandbox: cannot show a notification: {result.StdErr}".TrimEnd());
		}
	}

	private static async Task<TickState> ReadStateAsync(string file, CancellationToken cancellationToken)
	{
		try
		{
			await using var stream = File.OpenRead(file);
			return await JsonSerializer.DeserializeAsync<TickState>(stream, cancellationToken: cancellationToken) ?? TickState.Empty;
		}
		catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or JsonException)
		{
			return TickState.Empty;
		}
	}

	private static async Task WriteStateAsync(string file, TickState state, CancellationToken cancellationToken)
	{
		Directory.CreateDirectory(Path.GetDirectoryName(file)!);
		var temporary = $"{file}.{Environment.ProcessId}.tmp";
		await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(state), cancellationToken);
		File.Move(temporary, file, overwrite: true);
	}

	/// <summary>What a schedule runs, kept so that it survives a recreate of its sandbox.</summary>
	internal sealed record Job(int Every, string Command);

	internal sealed record TickState(DateTimeOffset? LastRun, int? ExitCode, int Failures, bool Notified)
	{
		public static readonly TickState Empty = new(null, null, 0, false);
	}
}
