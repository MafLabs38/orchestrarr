# 0101: A release is verified by a second health check and by reading the problem again

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-17
- **Spec**: D-156 ([SPEC.md](../SPEC.md)). Completes [ADR 0098](0098-a-release-is-a-pull-request-into-the-release-branch-merged-by-the-gateway-and-verified-in-production.md) (the release by branch); keeps the decision of the maintainer of 2026-11-25 (Q-06): the health check is the verification, no tester agent, no declared route ([ADR 0058](0058-a-release-that-fails-after-its-merge-is-fixed-forward-and-a-failure-its-runner-reports-is-never-overruled.md), [ADR 0040](0040-the-way-back-is-a-change-the-loop-makes.md)).

## Context

A release was called verified as soon as the new version ran in production and Portarr said the application was healthy. But Portarr's status can be the status read *before* the new container answered, and nothing said whether the problem that started the work was gone: a problem closed on "the version runs" is not closed on "the problem is solved". The maintainer asked for the loop to be closed in production: a smoke test, and a reading again of the element that was corrected.

## Decision

1. **The smoke test is Portarr's own HTTP check, read again.** Portarr checks the public address of an application (status, reason such as "HTTP 302 in 28 ms", instant). The control plane passes that check on with the state of the release (`checkedAt`, and `readAt`, its own clock at the reading). The runner, once it has first seen the new version running, waits for a check made **after** that moment (`MissionRunner:SmokeWaitMinutes`, 15 by default, step `smoke-wait`). A check older than the new version proves nothing about it. An application with no check is verified as before (no smoke route is declared or invented, Q-06). If no new check comes in time the release is **not verified** and says why, so the loop goes on with the same problem (ADR 0040).
2. **The problem is read again where it was found.** `GET /api/v1/runner/missions/{id}/source` makes the control plane read the fleet again (the catalog is refreshed, the table is built as the screens build it) and answer whether the row of the problem is still reported: `cleared`, `reported` (with the text of the row) or `unknown` (the report is stale or in error, the source is none, or the table says that pull requests were not read: a row missing from a table that is not whole is not a row that is gone, as for `HistoryConcluder`). After a verified release the runner asks every `MissionRunner:SourceAskSeconds` (60) for at most `MissionRunner:SourceWaitMinutes` (20, step `source-wait`), because sources lag.
3. **The answer is evidence, not a verdict.** It goes into the dossier of the release (`source:cleared|reported|unknown`, and the open point when reported) and the controller judges it: a release whose work said it removed the problem and which is still reported goes back; a work that said what it left open (a part that no change can fix) is granted. The code does not fail a release on it, so a problem that is only partly fixable never loops for ever. The controller's instructions say so.
4. **Nothing is added to what a release may do**: both readings are reads, no route is called on the application, no credential is added.

## Consequences

- A release is "verified" only when something answered on the new version, and the problem's closure rests on what the source says afterwards.
- Two waits are added to the release world and shown on the Metrics screen (`smoke-wait`, `source-wait`), so that a slow source or a check that does not come is seen as such.
- Not decided here: a threshold or an alarm on those waits; a route-level smoke test (declined by Q-06).
