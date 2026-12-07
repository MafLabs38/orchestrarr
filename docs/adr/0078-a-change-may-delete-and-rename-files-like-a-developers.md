# 0078: A change may delete and rename files, like a developer's

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-07
- **Spec**: D-133 ([SPEC.md](../SPEC.md)). Applies [ADR 0076](0076-orchestrarr-orchestrates-autonomous-agents-with-as-few-rules-as-possible.md) to the frame of what the agent hands over (second vertical of the plan). Supersedes the sentence of [ADR 0048](0048-a-problem-with-no-pull-request-is-solved-by-a-free-agent-in-staging.md) and [ADR 0077](0077-the-agent-iterates-in-staging-on-a-pull-request-and-the-code-informs-it-never-overrules.md) that says a deletion is not carried.

## Context

`ChangePolicy` carried only files that were added or modified, and the agent was told not to delete or rename. A replacement of a library that leaves a module with nothing to wrap, a framework migration that moves files, the removal of dead code: each is a change a developer makes, and each was refused or avoided. The reason written was that the removal of a dependency is a change to its manifest and the code that used it; it protects nothing that the other rules do not.

## Decision

1. **A deletion and a rename are carried** like any other change. The forge reports them (`removed`, `renamed` with the previous path), and the control plane reads them: the same paths are protected (a secret, an agent's file, a registry file is never deleted, moved, or created by a rename), the frame of the mission applies to both the old and the new path, a pipeline file is never taken away (a deleted workflow cannot be read at the commit, so it is refused as a weakened pipeline), and a rename whose previous path the forge did not say is refused (it cannot be judged).
2. **What takes a file away needs no patch**: a deletion, and a rename that changes no line, add nothing to the repository, so a missing patch (a large or binary file) is not a reason to refuse them. The controller sees the path, the status, where a renamed file came from, and the lines that went.
3. **The agent is told it may**, as a developer would, when the change calls for it.
4. **The tests stay the controller's to judge**: deleting a test file is one more thing it reads (ADR 0076, the decision of 2026-12-07 on the tests); no rule of the code forbids it.

## Consequences

- A copy (`copied`) is still not carried: the forge does not report one for a pull request branch of this kind.
- The size bounds of what the controller reads are unchanged here (60 files, 40 files and 8000 characters shown); they are the next change of this plan, with the cost ceilings.
- Demo: CASE-16b (an abandoned dependency whose only wrapper module is taken away).
