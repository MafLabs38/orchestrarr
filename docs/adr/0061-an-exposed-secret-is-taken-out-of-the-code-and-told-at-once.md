# 0061: An exposed secret is taken out of the code by a free agent in staging, told at once, and its rotation stays the maintainer's

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-11-29
- **Spec**: D-116 ([SPEC.md](../SPEC.md)), FR-SAF-9 and FR-NOT-3 of [FUNCTIONAL.md](../FUNCTIONAL.md) (decided by the maintainer), CASE-13 of [USE-CASES.md](../USE-CASES.md). Answers [SPEC Q-30](../SPEC.md) for an exposed secret. Builds on [ADR 0048](0048-a-problem-with-no-pull-request-is-solved-by-a-free-agent-in-staging.md) (a problem with no pull request is solved by a free agent that pushes its own branch) and [ADR 0051](0051-an-image-problem-is-solved-like-a-dependency-alert-by-a-free-agent-in-staging.md) (the same path for another kind of row).

## Context

The table already shows a row when a scanner counts a credential committed in a repository (`ExposedSecret`, from the secret-scanning alerts that Portarr reports). It had **no action**: "only a person can revoke it" (SPEC Q-30). The maintainer decided what the product does with it (FR-SAF-9, CASE-13): the secret is **removed from the code**, the maintainer is **told at once** (FR-NOT-3), and **the rotation is the maintainer's** (the agent never holds a secret, FR-SAF-4). The two halves are different acts: taking a literal out of the code is a change of the code like any other, which the free agent of ADR 0048 already knows how to make and push; revoking the credential where it was issued needs a power over another system that the product never holds.

## Decision

1. **An exposed-secret row can be ticked on a host that can start a problem with no pull request** (the development test bed), by the same gates and the same chain as a dependency alert or an image (`DecisionTable`): granted, described, a runner with a free agent that accepts the repository. Without such a runner it reads *no runner*, as the others. It goes in the route of its lot with the security alerts (`RouteRank`).
2. **The lead is told the kind of credential and its place, never its value.** A source of the places (`IExposedSecrets`) gives the kind, the file and the line; a source that holds the value drops it before anything reads the finding, so the value is in no prompt, log, audit entry or store of the control plane. **The same holds on the way back**: what the controller reads of the change (`ChangePolicy.Reading`) says that a line was taken out without showing it, for an exposed secret, and shows the lines added. A place the source does not know is looked for by the worker. On the test bed the source is the file of the fake findings (`kind: secret`); it also counts the planted credentials as secret-scanning alerts, so that the row exists.
3. **The work of the staging world is to take the credential out of the code** at the places named (and wherever the repository holds the same value): the code reads it from its environment or its configuration, with no working value in its place, and the steps of the repository still pass. The worker never copies the value anywhere (a file, a test, a commit message, its notes), never uses it, **does not rewrite the history**, and says where it searched the repository for the same credential (files, never the value). The lead's and the controller's rules say so; the controller grants on the lines that the control plane read on the forge, and never sends a worker back because the history still holds the credential or because it is not rotated.
4. **The maintainer is told at once, in the bell**, for as long as the scanner reports the secret: the status of the host names the repositories whose last read counted one (names only), and the bell marks it **important**, with what only the maintainer can do: rotate the credential where it was issued (taking it out of the code does not revoke it, and it stays in the history), then close the scanner's alert. The notice is a state, not an event: it holds until the alert is closed, whether or not the code was fixed, and it cannot be dismissed otherwise (a scanner that never closes its alerts keeps it). The status is told to the screens when that list changes.
5. **In the route of a lot** an exposed secret ranks with the security alerts: after a red pipeline (nothing merges before it is green) and the runtime, before the updates.

## Consequences

- CASE-13 is played end to end on the test bed by its scenario (`lab/scenarios/CASE-13.json`): a fake token of the lab committed in `ledger-worker`, planted as a finding; the free agent takes it out, the gateway opens and merges the pull request, and the token is in neither file on the default branch.
- The removed value is in the diff of the pull request, as it already is in the history: a pull request does not expose more than the commit that leaked it. This is why the rotation is the only remedy, and why the notice says so.
- A deployment of the product (no free agent) still shows the row with no runner able to work on it, and **now tells it in the bell at once**: what the maintainer sees changes on every host.
- The removed value is still in the pull request's diff on the forge and in the free agent's clone: the agent reads it in the file it changes. On the test bed the value is a fake of the lab that opens nothing.

## Not decided here, not built

- The source of the places on a deployment: GitHub's secret-scanning alerts (read without their value) are the natural one; not built, as a deployment has no free agent yet.
- A mail at once (D-90, proposed): the bell is what exists.
- Rewriting the history of a repository, revoking or rotating a credential: never the agent's (FR-SAF-4, FR-SAF-9).
- **Before a deployment runs this path on a real credential**, the free agent's egress must be bounded (FR-SAF-10): the agent works in a clone that holds the live value, with an open network on the test bed (ADR 0048). A check by code that the lines added do not hold a value that was taken out is not built either; the controller judges the lines added.
