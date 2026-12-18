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

		using var key = await ReadKeyAsync(options.KeyItem, cancellationToken);
		var (status, body) = await SendAsync(
			HttpMethod.Post,
			$"app/installations/{options.InstallationId}/access_tokens",
			CreateJwt(options.AppId, key, time.GetUtcNow()),
			new JsonObject { ["permissions"] = Permissions.DeepClone() },
			cancellationToken);
		if (status is < 200 or > 299)
		{
			// GitHub's message only: never the key or the JWT
			throw new LauncherException(
				$"GitHub refused an installation token for app {options.AppId}, installation {options.InstallationId} "
				+ $"({status}): {Message(body)}");
		}

		var token = Field(body, "token")
			?? throw new LauncherException("GitHub's answer has no installation token");
		await output.WriteLineAsync(token);
		return 0;
	}

	/// <summary>The App's installations as (id, account login), for the reviewer's setup.</summary>
	public async Task<IReadOnlyList<(string Id, string Account)>> InstallationsAsync(
		string appId, RSA key, CancellationToken cancellationToken)
	{
		var (status, body) = await SendAsync(
			HttpMethod.Get, "app/installations", CreateJwt(appId, key, time.GetUtcNow()), null, cancellationToken);
		if (status != 200 || JsonNode.Parse(body) is not JsonArray installations)
		{
			throw new LauncherException($"GitHub refused the installations of app {appId} ({status}): {Message(body)}");
		}

		return installations
			.Select(i => (Id: i?["id"]?.ToString() ?? string.Empty, Account: i?["account"]?["login"]?.ToString() ?? "?"))
			.Where(i => IsNumber(i.Id))
			.ToArray();
	}

	/// <summary>The App's slug, which names its pages on github.com.</summary>
	public async Task<string> SlugAsync(string appId, RSA key, CancellationToken cancellationToken)
	{
		var (status, body) = await SendAsync(
			HttpMethod.Get, "app", CreateJwt(appId, key, time.GetUtcNow()), null, cancellationToken);
		return status == 200 && Field(body, "slug") is { } slug
			? slug
			: throw new LauncherException($"GitHub refused app {appId} ({status}): {Message(body)}");
	}

	/// <summary>Reads a private key from the text of a .pem file.</summary>
	/// <exception cref="LauncherException">The text isn't an RSA private key.</exception>
	public static RSA ParseKey(string pem, string source)
	{
		var key = RSA.Create();
		try
		{
			key.ImportFromPem(pem);
			return key;
		}
		catch (Exception e) when (e is ArgumentException or CryptographicException)
		{
			key.Dispose();
			throw new LauncherException($"{source} isn't the App's private key (an RSA .pem file)");
		}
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

	private async Task<(int Status, string Body)> SendAsync(
		HttpMethod method, string path, string jwt, JsonObject? content, CancellationToken cancellationToken)
	{
		using var client = new HttpClient(handler, disposeHandler: false) { BaseAddress = Api };
		using var request = new HttpRequestMessage(method, path);
		if (content is not null)
		{
			request.Content = new StringContent(content.ToJsonString(), Encoding.UTF8, "application/json");
		}

		request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
		request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
		request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
		request.Headers.UserAgent.Add(new ProductInfoHeaderValue("agent-sandbox", EmbeddedKits.ToolVersion));

		try
		{
			using var response = await client.SendAsync(request, cancellationToken);
			return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(cancellationToken));
		}
		catch (Exception e) when (e is HttpRequestException || (e is TaskCanceledException && !cancellationToken.IsCancellationRequested))
		{
			throw new LauncherException($"cannot reach GitHub: {e.Message}");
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
