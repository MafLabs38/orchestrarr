# 0127: The agent's credential asks nothing of the repository's rules

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-30
- **Spec**: D-183 ([SPEC.md](../SPEC.md)). Supersedes [ADR 0118](0118-only-a-branch-that-deploys-needs-the-update-rule-for-the-agents-credential.md) and the check of [ADR 0057](0057-the-control-plane-justifies-the-powers-on-a-pipeline.md) and [ADR 0098](0098-a-release-is-a-pull-request-into-the-release-branch-merged-by-the-gateway-and-verified-in-production.md) point 8.

## Context

The free agent's push credential is an installation token of a GitHub App that may write the contents of one repository, and so may merge a pull request through the forge's API. It was handed out only where the forge's rules kept it out: `update` and `deletion` on every branch that deploys (ADR 0118). The `update` rule also blocks the merge button of every pull request into that branch, for an admin too, who has to bypass it at each merge. The maintainer asked to remove it everywhere on 2026-12-24, kept it where a merge deploys after a review showed what was at stake, and on 2026-12-30, blocked again on a release, decided to remove the rule and the condition: the organisation is run by one account, and he accepts that the agent's token may merge into `main`.

## Decision

**The control plane reads no rule of a repository before handing out the credential.** What stays checked: the permissions granted are exactly the ones asked for (else the token is revoked), the token is for one repository and an hour at most, and it is revoked when the mission ends or the stop is engaged.

The rule is no longer declared on the maintainer's repositories. A deployment that wants the agent kept out declares rules on its forge: Orchestrarr does not ask for them.

## Consequences

- **The forge no longer keeps a steered agent out of a branch that deploys.** An agent that follows text it read (a changelog, a package, an issue) could merge its own commit where a writer may merge, and push directly to a branch that no rule protects: on a repository trunk-based with no rule, that is a deployment. What the control plane itself does is unchanged: it opens the pull request, applies the change policy and merges only after the conductor authorised the act.
- A key of the operator, where one is given instead of the App, was already in this situation (ADR 0095).
