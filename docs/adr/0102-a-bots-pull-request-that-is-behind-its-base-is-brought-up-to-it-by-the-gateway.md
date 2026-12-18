# 0102: A bot's pull request that is behind its base is brought up to it by the gateway

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-18
- **Spec**: D-157 ([SPEC.md](../SPEC.md)). Amends point 3 of [ADR 0055](0055-the-flow-is-a-fab-lots-routes-machines-and-rules-that-keep-it-moving.md) (a pull request behind its base waits for its bot). Applies [ADR 0076](0076-orchestrarr-orchestrates-autonomous-agents-with-as-few-rules-as-possible.md) and the parity test of `CLAUDE.md`.

## Context

On a real fleet, a dependency pull request was validated while it was one commit behind its base. As ADR 0055 says, the control plane asked the bot to rebase it (`@dependabot rebase`, twice) and waited thirty minutes. The bot never answered, and the operation was put aside before it started: the maintainer's validation produced nothing, because of a party the product does not control.

A developer would not have waited: they would have pressed "update branch" and gone on. The maintainer stated the principle on 2026-12-18: whatever the coding agent can do on a problem, the product must be able to do; if it cannot, the gap is in the architecture.

## Decision

1. **A bot's pull request that is behind its base is brought up to it by the gateway when its turn comes.** When it is about to start (its lot is free and nothing that could start waits before it, as the line decides it: a problem held by a person or waiting for its bot is not ahead of anyone; one definition, at validation and in the line), the control plane asks the forge to merge the base into the branch (`IForgeActs.UpdateBranchAsync`, GitHub's "update branch"), **only from the head that was ticked or followed** (the forge refuses when the branch has moved), and takes the new head only when it is **the merge commit on top of that head** (two parents, that head first; anything else is someone else's push). The work then starts on the new head, which the staging proof, the pipeline and the controller judge as any head; the trail records it (`problem.branch-updated`, written before the act and again with its result, done or why not). Not before its turn: an operation ahead of it in the lot would put it behind again.
2. **What the forge refuses still goes to the bot.** A conflict (the forge refuses to update a branch that conflicts), a branch that moved, or a change of workflow files that the key may not write: the bot is asked, as ADR 0055 says, and the trail says why the update was not made.
3. **After the gateway pushed to a bot's branch, the bot is not asked any more.** A bot leaves a branch that someone else pushed to (Dependabot does). A pull request whose head the forge records as pushed by another account than its bot waits for its turn without a request to its bot; when its turn comes the update is tried, and if the forge refuses it too (a conflict) it is put aside at once with the reason instead of waiting thirty minutes for nothing.
4. **Bounded by the turns of the problem.** The update is made only when the problem starts, and a problem comes back to its turn only when the runner refuses its pull request (`RequeueAfterRefusalAsync`, bounded by `Missions:BotRebaseRequests`) or when it is validated again. No setting of its own.
5. **What it writes.** A merge commit on the bot's branch, made by the account of the gateway's key, and nothing else: no other branch, no merge of the pull request. On the development test bed, the gateway writes only on the repositories of `Missions:SandboxMergeRepositories`, as for its other acts.

## Consequences

- A validated dependency update no longer depends on a bot answering a comment; the thirty-minute wait is left to conflicts.
- The head that is proved is the gateway's merge commit: the guard that follows a new head only when the bot pushed it (ADR 0055) is untouched, because this head is not followed, it is the one the control plane made and recorded.
- **An act with no mandate.** Like the request to the bot (ADR 0055) and the pull request of a proved repair (ADR 0095), the update is made by the control plane before any mission exists, on the operator's validation, never while the global stop is engaged. The threat model lists it.
- **Open exposure (to be decided by the maintainer).** A pipeline triggered by Dependabot runs with no secrets of the repository and a read-only token; the run triggered by the gateway's push runs as the gateway's account, with them. A dependency version that carries a malicious install script would therefore reach the repository's secrets in the pull request's pipeline before the staging proof and the controller judged it, where before it reached them only once merged. It is the exposure already accepted for the free agent's branches, which also raise dependencies (ADR 0063, ADR 0092); it is written down here and in the threat model for the maintainer to accept or narrow.
- Not decided here: resolving a conflict without the bot (a free agent could do it in staging, as for a branch made behind its base, ADR 0080).
