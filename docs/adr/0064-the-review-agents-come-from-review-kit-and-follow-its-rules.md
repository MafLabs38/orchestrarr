# 0064: The review agents come from review-kit and follow its rules

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-11-30
- **Spec**: D-119 ([SPEC.md](../SPEC.md)). Changes how [ADR 0008](0008-a-fifth-agent-keeps-the-documentation-true.md) and [ADR 0022](0022-review-findings-are-answered-in-a-register-the-agents-read.md) are applied; their principles stand.

## Context

The five review agents and the checker of the register were copies of the organisation's template, each project's drifting from the others. Their instructions told them to treat every input as hostile, did not define their levels, set no limit to a report, and asked them to raise again a finding they would rate higher than its entry. The pull request of CASE-21 took eleven rounds: each round found a new, ever more contrived hole in a best-effort reading, and form was rated major. The maintainer asked for reviews that keep security strict on what matters without perfectionism on the rest, and for one place to change them for every project (2026-11-30).

## Decision

1. **The agents, their rules, the action that runs them and the checker of the register come from `MafLabs38/review-kit`**, a public repository of the organisation, versioned by tags. The two workflows (`ai-review.yml`, `review-decisions.yml`) pin a commit of it; Dependabot proposes the next version, which the maintainer merges (rule 15). Every report says which commit of the kit wrote it.
2. **The rules of the kit bind the agents**: three levels (*blocking* only with a realistic scenario that the agent tried to refute against the threat model and the existing controls; *to fix*; *nit*); form is never more than a nit; at most five findings; a later round reviews what changed since the agent's last report.
3. **The project holds what is its own**: `docs/THREAT-MODEL.md` (what is protected, from whom, what is out of scope, which barriers hold; the maintainer's) and its notes for each agent in `.claude/review/`. The rules of the kit win over the notes.
4. **Two rounds, then stop** (rule 13 of `CLAUDE.md`, the `review-triage` skill of the kit): only a blocking finding that the author would not fix reaches the maintainer, in plain words.

## Consequences

- `.claude/agents/`, `.claude/skills/review-triage/` and `tools/review-decisions/` leave this repository; the agents and the skills are installed on the developer's machine by the kit (`scripts/install-local.sh`).
- The registers written before keep their levels: the checker reads the older scales as well (blocker, critical, high and major as blocking).
- What the review checks now depends on a second repository: only the maintainer merges into its `main`, and this repository moves to a new version only through a pull request that the maintainer merges.
