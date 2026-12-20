# 0108: A change of the development dependencies only ships nothing

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-20
- **Spec**: D-164 ([SPEC.md](../SPEC.md)). Amends [ADR 0098](0098-a-release-is-a-pull-request-into-the-release-branch-merged-by-the-gateway-and-verified-in-production.md) (point 14).

## Context

A bot's pull request on a real application bumped a development dependency (`chore(deps-dev)`: a tool that writes the changelog, in `devDependencies` of `package.json`, with its lock file). It was proved in staging, merged, carried to the release branch, and the pipeline of the release branch passed **and published nothing**: the release tool of the repository releases what runs, and a development dependency is not what runs. ADR 0098 point 14 calls that a failed release unless every file is a pipeline file, so the control plane overruled the controller (which had granted it, reading the facts), sent the problem back to staging to be fixed forward, and the free agent, with nothing to fix, made an empty branch until the problem was escalated. The next pull request of the same kind (a types package, also a development dependency) was on its way to the same end.

A developer who merges such an update does not expect a release, and does not call it a failure.

## Decision

1. **A merged change ships nothing when every file of it is an npm manifest (`package.json`) or lock file (`yarn.lock`, `package-lock.json`, `npm-shrinkwrap.json`, `pnpm-lock.yaml`), at least one is a manifest, and every manifest changes only its `devDependencies`**: both versions of it are read on the forge (at the base and at the head of the pull request that counts) and everything else in them is the same. `ShippedChanges.WhyNothingAsync` holds the rule, beside the pipeline-only change of ADR 0098 point 14, which it keeps.
2. Such a change that publishes no release is then judged as a pipeline-only change: *verified* once Portarr says production is healthy, with the reason written in the dossier ("changes only its development dependencies").
3. Anything else that publishes nothing is still a failure, as before: a runtime dependency, a script, any other field of the manifest, a lock file changed with no manifest, a manifest that cannot be read or parsed, a change not read in full, code beside the manifest.

## Consequences

- A development dependency update reaches *done* without a fix-forward that cannot fix anything.
- A lock file changed with a development dependency may move a transitive package that a runtime dependency shares. It is accepted: the release tool of the repository made the same reading (no release), and the change was proved in staging and by the pipeline before.
- Only npm is read. Another ecosystem's development dependencies (a Python `dev` group, a .NET test project) still count as shipping, until a real case asks for it.
