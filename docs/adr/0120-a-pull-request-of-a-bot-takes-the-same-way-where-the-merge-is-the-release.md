# 0120: A pull request of a bot takes the same way where the merge is the release

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-24
- **Spec**: D-176 ([SPEC.md](../SPEC.md)). Answers the question that [ADR 0119](0119-where-the-merge-is-the-release-the-release-world-merges-and-reads-production.md) left to the maintainer.

## Context

Where the description of a repository says that its merge is its release (ADR 0119), a row of an image made elsewhere goes to production: an agent changes the version, the runner of staging starts the image, the release world merges and production is read. A pull request that a bot opened in the same repository for the same kind of change stopped in staging.

The maintainer was asked whether it should take the same way and said yes (2026-12-24): the purpose of the product is to do as much of the maintenance as it can by itself, up to production, with the control plane's own checks, because versions must be raised faster than a person does it.

## Decision

1. **A row that is a pull request of such a repository goes to production**, within the grant read for its repository, with no stop before production (the merge is the release). The other rows of the repository's own (an alert, a failing pipeline) are unchanged: they stop in staging.
2. **Staging starts the images that the pull request writes**, as it does for a change of the agent: the runner reads what the pull request adds since it parted from the default branch and starts each image by itself. This is done for every pull request that is proved, whatever its repository; only where the merge is the release is the evidence asked for.
3. **The applications of such a problem are those that the source of the fleet says run the images whose version the pull request changes.** A pull request names no application: the gateway reads its lines on the forge, then asks the fleet who runs those images. The grant of each of them is read before the merge, and each is read in production after it, as for a change of the agent. Applications that the plan entry names (the rows of images of a lot) are kept beside them.
4. **Nothing else of ADR 0119 changes.** The gateway merges only what it reads, line by line, as the tag or digest of images, in files where the product read an image, each started by the runner for that head. A pull request of a bot that is anything else (an action of a workflow, a chart, a setting) is proved in staging, held in the Git world, and refused at the release with its reason: a person merges it. An image that no application of the fleet runs is refused the same way; a fleet that cannot be read is asked again.

## Consequences

- A bot that keeps such a repository up to date is followed to production with no person, application by application, within their grants: an application granted to staging only keeps its pull request unmerged.
- A pull request of a bot that is not a change of versions of images is offered production by the table and refused at the release. The table does not read the lines of a pull request before the work starts.
- The source of the fleet is read by the gateway while a release waits (kept thirty seconds).
- After a release of images only, "the source lists nothing of the problem" is read as the problem being gone: an image that is no longer behind is no longer listed, and the repository that writes it may not be listed either.

## Not built

- Reading, before the work starts, that a pull request of a bot is a change of versions of images only (so that the table would not offer production to the others).
- A row of an image and the pull request of a bot for the same image are two rows: nothing joins them.
- What ADR 0119 lists as not built stays so; in particular a line is tied to the name of an image, not to the application whose file it is in.
