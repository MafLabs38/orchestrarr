# 0098: A release is a pull request into the release branch, merged by the gateway and verified in production

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-15
- **Spec**: D-153 ([SPEC.md](../SPEC.md)). Builds on [ADR 0043](0043-the-act-gateway-merges-and-the-runner-deploys.md) (the gateway merges), [ADR 0058](0058-a-release-that-fails-after-its-merge-is-fixed-forward.md) (a release that fails after its merge is fixed forward), [ADR 0063](0063-the-frame-of-the-merge-is-read-from-the-forge-and-a-repository-that-fails-it-is-not-admitted.md) (the frame of the merge is read from the forge) and [ADR 0040](0040-the-way-back-is-a-change-the-loop-makes.md) (the way back is a change the loop makes).

## Context

The product stopped at the merge. A repository that keeps a release branch (a default branch where changes are merged, and another branch whose merge deploys, through a release tool and a GitOps controller) was proved in staging and merged into its default branch, and there the loop ended: nothing released it, and nothing looked at production. The only release the product knew was the one of a test bed, which builds a container on a lab machine.

The maintainer decided (chat of 2026-12-15) that the loop must reach production by itself, application by application: the product merges and releases, and a release that goes wrong is a failed push that the loop fixes, with no rule for a rollback (ADR 0040).

## Decision

1. **A repository says how it is released, once, in its description** (`promote.release: <branch>`), next to `promote.mergeDeploys: false` that it requires: a merge into the default branch does not deploy, and a merge of the default branch into the release branch does. A name that is not a branch, or a release branch with no `mergeDeploys: false`, stops the start.
2. **A runner releases by the forge when it is told so** (`MissionRunner:ReleaseBy: Forge`; the default `Lab` is the test bed's way, unchanged). Such a runner holds no machine and no credential. In the release world it asks the gateway for the release, and then waits, asking where the release stands.
3. **The gateway makes the release.** The conductor authorises the `Deploy` act on the commit that the controller accepted, with the same checks as for any deployment (the plan, the budget, the stop, the pipeline of that commit, the artifact proved in staging) and the power read now. Then the control plane, with its own credential:
   - opens a pull request from the default branch into the release branch **only if the default branch is at the accepted commit**: a release carries the branch whole, so a branch that moved since is not released (the loop goes on with the problem);
   - merges it **with a merge commit, never squashed**, because the release tool reads the commits that the release carries;
   - if the pull request already exists, or is already merged at that commit, reports it and does not make another (the answer of an earlier ask may have been lost); a required check that has not reported yet is a wait, as for a merge.
4. **The control plane says where the release stands, never the runner.** It reads the forge (the pull request, the pipeline of the release branch on the merge commit, the release that the repository published last) and Portarr (the status and the images of the application in production). A release is **verified** when a release was published after the merge, production runs an image whose tag is that version, and Portarr says the application is healthy. It **fails** when the pipeline of the release branch failed, or passed and published nothing, or the pull request was closed. Otherwise it is waited for, for `MissionRunner:ReleaseWaitMinutes`.
5. **The dossier is the one of any release.** The runner writes `deploy:exit=0` (the release was merged) and `verify:exit=0` or `1` (what the control plane showed), which is what a grant of the release world reads (ADR 0058), and the controller reads the control plane's own sentence about production with the facts. A release that is not verified is a failed push: nothing is rolled back, the mission ends, and the problem goes back to the first world through the same process (ADR 0040).

## Consequences

- The loop closes for a repository that declares its release: staging, merge into the default branch, release, verification in production, without a person in between.
- The gateway now merges into the branch that deploys. The repositories where it may write remain the ones that the settings list (`Missions:SandboxMergeRepositories`), the protections of the release branch still apply to its merge (a required check, a required review: a review that is required is a wait for a person, as for any merge), and the audit trail records the opening and the merge.
- A release carries the whole default branch, including what others merged there since the last release. That is what a release of this kind is, and the pipeline and the protections of the repository judge it as they judge any release; only the change of this problem was proved in staging.
- The wait is long (a pipeline builds an image, a cluster rolls it out) and its limit is a setting.

## Not here

- A repository whose merge into its default branch deploys (a trunk): merging it under a release mandate is still not built (ADR 0063 point 6).
- A rollback, or a rule that decides one (ADR 0040).
- Following more than one workload or environment of an application: production is what Portarr says of the application as a whole.
