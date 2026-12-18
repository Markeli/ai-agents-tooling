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

/// <summary>A GitHub App's ids, saved by the setup per Keychain item of its key.</summary>
internal sealed record GitHubAppIds(string AppId, string InstallationId);

/// <summary>
/// Turns a kit's secrets into sbx secret bindings while its sandbox is created, asking the owner in the terminal for what
/// is missing: a Keychain item's value, or a whole GitHub App (its registration link, ID, private key and installation).
/// Secrets go to the Keychain, the Apps' ids to <c>~/.config/agent-sandbox/github-apps.json</c>.
/// </summary>
internal sealed class KitSetup(ISecretStore secrets, IPrompt prompt, GitHubAppToken github, TextWriter output)
{
	private const int InstallAttempts = 3;

	/// <summary>The bindings of <paramref name="kit"/>'s secrets, after setting up what is missing.</summary>
	/// <param name="toolPath">The absolute path of agent-sandbox, which sbx runs to mint GitHub App tokens.</param>
	/// <param name="configFile">Where the Apps' ids are saved.</param>
	public async Task<IReadOnlyList<SecretBinding>> EnsureAsync(
		ResolvedKit kit, string toolPath, string configFile, CancellationToken cancellationToken)
	{
		var bindings = new List<SecretBinding>();
		foreach (var secret in kit.Profile.Secrets)
		{
			bindings.Add(secret.Type switch
			{
				KitSecretType.Keychain => await EnsureKeychainAsync(secret, cancellationToken),
				_ => await EnsureGitHubAppAsync(secret, toolPath, configFile, cancellationToken),
			});
		}

		return bindings;
	}

	private async Task<SecretBinding> EnsureKeychainAsync(KitSecret secret, CancellationToken cancellationToken)
	{
		if (!await secrets.ContainsAsync(secret.Item, cancellationToken))
		{
			RequireTerminal(secret);
			await output.WriteLineAsync(secret.Prompt);
			await secrets.StoreAsync(secret.Item, prompt.AskSecret($"Value for {secret.Item}"), cancellationToken);
			await output.WriteLineAsync($"agent-sandbox: stored in the Keychain item {secret.Item}");
		}

		return new SecretBinding(secret.Service, secret.Item, Refresh: secret.Refresh);
	}

	private async Task<SecretBinding> EnsureGitHubAppAsync(
		KitSecret secret, string toolPath, string configFile, CancellationToken cancellationToken)
	{
		var saved = await ReadConfigAsync(configFile, cancellationToken);
		var ids = saved.GetValueOrDefault(secret.Item);
		var hasKey = await secrets.ContainsAsync(secret.Item, cancellationToken);
		if (ids is null || !hasKey)
		{
			RequireTerminal(secret);
			var appId = ids?.AppId ?? await AskAppIdAsync(secret);
			if (!hasKey)
			{
				await StoreKeyAsync(secret.Item, cancellationToken);
			}

			ids = new GitHubAppIds(appId, ids?.InstallationId ?? await FindInstallationAsync(appId, secret.Item, cancellationToken));
			saved[secret.Item] = ids;
			await WriteConfigAsync(configFile, saved, cancellationToken);
		}

		return new SecretBinding(
			secret.Service,
			secret.Item,
			$"{Quote(toolPath)} github-app-token --app-id {ids.AppId} --installation-id {ids.InstallationId} "
			+ $"--key-item {secret.Item}",
			secret.Refresh);
	}

	private async Task<string> AskAppIdAsync(KitSecret secret)
	{
		await output.WriteLineAsync(
			$"""
			{secret.Prompt} Create the GitHub App with its settings filled in:

			  {secret.App!.RegistrationUrl}

			On the App's page note the App ID and generate a private key (a .pem file downloads).
			""");
		return AskNumber("App ID");
	}

	private async Task StoreKeyAsync(string item, CancellationToken cancellationToken)
	{
		var path = ExpandHome(prompt.Ask("Path to the App's private key (.pem)"));
		var pem = await File.ReadAllTextAsync(path, cancellationToken);
		using (GitHubAppToken.ParseKey(pem, path))
		{
		}

		// base64: security -w prints a value with line breaks as hex
		await secrets.StoreAsync(item, Convert.ToBase64String(Encoding.UTF8.GetBytes(pem)), cancellationToken);
		await output.WriteLineAsync($"agent-sandbox: the key is in the Keychain item {item}");
		if (prompt.Confirm($"Delete {path} now that the Keychain has it?"))
		{
			File.Delete(path);
		}
	}

	private async Task<string> FindInstallationAsync(string appId, string item, CancellationToken cancellationToken)
	{
		var value = await secrets.ReadAsync(item, cancellationToken)
			?? throw new LauncherException($"keychain item {item} not found");
		using var key = GitHubAppToken.ParseKey(Encoding.UTF8.GetString(Convert.FromBase64String(value)), item);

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
						$"The App isn't installed yet. Install it on the repositories it should see at "
						+ $"https://github.com/apps/{slug}/installations/new, then press Enter");
					break;
				default:
					throw new LauncherException($"app {appId} has no installation; install it and run agent-sandbox again");
			}
		}
	}

	private string AskNumber(string question)
	{
		var answer = prompt.Ask(question);
		return answer.Length > 0 && answer.All(char.IsAsciiDigit)
			? answer
			: throw new LauncherException($"{question} must be a number, got '{answer}'");
	}

	private void RequireTerminal(KitSecret secret)
	{
		if (!prompt.IsInteractive)
		{
			throw new LauncherException(
				$"{secret.Service} secret {secret.Item} isn't set up: run agent-sandbox in a terminal, which asks for it");
		}
	}

	private static string ExpandHome(string path) =>
		path.StartsWith("~/", StringComparison.Ordinal)
			? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..])
			: path;

	private static string Quote(string value) => $"'{value.Replace("'", "'\\''")}'";

	private static async Task<Dictionary<string, GitHubAppIds>> ReadConfigAsync(string file, CancellationToken cancellationToken)
	{
		Dictionary<string, GitHubAppIds>? config;
		try
		{
			await using var stream = File.OpenRead(file);
			config = await JsonSerializer.DeserializeAsync<Dictionary<string, GitHubAppIds>>(stream, cancellationToken: cancellationToken);
		}
		catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
		{
			return [];
		}
		catch (JsonException)
		{
			throw new LauncherException($"{file} isn't valid JSON; fix or delete it");
		}

		// The ids end up in the command sbx runs through a shell
		return config is not null && config.Values.All(ids => IsNumber(ids?.AppId) && IsNumber(ids?.InstallationId))
			? config
			: throw new LauncherException($"{file} holds ids that aren't numbers");
	}

	private static async Task WriteConfigAsync(
		string file, Dictionary<string, GitHubAppIds> config, CancellationToken cancellationToken)
	{
		Directory.CreateDirectory(Path.GetDirectoryName(file)!);
		await File.WriteAllTextAsync(file, JsonSerializer.Serialize(config) + "\n", cancellationToken);
	}

	private static bool IsNumber(string? value) => value is { Length: > 0 } && value.All(char.IsAsciiDigit);
}
