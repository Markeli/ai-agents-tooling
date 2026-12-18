using AgentSandbox.Processes;

namespace AgentSandbox.Tests;

public sealed class ReviewerTests : IDisposable
{
	private const string Tool = "/tools/agent-sandbox";
	private const string ReviewerKit = "/kits/markeli-reviewer-claude";
	private const string Label = "com.github.markeli.agent-sandbox.reviewer";
	private const string Prepare =
		"sudo install -D -m 0644 /etc/claude-code/roles/reviewer.json /etc/claude-code/managed-settings.d/50-reviewer.json "
		+ "&& mkdir -p -- \"$1\"";
	private const string Pass =
		"cd -- \"$1\" && exec python3 /etc/claude-code/.claude/skills/continious-code-review/scripts/watch.py run --once --publish";

	private readonly string _root = Directory.CreateTempSubdirectory("agent-sandbox-reviewer-tests-").FullName;
	private readonly LauncherFixture _host = new(Reviewer.Name);
	private readonly Dictionary<string, string> _environment = new()
	{
		[Reviewer.AppIdVariable] = "123",
		[Reviewer.InstallationIdVariable] = "456",
	};

	public ReviewerTests()
	{
		_host.Secrets.Items.UnionWith([Reviewer.GitHubKeyItem, Reviewer.GitLabItem]);
		_host.Runner
			.On(
				$"sbx secret set github --sandbox markeli-reviewer --command '{Tool}' github-app-token --app-id 123 "
				+ "--installation-id 456 --key-item agent/reviewer-github-app --refresh 50m",
				0)
			.On("sbx secret set gitlab --sandbox markeli-reviewer --command lookup agent/reviewer-gitlab", 0)
			.On(Create(Workspace), Created)
			.On(Create(null), Created)
			.On($"sbx exec markeli-reviewer sh -c {Prepare} sh {Workspace}", 0)
			.On($"sbx exec markeli-reviewer sh -c {Prepare} sh /home/agent/reviewer", 0)
			.On("id -u", 0, "501\n")
			.On($"launchctl bootout gui/501/{Label}", 3)
			.On($"launchctl bootstrap gui/501 {Settings.PlistFile}", 0)
			.On($"launchctl print gui/501/{Label}", 113)
			.OnProgram("osascript", spec =>
			{
				Notifications.Add(spec.Arguments[^1]);
				return new ProcessResult(0);
			});
	}

	private string Workspace => Path.Combine(_root, "data", "agent-sandbox", "reviewer");

	private List<string> Notifications { get; } = [];

	private ReviewerSettings Settings => new(
		Path.Combine(_root, "home"),
		Path.Combine(_root, "data"),
		Path.Combine(_root, "config"),
		Tool,
		_host.Settings,
		_ => Task.FromResult(ReviewerKit),
		name => _environment.GetValueOrDefault(name));

	[Fact]
	public async Task Start_creates_the_sandbox_over_its_workspace_with_the_reviewers_kit_and_secrets_and_loads_the_job()
	{
		(await StartAsync(new ReviewerStartOptions())).Should().Be(0);

		Directory.Exists(Workspace).Should().BeTrue();
		_host.Runner.CommandLines.Should().ContainInOrder(
			$"sbx secret set github --sandbox markeli-reviewer --command '{Tool}' github-app-token --app-id 123 "
			+ "--installation-id 456 --key-item agent/reviewer-github-app --refresh 50m",
			"sbx secret set gitlab --sandbox markeli-reviewer --command lookup agent/reviewer-gitlab",
			Create(Workspace),
			$"sbx exec markeli-reviewer sh -c {Prepare} sh {Workspace}",
			$"launchctl print gui/501/{Label}",
			$"launchctl bootstrap gui/501 {Settings.PlistFile}");
		_host.Runner.CommandLines.Should().NotContain(c => c.Contains("personal-") || c.StartsWith("sbx run"));
		_host.Output.ToString().Should().EndWith(
			$"agent-sandbox: the reviewer runs every 30 s in {Workspace}; log {Settings.LogFile}; agent-sandbox reviewer status\n");
	}

