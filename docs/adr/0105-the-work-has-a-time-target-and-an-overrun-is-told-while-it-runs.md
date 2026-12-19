# 0105: The work has a time target, and an overrun is told while it runs

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-19
- **Spec**: D-161 ([SPEC.md](../SPEC.md)). Builds on [ADR 0100](0100-every-step-of-a-problem-is-timed-and-a-dashboard-shows-it-per-world-and-per-kind.md) (the steps are timed) and [ADR 0059](0059-a-pull-request-is-proved-against-its-unchanged-base-first.md) (the base is proved first).

## Context

A dependency update on a real application (a release tool whose new major version requires a newer node) took 3 hours 40 minutes for about 30 minutes of useful work. The steps were timed (ADR 0100), but nothing compared them with what they should take, so nobody looked while it ran: four tries, two of them lost against the same limit of the product itself, and each try proved again the same unchanged base (7 to 14 minutes each time).

A developer knows roughly how long a task should take, and wonders when it takes much longer.

## Decision

1. **Every problem has a time target.** The lead gives one when it plans (`target_minutes`, aggressive on purpose: a dependency update, 30 to 45 minutes); a target out of bounds (5 minutes to 8 hours) or none means the default of the settings, `Missions:TimeTargets:ProblemMinutes` (45).
2. **Every step has a target** (`Missions:TimeTargets:StepMinutes`, by the names of ADR 0100; defaults: the agent 25 minutes, the base run 8, the proof 10, the waits for a pipeline or a release 20, for the smoke check or the source 10, the agent's preparation 3, the clone 2, the hand-off between worlds 5, the planning, the judgement and an act 3). The wait in the line and the work of a world as a whole have none: the first is not work, the second is the sum of its steps.
3. **An overrun is told while it runs**: the status (`/api/v1/system/status`, `overruns`) lists the problems and steps that run beyond their target, and the bell shows each as important work, with its time and its target. **It stops nothing**: a target is a reason to look at what is happening, not a limit (the budget of the mission stays the limit, ADR 0067).
4. **A base that passed is not proved again in the tries of the same problem** for the same commit and the same command: the runner keeps it in its own memory (ADR 0099) and gives the same evidence. A base that failed is run again, since a failure may have been the network of a moment; another problem runs it again, on a machine restored from a reference that may have changed.

## Consequences

Whoever watches the work (the maintainer, or the coding agent during the tests in real conditions) is told as soon as something takes too long, and can look while it runs. The targets are guesses at first; they are settings, and the measures of ADR 0100 say whether they are right.
