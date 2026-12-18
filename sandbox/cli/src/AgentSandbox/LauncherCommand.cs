using System.CommandLine;
using AgentSandbox.Mcp;

namespace AgentSandbox;

/// <summary>
/// The command line: <c>agent-sandbox [--no-attach] [--recreate] [--yes] [--force-pull] [--kit KIT] [--direct |
/// --direct-repo | --no-workspace] [--name NAME] [PATH] [-- AGENT_ARGS]</c>, plus <c>agent-sandbox help</c>,
/// <c>agent-sandbox mcp setup grafana --url URL [...]</c>, <c>agent-sandbox schedule start|stop|status|ls|tick</c> and
/// <c>agent-sandbox github-app-token</c>; turns it into the options of the launcher, the setup or the schedule and runs it.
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

	private readonly Option<string> _kit = new("--kit")
	{
		Description = "The embedded kit to create the sandbox from (default markeli-agent-claude); its agent-sandbox.yaml "
			+ "names its secrets, asked for while the sandbox is created",
	};

	private readonly Option<bool> _noWorkspace = new("--no-workspace")
	{
		Description = "Create the sandbox without a path: nothing on the Mac is mounted",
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
		Description = "The repository or a directory inside it, or with --direct any directory; default: the kit's "
			+ "workspace, or the current directory (write ./help, ./mcp or ./schedule for a directory of that name)",
		Arity = ArgumentArity.ZeroOrOne,
	};

	private readonly RootCommand _root;

	private LauncherCommand(
		Func<LauncherOptions, CancellationToken, Task<int>> run,
		Func<GrafanaSetupOptions, CancellationToken, Task<int>> setupGrafana,
		ToolHandlers? handlers,
		IReadOnlyList<string> agentArguments,
		TextWriter output)
	{
		RejectOptionsAsValues();
		_root = new RootCommand(
			"Creates (once) from a kit and attaches to a sandbox for a repository (a clone), a directory (mounted "
			+ "directly) or nothing, running the agent as markeli-agent. Arguments after -- go to the agent.")
		{
			_noAttach, _recreate, _yes, _forcePull, _kit, _direct, _directRepo, _noWorkspace, _name, _path,
			CreateHelpCommand(output),
			CreateMcpCommand(setupGrafana, agentArguments), CreateScheduleCommand(handlers, agentArguments),
			CreateAppTokenCommand(handlers, agentArguments),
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
		ToolHandlers? handlers = null)
	{
		var separator = Array.IndexOf(args, Separator);
		var own = separator < 0 ? args : args[..separator];
		var agentArguments = separator < 0 ? [] : args[(separator + 1)..];

		var command = new LauncherCommand(run, setupGrafana, handlers, agentArguments, output);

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

		if (result.GetValue(_noWorkspace)
			&& (result.GetValue(_path) is not null || result.GetValue(_direct) || result.GetValue(_directRepo)))
		{
			throw new LauncherException("--no-workspace takes no PATH, --direct or --direct-repo");
		}

		return new LauncherOptions
		{
			Path = result.GetValue(_path),
			Kit = result.GetValue(_kit),
			NoWorkspace = result.GetValue(_noWorkspace),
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
		RejectOptionAsValue(_kit);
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

	// agent-sandbox schedule start|stop|status|ls|tick: a command run in a sandbox by launchd
	private static Command CreateScheduleCommand(ToolHandlers? handlers, IReadOnlyList<string> agentArguments)
	{
		Argument<string> Sandbox() => new("SANDBOX") { Description = "The sandbox's name" };

		var every = new Option<int?>("--every") { Description = "Seconds between runs (default: the sandbox kit's)" };
		var startName = Sandbox();
		var start = new Command(
			"start",
			"Run a command in the sandbox every --every seconds through launchd: the command after --, or the one its kit "
			+ "names; replaces an earlier schedule of the sandbox")
		{
			startName, every,
		};
		start.SetAction((result, cancellationToken) => Required(handlers).Start(
			new ScheduleStartOptions(
				result.GetRequiredValue(startName),
				result.GetValue(every),
				agentArguments.Count > 0 ? string.Join(' ', agentArguments) : null),
			cancellationToken));

		var stopName = Sandbox();
		var stop = new Command("stop", "Unload the sandbox's launchd job and remove it; the sandbox is kept") { stopName };
		stop.SetAction((result, cancellationToken) =>
		{
			RejectAgentArguments(agentArguments, "schedule stop");
			return Required(handlers).Stop(result.GetRequiredValue(stopName), cancellationToken);
		});

		var statusName = Sandbox();
		var status = new Command("status", "Whether the job is loaded, the last run, failed runs in a row, the log's last lines")
		{
			statusName,
		};
		status.SetAction((result, cancellationToken) =>
		{
			RejectAgentArguments(agentArguments, "schedule status");
			return Required(handlers).Status(result.GetRequiredValue(statusName), cancellationToken);
		});

		var list = new Command("ls", "The scheduled sandboxes");
		list.SetAction((_, cancellationToken) =>
		{
			RejectAgentArguments(agentArguments, "schedule ls");
			return Required(handlers).List(cancellationToken);
		});

		var tickName = Sandbox();
		var directory = new Option<string>("--directory") { Description = "Where the command runs in the sandbox", Required = true };
		var command = new Option<string>("--command") { Description = "The shell command", Required = true };
		RejectOptionAsValue(directory);
		var tick = new Command("tick", "One run; launchd runs it") { tickName, directory, command };
		tick.Hidden = true;
		tick.SetAction((result, cancellationToken) =>
		{
			RejectAgentArguments(agentArguments, "schedule tick");
			return Required(handlers).Tick(
				result.GetRequiredValue(tickName), result.GetRequiredValue(directory), result.GetRequiredValue(command),
				cancellationToken);
		});

		return new Command("schedule", "Run commands in sandboxes on a schedule, through launchd")
		{
			start, stop, status, list, tick,
		};
	}

	// agent-sandbox github-app-token: run by sbx for a kit's github-app secret
	private static Command CreateAppTokenCommand(ToolHandlers? handlers, IReadOnlyList<string> agentArguments)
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

	private static ToolHandlers Required(ToolHandlers? handlers) =>
		handlers ?? throw new LauncherException("this command isn't available here");

	// The same text as --help, for people who type the command first
	private Command CreateHelpCommand(TextWriter output)
	{
		var help = new Command("help", "Show help and usage information");
		help.SetAction(_ => _root.Parse(["--help"]).Invoke(new InvocationConfiguration { Output = output }));
		return help;
	}
}

/// <summary>What the schedule and github-app-token commands run.</summary>
internal sealed record ToolHandlers(
	Func<ScheduleStartOptions, CancellationToken, Task<int>> Start,
	Func<string, CancellationToken, Task<int>> Stop,
	Func<string, CancellationToken, Task<int>> Status,
	Func<CancellationToken, Task<int>> List,
	Func<string, string, string, CancellationToken, Task<int>> Tick,
	Func<GitHubAppTokenOptions, CancellationToken, Task<int>> AppToken);
