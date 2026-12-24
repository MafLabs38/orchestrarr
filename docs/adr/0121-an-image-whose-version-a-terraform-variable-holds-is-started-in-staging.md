# 0121: An image whose version a Terraform variable holds is started in staging

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-12-24
- **Spec**: D-177 ([SPEC.md](../SPEC.md)). Completes [ADR 0119](0119-where-the-merge-is-the-release-the-release-world-merges-and-reads-production.md).

## Context

The runner of staging starts by itself the images that a change writes, so that "the image starts" is its evidence and not the word of whoever wrote the change (ADR 0119). It finds them on the added lines of the diff, with the readers of the scope: a line is an image when it holds the name and the version together.

A first lot on a repository of applications that somebody else makes, described in Terraform, wrote nine versions and none was started. There the name of an image is on one line (`image = "example/browser"`), the version is a variable beside it (`tag = var.image_tags.browser`), and the value is the default of that variable, in another file. No line holds the image whole, so the runner saw no image, and the pull request said "proved in staging" on the pipeline of the repository alone.

## Decision

1. **The runner also reads the Terraform files of the two ends of the change** (the commit before and the commit after), as text, folder by folder: an image is a name with a version that the default of a variable gives, written as `image` beside `tag = var.<name>[.<key>]` in the same block, or as `"<name>:${var.<name>[.<key>]}"`.
2. **The images that only the end after has are the ones the change writes.** They are started like the others (alone, with no setting, seen still running, within the time of one step and the bound of images), and each one seen running is the same evidence.
3. **Nothing is evaluated.** The files are never handed to Terraform; a version that no default gives, or that is not the grammar of a version, is not an image and nothing is started for it.
4. **The control plane's strict reading does not change** (ADR 0119 point 3): a change of versions through a variable is not read there as a change of versions only, so such a repository does not take the way where the merge is the release. What merges and deploys it is another decision.

## Consequences

- An image that needs a setting to stay up (a tunnel that wants its credentials, a tool that ends at once) is said "did not start and stay up alone", as before: it is a fact for the controller and the reader of the pull request, not a stop.
- Other ways of writing a version apart from its image (a local value) are not read: nothing is started for them, as today. A file of variables (`terraform.tfvars`, `*.auto.tfvars`, committed or not) is not read either: where one replaces a default, what is started is the default, and the evidence names that image.
- The files of one folder are read together and never with those of another: a variable is of its module. An end of the change that cannot be read whole (a failure, files past the bound) says nothing: no image of Terraform is started then, and the report says so.
