# 0001 — Orchestrarr merges and deploys on the operator's approval

- **Status**: accepted
- **Note (2026-11-15)**: Kept by [ADR 0038](0038-what-the-first-design-built-and-this-supersedes.md): the operator's approval is the certificate of the approval authority (the ticked steps), and the controller agent works inside it.
- **Date**: 2026-11-01
- **Amended by**: [ADR 0072](0072-an-approval-is-a-stored-record-of-the-signed-in-account-not-a-signed-certificate.md) (2026-12-04): the principle stands; how the approval is proved is a stored record of the signed-in account, not a signed certificate, until an authority is deployed apart.
- **Amends**: the initial safety principles ("a human merges", "approval gates beyond a pull request") of `docs/VISION.md` §5 and rule 5 of `CLAUDE.md`

## Context

The operator runs more and more applications. Dependency pull requests pile up unvalidated because validating, merging, deploying and checking each one by hand costs more time than the operator has. The operator rarely reads the code; they check that the AI did not drift, which is visible quickly.

An orchestrator that only opens pull requests leaves the expensive part (merge, deploy, verify) to the human, so the backlog stays.

## Decision

1. **No autonomy of decision.** Orchestrarr never starts a work item on its own. Every work item starts from an explicit operator approval on a decision card.
2. **Autonomy of execution.** Once approved, Orchestrarr **merges and deploys itself**, up to the steps the operator left ticked on the card. The operator's tick is the human approval.
3. Deployment goes **directly to the target environment** (no pre-production), on condition that a rollback to the previous version is automatic. *(Superseded in part, 2026-11-17, by [ADR 0040](0040-the-way-back-is-a-change-the-loop-makes.md): the way back is a revert or a fix that the loop makes through the same process, and "no pre-production" is superseded where an application has a staging, ADR 0034.)*
4. The other safety principles stay: isolation, least privilege, verify then report, budgets and kill switch, audit trail, untrusted input.

## Consequences

- Orchestrarr holds credentials that can merge and deploy. They are scoped to one repository or one target, and live only for the duration of one approved step.
- Powers are granted per application and per environment and are off until enabled; automatic deployment requires a known rollback method *(superseded in part, 2026-11-17, by [ADR 0040](0040-the-way-back-is-a-change-the-loop-makes.md): it requires that the previous version is known and restorable through the process, not an automatic rollback)*.
- Orchestrarr's identity may approve and merge its own pull requests (SPEC D-19; *2026-11-04: once the launcher exists, the forge role of the home launcher only merges and never approves, D-63, and how a required review is met is reopened, Q-14*). The forge review is therefore not relied upon as a safety net: the operator's approval on the card, the verification and the rollback are *(amended 2026-11-17, [ADR 0040](0040-the-way-back-is-a-change-the-loop-makes.md): the rollback is no longer an act of its own; what replaces it is the proof made before, on staging and in the pipelines, the verification after, and the repair loop)*. Rulesets still forbid direct pushes and force pushes to protected branches, and limit who can bypass them.
- Changing this requires a new ADR that supersedes this one.
