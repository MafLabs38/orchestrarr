# 0075: A platform or operating-system upgrade is not a case of the product

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-06
- **Spec**: D-130 ([SPEC.md](../SPEC.md)), CASE-11 of [USE-CASES.md](../USE-CASES.md). Confirms [ADR 0028](0028-the-description-is-the-perimeter-and-the-version-lives-in-the-code.md) §6.

## Context

CASE-11 was "the platform or an operating system is behind or out of support": a plan validated and carried out node by node, with a way back. Building it needed a small staging cluster of its own, and a plan that takes nodes out of service one after the other.

## Decision

1. **CASE-11 is out of scope**, by the maintainer's decision (chat, 2026-12-06). Raising the minor of K3s or the release of an operating system takes a machine, or all the applications of a node, out of service; the consequences are too large for a plan that is ticked and left to run. A person does it once, by hand, with an agent beside them if they want one.
2. **What the product keeps** is ADR 0028 §6: Portarr says that a platform is behind, deprecated or out of support (and the maintainer wants it to say so for major upgrades too); Orchestrarr reads that as information and offers no plan.
3. **No staging cluster is built** for it, and the grid counts 20 cases. The declared acts of a release-world mandate stay those of CASE-12 and CASE-18.

## Consequences

- The definition of done ([ADR 0045](0045-a-case-is-ticked-by-a-replayable-scenario.md)) is the 20 other cases.
- Should the maintainer ever want it back, it is a new decision with its own ADR, and it starts from a way back that has been proved, not from a plan.
