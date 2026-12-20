# 0104: A release is not judged while Portarr cannot be read

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-18
- **Spec**: D-159 ([SPEC.md](../SPEC.md)). Completes [ADR 0098](0098-a-release-is-a-pull-request-into-the-release-branch-merged-by-the-gateway-and-verified-in-production.md) and [ADR 0101](0101-a-release-is-verified-by-a-second-health-check-and-by-reading-the-problem-again-at-its-source.md); applies the parity test of `CLAUDE.md`.

## Context

The first real release of Portarr by Orchestrarr went through: the new version ran in production and Portarr said it was healthy. A few seconds later, when the controller was asked to judge the release, the control plane could not read Portarr: the application released was Portarr itself, which was restarting. The controller read "what runs in production is not known", judged that the release did not verify, and the problem started a fix forward in staging for a release that had worked.

A developer who cannot open the dashboard because it is restarting looks again a minute later.

## Decision

1. **What runs in production not being known is not a release that failed.** When the control plane cannot read Portarr for a release, the controller is not asked: the mission stays handed over and is asked about again at the next asking (every 45 seconds), and the Missions screen says why.
2. **Bounded.** After `Missions:ProductionReadWaitMinutes` (15) without a reading, the controller judges the release on what is known, as before; the mandate's own time still bounds everything.
3. Nothing else changes: a reading that says the application is not healthy, or runs another version, is judged at once. *Amended by [ADR 0107](0107-four-faults-of-a-real-release-are-the-loops-to-absorb.md): a reading that says the application is not healthy is read again for the same time allowed (it may still be starting), then judged.*

## Consequences

- Releasing Portarr, or releasing anything while Portarr restarts, no longer starts a fix forward on a false alarm.
- The memory of when the reading began is the control plane's own: a restart of the control plane starts the time allowed again.
