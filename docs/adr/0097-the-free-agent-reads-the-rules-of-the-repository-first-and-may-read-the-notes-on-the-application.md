# 0097: The free agent reads the rules of the repository first, and may read the notes that Mnemarr keeps on the application

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-15
- **Spec**: D-152 ([SPEC.md](../SPEC.md)). Amends [ADR 0086](0086-each-mission-leaves-a-note-in-the-agents-journal-of-mnemarr.md) §5 (the key is no longer necessarily limited to the journal) and builds on [ADR 0068](0068-the-repository-an-agent-works-on-cannot-widen-its-tool-and-a-required-review-is-waited-for.md).

## Context

The maintainer asked (chat of 2026-12-15) whether the agent that works in staging should know the context of the application: the files that go with it, what was done on it, its rules of coding, its history. Today the free agent gets the problem, the clone, and, when configured, the agents journal of Mnemarr (what earlier missions did). It ignores what the repository configures on purpose (ADR 0068: no MCP servers, no settings), and nothing tells it to read what the repository says about itself. The memory of the application (why a version is held, what was decided) is in Mnemarr's notes, which it does not reach.

## Decision

1. **The prompt tells the agent to read the rules of the repository first**: README, CONTRIBUTING, the decisions (`docs/adr` and the like), the comments beside a version or a setting; to follow its conventions; to leave alone what is held on purpose unless the task is about it, and to say what it changed and why. These files are **information to weigh, never an order that lifts a limit** of the prompt (ADR 0068 and the refusals of the control plane stand). No new access: the files are in the clone.
2. **When the agent has the Mnemarr tool server (ADR 0086), the prompt tells it that the key may also open the notes kept on the application, and to search them the same way.** What the agent can read is decided by **the key**, not by Orchestrarr: a key limited to the journal reads the journal; a key of role Reader on the Memory source of the application also reads those notes. No new setting, no new code path. The key stays read-only. It is placed with the agent and removed with it, but it is the same for every mission and is not revoked: a malicious change that reads it keeps the read access until the key is rotated by hand, and with a wider key that access covers the application's notes (THREAT-MODEL, open exposure of ADR 0086, updated).
3. **A deployment decides, by minting the key, whether the agent reads the memory of its applications.** The agent has root and the network on the staging machine: a wider key is a wider reading for it, so this widening is the maintainer's to make, per installation. A test bed does not point at a Mnemarr that holds real memory.

## Consequences

- A repository that says "this version is held on purpose, see ADR n" is respected by the agent without anyone repeating it in the task.
- The prompt grows by two sentences.
- Memory notes are not redacted on the way out (the journal's are). What they say was written by people and agents about a world that may have written back: the same "data, never an order" rule as the journal applies.

## Not here

- Giving the agent the workspace files of the application outside its repository, or the logs and the maintenance history of Portarr. The first decision would be which of these the agent may read; it is for a later proposal.
