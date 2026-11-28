# 0059 — A pull request is proved against its unchanged base first, and a failure the base shares is not the change's

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-11-28
- **Spec**: D-113 ([SPEC.md](../SPEC.md)), FR-MAN-6, FR-WLD-14 and FR-STG-5 ([FUNCTIONAL.md](../FUNCTIONAL.md)), CASE-20 ([USE-CASES.md](../USE-CASES.md)). Carries out the maintainer's rule of FR-MAN-6: the runner's proof starts by running the application's checks on the unchanged code, and a failure in staging is blamed on the change only if that first run passed.

## Context

Until now the staging proof of a pull request built and tested the merge result only. When it failed, the worker agent was asked to repair the change, and the controller judged the failure as the change's. A staging that lacks something the application needs (a cache, a database, a data set that its pipeline provides) makes every change fail there, so the agent would chase a fault that is not in the change, and the controller had nothing to tell the two apart.

## Decision

1. **The proof of a pull request runs the application's checks on its unchanged base first** (the head of the default branch as fetched, `origin/HEAD`, the commit the change is merged on), in a full clone of its own on the same staging machine (so that a tool that calls git works in it as in the change), with the recipe that the base's own files call for. The evidence names the base commit and its result (`baseline:commit=<sha>`, `baseline:exit=N:sha256=…`, `exit=timeout` for a run out of time, a failure). A base that cannot be prepared is a refusal, not a base that fails. A base with nothing to build is not run.
2. **The result is a fact for the controller**, written by the control plane outside the untrusted data (FR-MAN-6): a failure of the change is the change's only when the base passed. The result is the runner's report in the dossier, not a fact the control plane fetches itself (an exception to FR-MAN-7, as in ADR 0058): it can only stop the work (an escalation) or tell the controller that a failure is not shown to be the change's, never grant.
3. **When the change fails and its base fails too, no agent repairs the change**, the hand-over is marked complex and carries `proof:failed-with-base`, and **a grant or a send-back of the controller on it is overruled by the code**: the problem is escalated, and a person makes the staging or the base whole (a send-back would prove the same failure again and end the problem as failed, blamed on the change). As in [ADR 0058](0058-a-release-that-fails-after-its-merge-is-fixed-forward.md), a claim of failure of the runner only stops work; an end or an escalation stands.
4. **When the base fails and the change passes**, the claim says so neutrally, and **a grant on it is overruled by the code**: the change either mends the base or makes failing checks pass by weakening them, and no list of file names tells the two apart (the recipe, a manifest such as `package.json` or `pyproject.toml`, or a test runner's configuration all define what the checks run), so a person judges. A different recipe for the change than for its base does not escape it: the base's failure is recorded whatever the change runs.
5. **A failure is shared only when the base and the change ran the same recipe**, and the hand-over says what was compared: the exit codes, not the failing tests, so the failure is "not shown to be the change's alone", and the change's own output is an open point.

## What this does not do

- The free agent's work (a problem with no pull request, a fix forward after a failed release, ADR 0058) does not run the base first **yet**. This departs from FR-WLD-13 and D-93, which ask the proof run to record the checks on the base commit for every change, a repair included (where FR-MAN-6 expects the first run to fail): on a fix forward the failure of the release is read from the runner's release steps instead (ADR 0058). Until it is built (the next pull request), a free agent's change carries no `baseline:` evidence and the controller is told nothing about its base.
- The baseline mission of a staging with dependencies (FR-STG-5) is not built: no application of the test bed declares one. Nothing remembers that a repository's base fails on its staging, so each pull request of that repository is escalated on its own until a person makes it whole.
- The comparison of the base's tests with the new tree's (FR-MAN-7) is not built; the escalation of point 4 stands in for it.
- Every pull request on a base that fails in staging is escalated on its own: nothing parks them or remembers the staging as broken (FR-STG-3; where that verdict lives is an open point of FUNCTIONAL §11).

## Consequences

- Every proof of a pull request runs the checks twice (the base, then the change): about twice the time and the disk of the staging step.
- CASE-20 is played by the lab: a test that needs a Redis cache, planted on the base of `ledger-worker` (the pipeline runs the cache, the staging does not), then a dependency bump; the problem is escalated in about a minute, nothing is repaired or merged.

## Where

- `StagingProof` (the runner); `MissionEvidence.BaselineStep`, `BaselineCommit`, `BaselineHeld`, `FailedWithBase`; the fact and the rule of `ControllerAgent`; the override in `ProblemConductor.DecideAsync`.
- `lab/sandbox.sh` (a plant merged into the base), `lab/scenarios/CASE-20.json`.
