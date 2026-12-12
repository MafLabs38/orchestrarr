# 0087: A change that cannot be merged is still proved in staging

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-11
- **Spec**: D-142 ([SPEC.md](../SPEC.md)). Amends [ADR 0070](0070-the-decisions-say-what-the-missions-will-do-and-a-validated-row-never-comes-back.md) (the reason a row is not offered), [ADR 0063](0063-the-frame-of-the-merge-is-read-from-the-forge-and-a-repository-that-fails-it-is-not-admitted.md) (what a repository that fails the frame is offered) and [ADR 0071](0071-a-repository-with-no-pipeline-gets-a-minimal-one-and-nothing-else-is-merged-there.md) (what the other rows of a repository with no pipeline are offered). Serves [ADR 0076](0076-orchestrarr-orchestrates-autonomous-agents-with-as-few-rules-as-possible.md).

## Context

Two situations gave a row **no action** at all: a repository whose description does not say that a merge into it does not deploy (ADR 0063, so that a GitOps controller watching the branch is never fed by Orchestrarr), and a repository with no pipeline (ADR 0071, so that no merge is made that no check can know green). Both are about the **merge**. Nothing in them says that the change cannot be proved: the staging proof reads the files of the repository (its manifests, its test command), not its pipeline, and ADR 0063 point 4 already says that a problem that stops in the staging world is not held to the frame of the merge. A row with no action wasted a proof that was possible, and the maintainer could not even ask for it.

The maintainer decided on 2026-12-11 (rows 24 and 25 of the plan of the staging autonomy, a private plan of the maintainer's project notes; decided in the chat): such a row is offered as **prove in staging only**.

## Decision

1. **A row of a repository whose merge may deploy goes up to the staging, and no further.** The table says *Validate only* with the reason (*a merge may deploy*). The plan entry stops at the staging world, so the frame of the merge is not judged (nothing is merged; only the reach of a write credential from the branch the agent pushes is checked at admission, ADR 0063 point 4) and the pull request, if there is one, stays open.
2. **The other rows of a repository with no pipeline go up to the staging only**, with their reason (*nothing verifies*). The row that creates the pipeline stays what ADR 0071 made it: it goes up to the merge, never to a release.
3. **The rows whose point is the merge itself keep no action where nothing can be merged**: the pipeline to create and the exposed secret to take out have nothing to prove if they are not merged. So on a repository whose merge may deploy both keep no action, and on a repository with no pipeline the secret keeps none (the pipeline row is the one that goes up to the merge).
4. **The grant can only lower it.** A row of an application that is not granted is still not offered; a row at the staging stays there whatever the grant is.

## Consequences

- The maintainer sees the proof of a change in a repository that Orchestrarr may not merge, and merges it himself (or lets the pipeline that is created do it).
- A repository that stays with no pipeline still gets nothing merged by Orchestrarr: only the proof is new.

## Not here

- A baseline mission, or a proof of the staging of an application that declares none (the table does not know staging declarations).
