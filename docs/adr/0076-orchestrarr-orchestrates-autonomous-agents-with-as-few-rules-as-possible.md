# 0076: Orchestrarr orchestrates autonomous agents, with as few rules as possible

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-06
- **Spec**: D-131 ([SPEC.md](../SPEC.md)). Governs how [ADR 0044](0044-a-worker-agent-repairs-the-source-in-staging-and-the-gateway-carries-it.md) §1, [ADR 0055](0055-the-flow-is-a-fab-lots-routes-machines-and-rules-that-keep-it-moving.md) and [ADR 0059](0059-a-pull-request-is-proved-against-its-unchanged-base-first.md) §3 are read; each is changed by the vertical that removes its rule, not by this record.

## Context

On CASE-20 the code overruled the controller when a change and its unchanged base both failed in staging, and sent the problem to a person: no agent looked for the cause (a dependency that the staging lacks). The maintainer's reading of 2026-12-06: the product exists to orchestrate **autonomous agents**; the agent is best placed to know what to do for its action; a rule that stops it without a reason that lies outside staging is against the purpose. Two reads of the code on the same day found the same habit in many places (a repair agent with no shell, a restart from zero at each try, lists of files and sizes, counts of hand-overs, escalations by code).

## Decision

1. **Orchestrarr's first principle is the autonomy of the agent, with as few rules as possible** (maximum plasticity). In the staging world the agent iterates like a programmer until it converges, and tells the control plane what it finds; the controller judges and the work goes on.
2. **A rule that stops, ends, refuses or escalates an agent in staging is kept only if it protects something outside staging** (a real secret, production, a protected branch, the review ownership, the model credential, the host and the network), **or the proof itself** (no test deleted or weakened to make a run green, which the controller judges on what it reads and no rule of the code enforces, the maintainer's decision of 2026-12-07; the runner re-running the checks on the exact pushed commit), **or it is a bound on time and cost, the global stop or the audit trail.** The barriers named in `docs/THREAT-MODEL.md` meet the test and are kept (`PipelineChanges` and `ChangePolicy`, the stop on a change that may send out a CI secret of ADR 0065, the admission of the frame of the merge of ADR 0063), and removing a security control stays the maintainer's decision (rule 19 of `CLAUDE.md`). Any other fact is given to the agent and to the controller, who judge. Code may inform; it does not overrule a judgement that they can make from facts.
3. **The safety model is unchanged**: the operator's approval before any work, no direct push, least privilege, isolation ([ADR 0001](0001-merge-and-deploy-on-operator-approval.md), rule 5 of `CLAUDE.md`). This decision is about what happens inside the staging world once the work is approved.
4. **Existing rules that fail the test are removed by verticals**, each with its own record, starting with CASE-20 (the stop of ADR 0059 §3 when the change and its base both fail, the repair agent with no shell, the restart from zero); the two other overrules of ADR 0059 (§4, a grant on a change that passes where its base failed; §6, a changed recipe of the checks) are weighed in that vertical against the "proof itself" clause of point 2, not removed by this record. Until a rule is removed it stays as written, and no new one of that kind is added.

## Consequences

- Reviews ask of every new rule in the staging world: what does it protect outside staging or in the proof? No answer, no rule.
- Some earlier decisions (ADR 0044 §1, ADR 0059 §3, parts of ADR 0055) will be superseded in part when their vertical lands.
