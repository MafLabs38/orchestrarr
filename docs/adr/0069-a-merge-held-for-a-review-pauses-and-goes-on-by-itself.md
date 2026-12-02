# 0069: A merge held for a review pauses, holding nothing, and goes on by itself once the review is given

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-01
- **Spec**: D-124 ([SPEC.md](../SPEC.md)), Q-14 (answered), CASE-15 of [USE-CASES.md](../USE-CASES.md). Amends [ADR 0068](0068-the-repository-an-agent-works-on-cannot-widen-its-tool-and-a-required-review-is-waited-for.md) point 2, which escalated the problem.

## Context

ADR 0068 made a merge that the forge refuses for a missing review stop the mission and escalate the problem: the maintainer reviewed, then validated the problem again, and staging ran again. Asked in plain words, the maintainer answered SPEC Q-14 on 2026-12-01:
- **a required review is a step that pauses**, as if the work waited for another agent that happens to be a person;
- once the maintainer reviews the pull request, **the flow goes on where it was**: the merge, the release, and the loop if the release fails;
- **while it waits, it must not hold anything that other work needs** (a machine, a slot of the runner);
- it must be seen in the interface, as **an action that waits for the maintainer**.

## Decision

1. **The merge pauses.** When the forge refuses a merge because the rules of the repository require a review that the pull request does not have:
   - the Git mission stops and its mandate is revoked, so no machine and no lane of the runner is held;
   - the problem stays in progress for the line of its repository, marked *waiting for a review since*, so the lot of the repository waits behind it and its base does not move under the change that was proved;
   - the sweep does not stop it: its time does not run, and nothing of it is half done.

   Nothing bypasses the review, and no credential of the product gives one.
2. **It goes on by itself.** The control plane asks the forge about each paused pull request every minute, and at once when the forge says that work moved on its repository. It reads the forge's own verdict on the reviews (`reviewDecision` on GitHub). The merge state of the forge mixes every cause of a blocked merge, so it is not used.
   - **Approved, or no review required any more**: a new mandate of the Git world is issued under the same approval, and the checks of the crossing run on it as on any other. A stop that is engaged, or a grant lowered below the Git world while the merge waited, ends the problem instead of resuming it: the sweep leaves a paused problem alone, so the grant is read when the work would go on. The merge, then the release, go on as usual, with the usual loop. The time of the pause is not counted in the time of the problem.
   - **The pull request is merged by a person**: the work goes on the same way. The Git world finds it already merged at the approved head.
   - **The pull request is closed**: the problem stops.
   - **The approval expired meanwhile**: no new mandate can be issued, so the problem waits for the maintainer, escalated, with a note that says to validate it again.
3. **It is shown as an action of the maintainer's.**
   - The bell gives an important notice for each paused merge: *A pull request of {repository} waits for your review*, with the pull request's number.
   - The problem's card on the Missions screen says *waits for your review*.
   - The notice goes once the work goes on.

## Consequences

- CASE-15 has a third scenario, `CASE-15c`, on `shop-api`:
  1. The lab makes the repository require a review while the round runs.
  2. The merge of a routine bump pauses.
  3. The bell tells it.
  4. The lab removes the rule. It cannot review a pull request that its own account opened, so removing the rule stands for the review.
  5. The work goes on by itself to the release.
- A pull request that the maintainer must review cannot be one he opened himself, as the forge says. For a bot's pull request (Dependabot) he reviews it as usual. For the pull requests that Orchestrarr opens with the maintainer's token, the author is the maintainer: who can review them is the identity question that ADR 0016 left open, and it is not decided here.
- **The repository of a paused merge waits behind it**, as the maintainer asked: its line holds the other problems of that repository (its base does not move under the change that was proved) while every other repository goes on. A problem that waits in the line longer than `Missions:QueuedLifetimeHours` is put aside with why (ADR 0070).
- On the development test bed the approvals are signed by an authority inside the host, whose key changes when the host starts again. A merge paused across a restart cannot go on, and fails, as any problem in progress does there.

## Not decided here, not built

- Who reviews a pull request that Orchestrarr opened with the maintainer's own token (SPEC Q-41).
- A bound on how long a merge may wait for a review (the approval's own expiry ends it, and the line of its repository waits behind it as long as that).

- A mail of the notice.
- Giving the review from Orchestrarr's own screen.
