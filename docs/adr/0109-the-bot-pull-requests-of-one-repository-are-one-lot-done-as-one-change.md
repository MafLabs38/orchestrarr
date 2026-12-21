# 0109: The bot pull requests of one repository are one lot, done as one change

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-21
- **Spec**: D-165 ([SPEC.md](../SPEC.md)), FR-PLAN-9 ([FUNCTIONAL.md](../FUNCTIONAL.md)). Builds on [ADR 0049](0049-problems-on-one-repository-are-done-one-at-a-time-and-a-conflict-is-not-mended-here.md) (one work site per repository), [ADR 0048](0048-a-problem-with-no-pull-request-is-solved-by-a-free-agent-in-staging.md) (a free agent in staging) and [ADR 0055](0055-the-flow-is-a-fab-lots-routes-machines-and-rules-that-keep-it-moving.md) (the route).

## Context

Seven pull requests of a dependency bot on one application took about four hours and forty minutes, one after the other: each one was restored on a staging machine, built and tested, pushed to the pipeline, merged and released on its own. A developer does not work like that: he merges the bot's pull requests into one branch, builds and tests it once, pushes it once, and the pipeline runs once, as the last check, before one release. The maintainer asked for exactly that (2026-12-21), and decided that nothing is set aside for being serious: a critical fix or a major version goes into the lot like the rest.

## Decision

1. **A validation groups its rows into lots.** The pull requests of a dependency bot (a plain dependency update with a pull request, a head that is the one the maintainer saw, something to do) that were validated together on one repository are **one problem**: the lot. A pull request alone, a row of another kind and a pull request that moved since it was shown keep the path they had. A lot carries at most eighteen pull requests (the dossier keeps twenty points and the answer of each member is one); the others take their own path.
2. **The lot has the identifier of its first row**, in the order of the route, no pull request of its own and its members in its entry (`PlanEntry.Members`: the row, the pull request, the head, what the control plane read of it). It goes no further than its most limited member, and is complex when one of them is. The lead reads the members as data, never the text of the forge.
3. **The staging world does it as one change.** The claim carries the members; the free agent of ADR 0048 brings each pull request into its branch **as a commit of its own** (one commit for each, so that a culprit is isolated by reverting its commit), builds and tests the whole **once**, and pushes **once**. A conflict is resolved by running the package manager again, never by hand-editing a lock file.
4. **The agent says what became of each member**, one line each: `Lot kept: #<n>` or `Lot dropped: #<n>: <why>`. The control plane holds it to that: a branch whose answer leaves a member out, names a pull request that is not a member or keeps none is **not accepted** and goes back to the agent like any other refusal. A member the agent could not repair leaves the lot and is dealt with later: it goes back to the table as it was, and the rest goes on.
5. **One pull request, one pipeline, one release.** The gateway opens one pull request for the lot (`fix(deps): update N dependencies of <repository>`, whose body lists the members as the control plane read them), the pipeline of the forge runs once on it as the final control, and one release follows. The control plane reads the members of a problem at read time (`MarkWorkedOn`) through the lot, so that every pull request of a lot is shown as being worked on, or done, with it.

## Consequences

- Seven pull requests cost about the time of one (staging once, pipeline once, release once) instead of seven.
- The lot is a single failure point: when the whole fails and the agent cannot tell which pull request is the cause, the lot goes back to the controller as one problem. The commit of each member makes the culprit findable.
- A dropped member is a decision to take again, not an error.
- A lot is made of pull requests that already exist. Alerts and findings in the same lot (a critical fix beside a bot's bumps) are the next vertical; the decision above already says they stay in.
- Dependabot closes the pull requests of a lot by itself once the same versions are on the default branch; the gateway does not close them.
- Each pull request that a lot carries is no longer proved on its own head: the lot is proved as a whole, which is what is merged.
