# 0060 — The forge is read sparingly: batched, conditional, budgeted, and told by its events

- **Status**: proposed (accepted when the pull request that carries it is merged)
- **Date**: 2026-11-29
- **Spec**: D-114 ([SPEC.md](../SPEC.md)). Asked by the maintainer on 2026-11-29, after the first rehearsal of the lab reached the rate limit of the forge: "optimise every call that can be optimised, batch as many calls as possible, and write an ADR: it is what limits us as soon as the load goes up". Webhooks included, at his request. Amends ADR 0005 (the pacing of the reads).

## Context

The first rehearsal of the lab (ten repositories of the test bed, about sixty open pull requests of bots) used up the 5000 calls an hour of the token in half an hour, and the table of the decisions stayed empty. What was measured:

- **The table re-read everything at every refresh.** One call for the list of the pull requests of a repository, then two or three for each pull request (its detail, its check runs, its commit status): about 250 calls for one read of the fleet, none of them conditional.
- **The reads waited in line.** The GitHub source held one lock for the whole forge, so the repositories were read one after the other (the parallelism of the catalog was useless), and a refresh threw away the read in progress and started again: under load the table never finished.
- **Nothing told the cost.** No reader knew what it spent, nor what was left; a refresh by a person, or a loop waiting for a pull request, spent from the same rate limit as a merge.

A rate limit is the token's, shared with every tool that uses it; GraphQL has a limit of its own, counted in points. An answer of 304 Not Modified to a conditional request is not counted against the rate limit.

## Decision

