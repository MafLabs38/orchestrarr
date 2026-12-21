# 0108: A change of the development dependencies only ships nothing

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-20
- **Spec**: D-164 ([SPEC.md](../SPEC.md)). Amends [ADR 0098](0098-a-release-is-a-pull-request-into-the-release-branch-merged-by-the-gateway-and-verified-in-production.md) (point 14).

## Context

A bot's pull request on a real application bumped a development dependency (`chore(deps-dev)`: a tool that writes the changelog, in `devDependencies` of `package.json`, with its lock file). It was proved in staging, merged, carried to the release branch, and the pipeline of the release branch passed **and published nothing**: the release tool of the repository releases what runs, and a development dependency is not what runs. ADR 0098 point 14 calls that a failed release unless every file is a pipeline file, so the control plane overruled the controller (which had granted it, reading the facts), sent the problem back to staging to be fixed forward, and the free agent, with nothing to fix, made an empty branch until the problem was escalated. The next pull request of the same kind (a types package, also a development dependency) was on its way to the same end.

A developer who merges such an update does not expect a release, and does not call it a failure.

## Decision

1. **A merged change ships nothing when it is an ordinary update (not a fix of a vulnerability), every file of it is an npm manifest (`package.json`) or lock file (`yarn.lock`, `package-lock.json`, `npm-shrinkwrap.json`, `pnpm-lock.yaml`) in the folder of a manifest that the change carries, and every manifest changes only its `devDependencies`**: both versions of it are read on the forge (at the base and at the head of the pull request that counts) and everything else in them is the same; a manifest with a key written twice is not read. `ShippedChanges.WhyNothingAsync` holds the rule, beside the pipeline-only change of ADR 0098 point 14, which it keeps.
2. **Only a plain dependency update may ship nothing through its development dependencies.** Any other kind of problem (an alert, a failing pipeline, an image, a secret…), a dependency update that carries a severity, and a problem whose brief cannot be read must reach a release: for these, only a pipeline-only change ships nothing. A bundler (Vite, webpack) may put a development dependency into the code it ships: for a version bump that is accepted, for a vulnerability it is not. **Limit**: the forge does not say whether a bot's pull request is a security update (the row of an update carries no severity), so a bot's security update of a development dependency is judged as a plain update: its fix is on the integration branch and reaches production with the next release, not with this one.
3. Such a change that publishes no release is then judged as a pipeline-only change: *verified* once Portarr says production is healthy, with the reason written in the dossier ("changes only its development dependencies").
4. Anything else that publishes nothing is still a failure, as before: a runtime dependency, a script, `overrides`, the version or any other field of the manifest, a lock file with no manifest of the change beside it, a manifest that cannot be read or parsed, a change not read in full, code beside the manifest.
5. The paths of a pull request now hold **both names of a renamed file** (the GitHub reader adds `previous_filename`, as the reader of a comparison already did): a file renamed into a lock file or a pipeline file is still the file it was.
6. **Amended on 2026-12-21 (seen on the first lot of a real repository, [ADR 0109](0109-the-bot-pull-requests-of-one-repository-are-one-lot-done-as-one-change.md)): pipeline files beside such development dependencies also ship nothing.** A lot of bot updates puts a workflow bump and a development dependency in one pull request; neither ships alone, so the two together do not, and the pipeline of the release branch rightly publishes no release. The pipeline files are set aside and what is left must satisfy points 1 and 2 (a plain update, development dependencies only); the reason written in the dossier is "touches only its pipeline and its development dependencies". Anything else beside a pipeline file still ships, as before. Before this, such a lot was judged a failed release and sent back to staging to be fixed forward, where there was nothing to fix.

## Consequences

- A development dependency update reaches *done* without a fix-forward that cannot fix anything.
- A lock file changed with a development dependency may move a transitive package that a runtime dependency shares, and a bundler may ship part of a development dependency. For an ordinary update it is accepted: the release tool of the repository made the same reading (no release), the change was proved in staging and by the pipeline, and the next release carries it. A security fix is never judged this way (point 2).
- The paths of a pull request now hold both names of a renamed file for every reader (the controller's facts and the frame check as well as the release judgement): a file renamed out of a protected path now counts as touching it.
- The base of the comparison is the base of the pull request as the forge says it, not the first parent of the merge: a pull request behind its base mixes in other changes, which can only make it ship.
- Only npm is read. Another ecosystem's development dependencies (a Python `dev` group, a .NET test project) still count as shipping, until a real case asks for it.
