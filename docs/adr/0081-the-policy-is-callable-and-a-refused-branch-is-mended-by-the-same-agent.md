# 0081: The policy is callable, and a refused branch is mended by the same agent

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-07
- **Spec**: D-136 ([SPEC.md](../SPEC.md)). Applies [ADR 0076](0076-orchestrarr-orchestrates-autonomous-agents-with-as-few-rules-as-possible.md) §2.6 of the plan (fourth vertical): the agent learns what the policy says in its own try, not after it.

## Context

The agent pushes its branch and says it has finished; the control plane then reads the branch on the forge and applies `ChangePolicy`. A branch that the policy refuses (a protected path, a path that the frame forbids, a pipeline weakened, a branch that the default branch has left behind) reached the controller as a dossier with the refusal as an open point, and the controller sent the work back: a send-back is a whole new try (a new clone on a restored machine), counted against three, for a reason that a developer would mend in two minutes.

## Decision

1. **The policy is callable.** `POST /api/v1/runner/missions/{id}/branch-check` takes the agent's branch and the commit it finished at, reads the branch on the forge exactly as the hand-over does for `ChangePolicy`, and answers the reason in words, or null. It keeps nothing and decides nothing; the hand-over reads the branch again, and the control plane's own reading at the hand-over is the one that counts.
2. **A refused branch goes back to the same agent.** After the agent has finished and pushed, the runner asks. When the policy would refuse, the runner runs the agent again, on the machine where its work is, with its task, the reason, and the instruction to mend the same branch and push it again. At most **two** such rounds in a try; each has a push credential of its own, taken back at the end. A round is the agent's own iteration, not a send-back: the evidence says `agent:policy-round=<n>`, the Missions screen shows it as progress.
3. **What is not in the policy stays as it was**: an exposed secret, a secret that the CI gives to the branch (ADR 0061, ADR 0065) and the controller's own judgement are not asked of the agent in a loop; the hand-over decides them. After the last round the runner hands the branch over as it is, and the control plane says no itself if it still must.

## Consequences

- A branch that is behind the default branch (ADR 0080) is mended in the same try: the refusal says to rebase.
- The loop is bounded (two rounds, the time budget of the try) and visible (progress, evidence); it adds no rule that stops the agent.
- Not here: a refusal of the hand-over (exposure, secret) is still a send-back; the budgets in time and cost, and the lead's "never" lists, are the rest of V4.
- Demo: CASE-16e (a development host whose frame forbids `config/**`; the task asks to update `config/versions.json`, which the agent cannot know to be forbidden; the first branch carries it, the control plane says so, the agent mends it; the problem itself asks for that file, so the controller either sends it to a person or accepts the change without it, and the file is left as it was in both cases).
