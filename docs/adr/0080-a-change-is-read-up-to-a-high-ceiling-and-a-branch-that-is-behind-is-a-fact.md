# 0080: A change is read up to a high ceiling, and a branch that is behind is a fact

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-07
- **Spec**: D-135 ([SPEC.md](../SPEC.md)). Applies [ADR 0076](0076-orchestrarr-orchestrates-autonomous-agents-with-as-few-rules-as-possible.md) to the size of a change and to its freshness (third vertical of the plan). Supersedes the sentence of [ADR 0078](0078-a-change-may-delete-and-rename-files-like-a-developers.md) that keeps the size bounds.

## Context

`ChangePolicy` refused a change of more than 60 files, or that the controller could not read in full (40 files, 8000 characters of lines), and refused any branch that the default branch had left behind. The first bound could never let a framework migration through. The second was a lie: the controller's prompt cut the reading at 4000 characters, so it never read "in full" what the policy said it read. And a branch that is behind is not wrong: the pipeline of the pull request proves it on the merge result, and the forge says when it conflicts.

## Decision

1. **The ceiling is high, and below it the controller reads everything**: up to 400 files (300 listed by their path and size) and 60,000 characters of changed lines. A change above is refused, and the agent makes it smaller or in several steps. The controller's own cut of 4000 characters no longer applies to the reading of the change (it still applies to every other field).
2. **A branch that is behind the default branch is integrated.** How far behind is told to the controller as a fact ("the default branch has N newer commits"); the pipeline of the pull request, which runs on the merge result, and the forge's own merge state judge the rest. The agent is told to rebase onto the default branch before it finishes if it moved while it worked.

## Consequences

- A real conflict is not rebased by the control plane: the pull request carries it and the merge is not possible until the agent mends it (the loop of V4, which turns "refused" into "given to the agent").
- Reading in passes (a controller that reads a change too large for one prompt in parts) is not built: the ceiling is a cost ceiling, high enough for a migration of a few hundred small files.
- The test-list comparison, the pipeline rules reduced to the pure cases and the registry hosts declared in a description remain of the plan, in a later vertical.
- Demo: CASE-16d (an abandoned dependency read by seventy modules: the change touches more than seventy files and is merged).
