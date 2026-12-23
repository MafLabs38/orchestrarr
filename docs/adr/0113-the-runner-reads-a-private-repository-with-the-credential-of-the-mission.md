# 0113: The runner reads a private repository with the credential of the mission

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-23
- **Spec**: D-169 ([SPEC.md](../SPEC.md)). Builds on [ADR 0048](0048-a-problem-with-no-pull-request-is-solved-by-a-free-agent-in-staging.md) (the free agent) and [ADR 0057](0057-the-control-plane-justifies-the-powers-on-a-pipeline.md) and [ADR 0095](0095-the-agent-pushes-with-the-operators-key-and-a-proved-repair-gets-its-pull-request.md) (the credential of the mission).

## Context

The runner clones the repository on the staging machine before the agent works, asks the forge where the agent's branch is when it has finished, and fetches that branch to run the steps on it. Those three readings were made with no credential: every repository worked on so far was public.

The first whole-application lot on a private repository (2026-12-23) stopped there: the clone failed, was taken as a fault of the infrastructure (ADR 0110) and tried again, to no end. The agent itself would have read the repository without trouble: it works with the credential that the control plane gives for the mission.

## Decision

1. **What the runner reads of the forge on the machine is read without a credential first.** A public repository needs none, and nothing changes for it: no credential is asked for.
2. **When that fails, the runner asks the control plane for the credential of the mission and reads again with it.** It is the same credential, asked for the same way, as the one the agent pushes with: the control plane reads the power again (the stop, the approval, the mandate) and may refuse.
3. **That credential is written nowhere on the machine.** It comes on the standard input of the one command that reads, lives in the environment of that command, is offered to the forge's host only, and is given back to the control plane when the command is over.
4. **A reading that still fails, or a credential that is refused, is the failure of the first reading**, told as before.

## Consequences

- A private repository goes through staging like a public one, for a lot and for a problem that has no pull request (the path of the free agent).
- The proof of one pull request alone, without an agent (`StagingProof`), still clones with no credential: a lone pull request of a private repository that passes without repair is not covered yet. It is the next step; a lot does not go that way.
- The credential of the mission is on the machine a little more often (a few seconds, three times), with nothing running there but the runner's command: the agent is not started yet, or has finished. On a deployment that hands out the operator's own key (ADR 0095), it is that key, as it already is for the agent.
- Each credential asked for is in the audit trail of the gateway, as the agent's are.
