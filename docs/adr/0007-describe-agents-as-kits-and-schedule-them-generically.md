# 0007. Describe agents as kits and schedule them generically

- Status: Accepted
- Date: 2026-12-18
- Related: [spec](../specs/2026-12-18-reviewer-bot.md) (requirements 1, 3, 8),
  [ADR 0003](0003-port-agent-sandbox-to-a-dotnet-tool.md), [ADR 0006](0006-give-the-reviewer-bot-its-own-github-app.md)

## Context

The reviewer bot is a second kind of agent next to `markeli-agent`: its own identity (a GitHub App, a GitLab service
account), its own deny rules, and a command that has to run every 30 seconds. The first implementation added
`agent-sandbox reviewer start|stop|status|tick`, with the reviewer's Keychain items, App, deny rules and skill command
written into the launcher. In review the owner pointed out that the reviewer is really a kit with logic inside, and
that "start" is just running something on a schedule: the next agent of this kind would need another set of commands.

sbx reads only `spec.yaml` in a kit directory (v3 kits: network policy, SSH agent, ports, credentials). It has no
place for what agent-sandbox needs: which Keychain item or App backs each credential, how to set it up, managed
settings to install, a command to run periodically.

## Decision drivers

- A new kind of agent is a new kit directory, not new launcher code.
- What a kit needs lives with the kit, in one directory, reviewed together.
- Setup belongs to creating the sandbox; scheduling is a separate, generic step.
- No new dependency in the tool.

## Considered options

### Option 1: reviewer-specific commands in agent-sandbox

- Good: already written; one command does everything.
- Bad: every new agent kind repeats it; the launcher knows the reviewer's items, App and skill path.

### Option 2: a profile file next to `spec.yaml`, generic creation and `schedule`

- Good: the reviewer is `sandbox/kits/markeli-reviewer-claude/` (`spec.yaml` for sbx, `agent-sandbox.json` and
  `managed-settings.json` for agent-sandbox); the bot's kit gets a profile too, so its secrets stop being constants;
  `agent-sandbox schedule` works for any sandbox and command.
- Bad: `sbx kit validate` sees extra files in the kit directory, unchecked here (no sbx in the agent sandbox); the
  profile is a second format to keep in sync with `spec.yaml` (the `service` names).

### Option 3: profiles in a directory of their own (`sandbox/kit-profiles/<kit>.json`)

- Good: sbx never sees the file.
- Bad: what belongs to one kit is in two places.

## Decision

Chosen option: **a profile file next to `spec.yaml`** (Option 2), the owner's choice, in JSON so that the tool needs no
YAML library. `agent-sandbox --kit <kit>` creates a sandbox from any embedded kit and sets up its secrets in the
terminal while creating it; `agent-sandbox schedule start|stop|status|ls <sandbox>` runs the kit's command (or one
given) through launchd.

## Consequences

- Positive: the reviewer is data, not code; a kit can declare `keychain` and `github-app` secrets, managed settings
  and a schedule; the bot's missing Keychain items are asked for too instead of only being reported.
- Negative: `make validate` on the owner's Mac has to confirm sbx accepts the extra files; the secret kinds and the
  schedule are still implemented in agent-sandbox, so a new kind of secret is code.
- Follow-ups: more secret kinds when a kit needs one; choosing a kit for the bot's own sandboxes is #31.
