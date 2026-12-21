# 0095: The agent pushes with the operator's key, and a repair proved in staging gets its pull request

- **Status**: accepted (the maintainer, in the chat of 2026-12-14)
- **Date**: 2026-12-14
- **Spec**: D-150 ([SPEC.md](../SPEC.md)). Changes [ADR 0043](0043-the-act-gateway-merges-and-the-runner-deploys.md) (one act with no mandate), [ADR 0057](0057-the-control-plane-justifies-the-powers-on-a-pipeline.md) (the credential of the agent) and [ADR 0094](0094-a-change-only-proved-is-announced-as-the-maintainers-to-merge.md) (what is announced as ready to merge).

## Context

The product was run on the maintainer's real applications for the first time. An application whose default branch no longer built could not be repaired, and nothing said it would ever be:

- the agent is not started without a credential to push its branch, and the only credential was a GitHub App that, besides being installed, needs a rule on every repository (`develop` and `main` updated by the administrators only);
- even with a branch pushed, the pull request is opened by the Git world only, and a repository where a merge may deploy is not admitted there ([ADR 0063](0063-the-frame-of-the-merge-is-read-from-the-forge-and-a-repository-that-fails-it-is-not-admitted.md)). Opening a pull request deploys nothing.

## Decision

1. **The operator may give a write key for the agents** (`Missions:SandboxAgentTokenFile`). It is handed to the agent as it is, for the repositories of `Missions:SandboxMergeRepositories`, with nothing to add to a repository. The GitHub App stays the choice where it is configured.
2. **A repair proved where the work stops is opened as a pull request by the control plane**, from the audited commit of the agent's branch, once the controller accepted it and unless the global stop is engaged. It merges nothing.
3. **That pull request is what is announced as the maintainer's to merge**, with its link.

Opening it is the one act on a repository made with no mandate: the mission is over and accepted when it happens. It is written in the audit trail before it is tried, and not tried when it cannot be written. When the forge refuses it, or the branch moved, it is said in the mission's progress and not tried again; the branch stays on the forge.

The security stays on the side of the control plane: what an agent is asked to do comes from it alone, planned from what it read and approved by the maintainer, and the agent works inside an isolated staging machine that nothing outside can reach. The agent is not otherwise held back: it must be able to work as a developer does.

## The risk that is accepted

A hijacked agent that holds this key can do damage, and the maintainer accepts it: it comes with letting an agent change code. To be exact about what it covers:

- an order does not have to be forged to hijack an agent: it reads the code of the repository, its dependencies and pages of the internet, and any of those can try to instruct it;
- the key lives as long as its owner made it (a year, typically) and reaches every repository it was given; where a repository asks for no approval, it can merge there;
- Orchestrarr cannot take it back. The owner revokes it on the forge.

A key without the permission on workflow files cannot change a pipeline; the forge refuses the push.

## Not covered

What the control plane holds of an opened pull request is kept in its database (ADR 0044, amended on 2026-12-21; with no database, a restart forgets it and the row is offered again). A pull request closed without being merged stays announced until a new validation.
