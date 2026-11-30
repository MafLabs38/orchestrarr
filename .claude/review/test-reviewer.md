# Orchestrarr: notes for the test reviewer

- **Safety behaviours are the tests that matter most**: a read-only path proves it cannot write, a step that cannot be done is not offered, a power that is off is not offered, an unknown fact fails closed.
- The strategy, the lanes and the thresholds are in `docs/TESTING.md`. A fake clock (`FakeTimeProvider`), never a real sleep.
- The cases of `docs/CASE-GRID.md` are proved by the lab's scenarios (`lab/`), played by hand on the sandbox, not in CI: do not ask for them in the CI suite.
