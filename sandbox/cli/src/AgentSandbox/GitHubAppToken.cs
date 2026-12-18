using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentSandbox.Platform;

namespace AgentSandbox;

/// <summary>What <c>agent-sandbox github-app-token</c> is asked for.</summary>
internal sealed record GitHubAppTokenOptions(string AppId, string InstallationId, string KeyItem);

/// <summary>
/// Mints an installation token of a GitHub App from its private key in the Keychain, for <c>sbx secret set --command</c>
/// (docs/specs/2026-12-18-reviewer-bot.md, requirement 2). Prints the token and nothing else on stdout.
/// </summary>
internal sealed class GitHubAppToken(ISecretStore secrets, HttpMessageHandler handler, TimeProvider time, TextWriter output)
{
	private static readonly Uri Api = new("https://api.github.com/");

	// What reviewing needs and nothing more: no contents write, no merge
	private static readonly JsonObject Permissions = new()
	{
		["pull_requests"] = "write",
		["contents"] = "read",
		["issues"] = "read",
		["checks"] = "read",
		["metadata"] = "read",
	};

	public async Task<int> RunAsync(GitHubAppTokenOptions options, CancellationToken cancellationToken)
	{
		if (!IsNumber(options.AppId) || !IsNumber(options.InstallationId))
		{
			throw new LauncherException("--app-id and --installation-id must be numbers");
		}

		var jwt = CreateJwt(options.AppId, await ReadKeyAsync(options.KeyItem, cancellationToken), time.GetUtcNow());

		using var client = new HttpClient(handler, disposeHandler: false) { BaseAddress = Api };
		using var request = new HttpRequestMessage(HttpMethod.Post, $"app/installations/{options.InstallationId}/access_tokens")
		{
			Content = new StringContent(
				new JsonObject { ["permissions"] = Permissions.DeepClone() }.ToJsonString(), Encoding.UTF8, "application/json"),
		};
		request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
		request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
		request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
		request.Headers.UserAgent.Add(new ProductInfoHeaderValue("agent-sandbox", EmbeddedKits.ToolVersion));

		HttpResponseMessage response;
		try
		{
			response = await client.SendAsync(request, cancellationToken);
		}
		catch (Exception e) when (e is HttpRequestException || (e is TaskCanceledException && !cancellationToken.IsCancellationRequested))
		{
			throw new LauncherException($"cannot reach GitHub for an installation token: {e.Message}");
		}

		using var _ = response;
		var body = await response.Content.ReadAsStringAsync(cancellationToken);
		if (!response.IsSuccessStatusCode)
		{
			// GitHub's message only: never the key or the JWT
			throw new LauncherException(
				$"GitHub refused an installation token for app {options.AppId}, installation {options.InstallationId} "
				+ $"({(int)response.StatusCode}): {Message(body)}");
		}

		var token = Field(body, "token")
			?? throw new LauncherException("GitHub's answer has no installation token");
		await output.WriteLineAsync(token);
		return 0;
	}

	/// <summary>An RS256 JWT for the app: issued a minute ago against clock skew, valid for nine minutes from now.</summary>
	internal static string CreateJwt(string appId, RSA key, DateTimeOffset now)
	{
		var header = Base64Url("""{"alg":"RS256","typ":"JWT"}"""u8);
		var payload = Base64Url(Encoding.UTF8.GetBytes(new JsonObject
		{
			["iat"] = now.AddSeconds(-60).ToUnixTimeSeconds(),
			["exp"] = now.AddMinutes(9).ToUnixTimeSeconds(),
			["iss"] = appId,
		}.ToJsonString()));
		var signature = key.SignData(
			Encoding.ASCII.GetBytes($"{header}.{payload}"), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
		return $"{header}.{payload}.{Base64Url(signature)}";
	}

	// The item holds the PEM file base64-encoded: security -w prints a value with line breaks as hex
	private async Task<RSA> ReadKeyAsync(string item, CancellationToken cancellationToken)
	{
		var value = await secrets.ReadAsync(item, cancellationToken)
			?? throw new LauncherException($"keychain item {item} not found");
		var key = RSA.Create();
		try
		{
			key.ImportFromPem(Encoding.UTF8.GetString(Convert.FromBase64String(value.Trim())));
			return key;
		}
		catch (Exception e) when (e is FormatException or ArgumentException or CryptographicException)
		{
			key.Dispose();
			throw new LauncherException(
				$"keychain item {item} must hold the app's private key as base64 of the .pem file (base64 -i <file>.pem)");
		}
	}

	private static string Message(string body) => Field(body, "message") is { } message ? message : body.Trim();

	private static string? Field(string json, string name)
	{
		try
		{
			var node = JsonNode.Parse(json) is JsonObject root ? root[name] : null;
			return node?.GetValueKind() == JsonValueKind.String ? node.GetValue<string>() : null;
		}
		catch (JsonException)
		{
			return null;
		}
	}

	private static bool IsNumber(string value) => value.Length > 0 && value.All(char.IsAsciiDigit);

	private static string Base64Url(ReadOnlySpan<byte> bytes) =>
		Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
