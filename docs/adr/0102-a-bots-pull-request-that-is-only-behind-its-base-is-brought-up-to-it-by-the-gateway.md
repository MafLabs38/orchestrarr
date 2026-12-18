# 0102: A bot's pull request that is only behind its base is brought up to it by the gateway

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-18
- **Spec**: D-157 ([SPEC.md](../SPEC.md)). Amends point 3 of [ADR 0055](0055-the-flow-is-a-fab-lots-routes-machines-and-rules-that-keep-it-moving.md) (a pull request behind its base waits for its bot). Applies [ADR 0076](0076-orchestrarr-orchestrates-autonomous-agents-with-as-few-rules-as-possible.md) and the parity test of `CLAUDE.md`.

## Context

On a real fleet, a dependency pull request was validated while it was one commit behind its base. As ADR 0055 says, the control plane asked the bot to rebase it (`@dependabot rebase`, twice) and waited thirty minutes. The bot never answered, and the operation was put aside before it started: the maintainer's validation produced nothing, because of a party the product does not control.

A developer would not have waited: they would have pressed "update branch" and gone on. The maintainer stated the principle on 2026-12-18: whatever the coding agent can do on a problem, the product must be able to do; if it cannot, the gap is in the architecture.

## Decision

1. **A bot's pull request that is only behind its base is brought up to it by the gateway, at once.** When its turn comes (at validation or in the line), the control plane asks the forge to merge the base into the branch (`IForgeActs.UpdateBranchAsync`, GitHub's "update branch"), **only from the head that was ticked or followed** (the forge refuses when the branch has moved), and takes the new head only when it is **a direct child of that head** (anything else is someone else's push). The work then starts on the new head, which the staging proof, the pipeline and the controller judge as any head; the trail records it (`problem.branch-updated`).
2. **A conflict is not resolved by the gateway.** A pull request that conflicts with its base still goes to its bot, as ADR 0055 says; a pull request whose update the forge refuses (a conflict found late, a branch that moved, a change of workflow files that the key may not write) goes to its bot too, and the trail says why.
3. **Bounded, like every loop.** Each merge before it in its lot puts it behind again; the gateway updates it at most `Missions:BotBranchUpdates` times (3) in the life of the problem, then its bot is asked. `0` turns the update off.
4. **What it writes.** A merge commit on the bot's branch, made by the account of the gateway's key, and nothing else: no other branch, no merge of the pull request. The bot may stop updating that pull request afterwards (Dependabot leaves a branch that someone else pushed to); that does not matter, since the work no longer waits for it. On the development test bed, the gateway writes only on the repositories of `Missions:SandboxMergeRepositories`, as for its other acts.

## Consequences

- A validated dependency update no longer depends on a bot answering a comment; the thirty-minute wait is left to conflicts.
- The head that is proved is the gateway's merge commit: the guard that follows a new head only when the bot pushed it (ADR 0055) is untouched, because this head is not followed, it is the one the control plane made and recorded.
- Not decided here: resolving a conflict without the bot (a free agent could do it in staging, as for a branch made behind its base, ADR 0080).
