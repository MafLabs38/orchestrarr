# 0063: The frame of the merge is read from the forge, and a repository that does not meet it is not admitted

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-11-30
- **Spec**: D-118 ([SPEC.md](../SPEC.md)), FR-WLD-10b and FR-WLD-11a of [FUNCTIONAL.md](../FUNCTIONAL.md), CASE-21 of [USE-CASES.md](../USE-CASES.md). Builds on [ADR 0035](0035-the-frame-is-enforced-by-the-environment.md) point 7, which decided the checks, and on [ADR 0057](0057-a-pipeline-is-mended-never-weakened-and-the-free-agent-gets-a-credential-per-mission.md) (the structure of a workflow read as YAML).

## Context

ADR 0035 point 7 decided the frame of a merge: a merge that **may deploy** (or is not known not to) is a release-world act, refused under an approval that stops before the release world; no job that runs on the agent's branch may obtain a **write credential**; unknown counts as failing; and a merge is known not to deploy **only on a positive declaration**, what is read on the forge only raising the answer. The conductor checked these facts at the crossing into the Git world and at the act, but the source of the facts of the test bed **declared them to hold**: every repository was taken as one whose merge does not deploy and whose workflows hand nothing to the agent. A repository watched by a GitOps controller, or with a workflow that publishes on a merge, would have been merged under a Git-world approval. And a failed check of the frame sent the mission back to its worker, who cannot change a workflow of the base or a setting of the repository: the loop was used up for nothing.

## Decision

1. **The frame is read from the forge on every check** (`RepositoryFrame`, `IRepositoryFrames`): the default branch and its head, the settings of the repository's workflows (the rights of the default token, whether Actions may approve pull requests) and the workflows of that head, read as YAML. What cannot be read is unknown and counts as failing. The workflows are read by the id of their content, so a head that did not change them costs only the listing.
2. **A merge is known not to deploy only when the description says so**: `promote: { mergeDeploys: false }` on the repository's description (`repository:<owner>/<name>`). Without it, a merge may deploy (a GitOps controller may watch the branch, and nothing on the forge says so). On top of the declaration, **a workflow that runs on a push to the default branch raises the answer** when it asks for a write permission, reads a secret other than the token of the run, deploys to an environment, or publishes (an image, a package, a release, a manifest applied to a cluster, a GitOps tool). A workflow filtered on tags only, or on other branches, does not run on a merge.
3. **The agent's branch could reach a write credential** when a workflow runs in the base branch's context (`pull_request_target`, `workflow_run`, `issue_comment`, `pull_request_review_comment`), when a workflow that a pushed branch or a pull request triggers asks for a write permission (an id token included) or reads a secret other than the token of the run, when the default workflow token can write, or when Actions may approve pull requests. A step skipped by a condition still counts: what is written is what may run.
4. **A problem whose approval reaches the Git world is not admitted when its repository fails the frame**: the conductor reads it before anything starts (before the problem is recorded as started), so no staging work is spent on a change that could never be merged; the refusal is in the audit trail (`problem.not-admitted`), and the screen says *the repository is not admitted to the Git world* with what the forge showed (which workflow, which setting, what the description lacks). A problem that stops in the staging world is not held to it: nothing is merged.
5. **A frame that fails later goes to a person, never back to the worker**: at the crossing and at the act, a failure of the frame (the merge may deploy, a write credential within reach, tags, the identity of the agent) is escalated. The worker cannot change the frame of the repository, and a send-back would only use up the loop.
6. **A merge that may deploy is still refused under an approval that reaches the release world**: merging under a release mandate (with the release world's checks, the way back and the proof of the staging) is not built. Such a repository is not admitted at all, and says so.
7. The tags and releases that the agent's identity could create, and the branches it could write, are still **declared to hold on the test bed** (the test bed has no identity of the agent to confine with rulesets), as the start of the host says (`SandboxNotice`).

## Consequences

- CASE-21 is played by four scenarios of the lab: a repository whose description does not declare that a merge does not deploy (`CASE-21.json`, a copy `shop-api-d` that stands for a branch watched by GitOps), a pipeline that publishes on a merge (`CASE-21b.json`), a `pull_request_target` workflow that checks out the head (`CASE-21c.json`) and a workflow that every push triggers with an id token (`CASE-21d.json`). Each starts nothing, says why on the screen, and leaves the pull request open.
- The setting that lets Actions approve pull requests is not played: the organisation of the test bed forbids it for all its repositories, which the forge enforces. The reading of it is tested against the forge's answer.
- Every repository of the test bed now declares `mergeDeploys: false` in its description (none is deployed by a merge: the release runner deploys what the controller accepted). The lab's reset also puts back the settings of the workflows (a read-only token, no approvals by Actions).
- A deployment that runs this path on real repositories needs the same declaration in its description; a repository without it is never merged.
- What the conductor's refusals look like on the screen changes for this one: a code (`notAdmitted`) and a detail.

## Not decided here, not built

- Merging under a release mandate a repository whose merge deploys (the release world's own merge).
- A secret behind an environment that requires a reviewer is allowed by FR-WLD-10b; this reading counts every secret that a workflow on the agent's branch reads, an environment or not (stricter: reading the environments' protection rules is not built).
- Reading the rulesets of the tags and of the branches (point 7).
