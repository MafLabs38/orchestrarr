# 0077: The agent iterates in staging on a pull request, and the code informs it and never overrules

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-06
- **Spec**: D-132 ([SPEC.md](../SPEC.md)). Applies [ADR 0076](0076-orchestrarr-orchestrates-autonomous-agents-with-as-few-rules-as-possible.md) to the first case (CASE-20). Supersedes [ADR 0044](0044-a-worker-agent-repairs-the-source-in-staging-and-the-gateway-carries-it.md) §1 (the worker agent with no shell), and [ADR 0059](0059-a-pull-request-is-proved-against-its-unchanged-base-first.md) §3 and §4 (the two overrules on the unchanged base). ADR 0048 (the free agent) is extended to a pull request.

## Context

CASE-20: a dependency bump fails in staging because the application's checks need a service (a cache) that the pipeline runs and the staging does not. The first design stopped there: the code overruled the controller and sent the problem to a person; a repair agent, when it ran, could only read and edit files, with no shell and no docker, so it could not have found the cause. A spike on the sandbox (2026-12-06) showed that the free agent of ADR 0048, given the same pull request, finds the missing cache by itself, starts it, and the checks pass.

## Decision

1. **One agent works a pull request that does not pass in staging: the free agent of ADR 0048**, with a shell, docker and the network of the isolated staging machine, in the clone that the runner prepared (the merge result). It is told what the checks said and what the unchanged base did, as facts. The worker agent that could only read and edit files is removed, with its policy and its image.
2. **The agent may change the code, or the machine, or both.** When it pushes a branch, the control plane reads the commit on the forge, applies `ChangePolicy`, and the gateway opens a pull request from the branch that replaces the original (ADR 0048). When it pushes nothing, the runner proves the pull request again, on the machine as the agent left it: the services it started stay up, and the runner no longer removes the containers before its proof.
3. **The unchanged base is a fact, not a rule.** A change that fails where its base fails too, or that passes where its base failed, is no longer overruled by the code: the controller reads the fact with what the agent said and changed, and decides (grant, send back, escalate). The one overrule kept is a grant on a change that changed the recipe of the checks (ADR 0055).
4. **The hard lines are unchanged** (ADR 0076 §2): the same `ChangePolicy` (no secret, no protected path, no pipeline weakened, dependencies only from a registry; what the agent does with the tests is its own judgement, read by the controller afterwards, ADR 0048), the credential of one mission, scoped to one repository, short-lived, which writes refs (branches and tags, ADR 0048) and opens or merges nothing, the gateway opening only the branch that was audited at its commit, the isolation of the machine, the global stop, the audit trail and the bounds of time.

## Consequences

- **What now protects the proof** (ADR 0076 §2, where ADR 0059 §4 weighed it): the recipe overrule, `ChangePolicy` (registries and agent files never; a deletion is carried since [ADR 0078](0078-a-change-may-delete-and-rename-files-like-a-developers.md)), the controller reading the facts (including what the agent left running on the machine, `machine:running=`), and the forge's pipeline on the exact head before the merge. A staging pass may rest on a service that exists only in staging; the release world is the check that the change works without it.
- **Accepted costs**: a repository whose base is broken starts an agent for each failing pull request (bounded by the approved budget of each problem, not by the repository); every staging mandate of a pull request lists `PushBranch`, including one that passes; a Dependabot pull request that the agent replaces is closed. What the controller reads of a change from a pull request is the whole of it (the bot's lines and the agent's); telling them apart is for the next vertical (frames by risk).

- CASE-20 ends merged and released where it ended escalated; CASE-20b (a stack that lacks a queue) ends by the agent's own word and the controller's decision, never by a rule of the code.
- The test containers of a proof share the network of the staging machine (`--network host`), so that the checks reach the services that the agent started there; the machine is isolated by design (ADR 0047).
- `RepairAgent`, `RepairPolicy`, the files hand-over of a repair and `MissionEvidence.FailedWithBase` are removed; the push credential and the branch hand-over serve a pull request as they serve a problem with no pull request.
- Later verticals relax the other rules of the audit (frames by risk, findings, budgets in time); this one touches only what CASE-20 needs.
