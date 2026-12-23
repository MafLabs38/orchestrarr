# 0115: A source that reports only what staging left open is not waited for

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-23
- **Spec**: D-171 ([SPEC.md](../SPEC.md)). Amends [ADR 0101](0101-a-release-is-verified-by-a-second-health-check-and-by-reading-the-problem-again.md) (the source is read again after the release) for a lot ([ADR 0111](0111-the-lot-is-the-whole-application.md)).

## Context

After a release runs in production, the runner asks the control plane whether the source still reports the problem, again and again until it no longer does or a time is up (twenty minutes by default). The wait is there for a source that has not caught up yet.

A lot of a whole application often carries the alerts of its repository, and the agent of staging may fix some and say it left one open (no fixed version exists). The row of the alerts then stays, with fewer alerts, for ever: on two whole-application lots (2026-12-23) the twenty minutes were waited in full, to hand over the answer that was known at the first reading.

## Decision

1. **The control plane says when a problem that is still reported is settled**: the staging dossier of the problem says that something was left open (a point "Left open:"), and every row still listed is a member of the lot that has no pull request and counts fewer findings than when the lot was made. The source has caught up with what was fixed, and what it still reports is what was left.
2. **The runner does not wait for a settled source.** It hands over at once, with the same evidence (`source:reported`) and the same open point as when the time is up; the words say that the source counts fewer findings and that staging said what it left open.
3. **Nothing else is settled**: a pull request of the lot that is still listed, a row that counts as many findings as before, a row that counts none, a problem that is not a lot, or a staging that left nothing open are waited for as before.

## Consequences

- A lot that leaves an alert open ends up to twenty minutes sooner. The controller judges the same dossier as before: what is left open is still an open point, never a cleared source.
- The count is the only sign that the source caught up: a source that counts fewer findings for another reason (an alert dismissed by hand meanwhile) is taken as caught up. The answer handed over is "still reported" either way.
- A pull request of the lot that its bot cannot update stays listed and is still waited for in full: that case is not covered here.
- The answer of the control plane gains one field; a runner that does not know it waits as before.
