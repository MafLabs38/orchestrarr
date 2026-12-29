# 0113: The runner reads a private repository with the credential of the mission

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-23
- **Spec**: D-169 ([SPEC.md](../SPEC.md)). **Amends** what ADR 0057 and ADR 0095 say of the runner (it "only relays" the credential of the mission): it now also reads a private repository with it. Builds on [ADR 0048](0048-a-problem-with-no-pull-request-is-solved-by-a-free-agent-in-staging.md) (the free agent) and [ADR 0057](0057-the-control-plane-justifies-the-powers-on-a-pipeline.md) and [ADR 0095](0095-the-agent-pushes-with-the-operators-key-and-a-proved-repair-gets-its-pull-request.md) (the credential of the mission).

## Context

The runner clones the repository on the staging machine before the agent works, asks the forge where the agent's branch is when it has finished, and fetches that branch to run the steps on it. Those three readings were made with no credential: every repository worked on so far was public.

The first whole-application lot on a private repository (2026-12-23) stopped there: the clone failed, was taken as a fault of the infrastructure (ADR 0110) and tried again, to no end. The agent itself would have read the repository without trouble: it works with the credential that the control plane gives for the mission.

## Decision

1. **What the runner reads of the forge on the machine is read without a credential first.** A public repository needs none, and nothing changes for it: no credential is asked for.
2. **When that fails, the runner asks the control plane for the credential of the mission and reads again with it.** It is the same credential, asked for the same way, as the one the agent pushes with: the control plane reads the power again (the stop, the approval, the mandate) and may refuse.
3. **That credential is written nowhere on the machine, and never goes where the agent was.** It comes on the standard input of the one command that reads, lives in the environment of that command and is offered to the forge's host only. That command reads no configuration of git but its own (not the account's, which the agent may have changed) and runs outside the tree the agent had: the branch is asked for by the address of the repository, and it is brought into a folder made new, from which the tree takes it with no credential. The credential is given back to the control plane when the command returns, whatever it gave; a control plane that does not answer revokes it when the mission ends.
4. **A reading that still fails, or a credential that is refused, is the failure of the first reading**, told as before.
5. **It is the credential that pushes, used to read.** The control plane makes one credential for a mission today, and on a deployment that hands out the operator's key (ADR 0095) there is only that key. A credential that only reads, made for these readings, is the step after this one; until then each reading is one more credential in the audit trail of the gateway, named as a push credential.

## Consequences

- A private repository goes through staging like a public one, for a lot and for a problem that has no pull request (the path of the free agent).
- *(Amended 2026-12-28.)* The proof of one pull request alone, without an agent (`StagingProof`), reads the same way: the clone and the fetch of the pull request with the credential when the plain reading fails, the checkout and the merge in a command of their own that never sees it. A lone pull request of a private repository stopped there, taken as a fault of the infrastructure and tried again to no end. A runner with no free agent configured still reads with no credential.
- The credential of the mission is on the machine a little more often (a few seconds, three times for each try). The agent is root on that machine while it works: what it left running there could still read the environment of a later command. The machine is isolated and restored before another problem takes it, and the credential is the one the agent just had: the risk is of the kind already accepted (ADR 0048, ADR 0095), and the command is kept out of the agent's tree and configuration all the same. On a deployment that hands out the operator's own key (ADR 0095), it is that key, as it already is for the agent.
- Each credential asked for is in the audit trail of the gateway, as the agent's are.
