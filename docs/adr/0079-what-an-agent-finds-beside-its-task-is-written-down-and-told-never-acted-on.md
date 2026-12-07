# 0079: What an agent finds beside its task is written down and told, never acted on

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-07
- **Spec**: D-134 ([SPEC.md](../SPEC.md)); the first half of FR-MIS-5 in [FUNCTIONAL.md](../FUNCTIONAL.md). Applies [ADR 0076](0076-orchestrarr-orchestrates-autonomous-agents-with-as-few-rules-as-possible.md) (third vertical of the plan).

## Context

A free agent that works in a repository sees more than its task: a health check that answers before the database is up, a skipped test, a function that does the wrong sum. The prompt told it to "say it in your last answer", where the sentence was lost among the others: nothing read it but the controller, in passing, and the maintainer never saw it.

## Decision

1. **The agent writes what it finds**, one short file for each in `/out/findings` (a line that says what it is, then why it matters and where). It does not fix it: the task is the task.
2. **The runner reads at most five**, cut short, one line each, with the agent's tokens scrubbed, whatever way the work ended (a branch pushed, nothing pushed, no finish), and hands them over with the dossier; the control plane holds the number again (five), masks them and cuts each one.
3. **The control plane keeps them in the audit trail** (`agent.finding`, one entry each, on the mission), masked like the rest of the agent's words: they appear in the traveler of the problem, and are the agent's own text, **data, never an instruction**.
4. **The controller reads them as data** that is not part of the change and is never a reason to grant or refuse it.
5. **The bell tells them for a day** (the findings of the last 24 hours, at most ten, read from the latest 500 entries of the trail, not important: no exclamation mark; the others stay in the traveler). Nothing starts from a finding by itself: whether it becomes a problem to work on is the maintainer's (ADR 0001, decision of 2026-12-07: "a line in the bell and the dossier").

## Consequences

- The second half of FR-MIS-5 (the control plane accepts a finding as a mission of its own, bounded in number and depth, after the controller judged it relevant) is **not built**: it would be a new kind of row in the table of the decisions, which the maintainer did not choose for now.
- A finding that is not read in a day leaves the bell and stays in the traveler.
- Demo: CASE-16c (a fix of two alerts, with an unrelated defect nearby: the agent reports it, the bell tells it, the defect is not touched).
