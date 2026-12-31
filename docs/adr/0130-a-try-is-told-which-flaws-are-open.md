# ADR 0130: A try is told which flaws are open, as it starts

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Amends**: [ADR 0048](0048-a-problem-with-no-pull-request-is-solved-by-a-free-agent-in-staging.md) (what the free agent is told)

## Context

The task of a free agent is written when its problem is validated, from what the source of findings says then. After a release, the source is read again (ADR 0101) and a problem that is still reported goes back to staging. That new try was told how many findings were left, not which ones: it kept the task written for flaws that were already mended. On a real lot, one new low flaw appeared at the merge; the next try changed an unrelated package, the controller accepted it, and it was released to production while the flaw stayed open.

## Decision

1. A mission of the staging world, for a problem (or a lot) that holds dependency flaws, is claimed with the flaws that the source of findings lists as open on the repository at that moment (package, fixed version, files, severity).
2. The runner gives them to the agent as data, and says that this list is right where it differs from the written task.
3. A source that says nothing adds nothing: the task stays as it was written.

## Consequences

- One read of the source for each such claim.
- The controller that judges the change still reads the findings as they were at validation: what it says of them may be stale.
