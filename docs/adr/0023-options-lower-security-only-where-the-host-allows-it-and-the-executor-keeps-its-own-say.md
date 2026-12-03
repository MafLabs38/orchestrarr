# 0023 — Options that lower security exist for development, only where the host allows it, and the executor keeps its own say

- **Status**: superseded on 2026-12-03 (the approval by code, the batch queue and the runs were removed, [ADR 0038](0038-what-the-first-design-built-and-this-supersedes.md)); was: proposed (asked for by the maintainer on 2026-11-10; accepted when the pull request that builds it is merged). *Amended on 2026-11-11: point 5 now allows a validation or a repair that changes nothing outside its sandbox, see [ADR 0024](0024-a-pull-request-is-validated-for-real-and-an-agent-may-try-to-repair-it-on-paper.md).*
- **Date**: 2026-11-10
- **Spec**: D-71 (refines D-65 and ADR 0017 for development)
- **Naming**: since [ADR 0026](0026-the-process-that-takes-approved-tasks-is-the-orchestrarr-runner.md) the "executor" of this decision is the Orchestrarr Runner.

## Context

The authenticator code of ADR 0017 is checked by the executor and cannot be skipped. That is the point, and it makes development and tests hard: nobody can try the screens (the table, the batches) without an authenticator enrolled in a terminal. The maintainer asked for an **options** screen where such things can be switched for development and tests, with the code as the first of them, and asked that the switch cannot be bypassed once the code is on.

An option that can be turned off from a screen is a hole by construction: a stolen session, a mistake or a taken-over control plane would use it. The design is therefore about **where the decision to relax is taken**, not about the switch.

## Decision

1. **A screen of options and an API for them** (`GET /api/v1/options`, `PUT /api/v1/options/{id}`). Everybody who signs in reads them. Changing one needs the permission `options.manage` (the `Admin` role).
2. **The host decides whether security may be lowered at all, when it starts.** `Options:AllowRelaxingSecurity` is `false` by default, is read once, and nothing the screen does can change it. The host **refuses to start with it on in any environment but Development and Testing** (an allow-list: Staging or a custom name is refused like Production). With it off, an option that lowers security cannot be turned off from the screen, whoever asks, and the value stored for it is not even read (a value written by other means changes nothing). An unreadable store reads as the safe value.
3. **Turning one off needs the password of the administrator again**, is traced **before** it is made (a relaxation nobody can see is not made) as `option.changed`, and turning it on needs nothing. A banner on every screen says when the code is off.
4. **`Tasks:RequireSecondFactor=false` in the configuration still fixes the option off** and the screen cannot change it in either direction (it is refused in Production as before).
5. **The executor keeps its own say.** The control plane cannot tell the executor to skip the code (a taken-over control plane would then cancel the protection of ADR 0017). The executor has its own setting, `Executor:RequireSecondFactor` (true by default), set by whoever runs it. It can be false **only if every runner changes nothing outside its own sandbox**: a dry run, the validation of a pull request, or the repair of one (an agent in a container, ADR 0024), none of which writes to a repository. It also refuses to start without the code unless `DOTNET_ENVIRONMENT` (or, when unset, `ASPNETCORE_ENVIRONMENT`) is `Development` or `Testing`. The executor refuses to start otherwise (a runner is taken for one that changes things unless it says otherwise). A runner that merges, pushes or opens a pull request is never one of them. The repair of ADR 0024 is counted as one, with a credential and open egress that are the maintainer's to accept (review decision R-39-1). *Amended on 2026-11-11 at the maintainer's request, so that the validation can be tried in the sandbox without a code at each click.* The executor reports the setting in its hello and the status screen shows it. Both sides therefore have to be relaxed to approve without a code; one side alone produces a visible refusal in the run, not a silent bypass.

## Consequences

- Development gets a switch that production cannot have: the host that runs in Production cannot even be started with the leave, and an executor with a runner that writes (merge, push, pull request) cannot start without checking the code.
- The first runner that writes is the moment the setting stops being usable on an executor: that follows from the rule, and needs no new code then. The validation of a pull request does not write, and does not end it.
- The option is the first of a set; others (for example sample data, or a verbose trace) join the same screen with their own rules.
- The password is asked on the turn-off only; a stolen cookie of an administrator on a host that allows relaxing can still turn the code off if the thief also knows the password. The leave of the host is the real barrier, and a host that gives it is a development host.
