using System.Text;

namespace AgentSandbox.Platform;

/// <summary>Questions on the terminal; not interactive when stdin or stdout is redirected, as under launchd.</summary>
internal sealed class ConsolePrompt : IPrompt
{
	public bool IsInteractive => !Console.IsInputRedirected && !Console.IsOutputRedirected;

	public string Ask(string question)
	{
		Console.Write($"{question}: ");
		return (Console.ReadLine() ?? throw new LauncherException($"no answer to '{question}'")).Trim();
	}

	public string AskSecret(string question)
	{
		Console.Write($"{question} (not shown): ");
		var answer = new StringBuilder();
		for (var key = Console.ReadKey(intercept: true); key.Key != ConsoleKey.Enter; key = Console.ReadKey(intercept: true))
		{
			if (key.Key == ConsoleKey.Backspace)
			{
				answer.Length = Math.Max(0, answer.Length - 1);
			}
			else if (!char.IsControl(key.KeyChar))
			{
				answer.Append(key.KeyChar);
			}
		}

		Console.WriteLine();
		return answer.ToString().Trim();
	}

	public bool Confirm(string question) => Ask($"{question} [y/N]").StartsWith('y');
}
