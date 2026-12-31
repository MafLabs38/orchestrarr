# ADR 0129: An application that is described wrong is set aside, and the rest is read

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Amends**: [ADR 0020](0020-applications-are-described-in-a-private-configuration-repository.md) ("a wrong file stops the host")

## Context

The description of the applications is one file that a GitOps controller applies. A single application written wrong (a field refused beside another) stopped the start of the control plane: it restarted in a loop for about twelve minutes, for every application, over one line of one repository. Nothing told the maintainer anywhere but the log of the container.

## Decision

1. **A file that cannot be read still stops the start** (not YAML or JSON, too big, aliases, a wrong environment or repository of the scope). There is nothing to keep from it.
2. **An application that is written wrong is set aside**, with the words the start would have stopped with. The others are read.
3. **Its repository is set aside with it, entirely.** What the entry declared (the release branch, the backup, the check after a deployment) is then unknown, and an unknown protection is never taken for none. Its rows are shown with no action and say why; no problem of it starts, one that waited in the line included; one that was already at work is refused at the gateway: no merge, no release, no permission to deploy. It does not go on by itself; it is validated again once the line is corrected. The repository is the one the id names (`repository:<owner>/<name>`), else the source.
4. **An application described twice** holds neither time, and both repositories are set aside.
5. **It is told where a repository that could not be read is told**: the status and the bell, by repository and reason.

## Consequences

- A mistake costs the repository it is written about, and is seen on the screens.
- An entry that names no repository and no source is only reported: nothing says what to set aside, and the application it described has no description, so nothing is offered for it.
- A staging proof already running for a repository that is set aside goes on, and its agent keeps the usual credential (ADR 0127): only the gateway's merge, release and deployment are refused.
