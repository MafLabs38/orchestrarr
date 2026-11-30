# Orchestrarr: notes for the architecture reviewer

- **The constellation.** Portarr sees and describes, Mnemarr remembers, Orchestrarr acts. A change that observes the fleet itself, keeps a second inventory or stores long-term knowledge goes against ADR 0002 unless an ADR says otherwise.
- **The safety model.** No autonomy of decision, autonomy of execution (ADR 0001): nothing starts without an operator's approval, a power is per application and environment and off until enabled. The design is being restructured around missions, mandates and a controller agent (ADR 0038, `docs/FUNCTIONAL.md`): the typed-task path is not extended.
- **Layers.** Core knows no provider, no HTTP, no UI; sources, forges, agent runtimes and deployers are providers behind an interface. API first: the UI consumes the REST API.
- **Open questions** (`Q-xx` of `docs/SPEC.md`) are the maintainer's: a change that settles one silently is a question for them, not a defect to fix.
- **Product decisions** (what an operator must write, what is refused, the scope of a case): name them as questions for the maintainer.
