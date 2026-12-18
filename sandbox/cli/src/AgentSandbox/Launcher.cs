using System.Text.RegularExpressions;
using AgentSandbox.Platform;
using AgentSandbox.Processes;

namespace AgentSandbox;

/// <summary>
/// Creates (once) and attaches to a sandbox from a kit for a repository (clone mode), a directory (direct mode) or
/// nothing; the kit's profile names its secrets, which are set up while the sandbox is created, and its managed settings.
/// </summary>
internal sealed partial class Launcher(
	IProcessRunner runner,
	ISecretStore secrets,
	IBotSshAgent sshAgent,
	KitSetup setup,
	Schedule schedule,
	TextWriter output,
	TextWriter error)
{
	// The built-in agent name sbx resolves to its published v3 kit; the embedded kit is a mixin for it
	private const string Agent = "claude";

	// A directly mounted directory's .git is writable from the sandbox: git on the host must not run the hooks or the
	// fsmonitor command it may have set there
	private static readonly string[] GitInSandboxDirectory = ["-c", "core.fsmonitor=false", "-c", "core.hooksPath=/dev/null"];

	public async Task<int> RunAsync(LauncherOptions options, LauncherSettings settings, CancellationToken cancellationToken)
	{
		var kit = await settings.LoadKit(options.Kit ?? EmbeddedKits.Default, cancellationToken);
		var source = await ResolveSourceAsync(WithKitWorkspace(options, kit.Profile), cancellationToken);
		var name = options.Name
			?? kit.Profile.Name
			?? (source.IsNone ? throw new LauncherException("a sandbox without a workspace needs a --name") : DeriveName(source.Path));
		if (!ValidName().IsMatch(name))
		{
			throw new LauncherException(
				$"invalid sandbox name '{name}': use lowercase letters, digits and hyphens, starting with a letter or digit");
		}

		await EnsureBotAgentAsync(settings, cancellationToken);

		var exists = await SandboxExistsAsync(name, cancellationToken);
		if (exists && !options.Recreate && await InspectAsync(name, cancellationToken) is var existing && existing != source)
		{
			throw new LauncherException(
				$"sandbox {existing.Describe(name)}, not as asked ({source.Describe(name)}): "
				+ "use --recreate to replace it, or --name to keep both");
		}

		IReadOnlyList<SecretBinding> bindings = [];
		var kitDirectory = string.Empty;
		var scheduled = false;
		if (!exists || options.Recreate)
		{
			// Before removing or creating anything: a kit that can't be written or a secret that isn't set up must stop a
			// recreate before it removes the sandbox, and leave no secrets bound to a sandbox that never appears
			kitDirectory = await settings.ResolveKit(kit.Name, cancellationToken);
			bindings = await setup.EnsureAsync(kit, settings.ToolPath, settings.GitHubAppsFile, cancellationToken);
		}

		if (exists && options.Recreate)
		{
			// A scheduled run must not reach the new sandbox before its managed settings are in, nor go on if this fails
			scheduled = await schedule.UnloadAsync(name, settings.Schedule, cancellationToken);
			await RecreateAsync(await InspectAsync(name, cancellationToken), name, options.Yes, cancellationToken);
			exists = await SandboxExistsAsync(name, cancellationToken);
		}

		if (!exists)
		{
			// Sandbox-scoped secrets can exist before the sandbox; the kit's first-run approval then finds them
			foreach (var secret in bindings)
			{
				await BindSecretAsync(name, secret, cancellationToken);
			}

			string[] create = ["create", .. source.IsClone ? ["--clone"] : Array.Empty<string>(), "--pull",
				options.ForcePull ? "always" : "missing", "--name", name, "--template", settings.Image, Agent, "--kit",
				kitDirectory, .. source.IsNone ? Array.Empty<string>() : [source.Path]];
			await RunInteractiveOrExitAsync(Sbx(create), cancellationToken);

			if (kit.ManagedSettings is { } managed)
			{
				await InstallManagedSettingsAsync(name, kit.Name, managed, cancellationToken);
			}

			if (scheduled)
			{
				await schedule.ReloadAsync(name, settings.Schedule, cancellationToken);
			}
		}

		await PrintImageAsync(name, cancellationToken);

		if (options.NoAttach)
		{
			await output.WriteLineAsync($"agent-sandbox: {name} ready (not attached)");
			return 0;
		}

		string[] run = options.AgentArguments.Count == 0
			? ["run", "--name", name]
			: ["run", "--name", name, "--", .. options.AgentArguments];
		return await runner.RunInteractiveAsync(Sbx(run), cancellationToken);
	}

	// Without a path, a kit with a workspace of its own mounts that directory directly, made if needed; any other uses the
	// current directory
	private static LauncherOptions WithKitWorkspace(LauncherOptions options, KitProfile profile)
	{
		if (options.Path is not null || options.NoWorkspace)
		{
			return options;
		}

		if (profile.Workspace is not { } workspace)
		{
			return options with { Path = "." };
		}

		var path = workspace.StartsWith("~/", StringComparison.Ordinal)
			? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), workspace[2..])
			: workspace;
		Directory.CreateDirectory(path);
		return options with { Path = path, Direct = true };
	}

	// The kit's deny rules and the like: Claude Code merges managed-settings.d after the image's managed-settings.json.
	// Passed base64-encoded as an argument, so no quoting and no stdin through sbx exec
	private async Task InstallManagedSettingsAsync(string name, string kit, string content, CancellationToken cancellationToken)
	{
		var target = $"/etc/claude-code/managed-settings.d/50-{kit}.json";
		var result = await runner.RunAsync(
			Sbx("exec", name, "sh", "-c", "printf %s \"$1\" | base64 -d | sudo install -D -m 0644 /dev/stdin \"$2\"", "sh",
				Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(content)), target),
			cancellationToken);
		if (!result.Succeeded)
		{
			throw new LauncherException(
				$"cannot install the managed settings of kit {kit} in {name} ({target}): {result.StdOut}{result.StdErr}".TrimEnd());
		}
	}

	/// <summary>The directory name, lowercased, with dots and underscores turned into hyphens.</summary>
	internal static string DeriveName(string path) =>
		Path.GetFileName(path.TrimEnd('/', '\\')).ToLowerInvariant().Replace('.', '-').Replace('_', '-');

	// Clone mode needs the repository's top level; any directory that isn't inside a repository is mounted directly
	// (docs/specs/2026-10-16-sandbox-direct-mode.md)
	private async Task<SandboxSource> ResolveSourceAsync(LauncherOptions options, CancellationToken cancellationToken)
	{
		if (options.NoWorkspace)
		{
			return SandboxSource.None;
		}

		if (options.DirectRepo)
		{
			return SandboxSource.Direct(await ResolveDirectoryAsync(options.Path!, cancellationToken));
		}

		// git's messages are translated: the C locale keeps "not a git repository" recognisable
		var result = await runner.RunAsync(
			new ProcessSpec("git", [.. GitInSandboxDirectory, "-C", options.Path!, "rev-parse", "--show-toplevel"])
			{
				Environment = new Dictionary<string, string> { ["LC_ALL"] = "C" },
			},
			cancellationToken);
		if (result.Succeeded && options.Direct)
		{
			throw new LauncherException(
				$"{options.Path!} is in the git repository {result.StdOut.TrimEnd('\r', '\n')}: mounted directly, the sandbox "
				+ "can write its .git, which git on the Mac then runs (hooks, core.fsmonitor); use clone mode, or "
				+ "--direct-repo to mount it anyway");
		}

		if (result.Succeeded)
		{
			// A directly mounted .git can set core.worktree and so name any directory as the top level: such a repository
			// isn't cloned, nor is one whose top level doesn't contain the path
			var top = result.StdOut.TrimEnd('\r', '\n');
			var directory = await ResolveDirectoryAsync(options.Path!, cancellationToken);
			var worktree = await runner.RunAsync(
				new ProcessSpec("git", [.. GitInSandboxDirectory, "-C", options.Path!, "config", "--get", "core.worktree"]),
				cancellationToken);
			if (worktree.ExitCode != 1
				|| (directory != top && !directory.StartsWith(Path.TrimEndingDirectorySeparator(top) + "/", StringComparison.Ordinal)))
			{
				throw new LauncherException(
					$"won't clone {top} for {directory}: its git configuration sets core.worktree or the top level doesn't "
					+ "contain the path (check .git/config there), or use --direct");
			}

			return SandboxSource.CloneOf(top);
		}

		if (!result.StdErr.Contains("not a git repository", StringComparison.Ordinal))
		{
			// A path that doesn't exist, or git itself failing: git's own message says why
			await error.WriteAsync(result.StdErr);
			throw LauncherException.ExitWith(result.ExitCode);
		}

		var path = await ResolveDirectoryAsync(options.Path!, cancellationToken);
		if (!options.Direct)
		{
			await error.WriteLineAsync($"agent-sandbox: {path} is not in a git repository, mounting it directly (--direct)");
		}

		return SandboxSource.Direct(path);
	}

	// Symlinks resolved, as git rev-parse resolves them in clone mode: /tmp/x and /private/tmp/x on macOS are one sandbox
	internal async Task<string> ResolveDirectoryAsync(string path, CancellationToken cancellationToken)
	{
		var result = await runner.RunAsync(new ProcessSpec("sh", ["-c", "cd -- \"$1\" && pwd -P", "sh", path]), cancellationToken);
		if (!result.Succeeded)
		{
			await error.WriteAsync(result.StdErr);
			throw LauncherException.ExitWith(result.ExitCode);
		}

		return result.StdOut.TrimEnd('\r', '\n');
	}

	// What the sandbox was made from is read from sbx, never assumed from the current command line
	private async Task<SandboxSource> InspectAsync(string name, CancellationToken cancellationToken)
	{
		var result = await runner.RunAsync(Sbx("inspect", name, "--json"), cancellationToken);
		return (result.Succeeded ? SandboxSource.FromInspect(result.StdOut) : null)
			?? throw new LauncherException(
				$"cannot tell whether sandbox {name} is a clone or a directory (sbx inspect {name} --json, exit "
				+ $"{result.ExitCode}); nothing was changed");
	}

	private async Task EnsureBotAgentAsync(LauncherSettings settings, CancellationToken cancellationToken)
	{
		await sshAgent.EnsureLoadedAsync(settings.SshSocket, settings.SshKey, cancellationToken);
		var configured = await runner.RunAsync(Sbx("settings", "get", "ssh.agentSocketPath"), cancellationToken);
		if (!configured.Succeeded)
		{
			// Usually the sbx daemon isn't running: its own message says so, unlike an empty socket path
			throw new LauncherException(
				$"cannot read sbx setting ssh.agentSocketPath (exit {configured.ExitCode}): {configured.StdOut}{configured.StdErr}".TrimEnd());
		}

		var socket = configured.StdOut.TrimEnd('\r', '\n');
		if (socket != settings.SshSocket)
		{
			throw new LauncherException(
				$"sbx forwards '{socket}', expected '{settings.SshSocket}': "
				+ $"run sbx settings set ssh.agentSocketPath {settings.SshSocket} && sbx daemon restart");
		}
	}

	private async Task BindSecretAsync(string name, SecretBinding secret, CancellationToken cancellationToken)
	{
		string[] arguments = ["secret", "set", secret.Service, "--sandbox", name, "--command",
			secret.Command ?? secrets.LookupCommand(secret.KeychainItem),
			.. secret.Refresh is { } refresh ? ["--refresh", refresh] : Array.Empty<string>()];

		// sbx reports success on stderr with colour codes that come out garbled when stdout isn't a terminal: show it only on failure
		var result = await runner.RunAsync(Sbx(arguments), cancellationToken);
		if (!result.Succeeded)
		{
			throw new LauncherException(
				$"cannot set secret {secret.Service} for {name}: {result.StdOut}{result.StdErr}".TrimEnd());
		}
	}

	private async Task<bool> SandboxExistsAsync(string name, CancellationToken cancellationToken)
	{
		var result = await runner.RunAsync(Sbx("ls"), cancellationToken);
		return result.Succeeded
			&& result.StdOut
				.Split('\n')
				.Skip(1)
				.Select(line => line.Split((char[])[' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault())
				.Contains(name);
	}

	private async Task RecreateAsync(SandboxSource existing, string name, bool yes, CancellationToken cancellationToken)
	{
		if (existing.IsClone)
		{
			await CheckPushedAsync(existing.Path, name, cancellationToken);
		}
		else if (!existing.IsNone)
		{
			await CheckNotACloneAsync(existing.Path, name, cancellationToken);
		}

		// sbx 0.56 refuses to remove a running sandbox without --force, and the checks above start it
		var stop = await runner.RunAsync(Sbx("stop", name) with { StdErr = OutputMode.Inherit }, cancellationToken);
		if (!stop.Succeeded)
		{
			throw new LauncherException($"cannot stop {name} before removing it; nothing was removed");
		}

		await RunInteractiveOrExitAsync(yes ? Sbx("rm", "--force", name) : Sbx("rm", name), cancellationToken);
	}

	// A directly mounted sandbox has nothing of its own to lose: its files are the host's. sbx adds the
	// "sandbox-<name>" remote only for clones, so finding it means sbx inspect was misread, and a clone with unpushed
	// commits would be removed unchecked
	private async Task CheckNotACloneAsync(string workspace, string name, CancellationToken cancellationToken)
	{
		// The remote exists only while the sandbox runs, as in CheckPushedAsync
		var start = await runner.RunAsync(Sbx("exec", name, "true") with { StdErr = OutputMode.Inherit }, cancellationToken);
		if (!start.Succeeded)
		{
			throw new LauncherException($"cannot start {name} to check that it isn't a clone; nothing was removed");
		}

		var remote = await runner.RunAsync(
			new ProcessSpec("git", [.. GitInSandboxDirectory, "-C", workspace, "remote", "get-url", $"sandbox-{name}"]),
			cancellationToken);
		if (remote.Succeeded)
		{
			throw new LauncherException(
				$"sbx inspect says {name} mounts {workspace} directly, but {workspace} has the clone remote sandbox-{name}; "
				+ "nothing was removed");
		}
	}

	// Clone mode adds a "sandbox-<name>" git remote to the host repo, served by a git-daemon inside the sandbox
	// (see sandbox/README.md). That lets us check for commits the sandbox has that origin doesn't, without any
	// access to the sandbox itself. It cannot see uncommitted/staged-but-not-committed changes in the sandbox's
	// working tree (git-daemon only serves refs) — recreate does not guard against losing those.
	private async Task CheckPushedAsync(string repo, string name, CancellationToken cancellationToken)
	{
		var remote = $"sandbox-{name}";

		// The remote (and its git-daemon) only exists while the sandbox is running, so a stopped sandbox must be started
		// before it can be fetched. sbx exec starts a stopped sandbox as a side effect of running a command in it.
		var start = await runner.RunAsync(Sbx("exec", name, "true") with { StdErr = OutputMode.Inherit }, cancellationToken);
		if (!start.Succeeded)
		{
			throw new LauncherException($"cannot start {remote}");
		}

		var fetch = await runner.RunAsync(
			new ProcessSpec("git", ["-C", repo, "fetch", remote, "--quiet"]) { StdErr = OutputMode.Inherit },
			cancellationToken);
		if (!fetch.Succeeded)
		{
			throw new LauncherException($"cannot fetch {remote}; is the sandbox still running? (sbx ls)");
		}

		var compare = await runner.RunAsync(
			new ProcessSpec("git", ["-C", repo, "rev-list", "--max-count=1", $"--remotes={remote}", "--not", "--remotes=origin"])
			{
				StdErr = OutputMode.Inherit,
			},
			cancellationToken);
		if (!compare.Succeeded)
		{
			throw new LauncherException($"cannot compare {remote} against origin");
		}

		var unpushed = compare.StdOut.Trim();
		if (unpushed.Length > 0)
		{
			throw new LauncherException(
				$"{remote} has commits not pushed to origin (e.g. {unpushed}); push them first, then retry --recreate");
		}
	}

	private async Task PrintImageAsync(string name, CancellationToken cancellationToken)
	{
		// Images from before 1.0.0 have no image-release file
		var release = await runner.RunAsync(
			Sbx("exec", name, "sh", "-c", "cat /etc/claude-code/image-release 2>/dev/null || echo VERSION=unversioned"),
			cancellationToken);
		var description = SandboxImage.DescribeRelease(release.Succeeded ? release.StdOut : string.Empty);

		await output.WriteLineAsync($"agent-sandbox: {name} runs image {description}");
	}

	private async Task RunInteractiveOrExitAsync(ProcessSpec spec, CancellationToken cancellationToken)
	{
		var exitCode = await runner.RunInteractiveAsync(spec, cancellationToken);
		if (exitCode != 0)
		{
			throw LauncherException.ExitWith(exitCode);
		}
	}

	private static ProcessSpec Sbx(params string[] arguments) => new("sbx", arguments);

	[GeneratedRegex("^[a-z0-9][a-z0-9-]*$")]
	private static partial Regex ValidName();
}
