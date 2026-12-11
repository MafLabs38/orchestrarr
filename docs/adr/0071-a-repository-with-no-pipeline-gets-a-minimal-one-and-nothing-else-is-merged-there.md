# 0071: A repository with no pipeline gets a minimal one, and nothing else is merged there until it exists

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-02
- **Spec**: D-126 ([SPEC.md](../SPEC.md)), CASE-17 of [USE-CASES.md](../USE-CASES.md); answers Q-38. Builds on [ADR 0048](0048-a-problem-with-no-pull-request-is-solved-by-a-free-agent-in-staging.md) (the free agent), [ADR 0057](0057-the-free-agents-credential-is-made-per-mission-and-a-pipeline-change-is-justified-and-checked.md) (a pipeline change is justified, then checked) and [ADR 0070](0070-the-decisions-say-what-the-missions-will-do-and-a-validated-row-never-comes-back.md) (a row that the table knows cannot be done is not offered).

## Context

CASE-17 was written as "an application that nothing verifies goes on to production with no net", and Q-38 asked whether D-10 (no automatic deployment without a way to check the application) still held for an application with no check at all. The maintainer answered on 2026-12-02:
- **an application that nothing verifies is not deployed** (D-10 holds);
- an application with no pipeline at all is a defect of the repository, not a normal case: **Orchestrarr creates a minimal pipeline** (a lint and the tests the project already has), as new files only, with a pipeline whose own token can only read; this adds control, and the control plane checks it like any other change.

## Decision

1. **A repository with no workflow on its default branch is a problem of its own** (`NoPipeline`, nature *missing pipeline*, first in the route of its lot: nothing else on it can be proved before). The fleet says it (`hasPipeline: false` of the repository; on a deployment, Portarr must report it, the test bed's file states it).
2. **Nothing else is merged there.** The merge precondition needs a pipeline green on the exact commit, and there is none to be green. The other rows of the repository go **up to the staging only** (*amended by [ADR 0087](0087-a-change-that-cannot-be-merged-is-still-proved-in-staging.md), 2026-12-11: they had no action*) and the bell says why (*no pipeline, so no check can be known green*); an open pull request stays open. Nothing is released from such a repository either (D-10): the row that creates the pipeline goes up to the merge, never to a release.
3. **The pipeline is created by a free agent in staging** (ADR 0048), which writes it on a branch, shows that the steps of the repository pass on it, and says why each file is needed (ADR 0057). The control plane then checks the change **by code**: every file must be *new* and be a workflow of the forge or the configuration a linter needs (`PipelineChanges.NewPipelinePaths`: the workflows and the **declarative** configuration of a linter, never a configuration written in code, which would run in the pipeline); a changed or removed file, a code file, a test or a dependency is refused. The lead tells the agent so: it never adds the linter to the project (no change to `package.json`, to a lock file or to any file that exists); the linter is run from the workflow without being installed in the project (for example with `npx` and a pinned version), and when it cannot be run that way the lint step is left out and said among the open points. The structure is read as YAML like any pipeline change (a step made to succeed, a wider token, a trigger with the base's credentials, a secret read are refused), and a created workflow must **state** a read-only token at its top and run on pull requests and pushes only (a block that is missing would leave the repository's default, which may write). The controller then judges what the policy cannot: the token is read-only, there is no secret, deployment or publication step, the triggers are the pull requests and the default branch, and the steps are what the repository really has.
4. **The mission is held to the Git world** (the credential, the grant and the ceiling of the row stop at the merge), whatever the application's grant says; the free agent's push credential carries `workflows: write` for this one operation only (ADR 0057).
5. **The test of success is the pipeline itself**: the pull request is merged only when the new workflow has run green on its commit, and the integration branch's pipeline is green after the merge. A pipeline that cannot pass on the existing code is not merged and the problem waits for the maintainer.

## Consequences

- The table offers a repository with no pipeline one row (*create a pipeline*, up to the merge), and the bell lists its other problems with the reason.
- On the test bed, a small application (`tiny-app`, created by `lab/sandbox.sh create-bare`, with a test and no workflow) and two scenarios hold the case: `CASE-17` (the pipeline is created, merged and green) and `CASE-17b` (a bump is left open, with the reason in the bell).
- What a deployment needs and does not have yet: Portarr must report, per repository of its fleet, `hasPipeline` (true or false; absent means unknown and nothing changes), as the sample file of the test bed does.
- A repository that has a workflow that never runs, or a pipeline that checks nothing, is not seen by this decision (it has a pipeline). That is left to the controller when a change is proved.

## Not decided here

- The reading of a workflow (`WorkflowStructure`) and the instruction to the agents name GitHub Actions: a second forge would need its own reader, as for every pipeline rule of ADR 0057.
- What the created pipeline runs, and which actions it uses (an action by a third party, unpinned): judged by the controller, not by code. The code requires what is easy to say and to check: a top-level `permissions` that gives no more than reading, jobs that ask for no more, and triggers limited to the pull requests, the pushes and a run by hand (`WorkflowStructure.CreationRefusal`); a workflow file in another case than the forge reads is refused.
- Whether the maintainer wants the created pipeline to include more than a lint and the tests (a dependency audit, a build of the image).
- The pipeline of a repository that has no tests either: the agent writes the lint and the build that exist, and says it; a case with nothing to run at all is escalated.
