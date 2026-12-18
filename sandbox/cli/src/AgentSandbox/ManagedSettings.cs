using AgentSandbox.Processes;

namespace AgentSandbox;

/// <summary>A kit's managed settings in its sandbox: Claude Code merges managed-settings.d after managed-settings.json.</summary>
internal static class ManagedSettings
{
	public static string Target(string kit) => $"/etc/claude-code/managed-settings.d/50-{kit}.json";

	/// <summary>Writes <paramref name="content"/> to <see cref="Target"/> in the sandbox, replacing what is there.</summary>
	/// <remarks>Passed base64-encoded as an argument: no quoting, and no stdin through sbx exec.</remarks>
	/// <exception cref="LauncherException">The sandbox couldn't write it.</exception>
	public static async Task InstallAsync(
		IProcessRunner runner, string sandbox, string kit, string content, CancellationToken cancellationToken)
	{
		var result = await runner.RunAsync(
			new ProcessSpec(
				"sbx",
				["exec", sandbox, "sh", "-c", "printf %s \"$1\" | base64 -d | sudo install -D -m 0644 /dev/stdin \"$2\"", "sh",
					Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(content)), Target(kit)]),
			cancellationToken);
		if (!result.Succeeded)
		{
			// The sandbox wrote that output
			throw new LauncherException(
				$"cannot install the managed settings of kit {kit} in {sandbox} ({Target(kit)}): "
				+ Terminal.Safe($"{result.StdOut}{result.StdErr}".TrimEnd()));
		}
	}
}
