using AgentSandbox.Processes;

namespace AgentSandbox.Tests;

public sealed class ScheduleTests : IDisposable
{
	private const string Name = "markeli-reviewer";
	private const string Label = "com.github.markeli.agent-sandbox.schedule.markeli-reviewer";
	private const string KitCommand = "python3 /skill/watch.py run --once --publish";
	private const string Run = "cd -- \"$1\" && eval \"$2\"";

	private readonly string _root = Directory.CreateTempSubdirectory("agent-sandbox-schedule-tests-").FullName;
	private readonly FakeProcessRunner _runner = new();
	private readonly FakeBotSshAgent _sshAgent = new();
	private readonly StringWriter _output = new();
	private readonly StringWriter _error = new();
	private readonly List<string> _notifications = [];
	private bool _loaded;

	public ScheduleTests()
	{
		_runner
			.On($"sbx inspect {Name} --json", 0, Inspect("/Users/owner/.local/share/agent-sandbox/kits/0.3.0/markeli-reviewer-claude", "/home/agent/workspace"))
			.On("id -u", 0, "501\n")
			.On($"launchctl print gui/501/{Label}", _ => new ProcessResult(_loaded ? 0 : 113))
			.On($"launchctl bootout gui/501/{Label}", _ =>
			{
				_loaded = false;
				return new ProcessResult(0);
			})
			.On($"launchctl bootstrap gui/501 {Settings.PlistFile(Name)}", _ =>
			{
				_loaded = true;
				return new ProcessResult(0);
			})
			.OnProgram("osascript", spec =>
			{
				_notifications.Add(spec.Arguments[^2]);
				return new ProcessResult(0);
			});
	}

	private ScheduleSettings Settings => new(
		Path.Combine(_root, "home"),
		Path.Combine(_root, "data"),
		"/tools/agent-sandbox",
		LauncherFixture.Socket,
		"/home/owner/.ssh/markeli_agent",
		(kit, _) => Task.FromResult(kit == "markeli-reviewer-claude"
			? new ResolvedKit(kit, new KitProfile([], Name, Schedule: new KitSchedule(30, KitCommand)), null)
			: new ResolvedKit(kit, LauncherFixture.BotProfile, null)));

	[Fact]
	public async Task Start_runs_the_kits_command_on_the_kits_interval_in_the_sandboxs_working_directory()
	{
		(await StartAsync(new ScheduleStartOptions(Name))).Should().Be(0);

		var plist = await File.ReadAllTextAsync(Settings.PlistFile(Name), TestContext.Current.CancellationToken);
		plist.Should().Contain($"<string>{Label}</string>")
			.And.Contain(
				"<string>/tools/agent-sandbox</string>\n\t\t<string>schedule</string>\n\t\t<string>tick</string>\n\t\t"
				+ $"<string>{Name}</string>\n\t\t<string>--directory</string>\n\t\t<string>/home/agent/workspace</string>\n\t\t"
				+ $"<string>--command</string>\n\t\t<string>{KitCommand}</string>")
			.And.Contain("<key>StartInterval</key>\n\t<integer>30</integer>")
			.And.Contain("/opt/homebrew/bin:/usr/local/bin:")
			.And.Contain($"<string>{Settings.LogFile(Name)}</string>");
		_loaded.Should().BeTrue();
		_output.ToString().Should().Be(
			$"agent-sandbox: {Name} runs `{KitCommand}` every 30 s in /home/agent/workspace; log {Settings.LogFile(Name)}\n");
	}

	[Fact]
	public async Task Start_installs_the_kits_managed_settings_before_loading_the_job()
	{
		var install = $"sbx exec {Name} sh -c printf %s \"$1\" | base64 -d | sudo install -D -m 0644 /dev/stdin \"$2\" sh e30= "
			+ "/etc/claude-code/managed-settings.d/50-markeli-reviewer-claude.json";
		_runner.On(install, 0);
		var settings = Settings with
		{
			LoadKit = (kit, _) => Task.FromResult(
				new ResolvedKit(kit, new KitProfile([], Name, Schedule: new KitSchedule(30, KitCommand)), "{}")),
		};

		(await NewSchedule().StartAsync(new ScheduleStartOptions(Name), settings, TestContext.Current.CancellationToken)).Should().Be(0);

		_runner.CommandLines.Should().ContainInOrder(install, $"launchctl bootstrap gui/501 {Settings.PlistFile(Name)}");
	}

	[Fact]
	public async Task Start_passes_the_ssh_agent_and_the_state_directory_it_was_started_with_to_launchd()
	{
		var settings = Settings with { SshSocket = "/custom/agent.sock", SshKey = "/custom/key" };

		await NewSchedule().StartAsync(new ScheduleStartOptions(Name), settings, TestContext.Current.CancellationToken);

		(await File.ReadAllTextAsync(Settings.PlistFile(Name), TestContext.Current.CancellationToken)).Should()
			.Contain("<key>AGENT_SSH_SOCK</key>\n\t\t<string>/custom/agent.sock</string>")
			.And.Contain("<key>AGENT_SSH_KEY</key>\n\t\t<string>/custom/key</string>")
			.And.Contain($"<key>XDG_DATA_HOME</key>\n\t\t<string>{Settings.DataDirectory}</string>");
	}

