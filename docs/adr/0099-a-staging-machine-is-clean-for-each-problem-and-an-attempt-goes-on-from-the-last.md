# 0099: A staging machine is clean for each problem, and an attempt goes on from the last one

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-17
- **Spec**: D-154 ([SPEC.md](../SPEC.md)). Amends [ADR 0047](0047-a-machine-has-a-state-and-leaves-a-reset-isolated-and-qualified.md) (when the machine is restored) and [ADR 0048](0048-a-problem-with-no-pull-request-is-solved-by-a-free-agent-in-staging.md) (what the free agent finds on the machine).

## Context

On a real repository with a red end-to-end step, a small repair took more than three hours. The traces show where the time went:

- the free agent found the right change in its first try, but it needs about an hour to reproduce an end-to-end suite on a machine that has nothing of the application's tools, and its time limit was the same hour; two tries were cut with no change;
- the machine was put back to its reference after **every** mission, a send-back included, and the runner then removed the clone: the agent's tree, its notes, what it had built and downloaded were thrown away, so each try started from zero (about seven minutes of preparation, then the whole hour again);
- the image of the agent had no `docker compose` and no `buildx`, and each try downloaded them again.

The maintainer's decision (chat, 2026-12-17): the work must not be lost at a cut, the machine must not be cleaned too early, and an end-to-end suite is optional for the agent.

## Decision

1. **A staging machine is clean for each problem, not for each attempt.** The runner gives a staging machine back after a mission without restoring it (the isolation and reachability checks still run). Which problem holds the machine is **the runner's own memory (`StagingMemory`), never a file on the machine**: the agent is root there and could write any name, or none, to reach the next problem. A machine is *unknown* until this runner has restored it itself (a runner that restarted knows nothing, and restores), *clean* once it did, and *held* by the problem of the last mission that took it. A mission of **another** problem, or of a machine that is unknown, restores the machine first, with the same checks as any qualification, and takes it only if they pass; a restore or a check that fails leaves the machine unknown. Nothing of one problem reaches another: the guarantee of ADR 0047 is kept, moved from the end of a mission to the start of the next one that is not the same problem. The idle maintenance of the runner (a machine left `Finished` or `Qualifying` by a runner that was down) still restores. *Amended by [ADR 0107](0107-four-faults-of-a-real-release-are-the-loops-to-absorb.md): the qualification that is not a restore reports a passing `kept` check, which the control plane accepts in place of `restored` only in the runner's own qualification right after the mission gave the machine back; before, the machine went down until its automatic requalification. A mission that did not hand over a dossier the control plane took (stopped, refused, failed) leaves its machine restored at once.*
2. **A try that the controller sent back goes on from the previous one.** The first try of a problem keeps, in the runner's memory too (the agent could rewrite a file on the machine, and what it holds goes to the controller as the runner's own facts), what the runner found before the agent worked (the head, the branch, the run on the default branch as it is). A send-back does not clone again and does not run the base again: it fetches the default branch, clears what the previous try produced for the controller (findings, pipeline justification) and starts the agent on the tree as it was left, with its uncommitted changes. If nothing was kept (another problem took the machine, the clone is gone, the runner restarted), it starts like a first try. The tree itself is the agent's own work on the machine, judged like any change on the forge and by the steps that the runner runs on a clean checkout of the pushed commit.
3. **The agent is told to keep notes, push early and go on.** Every try is told to write what it ran, what it found and what is left in `/out/notes.md` (kept with the tree), to push a first plausible change early, and its time limit. A resumed try is told to read the notes and `git status` first and not to start again.
4. **An end-to-end suite is optional.** The agent is told that a suite that needs a browser or a composed stack is run by the pipeline of the forge on the pull request, which the Git world requires green on the exact head: it runs such a suite only when the problem is a failure of that suite, and then only the failing test. The controller is told never to send a worker back only because it did not run such a suite, and, when a worker ran out of time with no change, to send it back to go on from its tree and notes.
5. **The image of the free agent carries the `compose` and `buildx` plugins**, pinned by version and checksum like the docker client.

## Consequences

- A send-back costs the work that remains, not the whole work again; the seven minutes of preparation and the base run are paid once for a problem.
- A machine that finished a problem stays dirty until the next problem takes it. It is isolated by the hypervisor firewall as before, holds no credential (the push credential leaves with the agent), and is restored before any other problem works on it.
- The default branch of the repository, the credentials and the controller's judgement are unchanged. Not decided here: the browsers and images that an application's end-to-end suite downloads stay downloaded on a machine that is restored; baking them into the reference of the machine is an operation on the machine, outside the repository.
