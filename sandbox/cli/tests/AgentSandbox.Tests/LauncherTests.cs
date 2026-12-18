using AgentSandbox.Processes;

namespace AgentSandbox.Tests;

public sealed class LauncherTests
{
	private static readonly LauncherOptions Defaults = new() { Path = LauncherFixture.Repo };

	[Fact]
	public async Task Creates_a_missing_sandbox_with_the_bot_secrets_then_attaches()
	{
		var fixture = new LauncherFixture();

		var exitCode = await fixture.RunAsync(Defaults);

		exitCode.Should().Be(0);
		fixture.SshAgent.Loads.Should().Equal((LauncherFixture.Socket, "/home/owner/.ssh/markeli_agent"));
		fixture.Runner.CommandLines.Should().Equal(
			"git -c core.fsmonitor=false -c core.hooksPath=/dev/null -C /work/app rev-parse --show-toplevel",
			"sh -c cd -- \"$1\" && pwd -P sh /work/app",
			"git -c core.fsmonitor=false -c core.hooksPath=/dev/null -C /work/app config --get core.worktree",
			"sbx settings get ssh.agentSocketPath",
			"sbx ls",
			"sbx secret set github --sandbox app --command lookup agent/personal-github",
			"sbx secret set gitlab --sandbox app --command lookup agent/personal-gitlab",
			"sbx create --clone --pull missing --name app --template ghcr.io/markeli/claude-sandbox:latest claude --kit /kits/markeli-agent-claude /work/app",
			"sbx exec app sh -c cat /etc/claude-code/image-release 2>/dev/null || echo VERSION=unversioned",
			"sbx run --name app");
		fixture.Runner.Calls.Where(c => c.Interactive).Select(c => c.Spec.CommandLine).Should().Equal(
			"sbx create --clone --pull missing --name app --template ghcr.io/markeli/claude-sandbox:latest claude --kit /kits/markeli-agent-claude /work/app",
			"sbx run --name app");
		fixture.Output.ToString().Should().Be(
			"agent-sandbox: app runs image version 1.0.1, revision 0123456\n");
	}

	[Fact]
	public async Task Attaches_to_an_existing_sandbox_without_creating_it_and_passes_the_agent_arguments()
	{
		var fixture = new LauncherFixture { Exists = true };
		fixture.Runner.On("sbx run --name app -- -c --model opus", 0);
		var kitResolved = false;
		fixture.Settings = fixture.Settings with { ResolveKit = (_, _) => { kitResolved = true; return Task.FromResult(LauncherFixture.Kit); } };

		var exitCode = await fixture.RunAsync(Defaults with { AgentArguments = ["-c", "--model", "opus"] });

		exitCode.Should().Be(0);
		fixture.Runner.CommandLines.Should().NotContain(c => c.StartsWith("sbx create") || c.StartsWith("sbx secret"));
		fixture.Runner.CommandLines.Last().Should().Be("sbx run --name app -- -c --model opus");
		kitResolved.Should().BeFalse("the kit is only needed to create a sandbox");
	}

	[Fact]
	public async Task Returns_the_exit_code_of_the_attached_session()
	{
		var fixture = new LauncherFixture { Exists = true };
		fixture.Runner.On("sbx run --name app", 130);

		(await fixture.RunAsync(Defaults)).Should().Be(130);
	}

	[Fact]
	public async Task No_attach_reports_ready_instead_of_attaching()
	{
		var fixture = new LauncherFixture();

		var exitCode = await fixture.RunAsync(Defaults with { NoAttach = true });

		exitCode.Should().Be(0);
		fixture.Runner.CommandLines.Should().NotContain(c => c.StartsWith("sbx run"));
		fixture.Output.ToString().Should().EndWith("agent-sandbox: app ready (not attached)\n");
	}

	[Fact]
	public async Task Force_pull_creates_from_a_freshly_pulled_image_and_the_image_and_kit_come_from_the_settings()
	{
		var fixture = new LauncherFixture();
		fixture.Settings = fixture.Settings with { Image = "ghcr.io/markeli/claude-sandbox:1.0.1", ResolveKit = (_, _) => Task.FromResult("/tmp/my-kit") };
		fixture.Runner.On("sbx create --clone --pull always --name app --template ghcr.io/markeli/claude-sandbox:1.0.1 claude --kit /tmp/my-kit /work/app", _ =>
		{
			fixture.Exists = true;
			return new ProcessResult(0);
		});

		(await fixture.RunAsync(Defaults with { ForcePull = true })).Should().Be(0);

		fixture.Runner.CommandLines.Should().Contain("sbx create --clone --pull always --name app --template ghcr.io/markeli/claude-sandbox:1.0.1 claude --kit /tmp/my-kit /work/app");
	}

	[Theory]
	[InlineData("/work/My.Repo_x", "my-repo-x")]
	[InlineData("/work/app/", "app")]
	[InlineData("/work/markeli.github.io", "markeli-github-io")]
	public void Derives_the_name_from_the_repository_directory(string repo, string name) =>
		Launcher.DeriveName(repo).Should().Be(name);

