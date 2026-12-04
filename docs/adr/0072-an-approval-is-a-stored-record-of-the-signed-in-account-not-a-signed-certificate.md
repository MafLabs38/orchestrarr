# 0072: An approval is a stored record of the signed-in account, not a signed certificate

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-04
- **Spec**: D-127 ([SPEC.md](../SPEC.md)). Amends [ADR 0001](0001-merge-and-deploy-on-operator-approval.md) (the means, not the principle), [ADR 0017](0017-orders-are-typed-tasks-approved-with-a-second-factor-that-the-executor-checks.md) point 5 and [ADR 0031](0031-a-mandate-is-the-signed-permission-for-a-mission.md) points 2 and 7. Part of the simplification of 2026-12-03 (the maintainer decided it on 2026-12-04, option 1).

## Context

[ADR 0031](0031-a-mandate-is-the-signed-permission-for-a-mission.md) made the permission of a mission a **signed** document. The maintainer's validation of a problem was turned into a certificate, signed by an *approval authority* that holds the second-factor secret and runs apart from the control plane; the control plane signed each mandate with its own key; every runner checked both signatures, the nonce, the count of mandates per certificate and the withdrawals. The aim: **a compromised control plane could not give itself a power the maintainer never approved.**

What the code shows on 2026-12-04:
- **The authority was never apart.** It exists only in the process of the control plane, in the sandbox and in the demo. A deployment has none: no source gives an approval, so no real mandate is issued, and the control plane holds no write power there.
- **No runner checked a mandate.** The runner of missions takes a mission from the control plane's API under its token; the class that verified a signed mandate was only used by tests. The checks that matter are made by the conductor, in the control plane, when it issues a mandate and again before each gated act.
- **The signatures protect against nothing the control plane does not already hold.** On the test bed the control plane itself merges with its own token; a compromised control plane has that token whatever a signature says. The second factor was computed by the sandbox itself (nobody typed it) and no screen asks for a code on the path of the missions.
- The ceremony cost about 730 lines in four files, key files to configure, a ledger, a list of withdrawn certificates, a "standing rule" kind that nothing creates, and tests of the cryptography.

## Decision

1. **An approval is a record**, kept with the problem it covers: the problem, the application, the one repository, the highest world, the budget, the expiry, and **who approved** (the account that was signed in when the maintainer validated the row). It is written by the control plane at the validation. It replaces the signed certificate.
2. **A mandate is a record** too: it keeps its fields (the world, the runner, the acts, the frame, the budget, the expiry, the approval it falls inside) and loses its signature, its nonce and its class. It is single-use because the mission it is for moves on (its state), not because of a nonce.
3. **The checks stay, once each**, in the conductor, where the power is decided (the principle of the simplification: one guard per risk):
   - when a problem starts: the approval covers the entry (problem, application, repository, budget) and has not been used by an earlier run;
   - when a mandate is issued: the global stop, the loop (which bounds the count of mandates), the approval has not expired, the mandate never outlives the approval, the audit trail is written first;
   - before each gated act and at each crossing: the mandate is in force, lists the act and has not expired, the stop is not engaged, and the power read now (the lowest of the entry, the approval and the grant of the application) still reaches the world.
   What goes: the verification of a signature, the re-check "the mandate falls inside its approval" (the conductor builds the mandate from the approval, so it held by construction), the nonce, the withdrawal list (an approval is stopped by the grant, read at every crossing, or by the global stop) and the "forbidden paths" that the approval repeated (the frame is built from the options, the floor and the operation).
4. **The second factor is not touched.** The code for it (`Core/SecondFactor`: the one-time code, the guard, the enrolment, the setting `approvals.require-second-factor`) stays as it is. **It is not wired to the validation of a problem today**: the sandbox computed the code itself and no screen asks for it. Asking the maintainer for a code at the validation is a change to the screen, so it is his decision, to take when a deployment is given a power. The record carries the approver, so that the check can be added at the validation without changing the record.
5. **Standing rules are not built**, and the code that had a place for them goes (the certificate kind, the mandate source, the route that escalated a release under a rule). They stay in the specification (FR-PLAN-4, FR-SAF-12) as proposed: when they are built, a rule is a record of its own, created through the same validation.
6. **The settings that are no longer used go**: `Missions:SigningKeyFile` and `Missions:ApprovalAuthorityPublicKeyFile`. A key file left on a disk is inert.

## What is lost, and what comes back

- **Lost**: the possibility that a runner on another host checks, alone, that a mandate was signed by the control plane and an approval by another service. A control plane that is taken over could write a mandate or an approval for itself; nothing signed would say otherwise. Today this protects nothing (see the context): there is no authority apart, the control plane holds the merge token on the test bed, and a deployment holds no write power.
- **Comes back, when it protects something**: the day an approval authority is deployed apart from the control plane (a deployment given a write power: [ADR 0001](0001-merge-and-deploy-on-operator-approval.md) point on what is decided later), signing is added **on top of the same record**: the authority signs the approval, the control plane signs the mandate, the runner checks them. The record, the checks of the conductor and the audit do not change. It is a new decision then, with a boundary between two processes to defend, not a ceremony kept in advance of it.
- **Kept**: the approval before the action (nothing starts without the maintainer's validation, which carries his account), the audit trail written before a mandate exists, the global stop, the grants read at every crossing, the loop (which bounds the count of mandates; the approval carries no second count), the expiry. The principle of [ADR 0001](0001-merge-and-deploy-on-operator-approval.md) (no autonomy of decision, autonomy of execution) is unchanged; only how the approval is proved changes.

## Consequences

- About 1,075 lines of code go (the signing, the authority, the verifier, the ledger, the canonical encoding, the key file, the stand-ins of the sandbox and the demo) and two settings; about 170 come (the approval record, the source that holds the prepared approvals). The tests lose about 690 lines net (the tests of the cryptography go; the conductor's tests of the checks stay).
- **Stored rows**: a mandate and the approval of a problem are written in a different shape. The test bed's database is migrated once with a SQL statement (kept out of the repository); a deployment has no such row.
- The audit entries of a start now name the approver (`validated by <account>`), as before.
- `IApprovalSource` stays a port: the control plane of a deployment will give it a source when a plan service exists; until then none is given and no mandate is issued, as before.

## Not decided here

- Whether the maintainer types the second-factor code when he validates a problem, and on which screen.
- The approval authority apart (and the signatures with it): when a deployment is given a write power.
- Withdrawing one approval without lowering the grant of the application: no screen needs it today.
