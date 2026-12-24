# 0119: Where the merge is the release, the release world merges and reads production

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-24
- **Spec**: D-175 ([SPEC.md](../SPEC.md)). Builds what [ADR 0063](0063-the-frame-of-the-merge-is-read-from-the-forge-and-a-repository-that-fails-it-is-not-admitted.md) point 6 left unbuilt, and lifts point 4 of [ADR 0117](0117-an-image-that-somebody-else-makes-is-solved-where-its-version-is-written.md) where a repository declares it.

## Context

A repository that a GitOps controller deploys from has no release of its own: whatever is merged into its branch runs in production a few minutes later. A merge that may deploy is a release act, so the Git world refuses it (ADR 0035, ADR 0063), and nothing else merged it: a problem of such a repository stopped in staging, with a pull request that the maintainer merged by hand. That is where the images that somebody else makes are written (ADR 0117): the application of a third party is one line, an image at a version, in a manifest.

The maintainer asked for these applications to be maintained to production like his own (2026-12-23), with the merge limited to the files where the image is written, and only where he agreed that a merge is the release.

## Decision

1. **The description of a repository may declare that its merge is its release: `promote.mergeIsRelease: true`.** It is said of a repository, never together with `promote.mergeDeploys: false` or `promote.release`. It grants nothing by itself: the plan entry, the grant of each application and the approval still bound what is done.
2. **The Git world merges nothing in such a repository.** It opens the pull request and waits for its pipeline; the gateway answers that the pull request is *held*, ready, when it is at the head that staging proved, not behind its base, and its pipeline is green. A base that moved since the proof sends the change back to staging, as a conflict does (ADR 0083). The check "a merge that may deploy is not made under a Git mandate" is not raised there, because no merge is made there. An approval that stops before production therefore leaves an open, green pull request.
3. **The release world merges, as the deployment it is.** The act is authorised as a `Deploy` on the head that the controller accepted at the crossing, with every check of the release world on that head: its pipeline green, and the proof of staging, asked for **before** the merge (the head is the commit whose tree staging proved and its base has not moved, so the merge makes that tree). The commit that every world is about stays that head, before the merge and after it.
4. **The gateway merges only a change of the files where the product read the version of an image** (the code places of ADR 0028, in this repository). A pull request that changes anything else is not merged: its merge would deploy more than a version, and a person merges it. The grant of **every** application of the problem must reach the release world at that moment, for each member of a lot, not only the first.
5. **Production is read by the control plane for each application of the problem**, by the application's own name in Portarr, against what the merged files write at the commit of the merge: each image of the application that the change writes runs at the tag written there, and Portarr says the application is healthy. No release of the forge is waited for. A lot names the application of each of its members.
6. **A row of an image made elsewhere goes to production** where its repository declares point 1, its application is known and the grant of that application reaches the release world. It keeps its reason (`ImageMadeElsewhere`), which is what keeps such rows a lot of their own, and has no stop before production to tick: the merge is the release.
7. **A pipeline is still required.** Past staging the pipeline must be green on the exact head (FR-MAN-7); a repository with no pipeline does not go further than staging, as before.

## Consequences

- A third-party application whose version is written in a GitOps repository goes from the row to production with no hand: staging starts the image, the pull request is opened, its pipeline passes, the release world merges it and reads the application in Portarr.
- **A merge by Orchestrarr now deploys.** What bounds it: the declaration, the grant of each application, the approval, the files of point 4, the proof of point 3 and the pipeline. The credential that merges is the gateway's (ADR 0043), never the agent's, which the forge keeps from that branch (ADR 0118).
- Between the last check and the merge the base can still move (a few seconds): the merge then makes a tree that staging did not prove. The closing checks of the release world read the tree of the merge and send the problem to a person; nothing is rolled back (ADR 0040).
- An image that is written by digest only, with no tag, cannot be verified this way: the release waits and is not verified.
- The way back is the loop's (ADR 0040): a release that is not verified in time is a failed push, and the problem goes on.

## Not built

- A repository with no pipeline at all (point 7).
- A stop "at the merge" as a level of trust of its own for sensitive applications: today it is the approval that stops before production.
- Compose files deployed by a script on a host: nothing deploys on the merge there, so the merge is not the release.
