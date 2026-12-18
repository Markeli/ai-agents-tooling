using System.CommandLine;
using AgentSandbox.Mcp;

namespace AgentSandbox;

/// <summary>
/// The command line: <c>agent-sandbox [--no-attach] [--recreate] [--yes] [--force-pull] [--direct | --direct-repo] [--name NAME] [PATH] [-- AGENT_ARGS]</c>,
/// plus <c>agent-sandbox help</c>, <c>agent-sandbox mcp setup grafana --url URL [...]</c>, <c>agent-sandbox reviewer
/// start|stop|status|tick</c> and <c>agent-sandbox github-app-token</c>; turns it into the options of the launcher, the
/// setup or the reviewer and runs it.
/// </summary>
internal sealed class LauncherCommand
{
	private const string Separator = "--";

	// Arity zero: a flag never takes the next token as its value, so in "--yes false" the "false" is PATH
	private readonly Option<bool> _noAttach = new("--no-attach")
	{
		Description = "Create the sandbox if needed, but don't attach to it",
		Arity = ArgumentArity.Zero,
	};

	private readonly Option<bool> _recreate = new("--recreate")
	{
		Description = "Remove and recreate the sandbox (refused while it has commits not pushed to origin)",
		Arity = ArgumentArity.Zero,
	};

	private readonly Option<bool> _yes = new("--yes")
	{
		Description = "With --recreate, skip the confirmation of sbx rm",
		Arity = ArgumentArity.Zero,
	};

	private readonly Option<bool> _forcePull = new("--force-pull")
	{
		Description = "When the sandbox is created (first run or --recreate), pull its image even if there is a local copy",
		Arity = ArgumentArity.Zero,
	};

	private readonly Option<bool> _direct = new("--direct")
	{
		Description = "Mount PATH directly instead of cloning; refused inside a git repository, implied outside one",
		Arity = ArgumentArity.Zero,
	};

	private readonly Option<bool> _directRepo = new("--direct-repo")
	{
		Description = "Mount PATH directly even inside a git repository: the sandbox can write its .git, which git on the "
			+ "Mac then runs",
		Arity = ArgumentArity.Zero,
	};

	private readonly Option<string> _name = new("--name")
	{
		Description = "Sandbox name (lowercase letters, digits, hyphens); defaults to the repository or directory name",
	};

	private readonly Argument<string> _path = new("PATH")
	{
		Description = "The repository or a directory inside it, or with --direct any directory "
			+ "(write ./help or ./mcp for a directory named help or mcp)",
		Arity = ArgumentArity.ZeroOrOne,
		DefaultValueFactory = _ => ".",
	};

	private readonly RootCommand _root;

	private LauncherCommand(
		Func<LauncherOptions, CancellationToken, Task<int>> run,
		Func<GrafanaSetupOptions, CancellationToken, Task<int>> setupGrafana,
		ReviewerHandlers? reviewer,
		IReadOnlyList<string> agentArguments,
		TextWriter output)
	{
		RejectOptionsAsValues();
		_root = new RootCommand(
			"Creates (once) and attaches to a sandbox for a repository (a clone) or a directory (mounted directly), "
			+ "running the agent as markeli-agent. "
			+ "Arguments after -- go to the agent.")
		{
			_noAttach, _recreate, _yes, _forcePull, _direct, _directRepo, _name, _path, CreateHelpCommand(output),
			CreateMcpCommand(setupGrafana, agentArguments), CreateReviewerCommand(reviewer, agentArguments),
			CreateAppTokenCommand(reviewer, agentArguments),
		};
		_root.SetAction((result, cancellationToken) => run(ToOptions(result, agentArguments), cancellationToken));
	}

	/// <summary>Parses <paramref name="args"/>, runs <paramref name="run"/> and returns the exit code.</summary>
	/// <remarks>
	/// Everything after the first <c>--</c> goes to the agent untouched. It is split off before parsing because
	/// System.CommandLine would bind the first token after <c>--</c> to <c>PATH</c>. A
	/// <see cref="LauncherException"/> or a file system error becomes <c>agent-sandbox: &lt;message&gt;</c> on
	/// <paramref name="error"/>.
	/// </remarks>
	public static async Task<int> InvokeAsync(
		string[] args,
		Func<LauncherOptions, CancellationToken, Task<int>> run,
		Func<GrafanaSetupOptions, CancellationToken, Task<int>> setupGrafana,
		TextWriter output,
		TextWriter error,
		CancellationToken cancellationToken,
		ReviewerHandlers? reviewer = null)
	{
		var separator = Array.IndexOf(args, Separator);
		var own = separator < 0 ? args : args[..separator];
		var agentArguments = separator < 0 ? [] : args[(separator + 1)..];

		var command = new LauncherCommand(run, setupGrafana, reviewer, agentArguments, output);

		// A repository path starting with @ is a path, not a response file
		var parsed = command._root.Parse(own, new ParserConfiguration { ResponseFileTokenReplacer = null });
		try
		{
			// No termination timeout: System.CommandLine would otherwise cancel the action on Ctrl+C and SIGTERM, while
			// the launcher leaves signals to the programs it runs, as the bash launcher did
			return await parsed.InvokeAsync(
				new InvocationConfiguration
				{
					Output = output,
					Error = error,
					EnableDefaultExceptionHandler = false,
					ProcessTerminationTimeout = null,
				},
				cancellationToken);
		}
		catch (LauncherException e)
		{
			if (e.HasMessage)
			{
				await error.WriteLineAsync($"agent-sandbox: {e.Message}");
			}

			return e.ExitCode;
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			// The file system said no (kit directory, ssh socket): a message, not a stack trace
			await error.WriteLineAsync($"agent-sandbox: {e.Message}");
			return 1;
		}
	}

