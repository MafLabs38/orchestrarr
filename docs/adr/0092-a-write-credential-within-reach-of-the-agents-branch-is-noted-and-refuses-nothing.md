# 0092: A write credential within reach of the agent's branch is noted and refuses nothing

- **Status**: accepted (the maintainer, in the chat of 2026-12-14)
- **Revised by**: [ADR 0057](0057-the-control-plane-justifies-the-powers-on-a-pipeline.md) (2026-12-19): the agent's credential may change a workflow for every operation unless the frame forbids the pipeline files
- **Date**: 2026-12-14
- **Spec**: D-147 ([SPEC.md](../SPEC.md)), FR-WLD-10b of [FUNCTIONAL.md](../FUNCTIONAL.md), CASE-21 of [USE-CASES.md](../USE-CASES.md). Supersedes [ADR 0063](0063-the-frame-of-the-merge-is-read-from-the-forge-and-a-repository-that-fails-it-is-not-admitted.md) where it refuses a repository for what a branch of the agent can reach; what it says of a merge that may deploy is kept.

## Context

A repository was not admitted, **a proof in staging included**, as soon as a workflow that a pushed branch triggers had any write permission, or ran on a runner of its own, or a workflow ran in the context of the base branch, or the default token could write, or Actions could approve pull requests. An ordinary pipeline does at least one of these: a security analysis that writes its results (`security-events: write`), an image published by a job of the same workflow (`packages: write`). Read against a real repository on 2026-12-14, the rule refused it before any work, for a risk that exists only when the agent pushes, while a pull request of a bot is proved without the agent pushing anything.

The maintainer's decision: the agents are autonomous and write whatever happens; a rule that stops them must be justified, and this one is not.

## Decision

1. **The reach of a write credential refuses nothing**, at admission, at the crossing and at the act. The precondition and its fact are removed.
2. **What the forge shows is still read and said**: each reason is a notice with the first mission of the problem and in the audit trail, as a plain secret already was.
3. **A merge that may deploy is still refused** under an approval that stops before the release world (FR-WLD-11a): that is what a merge does, not what the agent can reach.

## What this gives up

In a repository that both requires a review and lets Actions approve pull requests, a pipeline run on the agent's branch could approve that pull request, and the wait of [ADR 0069](0069-a-merge-held-for-a-review-pauses-and-goes-on-by-itself.md) would end without a person. The setting is noted, not refused. The secrets of a workflow that runs in the base branch's context (`pull_request_target`, `workflow_run`…) are now looked for by the control afterwards too, since such a repository is admitted. On the side of the merge, which stays refused: a job run on a merge that declares no permissions is counted as one that may deploy when the default token of the repository can write, and as unknown, which is refused the same way, when it could not be read, since nothing else now keeps such a repository out.

An agent steered by text it read (a changelog, a package, an issue) could push a change that a pipeline then runs with a write permission: it could publish a package or write to the repository with the pipeline's token. What bounds it: the agent's credential (one repository, one operation; pipelines only when the operation is about them, [ADR 0057](0057-the-control-plane-justifies-the-powers-on-a-pipeline.md)), the refusal of a change that widens what a workflow may do, the rules of the repository on its default branch, and the control afterwards of the secrets ([ADR 0065](0065-a-change-that-may-send-out-a-secret-of-the-ci-stops-the-problem-and-the-bell-names-it.md)). A repository whose rules ask for no approval lets an identity that may write its contents merge a pull request whose checks pass: a ruleset that restricts updates of the default branch to the administrators closes that, and is looked at again when the agent of a real repository is given its credential.