	[Fact]
	public async Task Uses_the_given_name_everywhere()
	{
		var fixture = new LauncherFixture("blog-2");

		(await fixture.RunAsync(Defaults with { Name = "blog-2" })).Should().Be(0);

		fixture.Runner.CommandLines.Should().Contain("sbx create --clone --pull missing --name blog-2 --template ghcr.io/markeli/claude-sandbox:latest claude --kit /kits/markeli-agent-claude /work/app");
		fixture.Runner.CommandLines.Last().Should().Be("sbx run --name blog-2");
	}

	[Theory]
	[InlineData("Blog")]
	[InlineData("-blog")]
	[InlineData("blog_1")]
	public async Task Rejects_an_invalid_name_before_touching_sbx(string name)
	{
		var fixture = new LauncherFixture(name);

		var act = () => fixture.RunAsync(Defaults with { Name = name });

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().Be(
			$"invalid sandbox name '{name}': use lowercase letters, digits and hyphens, starting with a letter or digit");
		fixture.Runner.CommandLines.Should().Equal(
			"git -c core.fsmonitor=false -c core.hooksPath=/dev/null -C /work/app rev-parse --show-toplevel",
			"sh -c cd -- \"$1\" && pwd -P sh /work/app",
			"git -c core.fsmonitor=false -c core.hooksPath=/dev/null -C /work/app config --get core.worktree");
		fixture.SshAgent.Loads.Should().BeEmpty();
	}

	[Fact]
	public async Task Exits_with_gits_exit_code_and_message_when_the_path_cannot_be_read()
	{
		var fixture = new LauncherFixture();
		fixture.Runner.On(
			"git -c core.fsmonitor=false -c core.hooksPath=/dev/null -C /elsewhere rev-parse --show-toplevel",
			new ProcessResult(128, StdErr: "fatal: cannot change to '/elsewhere': No such file or directory\n"));

		var act = () => fixture.RunAsync(Defaults with { Path = "/elsewhere" });

		var error = (await act.Should().ThrowAsync<LauncherException>()).Which;
		error.ExitCode.Should().Be(128);
		error.HasMessage.Should().BeFalse("git's message is shown instead");
		fixture.Error.ToString().Should().Be("fatal: cannot change to '/elsewhere': No such file or directory\n");
		fixture.Runner.CommandLines.Should().Equal("git -c core.fsmonitor=false -c core.hooksPath=/dev/null -C /elsewhere rev-parse --show-toplevel");
	}

	[Theory]
	[InlineData("/work/app/src", "/work/app")]
	[InlineData("/work/app/src/a", "/work")]
	public async Task Clones_the_repository_that_contains_the_path(string path, string top)
	{
		var fixture = new LauncherFixture();
		fixture.Runner.On($"git -c core.fsmonitor=false -c core.hooksPath=/dev/null -C {path} rev-parse --show-toplevel", 0, $"{top}\n");
		fixture.Runner.On($"sbx create --clone --pull missing --name app --template ghcr.io/markeli/claude-sandbox:latest claude --kit /kits/markeli-agent-claude {top}", _ =>
		{
			fixture.Exists = true;
			return new ProcessResult(0);
		});

		(await fixture.RunAsync(Defaults with { Path = path, Name = "app" })).Should().Be(0);

		fixture.Runner.CommandLines.Should().Contain(c => c.StartsWith("sbx create --clone") && c.EndsWith($" {top}"));
	}

	[Theory]
	[InlineData("/elsewhere/secret")]
	[InlineData("/work/ap")]
	public async Task Refuses_a_repository_that_does_not_contain_the_path(string top)
	{
		var fixture = new LauncherFixture();
		fixture.Runner.On("git -c core.fsmonitor=false -c core.hooksPath=/dev/null -C /work/app rev-parse --show-toplevel", 0, $"{top}\n");

		var act = () => fixture.RunAsync(Defaults);

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().Be(
			$"won't clone {top} for /work/app: its git configuration sets core.worktree or the top level doesn't contain the path (check .git/config there), or use --direct");
		fixture.Runner.CommandLines.Should().NotContain(c => c.StartsWith("sbx"));
	}

	[Theory]
	[InlineData(0)]
	[InlineData(128)]
	public async Task Refuses_a_repository_whose_core_worktree_is_set_or_unreadable(int exitCode)
	{
		var fixture = new LauncherFixture();
		fixture.Runner.On("git -c core.fsmonitor=false -c core.hooksPath=/dev/null -C /work/app rev-parse --show-toplevel", 0, "/work\n");
		fixture.Runner.On("git -c core.fsmonitor=false -c core.hooksPath=/dev/null -C /work/app config --get core.worktree", exitCode, "/work\n");

		var act = () => fixture.RunAsync(Defaults);

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().StartWith("won't clone /work for /work/app");
		fixture.Runner.CommandLines.Should().NotContain(c => c.StartsWith("sbx"));
	}

	[Fact]
	public async Task Asks_git_in_the_C_locale_so_that_its_message_can_be_recognised()
	{
		var fixture = new LauncherFixture();

		(await fixture.RunAsync(Defaults)).Should().Be(0);

		fixture.Runner.Calls.First().Spec.Environment.Should().Contain("LC_ALL", "C");
	}

