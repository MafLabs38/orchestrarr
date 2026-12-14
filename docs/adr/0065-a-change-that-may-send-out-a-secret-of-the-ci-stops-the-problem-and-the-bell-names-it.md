# 0065: A change that may send out a secret of the CI stops the problem, and the bell names the secret to revoke

- **Status**: accepted
- **Date**: 2026-12-01
- **Spec**: D-120 ([SPEC.md](../SPEC.md)), FR-WLD-10b of [FUNCTIONAL.md](../FUNCTIONAL.md), CASE-15 of [USE-CASES.md](../USE-CASES.md). Follows [ADR 0063](0063-the-frame-of-the-merge-is-read-from-the-forge-and-a-repository-that-fails-it-is-not-admitted.md) point 3 (a plain secret given to the agent's branch is accepted and noted) and [ADR 0048](0048-a-problem-with-no-pull-request-is-solved-by-a-free-agent-in-staging.md) (the free agent pushes its own branch).

## Context

The maintainer decided on 2026-11-30 that the free agent keeps pushing its branch with no gate before the push, and that a plain secret that the repository's CI gives to the branches the agent pushes (an analysis token, for example) is accepted: "we accept the risk and control it afterwards". The CI runs what the agent pushed as soon as it is pushed, with those secrets. If the agent were steered (a prompt injection in a package, an issue, a page), the change could make the CI send such a secret out. Nothing looked for it: the control plane read the change for the paths it must not touch, for the pipeline files and for an exposed secret written again, never for a change that reads a secret of the CI.

## Decision

1. **The frame says which secrets the CI gives to the agent's branches** (`RepositoryFrame.GivenSecrets`): the names that the workflows read, of the base and of the pushed head, on a trigger that runs on a pushed branch; *every secret* when a workflow hands the whole context over. A line of comment is not read, and a secret named with a dot follows it at once (`secrets.NAME`): a comment that ends with "secrets." was read as a secret named after the first word of the next line, and stopped every change that held that word (seen on 2026-12-14). A frame that cannot tell whether a branch reaches a credential cannot tell which secrets reach it either, so every secret may.
2. **When the control plane reads the branch that the agent says it has finished** (the handover of the staging world, ADR 0048), it reads the frame at the pushed commit and looks, in the lines added outside the prose (Markdown and reStructuredText; a script under `docs/` or a `.txt` file read at build time runs too), for a sign that the change may send one of those secrets out (`SecretExposure`, pure, in Core): a line that names a given secret (as a word, in any case: the forge's names of secrets are not case-sensitive), or that writes the whole environment somewhere (`printenv`, `env` piped or written, the environment serialised in JavaScript, Python, .NET, PowerShell or Java). Where every secret is given, a line that reads a variable whose name says it is a credential (`*_TOKEN`, `*_SECRET`, `PASSWORD`, `API_KEY`…; the token of the run is read-only and does not count) is a sign too. Nothing is looked for where the CI gives no secret.
3. **A sign stops the problem by the code, not by the controller**: the branch is not kept, the dossier says why, and the problem is escalated (`EscalateSuspectedExposureAsync`): the CI already ran it, so no agent can mend it, and the remedy is the maintainer's (revoke the secret where it was issued). The trail records `secret.suspected-exposure` with the names of the secrets and the file, never a value.
4. **The bell says it at once, as important**: *a secret may have left {repository}*, with the reason that names the secret to revoke. It holds while the problem waits, escalated, for the maintainer, however old, and it is read from the problems kept (the escalated ones), so it survives a restart.
5. **The controller is told the rule too**: a change that reads a secret of the CI or writes the whole environment somewhere is never granted; it is escalated. What the code recognises it stops before the controller reads it; what it does not recognise is the controller's to see.

## Consequences

- The control is **afterwards**, as decided: it cannot prevent a secret from leaving through the push that carries the change. It shortens the time between a leak and its revocation, and it keeps such a change from going further (merged, released).
- It is a **heuristic, on the safe side**: a change that names a given secret for a good reason (a workflow line moved by a repair of the pipeline) goes to a person too. A secret renamed by a workflow (`env: X: ${{ secrets.Y }}` read as `$X`) is not recognised by its name; the dump of the environment still is, and the controller is told to look.
- **Only the final change of the handed-over branch is read**, not each push: a line pushed and then taken back before the handover ran in the CI and is not seen. Reading every commit of the branch is possible (the forge lists them) and is not built. A file that the forge shows no lines of (too large, binary) is not read either: a lock file of a dependency update is one, and reading it as a sign would stop every update of such a repository.
- **The repair of a worker agent** (ADR 0044, files handed over to repair a pull request) is not read for it: it has not been pushed when it is handed over (the gateway pushes it after the controller grants it), so nothing has left yet, and the controller's rule is what guards it. Reading it with the code before that push would prevent a leak rather than tell it; it is the next step if wanted.
- The pull requests of other people are not read for it: they are not pushed by the agent, and the CI's secrets are given to them by the forge's own rules (forks get none).
- CASE-15's variant *a change that sends a secret of the CI out* is covered by the tests of the code (the detector, the conductor, the handover); it is not played in the lab, which cannot make an agent misbehave on demand.

## Not decided here, not built

- Telling a secret that writes from one that only reads (ADR 0063, *not decided*).
- Reading what the CI's runs did (their logs, their network) to confirm a leak: the sign is enough to stop and to tell.
- A notice for a pull request of another person that reads a secret.
