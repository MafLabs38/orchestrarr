# 0073: A backup that does not work is repaired like any problem with no pull request, and proved on the deployment by a check that the repository declares

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-04
- **Spec**: D-128 ([SPEC.md](../SPEC.md)), CASE-18 of [USE-CASES.md](../USE-CASES.md). Builds on [ADR 0048](0048-a-problem-with-no-pull-request-is-solved-by-a-free-agent-in-staging.md) (the free agent), [ADR 0058](0058-a-release-that-fails-after-its-merge-is-fixed-forward.md) (a release granted only on its runner's word) and [ADR 0020](0020-applications-are-described-in-a-private-configuration-repository.md) (the description is the maintainer's private file).

## Context

CASE-18 is "the backup of an application does not work": the last backup failed or is too old. Nothing in the product knew the fact, and the health route of an application says nothing of its backup: an application whose backup fails answers `200` on `/health` all the same, so a release judged by the health route alone would call a repair "verified" without ever having run a backup.

The maintainer chose (2026-12-04, option A) that the product gains **one** new power, on the development test bed only: the release runner runs **a command that the repository declares in its private description**, around a deployment. It runs no free-form action of its own, and no command that an agent wrote.

## Decision

1. **A backup that does not work is a problem of its own** (`BackupFailing`, nature *failing backup*). The fleet says it (`backupFailing: true` of the repository; on a deployment Portarr would have to report it, and its maintenance report holds no backup data yet: the provider mapping is not part of this decision; the test bed's file states it with a finding of kind `backup`). A source that does not know (`null`) says nothing.
2. **It is solved like every problem with no pull request** (ADR 0048): a free agent in staging looks for the cause **in the repository** (a script, a path, a schedule, a credential's name), repairs it, and the gateway carries the change into a pull request that goes through the merge and the release. The lead tells the agent what it may not do: make a backup succeed by backing up less, delete data or an existing backup, or change the application's own code.
3. **A repository may declare how its deployment is proved by its effect**: `promote.verify`, one line of shell (at most 500 characters, no line break), written on the `repository:<owner>/<name>` entry of the description and nowhere else (a mistake is said at the start). The control plane puts it in the claim of a **release** mission only. The runner runs it on the deployment machine, after the health check, in a subshell **on the deployment machine, as the runner's user** (a command reaches the container with `docker exec "$ORCH_CONTAINER" …`), with `ORCH_CONTAINER` (the container of the application) and `ORCH_PORT` set, with the timeout of a step, and says its word as the evidence `datacheck:exit=N:sha256=…`.
4. **A release is granted only on that word when the repository declares the check.** `MissionEvidence.ReleaseVerified(evidence, dataCheckDeclared)` needs `datacheck:exit=0` when the description declares a command (the conductor reads the description at the crossing); a failed `datacheck` is a release failure like a failed health check (the release is a failed push, fixed forward in staging, ADR 0058, 0040). A runner that skips the check cannot get a grant: the word is missing, and a release with no word is a person's.
5. **No new write power for an agent.** The command is the maintainer's: an agent never writes the description, and a pull request cannot change it (the description is not in the repository). **What the command runs may be code the agent changed** (here the backup script it repaired): the check is a gate added to the health check, not an independent proof of the repair, and a steered agent could make a script that passes it. The declared command should therefore look at the effect and not only at the script's exit status (the test bed's one also finds a non-empty archive), and the controller still reads the diff and the lead forbids backing up less. The runner holds no credential it did not hold, and the free agent stays in the isolated staging machine. On a deployment of the product the runner of releases does not exist yet (nothing deploys), so nothing here is a power of a deployment.

## Consequences

- On the test bed, `CASE-18` plants a backup script that writes to a directory the image never creates, on a copy of `ledger-worker` (`ledger-worker-f`, whose description declares a check that runs the backup in the container and finds a non-empty archive); the agent repairs the script, the pull request is merged and the application is deployed with the check passing. A unit test shows the other half: the check fails, nothing is granted.
- `verify` is the first of the commands a repository may declare. `backup` and `restore` around a deployment (CASE-12, a database major) follow the same rule: declared by the repository, run by the release runner, said as evidence, never free-form.
- The check shows that **a backup can be made now**, in the container that was just deployed; it does not show that the schedule that runs it is in place (that is the application's, and the agent was asked to find the cause in the repository).

- The check runs **after** the deployment, not in the proof in staging (FR-WLD-14): a repair that does not hold is found as a failed release, which is fixed forward (ADR 0058). Running a declared check in staging too is a later decision.

## Not decided here

- Where a deployment reads whether a backup works (Portarr's maintenance report, a backup tool): the finding is a fact of the fleet's source, and the mapping is for the provider that reads it.
- A check run on a deployment that is not a single container built from a Dockerfile (a compose stack, a cluster): the release runner deploys one container today.
- Whether `verify` may be declared by a repository's own file (never decided: the description is private by design, ADR 0020).