	[Fact]
	public async Task Start_writes_a_job_that_ticks_every_30_seconds_with_a_path_that_finds_sbx()
	{
		await StartAsync(new ReviewerStartOptions());

		var plist = await File.ReadAllTextAsync(Settings.PlistFile, TestContext.Current.CancellationToken);
		plist.Should().Contain($"<string>{Label}</string>")
			.And.Contain($"<string>{Tool}</string>\n\t\t<string>reviewer</string>\n\t\t<string>tick</string>\n\t\t<string>--directory</string>\n\t\t<string>{Workspace}</string>")
			.And.Contain("<key>StartInterval</key>\n\t<integer>30</integer>")
			.And.Contain("/opt/homebrew/bin:/usr/local/bin:")
			.And.Contain($"<string>{Settings.LogFile}</string>");
		Directory.Exists(Path.GetDirectoryName(Settings.LogFile)).Should().BeTrue();
	}

	[Fact]
	public async Task Start_without_a_workspace_creates_the_sandbox_without_a_path()
	{
		(await StartAsync(new ReviewerStartOptions { NoWorkspace = true })).Should().Be(0);

		_host.Runner.CommandLines.Should().Contain(Create(null))
			.And.Contain($"sbx exec markeli-reviewer sh -c {Prepare} sh /home/agent/reviewer")
			.And.NotContain(c => c.StartsWith("git") || c.StartsWith("sh "));
		(await File.ReadAllTextAsync(Settings.PlistFile, TestContext.Current.CancellationToken))
			.Should().Contain("<string>/home/agent/reviewer</string>");
		Directory.Exists(Workspace).Should().BeFalse();
	}

	[Fact]
	public async Task Start_refuses_a_workspace_inside_a_git_repository()
	{
		var act = () => StartAsync(new ReviewerStartOptions { Workspace = LauncherFixture.Repo });

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().StartWith("/work/app is in the git repository");
		_host.Runner.CommandLines.Should().NotContain(c => c.StartsWith("sbx create") || c.StartsWith("launchctl"));
	}

	[Theory]
	[InlineData(Reviewer.AppIdVariable, null, "the reviewer's GitHub App ID is missing: run agent-sandbox reviewer start in a terminal, which asks for it (docs/specs/2026-12-18-reviewer-bot.md, Appendix)")]
	[InlineData(Reviewer.InstallationIdVariable, "x1", "AGENT_REVIEWER_GITHUB_INSTALLATION_ID must be a number, got 'x1'")]
	public async Task Start_stops_before_sbx_without_the_apps_ids(string variable, string? value, string message)
	{
		if (value is null)
		{
			_environment.Remove(variable);
		}
		else
		{
			_environment[variable] = value;
		}

		var act = () => StartAsync(new ReviewerStartOptions());

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().Be(message);
		_host.Runner.CommandLines.Should().BeEmpty();
	}

	[Fact]
	public async Task Start_stops_when_the_image_has_no_reviewer_settings()
	{
		_host.Runner.On(
			$"sbx exec markeli-reviewer sh -c {Prepare} sh {Workspace}",
			new ProcessResult(1, StdErr: "install: cannot stat '/etc/claude-code/roles/reviewer.json'"));

		var act = () => StartAsync(new ReviewerStartOptions());

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().Be(
			"cannot install the reviewer's managed settings in markeli-reviewer (its image needs "
			+ "/etc/claude-code/roles/reviewer.json): install: cannot stat '/etc/claude-code/roles/reviewer.json'");
		_host.Runner.CommandLines.Should().NotContain(c => c.StartsWith("launchctl"));
	}

	[Fact]
	public async Task Stop_unloads_the_job_and_removes_its_file_but_keeps_the_sandbox()
	{
		await StartAsync(new ReviewerStartOptions());
		JobLoaded();

		(await NewReviewer().StopAsync(Settings, TestContext.Current.CancellationToken)).Should().Be(0);

		File.Exists(Settings.PlistFile).Should().BeFalse();
		_host.Runner.CommandLines.Should().NotContain(c => c.StartsWith("sbx rm"));
		_host.Output.ToString().Should().EndWith("agent-sandbox: the reviewer job is stopped; the sandbox markeli-reviewer is kept\n");
	}

