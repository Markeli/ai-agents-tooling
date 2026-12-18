namespace AgentSandbox;

/// <summary>What the command line asks for.</summary>
internal sealed record LauncherOptions
{
	/// <summary>The repository, a directory inside it, or with <see cref="Direct"/> any directory to mount.</summary>
	public string Path { get; init; } = ".";

	/// <summary>Mount <see cref="Path"/> directly (<c>sbx create</c> without <c>--clone</c>); refused inside a git repository.</summary>
	public bool Direct { get; init; }

	/// <summary>Mount <see cref="Path"/> directly even inside a git repository, whose <c>.git</c> the sandbox can then write.</summary>
	public bool DirectRepo { get; init; }

	/// <summary>Create the sandbox without a path (<c>sbx create</c> with no workspace); <see cref="Path"/> is unused.</summary>
	public bool NoWorkspace { get; init; }

	/// <summary>The sandbox name; <see langword="null"/> derives it from the repository or directory.</summary>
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
/// <param name="ResolveKit">Returns the kit directory (<c>AGENT_SANDBOX_KIT</c>, or an embedded kit), only when needed.</param>
internal sealed record LauncherSettings(
	string SshSocket,
	string SshKey,
	string Image,
	Func<CancellationToken, Task<string>> ResolveKit)
{
	/// <summary>The sandbox-scoped secrets bound before <c>sbx create</c>; <see langword="null"/> means the bot's.</summary>
	public IReadOnlyList<SecretBinding>? Secrets { get; init; }
}

/// <summary>A sandbox-scoped sbx secret whose value a host command prints.</summary>
/// <param name="Service">The sbx service (<c>github</c>, <c>gitlab</c>).</param>
/// <param name="KeychainItem">The Keychain item that must exist; read by <paramref name="Command"/>.</param>
/// <param name="Command">The command sbx runs; <see langword="null"/> means a plain Keychain lookup of the item.</param>
/// <param name="Refresh">How long sbx keeps the value (<c>sbx secret set --refresh</c>); <see langword="null"/>: sbx's default.</param>
/// <param name="Hint">Where to read how to create the item, shown when it is missing.</param>
internal sealed record SecretBinding(
	string Service, string KeychainItem, string? Command = null, string? Refresh = null, string? Hint = null);
