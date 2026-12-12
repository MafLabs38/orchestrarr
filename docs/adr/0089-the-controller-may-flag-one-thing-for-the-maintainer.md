# 0089: The controller may flag one thing for the maintainer

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-12
- **Spec**: D-144 ([SPEC.md](../SPEC.md)). Follows [ADR 0088](0088-the-controller-reads-the-pull-request-the-agent-started-from.md), applies [ADR 0076](0076-orchestrarr-orchestrates-autonomous-agents-with-as-few-rules-as-possible.md).

## Context

A worker may mend a bot's pull request by taking something hostile out of it: a link to a folder of the machine, a mount of it. The controller reads both changes (ADR 0088) and can rightly grant the mended one. Nothing then tells the maintainer that the pull request carried it: the reasons of a grant are in the traveler, which nobody opens for a problem that ended well.

## Decision

1. The controller's answer has an optional field, **`flag`**: one sentence of its own for the maintainer, about something that looks planted or hostile, even when it was taken out and the work is granted. It does not change the decision, and no code rule reads it.
2. The control plane keeps it in the audit trail (`controller.flagged`, on the mission), one line of 500 characters at most, whatever becomes of the decision.
3. The bell tells it for a day, **as important** (an exclamation mark), apart from what a worker found beside its task (ADR 0079): once for a mission, in the latest words. The traveler of the problem shows it.
4. Nothing starts from a flag: the maintainer decides what to do with it.

## Consequences

- What deserves a flag is the controller's judgement: it may miss one, or raise one that was not needed. It is a line to read, not a control; the checks of the code and the controller's decision are unchanged.
- The text comes from an agent that read untrusted data: it is shown as text, never followed.
