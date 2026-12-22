# 0070: The decisions say what the missions will do, and a row that is validated never comes back to them

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-01
- **Spec**: D-125 ([SPEC.md](../SPEC.md)), FR-MIS-11 of [FUNCTIONAL.md](../FUNCTIONAL.md). Builds on [ADR 0056](0056-the-screens-follow-the-fab.md) (the decisions to take and taken, the Queue) and [ADR 0063](0063-the-frame-of-the-merge-is-read-from-the-forge-and-a-repository-that-fails-it-is-not-admitted.md) (a repository whose merge may deploy is not admitted); amends [ADR 0055](0055-the-flow-is-a-fab-lots-routes-machines-and-rules-that-keep-it-moving.md) point 3 (the requests to a bot) and the point that the validation answers when the last row is placed (it answers at once, and the planning goes on behind it), [ADR 0049](0049-problems-on-one-repository-are-done-one-at-a-time-and-a-conflict-is-not-mended-here.md) and [ADR 0056](0056-the-screens-follow-the-fab-flow-dispatch-traveler-and-decisions.md) (the bound of the line and of a hold is `Missions:QueuedLifetimeHours`, a day, not the two hours of an approval).

## Context

On 2026-12-01 the maintainer ran the test he cares about:
- he ticked the whole table of decisions on the test bed (about a hundred rows) and validated it, then watched the screens.

What he saw:
- rows that could not be ticked;
- rows that came back to the decisions to take after he had validated them.

His rule:
- every row of the decisions can be validated, or it has nothing to do in the table;
- once validated, a row never comes back: it is followed in the decisions taken (the one exception is a bot pull request that its bot has rewritten for another version: it is another change, ADR 0109 point 5);
- a list may be as long as he wants, and only the priority and the resources pace it.

