# 0123: A lot is not held by what does not answer

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-25
- **Spec**: D-179 ([SPEC.md](../SPEC.md)). Amends [ADR 0109](0109-the-bot-pull-requests-of-one-repository-are-one-lot-done-as-one-change.md) (who closes the pull requests of a bot that a lot carried). Completes [ADR 0098](0098-a-release-is-a-pull-request-into-the-release-branch-merged-by-the-gateway-and-verified-in-production.md) (point 12, the pipeline that gives no result) and [ADR 0122](0122-a-release-branch-that-a-deployer-applies-is-followed-by-its-commit-status.md) (the status of a deployer).

## Context

The first whole lots of a repository of infrastructure as code (2026-12-24) reached production, and then ended escalated for three reasons that have nothing to do with the change. Each time something outside the product did not answer, and the loop waited for it or was left without what it needed:

1. **A pipeline that never started.** The repair of the lot touched only files that the repository's workflow did not start for. The Git world waited ninety minutes for the pipeline of the pull request, the controller sent the mission back to wait again, and the problem ended three hours later on its time limit, with no word of the real cause. The forge showed no check at all on the head the whole time.
2. **A deployer whose words were lost.** The deployer said `failure` with the name of the step that failed beside it. Only the word `failure` was read; the agent that took the problem up again did not know where to look, and repaired something else.
3. **A bot that did not close its pull requests.** The gateway asked the bot to rebase the pull requests that the merged lot carried (ADR 0109, amended on 2026-12-23), and the bot did not answer for hours. The release was verified in production, the source still listed those pull requests, and the problem went back to staging, where there was nothing to do.

## Decision

1. **A pipeline is given a short time to start.** While only the pipeline stands in the way of a merge, the gateway tells the runner whether the forge shows no check at all on the head (`NoPipeline`). When that lasts `MissionRunner:PipelineStartMinutes` (15) without a break, the Git world stops waiting and hands over with the marker `pipeline:never-started`; nothing was merged. The control plane does not ask the controller whether to wait again: the problem goes to a person at once, with the reason in words ("no pipeline started on the pull request"). A job that waits for a runner is a check, so a busy runner is not taken for a pipeline that does not exist. The marker is a claim of the runner: a wrong one costs a question to a person, never a merge.
2. **What a deployer writes beside its status is passed on.** The description of the commit status is read with its state, put on one line, without control characters, cut to 200 characters, and quoted in the detail of a release that failed ("The deployer wrote: …"). It is somebody else's text and is carried as data, like the rest of a dossier.
3. **The gateway closes the pull requests of a bot that a released lot carried and that are still open.** The bot is still asked to rebase them when the lot is merged, and closes them itself when it answers. After the release is verified, when the source still reports the problem, the runner of the release world asks the gateway once to close what is left. The gateway decides on what the forge says: the mission is in the release world, the pull request of the lot is merged, and the member is open, its bot's, at the head the lot took (the rule of the request to rebase: one that its bot moved is another change and stays). It closes each with a comment that names the pull request of the lot, says so in the progress and writes it in the audit trail. ADR 0109 kept the gateway from closing them because a bot may ignore a version whose pull request was closed by hand; here that version is released, so nothing is lost when the bot ignores it.

## Consequences

- A repository whose pipeline does not start for a change costs fifteen minutes and a clear question, not three hours and "time limit". The lasting answer is in the repository (a pipeline on every pull request).
- A check that the token cannot read looks like no check: such a repository is escalated after fifteen minutes with the same words. It could never be merged anyway (the result of its pipeline is not known).
- The agent that takes a failed release up again reads where the deployer stopped. A deployer that writes nothing changes nothing.
- The text of a status is written by whoever may write a status on the repository (the deployer's key, a person with write access): one more text of the forge that reaches the controller and the worker, bounded and quoted.
- A bot that does not answer no longer keeps a released problem open. The gateway closes a pull request by itself in one more case; it could already close the bot's pull request that a repair replaced (ADR 0044).
- Not decided here: a deployment that fails on the release branch outside a lot is not a row of the table yet; a Portarr that does not answer is still read like "no application of that name" for a problem filed under the name of its repository (ADR 0122).
