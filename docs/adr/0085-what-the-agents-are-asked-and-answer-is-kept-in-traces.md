# 0085: What the agents are asked and answer is kept in traces

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-08
- **Spec**: D-140 ([SPEC.md](../SPEC.md)). Serves [ADR 0076](0076-orchestrarr-orchestrates-autonomous-agents-with-as-few-rules-as-possible.md): an agent that is free to iterate is judged by what it did, so what it did must be readable afterwards.

## Context

A replay of the twenty cases (2026-12-08) failed eleven times, and for four of them nothing said why. The runner kept only the last five lines of what the free agent printed; the control plane kept the controller's reason cut to one line; the commands of a proof were reduced to an exit code and a hash. Whether the agent forgot to start a service, started it and lost it, or was refused for a reason that did not hold could not be read, so each failure meant a new replay of ten minutes.

## Decision

1. **A trace is part of the product, on by default.** `Traces:Enabled` (default on), `Traces:Directory` (default: `traces` beside the database of the control plane, in the volume that is kept; on a runner, `orchestrarr/traces` in the local application data of its user; never a temporary folder), `Traces:RetentionHours` (72), `Traces:MaxMegabytes` (500) and `Traces:MaxFileMegabytes` (20). One text file for each subject, in a folder of the day, readable by its owner only. Old traces are removed at the next write, then the oldest until the folder is within its size; only the `.log` files in the folders of the days that the log made are touched, so a folder that is shared with other files keeps them; a file that is full says so and stops growing.
2. **The control plane keeps every run of the controller and of the lead**: the model, the time, the whole system prompt, the whole prompt (the facts, the dossier, the instruction) and the whole answer, in the trace of the mission, `<World>-<mission id>.log` (controller), or of the repository and kind of the problem, `<owner>-<repository>-<kind>.log` (lead). The reason of a decision is read there, whole.
3. **The runner keeps every command it runs** (`TracingShell`, around the one shell of the runner): the command, how it ended, how long it took, and everything it printed, in the trace of the mission it belongs to (the world and the identifier of the mission, carried by the work, so that missions side by side keep apart), with the progress lines of the mission beside them. What is written to the input of a program (a secret) is never kept.
4. **The free agent is asked for its whole conversation** (`--output-format stream-json --verbose`). `AgentStream` reads it twice: the final answer, which is what the runner used to read, and a transcript of every message, thought, command and result (each cut at 4000 characters, with its length).
5. **Credentials are taken out before anything is written**: the shapes of the tokens of the forge and of the subscription, bearer headers and `password=`/`token=`/`secret=` values are replaced, whoever wrote them. The trace is bounded in age and size because it is more than a log: it holds the prompts, the code the agent read and what it printed.
6. **A trace that cannot be written is lost and the work goes on.** It is a record, not a step.

## Consequences

- A failed case is read from its trace, not replayed. The traces of a runner and of the development sandbox are in `~/.local/share/orchestrarr/traces/<day>/` (`controller`, `lead`, `shell`, `agent` and `progress` blocks, one file for each mission and each decision).
- What the agent reasoned and did is visible to whoever can read the machine: the folder is the owner's only, the retention is short, and it is not sent anywhere.
- The runner's output cap goes from 200 thousand to 4 million characters: a conversation is long.
- Not here: a screen that shows the traces (the files are read on the machine; a screen is a product choice for later), and shipping traces to another place.
