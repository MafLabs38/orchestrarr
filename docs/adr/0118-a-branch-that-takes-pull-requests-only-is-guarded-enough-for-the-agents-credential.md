# 0118: A branch that takes pull requests only is guarded enough for the agent's credential

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-24
- **Spec**: D-174 ([SPEC.md](../SPEC.md)). Revises the check of [ADR 0057](0057-the-control-plane-justifies-the-powers-on-a-pipeline.md) (the credential of a free agent is handed out only where the forge keeps it from merging).

## Context

The push credential of a free agent is an installation token of a GitHub App: one repository, an hour at most, `contents: write` (ADR 0057). Before it is handed out, the control plane reads the rules of the branches a merge integrates into (the default branch, `main`, the release branch) and required two of them: `update` (only the actors that may bypass it update the branch) and `deletion`.

On a real fleet the `update` rule has a cost that the maintainer refused on 2026-12-24: the forge then blocks the merge button of every pull request, for an admin too, who must bypass the rule at each merge by hand (*"je suis moi-même l'admin … il faut virer cette règle"*). He keeps the other half: the agent has an identity of its own, whose rights are the App's.

## Decision

1. **The credential is handed out when each of those branches has the rule `deletion` and a rule that keeps the token from pushing to it: `pull_request` or `update`.** A branch that takes pull requests only is refused to a push of the token, and the token opens no pull request (the App has no permission on them).
2. **What is given up, and accepted by the maintainer:** with `pull_request` alone, a token that writes contents can still merge, through the forge's API, a pull request that somebody else opened on that repository while its mission runs. A deployment that wants this closed keeps the `update` rule: the check accepts both.

## Consequences

- A repository protected the ordinary way (pull requests required, no deletion) needs no rule added for the agent, and its admin merges with the ordinary button.
- The sentence of ADR 0057 "none can merge into the default branch or `main`" now reads: none can push to them or delete them; merging an open pull request is kept out only where the `update` rule is in force.
- The other checks of the credential are unchanged: the permissions granted are read back, the token is for one repository and an hour, and it is revoked when the mission ends.
