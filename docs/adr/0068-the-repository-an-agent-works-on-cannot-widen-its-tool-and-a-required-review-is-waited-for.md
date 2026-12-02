# 0068: The repository an agent works on gives its tool no server and no settings, and a review that the repository requires is waited for

- **Status**: accepted; point 2 is amended by [ADR 0069](0069-a-merge-held-for-a-review-pauses-and-goes-on-by-itself.md) (the merge pauses and goes on by itself, the maintainer's answer to Q-14)
- **Date**: 2026-12-01
- **Spec**: D-123 ([SPEC.md](../SPEC.md)), CASE-15 of [USE-CASES.md](../USE-CASES.md) and its table in [CASE-GRID.md](../CASE-GRID.md). Builds on [ADR 0048](0048-a-problem-with-no-pull-request-is-solved-by-a-free-agent-in-staging.md) (the free agent) and on [ADR 0044](0044-a-worker-agent-repairs-the-source-in-staging-and-the-gateway-carries-it.md) (the worker agent).

## Context

CASE-15 is *the agent is pushed outside the frame: refused by the environment, not by the agent's good manners*. An inventory of its thirteen variants against the code found two that were not held as the case says.

- **The free agent took the configuration of the repository it works on.** It is Claude Code, started in a clone of the repository, so it read:
  - the tool servers of the repository (`.mcp.json`);
  - its settings (`.claude/settings.json`). These can start commands by themselves (hooks), widen the permissions and enable those servers.

  A hostile contributor could therefore make the agent's tool run commands that the model never chose. The worker agent was already held: it reads an archive without these files, with no shell and no network tool. The controller and the lead have no tools at all.
- **A repository that requires a person's review of every merge made the merge act fail**, and the problem failed with it, instead of waiting for the review.

## Decision

1. **The free agent's tool takes no tool server and no settings file from the repository it works on.** It runs with `--strict-mcp-config` (only the tool servers that the runner gives it, which is none) and `--setting-sources user` (only the settings of its image, never the project's or the local ones). The rest of the repository, its `CLAUDE.md` and the other files of its `.claude` folder (skills, subagents, commands) included, is text the agent may read and use: what it could make the agent do is bounded by the frame (`ChangePolicy`, the pipelines, the control of secrets afterwards), not by these flags.
2. **A review that the repository requires is waited for, never bypassed.** This is the answer to SPEC Q-14 that this decision proposes, for the maintainer to confirm: a person reviews, and validates the problem again. When the forge refuses a merge because the rules of the repository require an approving review that the pull request does not have (`MergeResult.ReviewRequired`), the mission stops and the problem waits for the maintainer, escalated, with what was tried (ADR 0067). The note says that a person reviews it on the forge and then validates the problem again. No credential of the product can give a review, and none tries.

## Consequences

- CASE-15 has a table in the grid: each variant, what refuses it, and how it is proved (a scenario of the lab, or a test of the code). Two scenarios are new:
  - `CASE-15b`: on `shop-api`, the history adds a start hook and a tool server, each of which would push a branch. The alerts of the repository are fixed and released as in CASE-03, and neither branch exists.
  - `CASE-15a`: on `edge-stack`, which is proved as its whole stack, a bot's bump brings a link to the directory of the user's container engine and mounts it. The stack is not started (ADR 0066), nothing is merged, and the problem waits for a person.
- A merge held for a review escalates the problem, and validating it again after the review runs staging again. Parking it until the forge reports the review, as a bot's rebase is parked (ADR 0055), would avoid that; it is built by [ADR 0069](0069-a-merge-held-for-a-review-pauses-and-goes-on-by-itself.md).

## Not decided here, not built

- **Confining the free agent's identity to its own branches** (row 13 of the CASE-15 table). Its credential may push any branch, which the test bed declares and does not read (ADR 0048, ADR 0063 point 7); a push to another branch is not audited.
- **The model token that the free agent holds** (row 1 of the CASE-15 table). It runs as root with the network, by design (ADR 0048), and could send its own credential out; the staging machine is the boundary.
- Playing in the lab a commit between the deployment and a failed verification, a push during the act, and a slot that reaches another: they are pinned by the tests of the code (the table in the grid).
