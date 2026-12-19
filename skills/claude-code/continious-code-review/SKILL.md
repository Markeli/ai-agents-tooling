---
name: continious-code-review
description: Start, inspect, or stop a GitLab merge request or GitHub pull request reviewer that polls every 30 seconds (or makes one pass for a schedule), uses a separate Claude session to compare code with specs and ADRs, rechecks its review threads after fixes, and can approve a clean head.
---

# Continuous code review

Run the script from the GitLab checkout. A request to start this skill starts the background watcher.

```bash
python3 <skill-directory>/scripts/watch.py start --role both --publish
```

Expand the installed skill directory in the command. Use the requested GitLab username and role if supplied. Omit `--user` to use the current glab identity. `both` watches Reviewers and Assignees. The reviewer runs in a separate read-only Claude Code session with Opus and medium effort. Pass `--model` to override Opus.

`start` prints the log and output directory. Review one commit at a time while the watcher polls. Existing open non-draft assignments are picked up on startup. A new commit or merge base can trigger another review. The watcher runs the model at most three times per MR unless the latest iteration found or confirmed an outstanding P0. After the limit, no new model call is made unless the latest result has that P0. Earlier runs count across model changes and restarts. A started call counts even if it fails, and the same revision is not retried. Pending publication does not call the model again. The watcher runs locally until stopped. It requires Python 3.12+, Git with SSH access to the project, glab, and an authenticated Claude Code CLI.

Use `list` to check GitLab without running the model. Use `status` or `stop` from the same repo to inspect or stop the watcher. `stop` lets the current run finish evaluating but prevents further publication once the stop is observed.

With `--publish` the script posts confirmed findings, replies to its own threads, and resolves a thread only when its fix is confirmed. It never merges an MR. It continues tracking its open threads if the assignment is removed, but then rechecks only those threads. Existing human threads are read as context. Omit `--publish` for local reports only. Run `claude auth status` and `glab auth status` if authentication fails.

## Approvals

`--approve` (with `--publish`) approves the head it reviewed when the review found nothing and none of its own threads is open, while it is still assigned. The approval is pinned to that commit (`sha`), and decided from the stored review without a new model call, so a thread the owner resolves by hand unblocks it on the next poll. Every poll first withdraws an approval of an older head (`unapprove`), even when the new head can't be reviewed or the bot is no longer assigned: an approved MR is visited until it is merged, also when it was closed and reopened. When the withdrawal fails while the approval still stands, the pass fails and the next one tries again. Approved MRs are checked first in every pass, before any review, and the withdrawal works without `--approve` too. An approval the platform refuses (no right to approve in that project, or the head moved) isn't retried for the same head. Projects where the approval counts should also turn on "Remove all approvals when commits are added to the source branch" on GitLab, "Dismiss stale pull request approvals when new commits are pushed" on GitHub (docs/specs/2026-12-18-reviewer-bot.md, requirement 5).

## GitHub

`--platform github` reviews pull requests through `gh api`, as a GitHub App's installation token or any other token `gh` sends. A token of an App can't read its own login, so `--user` names it (`<app slug>[bot]`), and an App can't be a requested reviewer, so a PR is requested by its author (`--author`, repeatable) or by a label whose last `labeled` event is by the named user (`--label agent-review --label-by Markeli`; the label set by anyone else doesn't count). `--role` doesn't apply.

```bash
python3 <skill-directory>/scripts/watch.py run --once --publish --approve --all-projects --platform github \
  --user 'markeli-reviewer[bot]' --author markeli-agent --label agent-review --label-by Markeli
```

The review covers the diff from the merge base (from GitHub's compare). A finding goes on its line when the line was added, on its file when the file changed elsewhere, and otherwise into a comment on the PR. Such a comment counts as an open thread of the bot: it is rechecked on new heads, answered with a comment that links it, closed by a comment with a resolved marker once its fix is confirmed, and blocks the approval until then. A pass costs about one call per repository of the installation plus three or four per requested PR that isn't approved at its current head (merge bases are kept in `merge-bases.json`); against the installation's 5,000 requests an hour, many repositories need a longer `--every`. Replies and resolving go through GraphQL; a thread GitHub doesn't let it resolve is left for the owner, and the next pass approves once nothing else is open. The approval is a review with `event: APPROVE` and `commit_id`; on a new head it is dismissed, and where GitHub refuses the dismissal (only admins and the listed users dismiss on a protected branch) a comment review says once that the approval doesn't cover the new head, and every pass tries the dismissal again. GitHub keeps an approval of an older `commit_id`, so the head is read again right after approving, and an approval it no longer covers is withdrawn at once.

## On a schedule, across projects

The reviewer bot runs it from its sandbox every 30 seconds (`agent-sandbox schedule`, kit `markeli-reviewer-claude`):

```bash
python3 <skill-directory>/scripts/watch.py run --once --publish --approve --all-projects --role reviewer
```

and the GitHub pass above after it.

`--once` polls once, works through what is ready and exits; it exits 0 at once while another pass holds the lock, and 1 when something failed. `--all-projects` needs no checkout: it takes the MRs of every project on `--host` (default gitlab.com or github.com) that name the user, on GitHub the requested PRs of every repository of the App's installation, keeps its state per project, and fetches each project by its SSH URL.

Tests: `python3 -m unittest discover -s tests` in this directory (a faked `glab api`, `gh api` and model).
