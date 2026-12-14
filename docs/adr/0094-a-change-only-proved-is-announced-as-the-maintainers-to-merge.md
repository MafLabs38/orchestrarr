# 0094: A change that was only proved is announced as the maintainer's to merge

- **Status**: accepted (the maintainer, in the chat of 2026-12-14)
- **Date**: 2026-12-14
- **Spec**: D-149 ([SPEC.md](../SPEC.md)), FR-VIEW-1 of [FUNCTIONAL.md](../FUNCTIONAL.md). Adds to [ADR 0056](0056-the-screens-follow-the-fab-flow-dispatch-traveler-and-decisions.md) and [ADR 0063](0063-the-frame-of-the-merge-is-read-from-the-forge-and-a-repository-that-fails-it-is-not-admitted.md).

## Context

A repository whose merge may deploy is only proved in staging: Orchestrarr never merges it. On the first real repository, the finished line read "done up to the Staging world" and said nothing of what was left to do. Once the forge was read again, the pull request still being open, the row also came back to the decisions to take, as if nothing had been done.

## Decision

A row is **proved** when all of this holds: it goes to staging only (`qualification`); its problem is closed; its last mission is an accepted staging mission; the commit of that mission's dossier is the head the pull request has now.

A proved row is a decision taken, not one to take again. Its line in the decisions taken says "Proved in staging, not merged: the merge is yours", with the link to the pull request. `GET /api/v1/problems` says it with `proven`.

It stops being proved by itself: a new commit on the pull request is a row to take again, and a pull request merged or closed leaves the table.

A change that the free agent had to repair was proved at the agent's commit, not at the pull request's: it is not announced as ready to merge.
