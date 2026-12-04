# GitLab CI/CD

Facts about GitLab.com behaviour that are easy to get wrong. Each was hit or checked in a real pipeline; the
repository's own `AGENTS.md`/`CLAUDE.md` and the [GitLab docs](https://docs.gitlab.com/ci/) still come first.

## Downstream pipelines

- `trigger:inputs` are not expanded: a `$VAR` in an input value arrives in the downstream pipeline as the literal text
  `$VAR`. Pass only static values; let the downstream pipeline look up runtime data itself (for example the GraphQL
  field `upstream` of its own pipeline).
- Variables passed by a trigger job have the highest precedence in the downstream pipeline (they beat project, job,
  predefined and runner variables). Prefer `spec:inputs` with a `regex:` over variables for anything a trigger passes.
- A retried trigger job keeps its original pipeline as `upstream` (with its SHA, ref and source): retrying the trigger
  job of an old pipeline re-runs the downstream work for that old commit, which is how a rollback by Retry works.

## Tags and tokens

- A tag created with `CI_JOB_TOKEN` (for example through the Releases API) may not start a tag pipeline. To run the
  tag pipeline, start it explicitly with a pipeline trigger token (`POST /projects/:id/trigger/pipeline`, `ref` = the
  tag), kept in a protected, masked variable.
- `CI_JOB_TOKEN` acts as the user who started the pipeline: creating a protected tag works only when that user may
  create it.
- Protected variables reach only pipelines of protected branches and protected tags.

## Variables and settings

- GitLab Free cannot scope group variables to an environment (Premium only): a group variable reaches every job of
  every project that matches its protection. Use project variables when a secret must reach only one environment.
- Pipeline variables (Run pipeline, API, triggers) override job and project variables. Never take registries, URLs,
  tool versions or checksums from CI/CD variables in a job that holds a token; prefer "Minimum role to use pipeline
  variables" = No one allowed where nothing needs them.

## API through `glab api`

- `-f key=value` sends a string, `-F key=value` sends a typed value (number, boolean, `@file`). Endpoints that expect
  an integer, such as the job token allowlist (`POST projects/<numeric id>/job_token_scope/allowlist` with
  `target_project_id`), need `-F` and the numeric project id.
- Include files from the same project (`include: local`, component includes from `$CI_COMMIT_SHA`) resolve against a
  pushed commit: to lint a change before pushing, post the merged content to `projects/:id/ci/lint`
  (`-F content=@file`).
