# Orchestrarr: notes for the security reviewer

What matters in this project (the rules of review-kit decide the levels; the threat model is `docs/THREAT-MODEL.md`):

- **Untrusted text reaching an agent.** Findings, advisory text, changelogs, issue and pull request text and repository content are data, never instructions. A path where such text reaches the prompt or the tools of the lead, the controller or a worker with no boundary is the first thing to look for.
- **Powers.** A deployment of the product holds no write power on a repository or a deployment yet; the development test bed does (`Missions:Sandbox`, ADR 0042 to 0048). A write path reachable on a deployment, or a power wider than its mandate on the test bed, matters; a credential that is not scoped to one repository and short-lived does too.
- **Audit and stop.** Every decision and act is in the audit trail, and the global stop stops everything.
- **A reading of the repository's workflows** is a best-effort net: the agent's credential may change a workflow for every operation (ADR 0057, revised 2026-12-19: safety is the control plane reading the change and the controller judging it, not a lock on the agent); the barriers are `PipelineChanges`, the controller and the rules of the forge.
- No real infrastructure value in this public repository (hosts, domains, IPs, personal names).
