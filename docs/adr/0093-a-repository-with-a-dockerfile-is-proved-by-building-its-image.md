# 0093: A repository with a Dockerfile is proved by building its image

- **Status**: accepted (the maintainer, in the chat of 2026-12-14: the step was in the plan he accepted)
- **Date**: 2026-12-14
- **Spec**: D-148 ([SPEC.md](../SPEC.md)), CASE-04 of [USE-CASES.md](../USE-CASES.md). Builds on [ADR 0066](0066-an-application-that-needs-its-whole-stack-is-proved-as-a-whole-stack-in-staging.md).

## Context

The proof of a pull request ran `npm ci && npm test` or `pytest`. A real repository showed two holes: it has no `test` script, so the proof failed on the unchanged base as on the change; and its image was never built, so a new base image (a newer distribution, a newer runtime) was "proved" by tests that do not use it.

## Decision

1. **A Node project is built and tested with the scripts it has** (`npm run build --if-present`, `npm run test --if-present`): a missing script is not a failure. They run in the full image of Node (`node:<version>`), which has Python and a compiler as the runners of the forge do; the bare alpine one failed a native module with no prebuilt binary, on the base as on the change (amended on 2026-12-27). `node-gyp` is given the image's own headers (`npm_config_nodedir=/usr/local`): it downloads them otherwise, and unpacking them changes owners, which the container, started with every capability dropped, may not do; the capability is not given back.
2. **A root `Dockerfile` is built**, before the tests write into the clone.
3. **An image that declares a health check is started and must become healthy**, within the time a stack is given (`MissionRunner:StackWaitSeconds`), looked at every five seconds. It is started with no port published, no volume and no setting. One case is not held against the change: the image of the default branch does not become healthy alone either (see Consequences). The default branch is then built and started too; a default branch that does not build, or whose image declares no health check or starts, leaves the step failed. After a free agent, the runner fetches the default branch from the forge itself, never from the clone the agent worked in.
4. **An image without a health check is built only**, and the dossier says so: nothing says that it can run alone.
5. The unchanged base goes through the same steps, so that an image that cannot start alone is told apart from a change that broke it (CASE-20).

A whole stack declared by the description builds its own images and is not built twice.

## Consequences

- An application whose health check needs a database or a setting does not become healthy alone, base and change alike: **the start then proves nothing and is not held against the change**, which is judged by its build and its tests, and the hand-over says it (amended on 2026-12-27: it failed the step before, so that no change to the repository could pass; the runner gives a container no setting, and an agent was led to add a fallback secret to the image). A change that does not start while the default branch does still fails. Such a start is proved by the repository's own pipeline, when it has such a test, and by the reading of production; declaring the application `full-stack` proves it in staging.
- A `Dockerfile` that is not at the root is not seen.
- Checked on the staging machine against a real repository: the unchanged base and a newer base image become healthy, an image made to listen on another port does not and fails the step (while the default branch's image becomes healthy).