	[Fact]
	public async Task Resume_keeps_the_job_and_takes_the_sandboxs_new_directory()
	{
		await StartAsync(new ScheduleStartOptions(Name, 600, "make check"));
		await NewSchedule().UnloadAsync(Name, Settings, TestContext.Current.CancellationToken);
		_runner.On($"sbx inspect {Name} --json", 0, Inspect("/kits/0.3.0/markeli-reviewer-claude", "/Users/owner/reviewer"));

		await NewSchedule().ResumeAsync(Name, Settings, TestContext.Current.CancellationToken);

		_loaded.Should().BeTrue();
		(await File.ReadAllTextAsync(Settings.PlistFile(Name), TestContext.Current.CancellationToken)).Should()
			.Contain("<string>/Users/owner/reviewer</string>").And.NotContain("/home/agent/workspace")
			.And.Contain("<string>make check</string>").And.Contain("<integer>600</integer>");
	}

	[Fact]
	public async Task Resume_without_a_saved_job_says_to_start_again()
	{
		var act = () => NewSchedule().ResumeAsync(Name, Settings, TestContext.Current.CancellationToken);

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().StartWith(
			$"the schedule of {Name} has no {Settings.JobFile(Name)}");
	}

	[Fact]
	public async Task Stop_removes_the_saved_job_too()
	{
		await StartAsync(new ScheduleStartOptions(Name));

		await NewSchedule().StopAsync(Name, Settings, TestContext.Current.CancellationToken);

		File.Exists(Settings.JobFile(Name)).Should().BeFalse();
	}

	[Fact]
	public async Task Start_takes_the_command_and_interval_given()
	{
		await StartAsync(new ScheduleStartOptions(Name, 600, "make check & echo <done>"));

		(await File.ReadAllTextAsync(Settings.PlistFile(Name), TestContext.Current.CancellationToken))
			.Should().Contain("<string>make check &amp; echo &lt;done&gt;</string>").And.Contain("<integer>600</integer>");
	}

	[Fact]
	public async Task Start_needs_a_command_when_the_kit_has_no_schedule()
	{
		_runner.On("sbx inspect app --json", 0, Inspect("/kits/0.3.0/markeli-agent-claude", "/work/app"));

		var act = () => StartAsync(new ScheduleStartOptions("app"));

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().Be("the kit of app has no schedule: give --every");
	}

	[Fact]
	public async Task Start_needs_the_sandbox()
	{
		_runner.On("sbx inspect gone --json", 1);

		var act = () => StartAsync(new ScheduleStartOptions("gone", 10, "true"));

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().Be("no sandbox gone (sbx inspect, exit 1); create it first");
	}

	[Fact]
	public async Task Start_replaces_a_loaded_job()
	{
		_loaded = true;

		await StartAsync(new ScheduleStartOptions(Name));

		_runner.CommandLines.Should().ContainInOrder(
			$"launchctl bootout gui/501/{Label}", $"launchctl bootstrap gui/501 {Settings.PlistFile(Name)}");
	}

	[Fact]
	public async Task Start_retries_loading_while_launchd_still_unloads_the_old_job()
	{
		var attempts = 0;
		_runner.On($"launchctl bootstrap gui/501 {Settings.PlistFile(Name)}", _ =>
			new ProcessResult(++attempts < 2 ? 5 : 0, StdErr: "Bootstrap failed: 5: Input/output error"));

		(await StartAsync(new ScheduleStartOptions(Name))).Should().Be(0);

		attempts.Should().Be(2);
	}

	[Fact]
	public async Task Start_stops_when_the_job_cannot_be_loaded()
	{
		_runner.On(
			$"launchctl bootstrap gui/501 {Settings.PlistFile(Name)}", new ProcessResult(5, StdErr: "Bootstrap failed: 5: Input/output error"));

		var act = () => StartAsync(new ScheduleStartOptions(Name));

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().Be(
			$"cannot load {Settings.PlistFile(Name)} (launchctl bootstrap, exit 5): Bootstrap failed: 5: Input/output error");
		_runner.CommandLines.Count(c => c.StartsWith("launchctl bootstrap")).Should().Be(Schedule.BootstrapAttempts);
	}

	[Fact]
	public async Task Stop_unloads_the_job_and_removes_its_file()
	{
		await StartAsync(new ScheduleStartOptions(Name));

		(await NewSchedule().StopAsync(Name, Settings, TestContext.Current.CancellationToken)).Should().Be(0);

		File.Exists(Settings.PlistFile(Name)).Should().BeFalse();
		_loaded.Should().BeFalse();
		_output.ToString().Should().EndWith($"agent-sandbox: the schedule of {Name} is stopped; the sandbox is kept\n");
	}