	private LauncherOptions ToOptions(ParseResult result, IReadOnlyList<string> agentArguments)
	{
		var name = result.GetValue(_name);
		if (name is { Length: 0 })
		{
			throw new LauncherException("--name must not be empty; omit --name to use the name derived from PATH");
		}

		return new LauncherOptions
		{
			Path = result.GetValue(_path) ?? ".",
			Name = name,
			NoAttach = result.GetValue(_noAttach),
			Recreate = result.GetValue(_recreate),
			Yes = result.GetValue(_yes),
			ForcePull = result.GetValue(_forcePull),
			Direct = result.GetValue(_direct),
			DirectRepo = result.GetValue(_directRepo),
			AgentArguments = agentArguments,
		};
	}

	// System.CommandLine takes an option-like token as a value: --name --recreate would name the sandbox
	// "--recreate", and a mistyped --flag would become the repository path
	private void RejectOptionsAsValues()
	{
		_name.Validators.Add(result =>
		{
			if (result.Tokens.FirstOrDefault()?.Value is { } value && value.StartsWith('-'))
			{
				result.AddError($"--name needs a value, got the option '{value}'");
			}
		});
		_path.Validators.Add(result =>
		{
			if (result.Tokens.FirstOrDefault()?.Value is { } value && value.StartsWith('-'))
			{
				result.AddError($"unknown option '{value}' (write ./{value} for a path)");
			}
		});
	}

	private static void RejectOptionAsValue(Option<string> option) =>
		option.Validators.Add(result =>
		{
			if (result.Tokens.FirstOrDefault()?.Value is { } value && value.StartsWith('-'))
			{
				result.AddError($"{option.Name} needs a value, got the option '{value}'");
			}
		});

	// agent-sandbox mcp setup grafana: a subcommand like help, so a repository directory named mcp is written ./mcp
	private static Command CreateMcpCommand(
		Func<GrafanaSetupOptions, CancellationToken, Task<int>> setupGrafana,
		IReadOnlyList<string> agentArguments)
	{
		var url = new Option<string>("--url")
		{
			Description = "The Grafana base URL, e.g. https://grafana.example.com",
			Required = true,
		};
		var name = new Option<string>("--name")
		{
			Description = "The server's name in sbx and Claude Code",
			DefaultValueFactory = _ => GrafanaSetupOptions.DefaultName,
		};
		var agentItem = new Option<string>("--agent-item")
		{
			Description = "Keychain item with the bot's service account token, for the sandboxes",
			DefaultValueFactory = _ => GrafanaSetupOptions.DefaultAgentItem,
		};
		var ownerItem = new Option<string>("--owner-item")
		{
			Description = "Keychain item with the owner's token; registers the server in Claude Code too",
		};
		foreach (var option in new[] { url, name, agentItem, ownerItem })
		{
			RejectOptionAsValue(option);
		}

		var grafana = new Command(
			"grafana",
			"Install grafana-mcp and keychain-env into ~/.local/bin and register the server in sbx (bot's token) and, "
			+ "with --owner-item, in Claude Code; prints what is left to do by hand")
		{
			url, name, agentItem, ownerItem,
		};
		grafana.SetAction((result, cancellationToken) =>
		{
			if (agentArguments.Count > 0)
			{
				throw new LauncherException("arguments after -- are only for the agent, not for mcp setup");
			}

			return setupGrafana(
				new GrafanaSetupOptions
				{
					Url = result.GetRequiredValue(url),
					Name = result.GetRequiredValue(name),
					AgentItem = result.GetRequiredValue(agentItem),
					OwnerItem = result.GetValue(ownerItem),
				},
				cancellationToken);
		});

		return new Command("mcp", "MCP servers on this Mac that sandboxes reach through the sbx MCP gateway")
		{
			new Command("setup", "Install and register an MCP server") { grafana },
		};
	}

