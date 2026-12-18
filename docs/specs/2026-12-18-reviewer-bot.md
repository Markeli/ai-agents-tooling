# Reviewer bot with its own identity on GitHub and GitLab

- Status: Approved
- Date: 2026-12-18
- ADRs: [0006](../adr/0006-give-the-reviewer-bot-its-own-github-app.md),
  [0007](../adr/0007-describe-agents-as-kits-and-schedule-them-generically.md) (introduced)
- Depends on: [#64](https://github.com/Markeli/ai-agents-tooling/pull/64), the `continious-code-review` skill;
  [#10](https://github.com/Markeli/ai-agents-tooling/issues/10), direct-mode sandboxes (only for a workspace on the Mac)

## Problem and goal

The owner runs a sandbox session that reviews PRs/MRs with the skill from #64. It can only post as the identity of
its sandbox: `markeli-agent`, which also writes the code, or the owner. In a thread nobody can tell the reviewer from
the author, the bot that wrote the code isn't woken by the review, and an approval can't be told apart from the
owner's.

Goal: the reviewer posts and approves as an identity of its own (`markeli-reviewer[bot]` on GitHub, the
`markeli-reviewer` service account on GitLab), in one sandbox for all repositories on the same Mac as the other
sandboxes, started with one `agent-sandbox` command and kept going by `launchd` even when a run fails. It approves when
it agrees with the change; whether that approval counts for merging is set by the owner in each repository.

## Scope

In scope:

- `agent-sandbox`, generic (ADR 0007): sandboxes from any embedded kit (`--kit`, `--no-workspace`), whose
  `agent-sandbox.yaml` names the secrets set up while the sandbox is created and its managed settings;
  `agent-sandbox schedule` to run a command in a sandbox every N seconds through `launchd`; a command that mints a
  GitHub App installation token for `sbx secret set --command`. Nothing in it is specific to the reviewer.
- `sandbox/kits/markeli-reviewer-claude/`: an sbx kit for the reviewer; the bot's kit
  `markeli-claude` is renamed `markeli-agent-claude` to match (Makefile, README, `agent-sandbox` and its tests).
- The review skill from #64: GitHub support, all repositories the reviewer can see, a single pass per run
  (`run --once`), which PRs/MRs it takes, approving.
- The bot's side: the reviewer in the `watch-pr` authors, and a rule on how `markeli-agent` handles its comments.
- Owner setup: the GitHub App, the GitLab service account, the Keychain items (Appendix).

Out of scope (non-goals):

- Running the reviewer on another host or in CI; the first iteration shares the Mac with the other sandboxes.
- A host daemon that polls GitHub/GitLab itself and lets the sandbox sleep between events: a later spec, if the VM's
  memory matters.
- Branch protection settings: the owner decides per repository whether the reviewer's approval counts.
- Merging, pushing, labelling or changing reviewers from the reviewer; reviewing repositories of other owners.
- Linux and Windows hosts (`agent-sandbox` is macOS-only, issue #28).

## Requirements

Functional:

1. The reviewer is a kit, and the commands that use it are generic (ADR 0007; changed during implementation, at the
   owner's request, from reviewer-specific `agent-sandbox reviewer start|stop|status`):

   ```bash
   agent-sandbox --kit markeli-reviewer-claude [--no-workspace] [--recreate]   # create the sandbox, ask for secrets
   agent-sandbox schedule start markeli-reviewer                               # run the kit's command every 30 s
   ```

   `agent-sandbox --kit <kit>` reads the kit's `agent-sandbox.yaml` (requirement 3). Without a PATH it takes the kit's
   name (`markeli-reviewer`) and workspace (`~/.local/share/agent-sandbox/reviewer/`, made if needed and mounted in
   direct mode, #10; never the owner's working trees), or with `--no-workspace` no path at all (`sbx create` without
   one: nothing on the Mac is writable from the sandbox, and a recreate loses the clones, the state and the reports).
   While the sandbox is created it sets up the kit's secrets, asking in the terminal for what is missing:
   - a `github-app` secret: a link that registers the App with the kit's settings filled in (GitHub's URL parameters),
     the App ID, the path to the `.pem` (stored base64-encoded in the Keychain through `security -i`, so the value
     never appears in a process's arguments; the file deleted if the owner agrees), and the installation, found with
     the App's JWT (`GET /app/installations`: one is taken, several are offered, none waits for the install). The ids
     are saved in `~/.config/agent-sandbox/github-apps.json` and written into the secret's command,
     `'<agent-sandbox>' github-app-token --app-id … --installation-id … --key-item …` with `--refresh 50m`, where
     `<agent-sandbox>` is the dotnet tool shim (sbx runs command secrets from a temporary directory and wants an
     absolute helper path);
   - a `keychain` secret: the value, read without echo.

   Without a terminal a missing secret stops before `sbx create`, and before `sbx rm` with `--recreate`. On every run,
   not only after `sbx create`, it installs the kit's managed settings and stops before attaching if that fails;
   `schedule start` installs them too before loading the job. `--recreate` pauses the sandbox's schedule before
   removing it and resumes it after the managed settings are in, with the same command and interval in the new
   sandbox's working directory. An existing sandbox created from another kit (the kit path `sbx inspect` lists) is
   not attached to: its network, credentials and SSH agent came from that kit; `--recreate` replaces it.
2. `agent-sandbox github-app-token --app-id <id> --installation-id <id> --key-item <item>` prints a GitHub App
   installation token and nothing else on stdout:
   - reads the private key from the Keychain item, which holds the PEM file base64-encoded so that the value is one
     line (`security -w` prints a value with line breaks as hex);
   - signs a JWT with RS256 (`iss` the app id, `iat` 60 seconds ago against clock skew, `exp` 9 minutes ahead);
   - `POST https://api.github.com/app/installations/<id>/access_tokens` asking only for `pull_requests: write`,
     `contents: read`, `issues: read`, `checks: read`, `metadata: read`;
   - on any error writes `agent-sandbox: <message>` to stderr (GitHub's message, never the key or the JWT) and exits 1.
3. `sandbox/kits/markeli-reviewer-claude/spec.yaml`, embedded in `agent-sandbox` like `markeli-agent-claude`: a v3
   mixin for the published `claude` kit with the same network allow-list and `gitlab` credential as
   `markeli-agent-claude`, including the bot's SSH agent for `git@github.com` and `git@gitlab.com`, so the skill
   fetches PR/MR heads with git over SSH as #64 does, incrementally. It leaves out the Plannotator port. A kit of its
   own lets the reviewer drop the SSH agent later without touching the bot's kit.

   The kit's `agent-sandbox.yaml` (read by agent-sandbox only; sbx reads `spec.yaml`) names the sandbox
   `markeli-reviewer`, its workspace, its secrets (`github`: a GitHub App `markeli-reviewer` with Pull requests write,
   Contents, Issues and Checks read; `gitlab`: the service account's token), its managed settings and its schedule
   (every 30 seconds, one pass of the review skill). The kit's `managed-settings.json` denies `Bash(git push*)`,
   `Bash(git * push*)`, `Bash(git commit*)` and `Bash(git * commit*)`; agent-sandbox installs it with `sbx exec … sudo
   install` as `/etc/claude-code/managed-settings.d/50-markeli-reviewer-claude.json` (a kit install hook was the first
   idea, but sbx doesn't document the hook's user or the `files` schema). Claude Code merges that directory after
   `managed-settings.json` (checked with 2.1.306: a deny rule in a drop-in blocked its command under
   `--dangerously-skip-permissions`), so the rules apply to every `claude` process in the reviewer sandbox, the
   watcher's `claude -p` runs included, and can't be overridden by user, project or command-line settings. The bot's
   sandbox has no drop-in and keeps pushing and committing.
4. The review skill reviews every repository the reviewer can reach: on GitHub the repositories of the App's
   installation (`GET /installation/repositories`), on GitLab the MRs that name it as a reviewer in any project
   (`GET /merge_requests?scope=all&state=opened&reviewer_username=markeli-reviewer`). It clones a repository into its
   directory over SSH the first time it needs it and fetches only the heads it reviews after that. On GitHub it takes
   an open, non-draft PR when:
   - its author is `markeli-agent`, or
   - it has the label `agent-review` and the last `labeled` event for that label is by the owner (`Markeli`); a label
     set by anyone else is ignored.
   On GitLab it takes an open, non-draft MR whose reviewers include the reviewer's own user (the `reviewer` role of
   #64, with the service account as the user). Once taken, a PR/MR stays tracked for the reviewer's own threads as in
   #64, also after the request is withdrawn (the label or the reviewer assignment removed): on each new head it
   re-checks only its open threads, within the same run budget, and replies in them, but doesn't review the whole
   change and doesn't approve. It reviews and may approve again once it is requested again.
5. The skill approves when it agrees: the review of the current head commit has no findings and none of the
   reviewer's own threads is open. The decision is made from the stored result of that head's review and the threads'
   current state, without a model call: when GitHub doesn't let the App resolve a thread whose fix it confirmed and the
   owner resolves it by hand, the next run approves the same head if nothing else is open and the request still
   stands.
   - GitHub: `POST /repos/{owner}/{repo}/pulls/{n}/reviews` with `event: APPROVE` and `commit_id` set to the reviewed
     head; GitLab: `POST /projects/:id/merge_requests/:iid/approve` with `sha` set to the reviewed head.
   - No second approval of a head it has already approved.
   - An approval covers only the head it names. As soon as a run sees a newer head than the one it approved, it
     withdraws the approval before anything else, whether or not it can review the new head (budget spent, model
     unavailable, request withdrawn): on GitLab `unapprove`; on GitHub a dismissal of its own approval
     (`PUT .../reviews/{id}/dismissals`) when GitHub allows one, otherwise a `COMMENT` review that says the approval
     of `<sha>` doesn't cover `<new sha>`. It approves the new head only after reviewing it.
   - The reviewer's withdrawal can come up to one tick late or fail, so a repository where its approval counts must
     also have the platform drop stale approvals: GitHub "Dismiss stale pull request approvals when new commits are
     pushed" (branch protection or ruleset), GitLab "Remove all approvals when commits are added to the source
     branch". That setting is the guarantee and the withdrawal the second line; where the approval doesn't count,
     the withdrawal alone keeps the PR/MR from showing a stale approval.
6. The reviewer never requests changes, merges, pushes, closes, labels or changes reviewers. Its findings stay comments.
7. `sandbox/image/watch-pr/authors` lists `github.com markeli-reviewer[bot]` and `gitlab.com markeli-reviewer`, so the
   reviewer's comments, replies and reviews wake the bot's `watch-pr`. `rules/source-control.md` tells the bot to
   answer every reviewer thread in place: fix it, or say why not. The reviewer is a reviewer, not the owner: it can't
   widen the task, and when the two disagree the bot asks the owner instead of following either side.
8. `agent-sandbox schedule start <sandbox> [--every SECONDS] [-- COMMAND]` loads the `launchd` user agent
   `~/Library/LaunchAgents/com.github.markeli.agent-sandbox.schedule.<sandbox>.plist`; without `--every` and a command
   it takes the ones of the kit the sandbox was created from (the kit path `sbx inspect` lists). Every `StartInterval`
   seconds it runs `<agent-sandbox> schedule tick`, logging to `~/Library/Logs/agent-sandbox/<sandbox>.log`. `tick`:
   - restores the bot's SSH agent, which a restart leaves gone while its socket file stays: the job gets the agent's
     socket and key (`AGENT_SSH_SOCK`, `AGENT_SSH_KEY`) and the state directory (`XDG_DATA_HOME`) `schedule start` was
     run with, as launchd doesn't pass the shell's environment;
   - runs the command with `sbx exec` in the sandbox's working directory (its workspace, or `/home/agent/workspace`
     without one); `sbx exec` starts a stopped sandbox first;
   - for the reviewer, `run --once` polls once, works through what is ready and exits; when another run still holds
     the skill's lock (a review takes minutes), it exits 0 at once; launchd doesn't start a job again while it runs;
   - records the exit code; after three failed runs in a row it shows a macOS notification with the log's path, once
     until a run succeeds again.
   `schedule stop` unloads the job, checks it is gone (or fails and keeps the file) and removes its file; `schedule
   status` shows whether it is loaded, the last run, the failed runs in a row and the log's last lines (control
   characters as `?`); `schedule ls` lists the jobs. A crash of the command, a stopped sandbox or a restarted Mac costs
   at most one interval.

Non-functional:

1. The App's private key and the service account's token stay in the host's Keychain; inside the VM the proxy
   injects a token the reviewer can't read, as it does for `markeli-agent`.
2. A GitHub installation token lives one hour; the 50-minute refresh renews it before it expires.
3. The skill's run budget from #64 (at most three model runs per PR/MR unless a P0 is open) also bounds the
   back-and-forth between the reviewer and the bot.

## Acceptance scenarios

```gherkin
Scenario: The bot's PR is reviewed and approved
  Given the reviewer is started and the App is installed on the repository
  And markeli-agent opens a PR
  When the reviewer finds nothing
  Then markeli-reviewer[bot] approves the PR at its head commit
  And the owner sees the approval next to their own review state

Scenario: A finding is fixed and then approved
  Given markeli-reviewer[bot] left a finding on a PR of markeli-agent
  When watch-pr wakes the bot with that comment
  And the bot pushes a fix and replies in the thread
  Then the reviewer confirms the fix, resolves its thread and approves the new head

Scenario: The owner's PR is reviewed only on request
  Given the owner opens a PR on GitHub
  Then the reviewer doesn't review it
  When the owner adds the label "agent-review"
  Then the reviewer reviews it

Scenario: A label set by someone else is ignored
  Given markeli-agent adds the label "agent-review" to the owner's PR
  Then the reviewer doesn't review it

Scenario: GitLab needs an explicit reviewer
  Given an MR on GitLab.com whose reviewers don't include markeli-reviewer
  Then the reviewer doesn't review it
  When the owner adds markeli-reviewer as a reviewer
  Then the reviewer reviews it and approves it when it agrees

Scenario: An approval stops holding
  Given markeli-reviewer approved head A of an MR
  When head B gets a finding
  Then the reviewer unapproves the MR and posts the finding

Scenario: An approval is withdrawn even when the new head can't be reviewed
  Given markeli-reviewer approved head A of an MR and its run budget for the MR is spent
  When head B is pushed
  Then the next run unapproves the MR without calling the model

Scenario: A thread resolved by the owner unblocks the approval
  Given the reviewer confirmed the fix of its finding on head B but couldn't resolve the thread
  When the owner resolves the thread
  Then the next run approves head B without calling the model

Scenario: A withdrawn request
  Given the reviewer has an open thread on a PR and the owner removes the "agent-review" label
  When head C fixes the finding
  Then the reviewer confirms the fix in its thread
  And it doesn't approve the PR
```

## Contracts

Command line:

```text
agent-sandbox [--kit KIT] [--direct | --direct-repo | --no-workspace] [--recreate] [--yes] [--force-pull]
              [--name NAME] [PATH]
agent-sandbox schedule start SANDBOX [--every SECONDS] [-- COMMAND]
agent-sandbox schedule stop|status SANDBOX
agent-sandbox schedule ls
agent-sandbox schedule tick SANDBOX --directory DIR --command COMMAND        # run by launchd
agent-sandbox github-app-token --app-id ID --installation-id ID --key-item ITEM
```

Kit profile, `sandbox/kits/<kit>/agent-sandbox.yaml`:

```yaml
name: markeli-reviewer
workspace: ~/.local/share/agent-sandbox/reviewer
secrets:
  - {service: github, type: github-app, item: agent/reviewer-github-app, refresh: 50m, prompt: …,
     app: {name: markeli-reviewer, url: …, permissions: {pull_requests: write, contents: read}}}
  - {service: gitlab, type: keychain, item: agent/reviewer-gitlab, prompt: …}
managedSettings: managed-settings.json
schedule: {every: 30, command: python3 …/watch.py run --once --publish}
```

Loading a kit checks its profile against `spec.yaml`: every secret's service is a `credential@1` the spec declares or
one of sbx's built-in services, and every non-optional credential of the spec has a secret.

Host configuration:

| Name                                       | Where    | Value                                                 |
|--------------------------------------------|----------|-------------------------------------------------------|
| `~/.config/agent-sandbox/github-apps.json` | file     | the Apps' ids per Keychain item, written by the setup |
| `agent/reviewer-github-app`                | Keychain | the App's private key, base64-encoded PEM             |
| `agent/reviewer-gitlab`                    | Keychain | the service account's personal access token           |

## Edge cases and failure modes

- Installing the managed settings fails (no `sudo`, no `base64` in the image) → creating the sandbox stops with the
  error; the schedule isn't started.
- A repository leaves the App's installation, or the service account loses its project → the repository's PRs/MRs
  are no longer listed; the skill logs that it can't reach the ones it tracked and stops replying in them.
- Every tick fails (no network, sbx not running, a broken token) → one notification after three failed runs,
  none for the rest of the streak; `agent-sandbox schedule status markeli-reviewer` and the log say why.
- The Mac sleeps or the owner is logged out → `launchd` runs no ticks; the next tick after waking catches up, since
  the skill works from the current state of each PR/MR, not from missed events.
- Minting fails (clock skew, revoked key, GitHub down) → sbx keeps the last token until it expires; then requests fail
  with 401 and the skill logs it; `agent-sandbox github-app-token` run by hand shows GitHub's message.
- The head moves between the review and the approval → the skill compares the head right before approving and
  reviews the new head instead of approving the old one.
- The App can't resolve a review thread with these permissions (GraphQL `resolveReviewThread`) → the reviewer replies
  that the fix is confirmed and leaves resolving to the owner; the implementation PR says which one happened.
- GitHub refuses the dismissal of the reviewer's own approval (on a protected branch only admins and the listed
  people may dismiss) → the `COMMENT` review still says the approval no longer holds; the owner can turn on
  "Dismiss stale pull request approvals".
- The reviewer and the bot keep disagreeing → the budget stops new reviews; the bot asks the owner (requirement 7).

Same host, first iteration:

- The reviewer sandbox holds the bot's SSH key (requirement 3), so a push from it over SSH lands as `markeli-agent` and
  GitHub/GitLab can't tell it from the bot's own. The reviewer's deny rules (requirement 3) only match the text of
  Claude's Bash commands: `sh -c 'git push'`, a script the model writes, or the watcher's own `git` calls aren't
  covered, and the agent's passwordless `sudo` could remove the drop-in. Accepted for the first iteration, because the
  reviewer's watcher only fetches, its model runs read-only (#64), and the owner approves every merge. Over HTTPS the
  reviewer is itself: the App has no `contents: write`; the GitLab service account's `api` token with the Developer role
  could write to unprotected branches through the API. Dropping the SSH agent from the reviewer kit closes the SSH part.
- Both sandboxes use the owner's Claude subscription and share its rate limits.

## Test plan

- `agent-sandbox` unit tests with the fake process runner and secret store: a sandbox from a kit with its name,
  workspace (direct mode) or none, secrets (Keychain lookup, `github-app-token` with `--refresh 50m`) and managed
  settings; the setup asking for each kind of secret, choosing an installation, waiting for one, refusing a bad
  `.pem`, and naming what is missing without a terminal; `--recreate` checking secrets before `sbx rm` and pausing the
  schedule; `schedule start` from the kit or the command line, `stop` (also when the job stays loaded), `status`,
  `ls`, `tick` restoring the SSH agent, succeeding and failing, and the notification once per streak; every embedded
  kit's profile valid.
- The kit: `make validate` on the owner's host (no `sbx` in the agent sandbox).
- `github-app-token`: JWT claims and RS256 signature checked against a test key; the HTTP call against a stub handler
  (request path, body, `Authorization: Bearer <jwt>`); errors without the key or JWT in the output.
- The skill: GitHub candidates (author, label by the owner, label by someone else, draft) across several
  repositories, GitLab candidates across projects, `run --once` with the lock held, and approving (agree, head moved,
  finding after an approval) against a faked API, as #64 does for GitLab.
- `watch-pr` tests: a reviewer comment without a marker is an event.
- By hand, before merging the implementation: in the reviewer sandbox `git push` and `git commit` are denied, also
  in a `claude -p` run, and in the bot's sandbox they aren't; a token from the real App; the reviewer approving a test
  PR on GitHub and an MR on GitLab.com; whether the approval counts when the owner turns that on, written into the PR.

## Rollout

1. The owner creates the App and the service account and fills the Keychain (Appendix).
2. #64 is merged.
3. Implementation PRs: `agent-sandbox` with the reviewer kit (minor version, CHANGELOG), the skill's GitHub support and
   approving, the image (`watch-pr` authors, the bot rule, the skill, which the schedule runs from the image; image
   CHANGELOG). #10 comes first for the workspace mode.
4. The owner updates `agent-sandbox`, runs `agent-sandbox --kit markeli-reviewer-claude` and `agent-sandbox schedule
   start markeli-reviewer`, installs the App on the repositories to review and decides on branch protection.

## Open questions

None.

## Appendix: owner setup

`agent-sandbox --kit markeli-reviewer-claude` in a terminal walks through these steps and stores what they produce;
below is what it asks for, and how to do it by hand.

GitHub App (personal account → Settings → Developer settings → GitHub Apps → New GitHub App; the setup prints a
link with all of this filled in):

- GitHub App name: `markeli-reviewer`; Homepage URL: `https://github.com/Markeli/ai-agents-tooling`.
- Webhook: clear Active.
- Repository permissions: Pull requests Read and write; Contents Read-only; Issues Read-only (label events);
  Checks Read-only; Metadata Read-only (set automatically). Nothing else, no account permissions.
- Where can this GitHub App be installed: Only on this account. Create.
- Note the App ID. Private keys → Generate a private key; a `.pem` file downloads.
- Install App → your account → Only select repositories. After saving, the URL ends with the installation id
  (`https://github.com/settings/installations/<id>`).
- The setup then asks for the App ID and the `.pem` path and finds the installation. By hand instead:

  ```bash
  security add-generic-password -a "$USER" -s agent/reviewer-github-app -w "$(base64 -i ~/Downloads/<file>.pem)"
  rm ~/Downloads/<file>.pem
  mkdir -p ~/.config/agent-sandbox
  echo '{"agent/reviewer-github-app":{"AppId":"<app id>","InstallationId":"<installation id>"}}' \
    > ~/.config/agent-sandbox/github-apps.json
  ```

- In each repository's settings decide whether the App's approval counts (Rules or branch protection). If it does,
  turn on "Dismiss stale pull request approvals when new commits are pushed" there too (requirement 5).

GitLab service account `markeli-reviewer`:

- Create it in the group, add it to the projects with the Developer role (it approves MRs) and create a personal
  access token with the `api` scope; the setup asks for the token. By hand instead:

  ```bash
  security add-generic-password -a "$USER" -s agent/reviewer-gitlab -w '<token>'
  ```

- In a project where its approval counts, turn on "Remove all approvals when commits are added to the source branch"
  (requirement 5). Approval settings need GitLab Premium; on GitLab Free approvals don't gate merges, and the
  reviewer's withdrawal is all there is.