	[Fact]
	public async Task Mounts_a_directory_outside_any_repository_directly_and_says_so()
	{
		var fixture = new LauncherFixture("work");
		fixture.Runner
			.On(
				"git -c core.fsmonitor=false -c core.hooksPath=/dev/null -C /work rev-parse --show-toplevel",
				new ProcessResult(128, StdErr: "fatal: not a git repository (or any of the parent directories): .git\n"))
			.On("sbx create --pull missing --name work --template ghcr.io/markeli/claude-sandbox:latest claude --kit /kits/markeli-agent-claude /work", _ =>
			{
				fixture.Exists = true;
				return new ProcessResult(0);
			});

		(await fixture.RunAsync(Defaults with { Path = "/work" })).Should().Be(0);

		fixture.Error.ToString().Should().Be("agent-sandbox: /work is not in a git repository, mounting it directly (--direct)\n");
		fixture.Runner.CommandLines.Should().Contain(
			"sbx create --pull missing --name work --template ghcr.io/markeli/claude-sandbox:latest claude --kit /kits/markeli-agent-claude /work");
		fixture.Runner.CommandLines.Last().Should().Be("sbx run --name work");
	}

	[Fact]
	public async Task Direct_repo_mounts_a_repository_without_asking_git_or_cloning()
	{
		var fixture = new LauncherFixture();
		fixture.Runner.On("sbx create --pull missing --name app --template ghcr.io/markeli/claude-sandbox:latest claude --kit /kits/markeli-agent-claude /work/app", _ =>
		{
			fixture.Exists = true;
			return new ProcessResult(0);
		});

		(await fixture.RunAsync(Defaults with { DirectRepo = true })).Should().Be(0);

		fixture.Runner.CommandLines.Should().NotContain(c => c.StartsWith("git") || c.Contains("--clone"));
		fixture.Runner.CommandLines.First().Should().Be("sh -c cd -- \"$1\" && pwd -P sh /work/app");
		fixture.Error.ToString().Should().BeEmpty();
	}

	[Fact]
	public async Task Direct_refuses_a_directory_inside_a_git_repository()
	{
		var fixture = new LauncherFixture();

		var act = () => fixture.RunAsync(Defaults with { Direct = true });

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().Be(
			"/work/app is in the git repository /work/app: mounted directly, the sandbox can write its .git, which git on the "
			+ "Mac then runs (hooks, core.fsmonitor); use clone mode, or --direct-repo to mount it anyway");
		fixture.Runner.CommandLines.Should().NotContain(c => c.StartsWith("sbx"));
	}

	[Fact]
	public async Task Direct_mounts_a_directory_outside_any_repository_without_a_notice()
	{
		var fixture = new LauncherFixture("work");
		fixture.Runner.On("sbx create --pull missing --name work --template ghcr.io/markeli/claude-sandbox:latest claude --kit /kits/markeli-agent-claude /work", _ =>
		{
			fixture.Exists = true;
			return new ProcessResult(0);
		});

		(await fixture.RunAsync(Defaults with { Path = "/work", Direct = true })).Should().Be(0);

		fixture.Error.ToString().Should().BeEmpty();
		fixture.Runner.CommandLines.Last().Should().Be("sbx run --name work");
	}

	[Fact]
	public async Task Direct_resolves_symlinks_so_that_both_spellings_name_one_sandbox()
	{
		var fixture = new LauncherFixture("x") { Exists = true, Inspect = LauncherFixture.DirectInspect("/private/tmp/x") };
		fixture.Runner.On("sh -c cd -- \"$1\" && pwd -P sh /tmp/x", 0, "/private/tmp/x\n");

		(await fixture.RunAsync(Defaults with { Path = "/tmp/x", Direct = true })).Should().Be(0);

		fixture.Runner.CommandLines.Last().Should().Be("sbx run --name x");
	}

	[Fact]
	public async Task Direct_repo_stops_with_the_shells_message_when_the_directory_is_missing()
	{
		var fixture = new LauncherFixture();
		fixture.Runner.On(
			"sh -c cd -- \"$1\" && pwd -P sh /nowhere",
			new ProcessResult(2, StdErr: "sh: 1: cd: can't cd to /nowhere\n"));

		var act = () => fixture.RunAsync(Defaults with { Path = "/nowhere", DirectRepo = true });

		(await act.Should().ThrowAsync<LauncherException>()).Which.ExitCode.Should().Be(2);
		fixture.Error.ToString().Should().Be("sh: 1: cd: can't cd to /nowhere\n");
		fixture.Runner.CommandLines.Should().NotContain(c => c.StartsWith("sbx"));
	}

	[Fact]
	public async Task Attaches_to_an_existing_direct_sandbox_of_the_same_directory()
	{
		var fixture = new LauncherFixture { Exists = true, Inspect = LauncherFixture.DirectInspect("/work/app") };

		(await fixture.RunAsync(Defaults with { DirectRepo = true })).Should().Be(0);

		fixture.Runner.CommandLines.Should().ContainInOrder("sbx inspect app --json", "sbx run --name app");
	}

