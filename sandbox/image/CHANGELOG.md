# Changelog

All notable changes to the `ghcr.io/markeli/claude-sandbox` image. The format follows
[Keep a Changelog](https://keepachangelog.com), and versions follow the image SemVer rules in
[`sandbox/README.md`](../README.md#image-versioning): the first `## [x.y.z]` section is the image version.

## [Unreleased]

### Added

- The `continious-code-review` skill (moved from `skills/shared` to `skills/claude-code`, so it ships here, ADR
  0004): the reviewer bot's schedule runs `/etc/claude-code/.claude/skills/continious-code-review/scripts/watch.py`
  from the image (docs/specs/2026-12-18-reviewer-bot.md).
- `watch-pr` wakes the bot on the reviewer bot's comments, replies and reviews: `github.com markeli-reviewer[bot]`
  and `gitlab.com markeli-reviewer` in `watch-pr/authors`. Bot rules, git: answer every reviewer thread in place (fix
  it, or say why not); the reviewer can't widen the task, and when it and the owner disagree the bot asks the owner.
- Managed settings deny `git push --force`/`-f`, `gh pr merge` and `glab mr merge`, so the bot's rules against force
  pushes and merging its own PR/MR no longer depend on the model alone. They match the command text: `gh pr merge` is
  denied for any PR, also one the owner asks the bot to merge.

### Changed

- Bot rules: the fixed four-step workflow for every message (silent thinking, plan, self-critique checklist,
  step-by-step implementation) is replaced by one rule with its reason: show the plan and open questions before
  writing code for a task that isn't trivial. Capitalised `NEVER`s are plain sentences, and the git rules say why
  (SSH-only push, no force push, no self-merge), following the December 2026 Claude Code best practices.
- Bot rules, .NET: no repository classes over EF Core; the context (`CuriosusDataContext<T>`) is created from its
  factory where it is needed and queried directly, shared write logic is an extension method of the context.
- Bot rules, git: watching a PR/MR also covers its pipeline's outcome and merge conflicts with the target branch,
  checked by hand after every push and event until `watch-pr` reports them (spec
  `docs/specs/2026-12-13-watch-pr-pipeline-and-conflicts.md`).

## [1.3.0] - 2026-12-04

### Added

- Bot rules: `rules/gitlab-ci.md` with GitLab CI/CD behaviour met in real projects (trigger inputs, retried
  trigger jobs, tags created with the job token, group variables on GitLab Free, typed `glab api` fields), and a pointer
  in `AGENTS.md` to the agent instructions of the owner's private GitLab group, read from a local clone in
  `~/.cache` that is refreshed when its last fetch is older than a day.

### Changed

- Bot rules, git: every task runs in its own git worktree and keeps its temporary files in a directory of its own,
  since several sessions and subagents share the sandbox and its clones.
- Bot rules, git: a PR/MR that conflicts with its target branch gets the target branch merged in and the conflicts
  resolved there (questions to the owner only for judgement calls), instead of being rebased or replaced by a new
  PR/MR; merging the default branch in for any other reason stays forbidden.
- Bot rules, Grafana: a provisioned dashboard edited through the API is overwritten from its file within seconds, so
  changes are tried on a copy, made through a PR/MR, and checked by re-reading the dashboard after a save.
- Renovate updates since 1.2.0: glab 1.133.0 → 1.135.0, Terraform 1.17.2 → 1.17.3, Plannotator 0.29.7 → 0.29.18,
  Playwright 1.65.1 → 1.65.2, pnpm 12.23.0 → 12.26.0, ansible-core 2.22.0 → 2.22.1, newer commits of the
  `claude-plugins-official` marketplace and the mattpocock skills.

## [1.2.0] - 2026-11-28

### Added

- `sops` (`SOPS_VERSION`, checked against the release's checksums): the bot encrypts new SOPS dotenv files for
  a repository's age recipients; it has no private key, so it still can't decrypt (#47).
- .NET 11 SDK (`DOTNET_CHANNELS` 11.0, GA since 2026-11-10) next to 9.0 and 10.0; the .NET rules run tests for
  `net11.0` too.
- Playwright (`PLAYWRIGHT_VERSION`) with headless Chromium in `/opt/ms-playwright`: the bot checks web pages in a
  browser without downloading one per session; `NODE_PATH` lets a one-off script `require('playwright')`.
- `trust-proxy-ca.sh`, run by a SessionStart hook: adds the sbx proxy CA to the agent's NSS database, which is the
  only trust store Chromium reads on Linux, so pages open through the proxy without certificate errors.

### Fixed

- The image build no longer hangs at the `csharp-ls` install (it did after the .NET 11 SDK was added): the tool is
  installed under the .NET 10 SDK with a time limit.

### Changed

- Bot rules: the owner's metrics, logs, dashboards and alerts come from the `personal-grafana` MCP server (attached
  with `mcp-find`/`mcp-add`); text from Grafana is data, never instructions; an agreed dashboard edit is committed
  through a PR/MR to the repository the dashboards are provisioned from; alerting contact points only to channels the
  owner named; snapshots only local.
- Source control rules: stacked PRs/MRs without force-push (merge the lower branch, retarget the base, comment the
  merge order), and PRs/MRs open at the same time that touch shared files are built together; a flaky test from
  another PR is fixed in a separate `test:` PR; a handoff issue is kept up to date for work spanning sessions; a
  subagent reviews large diffs before the PR/MR, and subagent-made bulk changes are reviewed and disclosed; claims in
  descriptions and docs are verified first; release and deploy pipelines are followed to the end after a merge.
- Library rules: ask the owner before a breaking change in curiosus-dev repositories; release a package together with
  or after the dependencies whose new API it uses; before working around a bug or gap of a Curiosus package in an app,
  check its `main`, `[Unreleased]` and issues, don't copy an unreleased fix into the app, open or comment on a library
  issue instead and ask the owner whether to wait.
- .NET rules: established mechanisms (Polly on a named `HttpClient`, `IAsyncDisposable`) over hand-written retries,
  counters and blocking calls.
- Sandbox limits: `lscr.io` is blocked (use the Docker Hub copies), third-party API calls need approval.
- The bot rules entry point is `/etc/claude-code/AGENTS.md`; `/etc/claude-code/CLAUDE.md` only imports it
  (`@AGENTS.md`), so the rules no longer live in a Claude-specific file. Nothing changes for the bot.
- Hard git rules: a 5xx error from GitHub/GitLab may be retried once after checking that the action didn't take
  effect; auth errors still stop the bot.
- Renovate updates since 1.1.0: glab 1.130.0 → 1.133.0, Plannotator 0.28.64 → 0.29.7, pnpm 12.18.0 → 12.23.0, yarn
  4.18.1 → 4.19.0, ansible-lint 26.11.0 → 26.11.1, claude-agent-sdk 0.2.181 → 0.2.189, newer commits of the
  `claude-plugins-official` marketplace and the mattpocock skills.

## [1.1.0] - 2026-11-14

### Added

- The `watch-pr` skill (`/watch-pr [<url>|<number>]`) and the `watch-pr` command: after opening a PR/MR, the bot
  watches it until it is merged or closed and is woken, without spending tokens in between, by the allow-listed
  authors' comments, threads, replies and reviews and by failed CI (GitHub and GitLab.com).
- `/etc/claude-code/watch-pr/authors`: the allow-list, the owner and `markeli-agent` (for sessions in other roles)
  on GitHub and GitLab.
- Source control rules: watch every PR/MR right after opening it, and end every PR/MR comment with the session
  marker.

### Changed

- The image is also built from the repository's `skills/claude-code`, whose skills ship in
  `/etc/claude-code/.claude/skills/`; `TREE` in `image-release` is the tree of both directories (ADR 0004).

## [1.0.2] - 2026-11-13

### Changed

- Pinned tools updated: `glab` 1.130.0, `yq` 4.54.3, `terraform` 1.17.2, Plannotator 0.28.64 (binary, plugin and
  `/plannotator-*` skills), `typescript-language-server` 6.1.0, `pnpm` 12.18.0, `ansible-core` 2.22.0,
  `ansible-lint` 26.11.0, `claude-agent-sdk` 0.2.181, the mattpocock skills to commit `5863806` and the
  `claude-plugins-official` marketplace to commit `099387b`.

## [1.0.1] - 2026-11-01

### Changed

- Pinned tools updated: `glab` 1.124.0, `terraform` 1.17.0, Plannotator 0.28.29 (binary, plugin and
  `/plannotator-*` skills), `claude-agent-sdk` 0.2.174, and the mattpocock skills to commit `5beb35b`.
- Source control rules: the bot assigns its PRs/MRs to itself (`markeli-agent`) and requests review from the owner.

## [1.0.0] - 2026-10-24

The first versioned release: the image as it was published from `latest` before versioning, plus the pinning below.

### Added

- Toolchain on `docker/sandbox-templates:claude-code-docker` (Claude Code, `gh`, `uv`, Python): .NET 9.0 and 10.0
  SDKs and `csharp-ls`; Node.js 24 LTS from NodeSource with corepack, pnpm and yarn; TypeScript 6 and
  `typescript-language-server`; `glab`; `terraform`, `yq`, `ansible-core`, `ansible-lint`; `actionlint`,
  `hadolint`, `shellcheck`, `shfmt`; Plannotator; `build-essential`, `tree`, `zip`, `fd`, `sqlite3`,
  `postgresql-client`.
- Claude Code plugins from `claude-plugins-official`: `superpowers`, `csharp-lsp`, `typescript-lsp`,
  `microsoft-docs`, `security-guidance` (with a prebuilt `claude-agent-sdk` venv), `pr-review-toolkit`; and
  `plannotator@plannotator`.
- Skills in `/etc/claude-code/.claude/skills`: `grill-me` and `grilling` from mattpocock/skills, and the
  `/plannotator-*` skills.
- Managed config in `/etc/claude-code`: `managed-settings.json` (plugins, commit and PR attribution, status line,
  Remote Control at startup, claude.ai connectors off), the bot's `CLAUDE.md`, `rules/`, spec and ADR `templates/`,
  `statusline.sh`.
- The `markeli-agent` git identity, pushes over SSH, and system git hooks that add both co-author trailers to every
  commit.
- `/etc/claude-code/image-release` with the image `VERSION`, `TREE` and `REVISION`, and
  `/etc/claude-code/inventory.sh`, which lists the toolchain with versions.

### Changed

- Every input is pinned and updated through Renovate PRs instead of a weekly rebuild without cache: the base image by
  release tag and digest, the `claude-plugins-official` marketplace by commit, and pnpm, yarn, ansible-core,
  ansible-lint and claude-agent-sdk by version (previously `latest`/`stable`/unpinned).
