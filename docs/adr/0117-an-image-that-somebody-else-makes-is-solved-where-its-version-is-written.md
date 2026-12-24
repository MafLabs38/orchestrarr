# 0117: An image that somebody else makes is solved where its version is written

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-23
- **Spec**: D-173 ([SPEC.md](../SPEC.md)). Builds on [ADR 0028](0028-the-description-is-the-perimeter-and-the-version-lives-in-the-code.md) (the version lives in the code of the perimeter), [ADR 0051](0051-an-image-problem-is-solved-like-a-dependency-alert-by-a-free-agent-in-staging.md) (an image problem is solved by a free agent in staging) and [ADR 0111](0111-the-lot-is-the-whole-application.md) (the lot); leaves [ADR 0063](0063-the-frame-of-the-merge-is-read-from-the-forge-and-a-repository-that-fails-it-is-not-admitted.md) as it is.

## Context

An application that the operator does not develop (a media server, a remote browser, a tool) is, for whoever maintains it, one line: this image, at this version. Its developers do the rest. The fleet reports such an image when it is behind or runs under a tag that moves, and the table already shows where its version is written in the code of the perimeter (ADR 0028).

Those rows had no action: an image problem was solved only in the repository that builds the image (ADR 0051), and nobody in the fleet builds these. The maintainer asked (2026-12-23) for one clean way to keep them up to date, whatever writes the version (a manifest of a cluster, a compose file, a file of an infrastructure tool): the version is written in one place in git, raising it is a change of that line by a pull request, and the unit of work is the repository that holds the lines (a stack).

## Decision

1. **A row of an image that no repository of the fleet builds is a problem of the repository where its version is written**, when every place that was read is in one repository of the perimeter and that repository is described. The row keeps its application (what the operator knows it as); the repository is what the agent clones and where the change is made. Such rows of one repository are one lot (ADR 0111), apart from the other rows of that repository: a lot goes as far as the lowest of its rows, and these stop at staging (point 4).
2. **An image written in several repositories, or only in one that is not described, stays without action.** Nothing says which one to change.
3. **The agent changes the line and proves the image.** It changes the version where it is written and nothing else, in the form it has there (a tag pinned with its digest keeps both, the digest read from the registry), pulls the new image, starts it on the staging machine the way the file runs it and sees that it answers. It applies nothing to a cluster or to another machine.
4. **Such a row goes up to staging and no further.** The table says so itself, with a reason of its own (`ImageMadeElsewhere`), and neither a grant nor the description of the repository raises it: what merges a repository and what verifies the application afterwards read the repository (its release, the application named like it), not the image, so they would judge the wrong thing. This holds whether a merge into the repository deploys (a GitOps controller watches the branch, ADR 0063) or not. The merge of such a repository as an act of release, and the verification of the application that the image is, are the next step and are not built here. *(Lifted by [ADR 0119](0119-where-the-merge-is-the-release-the-release-world-merges-and-reads-production.md) where the repository declares that its merge is its release: what merges and what verifies then read the files of the images and the application itself.)*

## Consequences

- The rows of third-party images whose version is written in one described repository can be ticked, alone or as the lot of their repository, and are worked on in staging.
- Nothing is merged or deployed by this decision, in any repository: the proof ends in staging.
- The proof that the image starts is the agent's own (it runs it and says what it saw); the runner runs no step of its own on a repository that builds nothing, and says so in the dossier, as before.
- An image that the fleet sees without its name (a container made from an image identifier) has no row at all: that is for the source of the fleet to tell.
