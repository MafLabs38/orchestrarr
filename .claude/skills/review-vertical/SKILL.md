---
name: review-vertical
description: Run the five review agents of review-kit (tests, quality, spec, security, architecture) on the current branch before opening or updating a vertical PR, then triage their findings with review-triage.
---

# Review a vertical before its PR

1. Base: `develop` (or the given base). Make sure the branch is committed and the full test suite is green (`dotnet test --solution Orchestrarr.slnx`, `yarn test` in `frontend/`).
2. Launch the five agents of review-kit, **two at a time**, each with the base and the branch name: `test-reviewer`, `quality-reviewer`, `spec-reviewer`, `security-reviewer`, `architecture-reviewer`. They are installed at the user level by review-kit (`scripts/install-local.sh`; ADR 0064): first check that `~/.claude/review-kit.version` is the version that `.github/workflows/ai-review.yml` pins, and install that version if not, so that the local round runs the rules of CI; follow its rules (three levels, at most five findings, a scenario they tried to refute for anything blocking) and read `docs/THREAT-MODEL.md` and `.claude/review/<agent>.md`.
3. **Triage** with the `review-triage` skill of review-kit: fix what is blocking, decide the rest yourself, two rounds at most; a blocking finding you would not fix goes to the maintainer in plain words. An architecture verdict of "no" is blocking.
4. Add a **Review** section to the PR description, with the entries of `docs/review-decisions/<pr>.md` for what is not a nit.
