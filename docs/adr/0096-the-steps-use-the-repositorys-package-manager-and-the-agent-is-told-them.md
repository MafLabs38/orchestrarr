# 0096: The steps use the repository's package manager, and the agent is told them

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-14
- **Spec**: D-151 ([SPEC.md](../SPEC.md)). Narrows [ADR 0079](0079-what-an-agent-finds-beside-its-task-is-written-down-and-told-never-acted-on.md) for one case.

## Context

A real application whose default branch no longer built could not be repaired, whatever the agent did:

- its Node steps were run with npm while it uses yarn: npm refuses a dependency tree that yarn accepts, so the untouched branch failed them;
- the agent was told neither the command that would prove its branch nor that the branch already failed it, and its frame tells it to stay within its task: it left the build error as unrelated;
- only the last lines of a failed step were kept, which for an image build hold no error.

## Decision

1. **A Node repository is installed with the package manager of its lock file** (`yarn.lock`, `pnpm-lock.yaml`, else npm).
2. **A free agent is told the command that proves its branch.**
3. **When the default branch already fails that command, mending it is part of the agent's work**, even beyond what its task names. This is the one exception to ADR 0079: without it no branch can be accepted. Everything else found beside the task is still written down and not acted on. It applies to a problem with no pull request; a pull request that did not pass is already worked until it passes.
4. **The lines of a failed step that name an error are kept**, with the last ones.
5. **A Node repository is proved on the version of node that it asks for** (added 2026-12-19): the pin of its `.nvmrc` or `.node-version` as it is; else the first major version of the `node` of its package file (its engines, or its volta pin), never below 22, the version every repository was proved on before (a floor such as `>=18` would prove it on a node that its tools no longer run on); 22 when it names none. Only digits reach the name of the image. Corepack is installed first when the image has none (node 25 and later no longer ship it). Found on a real update: a library that needs node 26 raised the repository to it, and a proof fixed on node 22 failed it whatever the agent did.

## Consequences

The change that answers one problem can carry the repair of another. The pull request shows both, the controller reads the whole change, and the maintainer merges it.
