using System.Text.Json;

namespace AgentSandbox;

/// <summary>What a sandbox is made from: a clone of a repository, or a path mounted directly (sbx create without --clone).</summary>
internal sealed record SandboxSource(bool IsClone, string Path)
{
	public static SandboxSource CloneOf(string repo) => new(true, Normalize(repo));

	public static SandboxSource Direct(string path) => new(false, Normalize(path));

	/// <summary>Reads the source of an existing sandbox from <c>sbx inspect &lt;name&gt; --json</c>.</summary>
	/// <returns>
	/// The clone's <c>source_repo_dir</c>, or the directly mounted <c>workspace</c> when there is no
	/// <c>source_repo_dir</c>; <see langword="null"/> when the output doesn't say which (not JSON, no <c>workspace</c>,
	/// a <c>source_repo_dir</c> that is neither a path nor null).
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
			if (root.ValueKind != JsonValueKind.Object
				|| !root.TryGetProperty("workspace", out var workspace)
				|| workspace.ValueKind != JsonValueKind.String
				|| workspace.GetString() is not { Length: > 0 } mounted)
			{
				return null;
			}

			if (!root.TryGetProperty("source_repo_dir", out var source) || source.ValueKind == JsonValueKind.Null)
			{
				return Direct(mounted);
			}

			return source.ValueKind == JsonValueKind.String && source.GetString() is { Length: > 0 } repo ? CloneOf(repo) : null;
		}
	}

	public string Describe(string name) => IsClone ? $"{name} is a clone of {Path}" : $"{name} mounts {Path} directly";

	private static string Normalize(string path) => System.IO.Path.TrimEndingDirectorySeparator(path);
}
