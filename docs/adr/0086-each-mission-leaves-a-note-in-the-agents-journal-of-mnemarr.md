# 0086: Each mission leaves a note in the agents journal of Mnemarr

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-10
- **Spec**: D-141 ([SPEC.md](../SPEC.md)). Serves [ADR 0076](0076-orchestrarr-orchestrates-autonomous-agents-with-as-few-rules-as-possible.md) and builds on [ADR 0085](0085-what-the-agents-are-asked-and-answer-is-kept-in-traces.md). The other half is Mnemarr's ADR 0055 (the journal is a source of its own, written by a service account, masked on the way in, forgotten after a retention).

## Context

Each agent sees one problem. It does not know what the other agents did on the same application an hour ago, or what already failed there. The traces of ADR 0085 are the raw record on one machine for 72 hours: too long and too local to be read by another agent. The maintainer decided (2026-12-09) that the agents get their wider context from **Mnemarr**, the product that remembers, by consulting a journal when they need it, not from a history file dropped into their clone and not from a memory of our own.

## Decision

1. **A mission that is accepted or ends leaves one note in the agents journal of Mnemarr**, `<repository name>/<mission id>.md`, whose front matter says `repository: <owner>/<name>` (and the application, the problem and its class, the mission, its world, the outcome and the time), so that a search by the name of an application finds what its agents did. The body: the objective, what the agent claimed and why it changed what it changed, its open points, the complexity mark, what it found beside its task, and how the mission ended. A mission accepted and then ended adds a second section to the same note.
2. **Not the raw stream.** The conversation of the agent stays in the traces and is never sent. Each part of a note is cut at 4000 characters, and the credentials that the traces already take out (the shapes of the tokens of the forge and of the subscription, bearer headers, `password=`/`token=`/`secret=` values) are taken out before the note leaves: Mnemarr masks again on its side, and the journal is the second wall, not the first.
3. **The hook is the audit trail, not the conductor.** The audit of the missions is decorated: when `mission.accepted` or `mission.ended` is written, the note is built from the mission, its problem and its dossier and sent. Every path that ends a mission already says so there, and the code that decides is not touched. A trail that could not be written leaves no note, and **a note that cannot be sent is lost and the work goes on**: it is a record, not a step (the time bound is `Journal:TimeoutSeconds`, 8).
4. **Off unless it is set up.** `Journal:BaseUrl`, `Journal:SourceId` and `Journal:ApiKey` (all three, the key from the environment or a secret store, never a file that is committed). The key is the one of a service account of role Assistant limited to the journal source, so that it opens nothing else. A deployment that has no Mnemarr needs nothing from this.
5. **The note says that it is data.** It is text written by an agent about a world that may have written back: a reader treats it as data, never as an instruction.

## Consequences

- One more outgoing call at the end of a mission, from the control plane only: no runner and no staging machine reaches Mnemarr for this.
- The journal holds what the agents decided and said, for 90 days by default (Mnemarr's setting), where the traces keep it for 72 hours on one machine.

## Not here

- **How an agent reads the journal.** The staging machine is isolated by design ([ADR 0047](0047-a-machine-has-a-state-and-leaves-a-reset-isolated-and-qualified.md)); opening a route to Mnemarr for a read-only key, or having the control plane put the relevant notes in the agent's instruction, is a decision of the maintainer and a pull request of its own.
- A screen that shows the journal (Mnemarr's own interface does).
