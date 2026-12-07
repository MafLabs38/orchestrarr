# 0078: A change may delete and rename files, like a developer's

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-07
- **Spec**: D-133 ([SPEC.md](../SPEC.md)). Applies [ADR 0076](0076-orchestrarr-orchestrates-autonomous-agents-with-as-few-rules-as-possible.md) to the frame of what the agent hands over (second vertical of the plan). Supersedes the sentence of [ADR 0048](0048-a-problem-with-no-pull-request-is-solved-by-a-free-agent-in-staging.md) and [ADR 0077](0077-the-agent-iterates-in-staging-on-a-pull-request-and-the-code-informs-it-never-overrules.md) that says a deletion is not carried.

## Context

`ChangePolicy` carried only files that were added or modified, and the agent was told not to delete or rename. A replacement of a library that leaves a module with nothing to wrap, a framework migration that moves files, the removal of dead code: each is a change a developer makes, and each was refused or avoided. The reason written was that the removal of a dependency is a change to its manifest and the code that used it; it protects nothing that the other rules do not.

## Decision

1. **A deletion and a rename are carried** like any other change. The forge reports them (`removed`, `renamed` with the previous path), and the control plane reads them: the same paths are protected (a secret, an agent's file, a registry file is never deleted, moved, or created by a rename), the frame of the mission applies to both the old and the new path, a pipeline file is never taken away (a deleted workflow cannot be read at the commit, so it is refused as a weakened pipeline), and a rename whose previous path the forge did not say is refused (it cannot be judged).
2. **What takes a file away needs no patch**: a deletion, and a rename that changes no line, add nothing to the repository, so a missing patch (a large or binary file) is not a reason to refuse them. The controller sees the path, the status, where a renamed file came from, and its size.
3. **The agent is told it may**, as a developer would, when the change calls for it.
4. **The tests stay the controller's to judge.** The maintainer decided it in the chat of 2026-12-07, on the review of pull request 146 (register entry R-146-18): "on s'en fout". ADR 0076 §2 names a test deleted or weakened to make a run green as part of the proof, and that stays the criterion; it is held by the controller reading the change (a deleted test file is one of the paths it reads), not by a rule of the code. The comparison of the test list before and after is a later vertical of the plan.
5. **A move is read at both paths**: a pipeline is never moved away (a rename whose previous path is a pipeline is refused, like a deletion of one), and the masking of an exposed secret (ADR 0061) finds a moved file by the path it had. The lines of a deletion are not shown to the controller nor counted in what it reads; it sees the path, the status and the size.

## Consequences

- A copy (`copied`) is still not carried: the forge does not report one for a pull request branch of this kind.
- The size bounds of what the controller reads were unchanged here (60 files, 40 files and 8000 characters shown); [ADR 0080](0080-a-change-is-read-up-to-a-ceiling-of-the-forge-and-a-branch-that-is-behind-is-made-again.md) raises them.
- Demo: CASE-16b (an abandoned dependency whose only wrapper module is taken away).
