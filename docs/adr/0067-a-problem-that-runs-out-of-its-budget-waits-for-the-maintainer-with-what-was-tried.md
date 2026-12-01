# 0067: A problem that runs out of its budget waits for the maintainer with what was tried

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-01
- **Spec**: D-122 ([SPEC.md](../SPEC.md)), FR-MIS-4 of [FUNCTIONAL.md](../FUNCTIONAL.md), CASE-14 of [USE-CASES.md](../USE-CASES.md). Builds on [ADR 0036](0036-loops-are-bounded-and-a-failure-is-told.md) point 4 (a mission that cannot finish in its budget stops cleanly, the branch and the notes kept, with a report of what was tried).

## Context

CASE-14 is *the mission fails inside its budget (time, attempts); it stops cleanly, nothing half-merged or half-deployed, the branch and the notes kept, and the maintainer gets a report of what was tried.*

Three things stood in the way:
- **The budget that the maintainer approves** (minutes and attempts, signed in the certificate) was not applied. A mission lived as long as the control plane's own lifetime of a mandate, and was sent back as many times as its loop allowed.
- **A bound reached ended the problem as a failure**: the loop at its limit, a mandate that expired, the time of a problem. The maintainer had said on 2026-11-03 that running out of a budget is its own state, not a failure of the work.
- **What came back to the maintainer was one reason**, with nothing of what had been tried.

## Decision

1. **The approved budget is applied to each mission**, within the bounds of the control plane:
   - its mandate lives no longer than the budget of minutes;
   - it hands over no more times than the budget of attempts (a hand-over and the send-backs after it).
2. **The description of a repository may set the budget of its missions**: `budget: { minutes, attempts }` on `repository:<owner>/<name>`. Otherwise the default is generous: 120 minutes, 4 attempts (the hand-over and the three send-backs of the loop).
3. **A budget used up is not a failure.** The problem is **escalated**, which means it waits for the maintainer and is not marked failed. Its note starts with *the budget is used up*, followed by the bound that was reached. This covers:
   - a mission whose attempts are used up;
   - the loop of a problem at its bound (mandates, time);
   - a mandate that expired while its mission ran.

   The mission that ran out ends **stopped**, not failed (FR-MIS-4). The global stop, a withdrawn grant, work that stopped half done, and a mandate that expired with the approval it falls inside (not a budget: the approval's own time) still fail the problem.
4. **Every escalation carries what was tried**, but one. The exception is a suspected exposure of a secret (ADR 0065): the bell shows its note word for word, so it stays the code's sentence alone, and the worker whose change is suspected never speaks in it. The note of the problem, which the screens show, says the reason, then each mission in order: its world, how it ended, how many times it was sent back, and what its worker said, cut short (`TriedReport`). When it is too long, the earliest missions are left out, and it says so. The worker's words are its own claim and are said as such.
5. **It stops cleanly.**
   - A budget is applied at the crossings and by the sweep, never in the middle of an act of the control plane.
   - Every mandate of the problem is revoked, so a runner that finishes after its time hands over nothing that is kept.
   - The branch that a free agent pushed and the dossiers stay where they are.

## Consequences

- CASE-14 is played by `lab/scenarios/CASE-14b.json` on `ledger-worker-e`, a copy whose description gives its missions one minute for the replay:
  1. The history of the project adds a test that takes a minute and a half.
  2. A bump of `requests` is validated.
  3. The staging mission is stopped when its mandate expires.
  4. Nothing is merged, and the problem waits for the maintainer with a note that says the budget is used up and what was tried.

  The copy keeps a normal budget in a shared sandbox (it is a repository like the others there): the replay gives it `budget: { minutes: 1 }` in the sandbox description for its duration, then takes the line out.

  Every escalation carries the report, the one of CASE-14 (an advisory that no version fixes, escalated by the controller) included; only `CASE-14b` checks the note.
- The default budget of a mission goes from 30 minutes and 3 attempts to 120 minutes and 4 attempts. The mandate's own lifetime in the sandbox is 120 minutes, so nothing that passed before is cut now.
- The screens that showed a failed problem for a bound reached now show it escalated, with its note.

## Not decided here, not built

- A mail of the report (lot 4 of the grid): the report is in the note of the problem and in the audit trail.
- A release act already started is not interrupted by the control plane: the mandate is revoked, the runner finishes the act it is in, and its hand-over is not kept. Whether the release world should hold a longer budget than the others is left open.
- The budget of turns of the agent (`MaxTurns`) is signed and not applied.
