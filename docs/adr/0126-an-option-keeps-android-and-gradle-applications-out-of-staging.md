# 0126: An option keeps Android and Gradle applications out of staging

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-29
- **Spec**: D-182 ([SPEC.md](../SPEC.md)). Completes [ADR 0023](0023-options-lower-security-only-where-the-host-allows-it-and-the-executor-keeps-its-own-say.md).

## Context

A staging machine of modest compute cannot compile an Android application with Gradle in a reasonable time: a lot takes more than an hour, and the machine that runs the repository's pipeline can stall. The maintainer decided on 2026-12-29 that such applications are not processed on the staging environments for now, by an option that can be turned off again when the machines can compile them.

## Decision

1. **One option**, `staging.refuse-android-builds`, on the screen of options, **off by default**. It lowers no security: whoever may manage the options turns it either way, on any host, with no password, and the change is traced.
2. **What it keeps out**: a repository that the description says is built for Android (`platform: android` on one of its applications), or whose default branch holds a Gradle build file (`build.gradle`, `build.gradle.kts`, `settings.gradle`, `settings.gradle.kts`, anywhere in its tree). The description covers what has no such file (an application whose Android project is generated at build time); the tree covers what the description does not say.
3. **Where it applies**, where the missions run (the development test bed): a row of such a repository has no action, with the reason, so it cannot be validated; and no problem of such a repository starts, a problem that already waited in the line included.
4. **Nothing is kept out on a guess.** A tree that cannot be read (the forge does not answer, or cuts the tree short with no Gradle file in what it gave) keeps what was read of it before, if anything, and is read again a minute later: a fault of the forge never puts a validated problem aside. A store of options that cannot be read is read as the default, off.
5. **All its rows**, not only those that compile: the lot is the whole application, and staging proves a change by building the repository.

## Alternatives

- **A setting of each application in the description**: the maintainer would have to write it, and to remove it again, for each one; the reason is the staging machine, not the application.
- **A staging machine chosen by application** (a stronger one for these): the right answer once there is such a machine; there is none today.

## Consequences

- While the option is on, these applications get no update, **an alert or an exposed secret included**: their rows say why, and they are the maintainer's to treat by hand.
- The pipelines of those repositories still run by themselves (a bot's pull request starts them): the option is about what Orchestrarr starts.
