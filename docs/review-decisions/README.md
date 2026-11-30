# Review decisions

> What was decided about the findings of the review agents, so that a finding already answered is not raised again, and so that the maintainer sees every serious finding that is not fixed. From `MafLabs38/review-kit`: [ADR 0064](../adr/0064-the-review-agents-come-from-review-kit-and-follow-its-rules.md), [ADR 0022](../adr/0022-review-findings-are-answered-in-a-register-the-agents-read.md).

The review agents are made to find defects, so they always find some. This register is how their advice is **taken without being followed blindly**: each finding gets an answer, written once, and the agents read the answers.

## Three levels, two rounds

The agents follow the rules of review-kit (`rules/review-rules.md`): three levels, at most five findings, a scenario they tried to refute for anything blocking. The author follows the `review-triage` skill: two rounds, then stop.

| Level | Answer | Who decides |
|---|---|---|
| **blocking** | fixed; declined or deferred only with the maintainer's answer (a comment on the pull request, linked as `Approved`) | **The maintainer**, for an unfixed one |
| **to-fix** | fixed, or declined or deferred with its reason in one line | The author |
| **nit** | taken or ignored; no entry needed | The author |

The registers written before 2026-11-30 use the older scales (blocker, critical, high, major are read as blocking; medium, minor, low as to-fix); the checker still reads them.

## One file per pull request

`docs/review-decisions/<pr number>.md`, one entry per finding, in this exact shape (the CI reads it):

```markdown
## R-44-3 | security | high | declined

- **Finding**: what the agent said, in one line.
- **Where**: the file, or the component.
- **Reason**: why it is declined or deferred; for a fix, optional.
- **Approved**: https://github.com/<owner>/<repo>/pull/44#issuecomment-123456789
```

The heading is `R-<pr>-<n> | <agent> | <level> | <decision>`: the source is `test`, `quality`, `security`, `architecture`, `spec`, `codeql` or `sonar`, the level `blocking` or `to-fix` (the older blocker, critical, high, major, medium, minor, low are still read), the decision `fixed`, `declined` or `deferred`. `Approved` is required, and only then, for a serious finding that is not fixed.

## What enforces it

- **The agents read this folder** (their rules say so) and do not raise again a finding that an entry already answers, unless the code changed so that the reason no longer holds. A blocking entry that waits for the maintainer is listed once, not raised again.
- **The `review-decisions` job** (`.github/workflows/review-decisions.yml`, which runs the checker of review-kit at the commit it pins) fails a pull request that adds or changes an entry which is blocking, not fixed, and without the link of a comment by an approver in this repository. The list of approvers (`.github/review-approvers`) is read **from the base branch**: a pull request cannot approve itself.
- This README, the approvers, the two workflows of the review, `.claude/` and `docs/THREAT-MODEL.md` are in the maintainer's tier (list them in `.github/CODEOWNERS` and in the project's rule on files the coding agent does not merge): the author of a pull request does not edit the rules that judge it.

## What the author does

The `review-triage` skill of review-kit: two rounds, then stop.

1. Read the reports on the head commit; check each finding in the code, and rate it yourself.
2. Write an entry for each finding that is not a nit. Fix what is blocking, and what is to fix when it is right and cheap.
3. For a blocking finding that you would not fix: tell the maintainer in plain words (the problem, what it changes for them, what you propose, what fixing it costs). When they answer in the chat, write the comment on the pull request that quotes their answer, and link it in `Approved`.
4. Summarise in the *Review* section of the pull request, pointing to the file.
