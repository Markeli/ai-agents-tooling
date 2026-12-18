using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentSandbox;

/// <summary>
/// What agent-sandbox needs to know about a kit beyond sbx's <c>spec.yaml</c>: <c>agent-sandbox.json</c> next to it.
/// sbx reads only <c>spec.yaml</c>.
/// </summary>
/// <param name="Secrets">The sandbox-scoped sbx secrets, asked for when missing while the sandbox is created.</param>
/// <param name="Name">The sandbox name when none is given.</param>
/// <param name="Workspace">The directory mounted directly when no path is given (<c>~/</c> is the home directory).</param>
/// <param name="ManagedSettings">
/// A file of the kit installed as <c>/etc/claude-code/managed-settings.d/50-&lt;kit&gt;.json</c> in the sandbox.
/// </param>
/// <param name="Schedule">What <c>agent-sandbox schedule start</c> runs by default.</param>
internal sealed record KitProfile(
	IReadOnlyList<KitSecret> Secrets,
	string? Name = null,
	string? Workspace = null,
	string? ManagedSettings = null,
	KitSchedule? Schedule = null)
{
	public const string FileName = "agent-sandbox.json";

	private static readonly JsonSerializerOptions Json = new()
	{
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
		RespectNullableAnnotations = true,
		RespectRequiredConstructorParameters = true,
	};

	/// <summary>Reads and checks a kit's <c>agent-sandbox.json</c>.</summary>
	/// <exception cref="LauncherException">The file is not a valid profile.</exception>
	public static KitProfile Parse(string json, string kit)
	{
		KitProfile? profile;
		try
		{
			profile = JsonSerializer.Deserialize<KitProfile>(json, Json);
		}
		catch (JsonException e)
		{
			throw new LauncherException($"{FileName} of kit {kit} is invalid: {e.Message}");
		}

		if (profile is null)
		{
			throw new LauncherException($"{FileName} of kit {kit} is empty");
		}

		foreach (var secret in profile.Secrets)
		{
			if (secret.Type == KitSecretType.GitHubApp && secret.App is null)
			{
				throw new LauncherException($"{FileName} of kit {kit}: secret {secret.Service} of type github-app needs an app");
			}
		}

		if (profile.Schedule is { Every: <= 0 })
		{
			throw new LauncherException($"{FileName} of kit {kit}: schedule.every must be a positive number of seconds");
		}

		return profile;
	}
}

[JsonConverter(typeof(JsonStringEnumConverter<KitSecretType>))]
internal enum KitSecretType
{
	/// <summary>A Keychain item that sbx reads as it is.</summary>
	[JsonStringEnumMemberName("keychain")]
	Keychain,

	/// <summary>A GitHub App's private key in a Keychain item, from which agent-sandbox mints installation tokens.</summary>
	[JsonStringEnumMemberName("github-app")]
	GitHubApp,
}

/// <param name="Service">The sbx service (<c>github</c>, <c>gitlab</c>).</param>
/// <param name="Item">The Keychain item.</param>
/// <param name="Prompt">What the setup tells the owner before asking for it.</param>
/// <param name="Refresh">How long sbx keeps the value (<c>sbx secret set --refresh</c>); <see langword="null"/>: sbx's default.</param>
/// <param name="App">For <see cref="KitSecretType.GitHubApp"/>: the App the setup has the owner create.</param>
internal sealed record KitSecret(
	string Service,
	KitSecretType Type,
	string Item,
	string Prompt,
	string? Refresh = null,
	KitGitHubApp? App = null);

/// <param name="Name">The App's suggested name.</param>
/// <param name="Url">The App's homepage.</param>
/// <param name="Permissions">Repository permissions, as GitHub names them (<c>pull_requests</c>: <c>write</c>).</param>
internal sealed record KitGitHubApp(string Name, string Url, IReadOnlyDictionary<string, string> Permissions)
{
	/// <summary>The page that registers the App with its settings filled in (GitHub's URL parameters).</summary>
	public string RegistrationUrl =>
		$"https://github.com/settings/apps/new?name={Uri.EscapeDataString(Name)}&url={Uri.EscapeDataString(Url)}"
		+ "&public=false&webhook_active=false"
		+ string.Concat(Permissions.Select(p => $"&{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value)}"));
}

/// <param name="Every">Seconds between runs.</param>
/// <param name="Command">A shell command, run in the sandbox's working directory.</param>
internal sealed record KitSchedule(int Every, string Command);

/// <summary>A kit as agent-sandbox uses it: where it is and its profile.</summary>
/// <param name="ManagedSettings">The content of the profile's managed settings file, if any.</param>
internal sealed record ResolvedKit(string Name, KitProfile Profile, string? ManagedSettings);
