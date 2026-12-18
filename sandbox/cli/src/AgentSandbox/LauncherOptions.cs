namespace AgentSandbox;

/// <summary>What the command line asks for.</summary>
internal sealed record LauncherOptions
{
	/// <summary>
	/// The repository, a directory inside it, or with <see cref="Direct"/> any directory to mount; <see langword="null"/>:
	/// the kit's workspace, or the current directory.
	/// </summary>
	public string? Path { get; init; }

	/// <summary>The embedded kit (or the one <c>AGENT_SANDBOX_KIT</c> points to); <see langword="null"/>: the bot's.</summary>
	public string? Kit { get; init; }

	/// <summary>Mount <see cref="Path"/> directly (<c>sbx create</c> without <c>--clone</c>); refused inside a git repository.</summary>
	public bool Direct { get; init; }

	/// <summary>Mount <see cref="Path"/> directly even inside a git repository, whose <c>.git</c> the sandbox can then write.</summary>
	public bool DirectRepo { get; init; }

	/// <summary>Create the sandbox without a path (<c>sbx create</c> with no workspace); <see cref="Path"/> is unused.</summary>
	public bool NoWorkspace { get; init; }

	/// <summary>The sandbox name; <see langword="null"/>: the kit's, or derived from the repository or directory.</summary>
	public string? Name { get; init; }

	public bool NoAttach { get; init; }

	public bool Recreate { get; init; }

	public bool Yes { get; init; }

	/// <summary>Create the sandbox from a freshly pulled image (<c>sbx create --pull always</c>) instead of a local one.</summary>
	public bool ForcePull { get; init; }

	/// <summary>Arguments after <c>--</c>, passed to the agent through <c>sbx run</c>.</summary>
	public IReadOnlyList<string> AgentArguments { get; init; } = [];
}

/// <summary>Host settings, overridable through environment variables.</summary>
/// <param name="SshSocket">The bot's ssh-agent socket (<c>AGENT_SSH_SOCK</c>).</param>
/// <param name="SshKey">The bot's private key (<c>AGENT_SSH_KEY</c>).</param>
/// <param name="Image">The toolchain image for <c>sbx create --template</c> (<c>AGENT_SANDBOX_IMAGE</c>).</param>
/// <param name="ResolveKit">Writes a kit by name and returns its directory, only when a sandbox is created.</param>
/// <param name="LoadKit">Reads a kit's profile by name without writing anything.</param>
/// <param name="ToolPath">The absolute path of agent-sandbox, which sbx runs for GitHub App tokens.</param>
/// <param name="GitHubAppsFile">Where the setup saves the GitHub Apps' ids.</param>
/// <param name="Schedule">The schedules, paused while their sandbox is recreated.</param>
internal sealed record LauncherSettings(
	string SshSocket,
	string SshKey,
	string Image,
	Func<string, CancellationToken, Task<string>> ResolveKit,
	Func<string, CancellationToken, Task<ResolvedKit>> LoadKit,
	string ToolPath,
	string GitHubAppsFile,
	ScheduleSettings Schedule);

/// <summary>A sandbox-scoped sbx secret whose value a host command prints.</summary>
/// <param name="Service">The sbx service (<c>github</c>, <c>gitlab</c>).</param>
/// <param name="KeychainItem">The Keychain item, read by <paramref name="Command"/>.</param>
/// <param name="Command">The command sbx runs; <see langword="null"/> means a plain Keychain lookup of the item.</param>
/// <param name="Refresh">How long sbx keeps the value (<c>sbx secret set --refresh</c>); <see langword="null"/>: sbx's default.</param>
internal sealed record SecretBinding(string Service, string KeychainItem, string? Command = null, string? Refresh = null);
