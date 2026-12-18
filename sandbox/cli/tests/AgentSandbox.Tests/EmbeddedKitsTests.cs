using System.Runtime.CompilerServices;

namespace AgentSandbox.Tests;

public sealed class EmbeddedKitsTests : IDisposable
{
	private readonly string _dataDirectory = Directory.CreateTempSubdirectory("agent-sandbox-tests-").FullName;

	public void Dispose() => Directory.Delete(_dataDirectory, recursive: true);

	[Fact]
	public void Embeds_every_kit_of_this_repository()
	{
		EmbeddedKits.Names.Should().Equal(
			Directory.EnumerateDirectories(RepositoryKits()).Select(Path.GetFileName).Order(StringComparer.Ordinal));
		EmbeddedKits.Names.Should().Contain(EmbeddedKits.Default);
	}

	[Theory]
	[MemberData(nameof(Kits))]
	public async Task Writes_a_kit_of_this_repository_under_a_directory_per_version(string name)
	{
		var kit = await ExtractAsync(name);

		kit.Should().Be(Path.Combine(_dataDirectory, "agent-sandbox", "kits", "1.2.3", name));
		RelativeFiles(kit).Should().BeEquivalentTo(RelativeFiles(Path.Combine(RepositoryKits(), name)));
		foreach (var file in RelativeFiles(kit))
		{
			File.ReadAllBytes(Path.Combine(kit, file)).Should().Equal(File.ReadAllBytes(Path.Combine(RepositoryKits(), name, file)));
		}
	}

	[Fact]
	public async Task Writes_only_the_requested_kit()
	{
		await ExtractAsync(EmbeddedKits.Default);

		Directory.EnumerateDirectories(Path.Combine(_dataDirectory, "agent-sandbox", "kits", "1.2.3"))
			.Select(Path.GetFileName).Should().Equal(EmbeddedKits.Default);
	}

	[Fact]
	public async Task Rewrites_a_kit_file_that_differs()
	{
		var spec = Path.Combine(await ExtractAsync(EmbeddedKits.Default), "spec.yaml");
		await File.WriteAllTextAsync(spec, "stale", TestContext.Current.CancellationToken);

		await ExtractAsync(EmbeddedKits.Default);

		File.ReadAllText(spec).Should().Be(File.ReadAllText(Path.Combine(RepositoryKits(), EmbeddedKits.Default, "spec.yaml")));
	}

	[Fact]
	public async Task Deletes_files_the_kit_no_longer_has()
	{
		var kit = await ExtractAsync(EmbeddedKits.Default);
		Directory.CreateDirectory(Path.Combine(kit, "removed"));
		await File.WriteAllTextAsync(Path.Combine(kit, "removed", "network.yaml"), "stale", TestContext.Current.CancellationToken);
		await File.WriteAllTextAsync(Path.Combine(kit, "renamed.yaml"), "stale", TestContext.Current.CancellationToken);

		await ExtractAsync(EmbeddedKits.Default);

		RelativeFiles(kit).Should().BeEquivalentTo(RelativeFiles(Path.Combine(RepositoryKits(), EmbeddedKits.Default)));
	}

	[Fact]
	public async Task Removes_the_kits_of_other_tool_versions()
	{
		var kits = Path.Combine(_dataDirectory, "agent-sandbox", "kits");
		Directory.CreateDirectory(Path.Combine(kits, "1.2.2", EmbeddedKits.Default));
		await File.WriteAllTextAsync(
			Path.Combine(kits, "1.2.2", EmbeddedKits.Default, "spec.yaml"), "old", TestContext.Current.CancellationToken);

		await ExtractAsync(EmbeddedKits.Default);

		Directory.EnumerateDirectories(kits).Select(Path.GetFileName).Should().Equal("1.2.3");
	}

