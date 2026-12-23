# 0114: Where the forge refuses the checks of a commit, the jobs of its workflows are read

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-23
- **Spec**: D-170 ([SPEC.md](../SPEC.md)). Builds on [ADR 0063](0063-the-frame-of-the-merge-is-read-from-the-forge-and-a-repository-that-fails-it-is-not-admitted.md) (what is read from the forge before a merge) and [ADR 0113](0113-the-runner-reads-a-private-repository-with-the-credential-of-the-mission.md) (the first private repository).

## Context

Before a merge, and for every row of the table, the control plane reads the checks of the head commit: every check run, whatever app reported it. On a public repository anyone may read them. On a private repository the forge gives them only to a key that holds a right a personal token cannot be given (the fine-grained token of the plug and play deployment has no permission for the check runs): the reading is refused.

The first whole-application lot on a private repository (2026-12-23) stopped there: its pull request was green, the checks read as unknown, and the Git world waited for a pipeline that had ended.

The same key reads the runs of the repository's own workflows and their jobs, and a job of a workflow is the check run that the forge's own app reports, under the same name and the same number.

## Decision

1. **The check runs of the commit are read first, as before.** Nothing changes where the forge gives them.
2. **When the forge refuses them for want of a right (and only then: not when the reading fails, when the commit is unknown, or when the forge refuses for another reason such as a limit of rate), the jobs of the workflow runs of that commit are read in their place** and judged the same way: the same names (the checks the operator listed as ignored), the same colours, the same rule for a run that was replaced.
3. **A workflow run that is not over counts as a check that is not over**, even when every job it shows is green: a job that waits for another may not exist yet. A workflow run that ended badly with no job to say so (a workflow that could not start) counts as a check that failed; one that has jobs is told by its jobs alone, since a job the operator listed as ignored makes its run fail too. Where the branch names its required checks, only those names are judged, as on the other path: such a run is then waited for, not red.
4. **What cannot be read whole is unknown, never green**: a reading of the runs or of the jobs of one run that fails, or a page that is full.
5. **What another app reports on the commit is not read this way.** With such a key, on such a repository, the pipeline that is judged is the repository's own workflows. The forge still refuses the merge of a pull request whose required checks are not green, whatever app reports them: that rule of the repository is not Orchestrarr's to read here, and it holds.

## Consequences

- A private repository read with a personal token goes through the Git world, and its rows show their checks in the table.
- A repository whose quality gate is reported only by another app (a scanner that reports a check without a workflow of the repository) and is not a required check of the branch is merged without that gate being seen, on a private repository read with such a key. A key that may read the check runs (an app of the forge) removes the limit; nothing here asks for one.
- Two more readings for each workflow run of the commit, only where the first is refused.
