# 0111: The lot is the whole application

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-22
- **Spec**: D-167 ([SPEC.md](../SPEC.md)), FR-PLAN-9 ([FUNCTIONAL.md](../FUNCTIONAL.md)). Amends [ADR 0109](0109-the-bot-pull-requests-of-one-repository-are-one-lot-done-as-one-change.md) (points 1, 2, 3, 4 and 5, and its consequence that left alerts for the next vertical) and [ADR 0101](0101-a-release-is-verified-by-a-second-health-check-and-by-reading-the-problem-again.md) (what "the source is read whole" means). Builds on [ADR 0048](0048-a-problem-with-no-pull-request-is-solved-by-a-free-agent-in-staging.md) (the free agent solves a problem that has no pull request).

## Context

ADR 0109 made one lot of the pull requests of a dependency bot on one repository, and left the alerts and the findings that have no pull request to "the next vertical", each on its own path: its own staging, its own pull request, its own pipeline, its own release. So an application was still treated in pieces, and the pieces could not all be in flight at once on one repository.

The maintainer's objective (2026-12-22) is the opposite: **one application is one lot**. Everything that makes it evolve, whatever it is (the bot's pull requests, patch or major, an alert on a dependency, a finding of the code scanning, an image that is behind), is ticked together and goes as one problem, one branch, one pull request, one release, to production. The content does not matter; going to the end does.

Nothing new has to be taught to the agent for that: the free agent of ADR 0048 already solves a problem that has no pull request, alone, on a clone of the default branch, and the agent of a lot already works on that same clone.

## Decision

1. **A lot is every row that makes the application evolve**, validated together on one repository: the pull requests of a dependency bot (as in ADR 0109, each at the head the maintainer saw) **and** the rows that have no pull request and that a change of the code solves: an alert on a dependency, a finding of the code scanning, an image that is behind, an image under a moving tag. Two rows are enough, of any of these kinds. The other kinds are situations of their own, not an evolution of the application, and keep their path: an exposed secret, a red pipeline, a repository with no pipeline, a backup that fails, a repository that sleeps, a scan that cannot be read.
2. **A member that has no pull request is named by its place** among those of the lot: `item-1`, `item-2` (`LotMember.Item`, with the kind of its row). A pull request keeps its number, `#12`. What the control plane says of such a member is the kind of its row and how many findings it counts, never the text of the forge.
3. **The agent does them all on one branch.** It brings each pull request in as a commit of its own (unchanged), then solves each item as it would alone, each in a commit of its own whose message ends with the name of the item. An item that a pull request of the lot already solved needs no commit: it is kept. Nothing is left out for being serious or a major version.
4. **One answer for each member, under its name**: `Lot kept: #12`, `Lot kept: item-1`, `Lot dropped: item-2: why`. The control plane holds the agent to it as before (every member answered once, nothing that is not a member, at least one kept). Only a kept pull request is read again on the forge (ADR 0109 point 4); an item has nothing to be read there before the change is merged.
5. **One pull request**: `fix(deps): update N dependencies of <repository>` when the lot holds pull requests of the bot only, `fix: N maintenance changes of <repository>` when it also holds items; its body lists every member.
6. **A lot carries at most forty members** (sixteen before): a dossier keeps forty-four points, one for the answer of each member and four for the rest. Rows beyond that keep their own path, as before; nothing so far has an application with more.
7. **After the release, the source is asked about the repository of the problem, not about the fleet** (amends ADR 0101). The reading was "whole" only when the list of pull requests of *every* repository of the fleet was read whole; on a real fleet some repository always has a list cut short or unread, so the source "could not be read whole" after every release, and nothing ever said that a problem was gone. Whole now means: the source was read, and the pull requests **of this repository** were. A lot, whose identifier no row carries, is still reported while one of its members is.

## Consequences

- An application is one problem from the tick to production: one staging, one pull request, one pipeline, one release.
- A lot is a single failure point, more than before: the commit of each member is what makes a culprit findable, and a member the agent cannot make pass is dropped with its reason and goes back to the table.
- **A lot goes no further than its most limited member** (ADR 0109 point 2, unchanged): an alert whose row stops at staging holds the whole lot there. That is what the ceilings say; if it turns out to hold lots back, it is the ceiling of those rows that is to be looked at, with the maintainer.
- A lot made of bot pull requests only behaves exactly as before: same instruction to the agent, same title, same answer.
- The budget of a lot is still the budget of one row. A whole application may need more: it is escalated with what was tried (CASE-14), and the budget is the setting to raise.
- Point 7 is a reading of the code, not yet seen on a real release: the next whole-application lot says whether the source is now read.
- What the maintainer sees does not change: the rows of a lot are shown as worked on, then done, with it; an item is recognised by its row.
