using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace AgentSandbox.Tests;

public sealed class ReviewerSetupTests : IDisposable
{
	private readonly string _root = Directory.CreateTempSubdirectory("agent-sandbox-setup-tests-").FullName;
	private readonly RSA _key = RSA.Create(2048);
	private readonly FakeSecretStore _secrets = new();
	private readonly StubHttpHandler _github = new();
	private readonly StringWriter _output = new();
	private readonly Dictionary<string, string> _environment = [];

	private string Pem => Path.Combine(_root, "app.pem");

	private ReviewerSettings Settings => new(
		Path.Combine(_root, "home"),
		Path.Combine(_root, "data"),
		Path.Combine(_root, "config"),
		"/tools/agent-sandbox",
		new LauncherSettings("/s", "/k", "image", _ => Task.FromResult("/kit")),
		_ => Task.FromResult("/kit"),
		name => _environment.GetValueOrDefault(name));

	[Fact]
	public async Task Asks_for_everything_missing_stores_the_secrets_and_saves_the_ids()
	{
		await File.WriteAllTextAsync(Pem, _key.ExportRSAPrivateKeyPem(), TestContext.Current.CancellationToken);
		_github.Respond("GET /app/installations", HttpStatusCode.OK, """[{"id": 456, "account": {"login": "Markeli"}}]""");
		var prompt = new FakePrompt(true, "123", Pem, "y", "glpat-secret");

		(await EnsureAsync(prompt)).Should().Be(("123", "456"));

		prompt.Questions.Should().Equal(
			"App ID", "Path to the App's private key (.pem)", $"Delete {Pem} now that the Keychain has it?", "Service account token");
		Encoding.UTF8.GetString(Convert.FromBase64String(_secrets.Values[Reviewer.GitHubKeyItem]))
			.Should().Be(_key.ExportRSAPrivateKeyPem());
		_secrets.Values[Reviewer.GitLabItem].Should().Be("glpat-secret");
		File.Exists(Pem).Should().BeFalse();
		(await File.ReadAllTextAsync(Settings.ConfigFile, TestContext.Current.CancellationToken))
			.Should().Be("""{"AppId":"123","InstallationId":"456"}""" + "\n");
		_output.ToString().Should().Contain(
			"https://github.com/settings/apps/new?name=markeli-reviewer&url=https://github.com/Markeli/ai-agents-tooling"
			+ "&public=false&webhook_active=false&pull_requests=write&contents=read&issues=read&checks=read")
			.And.Contain("the App is installed for Markeli (installation 456)")
			.And.NotContain("glpat-secret");
	}

	[Fact]
	public async Task Asks_nothing_when_everything_is_in_place()
	{
		await StoreKeyAsync();
		_secrets.Items.Add(Reviewer.GitLabItem);
		await WriteConfigAsync("""{"AppId":"123","InstallationId":"456"}""");
		var prompt = new FakePrompt(interactive: false);

		(await EnsureAsync(prompt)).Should().Be(("123", "456"));

		prompt.Questions.Should().BeEmpty();
		_github.Requests.Should().BeEmpty();
	}

	[Fact]
	public async Task Environment_variables_win_over_the_config()
	{
		await StoreKeyAsync();
		_secrets.Items.Add(Reviewer.GitLabItem);
		await WriteConfigAsync("""{"AppId":"1","InstallationId":"2"}""");
		_environment[Reviewer.AppIdVariable] = "7";
		_environment[Reviewer.InstallationIdVariable] = "8";

		(await EnsureAsync(new FakePrompt(interactive: false))).Should().Be(("7", "8"));
	}

	[Fact]
	public async Task Lets_the_owner_choose_between_installations()
	{
		await StoreKeyAsync();
		_secrets.Items.Add(Reviewer.GitLabItem);
		await WriteConfigAsync("""{"AppId":"123","InstallationId":null}""");
		_github.Respond(
			"GET /app/installations",
			HttpStatusCode.OK,
			"""[{"id": 1, "account": {"login": "Markeli"}}, {"id": 2, "account": {"login": "curiosus-dev"}}]""");

		(await EnsureAsync(new FakePrompt(true, "2"))).Should().Be(("123", "2"));

		_output.ToString().Should().Contain("  1. Markeli (installation 1)\n  2. curiosus-dev (installation 2)\n");
	}

