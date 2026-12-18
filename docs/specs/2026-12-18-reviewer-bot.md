# Reviewer bot with its own identity on GitHub and GitLab

- Status: Approved
- Date: 2026-12-18
- ADRs: [0006](../adr/0006-give-the-reviewer-bot-its-own-github-app.md) (introduced)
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

- `agent-sandbox reviewer`: one reviewer sandbox with the reviewer's secrets and kit, run every 30 seconds by a
  `launchd` job; a command that mints a GitHub App installation token for `sbx secret set --command`.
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

1. `agent-sandbox reviewer start` creates (once) the reviewer sandbox `markeli-reviewer` and installs and loads the
   `launchd` job of requirement 8. The sandbox is created like the bot's (same image), but:
   - with a workspace on the Mac (the default): in direct mode (#10) over a directory of its own, by default
     `~/.local/share/agent-sandbox/reviewer/` (`--workspace DIR` for another one, which must exist and must not be
     inside a git repository); the skill keeps its clones of the reviewed repositories, its state and its reports there,
     so they survive a recreate and can be read on the Mac; never over the owner's working trees;
   - or without one (`--no-workspace`): `sbx create` with no path, and the skill keeps the same files in the
     sandbox's own file system, under `/home/agent/reviewer/`; nothing on the Mac is writable from the sandbox, and
     a recreate loses the clones (fetched again), the state (PRs/MRs may be reviewed again) and the reports;
   - with the kit `markeli-reviewer-claude` (requirement 3) instead of `markeli-agent-claude`;
   - with two sandbox-scoped secrets instead of the bot's:
     - `github`: `--command '<agent-sandbox> github-app-token --app-id <id> --installation-id <id> --key-item
       agent/reviewer-github-app' --refresh 50m`, where `<agent-sandbox>` is the absolute path of the running tool
       (sbx runs command secrets from a temporary directory and wants an absolute helper path outside shared mounts);
     - `gitlab`: `--command` with the Keychain lookup of `agent/reviewer-gitlab`, like the bot's secrets.

   Before anything else `start` makes sure the App and the service account are set up, and asks in the terminal for
   what is missing (changed during implementation, at the owner's request: a setup wizard instead of steps by hand):
   - the App ID, after printing a link that creates the App with its permissions filled in (GitHub's URL parameters
     for registering an App); it is saved in `~/.config/agent-sandbox/reviewer.json`;
   - the path to the App's `.pem`, stored base64-encoded in the Keychain through `security -i` (the value never
     appears in a process's arguments), and the file deleted if the owner agrees;
   - the installation ID, found with the App's JWT (`GET /app/installations`): one is taken, several are offered, none
     waits for the owner to install the App; saved with the App ID;
   - the service account's token, read without echo and stored in the Keychain.

   `AGENT_REVIEWER_GITHUB_APP_ID` and `AGENT_REVIEWER_GITHUB_INSTALLATION_ID` still override the saved ids. The ids
   are written into the secret's command, so the `launchd` job doesn't need them. Without a terminal, a missing piece
   stops `start` before `sbx create` with what is missing.
   `start --recreate [--yes] [--force-pull]` replaces the sandbox as `--recreate` does for the bot's, and is how the
   reviewer moves between the two modes; `start` on an existing sandbox made the other way stops and says so.
   `agent-sandbox reviewer stop` unloads the job and leaves the sandbox; `agent-sandbox reviewer status` shows whether
   the job is loaded, the last run's time and exit code, the count of failed runs in a row and the log's last lines.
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

   The reviewer gets managed settings of its own on top of the image's: the image ships
   `/etc/claude-code/roles/reviewer.json` (`sandbox/image/roles/reviewer.json`) with `permissions.deny` for
   `Bash(git push*)`, `Bash(git * push*)`, `Bash(git commit*)` and `Bash(git * commit*)`, and `agent-sandbox
   reviewer start` copies it with `sbx exec markeli-reviewer sudo install …` to
   `/etc/claude-code/managed-settings.d/50-reviewer.json` before loading the job (a kit install hook was the first
   idea, but sbx doesn't document the hook's user or the `files` schema; `sbx exec` is known to work). Claude Code
   merges that drop-in directory after `managed-settings.json` (checked with 2.1.306: a deny rule in a drop-in blocked
   its command under `--dangerously-skip-permissions`), so the rules apply to every `claude` process in the reviewer
   sandbox, the watcher's `claude -p` runs included, and can't be overridden by user, project or command-line
   settings. The bot's sandbox has no drop-in and keeps pushing and committing.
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
8. A `launchd` user agent, `~/Library/LaunchAgents/com.github.markeli.agent-sandbox.reviewer.plist`, runs
   `<agent-sandbox> reviewer tick` every 30 seconds (`StartInterval`), logging to
   `~/Library/Logs/agent-sandbox/reviewer.log`. `tick`:
   - runs `sbx exec markeli-reviewer python3 <skill>/scripts/watch.py run --once --publish` in the reviewer's
     directory (the workspace, or `/home/agent/reviewer/` without one); `sbx exec` starts a stopped sandbox first;
   - `run --once` polls once, works through what is ready and exits; when another run still holds the skill's lock
     (a review takes minutes), it exits 0 at once, so ticks never pile up;
   - records the exit code; after three failed runs in a row it shows a macOS notification (`osascript -e 'display
     notification …'`) with the log's path, once until a run succeeds again.
   A crash of the skill, a stopped sandbox or a restarted Mac costs at most one tick: there is no long-running process
   inside the sandbox to lose. The skill's state stays in the reviewer's directory between runs.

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
agent-sandbox reviewer start [--workspace DIR | --no-workspace] [--recreate] [--yes] [--force-pull]
agent-sandbox reviewer stop
agent-sandbox reviewer status
agent-sandbox reviewer tick                    # run by launchd
agent-sandbox github-app-token --app-id ID --installation-id ID --key-item ITEM
```

Host configuration:

| Name                                    | Where       | Value                                       |
|-----------------------------------------|-------------|---------------------------------------------|
| `AppId`, `InstallationId`               | config file | the App's ids, written by `reviewer start`  |
| `AGENT_REVIEWER_GITHUB_APP_ID`          | environment | optional, overrides `AppId`                 |
| `AGENT_REVIEWER_GITHUB_INSTALLATION_ID` | environment | optional, overrides `InstallationId`        |
| `agent/reviewer-github-app`             | Keychain    | the App's private key, base64-encoded PEM   |
| `agent/reviewer-gitlab`                 | Keychain    | the service account's personal access token |

The config file is `~/.config/agent-sandbox/reviewer.json` (`$XDG_CONFIG_HOME/agent-sandbox/reviewer.json`).

## Edge cases and failure modes

- The image has no `/etc/claude-code/roles/reviewer.json` (an image older than the reviewer's) → `agent-sandbox
  reviewer start` stops before loading the job and says the image needs it.
- A repository leaves the App's installation, or the service account loses its project → the repository's PRs/MRs
  are no longer listed; the skill logs that it can't reach the ones it tracked and stops replying in them.
- Every tick fails (no network, sbx not running, a broken token) → one notification after three failed runs,
  none for the rest of the streak; `agent-sandbox reviewer status` and the log say why.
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

- `agent-sandbox` unit tests with the fake process runner and secret store: `reviewer start` creates `markeli-reviewer`
  in direct mode over the default or given directory, or without a path with `--no-workspace`, a `--workspace` inside a
  git repository refused, a mode switch refused without `--recreate`, the reviewer kit, the two `sbx secret set` calls
  (command, `--refresh 50m`, `--sandbox`), the bot's secrets not bound, the missing variable and Keychain item errors,
  the plist written and `launchctl bootstrap`/`bootout` called; `tick` with the skill succeeding, busy and failing, and
  the notification after the third failure only.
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
   approving, the image (`watch-pr` authors, the bot rule, `roles/reviewer.json`, the skill, which `tick` runs from the
   image; image CHANGELOG). #10 comes first for the workspace mode.
4. The owner updates `agent-sandbox`, runs `agent-sandbox reviewer start`, installs the App on the repositories to
   review and decides on branch protection.

## Open questions

None.

## Appendix: owner setup

`agent-sandbox reviewer start` in a terminal walks through these steps and stores what they produce; below is what
it asks for, and how to do it by hand.

GitHub App (personal account → Settings → Developer settings → GitHub Apps → New GitHub App; `reviewer start`
prints a link with all of this filled in):

- GitHub App name: `markeli-reviewer`; Homepage URL: `https://github.com/Markeli/ai-agents-tooling`.
- Webhook: clear Active.
- Repository permissions: Pull requests Read and write; Contents Read-only; Issues Read-only (label events);
  Checks Read-only; Metadata Read-only (set automatically). Nothing else, no account permissions.
- Where can this GitHub App be installed: Only on this account. Create.
- Note the App ID. Private keys → Generate a private key; a `.pem` file downloads.
- Install App → your account → Only select repositories. After saving, the URL ends with the installation id
  (`https://github.com/settings/installations/<id>`).
- `reviewer start` then asks for the App ID and the `.pem` path and finds the installation. By hand instead:

  ```bash
  security add-generic-password -a "$USER" -s agent/reviewer-github-app -w "$(base64 -i ~/Downloads/<file>.pem)"
  rm ~/Downloads/<file>.pem
  mkdir -p ~/.config/agent-sandbox
  echo '{"AppId":"<app id>","InstallationId":"<installation id>"}' > ~/.config/agent-sandbox/reviewer.json
  ```

- In each repository's settings decide whether the App's approval counts (Rules or branch protection). If it does,
  turn on "Dismiss stale pull request approvals when new commits are pushed" there too (requirement 5).

GitLab service account `markeli-reviewer`:

- Create it in the group, add it to the projects with the Developer role (it approves MRs) and create a personal
  access token with the `api` scope; `reviewer start` asks for the token. By hand instead:

  ```bash
  security add-generic-password -a "$USER" -s agent/reviewer-gitlab -w '<token>'
  ```

- In a project where its approval counts, turn on "Remove all approvals when commits are added to the source branch"
  (requirement 5). Approval settings need GitLab Premium; on GitLab Free approvals don't gate merges, and the
  reviewer's withdrawal is all there is.