	[Fact]
	public async Task Tick_runs_one_pass_of_the_skill_in_the_sandbox_and_records_it()
	{
		_host.Runner.On($"sbx exec markeli-reviewer sh -c {Pass} sh /dir", 0);

		(await TickAsync()).Should().Be(0);

		_host.Runner.Calls.Single().Interactive.Should().BeTrue("its output goes to the job's log");
		await StatusAsync();
		_host.Output.ToString().Should().Contain("last run: ").And.Contain("exit 0; failed runs in a row: 0");
	}

	[Fact]
	public async Task Tick_notifies_once_after_three_failed_runs_and_again_after_a_success_and_three_more()
	{
		_host.Runner.On($"sbx exec markeli-reviewer sh -c {Pass} sh /dir", 2);

		for (var i = 0; i < 5; i++)
		{
			(await TickAsync()).Should().Be(2);
		}

		Notifications.Should().Equal($"3 failed runs in a row, the last with exit code 2; see {Settings.LogFile}");

		_host.Runner.On($"sbx exec markeli-reviewer sh -c {Pass} sh /dir", 0);
		await TickAsync();
		_host.Runner.On($"sbx exec markeli-reviewer sh -c {Pass} sh /dir", 1);
		for (var i = 0; i < 3; i++)
		{
			await TickAsync();
		}

		Notifications.Should().HaveCount(2);
	}

	[Fact]
	public async Task Status_reports_the_job_the_last_run_and_the_log()
	{
		Directory.CreateDirectory(Path.GetDirectoryName(Settings.LogFile)!);
		await File.WriteAllLinesAsync(
			Settings.LogFile, Enumerable.Range(1, 12).Select(i => $"line {i}"), TestContext.Current.CancellationToken);
		_host.Runner.On($"launchctl print gui/501/{Label}", 0);

		await StatusAsync();

		var status = _host.Output.ToString();
		status.Should().StartWith($"job: loaded ({Settings.PlistFile})\nlast run: none yet\n")
			.And.Contain("  line 3\n").And.Contain("  line 12\n").And.NotContain("  line 2\n");
	}

	[Fact]
	public async Task Status_shows_the_logs_control_characters_as_question_marks()
	{
		Directory.CreateDirectory(Path.GetDirectoryName(Settings.LogFile)!);
		await File.WriteAllTextAsync(Settings.LogFile, "a\u001b]0;title\u0007b\u009bc\td\n", TestContext.Current.CancellationToken);

		await StatusAsync();

		_host.Output.ToString().Should().Contain("  a?]0;title?b?c\td\n").And.NotContain("\u001b");
	}

	[Fact]
	public async Task Start_uses_the_workspace_with_its_symlinks_resolved_everywhere()
	{
		var resolved = "/private" + Workspace;
		_host.Runner
			.On($"sh -c cd -- \"$1\" && pwd -P sh {Workspace}", 0, $"{resolved}\n")
			.On(Create(resolved), Created)
			.On($"sbx exec markeli-reviewer sh -c {Prepare} sh {resolved}", 0);

		(await StartAsync(new ReviewerStartOptions())).Should().Be(0);

		_host.Runner.CommandLines.Should().Contain(Create(resolved)).And.Contain($"sbx exec markeli-reviewer sh -c {Prepare} sh {resolved}");
		(await File.ReadAllTextAsync(Settings.PlistFile, TestContext.Current.CancellationToken))
			.Should().Contain($"<string>{resolved}</string>").And.NotContain($"<string>{Workspace}</string>");
	}

	[Fact]
	public async Task Start_escapes_the_paths_in_the_job()
	{
		_host.Runner
			.On("sh -c cd -- \"$1\" && pwd -P sh /r&d", 0, "/r&d\n")
			.On(Create("/r&d"), Created)
			.On($"sbx exec markeli-reviewer sh -c {Prepare} sh /r&d", 0);

		(await StartAsync(new ReviewerStartOptions { Workspace = "/r&d" })).Should().Be(0);

		(await File.ReadAllTextAsync(Settings.PlistFile, TestContext.Current.CancellationToken))
			.Should().Contain("<string>/r&amp;d</string>").And.NotContain("/r&d<");
	}

