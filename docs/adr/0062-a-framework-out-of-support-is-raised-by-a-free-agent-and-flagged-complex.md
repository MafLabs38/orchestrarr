# 0062: A framework out of support is raised to its supported major version by a free agent, with its runtime when it needs one, and flagged complex

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-11-30
- **Spec**: D-117 ([SPEC.md](../SPEC.md)), CASE-10 of [USE-CASES.md](../USE-CASES.md), FR-FIND-2 (end of support is a source of findings). Builds on [ADR 0048](0048-a-problem-with-no-pull-request-is-solved-by-a-free-agent-in-staging.md) (a problem with no pull request is solved by a free agent in staging) and [ADR 0058](0058-a-release-that-fails-after-its-merge-is-fixed-forward.md) (a newer version of the same image is maintenance).

## Context

CASE-10 is a service one major version behind with breaking changes: the framework (or the runtime) must go up a major version, the code migrated, the tests adapted where needed, the pipelines green, staging verified, and the problem flagged complex. Nothing said what the trigger was or how the lead and the controller judge such a change. A bot's pull request of a major version does not do it: the repair agent of ADR 0044 changes neither the dependencies nor the tests.

## Decision

1. **A framework or a runtime out of support is a dependency finding of kind `unsupported`**, with the installed version and the supported version (`fixedIn`). The lead reads it as "out of support, the supported version is …". It goes through the row of the repository's dependency alerts, like an advisory or an abandoned library (ADR 0048), by the same gates.
2. **The work of the staging world** is to raise it to the supported version named, with the newer runtime of the same image that the new version needs (a stable version that is still supported, preferably the one the repository's pipeline already runs on: the smallest version the framework accepts may itself be out of support), to migrate the code that the new version breaks, and to change a test only where the framework changed what it calls, never so that it checks less. The problem is **complex**: a person tries the application afterwards. The lead is asked to mark it, and **the control plane marks it itself** when a finding of the problem is `unsupported`, whatever the lead answered. The end of the problem is *done, complex* when the plan was marked complex, not only when the worker says so (this holds for every problem whose lead marked it complex).
3. **The controller grants it as maintenance** when every step passes and no test checks less than before; a runtime raised to any stable, supported version of the same image that the framework runs on is not a runtime replaced (ADR 0058, whose "smallest version the change needs" is read here as the smallest that is still supported or above). Another image, another language or a feature removed stays the maintainer's (ADR 0055).

## Consequences

- CASE-10 is played end to end by `lab/scenarios/CASE-10.json`: code written for Flask 1 (a JSON encoder class, `escape` from flask, a hook before the first request) in `ledger-worker`, and a finding that Flask 1 is out of support. The free agent raises Flask to 3.1 and Python 3.7 to a supported version, migrates the three APIs with the tests unchanged, and the change is merged, deployed and checked, flagged complex.
- A scenario may tick a row of one repository among copies that read the same (`{"text", "repo"}`), and the rehearsal moves that repository with the others.

## Not decided here, not built

- Where an end of support comes from on a deployment (Portarr's reports of runtimes and frameworks, endoflife data): the test bed plants it. The source of findings reads it through the same port.
- A major upgrade that needs a migration of data, or of several services together (CASE-12, CASE-19): not this case.
