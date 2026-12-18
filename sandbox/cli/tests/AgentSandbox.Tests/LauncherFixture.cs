using AgentSandbox.Platform;
using AgentSandbox.Processes;

namespace AgentSandbox.Tests;

/// <summary>
/// A host where everything works: the repository /work/app, a running bot agent and both keychain items; an existing
/// sandbox is a clone of /work/app unless <see cref="Inspect"/> says otherwise.
/// </summary>
internal sealed class LauncherFixture
{
	public const string Repo = "/work/app";
	public const string Socket = "/home/owner/.ssh/markeli-agent.sock";
	public const string Kit = "/kits/markeli-agent-claude";
	public const string Image = "ghcr.io/markeli/claude-sandbox:latest";

	public LauncherFixture(string name = "app")
	{
		Name = name;
		Runner
			.On($"git -c core.fsmonitor=false -c core.hooksPath=/dev/null -C {Repo} rev-parse --show-toplevel", 0, $"{Repo}\n")
			.On("sbx settings get ssh.agentSocketPath", 0, $"{Socket}\n")
			.On("sbx ls", _ => new ProcessResult(0, Exists ? $"SANDBOX   AGENT\n{Name}   claude\n" : "SANDBOX   AGENT\n"))
			.On($"sbx inspect {Name} --json", _ => new ProcessResult(0, Inspect))
			.OnProgram("git", spec => spec.Arguments switch
			{
				[.., "config", "--get", "core.worktree"] => new ProcessResult(1),
				[.., "remote", "get-url", _] => new ProcessResult(2),
				[.., "rev-parse", "--show-toplevel"] => new ProcessResult(
					128, StdErr: "fatal: not a git repository (or any of the parent directories): .git\n"),
				_ => null,
			})
			.OnProgram("sh", spec => spec.Arguments is ["-c", "cd -- \"$1\" && pwd -P", "sh", var path]
				? new ProcessResult(0, $"{path.TrimEnd('/')}\n")
				: null)
			.On($"sbx secret set github --sandbox {Name} --command lookup agent/personal-github", 0)
			.On($"sbx secret set gitlab --sandbox {Name} --command lookup agent/personal-gitlab", 0)
			.On($"sbx create --clone --pull missing --name {Name} --template {Image} claude --kit {Kit} {Repo}", _ =>
			{
				Exists = true;
				return new ProcessResult(0);
			})
			.On(
				$"sbx exec {Name} sh -c cat /etc/claude-code/image-release 2>/dev/null || echo VERSION=unversioned",
				0,
				"VERSION=1.0.1\nTREE=abc\nREVISION=0123456789abcdef0123456789abcdef01234567\n")
			.On($"sbx run --name {Name}", 0)
			.On($"sbx exec {Name} true", 0)
			.On($"sbx stop {Name}", 0)
			.On($"git -C {Repo} fetch sandbox-{Name} --quiet", 0)
			.On($"git -C {Repo} rev-list --max-count=1 --remotes=sandbox-{Name} --not --remotes=origin", 0)
			.On($"sbx rm {Name}", RemoveSandbox)
			.On($"sbx rm --force {Name}", RemoveSandbox);
	}

	public string Name { get; }

	public bool Exists { get; set; }

	/// <summary>What <c>sbx inspect &lt;name&gt; --json</c> prints (trimmed output of sbx 0.49.1).</summary>
	public string Inspect { get; set; } = CloneInspect(Repo);

	public FakeProcessRunner Runner { get; } = new();

	public FakeSecretStore Secrets { get; } = new("agent/personal-github", "agent/personal-gitlab");

	public FakeBotSshAgent SshAgent { get; } = new();

	public StringWriter Output { get; } = new();

	public StringWriter Error { get; } = new();

	public LauncherSettings Settings { get; set; } = new(Socket, "/home/owner/.ssh/markeli_agent", Image, _ => Task.FromResult(Kit));

	public Task<int> RunAsync(LauncherOptions options) =>
		new Launcher(Runner, Secrets, SshAgent, Output, Error).RunAsync(options, Settings, CancellationToken.None);

	public static string CloneInspect(string repo) =>
		$$"""{"name": "app", "state": "stopped", "workspace": "{{repo}}", "source_repo_dir": "{{repo}}"}""";

	public static string DirectInspect(string path) => $$"""{"name": "app", "state": "stopped", "workspace": "{{path}}"}""";

	private ProcessResult RemoveSandbox(ProcessSpec spec)
	{
		Exists = false;
		return new ProcessResult(0);
	}
}

internal sealed class FakeSecretStore(params string[] items) : ISecretStore
{
	public HashSet<string> Items { get; } = [.. items];

	public Task<bool> ContainsAsync(string item, CancellationToken cancellationToken) => Task.FromResult(Items.Contains(item));

	public string LookupCommand(string item) => $"lookup {item}";

	public Dictionary<string, string> Values { get; } = [];

	public Task StoreAsync(string item, string value, CancellationToken cancellationToken)
	{
		Items.Add(item);
		Values[item] = value;
		return Task.CompletedTask;
	}

	public Task<string?> ReadAsync(string item, CancellationToken cancellationToken) =>
		Task.FromResult(Values.TryGetValue(item, out var value) ? value : Items.Contains(item) ? string.Empty : null);
}

internal sealed class FakeBotSshAgent : IBotSshAgent
{
	public List<(string Socket, string Key)> Loads { get; } = [];

	public Exception? Failure { get; set; }

	public Task EnsureLoadedAsync(string socket, string keyPath, CancellationToken cancellationToken)
	{
		Loads.Add((socket, keyPath));
		return Failure is null ? Task.CompletedTask : Task.FromException(Failure);
	}
}