	[Theory]
	[InlineData(Reviewer.GitHubKeyItem)]
	[InlineData(Reviewer.GitLabItem)]
	public async Task Start_stops_before_binding_any_secret_when_a_keychain_item_is_missing(string item)
	{
		_host.Secrets.Items.Remove(item);

		var act = () => StartAsync(new ReviewerStartOptions());

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().Be(
			$"keychain item {item} is missing: run agent-sandbox reviewer start in a terminal, which asks for it (docs/specs/2026-12-18-reviewer-bot.md, Appendix)");
		_host.Runner.CommandLines.Should().NotContain(c => c.StartsWith("sbx secret") || c.StartsWith("sbx create"));
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task Start_refuses_to_switch_modes_without_recreate(bool hasWorkspace)
	{
		_host.Exists = true;
		_host.Inspect = hasWorkspace
			? LauncherFixture.DirectInspect(Workspace)
			: """{"name": "markeli-reviewer", "workspace": "", "host_mounts": []}""";

		var act = () => StartAsync(new ReviewerStartOptions { NoWorkspace = hasWorkspace });

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().EndWith(
			"use --recreate to replace it, or --name to keep both");
		_host.Runner.CommandLines.Should().NotContain(c => c.StartsWith("launchctl") || c.StartsWith("sbx rm"));
	}

	[Fact]
	public async Task Start_retries_loading_the_job_while_launchd_still_unloads_the_old_one()
	{
		var attempts = 0;
		_host.Runner.On($"launchctl bootstrap gui/501 {Settings.PlistFile}", _ =>
			new ProcessResult(++attempts < 2 ? 5 : 0, StdErr: "Bootstrap failed: 5: Input/output error"));

		(await StartAsync(new ReviewerStartOptions())).Should().Be(0);

		attempts.Should().Be(2);
	}

	[Fact]
	public async Task Start_stops_when_the_job_cannot_be_loaded()
	{
		_host.Runner.On(
			$"launchctl bootstrap gui/501 {Settings.PlistFile}", new ProcessResult(5, StdErr: "Bootstrap failed: 5: Input/output error"));

		var act = () => StartAsync(new ReviewerStartOptions());

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().Be(
			$"cannot load {Settings.PlistFile} (launchctl bootstrap, exit 5): Bootstrap failed: 5: Input/output error");
		_host.Runner.CommandLines.Count(c => c.StartsWith("launchctl bootstrap")).Should().Be(Reviewer.BootstrapAttempts);
	}

	[Fact]
	public async Task Stop_says_so_when_the_job_was_not_loaded()
	{
		(await NewReviewer().StopAsync(Settings, TestContext.Current.CancellationToken)).Should().Be(0);

		_host.Output.ToString().Should().Be("agent-sandbox: the reviewer job wasn't loaded; the sandbox markeli-reviewer is kept\n");
	}

	[Fact]
	public async Task Stop_fails_and_keeps_the_job_file_when_the_job_stays_loaded()
	{
		await StartAsync(new ReviewerStartOptions());
		_host.Runner
			.On($"launchctl print gui/501/{Label}", 0)
			.On($"launchctl bootout gui/501/{Label}", new ProcessResult(5, StdErr: "Boot-out failed: 5: Input/output error"));

		var act = () => NewReviewer().StopAsync(Settings, TestContext.Current.CancellationToken);

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().Be(
			$"the reviewer job {Label} is still loaded (launchctl bootout, exit 5): Boot-out failed: 5: Input/output error");
		File.Exists(Settings.PlistFile).Should().BeTrue();
	}

	[Fact]
	public async Task Recreate_unloads_the_old_job_before_the_sandbox_is_replaced()
	{
		_host.Exists = true;
		_host.Inspect = LauncherFixture.DirectInspect(Workspace);
		JobLoaded();

		(await StartAsync(new ReviewerStartOptions { Recreate = true })).Should().Be(0);

		_host.Runner.CommandLines.Should().ContainInOrder(
			$"launchctl bootout gui/501/{Label}",
			"sbx rm markeli-reviewer",
			Create(Workspace),
			$"sbx exec markeli-reviewer sh -c {Prepare} sh {Workspace}",
			$"launchctl bootstrap gui/501 {Settings.PlistFile}");
	}

	[Fact]
	public async Task Recreate_with_a_missing_keychain_item_keeps_the_sandbox_and_the_job()
	{
		_host.Exists = true;
		_host.Inspect = LauncherFixture.DirectInspect(Workspace);
		_host.Secrets.Items.Remove(Reviewer.GitLabItem);

		var act = () => StartAsync(new ReviewerStartOptions { Recreate = true });

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().StartWith("keychain item agent/reviewer-gitlab is missing");
		_host.Runner.CommandLines.Should().NotContain(c => c.StartsWith("sbx rm") || c.StartsWith("launchctl"));
	}

	[Fact]
	public async Task Tick_restores_the_bots_ssh_agent_before_the_pass()
	{
		_host.Runner.On($"sbx exec markeli-reviewer sh -c {Pass} sh /dir", 0);

		await TickAsync();

		_host.SshAgent.Loads.Should().Equal((LauncherFixture.Socket, "/home/owner/.ssh/markeli_agent"));
	}

	[Fact]
	public async Task Tick_counts_a_failed_ssh_agent_as_a_failed_pass_without_running_it()
	{
		_host.SshAgent.Failure = new LauncherException("cannot load /home/owner/.ssh/markeli_agent into the socket");

		(await TickAsync()).Should().Be(1);

		_host.Runner.CommandLines.Should().NotContain(c => c.StartsWith("sbx exec"));
		_host.Error.ToString().Should().Be("agent-sandbox: cannot load /home/owner/.ssh/markeli_agent into the socket\n");
		await StatusAsync();
		_host.Output.ToString().Should().Contain("exit 1; failed runs in a row: 1");
	}

	public void Dispose() => Directory.Delete(_root, recursive: true);

	// launchctl print answers "loaded" until a bootout
	private void JobLoaded()
	{
		var loaded = true;
		_host.Runner
			.On($"launchctl print gui/501/{Label}", _ => new ProcessResult(loaded ? 0 : 113))
			.On($"launchctl bootout gui/501/{Label}", _ =>
			{
				loaded = false;
				return new ProcessResult(0);
			})
			.On($"launchctl bootstrap gui/501 {Settings.PlistFile}", _ =>
			{
				loaded = true;
				return new ProcessResult(0);
			});
	}

	private static string Create(string? workspace) =>
		$"sbx create --pull missing --name markeli-reviewer --template {LauncherFixture.Image} claude --kit {ReviewerKit}"
		+ (workspace is null ? string.Empty : $" {workspace}");

	private ProcessResult Created(ProcessSpec spec)
	{
		_host.Exists = true;
		return new ProcessResult(0);
	}

	private Reviewer NewReviewer() =>
		new(
			_host.Runner,
			_host.Secrets,
			_host.SshAgent,
			new ReviewerSetup(
				_host.Secrets, new FakePrompt(interactive: false), new GitHubAppToken(_host.Secrets, new StubHttpHandler(), TimeProvider.System, _host.Output), _host.Output),
			new Launcher(_host.Runner, _host.Secrets, _host.SshAgent, _host.Output, _host.Error),
			TimeProvider.System,
			_host.Output,
			_host.Error);

	private Task<int> StartAsync(ReviewerStartOptions options) =>
		NewReviewer().StartAsync(options, Settings, TestContext.Current.CancellationToken);

	private Task<int> TickAsync() => NewReviewer().TickAsync("/dir", Settings, TestContext.Current.CancellationToken);

	private Task<int> StatusAsync() => NewReviewer().StatusAsync(Settings, TestContext.Current.CancellationToken);
}
