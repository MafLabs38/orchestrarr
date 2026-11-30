# Orchestrarr: notes for the quality reviewer

- The spec is `docs/FUNCTIONAL.md` (the reference), `docs/SPEC.md` (decisions `D-xx`, features `F-xx`) and the ADRs: code that contradicts one of them is what matters most.
- Backend: `TimeProvider` (never the wall clock), `CancellationToken` passed down, nullable annotations honoured; analyzers and `dotnet format` own the rest.
- Frontend: Portarr's `docs/DESIGN.md` rules (strict TypeScript, the query hooks, `translate()`, design tokens, a status never by colour alone). A screen that shows something that changes by itself is wired to the live WebSocket (rule 3 of `CLAUDE.md`).
- Rule 16 of `CLAUDE.md`: no screen, column or concept that nobody asked for.
