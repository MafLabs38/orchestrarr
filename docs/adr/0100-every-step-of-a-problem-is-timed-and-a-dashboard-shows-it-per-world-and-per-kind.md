# 0100: Every step of a problem is timed, and a dashboard shows it per world and per kind

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-17
- **Spec**: D-155 ([SPEC.md](../SPEC.md)). Reads the audit trail of [ADR 0056](0056-the-screens-follow-the-fab-flow-dispatch-traveler-and-decisions.md); follows [ADR 0099](0099-a-staging-machine-is-clean-for-each-problem-and-an-attempt-goes-on-from-the-last.md), whose three-hour repair nobody could explain from the screens.

## Context

Orchestrarr is a fab: it has a performance and a planning to understand. A repair of a small repository took three hours and forty minutes, and the cause (a machine restored after every try, an hour lost per try) was found by reading traces by hand. Nothing said how long a problem waits in the line, how long an agent works, how long a pipeline takes to answer, or how those times differ between kinds of problem. The maintainer asked for a strict measure of the time of each step, as in production, with a dashboard per world in the spirit of Grafana.

## Decision

1. **A step is a span**: a problem, a mission when there is one, a world, a kind of problem, a step name, a start, an end (open while it runs) and an outcome. The names are fixed in `StepNames` (control plane: `waiting`, `planning`, `handoff`, `work`, `judgement`, `act`, and `cycle` for the whole problem; inside a world: `fetch`, `base-run`, `prepare-agent`, `agent`, `proof`, `pipeline-wait`, `release-wait`).
2. **The control plane's steps are derived, not recorded again.** The audit trail already holds the instant of every event of a problem (queued, started, planned, mandate issued, handed over, decided, act authorised and performed, closed, failed or escalated). `ProblemTimeline` turns it into spans, one run of a problem at a time. Nothing is written twice and an old problem is measured too.
3. **The steps inside a world are reported by the runner as they begin and end** (`POST /api/v1/runner/missions/{id}/steps`, with the token of the runner that owns the mission, for a mission that is mandated or running, a step of the list above only). The control plane stamps the instant with its own clock, so that a runner's clock cannot bend a measure. A runner that cannot report loses the measure, never the work: the report is best effort. A step ends as `failed` unless the work says it did what it was for, so that an exception or a cut is never counted as done. A step left open counts as running only while its mission is at work (mandated or running): a runner says nothing after the hand-over. A step that begins again for the same mission closes the open one as `abandoned`.
4. **Spans are stored** (`step_spans`, schema version 10; `IStepSpanStore`, in memory or SQLite like the other stores), and what began more than 31 days before a new step is forgotten, the dashboard reading 30 days at most. A rollback to an image older than this one refuses the newer database, as it does for every schema step.
5. **The measures are a pure function of the spans** (`StepMetrics.Report`): per world, kind and step the count, the mean, the median, the 90th percentile (nearest rank) and the longest; per kind the cycle time and how the problems ended; 24 slices of the period; what runs now; the last problems as bars of their steps. `GET /api/v1/metrics/steps?hours=` (1 to 720, default 24) answers it, for a person who can read the fleet. A read is kept for five seconds, since every open page reads again at each step that begins or ends. The problems read are those in progress, escalated, and the 500 most recent that ended, so a 30-day view of a busy fab shows the last 500.
6. **The Metrics screen is live and read-only**: stat tiles, what runs now, the series, the cycle table, one panel per world, the last problems as bars. It is announced on the `metrics` topic (a runner's step) and on the `audit` and `missions` topics (a control-plane step). Nothing measured decides anything: no budget, alarm or priority reads it.

## Consequences

- A slow step is seen where it is (a wait for a pipeline, an agent that works an hour, a problem that waits a day in the line) instead of being found in a trace.
- The kinds are the ones the problems carry; a step this screen does not know yet (a newer host) is shown under the name the host gives it.
- Not decided here: alarms on a threshold, a budget per step, a long-term export of the series (the period is 30 days at most), and the time of the steps of a free agent's tools inside the agent (the agent is one step).
