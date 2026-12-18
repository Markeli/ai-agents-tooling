using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace AgentSandbox.Tests;

public sealed class KitSetupTests : IDisposable
{
	private const string KeyItem = "agent/app";
	private const string Tool = "/tools/agent-sandbox";

	private static readonly KitSecret AppSecret = new(
		"github",
		KitSecretType.GitHubApp,
		KeyItem,
		"The reviewer posts as an App.",
		"50m",
		new KitGitHubApp("markeli-reviewer", "https://github.com/Markeli/x", new Dictionary<string, string> { ["pull_requests"] = "write" }));

	private static readonly KitSecret TokenSecret = new("gitlab", KitSecretType.Keychain, "agent/token", "A service account token.");

	private readonly string _root = Directory.CreateTempSubdirectory("agent-sandbox-setup-tests-").FullName;
	private readonly RSA _key = RSA.Create(2048);
	private readonly FakeSecretStore _secrets = new();
	private readonly StubHttpHandler _github = new();
	private readonly StringWriter _output = new();

	private string Pem => Path.Combine(_root, "app.pem");

	private string Config => Path.Combine(_root, "config", "github-apps.json");

	[Fact]
	public async Task Asks_for_everything_missing_stores_the_secrets_and_saves_the_apps_ids()
	{
		await File.WriteAllTextAsync(Pem, _key.ExportRSAPrivateKeyPem(), TestContext.Current.CancellationToken);
		_github.Respond("GET /app/installations", HttpStatusCode.OK, """[{"id": 456, "account": {"login": "Markeli"}}]""");
		var prompt = new FakePrompt(true, "123", Pem, "y", "glpat-secret");

		var bindings = await EnsureAsync(prompt, AppSecret, TokenSecret);

		bindings.Should().Equal(
			new SecretBinding("github", KeyItem, $"'{Tool}' github-app-token --app-id 123 --installation-id 456 --key-item {KeyItem}", "50m"),
			new SecretBinding("gitlab", "agent/token"));
		prompt.Questions.Should().Equal(
			"App ID", "Path to the App's private key (.pem)", $"Delete {Pem} now that the Keychain has it?", "Value for agent/token");
		Encoding.UTF8.GetString(Convert.FromBase64String(_secrets.Values[KeyItem])).Should().Be(_key.ExportRSAPrivateKeyPem());
		_secrets.Values["agent/token"].Should().Be("glpat-secret");
		File.Exists(Pem).Should().BeFalse();
		(await File.ReadAllTextAsync(Config, TestContext.Current.CancellationToken))
			.Should().Be("""{"agent/app":{"AppId":"123","InstallationId":"456"}}""" + "\n");
		_output.ToString().Should()
			.Contain("The reviewer posts as an App.")
			.And.Contain(
				"https://github.com/settings/apps/new?name=markeli-reviewer&url=https%3A%2F%2Fgithub.com%2FMarkeli%2Fx"
				+ "&public=false&webhook_active=false&pull_requests=write")
			.And.Contain("A service account token.")
			.And.Contain("the App is installed for Markeli (installation 456)")
			.And.NotContain("glpat-secret");
	}

	[Fact]
	public async Task Asks_nothing_when_everything_is_in_place()
	{
		await StoreKeyAsync();
		_secrets.Items.Add("agent/token");
		await WriteConfigAsync("""{"agent/app":{"AppId":"123","InstallationId":"456"}}""");
		var prompt = new FakePrompt(interactive: false);

		(await EnsureAsync(prompt, AppSecret, TokenSecret)).Should().HaveCount(2);

		prompt.Questions.Should().BeEmpty();
		_github.Requests.Should().BeEmpty();
	}

	[Fact]
	public async Task Lets_the_owner_choose_between_installations()
	{
		await File.WriteAllTextAsync(Pem, _key.ExportRSAPrivateKeyPem(), TestContext.Current.CancellationToken);
		_github.Respond(
			"GET /app/installations",
			HttpStatusCode.OK,
			"""[{"id": 1, "account": {"login": "Markeli"}}, {"id": 2, "account": {"login": "curiosus-dev"}}]""");

		var bindings = await EnsureAsync(new FakePrompt(true, "123", Pem, "n", "2"), AppSecret);

		bindings.Single().Command.Should().Contain("--installation-id 2");
		_output.ToString().Should().Contain("  1. Markeli (installation 1)\n  2. curiosus-dev (installation 2)\n");
	}

	[Fact]
	public async Task Waits_for_the_owner_to_install_the_app()
	{
		await File.WriteAllTextAsync(Pem, _key.ExportRSAPrivateKeyPem(), TestContext.Current.CancellationToken);
		_github
			.Respond("GET /app/installations", HttpStatusCode.OK, "[]")
			.Respond("GET /app/installations", HttpStatusCode.OK, """[{"id": 9, "account": {"login": "Markeli"}}]""")
			.Respond("GET /app", HttpStatusCode.OK, """{"slug": "markeli-reviewer"}""");
		var prompt = new FakePrompt(true, "123", Pem, "n", "");

		(await EnsureAsync(prompt, AppSecret)).Single().Command.Should().Contain("--installation-id 9");

		prompt.Questions.Last().Should().Contain("https://github.com/apps/markeli-reviewer/installations/new");
	}

	[Fact]
	public async Task Refuses_a_file_that_is_not_a_private_key_and_stores_nothing()
	{
		await File.WriteAllTextAsync(Pem, "not a key", TestContext.Current.CancellationToken);

		var act = () => EnsureAsync(new FakePrompt(true, "123", Pem), AppSecret);

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().Be($"{Pem} isn't the App's private key (an RSA .pem file)");
		_secrets.Items.Should().BeEmpty();
		File.Exists(Pem).Should().BeTrue();
		File.Exists(Config).Should().BeFalse();
	}

	[Fact]
	public async Task Without_a_terminal_names_what_is_missing()
	{
		var act = () => EnsureAsync(new FakePrompt(interactive: false), TokenSecret);

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().Be(
			"gitlab secret agent/token isn't set up: run agent-sandbox in a terminal, which asks for it");
	}

	[Fact]
	public async Task Refuses_saved_ids_that_are_not_numbers()
	{
		await StoreKeyAsync();
		await WriteConfigAsync("""{"agent/app":{"AppId":"1;rm","InstallationId":"2"}}""");

		var act = () => EnsureAsync(new FakePrompt(interactive: false), AppSecret);

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().Be($"{Config} holds ids that aren't numbers");
	}

	public void Dispose()
	{
		_key.Dispose();
		_github.Dispose();
		Directory.Delete(_root, recursive: true);
	}

	private Task<IReadOnlyList<SecretBinding>> EnsureAsync(IPrompt prompt, params KitSecret[] secrets) =>
		new KitSetup(_secrets, prompt, new GitHubAppToken(_secrets, _github, TimeProvider.System, _output), _output)
			.EnsureAsync(new ResolvedKit("kit", new KitProfile(secrets), null), Tool, Config, TestContext.Current.CancellationToken);

	private Task StoreKeyAsync() =>
		_secrets.StoreAsync(KeyItem, Convert.ToBase64String(Encoding.UTF8.GetBytes(_key.ExportRSAPrivateKeyPem())), TestContext.Current.CancellationToken);

	private async Task WriteConfigAsync(string json)
	{
		Directory.CreateDirectory(Path.GetDirectoryName(Config)!);
		await File.WriteAllTextAsync(Config, json, TestContext.Current.CancellationToken);
	}
}
