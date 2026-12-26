# 0124: A pipeline that is red before the merge goes back to staging

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-26
- **Spec**: D-180 ([SPEC.md](../SPEC.md)). Completes [ADR 0083](0083-a-conflict-goes-back-to-staging-where-the-agent-resolves-it.md) (what the Git world passes back to staging) and [ADR 0103](0103-a-red-pipeline-after-a-grant-is-run-again-once-then-its-failure-goes-to-the-agent.md) (what a worker is told of a red pipeline).

## Context

The first whole lot of a mobile application (2026-12-26, twelve pull requests of a bot, in a repository whose pipeline starts only on a pull request) was proved in staging in twenty-five minutes. The free agent pushed its branch; the runner of staging had nothing to build there, so the pipeline on the forge was the proof, and it could only start once the gateway had opened the pull request, in the Git world.

That pipeline ended red: the tool that the pipeline installs had moved since the repository was last touched and refused code that the agent's own version of the tool accepted. Then:

- the gateway refused the merge, as it must;
- the controller sent the mission back, three times, asking the worker to read the failing check and mend it;
- **the worker of the Git world is a runner with no agent and no tool to change code**: each time it asked for the same merge again and was refused again. The three attempts were used up in ninety seconds and the problem went to the maintainer, with nothing mended and no word of what had failed.

Where the pull request exists before the problem starts (a bot's own), the grant of staging already waits for its pipeline and sends the mission back with what failed (ADR 0103). A change that a free agent makes has no pull request until the Git world, so its first real pipeline is met where nobody can mend it.

## Decision

**A pull request whose pipeline ended red before the merge is the Git world's to pass on, like a conflict (ADR 0083): the problem goes back to the staging world, where the free agent mends the change, told what the pipeline said.**

1. **The code does it, not the controller.** When a mission of the Git world has handed over and the facts that the control plane reads itself say that the pipeline of the exact head is red, that its result is known and that nothing is merged, the conductor ends the Git mission and opens a mandate of staging for the same problem, under the same approval and the same budgets. The controller is not asked: there is nothing to judge, and a send-back in the Git world mends nothing.
2. **The next try is told what failed.** The control plane reads the failure on the forge with its own token (the jobs that failed, the last lines of their logs that speak of a failure, with the few lines just above the mark of an error: the cause is often said there in no word of failure, as when a tool says that a kit is missing and the step then ends), scrubs it of what is shaped like a credential, fences it as data, and writes it in the audit trail with the end of the Git mission, short enough for a line of the trail to keep it whole. The earlier tries of a problem are read from that trail by the next free agent and by the controller (ADR 0106): the agent does not need a credential that reads the pipeline. One job that failed makes a pipeline red while its other jobs still run, and the forge lists what failed only once the pipeline is over: the control plane waits for it, for the time allowed to a pipeline (`Missions:PipelineWaitMinutes`), and only then lets the problem go back without those words.
3. **Bounded by the loop**, like any return to staging: the mandates and the time of the problem (eight mandates by default, so four rounds of staging and Git at most). No controller judges between a red pipeline and the next round: a pipeline that stays red try after try, whatever the cause, ends with the maintainer when the loop is used up, with what was tried.
4. **An application with no staging world has no agent to mend the change**: the problem goes to the maintainer with that reason. The pull request stays open.
5. **Nothing else moves.** A pipeline that is not over is waited for as before; a pipeline that never starts is still said so (ADR 0123); a merge that turned the integration branch red is still fixed forward (ADR 0055); a red pipeline under a grant that waits is still run again once (ADR 0103).

## Consequences

- A red pipeline in the Git world costs a round in staging instead of the attempts of a mission that could do nothing with them.
- The failed jobs are not run again before the problem goes back: a failure that does not come from the change (a runner lost, a registry that did not answer, a secret that is missing) costs a round in staging each time, up to the bound of the loop. A free agent's next try works on a new branch, so it cannot ask for the same commit to be run again (ADR 0103, point 4). To be looked at again if a real lot meets it.
- **The pull request that the gateway opened for the change stays open** when the problem goes back, as for a conflict (ADR 0083): the next round works on a new branch and the gateway opens another pull request for it. Closing the one that was replaced is not built here; it is the next thing to build if real lots leave such pull requests behind.
- A problem that started from a pull request of its own (a bot's) goes back the same way, though its first pipeline is already met in staging (ADR 0103): the staging proves the pull request again, its grant waits for the pipeline, and the worker is told what failed there.
- A pull request that a person closed while its pipeline was red is not told apart: the problem goes back to staging all the same. A person who wants the work to stop holds the problem or stops it.
- What a pipeline printed enters the audit trail, cut and fenced. It is the output of a change that an agent made: it is data where it is shown, nothing in it can end its fence or pass for another line of the trail, and a value shaped like a credential is scrubbed before it is written and again before it reaches a prompt.

## Alternatives considered

- **Give the Git world an agent.** It would have the Git world's powers next to code it can change: more power where less is enough. Staging is where an agent works.
- **Let the controller choose to go back to staging.** It asked for the right thing three times; what was missing is a route, and a route on facts is the code's (ADR 0083 did the same for a conflict).
- **Make the free agent's branch start the pipeline before the pull request.** It depends on how each repository starts its workflows, which the product does not decide.