The same test, played again by the coding agent and watched on every screen minute by minute, found what broke that rule, and where a screen did not say what the product was doing:
- **The table said how far a row goes by the first design's runners** (the typed tasks). The missions do not use them, so every row read *qualification, no runner*: a plan of one step, *validate, nothing merged*, while the missions merge and release. A row that the conductor refuses at its start (a repository whose description does not declare that a merge does not deploy, ADR 0063) was offered all the same, and was put aside once validated.
- **The decisions taken disappeared when nothing was left to decide**, the moment they matter most. The answer of the validation disappeared with them.
- **The Queue showed only the operations already placed**, not the rows the lead was still planning, so most of a large selection was seen nowhere on it.
- **A validated row came back to the decisions to take**:
  - for a moment, while its problem left the line and its start read the forge (in neither the line nor in progress);
  - for good, when that start was refused (only the trail said it);
  - at each read of a fleet that is a file (the sandbox's), which never observes the fix.
- **The fifth bot pull request of a lot was put aside for its place.** Each merge before it put it behind its base again, and its bot was asked to rebase it at most four times in all, even though the bot had answered each time.

## Decision

1. **With the missions on, a row says how far the missions take it.** That is:
   - the release, or the merge when the person stops it before production;
   - within the grant of its application, read now (the conductor reads it again at each crossing);
   - an exposed secret stops at the merge (ADR 0061).

   The screen, the bell and the validation read the same table, so no row offers a step that will not be done, and none hides one that will.
2. **A row that the conductor would refuse for a reason the table can know is not offered.** A repository whose description does not declare that a merge into it does not deploy is not admitted to the Git world, which every plan reaches (ADR 0063 point 4). Its rows have no action, and the bell lists them with the reason: *a merge may deploy*. *(Amended by [ADR 0087](0087-a-change-that-cannot-be-merged-is-still-proved-in-staging.md), 2026-12-11: these rows go up to the staging only, with the reason; only the rows of a pipeline to create and of a secret to take out keep no action.)* What only the forge shows (its workflows, its settings) is read when the problem starts. A row that it refuses then is a decision taken, put aside with what the forge showed.
3. **A row that is validated is a decision taken until its problem ends, and after.**
   - **While it starts**: once it leaves the line, it is counted as taken until it is recorded as in progress.
   - **When its start is refused** (from the line as at its validation): it is put aside with why, in the decisions taken, and validated again from there.
   - **When it is done**: a fleet that is a file observes nothing new when it is read again, so its observation is as old as the file. A fix done after it is not taken for a problem that a newer observation still reports.

   The bell's list of problems left aside never lists a problem that was taken or done.
4. **The screens show the whole selection.**
   - The decisions taken, and the answer of the validation, stay in view when nothing is left to decide.
   - The Queue lists the rows the lead still plans at the end of its line, in the order they are planned. They have no lever (priority, hold) until they are placed.
   - A bot's pull request parked while its lot is busy says when it is read again.
   - A long note of a decision taken is shown on two lines, and whole on hover and in the History.
5. **The wait for a turn is not work.** A problem waits in the line of its repository for as long as the line is, and only the priority and the resources pace it. The line's bound is a setting (`Missions:QueuedLifetimeHours`, a day by default, not the two hours of the approval that is made when the work starts). A problem that waits longer is put aside with why, in the decisions taken, and never silently returned to the decisions to take. On the test bed the approval lasts a day (`Missions:SandboxApprovalHours`) so that the wait for a machine does not use it up.
6. **The missions that are not over are read by state, never among the newest.** A mission is made when its problem starts and may wait hours for a machine, so on a long list it hands over behind a hundred newer ones. The controller is asked about the missions that handed over, a runner is offered the ones that wait for it, and the screens show the problems in progress, among the missions that are not over (`IMissionStore.Open`), however old they are. The pass of the controller and the pickup of the runner looked among the newest hundred and two hundred missions: a long list stopped there, the problems standing still with nobody to decide.
7. **Only the requests that a bot left unanswered count against it** (amends ADR 0055 point 3). A new head from the bot is its answer, and the count of requests starts again from it. The last pull request of a long lot is therefore not dropped for its place in the line. Two requests in one wait, and four left unanswered, still bound what is written to a bot that does not answer.

## Consequences

- On the test bed, the table reads *validate, merge, production* for a granted application, and *validate, merge* for one granted up to the Git world (a compose stack). The rows of `shop-api-d` (the copy of CASE-21 whose description declares nothing) are in the bell. The scenario `CASE-21` still finds the repository not admitted: it plants a pull request and validates it through the API, which refuses it at once (the table changed).
- The table of the first design (the typed tasks of the Runner) is unchanged: a deployment without the missions reads it as before.
- A problem that waited longer than the line allows, or whose start was refused, is put aside for a day in the decisions taken, then offered again if it is still reported, as one that failed (ADR 0056).
- The end-to-end test of the maintainer (`big-test` in the developer's scratch, not committed) ticks every row of the table, validates it, and watches every screen each minute until every validated problem has ended. It is the check that this decision holds.

## Also in this change

What the long end-to-end runs showed, each a behaviour of the code that the decisions above rely on:
- **The lead plans the first operation of every lot before the second of any**, each lot in the order of its route (the machines get work at once, instead of waiting behind the plans of operations that cannot be placed yet). The planning has no cap on the number of rows (`Agents:LeadMaxRows` is gone), nor does a selection (the cap of 400 rows is gone).
- **The global stop abandons the validations being planned** (by the stop endpoint and by the pass of the starter), and the rows are put aside with why (`stopEngaged`); a stop that is released does not start them again.
- **A machine goes to the mission that the line shows first** (priority, then the later world, then the rank in the route, then the oldest), not to the smallest identifier.
- **A pull request that Orchestrarr opened is carried by its problem**: it is not a decision of its own to take while its problem runs, nor when it waits for a review.
- **A problem that is over and never had a mission** (done by another operation because its bot closed the pull request, put aside before it started) stays among the decisions taken.
- **A merge that failed on the forge's side** (a 500-class error, no answer) is asked again by the runner, instead of ending the problem.
- **The controller is told that a bot's bump of a pipeline tool is the operation itself** (no worker wrote the change, so there is no justification to wait for); it still checks the lines.
- **A paused merge resumes only if the grant still allows the Git world and no stop is engaged**: the sweep leaves a paused problem alone, so the grant is read when the work would go on. The sweep ends a paused problem whose approval has expired (nothing could resume it, and it would hold the line of its repository for nothing).
- **The certificate of a problem reaches no further than the table promised**: a row shown as a merge has an entry that stops at the Git world, whatever the grant becomes while it waits; and validating again, from the decisions taken, never widens what an earlier run of the same problem was allowed to reach, **unless that run stopped at the staging world**: a person narrows to the Git world and no further, so a stop at staging was the table's (the grant was lower then), and the table is read again (2026-12-15: the grant of an application was raised and its problem, validated once before, could not follow it).
- **A row that is already being planned, waits in the line, starts or is in progress is not planned again** by a second validation (a double click, a second tab): every plan is a run of the subscription. Nothing enters the line while the global stop is engaged.
- **The controller is told that a bump is the bot's own only if no worker repaired the pull request.**
- **The planning, the line and the refused rows are in memory**: a restart of the host sends back to the decisions to take the rows that were not placed yet. *(Amended 2026-12-20: the line is kept in the SQLite file, ADR 0049; the planning and the refused rows are still in memory.)* The rows put aside and the problems are in the store.

## Not decided here, not built

- **How a deployment's approval covers the wait in the line.** On the test bed the host signs the approval of a problem itself, when the work starts, so a wait of up to `Missions:QueuedLifetimeHours` costs nothing. In a deployment the maintainer's certificate (ADR 0001) is signed with his code at validation and cannot be signed again at the start without him: its lifetime, or a second confirmation at the start, must be decided by the maintainer before the missions leave the test bed.
- Known limits, to build next: the rows being planned and the refused rows are in memory (a restart sends them back; the line is kept since 2026-12-20, ADR 0049); `missions` and `problems` have no indexed `state` or end time (the queries are cheap at the size of the test bed, 0.3 ms for 100 missions); the status endpoint builds the table; and the ceiling of a row is coded in the Host for the screen and in the Core for the conductor.

- Leaving aside, from the decisions taken, a problem that waits for the maintainer (escalated), without validating it again.
- A row of a bot's pull request and a row of an image that make the same change on one repository (a runtime raised by both): the second finds the change already made and the controller escalates it. Merging the two rows is left open.
