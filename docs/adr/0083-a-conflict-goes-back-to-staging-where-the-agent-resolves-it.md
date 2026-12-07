# 0083: A conflict goes back to staging, where the agent resolves it

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-07
- **Amends**: [ADR 0049](0049-problems-on-one-repository-are-done-one-at-a-time-and-a-conflict-is-not-mended-here.md) (a conflict is not mended by an agent) and [ADR 0055](0055-the-flow-is-a-fab-lots-routes-machines-and-rules-that-keep-it-moving.md) for a pull request that is not a bot's
- **Spec**: D-138 ([SPEC.md](../SPEC.md)). Applies [ADR 0076](0076-orchestrarr-orchestrates-autonomous-agents-with-as-few-rules-as-possible.md) (plan of 2026-12-06, row 5), after the decision of the maintainer on 2026-12-07: a conflict is a matter of the Git world, which passes it on; the resolution is proved again.

## Context

A pull request that conflicts with its base ended its problem by code ("no agent mends it", ADR 0049), whoever the author, except a bot's, whose bot is asked to rebase (ADR 0055). Two places see a conflict: the runner of staging, when it merges the pull request on the base to prove the result, and the Git world, when the forge refuses the merge because the base moved after staging proved the change. The second case ended in an escalation, with a controller reading a refusal of the forge.

## Decision

1. **The Git world passes a conflict on; it does not resolve it.** The act gateway reads the conflict on the forge (the pull request is `dirty`, or the forge refused a merge as "not mergeable" with nothing else to explain it (no review, no check to wait for, no failure on its side) and the pull request, read again while the forge works its state out, is `dirty`; a pull request that is only behind is not a conflict) and says so in its answer to the runner. The runner of the Git world hands over a dossier that carries the marker `refused:conflict`. The code (not the controller) ends that mission and issues a new mandate of the **staging** world for the same problem, same approval, same budgets, same plan: `ProblemConductor.BackToStagingOnConflictAsync`. It is not an attempt of the worker (the base moved, nobody failed): it counts for the mandates of the loop (eight by default, and the hours of the problem), which bound it.
2. **Staging resolves it.** When the runner of staging merges the pull request on the base and git reports a conflict, and the head is still the commit that was approved, it gives the conflict to the free agent ([ADR 0048](0048-a-problem-with-no-pull-request-is-solved-by-a-free-agent-in-staging.md)) in the clone where the merge waits, with what git said as data between markers. The agent resolves it, runs the checks and pushes its own branch; the control plane reads that branch as any other change (`ChangePolicy`, the controller), the gateway opens the pull request from it, the original is closed when it is merged, and **the runner proves the resolved tree**, because the merged tree must be the proved tree (FR-WLD-14). The same path serves a conflict seen at the first proof and one sent back by the Git world.
3. **What stays a hard line**: a pull request whose head **moved** since it was approved is never worked on (the check is made once, before the merge result is looked at); and an agent that pushes nothing leaves the refusal as it was (the problem ends, the line goes on, a bot's pull request goes back in the line). An agent that worked and did not deliver (it ran out of time, its branch does not pass the steps) is handed over as it is: the controller reads what it did, as for any change of the agent.
4. **A bot's pull request** that is behind or conflicting **before** its problem starts is still parked and its bot asked to rebase (ADR 0055): the bot owns its branch. A conflict that appears after the problem started goes the way above, whoever the author.
5. An application with no staging world, or whose powers no longer reach the Git world, ends there with the reason.

## Consequences

- A conflict is no longer "ended at once" for a person's pull request: it is resolved first, and ends only when the agent cannot.
- The Git world gains no tool and no power: its marker can only send the work to a world with less power. A runner that claims a conflict wrongly loses a round of staging, bounded by the loop.
- The pull request that a repair carried and that conflicts again stays open on the forge; the host forgets it for the problem (a new proof starts from the pull request as it is).
- Demo: CASE-16f (two bumps that touch the same files: the second conflicts once the first is merged, and is resolved in staging) and CASE-16g (the base moves while a pull request is in flight: the Git world passes the conflict back, staging resolves and proves it again, it is merged).
