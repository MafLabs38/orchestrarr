# 0110: A fault of the infrastructure is not a result of the work

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-22
- **Spec**: D-166 ([SPEC.md](../SPEC.md)), FR-MIS-13 ([FUNCTIONAL.md](../FUNCTIONAL.md)). Builds on [ADR 0036](0036-loops-are-bounded-and-a-failure-is-told.md) (the bounds of the loop) and [ADR 0082](0082-a-mandate-lasts-as-long-as-its-approved-budget.md) (the time of an attempt). Amends [ADR 0043](0043-the-act-gateway-merges-and-the-runner-deploys.md) (what the trail says of an act that waits).

## Context

On the real applications of the beta (39 problems in nine days), 15 went to the maintainer and 11 reached production. Reading the controller's decisions, about eight send-backs judged something that was no work at all: the forge made no credential to push the agent's branch (six times), a name did not resolve, the repository could not be fetched. The runner handed that over as a dossier like any other ("Nothing was done: ..."), the controller read it, could only send it back, and each send-back used one of the three attempts of the mission. Four problems ended as "sent back three times" or "the mandate expired" with no work ever judged.

A developer whose `git clone` fails does not ask for a review of his change. He tries again a little later.

The same reading showed that the trail of the act gateway had lost its meaning: a runner asks for the merge every few seconds while the pipeline of the pull request runs, and each "not yet" was written as `act.refused`: 712 lines of 719.

## Decision

1. **The runner says that the infrastructure failed, with a marker.** A hand-over where the work could not be done for a cause outside the change carries `infrastructure:<word>` in its evidence, the word being one of a fixed list: `push-credential` (the control plane authorised the credential and the forge made none now; a repository that the settings of the installation do not cover is not that, and stays a refusal), `fetch` (the repository could not be fetched on the staging machine: nothing was read at all), `agent-image` (the image of the agent could not be made), `machine` (the staging machine did not take what the runner placed on it). The test for the list is one question: *would a developer simply try again without touching the code?* A build or a test that fails, a red pipeline, a conflict, a pull request that moved, a credential that the control plane **refused** are not in it.
2. **The code takes the mission up again, not the controller.** The driver reads the marker before it reads the facts or asks the model: the mission goes back to its worker (`RetriedAfterInfrastructure`), its send-backs are not touched, and its mandate gets the time of one attempt again, counted from the moment the next pass may begin.
3. **Later, and a bounded number of times.** The mission is not offered to a runner before a delay that grows (1, 2, 5, 10, 15 minutes), at most five times for one mission. Past that, the problem goes to the maintainer with the reason in plain words, `infrastructure: <word>`, never as a work that was sent back.
4. **The marker is a claim of the runner**, like every marker, and it counts only where an honest runner says it: in the staging world, on a dossier that carries no work (no commit, no refusal marker). Anywhere else the controller judges the dossier as before. What a runner can do with a wrong one is to delay its own work, five times at most: it widens no power, skips no check and makes no act. What the runner said failed is kept in the trail with each try, since the next dossier replaces it. A mandate that would end before the mission may be taken up again (the approval is near its end) goes to the maintainer at once, with the same reason.
5. **An act that only waits for its pipeline is not a refusal.** When the only thing in the way of a gated act is a pipeline whose result is not known yet, the trail says `act.waiting` **once** for that act on that commit, however many times the runner asks. Every other refusal is written as `act.refused`, each time, as before; a pipeline that ended red is one of them.

## Consequences

- The controller no longer judges dossiers that hold no work, and a mission keeps its attempts for work.
- A fault that lasts (a forge that is down for an hour) holds the line of its repository for at most about half an hour before a person is told. That is the intent: nothing useful can be done on that repository meanwhile.
- One test changed its expected outcome: a checkout that fetched nothing used to carry no marker "for the controller to judge"; it now carries `infrastructure:fetch`.
- A runner that is configured for another repository, or has no agent, still hands over a refusal that the controller reads: a fault of the configuration is not mended by waiting, and is left as it was.
- Production that Portarr cannot read after a release already had its own wait in the driver (ADR 0104); it is not changed here.
- The number of tries and the delays are not settings: nothing so far says that an installation needs others.
