# 0125: A repository names the applications that its release deploys

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-27
- **Spec**: D-181 ([SPEC.md](../SPEC.md)). Completes [ADR 0098](0098-a-release-is-a-pull-request-into-the-release-branch-merged-by-the-gateway-and-verified-in-production.md).

## Context

A release through a release branch is verified in production by reading the application named like the repository (ADR 0098). Two ordinary repositories do not fit: one whose application has another name in production, and one that builds several applications (a front end, an API, a worker) from the same commit. Such a release would be merged, published and deployed, and then waited for until its time is up, because nothing in production has the name of the repository.

## Decision

1. **The description names them.** `promote.applications: [<id>, ...]`, with `promote.release`, lists the ids in production (those of Portarr) of what a published release deploys: one to twenty different plain ids, in small letters (production is asked for an id in small letters, whatever is written). It is refused without a release branch, and with `promote.deployStatus`, where the applications of the problem are what is read (ADR 0122).
2. **The release is verified when every one of them is.** Each is judged as the only application of a repository is: it runs the published version, Portarr says it is healthy, and its check, when it has one, sees no error. One that is behind, sick or not readable is waited for, and the detail names it.
3. **Nothing changes without the setting**: the application named like the repository is read.

## Alternatives

- **Rename the application, or add one in Portarr that groups the workloads**: it bends the portal, which people read, to a convention of this product, and shows the same workloads twice.
- **Find the applications by the repository that Portarr links them to**: the list of what a release must reach would then change by itself with the catalogue of another product. What proves a release is written by the maintainer.

## Consequences

- Every named application must be published with the version of the release. One that a repository deploys at its own pace is not named; its state is then not part of the verification.
- The grants are unchanged: naming an application here only says where the release is read.
