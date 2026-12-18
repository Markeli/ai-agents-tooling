using AgentSandbox;
using AgentSandbox.Mcp;
using AgentSandbox.Platform;
using AgentSandbox.Processes;

return await LauncherCommand.InvokeAsync(
	args,
	RunAsync,
	SetupGrafanaAsync,
	Console.Out,
	Console.Error,
	CancellationToken.None,
	new ToolHandlers(
		(options, ct) => NewSchedule().StartAsync(options, ScheduleSettings(Home()), ct),
		(name, ct) => NewSchedule().StopAsync(name, ScheduleSettings(Home()), ct),
		(name, ct) => NewSchedule().StatusAsync(name, ScheduleSettings(Home()), ct),
		ct => NewSchedule().ListAsync(ScheduleSettings(Home()), ct),
		(name, directory, command, ct) => NewSchedule().TickAsync(name, directory, command, ScheduleSettings(Home()), ct),
		AppTokenAsync));

static async Task<int> RunAsync(LauncherOptions options, CancellationToken cancellationToken)
{
	EnsureMacOS();

	var runner = new ProcessRunner();
	var secrets = new MacKeychainSecretStore(runner);
	var launcher = new Launcher(
		runner,
		secrets,
		new MacBotSshAgent(runner),
		new KitSetup(
			secrets, new ConsolePrompt(), new GitHubAppToken(secrets, new HttpClientHandler(), TimeProvider.System, Console.Out),
			Console.Out),
		NewSchedule(runner),
		Console.Out,
		Console.Error);
	return await launcher.RunAsync(options, LauncherSettings(Home()), cancellationToken);
}

static Schedule NewSchedule(ProcessRunner? runner = null)
{
	EnsureMacOS();

	runner ??= new ProcessRunner();
	return new Schedule(runner, new MacBotSshAgent(runner), TimeProvider.System, Console.Out, Console.Error);
}

static LauncherSettings LauncherSettings(string home)
{
	var data = EmbeddedKits.DefaultDataDirectory(GetEnvironmentVariable, home);
	return new(
		SshSocket: SshSocket(home),
		SshKey: SshKey(home),
		Image: GetEnvironmentVariable("AGENT_SANDBOX_IMAGE") ?? SandboxImage.Default,
		ResolveKit: async (kit, ct) => GetEnvironmentVariable("AGENT_SANDBOX_KIT")
			?? await EmbeddedKits.ExtractAsync(kit, data, EmbeddedKits.ToolVersion, ct),
		LoadKit: LoadKitAsync,
		ToolPath: ToolPath(home),
		GitHubAppsFile: Path.Combine(
			GetEnvironmentVariable("XDG_CONFIG_HOME") ?? Path.Combine(home, ".config"), "agent-sandbox", "github-apps.json"),
		Schedule: ScheduleSettings(home));
}

static ScheduleSettings ScheduleSettings(string home) =>
	new(
		Home: home,
		DataDirectory: EmbeddedKits.DefaultDataDirectory(GetEnvironmentVariable, home),
		ToolPath: ToolPath(home),
		SshSocket: SshSocket(home),
		SshKey: SshKey(home),
		LoadKit: LoadKitAsync);

// AGENT_SANDBOX_KIT replaces the embedded kit's directory, as for sbx create
static Task<ResolvedKit> LoadKitAsync(string kit, CancellationToken cancellationToken) =>
	EmbeddedKits.LoadAsync(kit, GetEnvironmentVariable("AGENT_SANDBOX_KIT"), cancellationToken);

static string SshSocket(string home) => GetEnvironmentVariable("AGENT_SSH_SOCK") ?? Path.Combine(home, ".ssh", "markeli-agent.sock");

static string SshKey(string home) => GetEnvironmentVariable("AGENT_SSH_KEY") ?? Path.Combine(home, ".ssh", "markeli_agent");

static async Task<int> AppTokenAsync(GitHubAppTokenOptions options, CancellationToken cancellationToken)
{
	EnsureMacOS();

	var runner = new ProcessRunner();
	using var handler = new HttpClientHandler();
	return await new GitHubAppToken(new MacKeychainSecretStore(runner), handler, TimeProvider.System, Console.Out)
		.RunAsync(options, cancellationToken);
}

// sbx and launchd run the tool long after this process: the dotnet tool shim keeps its path across updates, unlike the
// versioned executable it starts
static string ToolPath(string home) =>
	GetEnvironmentVariable("AGENT_SANDBOX_TOOL")
	?? (Path.Combine(home, ".dotnet", "tools", "agent-sandbox") is var shim && File.Exists(shim) ? shim : null)
	?? Environment.ProcessPath
	?? throw new LauncherException("cannot tell where agent-sandbox is installed; set AGENT_SANDBOX_TOOL");

static async Task<int> SetupGrafanaAsync(GrafanaSetupOptions options, CancellationToken cancellationToken)
{
	EnsureMacOS();

	var home = Home();
	var settings = new McpSetupSettings(
		Home: home,
		DataDirectory: EmbeddedKits.DefaultDataDirectory(GetEnvironmentVariable, home),
		ToolVersion: EmbeddedKits.ToolVersion,
		SearchPath: Environment.GetEnvironmentVariable("PATH"),
		ExtraProgramDirectories: McpSetupSettings.HomebrewDirectories,
		OwnerAccount: Environment.UserName);

	var runner = new ProcessRunner();
	return await new GrafanaMcpSetup(runner, new MacKeychainSecretStore(runner), Console.Out)
		.RunAsync(options, settings, cancellationToken);
}

static void EnsureMacOS()
{
	if (!OperatingSystem.IsMacOS())
	{
		throw new LauncherException(
			"only macOS hosts are supported for now; see https://github.com/Markeli/ai-agents-tooling/issues/28");
	}
}

static string Home() => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

// Empty counts as unset, like ${VAR:-default} in the bash launcher this replaces
static string? GetEnvironmentVariable(string name) =>
	Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;
