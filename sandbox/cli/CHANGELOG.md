# Changelog

All notable changes to the `agent-sandbox` launcher (the `AgentSandbox` .NET tool) and the kits embedded in it. The
format follows [Keep a Changelog](https://keepachangelog.com) and versions follow [SemVer](https://semver.org). The
first `## [x.y.z]` section must match `<Version>` in `src/AgentSandbox/AgentSandbox.csproj`: `dotnet cake` checks it.

## [Unreleased]

### Added

- Published on [nuget.org](https://www.nuget.org/packages/AgentSandbox) as `AgentSandbox`, under the MIT license,
  with a package README (ADR 0008): `dotnet tool install --global AgentSandbox`. Each release gets the tag
  `agent-sandbox.v<x.y.z>` and a GitHub release.
- `--kit KIT` creates the sandbox from any embedded kit, and a kit can have an `agent-sandbox.yaml` next to its
  `spec.yaml` (ADR 0007; without one it is a plain sbx kit with nothing to set up): the default sandbox name and
  workspace, the secrets, managed settings installed in the sandbox (`/etc/claude-code/managed-settings.d/50-<kit>.json`
  on every run and before a schedule starts) and a schedule. While a sandbox is created, the kit's secrets that aren't
  set up are asked for in the terminal: a Keychain item's value (not echoed), or a GitHub App (a link that registers it
  with the kit's settings, the App ID, the `.pem` stored in the Keychain through `security -i`, the installation found
  through the App's API; ids in `~/.config/agent-sandbox/github-apps.json`). Without a terminal a missing secret stops
  before anything is created or removed. Loading a kit checks the profile against `spec.yaml`: secrets sbx would never
  inject and required credentials without a secret stop it. YAML is read with YamlDotNet, the tool's new dependency.
- `--no-workspace` creates a sandbox without a path (`sbx inspect` shows it with no workspace and no clone mount).
- `agent-sandbox schedule start SANDBOX [--every SECONDS] [-- COMMAND]`, `stop`, `status`, `ls` and the hidden `tick`: a
  launchd job per sandbox that runs the command (by default the one of the sandbox's kit) through `sbx exec`, restoring
  the bot's SSH agent first (the job keeps the socket, key and state directory it was started with), with one
  notification after three failed runs in a row. `--recreate` pauses a sandbox's schedule while it replaces the sandbox
  and resumes it in the new sandbox's directory.
- An existing sandbox is attached to only when `sbx inspect` lists the kit asked for (`markeli-claude` counts as
  `markeli-agent-claude`); otherwise `--recreate` replaces it.
- `agent-sandbox github-app-token --app-id ID --installation-id ID --key-item ITEM` prints an installation token of a
  GitHub App from its private key in the Keychain, for a `github-app` secret (`sbx secret set --command`).
- The kit `markeli-reviewer-claude`: the reviewer bot (docs/specs/2026-12-18-reviewer-bot.md), with a GitHub App and a
  GitLab service account, deny rules for `git push` and `git commit`, and one pass of the review skill every 30 s.

- `--direct` mounts the path itself (`sbx create` without `--clone`) instead of cloning its repository, so a sandbox
  can work on a directory that isn't a repository, such as a parent directory of several (#10,
  docs/specs/2026-10-16-sandbox-direct-mode.md). A path that isn't inside a git repository is mounted directly without
  it, with a notice on stderr. The argument is now `PATH` instead of `REPO_PATH`. A mounted repository's `.git` is
  writable from the sandbox and git on the Mac runs what it sets, so `--direct` refuses a path inside a git repository
  and `--direct-repo` mounts one anyway; the launcher's own git calls in such a directory run with hooks and
  `core.fsmonitor` turned off, and clone mode refuses a repository that sets `core.worktree` or whose top level doesn't
  contain the path.

### Changed

- The bot's kit `markeli-claude` is now `markeli-agent-claude`. Existing sandboxes keep running; the kits directory
  of the new version has only the new names.
- `schedule` and `github-app-token` are subcommands like `help` and `mcp`: write a directory with one of those names
  as `./schedule`.
- The bot's Keychain items come from its kit's `agent-sandbox.yaml`; a missing one is asked for in a terminal.
- `--recreate` checks the kit and the Keychain items before it removes the sandbox, so a missing item no longer
  leaves no sandbox at all.
- An existing sandbox is attached to only when `sbx inspect <name> --json` shows it was made the same way (clone or
  direct) from the same path; otherwise the launcher stops and suggests `--recreate` or `--name`. Before, `--name`
  pointing at a sandbox of another repository attached to it silently.
- `--recreate` checks a clone for unpushed commits in the repository it was cloned from (`source_repo_dir`), not in
  the path given now, and removes a direct-mode sandbox without that check (after making sure the directory has no
  `sandbox-<name>` clone remote). Directories are compared with symlinks resolved.
- A path that git can't read (missing directory) still ends with git's message and exit code; a path outside any
  repository no longer does.

### Fixed

- `--recreate` without `--yes` failed with sbx 0.56, whose `sbx rm` refuses a running sandbox: the unpushed-commits
  check starts it, so the launcher now runs `sbx stop` before `sbx rm`.

## [0.2.0] - 2026-11-28

### Added

- `agent-sandbox mcp setup grafana --url <url> [--name personal-grafana] [--agent-item agent/personal-grafana]
  [--owner-item <item>]` sets up Grafana's mcp-grafana on the Mac for the sandboxes (through the sbx MCP gateway) and
  the owner's Claude Code (docs/specs/2026-11-28-grafana-mcp.md, ADR 0005). It writes the embedded `keychain-env` and
  `grafana-mcp` (`plugins/mcp-servers/`) to `~/.local/share/agent-sandbox/mcp/<tool version>/` and links them from
  `~/.local/bin`, checks that `mcp-grafana` and the Keychain items exist (never reading a token), registers the server
  in sbx with the bot's item and, with `--owner-item`, in Claude Code with the owner's, and prints what is left by
  hand: creating the tokens, the Claude Desktop entry, the Grafana server settings. Running it again changes nothing;
  a registration with other arguments is replaced. Exit 1 while a required step is missing.

### Changed

- `mcp` is a subcommand like `help`: write a repository directory named `mcp` as `./mcp`.
- Built with the .NET SDK 11.0.100 and System.CommandLine 3.0.0 (#46). The tool still targets `net10.0` and runs on
  .NET 10 or newer, so a Mac with only the .NET 10 runtime keeps working.

## [0.1.2] - 2026-11-14

### Fixed

- `sbx`, `git`, `ssh-agent` and `ssh-add` are looked up only in `PATH`, like a shell does. .NET looked in the current
  directory and the tool's own first, so a file named `sbx` in `~` broke the launcher, and an executable one in a
  repository would have run instead of the real program.
- A program that exists but can't run reports why (exit 126, e.g. `Permission denied`) instead of `command not found`.

## [0.1.1] - 2026-11-14

### Fixed

- A failing `sbx settings get ssh.agentSocketPath` (e.g. the sbx daemon isn't running) stops the launcher with sbx's
  own error and exit code instead of `sbx forwards ''` and advice to set the socket again.

## [0.1.0] - 2026-11-13

The first version of the launcher as a .NET global tool (ADR 0003), replacing the `agent-sandbox` shell script.

### Added

- Creates a clone-mode sandbox for a repository once, then attaches to Claude Code in it: `--name`, `--no-attach`,
  `--recreate` (refuses while `sandbox-<name>` has commits origin doesn't), `--yes`, `--force-pull`, and Claude Code
  arguments after `--`.
- Loads the bot's key into its own ssh-agent and checks that sbx forwards that agent's socket.
- Binds the `github` and `gitlab` secrets to the sandbox from the macOS keychain.
- Embeds every kit under `sandbox/kits/` and writes it to `~/.local/share/agent-sandbox/kits/<tool version>/`;
  `AGENT_SANDBOX_KIT` uses a kit directory instead.
- Prints the image version and revision the sandbox runs; `AGENT_SANDBOX_IMAGE` replaces the image.
- Needs sbx 0.51 or newer: the sandbox is sbx's `claude` agent with the image as `--template` and the
  `markeli-claude` v3 mixin kit (network rules, Plannotator port, gitlab credential, the bot's ssh-agent).

### Removed

- `AGENT_SANDBOX_PULL`: `--force-pull` replaces it.
