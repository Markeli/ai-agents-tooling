using System.Text.Json;

namespace AgentSandbox;

/// <summary>
/// What a sandbox is made from: a clone of a repository, a path mounted directly (sbx create without --clone), or
/// nothing from the host (sbx create without a path).
/// </summary>
internal sealed record SandboxSource(bool IsClone, string Path)
{
	/// <summary>No workspace: sbx create without a path, so nothing on the host is mounted.</summary>
	public static readonly SandboxSource None = new(false, string.Empty);

	public bool IsNone => Path.Length == 0;

	public static SandboxSource CloneOf(string repo) => new(true, Normalize(repo));

	public static SandboxSource Direct(string path) => new(false, Normalize(path));

	/// <summary>Reads the source of an existing sandbox from <c>sbx inspect &lt;name&gt; --json</c>.</summary>
	/// <returns>
	/// The clone's <c>source_repo_dir</c>, or the directly mounted <c>workspace</c> when there is no
	/// <c>source_repo_dir</c>, or <see cref="None"/> when there is neither and nothing is mounted where clones mount their
	/// repository (<c>/run/sandbox/source</c>); <see langword="null"/> when the output doesn't say which (not JSON, a
	/// <c>workspace</c> that isn't a string, a <c>source_repo_dir</c> that is neither a path nor null).
	/// </returns>
	public static SandboxSource? FromInspect(string json)
	{
		JsonDocument document;
		try
		{
			document = JsonDocument.Parse(json);
		}
		catch (JsonException)
		{
			return null;
		}

		using (document)
		{
			var root = document.RootElement;
			if (root.ValueKind != JsonValueKind.Object)
			{
				return null;
			}

			var hasSource = root.TryGetProperty("source_repo_dir", out var source) && source.ValueKind != JsonValueKind.Null;
			if (!root.TryGetProperty("workspace", out var workspace)
				|| workspace.ValueKind == JsonValueKind.Null
				|| workspace is { ValueKind: JsonValueKind.String } && workspace.GetString() is { Length: 0 })
			{
				// The shape of a sandbox without a path isn't documented: a clone whose fields sbx renamed must not pass
				return hasSource || MountsCloneSource(root) ? null : None;
			}

			if (workspace.ValueKind != JsonValueKind.String)
			{
				return null;
			}

			var mounted = workspace.GetString()!;
			if (!hasSource)
			{
				return Direct(mounted);
			}

			return source.ValueKind == JsonValueKind.String && source.GetString() is { Length: > 0 } repo ? CloneOf(repo) : null;
		}
	}

	public string Describe(string name) =>
		IsClone ? $"{name} is a clone of {Path}" : IsNone ? $"{name} has no workspace" : $"{name} mounts {Path} directly";

	private static bool MountsCloneSource(JsonElement root) =>
		!root.TryGetProperty("host_mounts", out var mounts)
		|| mounts.ValueKind != JsonValueKind.Array
		|| mounts.EnumerateArray().Any(m =>
			m.ValueKind == JsonValueKind.Object
			&& m.TryGetProperty("container_target", out var target)
			&& target.ValueKind == JsonValueKind.String
			&& target.GetString() == "/run/sandbox/source");

	private static string Normalize(string path) => System.IO.Path.TrimEndingDirectorySeparator(path);
}

/// <summary>Other facts of <c>sbx inspect &lt;name&gt; --json</c>.</summary>
internal static class SandboxInspect
{
	// Kits renamed since sandboxes were created from them
	private static readonly IReadOnlyDictionary<string, string> Renamed = new Dictionary<string, string>(StringComparer.Ordinal)
	{
		["markeli-claude"] = EmbeddedKits.Default,
	};

	/// <summary>
	/// The agent-sandbox kit the sandbox was created from: the local kit directory among its kits (agent-sandbox writes
	/// them as <c>.../kits/&lt;version&gt;/&lt;kit&gt;</c>); <see langword="null"/> when it has none.
	/// </summary>
	public static string? Kit(string json) =>
		Read(json, root => root.TryGetProperty("kits", out var kits) && kits.ValueKind == JsonValueKind.Array
			? kits.EnumerateArray()
				.Where(k => k.ValueKind == JsonValueKind.String && System.IO.Path.IsPathRooted(k.GetString()))
				.Select(k => System.IO.Path.GetFileName(k.GetString()!.TrimEnd('/')))
				.Select(k => Renamed.GetValueOrDefault(k, k))
				.FirstOrDefault()
			: null);

	/// <summary>Where commands run in the sandbox: its workspace, or its home's workspace directory without one.</summary>
	public static string? WorkingDirectory(string json) =>
		Read(json, root => new[] { "effective_working_dir", "workspace" }
			.Select(p => root.TryGetProperty(p, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null)
			.FirstOrDefault(d => d is { Length: > 0 }));

	private static string? Read(string json, Func<JsonElement, string?> read)
	{
		try
		{
			using var document = JsonDocument.Parse(json);
			return document.RootElement.ValueKind == JsonValueKind.Object ? read(document.RootElement) : null;
		}
		catch (JsonException)
		{
			return null;
		}
	}
}
