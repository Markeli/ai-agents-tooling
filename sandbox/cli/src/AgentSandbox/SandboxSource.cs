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
