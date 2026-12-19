# 0106: Each try knows the earlier ones, and shows why each change is needed

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-19
- **Spec**: D-162 ([SPEC.md](../SPEC.md)). Builds on [ADR 0099](0099-a-staging-machine-is-clean-for-each-problem-and-an-attempt-goes-on-from-the-last.md) (an attempt goes on from the last one), [ADR 0086](0086-each-mission-leaves-a-note-in-the-agents-journal-of-mnemarr.md) (the agents journal) and [ADR 0105](0105-the-work-has-a-time-target-and-an-overrun-is-told-while-it-runs.md) (time targets).

## Context

A dependency update on a real application (a release tool whose new major version needs a newer node) was tried several times. Each new run of the problem started blind: the free agent did not know what the earlier tries had changed, nor why the controller had sent them back, and made again a change that had already been refused. The controller, for its part, judged each try without knowing what it had asked for before.

The controller sent the last try back because the dossier "never shows why the new runtime is needed": the agent had shown it, but the runner kept only the last five lines of its answer and the control plane cut the dossier at 2000 characters, so the evidence never reached the controller.

## Decision

1. **The earlier tries of a problem are read from the audit trail** of the control plane: each decision of the controller, a send-back **with its remarks** (they are now written in the trail), each end of a mission or of the problem, newest twelve lines, each cut at 1200 characters (the remarks come first in the line). Only what follows the last time the problem was closed is told: a problem that was solved and comes back starts again. The controller gets the newest lines that fit in one field of its prompt. The control plane gives them:
   - to the **free agent** of the staging world, in its claim (`earlierTries`), as data between markers, with where the branches of the earlier tries are on the remote (`agent/<problem>-*`), so that it reads what they changed;
   - to the **controller**, in the data of its prompt, so that it judges the new try against what it asked before and does not ask again for what was already shown.
   No new store: the trail already holds them, and a trail that cannot be read gives none (the work goes on without them).
2. **The agent shows the need before it changes, and its account is read whole.** It is asked to run what fails or read what requires the change first, and to finish with, for each change, why it was needed and the evidence (the command and the line it printed, or the line of the release notes). The runner gives the controller the agent's whole final answer (up to 2800 characters; a longer one keeps its start, the evidence, and its end, the final run, with `[cut]` between), after the runner's own lines in the dossier so that a cut never takes those, and the control plane keeps a field of the dossier up to 4000 characters, the bound the controller reads (an item of a list stays at 2000).

## Consequences

A new try starts from what the earlier ones learnt, and a send-back is answered rather than repeated. The controller judges on the agent's evidence instead of the last lines of its answer. The agents journal (ADR 0086) is not enough for this: it is optional (`JournalMcpUrl`), it is written only when a mission is accepted or ended so it never sees a send-back, and the controller does not read it. It is still where a mission's note goes for later missions and for people; the trail is what the control plane itself knows, and needs nothing else to be running.
