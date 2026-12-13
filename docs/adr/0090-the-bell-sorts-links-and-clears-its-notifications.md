# 0090: The bell sorts, links and clears its notifications

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-13
- **Spec**: D-145 ([SPEC.md](../SPEC.md)). Amends the bell of [ADR 0029](0029-the-table-is-one-table-and-the-history-is-a-screen-of-its-own.md); keeps what [ADR 0079](0079-what-an-agent-finds-beside-its-task-is-written-down-and-told-never-acted-on.md) and [ADR 0089](0089-the-controller-may-flag-one-thing-for-the-maintainer.md) put in it.

## Context

Each vertical added its line to the bell. On the test bed it held eleven, in a panel twice as tall as the window, that could not be scrolled, cleared or followed, and whose long sentences did not say what each was about (the maintainer, 2026-12-13: keep them all, but make them readable and usable).

## Decision

1. **Every notification stays**, in one of four categories, each with its colour, its icon and its name in a legend at the top of the panel, with how many there are:
   - **Security**: an exposed secret, a secret that may have left, a flag of the controller;
   - **Work**: the global stop, a review that waits, the problems left aside;
   - **Agents**: what an agent found beside its task;
   - **Setup**: the authenticator code, the missions, the source of findings, the runners, the description.
2. **A click leads where it is about**: the pull request or the alert on the forge (from its configured web address, `ForgeStatus.WebUrl`), the history of the problem, the Options or Status screen. A notification with nothing to open has no link.
3. **Each notification can be cleared, or all at once.** This browser keeps what was cleared; an id that stops holding is forgotten, so the same thing told again later comes back, and a new event is a new id.
4. **Short words**: a title of a few words with the repository's short name, one sentence, an agent's own words cut at three lines (whole on hover and where the link leads), and the age of what an agent said.
5. **The panel never grows past the window**: its list scrolls inside it.

## Consequences

- What was cleared is kept by one browser, not by the account: another browser shows it again. Nothing is stored on the server.
- An important notification that is cleared no longer marks the bell with its exclamation mark, though what it tells still holds: clearing is the maintainer's choice.
