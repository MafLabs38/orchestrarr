# 0112: The operator may accept the runners that are not the forge's

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-23
- **Spec**: D-168 ([SPEC.md](../SPEC.md)). Amends [ADR 0063](0063-the-frame-of-the-merge-is-read-from-the-forge-and-a-repository-that-fails-it-is-not-admitted.md) and point 11 of [ADR 0098](0098-a-release-is-a-pull-request-into-the-release-branch-merged-by-the-gateway-and-verified-in-production.md).

## Context

The frame of the merge refuses a repository whose pipeline runs, after a merge, on a runner that is not one of the forge's: such a runner has the powers of its host, and what an agent changed would run there. That is right when nothing is known of the machine.

The maintainer moved the pipelines of his private repositories to runners of his own, so that they stop spending the minutes of the forge. From that day every private repository was out of reach of Orchestrarr: the first whole-application lot on one of them (eight pull requests of a bot and six alerts, 2026-12-23) was refused at its entry, for that reason alone. He was told what it means (code written by an agent runs on his machine once it is merged) and decided: **the runners of his own are accepted**.

The same refusal carried a second reason that was false: "a step that applies to a cluster". The pipeline applies nothing; a comment in it names the GitOps controller that follows the image.

## Decision

1. **A setting of the forge, `GitHub:OwnRunnersAccepted`, false by default.** It says that the runners that are not the forge's are machines the operator accepts to run what an agent changed. It is a statement about machines, so it is said once for the forge, not per repository.
2. **When it is set, a run on such a runner after a merge is noted and refuses nothing** (the notice says which workflow, and that the operator accepts it). Everything else the workflow does on a merge is judged as on a runner of the forge: an environment, a step that applies to a cluster or an infrastructure, a write permission that deploys still make the merge one that may deploy.
3. **When it is not set, nothing changes**: the repository is not admitted, with the reason.
4. **A command that publishes or applies is looked for in the code of a workflow, not in its comments** (the whole lines of comment are left out, as they already are for the secrets). What a block of a step holds is still read whole.

## Consequences

- The safety of the choice is the isolation of those machines, which Orchestrarr does not check: the setting is the operator's word. Its description says so, and it is off in a new installation.
- What an agent pushes already ran on such a runner before the merge, on its own branch (the pipeline of the pull request): that reach was accepted and noted since ADR 0063. This decision accepts the same machine for the run after the merge.
- A private repository whose pipeline runs on the operator's runners is treated like any other: staging, the pull request, the merge by the gateway, the release.