1. **One transport under every client of the forge** (`ForgeTransport`): the table, the reader of the code, the facts of a mission, the acts, the credentials of the free agent. It makes the calls cheap without the readers knowing:
   - **every read is a conditional request**: the last answer of an address is kept with its ETag, keyed by the address and a digest of the credential that asked (two credentials may see different things), bounded and in memory only; a 304 is answered with what was kept;
   - **the same read asked while it goes on is sent once**, and every caller gets the answer;
   - **a budget by priority, for each credential**: the rate limit that the forge reports is kept for the credential that asked (each token has its own), and a read is held back before it is sent when what is left is below the reserve of its priority (what only shows things keeps 20 %, the facts of a mission 5 % for the acts, `GitHub:DisplayReserve` and `MissionReserve`); **an act is never held back, nor merged with another read nor answered from a kept answer**: it reads what it has just written;
   - **every read is bounded**: in time (a read that hangs gives up its place at its deadline, whoever waits for it) and in size (an answer bigger than the bound is refused; what is kept is bounded by count and by bytes);
   - **every call is counted** by family of address and by how it ended (full, 304, failed), with what is left of each rate limit: `GET /api/v1/forge/usage` (the limits of the reading credentials only: an act's credential is short-lived and never held back, so its limit is not kept).
2. **Reads are batched where the forge allows it.** The table reads the pull requests of **ten repositories in one GraphQL query** (their mergeability and the checks of their head included), about 30 points, where REST took one call for the list and two or three per pull request. A repository whose list is not given whole (more than one page) or that the query could not read is read the REST way: what GraphQL does not say whole is never taken for whole.
3. **Reads do not wait in line nor start over.** One lock per repository, never one for the forge; the pull requests of one repository read a few at a time; a refresh that comes while the reading goes on joins it and asks for one more reading after it, instead of throwing it away.
4. **The forge tells, and is polled only as a safety net (webhooks).** The forge sends its events to `POST /api/v1/forge/events`. Core knows only that a repository changed or that work moved on it (`IForgeEvents`); the provider of the forge reads its own format. An event is taken only when its body is signed with the shared secret (`GitHub:WebhookSecret`, at least 32 characters, HMAC-SHA256 compared in constant time); a delivery without its identifier is refused, and one that comes again (by its identifier or by its body, which the identifier does not sign) is taken once; its body is bounded. It carries no order: it only says where to read again, and **what it reaches is sorted**: a pull request that moved, a suite of checks that finished or a final status reads that repository alone again in the table (the events of ten seconds gathered) and tells the screens; a push, a branch or tag created or deleted, or a run that finished only wakes the missions of that repository that wait for the retry delay, never one asked less than ten seconds ago nor one whose controller gave no decision (a stream of events never makes the controller be asked in a loop); a job that starts, one check of a suite or a pending status reach nothing. Without a secret the route does not exist and the forge is polled as before. The identifiers already taken are kept in memory: a restart forgets them, and the events missed meanwhile are covered by polling.
5. **The cost is a measure.** A change to a reader of the forge says what it costs; the rehearsal of the lab records the use of the forge before and after.

## What was measured (the sandbox, ten repositories, 75 rows)

| | Before | After |
|---|---|---|
| A refresh of the table | about 250 REST calls, all counted | one GraphQL query, about 30 points; REST untouched |
| A refresh of a table that did not change, by REST (the fallback) | about 250 counted | the same calls answered 304, none counted |
| A pull request that changed | the next poll of the whole table | an event, one GraphQL query for its repository (about 3 points) |
| The events of a busy rehearsal (fifteen problems on ten repositories), first unsorted | — | every check run read the table again: about 2 000 GraphQL points in fifteen minutes, more than polling; sorted, only what changes the table reads it |
| Ten refreshes during a read | ten reads, all but the last thrown away | one read and one more after it |

## In the sandbox

The control plane of the sandbox is on a private network that the forge cannot reach: the lab forwards the events of the test-bed repositories with GitHub's own tool (`gh webhook forward`, `lab/forward-events.sh`), which opens an outgoing connection per repository. Nothing is opened to the internet.

## What this does not do

- **A deployment receives no events by default** (the maintainer, 2026-11-29, D-115): it reads the forge on its own, which this ADR made cheap; an operator who wants the events exposes their one route behind the reverse proxy they already have.
- **The quota stays the token's** (the maintainer, 2026-11-29, D-115): one fine-grained read-only token is the standard install; a GitHub App, which would have its own quota, comes back only if a measured constraint calls for it.
- **The facts of a mission** are read by REST, under the transport (conditional and merged); they are batched only if the rehearsal shows that they cost.
- Nothing shows the use of the forge on a screen yet: `GET /api/v1/forge/usage` answers; a notice in the bell when a rate limit runs low is a proposal.

## Consequences

- A table of a hundred repositories costs about ten GraphQL queries a refresh, and nothing on the REST rate limit.
- A read held back by the budget fails like a rate limit, and the table keeps what it read last, marked so; the acts go on.
- **A mission whose facts the forge does not give waits** (a real fleet, 2027-01-02: the token's quota was used up, and a change proved in staging was refused as "a merge may deploy" with its budget "used up"). The source of the facts says that nothing was observed (`ForgeNotRead`: the forge gave no answer, which is not "not found" nor "refused": its quota, a failure on its side, no answer in time); the conductor then judges nothing and grants nothing: the grant waits and reads again, as for a pipeline that is not over (ADR 0103, `Missions:PipelineWaitMinutes`, then a person decides), an act is answered "ask again", and a problem is not admitted, with words that say to validate again later. A frame already known to deploy stays a refusal.
- The events make the table and the missions follow the forge within seconds, with polling as the safety net.

## Where

`ForgeTransport` (Providers.GitHub); `GitHubPullRequestSource` and its GraphQL reading (`IPullRequestBatchSource`); `WorkItemCatalog` (batches, joined reads, `RepositoryChanged`); `ForgeEvents` (Core: `IForgeEvents`), `GitHubForgeEvents` (Providers.GitHub: the signature, the deliveries, the reach of each kind) and `ForgeEventEndpoints` (Host); `MissionDriver.Nudge`; `lab/forward-events.sh`.
