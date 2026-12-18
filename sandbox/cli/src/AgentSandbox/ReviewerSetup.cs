using System.Text;
using System.Text.Json;
using AgentSandbox.Platform;

namespace AgentSandbox;

/// <summary>Questions to the owner in the terminal.</summary>
internal interface IPrompt
{
	/// <summary>Whether someone can answer: a terminal, not launchd or a script.</summary>
	bool IsInteractive { get; }

	/// <summary>A line, trimmed.</summary>
	string Ask(string question);

	/// <summary>A line that isn't echoed, trimmed.</summary>
	string AskSecret(string question);

	/// <summary>Yes or no; no unless the answer starts with y.</summary>
	bool Confirm(string question);
}

/// <summary>The App's ids saved by the setup, so that neither the owner nor launchd needs environment variables.</summary>
internal sealed record ReviewerConfig(string? AppId, string? InstallationId);

/// <summary>
/// Makes sure the reviewer has its GitHub App and GitLab service account before its sandbox is created: what is missing is
/// asked for in the terminal, stored in the Keychain or the config file, and never asked again
/// (docs/specs/2026-12-18-reviewer-bot.md, Appendix).
/// </summary>
internal sealed class ReviewerSetup(ISecretStore secrets, IPrompt prompt, GitHubAppToken github, TextWriter output)
{
	private const string Appendix = "docs/specs/2026-12-18-reviewer-bot.md, Appendix";

	// Registering an App with URL parameters fills in its permissions: those of GitHubAppToken, no webhook
	private const string NewAppUrl =
		"https://github.com/settings/apps/new?name=markeli-reviewer&url=https://github.com/Markeli/ai-agents-tooling"
		+ "&public=false&webhook_active=false&pull_requests=write&contents=read&issues=read&checks=read";

	private const int InstallAttempts = 3;

	/// <summary>The App's ids: environment variables first, then the config file, then the owner.</summary>
	public async Task<(string AppId, string InstallationId)> EnsureAsync(ReviewerSettings settings, CancellationToken cancellationToken)
	{
		var config = await ReadConfigAsync(settings, cancellationToken);
		var appId = Number(settings, Reviewer.AppIdVariable) ?? config.AppId ?? await AskAppIdAsync();
		await EnsureKeyAsync(cancellationToken);
		var installationId = Number(settings, Reviewer.InstallationIdVariable)
			?? config.InstallationId
			?? await FindInstallationAsync(appId, cancellationToken);
		await EnsureGitLabTokenAsync(cancellationToken);

		if (config != new ReviewerConfig(appId, installationId))
		{
			await WriteConfigAsync(settings, new ReviewerConfig(appId, installationId), cancellationToken);
		}

		return (appId, installationId);
	}

	private async Task<string> AskAppIdAsync()
	{
		RequireTerminal("the reviewer's GitHub App ID");
		await output.WriteLineAsync(
			$"""
			The reviewer posts as a GitHub App of its own ({Appendix}). Create it with its permissions filled in:

			  {NewAppUrl}

			On the App's page note the App ID and generate a private key (a .pem file downloads).
			""");
		return AskNumber("App ID");
	}

	private async Task EnsureKeyAsync(CancellationToken cancellationToken)
	{
		if (await secrets.ContainsAsync(Reviewer.GitHubKeyItem, cancellationToken))
		{
			return;
		}

		RequireTerminal($"keychain item {Reviewer.GitHubKeyItem}");
		var path = ExpandHome(prompt.Ask("Path to the App's private key (.pem)"));
		var pem = await File.ReadAllTextAsync(path, cancellationToken);
		using (GitHubAppToken.ParseKey(pem, path))
		{
		}

		// base64: security -w prints a value with line breaks as hex
		await secrets.StoreAsync(Reviewer.GitHubKeyItem, Convert.ToBase64String(Encoding.UTF8.GetBytes(pem)), cancellationToken);
		await output.WriteLineAsync($"agent-sandbox: the key is in the Keychain item {Reviewer.GitHubKeyItem}");
		if (prompt.Confirm($"Delete {path} now that the Keychain has it?"))
		{
			File.Delete(path);
		}
	}

