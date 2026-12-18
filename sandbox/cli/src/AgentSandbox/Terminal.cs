namespace AgentSandbox;

/// <summary>Text from inside a sandbox on its way to the owner's terminal.</summary>
internal static class Terminal
{
	/// <summary>Control characters other than tabs and line breaks as <c>?</c>, so no escape sequence reaches the terminal.</summary>
	public static string Safe(string text) =>
		string.Concat(text.Select(c => char.IsControl(c) && c is not ('\t' or '\n') ? '?' : c));
}
