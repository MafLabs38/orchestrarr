# 0119: Where the merge is the release, the release world merges and reads production

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-24
- **Spec**: D-175 ([SPEC.md](../SPEC.md)). Builds what [ADR 0063](0063-the-frame-of-the-merge-is-read-from-the-forge-and-a-repository-that-fails-it-is-not-admitted.md) point 6 left unbuilt, and lifts point 4 of [ADR 0117](0117-an-image-that-somebody-else-makes-is-solved-where-its-version-is-written.md) where a repository declares it.

## Context

A repository that a GitOps controller deploys from has no release of its own: whatever is merged into its branch runs in production a few minutes later. A merge that may deploy is a release act, so the Git world refuses it (ADR 0035, ADR 0063), and nothing else merged it: a problem of such a repository stopped in staging, with a pull request that the maintainer merged by hand. That is where the images that somebody else makes are written (ADR 0117): the application of a third party is one line, an image at a version, in a manifest.

The maintainer asked for these applications to be maintained to production like his own (2026-12-23), with the merge limited to the files where the image is written, and only where he agreed that a merge is the release.

## Decision

1. **The description of a repository may declare that its merge is its release: `promote.mergeIsRelease: true`.** It is said of a repository, never together with `promote.mergeDeploys: false` or `promote.release`. It grants nothing by itself: the plan entry, the grant of each application and the approval still bound what is done.
2. **The Git world merges nothing in such a repository.** It opens the pull request and waits for its pipeline; the gateway answers that the pull request is *held*, ready, when it is at the head that staging proved and its pipeline is green. A base that moved is no reason to go back to staging: the branch of such a repository moves at every release of any application (the controller itself commits to it), and point 4 bounds what the merge adds. Only a conflict sends the change back (ADR 0083). The check "a merge that may deploy is not made under a Git mandate" is not raised there, because no merge is made there. An approval that stops before production therefore leaves an open, green pull request. The objectives of the Git and release missions, and the facts given to the controller, say so in the control plane's own words.
3. **The release world merges, as the deployment it is.** The act is authorised as a `Deploy` on the head that the controller accepted at the crossing, with every check of the release world on that head: its pipeline green, and the proof of staging, asked for **before** the merge. The proof is not the tree of a build (nothing is built): it is that **the runner of staging itself started each image that the change writes**, alone and with no setting, and saw it still running after a moment, for the very commit that the pull request is at (`image:started=`, evidence of the runner, never the agent's word). The commit that every world is about stays that head, before the merge and after it. No runner is given the permission to deploy by itself in such a repository.
4. **The gateway merges only a change that it reads, line by line, as versions of images of the problem.** It compares the head with its base on the forge and requires that every file is modified in place, in a file where the product read the version of an image (the code places of ADR 0028), and that every line taken out is replaced at the same place by the same line with another tag or digest of the same image: a line added or removed, another key, another image or registry, a file created, deleted or renamed is not such a change. Each image must be one that an application of the problem runs in production (read in Portarr at that moment), and must be one that staging started (point 3). Anything else is not merged, the refusal is written to the audit trail, and a person merges it. The grant of **every** application of the problem must reach the release world at that moment: for a lot, those of the members it still has.
5. **Production is read by the control plane for each application of the problem**, by the application's own name in Portarr, against the versions that the change wrote (the same reading of its lines, which holds once it is merged): every version written must be seen running by an application of the problem, at the tag written, and at the digest written when only the digest changed; and Portarr says each application is healthy. No release of the forge is waited for. A lot names the application of each of its members.
6. **A row of an image made elsewhere goes to production** where its repository declares point 1, its application is known and the grant of that application reaches the release world. It keeps its reason (`ImageMadeElsewhere`), which is what keeps such rows a lot of their own, and has no stop before production to tick: the merge is the release.
7. **A pipeline is still required.** Past staging the pipeline must be green on the exact head (FR-MAN-7); a repository with no pipeline does not go further than staging, as before.

## Consequences

- A third-party application whose version is written in a GitOps repository goes from the row to production with no hand: staging starts the image, the pull request is opened, its pipeline passes, the release world merges it and reads the application in Portarr.
- **A merge by Orchestrarr now deploys.** What bounds it: the declaration, the grant of each application, the approval, the files of point 4, the proof of point 3 and the pipeline. The credential that merges is the gateway's (ADR 0043), never the agent's, which the forge keeps from that branch (ADR 0118).
- The tree that the merge makes is not compared with a tree that staging proved: what is proved is each image, and what is bounded is each line. A base that moved brings what is already in production, and nothing of the change.
- **An image that does not stay up alone with no setting** (it needs a database, a variable) is not proved by the runner: its release is refused and a person merges the pull request. So is a version written on a line of its own (a `newTag` of a kustomization): the line alone does not name its image.
- An image that is written by digest only, with no tag, is not read as a change of version: a person merges it.
- The way back is the loop's (ADR 0040): a release that is not verified in time is a failed push, and the problem goes on.

## Not built

- A repository with no pipeline at all (point 7).
- A stop "at the merge" as a level of trust of its own for sensitive applications: today it is the approval that stops before production.
- Compose files deployed by a script on a host: nothing deploys on the merge there, so the merge is not the release.
- The pipeline of the commit of the merge is not read in this mode: the checks stay those of the head. The table offers production without first reading that the repository has a pipeline or that the application is known to Portarr under its name: both are found in the flow (the work stops in staging, or the release is not verified).
- A review that the forge requires at the merge of the release is a refusal that ends the try, where the Git world would wait for it (ADR 0068).
- A problem that goes back to staging after its pull request was opened leaves that pull request open (the gap of ADR 0083, unchanged).
- The fix-forward instruction after a failed release still speaks of a Dockerfile and a health route: for such a repository the agent is told the failure and works from it, with no instruction of its own.
- A closing check of the release world that the pull request is merged: the release is only said verified by the control plane's own reading (point 5), which requires it, and no runner is allowed to deploy another way (point 3).
