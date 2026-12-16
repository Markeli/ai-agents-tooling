---
name: continious-code-review
description: Start, inspect, or stop a local GitLab merge request reviewer that polls every 30 seconds, uses a separate Claude session to compare code with specs and ADRs, and rechecks its review threads after fixes.
---

# Continuous code review

Run the script from the GitLab checkout. A request to start this skill starts the background watcher.

```bash
python3 <skill-directory>/scripts/watch.py start --role both --publish
```

Expand the installed skill directory in the command. Use the requested GitLab username and role if supplied. Omit `--user` to use the current glab identity. `both` watches Reviewers and Assignees. The reviewer runs in a separate read-only Claude Code session with Opus and medium effort. Pass `--model` to override Opus.

`start` prints the log and output directory. Review one commit at a time while the watcher polls. Existing open non-draft assignments are picked up on startup. A new commit or merge base can trigger another review. The watcher runs the model at most three times per MR unless the latest iteration found or confirmed an outstanding P0. After the limit, no new model call is made unless the latest result has that P0. Earlier runs count across model changes and restarts. A started call counts even if it fails, and the same revision is not retried. Pending publication does not call the model again. The watcher runs locally until stopped. It requires Python 3.12+, Git with SSH access to the project, glab, and an authenticated Claude Code CLI.

Use `list` to check GitLab without running the model. Use `status` or `stop` from the same repo to inspect or stop the watcher. `stop` lets the current run finish evaluating but prevents further publication once the stop is observed.

With `--publish` the script posts confirmed findings, replies to its own threads, and resolves a thread only when its fix is confirmed. It never approves or merges an MR. It continues tracking its open threads if the assignment is removed. Existing human threads are read as context. Omit `--publish` for local reports only. Run `claude auth status` and `glab auth status` if authentication fails.
