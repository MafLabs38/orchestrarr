# 0019 — A decision is a problem; a table selects, one code validates, the description sets how far it goes

- **Status**: accepted by the maintainer on 2026-11-10; the screen was mocked up and agreed, and is built (first slice: dependency updates are the actionable rows; alerts, secrets, failing builds and images are shown with "no action defined", Q-30; production is a decision recorded with the approval, the executor validates for real in a container and repairs on paper, ADR 0024; merging is a dry run). Refined by [ADR 0027](0027-the-table-shows-what-can-be-decided-by-application-and-keeps-what-was-decided.md) (tabs, skip, history). *Amended on 2026-12-03: the table no longer takes the runners that accept a kind of task, nor what a workshop said of a commit: it says whether a row can be acted on at all, and the missions say how far it goes (the plan, then `MissionCeilings`).*
- **Note (2026-11-13)**: Superseded in part by [ADR 0038](0038-what-the-first-design-built-and-this-supersedes.md) once it is accepted (the code stays until its replacement works): the rules that decide row by row how far a problem goes are replaced by the plan and its standing rules.
- **Date**: 2026-11-10
- **Spec**: D-67 (refines D-15, D-16, D-21; supersedes the plan of ticked steps of ADR 0001 and ADR 0017 for the card)
- **Supersedes in part**: [ADR 0003](0003-work-items-are-per-repository.md) (the unit of decision)
- **Naming**: since [ADR 0026](0026-the-process-that-takes-approved-tasks-is-the-orchestrarr-runner.md) the "executor" of this decision is the Orchestrarr Runner.

## Context

The first card showed one work item per repository with a fixed plan (build and test, merge, deploy) to tick, and asked for a code per card. Tried in the sandbox, it failed: three dependency updates were one job; the plan was fixed before any analysis; details had to be unfolded to be read; one authenticator code per card made no sense. Dependency updates are the core of Orchestrarr, so the view must carry only what is useful to decide, and be pleasant.

## Decision

1. **A decision is about one problem**: one dependency update, one alert, one exposed secret, one backup finding. Each has a **category** and a plain description of the problem. A repository stays an attribute and the way to group the execution; it is no longer the unit of decision.
2. **A filterable table, one row per problem** (application, type, severity, state of the checks, what it will do), not a list ordered by my idea of urgency. Nothing unfolds: the row says what is useful, with a link to the detail.
3. **There are no step checkboxes.** What a row will do is computed from the application's description ([ADR 0020](0020-applications-are-described-in-a-private-configuration-repository.md)): a column "goes up to" (qualification, merge into `develop`, production). The configuration prevails over the action: the default is to go as far as the description allows, because the point is to automate.
4. **Selecting a row adds it to the list.** One switch per row, **"stop before production"**, off by default, keeps the release from being made. The whole selection is validated with **one authenticator code**, checked once by the executor for the batch.
5. **The execution is a batch per application** over the selected rows: build, test and qualify once, merge into `develop`, one promotion. The agent adapts: the chain stops at the first regression, and the ceiling is a limit, not an obligation to reach it.
6. **What the maintainer approves is the effective plan at the time of the approval**, including the version of the description it came from: a later change of the description does not change what was approved.
7. **The ceiling is the lowest of three things**: what the description says is possible, what the executor's rights list permits (ADR 0017), and the state of the problem. Production is only reached when the description declares a check after the deployment and the previous version is known and restorable through the process (2026-11-17, D-93, ADR 0040: not an automatic rollback); otherwise the chain stops before it, and the table says why.
8. **A row with no known action** (an alert without a pull request, an exposed secret) is shown with "no action defined" until the description says what to do ([SPEC Q-30](../SPEC.md)).

## What the first slice does

- **The ceiling** of a dependency update is the lowest of: the powers granted to Orchestrarr, what the connected executors accepted in their hello, the description of the application (how it is qualified, a check after the deployment and a previous version that is known and restorable through the process (D-93, ADR 0040), the classes of update that may be promoted by themselves) and the state of the pull request (checks, mergeable). The reason it stops is part of the row.
- **One code, one batch.** Approving a selection builds one batch for all the applications chosen, so that the executor checks the code once (a code is good for one time step per operator). The executor will group by application when a real runner exists.
- **The client says what it chose and what it saw**: the row, the commit, how far the row went and the version of the descriptions, plus the stop switch. The server computes the plan again from the current table and **refuses** the selection (`409 planChanged`, traced) if any of them moved: what is approved is what the operator saw.
- **No executor connected means no action**: the table never promises more than an executor would run, so with none connected every row says so.
- **Limits of this slice, to settle before the production step**: the stop before production and the ceiling are written in the trail (they do not change the tasks or the digest of the batch, since no task promotes yet); the old card route `POST /approvals` stays for scripts and the executor's tests and records the steps it is given, within the powers granted (the description grants no power, ADR 0020).

## Consequences

- The tables and the approval of ADR 0017 change shape: the batch is per application, the code is checked once, and the plan is derived, not ticked. The checks of the executor (code, rights, journal) stay.
- ADR 0003 is superseded for the unit of decision; its ids (`repository:` and `image:`) remain what an application is found by.
- A major update may stop earlier than a patch by default: the description says it per class of update ([SPEC Q-33](../SPEC.md)).
