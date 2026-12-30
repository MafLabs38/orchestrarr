# 0118: Only a branch that deploys needs the update rule for the agent's credential

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Superseded** (2026-12-30) by [ADR 0127](0127-the-agents-credential-asks-nothing-of-the-repositorys-rules.md): no rule is a condition any more.
- **Date**: 2026-12-24
- **Spec**: D-174 ([SPEC.md](../SPEC.md)). Revises the check of [ADR 0057](0057-the-control-plane-justifies-the-powers-on-a-pipeline.md) (the credential of a free agent is handed out only where the forge keeps it from merging).

## Context

The push credential of a free agent is an installation token of a GitHub App: one repository, an hour at most, `contents: write` (ADR 0057). A token that writes contents can merge a pull request through the forge's API, and can first push its own commit to the branch of a pull request that is open. So, before the credential is handed out, the control plane reads the rules of the branches a merge integrates into (the default branch, `main`, the release branch) and required two on each: `update` (only the actors that may bypass it update the branch) and `deletion`.

On a real fleet the `update` rule has a cost: the forge then blocks the merge button of every pull request into that branch, for an admin too, who must tick a bypass at each merge by hand. The maintainer first asked to remove the rule everywhere (2026-12-24: he is himself the admin and should not have to bypass a rule to merge). The review of that change showed what it gave up: an agent steered by what it reads could put its own commit into an open pull request and merge it, into production where a merge deploys. He then chose the rule **only where a merge deploys**.

## Decision

1. **A branch that deploys, or may, keeps the rules `update` and `deletion`:** `main`, the release branch that the description declares, and the default branch unless point 2 applies. The token can neither push there nor merge into it.
2. **An integration branch whose merge is declared not to deploy (`promote.mergeDeploys: false`, ADR 0063) may take pull requests only: `pull_request` and `deletion`,** when it is neither `main` nor the release branch. The token cannot push to it; it could still merge a pull request there, its own commit included. The maintainer accepted that: nothing is deployed from that branch, what reaches it is still read before a release (the controller, the pipeline of the release), and its admin merges with the ordinary button.
3. A deployment that wants point 2 closed keeps `update` on the integration branch too: the check accepts it.

## Consequences

- On the maintainer's repositories the admin ticks a bypass only when merging by hand into a branch that deploys, which the gateway normally does (it merges through the API, with a credential that bypasses the rule).
- The sentence "unable to merge" of ADR 0057 and of the documents now reads: unable to merge into a branch that deploys; able to merge into an integration branch that only takes pull requests and does not deploy.
- The other checks of the credential are unchanged: the permissions granted are read back, the token is for one repository and an hour, and it is revoked when the mission ends.
