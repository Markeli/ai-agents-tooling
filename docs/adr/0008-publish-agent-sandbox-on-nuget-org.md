# 0008. Publish agent-sandbox on nuget.org through Trusted Publishing

- Status: Accepted
- Date: 2026-12-19
- Related: [ADR 0003](0003-port-agent-sandbox-to-a-dotnet-tool.md)

## Context

`agent-sandbox` is a .NET global tool (ADR 0003) that the owner builds and installs from a checkout of this repository
(`dotnet cake --target=Install`). Its kits, its MCP server launchers and, through its kits, the reviewer bot's
schedule ship inside the tool, so every host that runs sandboxes needs the matching version, and a version is only as
reproducible as the checkout it was built from. The repository is public and had no license.

The owner's Curiosus libraries are published on nuget.org with NuGet Trusted Publishing: a GitHub Actions job in a
`nuget` environment that deploys from `main` only exchanges its OIDC token for an API key that lives an hour
(`NuGet/login`).

## Decision drivers

- Install and update with one `dotnet tool` command, without a checkout or the .NET SDK's build of the repository.
- A released version is immutable and built by CI from `main`, not on a developer machine.
- No long-lived publishing secret.
- The same release mechanics as the owner's other packages.

## Considered options

### Option 1: Keep building from a checkout

- Good: nothing to set up.
- Bad: no released artifact; what a host runs depends on the checkout and the machine that built it.

### Option 2: GitHub Packages

- Good: next to the repository; the `GITHUB_TOKEN` can publish.
- Bad: installing needs a token with `read:packages` and a NuGet source with credentials on every host, even for a
  public package.

### Option 3: nuget.org through Trusted Publishing

- Good: `dotnet tool install -g AgentSandbox` works with no setup; no long-lived key; the Curiosus workflow already
  does this.
- Bad: public, so the kits' contents (bot names, Keychain item names, the owner's repository URLs) are published
  too. They are already public in this repository and hold no secrets.

## Decision

Chosen option: **nuget.org through Trusted Publishing**, because it alone installs with one command and no
credentials, and needs no long-lived secret. The package keeps its id `AgentSandbox`; the repository gets the MIT
license, which the package declares.

`.github/workflows/agent-sandbox-cli.yml` publishes from `main` the version in `AgentSandbox.csproj`, which
`dotnet cake` already ties to the first `## [x.y.z]` section of the CHANGELOG. A version is published only by the push that
changes `<Version>`, when `## [Unreleased]` is empty and the tag `agent-sandbox.v<version>` doesn't exist yet: then
the `publish` job, in the `nuget` environment, pushes the package the `build` job packed and creates the tag and a
GitHub release with the section's notes. Changes wait under `## [Unreleased]` until a release PR gives them a section
and the version, as for the image. A local build (`dotnet cake --target=Install`) installs only from its own
artifacts, since it keeps the released version number.

## Consequences

- Positive: hosts install and update from nuget.org; each release has a tag and notes.
- Negative: the owner sets up a Trusted Publishing policy on nuget.org, a `nuget` environment and the `NUGET_USER`
  secret once (`sandbox/README.md`); a release whose push fails is completed by re-running the job.
- Follow-ups: the first release, 0.3.0, in its own PR.
