# 0082: A conflict is given to the agent, and a mandate lasts as long as its budget

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-07
- **Spec**: D-137 ([SPEC.md](../SPEC.md)). Applies [ADR 0076](0076-orchestrarr-orchestrates-autonomous-agents-with-as-few-rules-as-possible.md) (fifth vertical of the plan of 2026-12-06): no rule of the code stops the agent in staging without a reason that lies outside staging.

## Context

Two rules of the code stopped work that a developer would simply do.

1. **A pull request that conflicts with its base** was refused by the runner before anything was built, and the problem ended by the code ([ADR 0049](0049-problems-on-one-repository-are-done-one-at-a-time-and-a-conflict-is-not-mended-here.md): "a conflict is not mended here"). Resolving a conflict is what a developer does in a few minutes, on a machine that is thrown away.
2. **A mandate lived at most 60 minutes**, whatever the budget of minutes that the maintainer approved: an agent that was given two hours was cut at one by a number of the control plane that nobody had chosen for it.

## Decision

1. **A conflict is work for the free agent.** When the pull request does not merge on its base, and its head is still the commit that was approved, the runner starts the free agent of [ADR 0048](0048-a-problem-with-no-pull-request-is-solved-by-a-free-agent-in-staging.md) in the clone, where the merge waits with its conflicts, tells it what git said (as data between markers, like what the checks said) and asks it to resolve them, make the checks pass and push its own branch. The control plane reads that branch as any other (`ChangePolicy`, the controller, the gateway opens the pull request, the original is closed).
2. **What stays a hard line**: a pull request that **moved** since it was approved is not worked on (the maintainer approved a commit); and when the agent pushes nothing, the refusal is the one that existed before: the problem ends, the line goes on, a bot's pull request goes back in the line when its bot made it again (ADR 0055).
3. **A mandate lives as long as the approved budget of minutes**, within the approval it falls inside. `Missions:MandateMinutes` stays as a ceiling of the control plane, now **24 hours** instead of 60 minutes: it bounds a budget that someone mistyped, it does not shorten a budget that was approved. The agent's own time in a run (`MissionRunner:Repair:FreeTimeoutMinutes`) is the runner's setting and is unchanged.

## Consequences

- A human's pull request in conflict is no longer "ended at once": it is resolved in staging, proved, and handed over like any change of the agent; only when the agent cannot does the problem end.
- The agent may resolve a conflict wrongly; it is the same risk as any change of the agent, and what protects is unchanged: the policy, the checks of the application and of the pipeline on the exact head, the controller and, for anything that matters, the maintainer's approval.
- Not here: the lead's "never" lists, the controller's rules on proportion, the configurable kinds of work (the rest of the plan).
- Demo: CASE-16f (a pull request that conflicts with the default branch on a version in `package.json`; the agent resolves it, the change is merged and released).
