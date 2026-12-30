# 0128: Releases by the forge run side by side

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-30
- **Spec**: D-184 ([SPEC.md](../SPEC.md)). Amends [ADR 0053](0053-each-world-has-lanes-and-a-machine-is-never-idle-while-a-mission-waits.md) point 1.

## Context

ADR 0053 gives the release world one lane, the one of its deployment machine. A runner that releases by the forge ([ADR 0098](0098-a-release-is-a-pull-request-into-the-release-branch-merged-by-the-gateway-and-verified-in-production.md)) holds no machine, so it had one lane with no machine. Such a release mostly waits: for the pipeline of the release branch, for the rollout, for a health check to run again, and for the source of the problem to stop reporting it. On 2026-12-30 a release that was already healthy in production waited twenty minutes for its source, and the release of another application waited behind it for no reason.

## Decision

**A runner that releases by the forge follows several releases at once**: `MissionRunner:ReleaseLanes`, 1 to 10, 3 by default, said to the control plane like the other lanes. A release on a deployment machine keeps the one lane of that machine.

Two releases never touch the same repository: one problem of a repository is in progress at a time (ADR 0049). Nothing changes in what a release may do, nor in the checks before its merge.

## Consequences

- A release that waits no longer holds the releases of other applications.
- Releases of several applications can reach production in the same minutes.
- Two repositories can change one application (`promote.applications`, ADR 0125; a repository whose merge deploys an image of another, ADR 0119). Their releases may then be verified at the same moment, and an application that one of them breaks reads unhealthy for both: the other one is fixed forward for a fault that is not its own. It could already happen one after the other; side by side it is more likely. No lock is added.
- The wait itself is not shortened: a source that goes on reporting findings published after the validation is still waited for, up to `MissionRunner:SourceWaitMinutes`.
