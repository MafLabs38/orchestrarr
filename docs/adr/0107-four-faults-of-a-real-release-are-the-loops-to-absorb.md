# 0107: Four faults of a real release are the loop's to absorb

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-20
- **Spec**: D-163 ([SPEC.md](../SPEC.md)). Amends [ADR 0104](0104-a-release-is-not-judged-while-portarr-cannot-be-read.md) (point 3), [ADR 0102](0102-a-bots-pull-request-that-is-behind-its-base-is-brought-up-to-it-by-the-gateway.md) and [ADR 0055](0055-the-flow-is-a-fab-lots-routes-machines-and-rules-that-keep-it-moving.md) (point 3), and [ADR 0047](0047-a-machine-has-a-state-and-leaves-a-reset-isolated-and-qualified.md) with [ADR 0099](0099-a-staging-machine-is-clean-for-each-problem-and-an-attempt-goes-on-from-the-last.md) (the qualification after a mission).

## Context

A dependency update on a real application went from its decision to production in 56 minutes (2026-12-19). It needed a person four times, each for something a developer would have done without thinking:

1. **The release was read as down while it restarted.** The application released was the one that reports the health of the fleet: right after its deployment it showed itself *Down*, and the controller sent a healthy release back. ADR 0104 waited only for a reading that failed, not for one that said "not healthy".
2. **The lead's plan was refused because the model corrected itself.** It wrote an object with an unclosed string, said so, and wrote the plan again in the same answer; the whole answer was not one JSON object, so it was "no plan".
3. **The bot would not rebase its pull request.** The gateway had brought the branch up to its base before (ADR 0102); Dependabot does not rebase a branch that another account pushed to, so its pull request was put aside. A person wrote `@dependabot recreate`, and the bot made it again.
4. **The staging machine went down after every mission.** The runner keeps a staging machine as its mission ended it, for the next attempt of the same problem (ADR 0099), and qualifies it without a restore; the control plane requires the `restored` check of every staging machine (ADR 0047), so each such qualification put the machine *Down* until the automatic requalification five minutes later (five times that day, in the machine's transitions).

## Decision

1. **A release that production shows not healthy right after its deployment is read again** for the same time allowed as a reading that failed (`Missions:ProductionReadWaitMinutes`, 15), then judged: an application may still be starting. A release that stays down is judged as before; a healthy reading is judged at once.
2. **A lead whose answer is not the plan structure is asked once more**, as a developer asks again, with a reminder to answer with that one object only (the same single retry as for a plan with no step, ADR 0055). The answer itself is never rescued by guessing which object in it is the plan: a quoted object of what the lead read must never become the plan.
3. **A bot whose branch the gateway pushed to is asked to make its pull request again** (`Missions:BotRecreateCommands`, `dependabot[bot]` → `@dependabot recreate`), when its turn came and the forge refused to update the branch too. Only when the forge recorded **the gateway's own account** (read from the forge) as the one that pushed the head, and every commit of the pull request is the bot's or the gateway's: a recreate replaces the branch, and a fix that a person pushed to it would be lost, so that pull request is put aside as before. It is parked and waited for under the bounds of the rebase requests (`BotRebaseRequests`, `BotRebaseRequestsInAll`, `BotRebaseWaitMinutes`), and the work follows its new head as for a rebase. A bot that has no such command is put aside at once, as before. The command is a comment, like the rebase request: it merges nothing and writes no branch.
4. **A staging machine kept for the next attempt is qualified, and said to be kept.** The runner reports a passing `kept` check in place of `restored`. The runner keeps the machine only when its mission handed a dossier over that the control plane took; a mission that was stopped, refused or failed has its machine restored at once, so that nothing it left runs on. The control plane accepts `kept` **only in the runner's own qualification right after the mission gave the machine back with no reason**; a mission that the control plane ended, a lease that expired, a start, a fault or a person's request still requires `restored`. The runner restores the machine before another problem takes it, and after its own restart, as ADR 0099 says.

## Consequences

- The same release now needs no person: no false *Down*, no refused plan, no hand-written bot command, no machine down between two missions.
- A release that really fails is judged up to a quarter of an hour later than before. That is the time allowed already accepted for a reading that fails (ADR 0104).
- `Missions:BotRecreateCommands` is a launch contract setting, like `BotRebaseCommands` (ADR 0015): it is what the gateway writes on a bot's pull request.
- A recreate replaces the branch: what the gateway had pushed to it (only the update from its base) is gone, and the work follows the bot's new head. The bot may bring a newer version than the one ticked; the staging proof, the pipeline and the controller judge that head, as for any head the bot made (ADR 0055).
- The gateway reads its own account on the forge (`GET /user`, kept once it is read); a token that cannot read it (an app's) asks no recreate, and the pull request is put aside as before. A branch that carries a commit of anyone but the bot and the gateway is not recreated either.

A fifth point of the same day, a failed row without "Validate again", was not reproduced: the screen offers it for every operation put aside or escalated whose row still exists, and the rows of that day were gone. Nothing is changed for it.
