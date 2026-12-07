# 0080: A change is read up to the ceiling of the forge, and a branch that is behind is made again by the agent

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-07
- **Spec**: D-135 ([SPEC.md](../SPEC.md)). Applies [ADR 0076](0076-orchestrarr-orchestrates-autonomous-agents-with-as-few-rules-as-possible.md) to the size of a change (third vertical of the plan). Supersedes the sentence of [ADR 0078](0078-a-change-may-delete-and-rename-files-like-a-developers.md) that keeps the size bounds.

## Context

`ChangePolicy` refused a change of more than 60 files, or that the controller could not read in full (40 files, 8000 characters of lines). The first bound could never let a framework migration through. The second was not true: the controller's prompt cut that reading at 4000 characters, so it never read "in full" what the policy said it read. And the control plane read one page of 100 files of the forge's comparison, so anything of 100 files or more was refused as "cut".

## Decision

1. **The ceiling is the forge's own**: 299 files (the forge lists 300 at most for a comparison, and a list that fills its three pages may have been cut; the control plane reads the three pages), then 30,000 characters for the list of the files and 60,000 characters of changed lines. Below it the controller reads the change in full: its own cut of 4000 characters no longer applies to that reading (one bound, `ChangePolicy.MaxReadingCharacters`). Above it, the agent makes the change smaller or in several steps.
2. **A branch that the default branch has left behind is still refused, and the refusal says what to do.** This is kept, on purpose: what staging proves is the tree of the commit the agent pushed, the release world requires the tree that is merged to be the one proved (FR-WLD-14), and a branch behind would land as another tree. The agent is told to rebase onto the default branch before it finishes, and a refusal reaches it as a send-back with the reason. That a refusal does not burn one of its attempts is V4 of the plan.

## Consequences

- Reading in passes (a controller that reads a change too large for one prompt in parts) is not built: the ceiling is a cost ceiling, high enough for a migration of a few hundred small files.
- A change above 299 files cannot be integrated in one pull request: the forge does not list more of them.
- The test-list comparison, the pipeline rules reduced to the pure cases and the registry hosts declared in a description remain of the plan, in a later vertical.
- Demo: CASE-16d (an abandoned dependency read by a hundred and thirty modules: the change touches 135 files, read on two pages of the forge, and is merged; the old cut of the list was at 100 files and the old ceiling at 60).