	[Fact]
	public async Task Stop_fails_and_keeps_the_file_when_the_job_stays_loaded()
	{
		await StartAsync(new ScheduleStartOptions(Name));
		_runner.On($"launchctl bootout gui/501/{Label}", new ProcessResult(5, StdErr: "Boot-out failed: 5: Input/output error"));

		var act = () => NewSchedule().StopAsync(Name, Settings, TestContext.Current.CancellationToken);

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().Be(
			$"the schedule of {Name} is still loaded (launchctl bootout, exit 5): Boot-out failed: 5: Input/output error");
		File.Exists(Settings.PlistFile(Name)).Should().BeTrue();
	}

	[Fact]
	public async Task Stop_says_so_when_nothing_was_scheduled()
	{
		(await NewSchedule().StopAsync(Name, Settings, TestContext.Current.CancellationToken)).Should().Be(0);

		_output.ToString().Should().Be($"agent-sandbox: {Name} had no loaded schedule\n");
	}

	[Fact]
	public async Task Ls_lists_the_scheduled_sandboxes()
	{
		await StartAsync(new ScheduleStartOptions(Name));
		_output.GetStringBuilder().Clear();

		await NewSchedule().ListAsync(Settings, TestContext.Current.CancellationToken);

		_output.ToString().Should().Be($"{Name}\tloaded\n");
	}

	[Fact]
	public async Task Tick_restores_the_ssh_agent_and_runs_the_command_in_the_directory()
	{
		_runner.On($"sbx exec {Name} sh -c {Run} sh /dir {KitCommand}", 0);

		(await TickAsync()).Should().Be(0);

		_sshAgent.Loads.Should().Equal((LauncherFixture.Socket, "/home/owner/.ssh/markeli_agent"));
		_runner.Calls.Single().Interactive.Should().BeTrue("its output goes to the job's log");
		await StatusAsync();
		_output.ToString().Should().Contain("exit 0; failed runs in a row: 0");
	}

	[Fact]
	public async Task Tick_counts_a_failed_ssh_agent_as_a_failed_run_without_running_it()
	{
		_sshAgent.Failure = new LauncherException("cannot load /home/owner/.ssh/markeli_agent into the socket");

		(await TickAsync()).Should().Be(1);

		_runner.CommandLines.Should().NotContain(c => c.StartsWith("sbx exec"));
		_error.ToString().Should().Be("agent-sandbox: cannot load /home/owner/.ssh/markeli_agent into the socket\n");
	}

	[Fact]
	public async Task Tick_notifies_once_per_streak_of_three_failed_runs()
	{
		_runner.On($"sbx exec {Name} sh -c {Run} sh /dir {KitCommand}", 2);
		for (var i = 0; i < 5; i++)
		{
			await TickAsync();
		}

		_notifications.Should().Equal($"3 failed runs in a row, the last with exit code 2; see {Settings.LogFile(Name)}");

		_runner.On($"sbx exec {Name} sh -c {Run} sh /dir {KitCommand}", 0);
		await TickAsync();
		_runner.On($"sbx exec {Name} sh -c {Run} sh /dir {KitCommand}", 1);
		for (var i = 0; i < 3; i++)
		{
			await TickAsync();
		}

		_notifications.Should().HaveCount(2);
	}

	[Fact]
	public async Task Status_reports_the_job_the_last_run_and_the_log_without_control_characters()
	{
		Directory.CreateDirectory(Path.GetDirectoryName(Settings.LogFile(Name))!);
		await File.WriteAllLinesAsync(
			Settings.LogFile(Name),
			[.. Enumerable.Range(1, 11).Select(i => $"line {i}"), "a\u001b]0;title\u0007b\u009bc\td"],
			TestContext.Current.CancellationToken);
		_loaded = true;

		await StatusAsync();

		_output.ToString().Should().StartWith($"job: loaded ({Settings.PlistFile(Name)})\nlast run: none yet\n")
			.And.Contain("  line 3\n").And.NotContain("  line 2\n")
			.And.Contain("  a?]0;title?b?c\td\n").And.NotContain("\u001b");
	}

	public void Dispose() => Directory.Delete(_root, recursive: true);

	private static string Inspect(string kit, string directory) =>
		$$"""{"name": "x", "kits": ["docker.io/sbx/claude@sha256:aab6", "{{kit}}"], "host_mounts": [], "effective_working_dir": "{{directory}}"}""";

	private Schedule NewSchedule() => new(_runner, _sshAgent, TimeProvider.System, _output, _error);

	private Task<int> StartAsync(ScheduleStartOptions options) =>
		NewSchedule().StartAsync(options, Settings, TestContext.Current.CancellationToken);

	private Task<int> TickAsync() => NewSchedule().TickAsync(Name, "/dir", KitCommand, Settings, TestContext.Current.CancellationToken);

	private Task<int> StatusAsync() => NewSchedule().StatusAsync(Name, Settings, TestContext.Current.CancellationToken);
}