	private async Task<string> FindInstallationAsync(string appId, CancellationToken cancellationToken)
	{
		RequireTerminal("the App's installation ID");
		var value = await secrets.ReadAsync(Reviewer.GitHubKeyItem, cancellationToken)
			?? throw new LauncherException($"keychain item {Reviewer.GitHubKeyItem} not found");
		using var key = GitHubAppToken.ParseKey(Encoding.UTF8.GetString(Convert.FromBase64String(value)), Reviewer.GitHubKeyItem);

		for (var attempt = 1; ; attempt++)
		{
			var installations = await github.InstallationsAsync(appId, key, cancellationToken);
			switch (installations.Count)
			{
				case 1:
					await output.WriteLineAsync(
						$"agent-sandbox: the App is installed for {installations[0].Account} (installation {installations[0].Id})");
					return installations[0].Id;
				case > 1:
					for (var i = 0; i < installations.Count; i++)
					{
						await output.WriteLineAsync($"  {i + 1}. {installations[i].Account} (installation {installations[i].Id})");
					}

					var choice = AskNumber("Which installation");
					return int.TryParse(choice, out var n) && n >= 1 && n <= installations.Count
						? installations[n - 1].Id
						: throw new LauncherException($"no installation number {choice}");
				case 0 when attempt < InstallAttempts:
					var slug = await github.SlugAsync(appId, key, cancellationToken);
					prompt.Ask(
						$"The App isn't installed yet. Install it on the repositories to review at "
						+ $"https://github.com/apps/{slug}/installations/new, then press Enter");
					break;
				default:
					throw new LauncherException($"app {appId} has no installation; install it and run reviewer start again");
			}
		}
	}

	private async Task EnsureGitLabTokenAsync(CancellationToken cancellationToken)
	{
		if (await secrets.ContainsAsync(Reviewer.GitLabItem, cancellationToken))
		{
			return;
		}

		RequireTerminal($"keychain item {Reviewer.GitLabItem}");
		await output.WriteLineAsync(
			$"The reviewer posts on GitLab as a service account: Developer role in the projects to review, a personal access "
			+ $"token with the api scope ({Appendix}).");
		var token = prompt.AskSecret("Service account token");
		await secrets.StoreAsync(Reviewer.GitLabItem, token, cancellationToken);
		await output.WriteLineAsync($"agent-sandbox: the token is in the Keychain item {Reviewer.GitLabItem}");
	}

	private string AskNumber(string question)
	{
		var answer = prompt.Ask(question);
		return answer.Length > 0 && answer.All(char.IsAsciiDigit)
			? answer
			: throw new LauncherException($"{question} must be a number, got '{answer}'");
	}

	private void RequireTerminal(string missing)
	{
		if (!prompt.IsInteractive)
		{
			throw new LauncherException(
				$"{missing} is missing: run agent-sandbox reviewer start in a terminal, which asks for it ({Appendix})");
		}
	}

	private static string? Number(ReviewerSettings settings, string variable) =>
		settings.GetEnvironmentVariable(variable) switch
		{
			null => null,
			var value when value.All(char.IsAsciiDigit) => value,
			var value => throw new LauncherException($"{variable} must be a number, got '{value}'"),
		};

	private static string ExpandHome(string path) =>
		path.StartsWith("~/", StringComparison.Ordinal)
			? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..])
			: path;

	private static async Task<ReviewerConfig> ReadConfigAsync(ReviewerSettings settings, CancellationToken cancellationToken)
	{
		try
		{
			await using var stream = File.OpenRead(settings.ConfigFile);
			var config = await JsonSerializer.DeserializeAsync<ReviewerConfig>(stream, cancellationToken: cancellationToken);
			return config is { AppId: var appId, InstallationId: var installationId }
				&& (appId ?? "0").All(char.IsAsciiDigit) && (installationId ?? "0").All(char.IsAsciiDigit)
				? config
				: throw new LauncherException($"{settings.ConfigFile} holds ids that aren't numbers");
		}
		catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
		{
			return new ReviewerConfig(null, null);
		}
		catch (JsonException)
		{
			throw new LauncherException($"{settings.ConfigFile} isn't valid JSON; fix or delete it");
		}
	}

	private static async Task WriteConfigAsync(ReviewerSettings settings, ReviewerConfig config, CancellationToken cancellationToken)
	{
		Directory.CreateDirectory(Path.GetDirectoryName(settings.ConfigFile)!);
		await File.WriteAllTextAsync(settings.ConfigFile, JsonSerializer.Serialize(config) + "\n", cancellationToken);
	}
}
