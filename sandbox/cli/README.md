# agent-sandbox

A launcher for [Docker Sandboxes](https://docs.docker.com/ai/sandboxes/) (`sbx`): it creates a sandbox for a git
repository or a directory once, with the bot's SSH agent, Keychain-backed secrets and an embedded sbx kit, then
attaches to the coding agent running in it. It also runs a sandbox's command on a schedule (`launchd`) and sets up
host MCP servers for sandboxes.

It is the owner's personal tooling: the embedded kits name the `markeli-agent` bot, its Keychain items and its
repositories. It runs on macOS with `sbx`.

## Install

```bash
dotnet tool install --global AgentSandbox    # needs the .NET 10 SDK or newer
dotnet tool update --global AgentSandbox
```

## Use

```bash
agent-sandbox ~/Development/<repo>     # create once, then attach
agent-sandbox --kit <kit> --no-workspace
agent-sandbox schedule start <sandbox>
agent-sandbox help
```

Setup, kits, schedules and the sandbox image:
[sandbox/README.md](https://github.com/Markeli/ai-agents-tooling/blob/main/sandbox/README.md). Release notes:
[CHANGELOG.md](https://github.com/Markeli/ai-agents-tooling/blob/main/sandbox/cli/CHANGELOG.md).

## License

[MIT](https://github.com/Markeli/ai-agents-tooling/blob/main/LICENSE)
