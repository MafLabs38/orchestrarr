# 0091: The table judges nothing that an agent can judge

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-13
- **Spec**: D-146 ([SPEC.md](../SPEC.md)). Applies [ADR 0076](0076-orchestrarr-orchestrates-autonomous-agents-with-as-few-rules-as-possible.md). Supersedes in part [ADR 0027](0027-the-table-shows-what-can-be-decided-by-application-and-keeps-what-was-decided.md) §3 (Node, platform images, major images), [ADR 0028](0028-the-description-is-the-perimeter-and-the-version-lives-in-the-code.md) §4 (the guards of an image row), [ADR 0051](0051-an-image-problem-is-solved-like-a-dependency-alert-by-a-free-agent-in-staging.md) (the platform check).

## Context

Seven rules of the table refused a row before any agent saw it: a runtime moved to an odd version, an image that runs in the namespace of the platform, a major version of an image, a line rewritten by an automation, a version in the code that differs from the one that runs, a pin by digest, an image that runs in several environments. They were written when Orchestrarr could only merge a bot's pull request, and were not taken out when an agent could investigate and repair. Each is a judgement that an agent can make from what it sees. The maintainer, 2026-12-13: never write a rule that the agent can carry out itself.

## Decision

1. **The seven reasons are removed.** A row of an image stops only when there is nothing to change (written nowhere in the code that was read, or the code could not be read). A bot's pull request is offered whatever version it names.
2. **The settings `Relevance:PlatformNamespaces` and `Relevance:EvenMajorOnlyPackages` are removed.** A value that is still set is ignored.
3. **What was read is given as a fact**: each place of the image with its line, its environment, a pin by digest and the automation that rewrites it, and the environments when the image runs in several. The maintainer reads the same facts where the row says where the version is written.
4. **Two sentences to the agents, which loosen rather than constrain.** The version a problem names is the newest that exists, not necessarily the one to run: the agents choose, and the controller accepts a lower one with its reason. An image that runs in several environments is changed in pre-production first (the maintainer's choice, 2026-12-13); the controller reads which environment that is from the names and the files, and escalates only when nothing tells it.

5. **A judgement must be able to act.** What the lead concluded when it read the problem is given, as data, to the controller of the staging world. A change that the controller sends back with remarks is worked by the free agent even when its steps pass; until now it was proved again as it was, so the remarks had no effect. The send-backs of a mission stay bounded as before: three at most by default (`Missions:MaxSendBacksPerMission`), and never more than its budget of attempts allows. Found on the test bed the day the rules were removed: the lead had written that Node 25 is not a release to run, the bot's pull request passed its tests, and it was merged and deployed.

6. **The controller reads the lines of a bot's pull request** in the staging world, against the default branch, as it reads the change of an agent: a title can say a version that the change no longer writes.
7. **A plan that aims further than the powers reach is cut there, not refused** (the maintainer, 2026-12-13). Cutting only stops the work earlier, and the audit trail says that it happened; a plan that does not start in the first world is still refused. Supersedes that refusal of [ADR 0046](0046-a-lead-agent-thinks-and-workers-act-on-one-world-with-one-instruction.md).
8. **Both agents are told the day**, and the controller's sentence that granted a newer version of the same image as soon as it built, started and passed is taken out: whether a release is still maintained depends on the date, and which version is run is the controller's to judge.

## What was measured

The same request of the test bed (a bot's pull request from Node 14 to Node 25, every step passing, nothing said of long-term releases), replayed on 2026-12-13: the controller on the small model granted it 4 times out of 4, on the middle model it sent it back 4 times out of 4, naming a long-term line; the lead named the problem 0 times out of 3 and 3 times out of 3. **Removing a rule asks of the agent that judges that it can.** Which model judges is the setting `Agents:ControllerModel`, the maintainer's to choose.

## Consequences

- Nothing changes in what protects something outside staging: the maintainer ticks the row, the change is proved in staging, the controller judges it, a repository where a merge may deploy (a line that Flux rewrites in it among the signals) is proved and not merged.
- "Pre-production first" is an instruction to the agents and a check of the controller, not a rule of the code; chaining the environments one after the other is not built.
- A row may come back: when an agent takes the long-term version below the newest one, the source of findings still reports the newest. The maintainer can set the row aside; telling which versions are worth proposing belongs to the source.
- An agent may conclude that there is nothing to change (an image that the platform ships). It says so, and the row is not solved by a rule pretending to know.
