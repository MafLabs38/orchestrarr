# 0082: A mandate lasts as long as its approved budget

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-07
- **Spec**: D-137 ([SPEC.md](../SPEC.md)). Applies [ADR 0076](0076-orchestrarr-orchestrates-autonomous-agents-with-as-few-rules-as-possible.md) (fifth vertical of the plan of 2026-12-06): no rule of the code stops the agent in staging without a reason that lies outside staging.

## Context

A mandate lived at most 60 minutes (`Missions:MandateMinutes`), whatever the budget of minutes that the maintainer approved: an agent that was given two hours was cut at one by a number of the control plane that nobody had chosen for it. It was also a second time limit next to `MaxHoursPerProblem`, which ends the whole problem (six hours by default).

## Decision

**A mandate lasts exactly as long as the approved budget of minutes**, within the approval it falls inside. The 60-minute cap and `Missions:MandateMinutes` are removed; `MaxHoursPerProblem` is what bounds a problem whose budget was mistyped. The agent's own time in one run (`MissionRunner:Repair:FreeTimeoutMinutes`) is the runner's setting and is unchanged.

## Revision, 2026-12-17: the time is of an attempt

The first real run of a free agent on a red pipeline showed that "the approved budget of minutes" was counted from the first attempt of the mission: the checks of the unchanged base and the preparation of the machine take about ten minutes each time, the agent was sent back twice by the controller (rightly: it asked for the failure to be reproduced), and the mandate expired while the agent was making progress. **A mission that is sent back starts another attempt, and the mandate is given the budget of minutes again** (`mandate.renewed`, written to the trail first, as for the issue of a mandate: a longer power is never granted on an entry that cannot be written), within the approval it falls inside. The time of the whole problem is still ended by `MaxHoursPerProblem` (the sweep) and the number of attempts is still the budget's (`MaxAttempts`).

## Revision, 2026-12-29: the wait for a pipeline that the control plane set going

A lot of a whole application was merged, its pipeline after the merge lost its runner and was run again (ADR 0116), and the mandate of the Git world expired eleven minutes before that second run ended green: the wait before the merge and the two waits after it had all been counted in one attempt, and the problem went to the maintainer with its change already in the integration branch.

**When the control plane sets a pipeline going, the mandate of the mission that follows it gets that wait from that moment**: at a merge of the act gateway (of the Git world or of the release) and when failed jobs are run again after a merge, the mandate is extended to now plus `Missions:PipelineWaitMinutes` (Git world) or `Missions:ReleaseWaitMinutes` (release world, which also covers the checks of production), never past the approval, written to the trail first. It is never shortened, and a mandate that has ended is not brought back. This time is not bounded by the approved minutes of an attempt. The runner that waits starts its own wait over once when the control plane says that failed jobs run again (`runsAgain`). `MaxHoursPerProblem` still bounds the whole problem.

## Consequences

- A deployment that still sets `Missions:MandateMinutes` is not harmed: the key is ignored.
- **Not here: a conflict with the base.** It was considered (a free agent resolving it in staging) and left out on purpose: a conflict is a matter of the Git world, where the base moves and where a merge can conflict after staging has proved the change. It is a vertical of its own, with the maintainer's decision first: the Git world owns the conflict, an agent resolves it, and the resolved tree goes back through staging, because the merged tree must be the proved tree (FR-WLD-14). ADR 0049 stands.
