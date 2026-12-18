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
	new ReviewerHandlers(
		(options, ct) => Reviewer(out var settings).StartAsync(options, settings, ct),
		ct => Reviewer(out var settings).StopAsync(settings, ct),
		ct => Reviewer(out var settings).StatusAsync(settings, ct),
		(directory, ct) => Reviewer(out var settings).TickAsync(directory, settings, ct),
		AppTokenAsync));

static async Task<int> RunAsync(LauncherOptions options, CancellationToken cancellationToken)
{
	EnsureMacOS();

	var runner = new ProcessRunner();
	return await NewLauncher(runner).RunAsync(options, LauncherSettings(Home()), cancellationToken);
}

static Launcher NewLauncher(ProcessRunner runner) =>
	new(runner, new MacKeychainSecretStore(runner), new MacBotSshAgent(runner), Console.Out, Console.Error);

static LauncherSettings LauncherSettings(string home) =>
	new(
		SshSocket: GetEnvironmentVariable("AGENT_SSH_SOCK") ?? Path.Combine(home, ".ssh", "markeli-agent.sock"),
		SshKey: GetEnvironmentVariable("AGENT_SSH_KEY") ?? Path.Combine(home, ".ssh", "markeli_agent"),
		Image: GetEnvironmentVariable("AGENT_SANDBOX_IMAGE") ?? SandboxImage.Default,
		ResolveKit: async ct => GetEnvironmentVariable("AGENT_SANDBOX_KIT")
			?? await EmbeddedKits.ExtractAsync(
				EmbeddedKits.Default, EmbeddedKits.DefaultDataDirectory(GetEnvironmentVariable, home), EmbeddedKits.ToolVersion, ct));

static Reviewer Reviewer(out ReviewerSettings settings)
{
	EnsureMacOS();

	var home = Home();
	var data = EmbeddedKits.DefaultDataDirectory(GetEnvironmentVariable, home);
	settings = new ReviewerSettings(
		Home: home,
		DataDirectory: data,
		ConfigDirectory: GetEnvironmentVariable("XDG_CONFIG_HOME") ?? Path.Combine(home, ".config"),
		ToolPath: ToolPath(home),
		Launcher: LauncherSettings(home),
		ResolveKit: ct => EmbeddedKits.ExtractAsync(EmbeddedKits.Reviewer, data, EmbeddedKits.ToolVersion, ct),
		GetEnvironmentVariable: GetEnvironmentVariable);

	var runner = new ProcessRunner();
	var secrets = new MacKeychainSecretStore(runner);
	return new Reviewer(
		runner,
		secrets,
		new MacBotSshAgent(runner),
		new ReviewerSetup(
			secrets,
			new ConsolePrompt(),
			new GitHubAppToken(secrets, new HttpClientHandler(), TimeProvider.System, Console.Out),
			Console.Out),
		NewLauncher(runner),
		TimeProvider.System,
		Console.Out,
		Console.Error);
}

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
