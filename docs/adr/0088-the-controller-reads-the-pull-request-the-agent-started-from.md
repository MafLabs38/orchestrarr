# 0088: The controller reads the pull request the agent started from

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-12
- **Spec**: D-143 ([SPEC.md](../SPEC.md)). Completes [ADR 0077](0077-the-agent-iterates-in-staging-on-a-pull-request-and-the-code-informs-it-never-overrules.md) and serves [ADR 0076](0076-orchestrarr-orchestrates-autonomous-agents-with-as-few-rules-as-possible.md): the code informs, the controller judges.

## Context

When a free agent works a pull request that does not pass in staging, the controller read the change of the agent's branch **against the default branch**. What the agent takes out of the pull request, or puts back to what the default branch holds, is in no line of that change. The rehearsal of 2026-12-12 showed both sides of it:

- a pull request changed a port and broke the application; the agent put the port back; the controller saw no such line, took the claim of the agent for false and escalated a good repair;
- a pull request brought a link that leads outside the clone and mounted it; the agent removed both; the controller accepted the change without ever knowing they had been there.

## Decision

1. **When the agent hands over a branch for a problem that has a pull request, the control plane reads on the forge what that pull request changes against the default branch**, at the head the approval names, in the same form as the change of the agent. (The masking of an exposed secret, ADR 0061, concerns problems that have no pull request.)
2. **The controller is given both**, each as untrusted text, with one sentence: what is in the pull request and not in the change, the worker took out or put back. What to make of it is its judgement: nothing is refused by code.
3. **A pull request that cannot be read is said to be unread**, and the controller judges with what it has.

## Consequences

- One more reading of the forge at the hand-over of a repaired pull request, and a longer prompt for that mission (each reading keeps its bound).

## Not here

- Telling the maintainer about what a repair removed from a bot's pull request when the controller accepts it: today only an escalation or a finding of the agent reaches the bell.
