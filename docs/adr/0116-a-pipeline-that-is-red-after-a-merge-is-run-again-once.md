# 0116: A pipeline that is red after a merge is run again once

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-23
- **Spec**: D-172 ([SPEC.md](../SPEC.md)). Extends [ADR 0103](0103-a-red-pipeline-after-a-grant-is-run-again-once-then-its-failure-goes-to-the-agent.md) (a red pipeline of a change is run again once before the grant) to the pipelines that follow a merge; amends what [ADR 0098](0098-a-release-is-a-pull-request-into-the-release-branch-merged-by-the-gateway-and-verified-in-production.md) and [ADR 0055](0055-the-flow-is-a-fab-lots-routes-machines-and-rules-that-keep-it-moving.md) do with such a pipeline.

## Context

A change that passed in staging, then in the pipeline of its pull request, then in the pipeline of the integration branch, was merged into the release branch (2026-12-23). There the pipeline failed on a test that fails only sometimes and has nothing to do with the change. No release was published. The problem went back to staging "at the step of its verification (the application did not answer its health route)", the agent rebuilt the image, found an application that answers, had nothing to mend, and the problem went to a person.

A developer would have run the pipeline again. The gateway already does it once for the pipeline of a change before a grant (ADR 0103); nothing did it for a pipeline that runs after a merge. And what the agent was told was wrong: nothing had been deployed.

## Decision

1. **A pipeline that is red on a commit that is already merged has its failed jobs run again once for that commit before it is called a failure**: the pipeline of the integration branch after the merge (the Git world) and the pipeline of the release branch after the release (a release by the branch). It is the same act of the gateway as in ADR 0103, with the same conditions (never while the global stop is engaged, only for a problem in progress), written to the audit trail before and after. It starts when the runner that waits asks the control plane where the pipeline stands and the control plane reads it red: the runner asks for nothing, and cannot ask for a re-run.
2. **While the failed jobs start again, the pipeline is one that is not over**: the runner that asks goes on waiting, within the time it already has. The forge takes a moment to show the jobs as running: for two minutes after the re-run started, a reading that still says "failed" is not believed. Two minutes is a bound chosen from what was seen, not read from the forge: a forge slower than that makes the re-run count for nothing, and the failure is told as before.
3. **Red again, or a re-run that the forge refuses, is the failure it was**, handled as before: fixed forward in staging.
4. **A release that its pipeline did not make is told as that.** The runner's dossier says which step failed (`release-pipeline`), before the verification; the agent that takes the problem in staging is told that the pipeline of the release branch failed or published nothing, that nothing new was deployed, and to make that pipeline pass (a test that fails only sometimes is made reliable), not to look for an application that does not answer.

## Consequences

- A pipeline that fails by chance after a merge costs one more run, not a return to staging and a person.
- One re-run for a commit, kept in memory: a restart of the control plane may ask once more, which costs one pipeline (as in ADR 0103).
- A pipeline that is truly red is known a few minutes later (the time of its failed jobs, once more).
- A release is "failed" in the release world only after the gateway merged its pull request, so the step `release-pipeline` is never said of a pull request that was closed without a merge.
- The agent in staging works on the integration branch: a failure that only the release branch shows (a step that runs there only) may not be reproduced there. It says so, and the problem goes to a person, as before.
