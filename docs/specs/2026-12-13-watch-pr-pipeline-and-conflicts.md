# watch-pr: merge conflicts and the pipeline's outcome, not only its failure

- Status: Draft
- Date: 2026-12-13
- Amends: [2026-11-14-watch-pr.md](2026-11-14-watch-pr.md) (requirements 5, 6, 8–10, 16; Contracts; Test plan)

## Problem and goal

`watch-pr` wakes the bot on comments, reviews and failed checks only. On 13.12.2026 an MR of the bot got a merge
conflict when `main` moved on, and nothing woke the bot: the owner noticed it and told the bot in the terminal. The same
goes for a pipeline the bot is waiting on: after a failed job is retried, or after a fix is pushed, the bot isn't told
that the pipeline passed, and a pipeline that is cancelled, waits for a manual job or hangs for an hour says nothing
either. The owner has to look at the MR to learn what the bot could have told them.

Goal: the watcher also reports, once each,

- that the PR/MR has a merge conflict with its target branch;
- that the head's pipeline or checks passed after the bot was told they had failed;
- that the head's pipeline or checks are cancelled, wait for a manual or approval step, or still run after an hour.

The bot then merges the target branch in and resolves the conflict (the hard git rule of `AGENTS.md`, image 1.3.0), and
tells the owner how the pipeline ended.

## Scope

In scope: three new event kinds in the script, their state, both hosts, tests, the skill text and the source-control
rule. Out of scope: reacting to every successful pipeline (only one after a reported failure), and any change to how the
bot resolves a conflict: the hard git rules of `AGENTS.md` already say it (merge the target branch in, never rebase or
replace the PR/MR, ask the owner only for judgement calls).

## Requirements

1. New event kinds (requirement 5 of the original spec):
   - `conflict`: the PR/MR can't be merged because of a conflict with its target branch. GitHub: the pull request's
     `mergeable` is `CONFLICTING`; GitLab: the MR's `has_conflicts` is `true`. Reported once per head commit: a push
     that still conflicts is reported again, a conflict that appears without a push (the target branch moved) is
     reported once. `UNKNOWN` (GitHub still computing) and GitLab's `detailed_merge_status: checking` are not events;
     the next poll sees the answer. The excerpt is the target branch.
   - `ci-passed`: the head's checks passed (GitHub: the head commit's `statusCheckRollup.state` is `SUCCESS`; GitLab:
     the head pipeline's status is `success`) and the last CI event the session reported for this PR/MR was `ci-failed`
     or `ci-stuck`. Reported once per head commit (GitHub) or pipeline (GitLab). A PR/MR whose CI never failed doesn't
     produce it. The excerpt is `passed`.
   - `ci-stuck`: the head's pipeline or checks won't finish without someone: GitLab — the head pipeline's status is
     `canceled` or `manual`, or it is `created`, `pending`, `preparing`, `waiting_for_resource` or `running` and was
     created more than 60 minutes ago; GitHub — a check run of the head commit concluded `CANCELLED`, `ACTION_REQUIRED`
     or `STALE`, or is queued or in progress and started more than 60 minutes ago. Reported once per pipeline and status
     (GitLab) or check, head commit and status (GitHub). The excerpt is the status (`canceled`, `manual`, `running 60+
     min`, …) and, for GitHub, the check's name in the strict charset of requirement 10.
2. Requirement 6 changes: cancelled checks are now events (`ci-stuck`); skipped ones still aren't. A GitLab pipeline
   cancelled because a newer commit of the branch started its own is never the head pipeline, so it isn't reported.
3. The 60 minutes is the script's only comparison with the local clock (the original spec compares API timestamps
   only). A skew of minutes against an hour's threshold changes nothing that matters.
4. State (requirement 8) also keeps the conflicts reported (head SHAs), the `ci-stuck` keys reported, and the kind of
   the last CI event (`failed`, `stuck`, `passed`), so restarts after exit 3 repeat nothing.
5. Catch-up on a session's first poll (requirement 9) also reports a current conflict and a current `ci-stuck`. It
   never reports `ci-passed`: without state there is no earlier failure to follow up.
6. Rate (non-functional 2): GitHub adds `mergeable`, `baseRefName`, `statusCheckRollup.state` and the check runs'
   `status` and `startedAt` to the same query, so the cost stays 1 point per poll. GitLab needs no new request: the MR
   already carries `has_conflicts`, `detailed_merge_status`, `target_branch` and `head_pipeline` with its `status`
   and `created_at`.
7. What the bot does (requirement 16):
   - `conflict`: it follows the hard git rules of `AGENTS.md`: merges the target branch into the PR/MR branch in its
     worktree, resolves the conflict (a version or changelog conflict by the repository's own rule, typically the next
     version above the one the target branch released), runs the tests and pushes; never `push --force`, never a
     rebase of a pushed branch. A judgement call it can't make goes to the owner in the thread and the terminal.
   - `ci-passed`: one line in the terminal that the pipeline is green again; nothing else.
   - `ci-stuck`: it reads the pipeline; a job it can fix (its own change broke the setup) it fixes; a cancelled
     pipeline it reruns once if nobody else cancelled it on purpose (the cancel came from the runner, a timeout or an
     infrastructure error); a manual job or approval and anything it can't tell it reports to the owner.

## Contracts

```text
stdout   watch-pr <ref> <kind> <author> <url> <excerpt>
         kind: comment | thread | reply | review | ci-failed | ci-passed | ci-stuck | conflict | merged | closed
               | warning | error
```

`<author>` is `-` for the three new kinds; `<url>` is the PR/MR for `conflict`, the check or pipeline otherwise.

## Acceptance scenarios

```gherkin
Scenario: The target branch moves and the MR conflicts
  Given a watcher on an MR without conflicts
  When main gets a commit that conflicts with the MR
  Then the watcher prints one "conflict" line with the target branch
  And later polls print nothing more until the bot pushes
  When the bot pushes a merge that still conflicts
  Then the watcher prints one more "conflict" line

Scenario: A retried job passes
  Given a watcher that printed "ci-failed" for the head pipeline
  When the failed job is retried and the pipeline passes
  Then the watcher prints one "ci-passed" line
  And a later passing pipeline of a new push prints nothing

Scenario: A pipeline hangs
  Given a watcher on an MR whose head pipeline was created 61 minutes ago and is running
  Then the watcher prints one "ci-stuck" line "running 60+ min"
  When the pipeline then passes
  Then the watcher prints one "ci-passed" line

Scenario: Green from the start
  Given a watcher on a PR whose checks pass on the first push
  Then the watcher prints nothing about CI
```

## Test plan

`skills/claude-code/watch-pr/tests/run.sh`, fixtures for both hosts: a conflict reported once per head SHA and again
after a push that still conflicts; `UNKNOWN` / `checking` ignored; `ci-passed` only after `ci-failed` or `ci-stuck`,
once; `ci-stuck` for cancelled, manual and running past 60 minutes (the clock through a test hook, as
`WATCH_PR_SLEEP`); catch-up of a conflict and a stuck pipeline, never of `ci-passed`; nothing repeated across runs.

## Rollout

A minor image version (new event kinds, nothing removed), image CHANGELOG entry; `SKILL.md` lists the new kinds and
what to do with them, `sandbox/image/rules/source-control.md` says the watch covers conflicts and the pipeline's
outcome. Existing sandboxes get it when recreated.

## Open questions

None.
