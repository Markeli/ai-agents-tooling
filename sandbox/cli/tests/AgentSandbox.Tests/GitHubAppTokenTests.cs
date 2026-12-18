using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentSandbox.Tests;

public sealed class GitHubAppTokenTests : IDisposable
{
	private static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

	private readonly RSA _key = RSA.Create(2048);
	private readonly FakeSecretStore _secrets = new();
	private readonly StubHandler _handler = new();
	private readonly StringWriter _output = new();

	public GitHubAppTokenTests() =>
		_secrets.Values["agent/app"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(_key.ExportRSAPrivateKeyPem()));

	[Fact]
	public async Task Prints_the_installation_token_and_nothing_else()
	{
		_handler.Respond(HttpStatusCode.Created, """{"token": "ghs_abc", "expires_at": "2026-12-18T13:00:00Z"}""");

		(await RunAsync()).Should().Be(0);

		_output.ToString().Should().Be("ghs_abc\n");
	}

	[Fact]
	public async Task Asks_for_the_installation_token_with_only_the_reviewers_permissions()
	{
		_handler.Respond(HttpStatusCode.Created, """{"token": "ghs_abc"}""");

		await RunAsync();

		var request = _handler.Requests.Single();
		request.Method.Should().Be(HttpMethod.Post);
		request.Uri.Should().Be("https://api.github.com/app/installations/456/access_tokens");
		request.Headers["Accept"].Should().Be("application/vnd.github+json");
		request.Headers["X-GitHub-Api-Version"].Should().Be("2022-11-28");
		request.Headers["User-Agent"].Should().StartWith("agent-sandbox/");
		JsonDocument.Parse(request.Body).RootElement.GetProperty("permissions").EnumerateObject()
			.Select(p => $"{p.Name}={p.Value.GetString()}")
			.Should().BeEquivalentTo("pull_requests=write", "contents=read", "issues=read", "checks=read", "metadata=read");
	}

	[Fact]
	public async Task Signs_a_jwt_for_the_app_that_github_accepts()
	{
		_handler.Respond(HttpStatusCode.Created, """{"token": "ghs_abc"}""");

		await RunAsync();

		var authorization = _handler.Requests.Single().Headers["Authorization"];
		authorization.Should().StartWith("Bearer ");
		var parts = authorization["Bearer ".Length..].Split('.');
		parts.Should().HaveCount(3);
		Json(parts[0]).GetProperty("alg").GetString().Should().Be("RS256");
		var payload = Json(parts[1]);
		payload.GetProperty("iss").GetString().Should().Be("123");
		payload.GetProperty("iat").GetInt64().Should().Be(Now.AddSeconds(-60).ToUnixTimeSeconds());
		payload.GetProperty("exp").GetInt64().Should().Be(Now.AddMinutes(9).ToUnixTimeSeconds());
		_key.VerifyData(
			Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), FromBase64Url(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
			.Should().BeTrue();
	}

	[Fact]
	public async Task Reports_githubs_message_without_the_jwt()
	{
		_handler.Respond(HttpStatusCode.NotFound, """{"message": "Not Found", "documentation_url": "https://docs.github.com"}""");

		var act = () => RunAsync();

		var message = (await act.Should().ThrowAsync<LauncherException>()).Which.Message;
		message.Should().Be("GitHub refused an installation token for app 123, installation 456 (404): Not Found");
		_output.ToString().Should().BeEmpty();
	}

	[Fact]
	public async Task Reports_an_unreachable_github_as_a_message()
	{
		_handler.Throw(new HttpRequestException("Name or service not known (api.github.com:443)"));

		var act = () => RunAsync();

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().Be(
			"cannot reach GitHub for an installation token: Name or service not known (api.github.com:443)");
	}

	[Fact]
	public async Task Stops_when_the_key_item_is_missing()
	{
		var act = () => RunAsync(keyItem: "agent/none");

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().Be("keychain item agent/none not found");
		_handler.Requests.Should().BeEmpty();
	}

	[Theory]
	[InlineData("not base64!")]
	[InlineData("bm90IGEga2V5")]
	public async Task Explains_how_the_key_item_must_be_filled(string value)
	{
		_secrets.Values["agent/app"] = value;

		var act = () => RunAsync();

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().Be(
			"keychain item agent/app must hold the app's private key as base64 of the .pem file (base64 -i <file>.pem)");
	}

	[Theory]
	[InlineData("12a", "456")]
	[InlineData("123", "")]
	public async Task Takes_only_numeric_ids(string appId, string installationId)
	{
		var act = () => RunAsync(appId, installationId);

		(await act.Should().ThrowAsync<LauncherException>()).Which.Message.Should().Be("--app-id and --installation-id must be numbers");
	}

	public void Dispose()
	{
		_key.Dispose();
		_handler.Dispose();
	}

	private Task<int> RunAsync() => RunAsync("123", "456");

	private Task<int> RunAsync(string appId = "123", string installationId = "456", string keyItem = "agent/app") =>
		new GitHubAppToken(_secrets, _handler, new FixedTime(Now), _output)
			.RunAsync(new GitHubAppTokenOptions(appId, installationId, keyItem), TestContext.Current.CancellationToken);

	private static JsonElement Json(string base64Url) => JsonDocument.Parse(FromBase64Url(base64Url)).RootElement;

	private static byte[] FromBase64Url(string value)
	{
		var base64 = value.Replace('-', '+').Replace('_', '/');
		return Convert.FromBase64String(base64.PadRight(base64.Length + ((4 - (base64.Length % 4)) % 4), '='));
	}

	private sealed class FixedTime(DateTimeOffset now) : TimeProvider
	{
		public override DateTimeOffset GetUtcNow() => now;
	}

	private sealed class StubHandler : HttpMessageHandler
	{
		private (HttpStatusCode Status, string Body) _response = (HttpStatusCode.InternalServerError, "{}");

		public List<(HttpMethod Method, string Uri, Dictionary<string, string> Headers, string Body)> Requests { get; } = [];

		private Exception? _failure;

		public void Respond(HttpStatusCode status, string body) => _response = (status, body);

		public void Throw(Exception failure) => _failure = failure;

		protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			if (_failure is not null)
			{
				throw _failure;
			}

			var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(' ', h.Value));
			Requests.Add((
				request.Method,
				request.RequestUri!.ToString(),
				headers,
				request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken)));
			return new HttpResponseMessage(_response.Status) { Content = new StringContent(_response.Body) };
		}
	}
}
