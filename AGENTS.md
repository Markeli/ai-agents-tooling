# ai-agents-tooling

Personal monorepo for AI agent tooling: skills, MCP servers, Claude plugins, system prompts, and Docker sandbox
templates.

## Conventions

- New MCP servers are C# / .NET with a Dockerfile.
- Each top-level component has its own README.
- Specs (`docs/specs/YYYY-MM-DD-<slug>.md`) are merged before their implementation.

## Checks and gotchas

- Every skill in `skills/claude-code` and every file in `sandbox/image/` (bot instructions in `AGENTS.md` and
  `rules/`, `managed-settings.json`) ships in the sandbox image (ADR 0004), so a change there needs an entry in
  `sandbox/image/CHANGELOG.md`.
- Sandbox image CI scripts (`.github/scripts/`): tests are `.github/scripts/tests/run.sh` (stubs for `docker`/`gh`,
  real throwaway git repos); the PR `lint` job of `sandbox-image.yml` also runs shellcheck, actionlint, hadolint and
  the Renovate validator.
- `agent-sandbox` launcher (`sandbox/cli`): run `dotnet tool restore && dotnet cake` there (Default: build and test;
  `--target=Format` checks formatting). `global.json` selects Microsoft.Testing.Platform (xunit.v3), so a plain
  `dotnet test` needs `--solution AgentSandbox.slnx`. System.CommandLine translates its help headings and parse errors
  to the system language: don't assert on them.
- sbx kits (`sandbox/kits/`): sbx reads a kit directory's descriptor only as `spec.yaml`, v3 descriptors included,
  not as `<name>.yaml` like the examples of the v3 spec. `sbx` isn't available in the agent sandbox: `make validate`
  and any sandbox creation run on the owner's host.
- `watch-pr` skill (`skills/claude-code/watch-pr`): tests are `tests/run.sh` there (stub `gh`/`glab` answering from
  numbered fixture files, `--once` runs; `WATCH_PR_POLLS`/`WATCH_PR_TRACE`/`WATCH_PR_SLEEP` are test hooks).
- `continious-code-review` skill (`skills/claude-code/continious-code-review`): tests are `python3 -m unittest
  discover -s tests` there (faked `glab api`, `gh api` and model; CI: the `lint` job of `sandbox-image.yml`). GitHub's
  GraphQL names an App's user without the `[bot]` suffix that REST uses.
- MCP server launchers (`plugins/mcp-servers/`): tests are `<server>/tests/run.sh` (stub `security` answering from
  fixture files, stub `mcp-grafana` printing its arguments; `grafana/tests` reuses keychain-env's `security` stub).
  `agent-sandbox` embeds `keychain-env` and `grafana-mcp`, so a change to them also needs an entry under
  `## [Unreleased]` of the launcher's CHANGELOG (a release PR sets the version). The format of `sbx mcp inspect --json` is undocumented and unchecked (no `sbx` here): the setup
  re-registers when it can't confirm the arguments; `claude mcp get`'s text was checked with Claude Code 2.1.
- In the sandbox, shellcheck dies with `commitBuffer: invalid argument` on files with emoji unless the locale is
  UTF-8: run `LC_ALL=C.UTF-8 shellcheck -x ...`.
- `renovate --platform=local --dry-run=extract` (via `npx --package renovate@<version> --`) only sees git-tracked
  files, `renovate.json` included: `git add -N` new files first, or it silently extracts with the default config.
