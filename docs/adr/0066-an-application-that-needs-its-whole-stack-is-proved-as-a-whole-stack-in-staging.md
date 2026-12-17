# 0066: An application that needs its whole stack is proved as a whole stack in staging

- **Status**: accepted
- **Date**: 2026-12-01
- **Spec**: D-121 ([SPEC.md](../SPEC.md)), FR-STG-1, FR-WLD-14 and FR-VER-1 of [FUNCTIONAL.md](../FUNCTIONAL.md), CASE-19 of [USE-CASES.md](../USE-CASES.md). Builds on [ADR 0059](0059-a-pull-request-is-proved-against-its-unchanged-base-first.md) (the base is run first), on [ADR 0047](0047-a-machine-has-a-state-and-leaves-a-reset-isolated-and-qualified.md) (the staging machine is isolated and put back after each job) and on the maintainer's answer to Q-06 (2026-11-25: the health check is the check, and an application that needs more runs its own end-to-end tests).

## Context

CASE-19 is *a front end or one service of a multi-service application breaks after an update; the change is tested where the whole application runs, not only in an isolated container.*

The runner's checks in staging came from the files of the repository:
- the tests of a Node or Python project, in a confined container;
- for a compose file, only `docker compose config -q`, which reads the file and starts nothing.

A change that leaves the file valid and breaks the running application (a service moved to another port, a front end that proxies to where it no longer is) passed staging. The first place it would have shown was the release.

FR-STG-1 says that every application has a staging requirement: a blank machine, its dependencies, or its whole stack. No description could say it yet.

## Decision

1. **The description of a repository says when the application needs its whole stack in staging**: `staging: { requirement: full-stack }` on `repository:<owner>/<name>`, like `mergeDeploys` (ADR 0063).
   - `blank-machine` and `dependencies` are read too, and change nothing yet.
   - A value that is not one of the three, or a requirement written on an id that is not a repository's, stops the start.
   - A declared whole stack is honoured or the step fails: with no compose file at the root of the repository, the proof fails and says so, never passes on the tests alone.
   - The control plane passes the declaration to the runner with the mission.
   - **Nothing is guessed from the files.** A compose file that is not declared is only read (`config -q`), as before. Many repositories hold their production compose file, with an environment file that is not committed and networks of the host.
2. **For such an application, the staging proof brings the stack of its compose file up on the staging machine, after the tests of the project.** It runs `docker compose up --build --wait`, under a project of its own for the base and for the change. The stack must meet three conditions:
   - every service has started;
   - every service is **healthy where the compose file declares a health check**;
   - no service has stopped on an error a few seconds after the start. A one-shot service that ended cleanly is not a failure.

   The stack is brought down with its volumes whatever happens. Its state and the last lines of its logs are the output of the step. The time it has to become healthy is a setting of the runner (`MissionRunner:StackWaitSeconds`, 180 by default, within the step's own timeout).
3. **A stack that reaches outside its clone is not started, and the step fails.** Right before it starts the stack (after the tests, which may write in the clone), the runner refuses a clone that holds a link leading outside it: the engine follows a link when it mounts. It then reads the file as compose resolves it (`docker compose config`) and refuses any of these:
   - a mount of the clone that is not read-only: a service could make a link there while the stack runs, which another service would then mount. A stack keeps its data in named volumes;
   - a mount, a build context (additional contexts included), an environment file or a configuration outside the clone (the container engine's socket, the user's home);
   - an ssh agent of the host for a build;
   - a namespace of the host (network, process, IPC, user, UTS, cgroup);
   - a device;
   - a volume with driver options.

   A privileged service is let through: the engine is rootless, so it holds the user's rights only, and nothing it could reach is mounted in.
4. **The application says what healthy means**, through the health checks of its compose file, in line with Q-06. Orchestrarr declares no route and runs no tester agent. A health check that goes through the front end to the service behind it makes a break of the chain fail the proof.
5. The same recipe serves three runs:
   - the base, run first (ADR 0059);
   - the change;
   - the check of a worker agent's repair.

   A failure of the stack that the base shares is escalated. One that the change brings is repaired or reported.

## Consequences

- **CASE-19** is played by `lab/scenarios/CASE-19.json` on `edge-stack`, which declares its whole stack:
  1. The history gives the front end a health check through the proxy.
  2. A bump of the app moves it to another port.
  3. The bump fails in staging with the front end unhealthy, while its base passes.
  4. The worker agent repairs it: the app goes back on the port that the front end uses, at the new version.
  5. Only the repaired change is merged.
- **The stack is not confined like the tests.** The tests run with every capability dropped and with limits on processes, memory and CPU. The stack runs with what its compose file asks for: privileges, published ports and no resource limits, within the policy of point 3.
  - What contains it is the staging machine: it is isolated from the local network (ADR 0047), holds no secret of the application, and is put back to its baseline before another problem works on it ([ADR 0099](0099-a-staging-machine-is-clean-for-each-problem-and-an-attempt-goes-on-from-the-last.md)).
  - A call that the stack makes to the internet is not blocked.
  - In the same job, a worker agent may then run on the same container engine with the Claude subscription token. The policy of point 3 is what keeps a container of the stack from reaching the engine or the files of the user (and from leaving a container behind that would). `--remove-orphans` brings down what the project started.
- A proof of a declared application takes longer: its images are built and its services started, once for the base and once for the change.
- Published ports open on the staging machine for the time of the step. Its firewall lets in nothing but SSH from the local network (ADR 0047).

## Not decided here, not built

- What `blank-machine` and `dependencies` change in staging (FR-STG-5, the baseline mission of a staging with dependencies).
- A compose file other than the one at the root of the repository, or an inventory of the infrastructure code (FR-STG-6).
- An end-to-end test suite that the application declares for staging: the health checks are what is read today.