	[Theory]
	[InlineData(true, "/work/app", false, "sandbox app is a clone of /work/app, not as asked (app mounts /work/app directly)")]
	[InlineData(false, "/work/app", true, "sandbox app mounts /work/app directly, not as asked (app is a clone of /work/app)")]
	[InlineData(true, "/work/other", true, "sandbox app is a clone of /work/other, not as asked (app is a clone of /work/app)")]
	public async Task Refuses_to_attach_to_a_sandbox_made_from_something_else(
		bool existingClone, string existingPath, bool askClone, string message)
	{
		var fixture = new LauncherFixture
		{
			Exists = true,
			Inspect = existingClone ? LauncherFixture.CloneInspect(existingPath) : LauncherFixture.DirectInspect(existingPath),
		};

		var act = () => fixture.RunAsync(Defaults with { DirectRepo = !askClone });

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().Be(
			$"{message}: use --recreate to replace it, or --name to keep both");
		fixture.Runner.CommandLines.Should().NotContain(c => c.StartsWith("sbx run") || c.StartsWith("sbx rm"));
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task Stops_when_sbx_inspect_does_not_tell_how_the_sandbox_was_made(bool recreate)
	{
		var fixture = new LauncherFixture { Exists = true, Inspect = """{"name": "app"}""" };

		var act = () => fixture.RunAsync(Defaults with { Recreate = recreate });

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().Be(
			"cannot tell whether sandbox app is a clone or a directory (sbx inspect app --json, exit 0); nothing was changed");
		fixture.Runner.CommandLines.Should().NotContain(c => c.StartsWith("sbx run") || c.StartsWith("sbx rm") || c.StartsWith("git -C /work/app fetch"));
	}

	[Fact]
	public async Task Stops_when_sbx_inspect_fails()
	{
		var fixture = new LauncherFixture { Exists = true };
		fixture.Runner.On("sbx inspect app --json", 1);

		var act = () => fixture.RunAsync(Defaults);

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().Contain("exit 1");
		fixture.Runner.CommandLines.Should().NotContain(c => c.StartsWith("sbx run"));
	}

	[Fact]
	public async Task Stops_when_sbx_forwards_another_agent_socket()
	{
		var fixture = new LauncherFixture();
		fixture.Runner.On("sbx settings get ssh.agentSocketPath", 0, "/other.sock\n");

		var act = () => fixture.RunAsync(Defaults);

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().Be(
			$"sbx forwards '/other.sock', expected '{LauncherFixture.Socket}': "
			+ $"run sbx settings set ssh.agentSocketPath {LauncherFixture.Socket} && sbx daemon restart");
	}

	[Fact]
	public async Task Reports_why_sbx_cannot_read_the_socket_setting()
	{
		var fixture = new LauncherFixture();
		fixture.Runner.On(
			"sbx settings get ssh.agentSocketPath",
			new ProcessResult(1, LauncherFixture.Socket, "daemon is not running\n"));

		var act = () => fixture.RunAsync(Defaults);

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().Be(
			$"cannot read sbx setting ssh.agentSocketPath (exit 1): {LauncherFixture.Socket}daemon is not running");
		fixture.Runner.CommandLines.Should().NotContain(c => c.StartsWith("sbx create"));
	}

	[Fact]
	public async Task Stops_when_the_bot_agent_cannot_be_loaded()
	{
		var fixture = new LauncherFixture();
		fixture.SshAgent.Failure = new LauncherException("cannot load key");

		var act = () => fixture.RunAsync(Defaults);

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().Be("cannot load key");
		fixture.Runner.CommandLines.Should().NotContain(c => c.StartsWith("sbx"));
	}

	[Fact]
	public async Task Stops_when_a_keychain_item_is_missing()
	{
		var fixture = new LauncherFixture();
		fixture.Secrets.Items.Remove("agent/personal-gitlab");

		var act = () => fixture.RunAsync(Defaults);

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().Be(
			"gitlab secret agent/personal-gitlab isn't set up: run agent-sandbox in a terminal, which asks for it");
		fixture.Runner.CommandLines.Should().NotContain(c => c.StartsWith("sbx create") || c.StartsWith("sbx secret"));
	}

	[Fact]
	public async Task Asks_for_a_missing_secret_in_a_terminal_while_creating_the_sandbox()
	{
		var fixture = new LauncherFixture { Prompt = new FakePrompt(true, "glpat-bot") };
		fixture.Secrets.Items.Remove("agent/personal-gitlab");

		(await fixture.RunAsync(Defaults)).Should().Be(0);

		fixture.Secrets.Values["agent/personal-gitlab"].Should().Be("glpat-bot");
		fixture.Output.ToString().Should().Contain("the bot's GitLab token").And.NotContain("glpat-bot");
		fixture.Runner.CommandLines.Should().Contain("sbx secret set gitlab --sandbox app --command lookup agent/personal-gitlab");
	}

	[Fact]
	public async Task Keeps_the_output_of_sbx_secret_set_out_of_the_log_unless_it_fails()
	{
		var fixture = new LauncherFixture();
		fixture.Runner.On(
			"sbx secret set gitlab --sandbox app --command lookup agent/personal-gitlab",
			new ProcessResult(1, StdErr: "boom\n"));

		var act = () => fixture.RunAsync(Defaults);

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().Be("cannot set secret gitlab for app: boom");
		fixture.Runner.Calls
			.Where(c => c.Spec.FileName == "sbx" && c.Spec.Arguments[0] == "secret")
			.Should().OnlyContain(c => c.Spec.StdOut == OutputMode.Capture && c.Spec.StdErr == OutputMode.Capture);
	}

	[Fact]
	public async Task Exits_with_the_exit_code_of_a_failed_create()
	{
		var fixture = new LauncherFixture();
		fixture.Runner.On("sbx create --clone --pull missing --name app --template ghcr.io/markeli/claude-sandbox:latest claude --kit /kits/markeli-agent-claude /work/app", 2);

		var act = () => fixture.RunAsync(Defaults);

		(await act.Should().ThrowAsync<LauncherException>()).Which.ExitCode.Should().Be(2);
		fixture.Runner.CommandLines.Should().NotContain(c => c.StartsWith("sbx run"));
	}

	[Fact]
	public async Task Shows_unknown_when_the_image_cannot_be_read()
	{
		var fixture = new LauncherFixture { Exists = true };
		fixture.Runner
			.On("sbx exec app sh -c cat /etc/claude-code/image-release 2>/dev/null || echo VERSION=unversioned", 1);

		(await fixture.RunAsync(Defaults)).Should().Be(0);

		fixture.Output.ToString().Should().Be("agent-sandbox: app runs image version unknown\n");
	}

	[Fact]
	public async Task Recreate_removes_a_sandbox_without_unpushed_commits_and_creates_it_again()
	{
		var fixture = new LauncherFixture { Exists = true };

		(await fixture.RunAsync(Defaults with { Recreate = true })).Should().Be(0);

		fixture.Runner.CommandLines.Should().ContainInOrder(
			"sbx ls",
			"sbx exec app true",
			"git -C /work/app fetch sandbox-app --quiet",
			"git -C /work/app rev-list --max-count=1 --remotes=sandbox-app --not --remotes=origin",
			"sbx stop app",
			"sbx rm app",
			"sbx ls",
			"sbx create --clone --pull missing --name app --template ghcr.io/markeli/claude-sandbox:latest claude --kit /kits/markeli-agent-claude /work/app");
		fixture.Runner.Calls.Should().Contain(c => c.Spec.CommandLine == "sbx rm app" && c.Interactive);
	}

	[Fact]
	public async Task Recreate_checks_the_keychain_and_the_kit_before_removing_the_sandbox()
	{
		var fixture = new LauncherFixture { Exists = true };
		fixture.Secrets.Items.Remove("agent/personal-gitlab");

		var act = () => fixture.RunAsync(Defaults with { Recreate = true });

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().StartWith("gitlab secret agent/personal-gitlab isn't set up");
		fixture.Runner.CommandLines.Should().NotContain(c => c.StartsWith("sbx rm") || c.StartsWith("sbx exec app true"));
	}

	[Fact]
	public async Task Recreate_keeps_a_sandbox_that_cannot_be_stopped()
	{
		var fixture = new LauncherFixture { Exists = true };
		fixture.Runner.On("sbx stop app", 1);

		var act = () => fixture.RunAsync(Defaults with { Recreate = true });

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().Be("cannot stop app before removing it; nothing was removed");
		fixture.Runner.CommandLines.Should().NotContain(c => c.StartsWith("sbx rm"));
	}

	[Fact]
	public async Task Recreate_with_yes_forces_the_removal()
	{
		var fixture = new LauncherFixture { Exists = true };

		(await fixture.RunAsync(Defaults with { Recreate = true, Yes = true })).Should().Be(0);

		fixture.Runner.CommandLines.Should().Contain("sbx rm --force app").And.NotContain("sbx rm app");
	}

	[Fact]
	public async Task Recreate_of_a_missing_sandbox_just_creates_it()
	{
		var fixture = new LauncherFixture();

		(await fixture.RunAsync(Defaults with { Recreate = true })).Should().Be(0);

		fixture.Runner.CommandLines.Should().NotContain(c => c.StartsWith("sbx exec app true") || c.StartsWith("sbx rm"));
		fixture.Runner.CommandLines.Should().Contain(c => c.StartsWith("sbx create"));
	}

	[Fact]
	public async Task Recreate_refuses_while_the_sandbox_has_unpushed_commits()
	{
		var fixture = new LauncherFixture { Exists = true };
		fixture.Runner.On("git -C /work/app rev-list --max-count=1 --remotes=sandbox-app --not --remotes=origin", 0, "abc123\n");

		var act = () => fixture.RunAsync(Defaults with { Recreate = true });

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().Be(
			"sandbox-app has commits not pushed to origin (e.g. abc123); push them first, then retry --recreate");
		fixture.Runner.CommandLines.Should().NotContain(c => c.StartsWith("sbx rm"));
	}

	[Theory]
	[InlineData("sbx exec app true", "cannot start sandbox-app")]
	[InlineData("git -C /work/app fetch sandbox-app --quiet", "cannot fetch sandbox-app; is the sandbox still running? (sbx ls)")]
	[InlineData("git -C /work/app rev-list --max-count=1 --remotes=sandbox-app --not --remotes=origin", "cannot compare sandbox-app against origin")]
	public async Task Recreate_stops_when_the_unpushed_check_cannot_run(string failing, string message)
	{
		var fixture = new LauncherFixture { Exists = true };
		fixture.Runner.On(failing, 1);

		var act = () => fixture.RunAsync(Defaults with { Recreate = true });

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().Be(message);
		fixture.Runner.CommandLines.Should().NotContain(c => c.StartsWith("sbx rm"));
	}

	[Fact]
	public async Task Recreate_stops_when_sbx_rm_is_declined_or_fails()
	{
		var fixture = new LauncherFixture { Exists = true };
		fixture.Runner.On("sbx rm app", 1);

		var act = () => fixture.RunAsync(Defaults with { Recreate = true });

		(await act.Should().ThrowAsync<LauncherException>()).Which.ExitCode.Should().Be(1);
		fixture.Runner.CommandLines.Should().NotContain(c => c.StartsWith("sbx create"));
	}

	[Fact]
	public async Task Recreate_checks_the_repository_the_sandbox_was_cloned_from()
	{
		var fixture = new LauncherFixture("work") { Exists = true, Inspect = LauncherFixture.CloneInspect("/repos/app") };
		fixture.Runner
			.On("git -C /repos/app fetch sandbox-work --quiet", 0)
			.On("git -C /repos/app rev-list --max-count=1 --remotes=sandbox-work --not --remotes=origin", 0, "abc123\n");

		var act = () => fixture.RunAsync(Defaults with { Name = "work", DirectRepo = true, Recreate = true });

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().Be(
			"sandbox-work has commits not pushed to origin (e.g. abc123); push them first, then retry --recreate");
		fixture.Runner.CommandLines.Should().NotContain(c => c.StartsWith("sbx rm") || c.StartsWith("git -C /work/app fetch"));
	}

	[Fact]
	public async Task Recreate_removes_a_direct_sandbox_without_the_unpushed_check_and_switches_it_to_a_clone()
	{
		var fixture = new LauncherFixture { Exists = true, Inspect = LauncherFixture.DirectInspect("/work/app") };
		fixture.Runner.On("git -c core.fsmonitor=false -c core.hooksPath=/dev/null -C /work/app remote get-url sandbox-app", 2);

		(await fixture.RunAsync(Defaults with { Recreate = true })).Should().Be(0);

		fixture.Runner.CommandLines.Should().ContainInOrder(
			"sbx inspect app --json",
			"sbx exec app true",
			"git -c core.fsmonitor=false -c core.hooksPath=/dev/null -C /work/app remote get-url sandbox-app",
			"sbx rm app",
			"sbx create --clone --pull missing --name app --template ghcr.io/markeli/claude-sandbox:latest claude --kit /kits/markeli-agent-claude /work/app");
		fixture.Runner.CommandLines.Should().NotContain(c => c.Contains("fetch"));
	}

	[Fact]
	public async Task Recreate_switches_a_clone_to_a_direct_sandbox()
	{
		var fixture = new LauncherFixture { Exists = true };
		fixture.Runner.On("sbx create --pull missing --name app --template ghcr.io/markeli/claude-sandbox:latest claude --kit /kits/markeli-agent-claude /work/app", _ =>
		{
			fixture.Exists = true;
			return new ProcessResult(0);
		});

		(await fixture.RunAsync(Defaults with { Recreate = true, DirectRepo = true })).Should().Be(0);

		fixture.Runner.CommandLines.Should().ContainInOrder(
			"git -C /work/app fetch sandbox-app --quiet",
			"sbx rm app",
			"sbx create --pull missing --name app --template ghcr.io/markeli/claude-sandbox:latest claude --kit /kits/markeli-agent-claude /work/app");
	}

	[Fact]
	public async Task Recreate_keeps_a_direct_sandbox_that_cannot_be_started_for_the_check()
	{
		var fixture = new LauncherFixture { Exists = true, Inspect = LauncherFixture.DirectInspect("/work/app") };
		fixture.Runner.On("sbx exec app true", 1);

		var act = () => fixture.RunAsync(Defaults with { Recreate = true, DirectRepo = true });

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().Be(
			"cannot start app to check that it isn't a clone; nothing was removed");
		fixture.Runner.CommandLines.Should().NotContain(c => c.StartsWith("sbx rm"));
	}

	[Fact]
	public async Task Recreate_keeps_a_direct_sandbox_whose_directory_has_the_clone_remote()
	{
		var fixture = new LauncherFixture { Exists = true, Inspect = LauncherFixture.DirectInspect("/work/app") };
		fixture.Runner.On("git -c core.fsmonitor=false -c core.hooksPath=/dev/null -C /work/app remote get-url sandbox-app", 0, "git://127.0.0.1:1234/\n");

		var act = () => fixture.RunAsync(Defaults with { Recreate = true });

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().Be(
			"sbx inspect says app mounts /work/app directly, but /work/app has the clone remote sandbox-app; nothing was removed");
		fixture.Runner.CommandLines.Should().NotContain(c => c.StartsWith("sbx rm"));
	}

	[Fact]
	public async Task Creates_a_sandbox_from_a_kit_without_a_workspace_with_its_name_secrets_and_managed_settings()
	{
		var fixture = new LauncherFixture("rev");
		fixture.Kits["rev-kit"] = new ResolvedKit(
			"rev-kit",
			new KitProfile(
				[new KitSecret("gitlab", KitSecretType.Keychain, "agent/rev", "token", Refresh: "50m")],
				"rev",
				ManagedSettings: "managed-settings.json"),
			"""{"permissions": {"deny": ["Bash(git push*)"]}}""");
		fixture.Secrets.Items.Add("agent/rev");
		var encoded = Convert.ToBase64String("""{"permissions": {"deny": ["Bash(git push*)"]}}"""u8);
		fixture.Runner
			.On("sbx secret set gitlab --sandbox rev --command lookup agent/rev --refresh 50m", 0)
			.On("sbx create --pull missing --name rev --template ghcr.io/markeli/claude-sandbox:latest claude --kit /kits/rev-kit", _ =>
			{
				fixture.Exists = true;
				return new ProcessResult(0);
			})
			.On(
				"sbx exec rev sh -c printf %s \"$1\" | base64 -d | sudo install -D -m 0644 /dev/stdin \"$2\" sh "
				+ $"{encoded} /etc/claude-code/managed-settings.d/50-rev-kit.json",
				0);

		(await fixture.RunAsync(new LauncherOptions { Kit = "rev-kit", NoWorkspace = true, NoAttach = true })).Should().Be(0);

		fixture.Runner.CommandLines.Should().ContainInOrder(
			"sbx secret set gitlab --sandbox rev --command lookup agent/rev --refresh 50m",
			"sbx create --pull missing --name rev --template ghcr.io/markeli/claude-sandbox:latest claude --kit /kits/rev-kit",
			$"sbx exec rev sh -c printf %s \"$1\" | base64 -d | sudo install -D -m 0644 /dev/stdin \"$2\" sh {encoded} "
			+ "/etc/claude-code/managed-settings.d/50-rev-kit.json");
		fixture.Runner.CommandLines.Should().NotContain(c => c.StartsWith("git") || c.StartsWith("sh ") || c.Contains("personal-"));
	}

	[Fact]
	public async Task Installs_the_kits_managed_settings_again_when_attaching_to_an_existing_sandbox()
	{
		var fixture = new LauncherFixture("rev") { Exists = true, Inspect = LauncherFixture.NoWorkspaceInspect("rev-kit") };
		fixture.Kits["rev-kit"] = new ResolvedKit("rev-kit", new KitProfile([], "rev"), "{}");
		var install = $"sbx exec rev sh -c printf %s \"$1\" | base64 -d | sudo install -D -m 0644 /dev/stdin \"$2\" sh e30= "
			+ "/etc/claude-code/managed-settings.d/50-rev-kit.json";
		fixture.Runner.On(install, 0);

		(await fixture.RunAsync(new LauncherOptions { Kit = "rev-kit", NoWorkspace = true })).Should().Be(0);

		fixture.Runner.CommandLines.Should().ContainInOrder(install, "sbx run --name rev");
		fixture.Runner.CommandLines.Should().NotContain(c => c.StartsWith("sbx create"));
	}

	[Fact]
	public async Task Does_not_attach_when_the_managed_settings_cannot_be_installed()
	{
		var fixture = new LauncherFixture("rev") { Exists = true, Inspect = LauncherFixture.NoWorkspaceInspect("rev-kit") };
		fixture.Kits["rev-kit"] = new ResolvedKit("rev-kit", new KitProfile([], "rev"), "{}");
		fixture.Runner.OnProgram("sbx", spec => spec.Arguments is ["exec", "rev", "sh", "-c", var script, ..] && script.Contains("install")
			? new ProcessResult(1, StdErr: "sudo: a password is required\u001b]0;x\u0007")
			: null);

		var act = () => fixture.RunAsync(new LauncherOptions { Kit = "rev-kit", NoWorkspace = true });

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().Be(
			"cannot install the managed settings of kit rev-kit in rev (/etc/claude-code/managed-settings.d/50-rev-kit.json): "
			+ "sudo: a password is required?]0;x?");
		fixture.Runner.CommandLines.Should().NotContain(c => c.StartsWith("sbx run"));
	}

	[Fact]
	public async Task Mounts_the_kits_workspace_directly_when_no_path_is_given()
	{
		var workspace = Directory.CreateTempSubdirectory("agent-sandbox-kit-workspace-").FullName;
		try
		{
			var fixture = new LauncherFixture("rev");
			fixture.Kits["rev-kit"] = new ResolvedKit("rev-kit", new KitProfile([], "rev", workspace), null);
			fixture.Runner.On(
				$"sbx create --pull missing --name rev --template ghcr.io/markeli/claude-sandbox:latest claude --kit /kits/rev-kit {workspace}",
				_ =>
				{
					fixture.Exists = true;
					return new ProcessResult(0);
				});

			(await fixture.RunAsync(new LauncherOptions { Kit = "rev-kit", NoAttach = true })).Should().Be(0);

			fixture.Runner.CommandLines.Should().Contain(c => c.EndsWith($"--kit /kits/rev-kit {workspace}"));
			fixture.Error.ToString().Should().BeEmpty("the kit's workspace is asked for, not detected");
		}
		finally
		{
			Directory.Delete(workspace);
		}
	}

	[Fact]
	public async Task Recreate_pauses_the_schedule_and_resumes_it_in_the_new_sandboxs_directory_with_the_same_job()
	{
		var home = Directory.CreateTempSubdirectory("agent-sandbox-launcher-schedule-").FullName;
		try
		{
			var fixture = new LauncherFixture { Exists = true, Inspect = LauncherFixture.DirectInspect("/work/app") };
			var schedule = LauncherFixture.ScheduleSettings(home);
			fixture.Settings = fixture.Settings with { Schedule = schedule };
			Directory.CreateDirectory(Path.GetDirectoryName(schedule.JobFile("app"))!);
			await File.WriteAllTextAsync(schedule.JobFile("app"), """{"Every":600,"Command":"make check"}""", TestContext.Current.CancellationToken);
			var loaded = true;
			fixture.Runner
				.On("launchctl print gui/501/com.github.markeli.agent-sandbox.schedule.app", _ => new ProcessResult(loaded ? 0 : 113))
				.On("launchctl bootout gui/501/com.github.markeli.agent-sandbox.schedule.app", _ =>
				{
					loaded = false;
					return new ProcessResult(0);
				})
				.On($"launchctl bootstrap gui/501 {schedule.PlistFile("app")}", _ =>
				{
					loaded = true;
					return new ProcessResult(0);
				})
				.On("sbx create --pull missing --name app --template ghcr.io/markeli/claude-sandbox:latest claude --kit /kits/markeli-agent-claude", _ =>
				{
					fixture.Exists = true;
					fixture.Inspect = LauncherFixture.NoWorkspaceInspect(EmbeddedKits.Default);
					return new ProcessResult(0);
				});

			(await fixture.RunAsync(new LauncherOptions { Name = "app", NoWorkspace = true, Recreate = true, NoAttach = true })).Should().Be(0);

			fixture.Runner.CommandLines.Should().ContainInOrder(
				"launchctl bootout gui/501/com.github.markeli.agent-sandbox.schedule.app",
				"sbx rm app",
				"sbx create --pull missing --name app --template ghcr.io/markeli/claude-sandbox:latest claude --kit /kits/markeli-agent-claude",
				$"launchctl bootstrap gui/501 {schedule.PlistFile("app")}");
			var plist = await File.ReadAllTextAsync(schedule.PlistFile("app"), TestContext.Current.CancellationToken);
			plist.Should().Contain("<string>/home/agent/workspace</string>").And.NotContain("/work/app")
				.And.Contain("<string>make check</string>").And.Contain("<integer>600</integer>");
		}
		finally
		{
			Directory.Delete(home, recursive: true);
		}
	}

	[Fact]
	public async Task Refuses_to_attach_to_a_sandbox_created_from_another_kit()
	{
		var fixture = new LauncherFixture("markeli-reviewer") { Exists = true, Inspect = LauncherFixture.NoWorkspaceInspect(EmbeddedKits.Default) };
		fixture.Kits["markeli-reviewer-claude"] = new ResolvedKit("markeli-reviewer-claude", new KitProfile([], "markeli-reviewer"), null);

		var act = () => fixture.RunAsync(new LauncherOptions { Kit = "markeli-reviewer-claude", NoWorkspace = true });

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().Be(
			"sandbox markeli-reviewer was created from kit markeli-agent-claude, not markeli-reviewer-claude: "
			+ "use --recreate to replace it, or --name to keep both");
		fixture.Runner.CommandLines.Should().NotContain(c => c.StartsWith("sbx run") || c.StartsWith("sbx exec"));
	}

	[Fact]
	public async Task Takes_a_sandbox_of_the_bots_kit_under_its_old_name_for_the_bots_kit()
	{
		var fixture = new LauncherFixture { Exists = true, Inspect = LauncherFixture.CloneInspect(LauncherFixture.Repo, "markeli-claude") };

		(await fixture.RunAsync(Defaults)).Should().Be(0);

		fixture.Runner.CommandLines.Last().Should().Be("sbx run --name app");
	}

	[Fact]
	public async Task Recreate_leaves_an_unscheduled_sandbox_unscheduled()
	{
		var fixture = new LauncherFixture { Exists = true };

		(await fixture.RunAsync(Defaults with { Recreate = true, NoAttach = true })).Should().Be(0);

		fixture.Runner.CommandLines.Should().NotContain(c => c.StartsWith("launchctl bootout") || c.StartsWith("launchctl bootstrap"));
	}

	[Fact]
	public async Task A_sandbox_without_a_workspace_needs_a_name()
	{
		var act = () => new LauncherFixture().RunAsync(new LauncherOptions { NoWorkspace = true });

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().Be("a sandbox without a workspace needs a --name");
	}

	[Fact]
	public async Task Refuses_to_attach_a_workspace_to_a_sandbox_without_one()
	{
		var fixture = new LauncherFixture { Exists = true, Inspect = """{"workspace": "", "host_mounts": []}""" };

		var act = () => fixture.RunAsync(Defaults with { DirectRepo = true });

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().StartWith(
			"sandbox app has no workspace, not as asked (app mounts /work/app directly)");
	}

	[Fact]
	public async Task Binds_no_secret_when_the_kit_cannot_be_written()
	{
		var fixture = new LauncherFixture();
		fixture.Settings = fixture.Settings with { ResolveKit = (_, _) => throw new UnauthorizedAccessException("read-only") };

		var act = () => fixture.RunAsync(Defaults);

		await act.Should().ThrowAsync<UnauthorizedAccessException>();
		fixture.Runner.CommandLines.Should().NotContain(c => c.StartsWith("sbx secret") || c.StartsWith("sbx create"));
	}
}
