# 0084: The policy refuses the pure cases and says the rest to the controller

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-08
- **Amends**: [ADR 0055](0055-the-flow-is-a-fab-lots-routes-machines-and-rules-that-keep-it-moving.md) and [ADR 0057](0057-the-control-plane-justifies-the-powers-on-a-pipeline.md) (what weakens a pipeline, which pipeline files are read, where dependencies may come from)
- **Spec**: D-139 ([SPEC.md](../SPEC.md)). Applies [ADR 0076](0076-orchestrarr-orchestrates-autonomous-agents-with-as-few-rules-as-possible.md) (plan of 2026-12-06, rows 16 and 17, and the integrity of the tests of the design), after the maintainer's agreement on the order of the verticals (2026-12-07).

## Context

The policy that reads a branch of the free agent (`ChangePolicy`) refused, by code, things that a developer does for good reasons: a step, a job, a trigger or a matrix taken out of a pipeline (a repair that merges two steps, a runtime that ends its life), an action replaced, any pipeline file that is not a GitHub workflow ("a person's decision"), and a dependency from any host that is not one of five public registries (no private registry, no mirror). Each refusal ends in a send-back or an escalation for something that the controller, who reads the lines with the problem in hand, can judge. And nothing told the controller that a change removed a test or skipped one.

## Decision

1. **The code refuses the pure cases, whatever the reason**: a step or a job that cannot fail (`continue-on-error`, `|| true`, `set +e`), a wider token, a trigger that runs with the base's credentials (`pull_request_target`), a shell of its own, a new read of a secret, a workflow that cannot be read, a pipeline file that is moved or taken away. They protect what is outside staging, or the proof itself. Pipeline files of other forges (GitLab, Jenkins, CircleCI…) are read for the lines they add by the same text net, instead of being "a person's decision".
2. **What a change takes out of a pipeline is a fact, not a refusal**: a step or a job removed, a step that runs only sometimes, a trigger removed or its filters changed, a job under another condition, a narrowed matrix, an action replaced by another. The control plane reads them as YAML (`WorkflowStructure.Observations`) and puts them in what the controller reads of the change, after the files: *Observed by the control plane (facts for you to weigh, nothing refused)*. The controller prompt is the second control, as before; it now knows that this list is where the structural changes are.
3. **The tests that a change removes or skips are a fact too** (`TestChanges`): a test file taken away, and the lines that every framework writes to leave a test out or run only one (`.skip(`, `.only(`, `xit(`, `@pytest.mark.skip`, `t.Skip(`, `[Fact(Skip = …)]`, `@Disabled`), in a file that looks like a test. Read on the forge's patch, never on a runner's word, in any language. The controller grants only when the reason is the problem and sends back or escalates a change that makes a failing test disappear. *(The plan proposed comparing the list of tests of the base and of the new tree by the runner; that needs a command per language and is not built: the patch says the same, for every language, from the forge.)*
4. **The registries are the maintainer's to declare**: `dependencies.registries` on `repository:<owner>/<name>` in the description is a list of host names (a private registry, a mirror), added to the public ones for the lock files and for the manifests (`--index-url`, a tarball address in `package.json`). A declared host is a registry, never a repository: `git+`, `file:`, `github:`, an editable install stay refused whatever the host. The files that say where dependencies come from (`.npmrc`, `pip.conf`, `NuGet.config`…) stay protected paths: a change does not point the install elsewhere, only the maintainer's description does.

## Consequences

- A repair of a pipeline that removes a step, narrows a matrix of a runtime that is out of life or replaces an action is no longer sent back by code; the controller judges it from the facts, as it already did for the intent.
- A repository whose dependencies come from a private registry can be maintained without the lock files being refused.
- A pipeline of another forge is repaired by the agent like a GitHub workflow, under the text net and the controller's reading.
- What stays out of this decision: the paths that the frame forbids (the floor), the protected paths, the registry-only principle, the push credential and the other guards that protect something outside staging.
