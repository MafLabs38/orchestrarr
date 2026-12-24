# 0122: A release branch that a deployer applies is followed by its commit status

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-24
- **Spec**: D-178 ([SPEC.md](../SPEC.md)). Completes [ADR 0098](0098-a-release-is-a-pull-request-into-the-release-branch-merged-by-the-gateway-and-verified-in-production.md), [ADR 0117](0117-an-image-that-somebody-else-makes-is-solved-where-its-version-is-written.md) and [ADR 0119](0119-where-the-merge-is-the-release-the-release-world-merges-and-reads-production.md).

## Context

A release is followed in two ways today. Where a repository builds an application, the release world merges the integration branch into the release branch and waits for a published release to run healthy in production (ADR 0098). Where a GitOps controller deploys from the branch, the merge of the pull request is the release, and the versions that the change wrote are read in production (ADR 0119).

A third kind of repository fits neither: a repository of infrastructure as code (Terraform, Ansible) that describes applications somebody else makes, on a machine that no controller follows. It has an integration branch and a release branch like an application, it publishes no release, and something outside the forge applies the release branch (a timer on a machine of the operator that pulls the branch and runs the tool). An image row of such a repository stopped at staging (ADR 0117): nothing said when, or whether, production had the change.

The maintainer asked (2026-12-24) that such a stack reach production hands off, like the others (a version with a security flaw must not wait for a person), and granted, in the chat of that day, the power that goes with it: the product merges such a repository and its release branch, and the operator's deployer applies it.

## Decision

1. **The description says how the deployer speaks.** `promote.deployStatus: "<context>"`, with `promote.release`, says that nothing is published and that whatever applies the release branch reports each commit it applied with a commit status of that context (`pending` when it starts, `success` or `failure` when it ends). The context is one plain name; it is refused without a release branch.
2. **The release is followed by that status and by Portarr.** The release world opens and merges the pull request of the release as in ADR 0098. Then the control plane reads, on the commit of that merge, the newest status of the declared context: none or `pending` waits, `failure` or `error` is a failed release, `success` means the commit is applied. Once applied, every application of the problem must be healthy as Portarr says (status, and its check when it has one). No published release is waited for. A red pipeline on the merge is still a failed release; a pipeline that is not over does not hold the release back, since the deployer, not the pipeline, is what applies the commit.
3. **A problem about no application that runs** (the pipeline of the repository, a tool of its own: it is filed under the name of the repository) has nothing to read in Portarr when Portarr shows no application of that name: the status of the deployer is what there is to see, and the release says so in words. An application that really runs under the name of its repository is read like any other.
4. **An image that somebody else makes goes to production there.** In a repository with a release branch and a deploy status, such a row goes as far as the grant of its application, when that application is known. The person may stop it before production, as for any release by a branch.
5. **The source is read again afterwards**, as for any release: the finding that started the problem must be gone.

## Consequences

- The status is a claim of whoever can write a status on the repository; it is not the only evidence where an application runs: Portarr's reading of each application and the second reading of the source stand beside it. The GitHub App of the agents writes no status (Contents and Workflows only); an operator's own write key handed to the agent (ADR 0095) may, depending on its scopes.
- What is verified is "this commit was applied and the applications are healthy", not "the application runs this version": where the version is held by a variable of the tool, the lines of the change do not name it. The second reading of the source is what says that the old version is gone.
- A deployer that applies only the head of the release branch leaves an earlier merge without a status when two releases follow each other closely: the earlier one waits until its time is up and is escalated. One release at a time per repository is the rule of the flow already (ADR 0049).
- The deployer itself is not part of the product: a deployment of Orchestrarr holds no credential on the machine. It only reads the forge and Portarr.
