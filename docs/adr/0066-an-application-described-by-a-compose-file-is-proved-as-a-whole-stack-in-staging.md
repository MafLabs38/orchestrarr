# 0066: An application described by a compose file is proved as a whole stack in staging

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-01
- **Spec**: D-121 ([SPEC.md](../SPEC.md)), FR-WLD-14 and FR-VER-1 of [FUNCTIONAL.md](../FUNCTIONAL.md), CASE-19 of [USE-CASES.md](../USE-CASES.md). Builds on [ADR 0059](0059-a-pull-request-is-proved-against-its-unchanged-base-first.md) (the base is run first) and on the maintainer's answer to Q-06 (2026-11-25: the health check is the check, and an application that needs more runs its own end-to-end tests).

## Context

CASE-19: *a front end or one service of a multi-service application breaks after an update; the change is tested where the whole application runs, not only in an isolated container.* The runner's checks in staging came from the files of the repository: the tests of a Node or Python project in a container, and for a compose file only `docker compose config -q`, which reads the file and starts nothing. A change that leaves the file valid and breaks the running application (a service moved to another port, a front end that proxies to where it no longer is) passed staging, and the first place it would have shown was the release.

## Decision

1. **When a compose file describes the application, the staging proof brings the whole stack up on the staging machine** (`docker compose up --build --wait`, under a project of its own for the base and for the change): every service started, **healthy where the compose file declares a health check**, and none stopped on an error a few seconds after the start (a one-shot service that ended cleanly is not a failure). The stack is brought down with its volumes whatever happens; its state and the last lines of its logs are the output of the step.
2. **The tests of the project run first, the stack after them**: a repository with a `package.json` or a `requirements.txt` *and* a compose file runs its tests in a container, then, if they pass, its whole stack (`node+compose`, `python+compose`). A repository with only a compose file runs its stack.
3. **The application says what healthy means**, through the health checks of its compose file, in line with Q-06: Orchestrarr declares no route and runs no tester agent. A health check that goes through the front end to the service behind it makes a break of the chain fail the proof.
4. The same recipe is what the base runs first (ADR 0059) and what a repair of the worker agent is checked with, so a failure of the stack that the base shares is escalated, and one that the change brings is repaired or reported.

## Consequences

- CASE-19 is played by `lab/scenarios/CASE-19.json` on `edge-stack`: the history gives the front end a health check through the proxy, and a bump of the app moves it to another port. The bump fails in staging with the front end unhealthy, while its base passes; the worker agent repairs it (the app back on the port that the front end uses, at the new version), and only the repaired change is merged.
- A repository whose compose file builds its own image (`shop-api`) now builds it and starts it in staging: a proof takes longer (the build of the image), and a Dockerfile that no longer builds fails in staging, not at the release.
- The stack is the change's own compose file, and runs as the staging machine's user on a machine that is isolated and put back to its baseline after each job (ADR 0047). That is the same trust as running the change's tests, which already run its code.
- What must never happen in staging (a real order, a real secret, a call to an outside service) is the application's to settle (USE-CASES, CASE-19): the staging machine holds no secret of the application and cannot reach the local network (ADR 0047); a call that the stack makes to the internet is not blocked.

## Not decided here, not built

- A per-application declaration of a staging stack other than the compose file at the root of the repository (another file name, an inventory of the infrastructure code: FR-STG-6).
- The baseline mission of a staging with dependencies (FR-STG-5): the stack is brought up for each proof, not kept.
- An end-to-end test suite that the application declares for staging: the health checks are what is read today.