	[Fact]
	public async Task Waits_for_the_owner_to_install_the_app()
	{
		await StoreKeyAsync();
		_secrets.Items.Add(Reviewer.GitLabItem);
		await WriteConfigAsync("""{"AppId":"123","InstallationId":null}""");
		_github
			.Respond("GET /app/installations", HttpStatusCode.OK, "[]")
			.Respond("GET /app/installations", HttpStatusCode.OK, """[{"id": 9, "account": {"login": "Markeli"}}]""")
			.Respond("GET /app", HttpStatusCode.OK, """{"slug": "markeli-reviewer"}""");
		var prompt = new FakePrompt(true, "");

		(await EnsureAsync(prompt)).Should().Be(("123", "9"));

		prompt.Questions.Single().Should().Contain("https://github.com/apps/markeli-reviewer/installations/new");
	}

	[Fact]
	public async Task Refuses_a_file_that_is_not_a_private_key_and_stores_nothing()
	{
		await File.WriteAllTextAsync(Pem, "not a key", TestContext.Current.CancellationToken);
		await WriteConfigAsync("""{"AppId":"123","InstallationId":"456"}""");

		var act = () => EnsureAsync(new FakePrompt(true, Pem));

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().Be(
			$"{Pem} isn't the App's private key (an RSA .pem file)");
		_secrets.Items.Should().BeEmpty();
		File.Exists(Pem).Should().BeTrue();
	}

	[Fact]
	public async Task Keeps_the_key_file_unless_the_owner_agrees()
	{
		await File.WriteAllTextAsync(Pem, _key.ExportRSAPrivateKeyPem(), TestContext.Current.CancellationToken);
		_secrets.Items.Add(Reviewer.GitLabItem);
		await WriteConfigAsync("""{"AppId":"123","InstallationId":"456"}""");

		await EnsureAsync(new FakePrompt(true, Pem, "n"));

		File.Exists(Pem).Should().BeTrue();
		_secrets.Items.Should().Contain(Reviewer.GitHubKeyItem);
	}

	[Fact]
	public async Task Without_a_terminal_names_what_is_missing()
	{
		await WriteConfigAsync("""{"AppId":"123","InstallationId":"456"}""");
		await StoreKeyAsync();

		var act = () => EnsureAsync(new FakePrompt(interactive: false));

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().Be(
			"keychain item agent/reviewer-gitlab is missing: run agent-sandbox reviewer start in a terminal, which asks for "
			+ "it (docs/specs/2026-12-18-reviewer-bot.md, Appendix)");
	}

	[Fact]
	public async Task Refuses_a_config_with_ids_that_are_not_numbers()
	{
		await WriteConfigAsync("""{"AppId":"1;rm","InstallationId":"2"}""");

		var act = () => EnsureAsync(new FakePrompt(interactive: false));

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().Be($"{Settings.ConfigFile} holds ids that aren't numbers");
	}

	public void Dispose()
	{
		_key.Dispose();
		_github.Dispose();
		Directory.Delete(_root, recursive: true);
	}

	private Task<(string, string)> EnsureAsync(IPrompt prompt) =>
		new ReviewerSetup(_secrets, prompt, new GitHubAppToken(_secrets, _github, TimeProvider.System, _output), _output)
			.EnsureAsync(Settings, TestContext.Current.CancellationToken);

	private Task StoreKeyAsync() =>
		_secrets.StoreAsync(
			Reviewer.GitHubKeyItem,
			Convert.ToBase64String(Encoding.UTF8.GetBytes(_key.ExportRSAPrivateKeyPem())),
			TestContext.Current.CancellationToken);

	private async Task WriteConfigAsync(string json)
	{
		Directory.CreateDirectory(Path.GetDirectoryName(Settings.ConfigFile)!);
		await File.WriteAllTextAsync(Settings.ConfigFile, json, TestContext.Current.CancellationToken);
	}
}
