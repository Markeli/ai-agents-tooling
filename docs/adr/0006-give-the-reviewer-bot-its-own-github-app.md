# 0006. Give the reviewer bot its own GitHub App

- Status: Accepted
- Date: 2026-12-18
- Related: [spec](../specs/2026-12-18-reviewer-bot.md), [ADR 0003](0003-port-agent-sandbox-to-a-dotnet-tool.md)

## Context

A second agent reviews the PRs/MRs of `markeli-agent` and of the owner. Its comments, replies and approvals have to come
from an identity of its own, so that the owner, the bot that wrote the code and the reviewer are told apart in a
thread, and so that branch protection can decide on its own whether the reviewer's approval counts.

On GitLab.com the owner creates a service account. GitHub has no service accounts for personal repositories, and its
[Terms of Service](https://docs.github.com/en/site-policy/github-terms/github-terms-of-service) allow "no more than
one free machine account in addition to your free Personal Account": that one is `markeli-agent`.

The sandbox proxy injects the sandbox's `github` secret into every request to `api.github.com` and `github.com`,
replacing any `Authorization` header the client sets: from a `markeli-agent` sandbox, `curl` and `gh` with a made-up
`GH_TOKEN` are still answered as `markeli-agent` (checked 2026-12-18). An identity therefore belongs to a sandbox, not
to a process inside it.

## Decision drivers

- Allowed by GitHub's terms, free, no extra seat.
- The reviewer runs in a sandbox like the other agents, with the skill from the repository, not in CI.
- No long-lived secret in the sandbox: today the proxy holds every token and the VM sees none.
- Least privilege: the reviewer can comment and approve, but not push or merge.

## Considered options

### Option 1: a second machine account

- Good: a normal user with a classic or fine-grained token; `gh` and the proxy work unchanged.
- Bad: against GitHub's terms, since `markeli-agent` already is the free machine account.

### Option 2: the Claude GitHub App with `anthropics/claude-code-action`

- Good: ready to use; comments as `claude[bot]`; its approval can count towards required reviews.
- Bad: runs in GitHub Actions with an API key in the repository's secrets, not in a sandbox; doesn't use the review
  skill, its review budget and thread tracking, or the specs and ADRs the way the skill does; nothing for GitLab.

### Option 3: an own GitHub App, its installation token injected by sbx

- Good: allowed and free; comments, reviews and approvals as `<app>[bot]`; permissions limited to what review needs
  (no `contents: write`, no merge); the private key stays in the host's Keychain. `sbx secret set --command` runs a
  host command for the secret and re-runs it on its `--refresh` schedule (default 55m), which fits the one-hour
  installation tokens.
- Bad: tokens have to be minted (a signed JWT, then `POST /app/installations/{id}/access_tokens`), which is new code
  in `agent-sandbox`; an App can't be requested as a reviewer, so the reviewer finds its PRs by author and label; GitHub
  doesn't document whether an App's approval counts towards required reviews.

## Decision

Chosen option: **an own GitHub App** (Option 3), because it is the only one that is allowed, keeps the reviewer in a
sandbox with the repository's skill, and keeps the key out of the VM.

## Consequences

- Positive: three identities in a thread (owner, `markeli-agent`, the reviewer); the App can't push or merge, whatever
  the session does (in the first iteration the sandbox still holds the bot's SSH key, see the spec); the owner decides
  in the repository settings whether its approval counts.
- Negative: `agent-sandbox` mints tokens and depends on GitHub's App API; the reviewer is a second identity on the
  host, in a sandbox of its own; whether its approval counts has to be tried on a repository.
- Follow-ups: the spec's `agent-sandbox` changes, the skill's GitHub support, the authors of `watch-pr`.