	[Fact]
	public async Task Launchers_started_side_by_side_write_the_same_kit()
	{
		var kits = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => ExtractAsync(EmbeddedKits.Default))));

		var kit = kits.Distinct().Should().ContainSingle().Subject;
		foreach (var file in RelativeFiles(Path.Combine(RepositoryKits(), EmbeddedKits.Default)))
		{
			File.ReadAllBytes(Path.Combine(kit, file))
				.Should().Equal(File.ReadAllBytes(Path.Combine(RepositoryKits(), EmbeddedKits.Default, file)));
		}

		Directory.EnumerateFiles(Path.GetDirectoryName(kit)!).Should().BeEmpty("temporary files are renamed into the kit");
	}

	[Fact]
	public void Names_the_kit_directory_after_the_package_version()
	{
		EmbeddedKits.ToolVersion.Should().MatchRegex(
			@"^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$", "a +<commit> suffix would give every build its own directory");
	}

	[Fact]
	public async Task Rejects_an_unknown_kit_and_lists_the_embedded_ones()
	{
		var extract = () => ExtractAsync("no-such-kit");

		(await extract.Should().ThrowAsync<LauncherException>())
			.WithMessage($"no kit named 'no-such-kit'; the tool has: *{EmbeddedKits.Default}*");
		Directory.Exists(Path.Combine(_dataDirectory, "agent-sandbox")).Should().BeFalse();
	}

	[Fact]
	public void Uses_xdg_data_home_when_set()
	{
		Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows uses local application data");

		EmbeddedKits.DefaultDataDirectory(name => name == "XDG_DATA_HOME" ? "/xdg" : null, "/home/owner").Should().Be("/xdg");
		EmbeddedKits.DefaultDataDirectory(_ => null, "/home/owner").Should().Be("/home/owner/.local/share");
	}

	public static TheoryData<string> Kits() => new(Directory.EnumerateDirectories(RepositoryKits()).Select(Path.GetFileName)!);

	private Task<string> ExtractAsync(string kit) =>
		EmbeddedKits.ExtractAsync(kit, _dataDirectory, "1.2.3", TestContext.Current.CancellationToken);

	private static IEnumerable<string> RelativeFiles(string directory) =>
		Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
			.Where(f => Path.GetFileName(f) != ".DS_Store")
			.Select(f => Path.GetRelativePath(directory, f));

	private static string RepositoryKits([CallerFilePath] string thisFile = "") =>
		Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "..", "kits"));

	[Fact]
	public async Task Every_embedded_kit_has_a_valid_profile()
	{
		foreach (var kit in EmbeddedKits.Names)
		{
			(await EmbeddedKits.LoadAsync(kit, null, TestContext.Current.CancellationToken)).Name.Should().Be(kit);
		}
	}

	[Fact]
	public async Task The_reviewer_kit_names_its_app_its_deny_rules_and_its_schedule()
	{
		var kit = await EmbeddedKits.LoadAsync("markeli-reviewer-claude", null, TestContext.Current.CancellationToken);

		kit.Profile.Name.Should().Be("markeli-reviewer");
		kit.Profile.Secrets.Select(s => (s.Service, s.Type)).Should().Equal(("github", KitSecretType.GitHubApp), ("gitlab", KitSecretType.Keychain));
		kit.ManagedSettings.Should().Contain("Bash(git push*)").And.Contain("Bash(git * commit*)");
		kit.Profile.Schedule!.Every.Should().Be(30);
	}

	[Fact]
	public async Task Reads_a_profile_from_a_kit_directory()
	{
		var directory = Path.Combine(_dataDirectory, "my-kit");
		Directory.CreateDirectory(directory);
		await File.WriteAllTextAsync(Path.Combine(directory, "agent-sandbox.yaml"), "secrets: []\n", TestContext.Current.CancellationToken);
		await File.WriteAllTextAsync(Path.Combine(directory, "spec.yaml"), "capabilities: []\n", TestContext.Current.CancellationToken);

		(await EmbeddedKits.LoadAsync("my-kit", directory, TestContext.Current.CancellationToken)).Profile.Secrets.Should().BeEmpty();
	}

	[Theory]
	[InlineData("secrets: []\nextra: 1\n", "is invalid")]
	[InlineData("secrets: [{service: github, type: github-app, item: i, prompt: p}]\n", "needs an app")]
	[InlineData("secrets: []\nschedule: {every: 0, command: x}\n", "schedule.every must be a positive number")]
	[InlineData("secrets: []\nmanagedSettings: ../x.json\n", "must be a path inside the kit")]
	[InlineData("secrets: []\nmanagedSettings: missing.json\n", "has no missing.json")]
	[InlineData("secrets: [\n", "is invalid")]
	[InlineData("secrets: [{service: gitlab, type: vault, item: i, prompt: p}]\n", "is invalid")]
	public async Task Refuses_an_invalid_profile(string yaml, string message)
	{
		var act = () => LoadAsync(yaml, Spec("gitlab", optional: true));

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().Contain(message);
	}

	[Fact]
	public async Task Reads_numbers_and_folded_text_from_yaml()
	{
		var kit = await LoadAsync(
			"secrets:\n  - service: gitlab\n    type: keychain\n    item: agent/x\n    prompt: >-\n      one\n      two\nschedule:\n  every: 30\n  command: make check\n",
			Spec("gitlab", optional: true));

		kit.Profile.Secrets.Single().Prompt.Should().Be("one two");
		kit.Profile.Schedule.Should().Be(new KitSchedule(30, "make check"));
	}

	[Fact]
	public async Task Refuses_a_secret_sbx_would_never_inject()
	{
		var act = () => LoadAsync("secrets: [{service: vault, type: keychain, item: i, prompt: p}]\n", Spec("gitlab", optional: true));

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().Be(
			"kit bad-kit: agent-sandbox.yaml sets up a vault secret, but spec.yaml declares no credential for it and it isn't "
			+ "one of sbx's own services, so sbx would never use it");
	}

	[Fact]
	public async Task Accepts_a_secret_for_one_of_sbxs_own_services()
	{
		var kit = await LoadAsync("secrets: [{service: github, type: keychain, item: i, prompt: p}]\n", "capabilities: []\n");

		kit.Profile.Secrets.Single().Service.Should().Be("github");
	}

	[Fact]
	public async Task Refuses_a_required_credential_the_profile_does_not_set_up()
	{
		var act = () => LoadAsync("secrets: []\n", Spec("gitlab", optional: false));

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().Be(
			"kit bad-kit: spec.yaml requires the credential gitlab, which agent-sandbox.yaml doesn't set up");
	}

	[Fact]
	public async Task Lets_an_optional_credential_go_without_a_secret()
	{
		(await LoadAsync("secrets: []\n", Spec("gitlab", optional: true))).Profile.Secrets.Should().BeEmpty();
	}

	[Fact]
	public async Task Takes_a_kit_without_a_profile_as_a_plain_sbx_kit()
	{
		var directory = Path.Combine(_dataDirectory, "plain-kit");
		Directory.CreateDirectory(directory);
		await File.WriteAllTextAsync(Path.Combine(directory, "spec.yaml"), Spec("gitlab", optional: true), TestContext.Current.CancellationToken);

		var kit = await EmbeddedKits.LoadAsync("plain-kit", directory, TestContext.Current.CancellationToken);

		kit.Profile.Should().BeEquivalentTo(new KitProfile([]));
		kit.ManagedSettings.Should().BeNull();
	}

	[Fact]
	public async Task Refuses_a_kit_without_a_profile_whose_spec_requires_a_credential()
	{
		var directory = Path.Combine(_dataDirectory, "plain-kit");
		Directory.CreateDirectory(directory);
		await File.WriteAllTextAsync(Path.Combine(directory, "spec.yaml"), Spec("gitlab", optional: false), TestContext.Current.CancellationToken);

		var act = () => EmbeddedKits.LoadAsync("plain-kit", directory, TestContext.Current.CancellationToken);

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().Be(
			"kit plain-kit: spec.yaml requires the credential gitlab, which agent-sandbox.yaml doesn't set up");
	}

	[Fact]
	public async Task Refuses_a_kit_directory_without_a_spec()
	{
		var directory = Path.Combine(_dataDirectory, "empty-kit");
		Directory.CreateDirectory(directory);

		var act = () => EmbeddedKits.LoadAsync("empty-kit", directory, TestContext.Current.CancellationToken);

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().Be("kit empty-kit has no spec.yaml");
	}

	[Fact]
	public async Task Names_the_kits_it_has_for_an_unknown_one()
	{
		var act = () => EmbeddedKits.LoadAsync("no-such-kit", null, TestContext.Current.CancellationToken);

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().StartWith("no kit named 'no-such-kit'; the tool has: ");
	}

	private static string Spec(string service, bool optional) =>
		$"capabilities:\n  - type: com.docker.sandbox/credential@1\n    optional: {(optional ? "true" : "false")}\n"
		+ $"    config:\n      service: {service}\n";

	private async Task<ResolvedKit> LoadAsync(string profile, string spec)
	{
		var directory = Path.Combine(_dataDirectory, "bad-kit");
		Directory.CreateDirectory(directory);
		await File.WriteAllTextAsync(Path.Combine(directory, "agent-sandbox.yaml"), profile, TestContext.Current.CancellationToken);
		await File.WriteAllTextAsync(Path.Combine(directory, "spec.yaml"), spec, TestContext.Current.CancellationToken);
		return await EmbeddedKits.LoadAsync("bad-kit", directory, TestContext.Current.CancellationToken);
	}
}
