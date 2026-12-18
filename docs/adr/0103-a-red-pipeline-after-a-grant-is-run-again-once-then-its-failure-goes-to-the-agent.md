# 0103: A red pipeline after a grant is run again once, then its failure goes to the agent

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-18
- **Spec**: D-158 ([SPEC.md](../SPEC.md)). Applies the parity test of `CLAUDE.md` and [ADR 0076](0076-orchestrarr-orchestrates-autonomous-agents-with-as-few-rules-as-possible.md); completes the wait for a pipeline that is not over (the grant that waits, `Missions:PipelineWaitMinutes`).

## Context

On a real fleet, a dependency pull request passed its staging proof and the controller granted it, but the pipeline of the pull request was red on its head: one job failed on a test that fails only sometimes (a socket of a helper container not ready in time), and the same pipeline was green on the base branch. The conductor refuses a grant on a red pipeline and sends the mission back, with no remark: the worker proved the same change again (eleven minutes each time), the controller granted it again, and the conductor refused it again, four times, until the attempts were used up and the problem went to the maintainer.

A developer would have done two things: press "re-run failed jobs" once, and if it is still red, read the log of the job and mend the cause. The product did neither.

## Decision

1. **A grant on a red pipeline first runs the failed jobs again, once for that commit.** When the controller grants and the facts read for it say the pipeline of the exact head is red, the control plane asks the forge to run again the jobs that failed in the pipelines of that commit (`IForgeActs.RerunFailedJobsAsync`, GitHub's "re-run failed jobs"; the jobs that passed are kept). It returns once the forge has set them going. The grant then **waits** as a grant waits for a pipeline that is not over: the proof made in this world stands, the controller is not asked again, and the same grant is applied when the pipeline is over (green: the mission crosses; still running after `Missions:PipelineWaitMinutes`: a person decides, as before). Once per commit: a new head is a new pipeline; a re-run that the forge refused (a token without the permission) is asked again at the next grant. A pipeline that ends red while a grant waits for it (the controller often grants while it still runs) is the same case: it is run again once, then goes to the worker.
2. **Still red: the mission goes back with what failed.** When the pipeline is red again (or the re-run was not made: the forge refused it, or it was made already for that commit), the conductor sends the mission back as before, and the worker is told, as remarks, the names of the jobs that failed and the lines of their logs that speak of the failure, with the instruction to make it pass for good (a test that fails only sometimes is made reliable; nothing is skipped, weakened or removed). On the staging world the free agent works the change with these remarks instead of proving it again as it was.
3. **What it writes.** The re-run writes nothing to a branch and merges nothing. **An act with no mandate**, like the update of a bot's branch (ADR 0102): never while the global stop is engaged, only for a problem in progress, an act of the gateway with the control plane's own token (`Missions:SandboxMergeToken`, which needs *Actions: read and write*), on the repositories of `Missions:SandboxMergeRepositories` only, written to the audit trail before and with its result (`problem.pipeline-rerun`). The log of a job is fetched from the address that the forge redirects to **without the token**, over https only, and only the lines that speak of a failure are kept (at most twelve, 700 characters; the read is bounded in time and to 8 MiB). What the pipeline printed is the change's own output: it is given to the agent fenced as data (`<<<PIPELINE … PIPELINE>>>`), after the instruction, never as the controller's words.

## Consequences

- A test that fails only sometimes costs one pipeline run instead of four staging proofs and an escalation; a real failure reaches the agent with its log, as it reaches a developer.
- The memory of what was run again is the control plane's own (a restart may run the failed jobs of a commit once more, which costs one pipeline).
- A token without *Actions: write* cannot run the jobs again: the forge refuses (said in the trail and on the mission), the mission goes back with the failure, as in point 2, and the re-run is asked again at the next grant.
- The remark is set before the conductor sends the mission back: a runner takes the next try as soon as it is sent back (seen on the first real case, where the remark came one second late).
- The jobs run again with the secrets that the first run had: no new exposure.