	// agent-sandbox reviewer start|stop|status|tick: the reviewer bot (docs/specs/2026-12-18-reviewer-bot.md)
	private static Command CreateReviewerCommand(ReviewerHandlers? handlers, IReadOnlyList<string> agentArguments)
	{
		var workspace = new Option<string>("--workspace")
		{
			Description = "The reviewer's directory on the Mac, outside any git repository "
				+ "(default ~/.local/share/agent-sandbox/reviewer)",
		};
		var noWorkspace = new Option<bool>("--no-workspace")
		{
			Description = "Keep everything inside the sandbox: nothing on the Mac is writable from it, a recreate loses it",
			Arity = ArgumentArity.Zero,
		};
		var recreate = new Option<bool>("--recreate")
		{
			Description = "Remove and recreate the reviewer's sandbox, e.g. to switch between the two modes",
			Arity = ArgumentArity.Zero,
		};
		var yes = new Option<bool>("--yes") { Description = "With --recreate, skip the confirmation of sbx rm", Arity = ArgumentArity.Zero };
		var forcePull = new Option<bool>("--force-pull")
		{
			Description = "When the sandbox is created, pull its image even if there is a local copy",
			Arity = ArgumentArity.Zero,
		};
		RejectOptionAsValue(workspace);

		var start = new Command(
			"start", "Create the reviewer's sandbox if needed and load the launchd job that runs the review every 30 s")
		{
			workspace, noWorkspace, recreate, yes, forcePull,
		};
		start.SetAction((result, cancellationToken) =>
		{
			RejectAgentArguments(agentArguments, "reviewer");
			if (result.GetValue(workspace) is not null && result.GetValue(noWorkspace))
			{
				throw new LauncherException("--workspace and --no-workspace exclude each other");
			}

			return Required(handlers).Start(
				new ReviewerStartOptions
				{
					Workspace = result.GetValue(workspace),
					NoWorkspace = result.GetValue(noWorkspace),
					Recreate = result.GetValue(recreate),
					Yes = result.GetValue(yes),
					ForcePull = result.GetValue(forcePull),
				},
				cancellationToken);
		});

		var stop = new Command("stop", "Unload the launchd job; the sandbox is kept");
		stop.SetAction((_, cancellationToken) =>
		{
			RejectAgentArguments(agentArguments, "reviewer");
			return Required(handlers).Stop(cancellationToken);
		});

		var status = new Command("status", "Show whether the job is loaded, the last run and the log's last lines");
		status.SetAction((_, cancellationToken) =>
		{
			RejectAgentArguments(agentArguments, "reviewer");
			return Required(handlers).Status(cancellationToken);
		});

		var directory = new Option<string>("--directory")
		{
			Description = "The skill's directory inside the sandbox",
			Required = true,
		};
		RejectOptionAsValue(directory);
		var tick = new Command("tick", "One review pass in the sandbox; run by launchd") { directory };
		tick.Hidden = true;
		tick.SetAction((result, cancellationToken) =>
		{
			RejectAgentArguments(agentArguments, "reviewer");
			return Required(handlers).Tick(result.GetRequiredValue(directory), cancellationToken);
		});

		return new Command("reviewer", "The reviewer bot: one sandbox for all repositories, run by launchd")
		{
			start, stop, status, tick,
		};
	}

	// agent-sandbox github-app-token: run by sbx for the reviewer's github secret
	private static Command CreateAppTokenCommand(ReviewerHandlers? handlers, IReadOnlyList<string> agentArguments)
	{
		var appId = new Option<string>("--app-id") { Description = "The GitHub App's ID", Required = true };
		var installationId = new Option<string>("--installation-id") { Description = "The installation's ID", Required = true };
		var keyItem = new Option<string>("--key-item")
		{
			Description = "Keychain item with the App's private key, base64 of the .pem file",
			Required = true,
		};
		foreach (var option in new[] { appId, installationId, keyItem })
		{
			RejectOptionAsValue(option);
		}

		var command = new Command(
			"github-app-token", "Print an installation token of a GitHub App, for sbx secret set --command")
		{
			appId, installationId, keyItem,
		};
		command.SetAction((result, cancellationToken) =>
		{
			RejectAgentArguments(agentArguments, "github-app-token");
			return Required(handlers).AppToken(
				new GitHubAppTokenOptions(
					result.GetRequiredValue(appId), result.GetRequiredValue(installationId), result.GetRequiredValue(keyItem)),
				cancellationToken);
		});
		return command;
	}

	private static void RejectAgentArguments(IReadOnlyList<string> agentArguments, string command)
	{
		if (agentArguments.Count > 0)
		{
			throw new LauncherException($"arguments after -- are only for the agent, not for {command}");
		}
	}

	private static ReviewerHandlers Required(ReviewerHandlers? handlers) =>
		handlers ?? throw new LauncherException("the reviewer commands aren't available here");

	// The same text as --help, for people who type the command first
	private Command CreateHelpCommand(TextWriter output)
	{
		var help = new Command("help", "Show help and usage information");
		help.SetAction(_ => _root.Parse(["--help"]).Invoke(new InvocationConfiguration { Output = output }));
		return help;
	}
}

/// <summary>What the reviewer's commands run (<c>agent-sandbox reviewer …</c>, <c>agent-sandbox github-app-token</c>).</summary>
internal sealed record ReviewerHandlers(
	Func<ReviewerStartOptions, CancellationToken, Task<int>> Start,
	Func<CancellationToken, Task<int>> Stop,
	Func<CancellationToken, Task<int>> Status,
	Func<string, CancellationToken, Task<int>> Tick,
	Func<GitHubAppTokenOptions, CancellationToken, Task<int>> AppToken);
