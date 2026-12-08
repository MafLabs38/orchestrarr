# 0086: The check that failed after a release is given to the agent to run

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-08
- **Amends**: the fix forward of a failed release ([ADR 0055](0055-the-flow-is-a-fab-lots-routes-machines-and-rules-that-keep-it-moving.md)) and the declared check of [ADR 0073](0073-a-backup-that-does-not-work-is-repaired-and-proved-by-a-check-the-repository-declares.md) (which only the release runner read)
- **Spec**: D-141 ([SPEC.md](../SPEC.md)). Applies [ADR 0076](0076-orchestrarr-orchestrates-autonomous-agents-with-as-few-rules-as-possible.md): an agent that iterates like a developer is given what a developer would run.

## Context

CASE-18 (a backup that does not work) failed on 2026-12-08, and the traces of ADR 0085 showed why. The agent repaired the backup script and, on its own idea, added a `VOLUME` to the Dockerfile. The release deployed it and the repository's own check, declared in the description (`promote.verify`: run the backup, then look for the archive with `find / -xdev`), failed: the archive was on a volume, which `-xdev` does not cross. The problem went back to staging as a fix forward, but the instruction said only that the step "of the check that the repository declares for its deployment" had failed. The agent reproduced the health route, found nothing wrong and answered that it could not reproduce the failure. It had never been told what the check was.

## Decision

When a release fails at the check that the description declares for the deployment, the instruction of the fix forward names that check: the command as the maintainer wrote it, and how to run it here (`ORCH_CONTAINER`, the name of the container, and `ORCH_PORT`, its published port, as the release gives them), "the change is good when it passes". The output of the check is still never given: it is the repository's text; the agent runs the command and reads it itself.

## Consequences

- **`promote.verify` is now read by the agent.** It must not hold a secret: it refers to one by the name of a variable, never by its value. The command is in the agent's prompt and in the trace of the mission. ADR 0073 §5 already accepts that the check is a gate and not an independent proof, since what it runs may be code the agent changed; showing it adds no power to write, only the means to run it.
- A repair that passes in staging but breaks what the maintainer declared is mended by the same loop, in staging, with the means to see it.
- The command is the maintainer's own text (one line of at most 500 characters, kept by the description); nothing the agent wrote is quoted.
- CASE-18 allows one fix forward (`endsWithoutDone`): a first try that the release refuses and a second that holds is what a developer does.
