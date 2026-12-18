using AgentSandbox.Processes;

namespace AgentSandbox.Platform;

/// <summary>Generic passwords in the macOS login keychain, looked up by service name.</summary>
internal sealed class MacKeychainSecretStore(IProcessRunner runner) : ISecretStore
{
	private const string Security = "/usr/bin/security";

	public async Task<bool> ContainsAsync(string item, CancellationToken cancellationToken)
	{
		var result = await runner.RunAsync(new ProcessSpec(Security, ["find-generic-password", "-s", item]), cancellationToken);
		return result.Succeeded;
	}

	public string LookupCommand(string item) => $"{Security} find-generic-password -s {item} -w";

	public async Task StoreAsync(string item, string value, CancellationToken cancellationToken)
	{
		// security's own command line, read from stdin (-i), keeps the value out of ps; it splits on spaces and quotes
		if (value.Length == 0 || value.Any(c => char.IsWhiteSpace(c) || c is '"' or '\'' or '\\' || char.IsControl(c)))
		{
			throw new LauncherException($"the value for keychain item {item} must be one word without quotes");
		}

		var result = await runner.RunAsync(
			new ProcessSpec(Security, ["-i"])
			{
				StdIn = $"add-generic-password -U -a \"{Environment.UserName}\" -s \"{item}\" -w \"{value}\"\n",
			},
			cancellationToken);
		if (!result.Succeeded || !await ContainsAsync(item, cancellationToken))
		{
			throw new LauncherException($"cannot store keychain item {item} (security, exit {result.ExitCode})");
		}
	}

	public async Task<string?> ReadAsync(string item, CancellationToken cancellationToken)
	{
		var result = await runner.RunAsync(
			new ProcessSpec(Security, ["find-generic-password", "-s", item, "-w"]), cancellationToken);
		return result.Succeeded ? result.StdOut.TrimEnd('\r', '\n') : null;
	}
}
