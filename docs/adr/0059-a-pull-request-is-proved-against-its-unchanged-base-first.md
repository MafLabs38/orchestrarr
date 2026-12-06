# 0059 — A pull request is proved against its unchanged base first, and a failure the base shares is not the change's

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Amended by**: [ADR 0077](0077-the-agent-iterates-in-staging-on-a-pull-request-and-the-code-informs-it-never-overrules.md): points 3 and 4 are superseded; the unchanged base is a fact for the controller and for the agent, never a rule that escalates.
- **Date**: 2026-11-28
- **Spec**: D-113 ([SPEC.md](../SPEC.md)), FR-MAN-6, FR-WLD-14 and FR-STG-5 ([FUNCTIONAL.md](../FUNCTIONAL.md)), CASE-20 ([USE-CASES.md](../USE-CASES.md)). Carries out the maintainer's rule of FR-MAN-6: the runner's proof starts by running the application's checks on the unchanged code, and a failure in staging is blamed on the change only if that first run passed.

## Context

Until now the staging proof of a pull request built and tested the merge result only. When it failed, the worker agent was asked to repair the change, and the controller judged the failure as the change's. A staging that lacks something the application needs (a cache, a database, a data set that its pipeline provides) makes every change fail there, so the agent would chase a fault that is not in the change, and the controller had nothing to tell the two apart.

## Decision

1. **The proof of a pull request runs the application's checks on its unchanged base first** (the head of the default branch as fetched, `origin/HEAD`, the commit the change is merged on), in a full clone of its own on the same staging machine (so that a tool that calls git works in it as in the change), with the recipe that the base's own files call for. The evidence names the base commit and its result (`baseline:commit=<sha>`, `baseline:exit=N:sha256=…`, `exit=timeout` for a run out of time, a failure). A base that cannot be prepared is a refusal, not a base that fails. A base with nothing to build is not run.
2. **The result is a fact for the controller**, written by the control plane outside the untrusted data (FR-MAN-6): a failure of the change is the change's only when the base passed. The result is the runner's report in the dossier, not a fact the control plane fetches itself (an exception to FR-MAN-7, as in ADR 0058): it can only stop the work (an escalation) or tell the controller that a failure is not shown to be the change's, never grant.
3. **When the change fails and its base fails too, no agent repairs the change**, the hand-over is marked complex and carries `proof:failed-with-base`, and **whatever the controller decides, the code escalates the problem**: a person makes the staging or the base whole (a send-back would prove the same failure again, and a send-back at its bound or an end would close the problem as failed, blamed on the change). As in [ADR 0058](0058-a-release-that-fails-after-its-merge-is-fixed-forward.md), a claim of failure of the runner only stops work.
4. **When the base fails and the change passes**, the claim says so neutrally, and **a grant on it is overruled by the code**: the change either mends the base or makes failing checks pass by weakening them, and no list of file names tells the two apart (the recipe, a manifest such as `package.json` or `pyproject.toml`, or a test runner's configuration all define what the checks run), so a person judges. A different recipe for the change than for its base does not escape it: the base's failure is recorded whatever the change runs.
5. **A failure is shared only when the base and the change ran the same recipe**, and the hand-over says what was compared: the exit codes, not the failing tests, so the failure is "not shown to be the change's alone", and the change's own output is an open point.

6. *(2026-11-29)* **The free agent's work runs the application's checks on the default branch as it is, before the agent works** (FR-WLD-13, D-93: the proof records the checks on the base for every change, a repair included). It is a clone of its own, removed before the agent starts, and its result is written `before:commit=<sha>` and `before:exit=N:sha256=…` (`exit=timeout` for a run out of time, which says nothing of the repair; `MissionEvidence.BeforeStep`, `BeforeCommit`, `BeforeHeld`, `BeforeTimedOut`). Unlike point 1, a clone that cannot be prepared (`before:kind=unknown`) or a base with nothing to build (`before:kind=none`) does not stop the agent; it is said, so that a change of recipe is seen against it: a fact for the controller, with its own line, and never a stop. On a repair (a red pipeline, a failed release) a failure before and a pass after is consistent with a repair, never a proof on its own: the controller checks that the change did not alter what the checks run, and when the recipe of the checks changed between the two runs (`before:kind=`, `after:kind=`) a grant is overruled by the code and escalated, whatever the checks did before (another manifest or none left is out of proportion with a maintenance, ADR 0055; a base that could not be read counts as another recipe: it fails closed); a change of test files or test configuration under the same recipe stays the controller's judgment, as the second control with no first (the comparison of the tests, FR-MAN-7, is not built). None of the rules of attribution of points 3 and 4 reads it otherwise.

## What this does not do

- *(Built on 2026-11-29: point 6.)*
- The baseline mission of a staging with dependencies (FR-STG-5) is not built as a mission of its own: the run of the unchanged base that opens every proof plays its part, for a blank machine and, since 2026-12-02, for a whole stack (CASE-20b: a service of the base that does not stay up on the staging machine fails the base, and the change with it). Nothing remembers that a repository's base fails on its staging, so each pull request of that repository is escalated on its own until a person makes it whole; whether a mission that proves the staging once and remembers it is wanted is a choice for the maintainer.
- The comparison of the base's tests with the new tree's (FR-MAN-7) is not built; the escalation of point 4 stands in for it.
- Every pull request on a base that fails in staging is escalated on its own: nothing parks them or remembers the staging as broken (FR-STG-3; where that verdict lives is an open point of FUNCTIONAL §11).

## Consequences

*(CASE-20 now ends merged and released and CASE-20b is decided by the controller, ADR 0077; `FailedWithBase` and the override in `DecideAsync` are removed.)*

- Every proof of a pull request runs the checks twice (the base, then the change): about twice the time and the disk of the staging step.
- CASE-20 is played by the lab: a test that needs a Redis cache, planted on the base of `ledger-worker` (the pipeline runs the cache, the staging does not), then a dependency bump; the problem is escalated in about a minute, nothing is repaired or merged.
- CASE-20b plays it for a whole stack on `edge-stack` (2026-12-02): a worker service of the base needs a queue address that the staging does not have and stops there, so the stack of the base does not stay up, a bump of another service fails too, and the problem is escalated; nothing is repaired or merged.

## Where

- `StagingProof` (the runner); `ChangeProof.RunBeforeAsync` (the free agent's run before it works); `MissionEvidence.BaselineStep`, `BaselineCommit`, `BaselineHeld`, `FailedWithBase`; the fact and the rule of `ControllerAgent`; the override in `ProblemConductor.DecideAsync`.
- `lab/sandbox.sh` (a plant merged into the base), `lab/scenarios/CASE-20.json`, `lab/scenarios/CASE-20b.json` (with its two patches), `StagingProof.Stack` (the state of the services comes last in the output of the step).
