# Orchestrarr: target architecture

> **Status**: draft v0.3 (2026-11-15), amended after the first review. Drawn from [FUNCTIONAL.md](FUNCTIONAL.md), which is the reference: every box below serves a requirement of it, named between brackets (for example `[FR-MAN-1]`). It replaces the architecture of the first verticals, which was built around fixed tasks and is being restructured (the phases of the work follow from it).
> **Since 2026-12-04 ([ADR 0072](adr/0072-an-approval-is-a-stored-record-of-the-signed-in-account-not-a-signed-certificate.md))** what is built is simpler than the security drawn below: an approval is a **stored record** of the account that validated, a mandate a **stored record**, and the conductor checks them where the power is decided. The **approval authority apart, the certificates, the signed mandates and the runners that verify signatures are the target for a deployment that is given a write power**; they come back on top of the same records when it exists, and none is built today.
> It says *how the product is built*, in broad but precise lines. It is **not yet decided** where a sentence says **Open**. The decision records for the big choices are ADRs 0030 to 0038.

## Contents

1. The shape in one page
2. The system in its surroundings
3. The containers and what each holds
4. The domain: the entities and their states
5. Worlds, runners and the agent gateway
6. Mandates and the controller
7. Staging: catalogue, scheduler, platform
8. Security: where the frame is enforced
9. How a problem travels (sequences)
10. Where things run
11. Data and storage
12. The screens and the API
13. Choices that remain open

---

## 1. The shape in one page

The product is a **control plane** that holds a plan and issues **mandates**, and **runners** placed in three **worlds** (staging, Git, release), where a **worker agent** does missions. A second agent, the **controller**, reads what a mission hands over and decides whether the next mandate can be granted. Everything the agent may touch is limited by the environment it runs in, not by its instructions.

```mermaid
flowchart LR
    M([Maintainer]) -- validates plan / rules, code on the authority's own channel --> AUTH[Approval authority]
    AUTH -- certificate --> CP
    P[Portarr<br/>sees the fleet] -- findings, environments --> CP
    subgraph CP[Control plane]
        direction TB
        PL[Plan]
        MS[Missions]
        MD[Mandates]
        CT[Controller agent]
        SC[Staging catalogue<br/>and scheduler]
        AU[Audit, kill switch]
        NT[Notifier]
    end
    CP -- mandate --> RS[Runner: staging world]
    CP -- mandate --> RG[Runner: Git world]
    CP -- mandate --> RR[Runner: release world]
    RS --- W1((Worker agent))
    RG --- W2((Worker agent))
    RR --- W3((Worker agent))
    RS -- dossier --> CP
    RG -- dossier --> CP
    RR -- dossier --> CP
    RG --> F[Forge<br/>GitHub, CI/CD]
    RS --> ST[Staging platform<br/>hypervisor, VMs]
    RR --> PR[Production<br/>environments]
    CP --> N[(Mail)]
    CP <--> MN[Mnemarr<br/>memory]
```

---

## 2. The system in its surroundings

| Neighbour | Relation | Direction |
|---|---|---|
| **Portarr** | Reports findings and the state of environments, staging included. Never acts. | Portarr → Orchestrarr |
| **The forge (GitHub)** | Branches, pull requests, CI/CD, protection rules, code owners. Enforces much of the frame. | both |
| **The staging platform** | The hypervisor and its virtual machines, restored from snapshots. Controlled through its API, limited to a pool. | Orchestrarr → platform |
| **Production environments** | Where applications run; changed through their own deployment path, verified read-only by the agent. | Orchestrarr → environments |
| **Mnemarr** | Memory: runbooks, past outcomes per application. Read before a mission, written after. | both |
| **The model provider** | The maintainer's subscription, used by the worker agent and the controller. | Orchestrarr → provider |
| **Mail** | The notifier. | Orchestrarr → maintainer |

```mermaid
flowchart TB
    subgraph Constellation
        PT[Portarr<br/>SEES]
        OR[Orchestrarr<br/>ACTS]
        MN[Mnemarr<br/>REMEMBERS]
    end
    PT -- findings, environments --> OR
    OR <-- runbooks, outcomes --> MN
    OR -- act --> FG[Forge]
    OR -- act --> SP[Staging platform]
    OR -- act --> PE[Production]
    PT -. observes .-> PE
    PT -. observes .-> SP
```

---

## 3. The containers and what each holds

| Container | What it is | Holds | Requirements |
|---|---|---|---|
| **Control plane** | One .NET service (API, live hub, background workers), one image | The domain (section 4), the mandate service, the controller, the staging catalogue and scheduler, the audit, the kill switch, the accounts | all |
| **Approval authority** *(target, not built: ADR 0072)* | A small .NET service **apart from the control plane**, with its own key and the second-factor secret | Holds the request it is given, **shows it to the maintainer on its own channel**, and signs an **approval certificate** (the problem or rule, the repositories, the highest world, the budget, the expiry, how many mandates it may back) only for the code typed there; keeps, in one store for every runner, the count of the mandates each certificate backed, the list of withdrawn certificates, **the binding recorded at the first mandate of a problem under a standing rule** (FR-MAN-1c) and, when the cap of a rule is lifted, the state that the second verifier of the escalation needs (FR-MAN-1b); holds no other power; its policy, with the cap of a standing rule at the Git world by default, is a launch contract file | FR-MAN-1b |
| **UI** | React, served by the control plane | The plan, missions in progress, history, staging state, the bell | FR-VIEW |
| **Act gateway of the Git world** | A runner on **a host apart from every agent sandbox**, with its own key | Holds the merge and pull-request identity, verifies the mandate and the certificate, asks the control plane to authorise each act, performs it on the checked commit | FR-WLD-6, FR-WLD-10 |
| **Runner** | One .NET program, **configured with a world profile** (staging, Git, release), one or more per world | A workspace for a mission, the enforcement of a mandate's frame, the trace, the evidence | FR-WLD, FR-SAF |
| **Agent sandbox** | A container started by a runner for one mission (in the **staging world, the slot VM** itself: its egress, the model proxy, the mirrors and the staging network are enforced by the platform outside the VM) | The worker agent and the developer's tools | FR-WLD-3 |
| **Controller sandbox** | A container with **no tools**, run by a **dedicated runner profile (`controller`)** on a host independent of the worker runners, started for one decision | The controller agent and the dossier and facts it reads | FR-CTL |
| **Storage** | One SQLite database for the control plane, one local store per runner | Plan, missions, mandates, dossiers, decisions, audit | section 11 |

The runner is **plastic**: it does not know what a bump or a refactor is. It knows a mandate, a world profile and a workspace. [FR-MIS-2, section 9 of FUNCTIONAL]

```mermaid
flowchart TB
    subgraph CPH[Control plane process]
        API[API and live hub]
        PLAN[Plan service]
        MIS[Mission service and scheduler]
        MAN[Mandate service]
        CTL[Controller service]
        STG[Staging catalogue]
        AUD[Audit and kill switch]
        NOT[Notifier]
        ACC[Accounts and approvals]
    end
    AUTH[Approval authority<br/>apart, own key and secret]
    ACC -- request --> AUTH
    M[Maintainer] -- code on the authority's channel --> AUTH
    AUTH -- certificate --> MAN
    DB[(SQLite)]
    API --- PLAN & MIS & MAN & STG
    PLAN & MIS & MAN & CTL & STG & AUD & ACC --- DB
    CTL --> CSB[Controller sandbox<br/>no tools]
    subgraph RUN[Runner, per world]
        RP[World profile]
        WS[Workspace manager]
        ENF[Frame enforcement]
        TR[Trace and evidence]
    end
    MAN -- mandate (signed once a write power exists, ADR 0072) --> RP
    RP --> WS --> ASB[Agent sandbox<br/>worker agent + tools]
    ENF --- ASB
    TR -- dossier, trace --> API
```

---

## 4. The domain: the entities and their states

```mermaid
erDiagram
    APPLICATION ||--o{ PROBLEM : has
    PROBLEM ||--o{ FINDING : "made of"
    PROBLEM ||--o| PLAN_ENTRY : "is in"
    STANDING_RULE ||--o{ PLAN_ENTRY : covers
    PLAN_ENTRY ||--o{ MISSION : "gives rise to"
    MISSION ||--|| MANDATE : "is done under"
    MISSION ||--o{ DOSSIER : "hands over (the latest is kept)"
    DOSSIER }o--o| CARRIED_CHANGE : identifies
    DOSSIER ||--o{ EVIDENCE : contains
    DOSSIER ||--o{ CONTROLLER_DECISION : "is judged by"
    APPLICATION ||--o| STAGING_PROFILE : "may have (declared none, or not defined)"
    STAGING_PROFILE ||--o{ BASELINE : "is proved by"
    MISSION }o--o| STAGING_SLOT : uses
```

| Entity | What it is | Key facts |
|---|---|---|
| **Application** | An application of the perimeter | Id, kind, sources, environments, **staging requirement** (blank machine, dependencies, full stack) |
| **Finding** | A fact from a source | Kind, severity, subject, source, seen at |
| **Problem** | One outcome to reach | Linked findings, priority, state, limits |
| **Plan entry** | A problem in the plan | How far it may go, budget, whether to warn, validated by (a person or a standing rule); optional members (a lot of bot pull requests, ADR 0109): the rows, their heads and what was read of each, the ceiling being the lowest of its members |
| **Standing rule** | A delegation for a class of problems | Class, limits, who gave it, revocable |
| **Mission** | Work in one world | Objective, world, frame, budget, inputs, state, parent problem |
| **Mandate** | The permission for a mission | World and place, acts, frame, budget, expiry, signature, state |
| **Dossier** | What a mission hands over (a mission that is sent back hands over again under the same mandate) | What changed, why, the claim, open points, evidence, the commit it claims |
| **Carried change** | The change that passed one world and goes to the next | The **tree** that the staging runner exported and proved (a commit and its tree), **computed by the runner outside the slot and recorded by the control plane, never taken from the worker's claim**, with the evidence digest of the proof run it made itself, **signed by the staging runner's key** and verified by the act gateway and the release runner; the Git world must push it unchanged, the merge into the integration branch must produce **the same tree** (a fast-forward, or a squash or merge checked by tree), and a later commit or a base that moved sends the problem back to staging |
| **Evidence** | An artifact of verification | Requests and answers, captures, browser trace, test results, logs |
| **Controller decision** | The controller's verdict on a dossier | Grant, send back, end, escalate; reasons; what it read |
| **Staging profile** | What the application needs in staging | Requirement, dependencies, how it is brought up, safe configuration |
| **Baseline** | A proof that the staging comes up and that its dependencies and the components it needs answer (the application under change is not part of it) | Revision, date, the evidence, result |
| **Staging slot** | A staging virtual machine of the platform (and, with the same states, the release machine: ADR 0047) | **Qualifying** (being restored and checked), **Idle** (qualified and free), **InProcess** (leased to one mission), **Finished** (the job is over, to be restored), **Down** (not viable: the reason is kept, it awaits a repair) |

**States**

```mermaid
stateDiagram-v2
    [*] --> Seen
    Seen --> InPlan: validated or covered by a rule
    Seen --> SetAside: set aside
    InPlan --> InProgress: first mandate
    InProgress --> InProgress: next world, repair loop
    InProgress --> Closed: the controller closes it on facts
    InProgress --> Failed: budget, loop limit, ended
    Failed --> InPlan: taken again by the maintainer
    Closed --> InProgress: a defect shows up, only under a certificate still valid for the problem or a standing rule
    Closed --> InPlan: otherwise, taken again by the maintainer
```

```mermaid
stateDiagram-v2
    [*] --> Proposed
    Proposed --> Mandated: mandate granted
    Mandated --> Running
    Running --> HandingOver: the agent claims it is done
    HandingOver --> Accepted: controller grants the next mandate
    HandingOver --> Running: controller sends back
    HandingOver --> Ended: controller ends it (refused)
    Running --> Ended: budget, kill switch, revoked
    Accepted --> [*]
    Ended --> [*]
```

```mermaid
stateDiagram-v2
    [*] --> NotDefined
    NotDefined --> Defined: how to bring it up is written
    Defined --> Provisioned: it exists and starts
    Provisioned --> BaselineProven: baseline mission passed
    BaselineProven --> Stale: the description, the dependencies or the components it needs moved
    Stale --> BaselineProven: baseline mission passed again
    BaselineProven --> Broken: a baseline mission finds its dependencies failing
    Broken --> Provisioned: repaired
```

---

## 5. Worlds, runners and the agent gateway

A **world** is a *place with rights*. It is realised by three things: a **runner profile** (where it runs, which network it reaches), **credentials** (limited to that world), and **tools** that the worker agent is given.

| | Staging world | Git world | Release world |
|---|---|---|---|
| **Where the runner is** | **On the platform side, outside the virtual machine the agent controls**, driving the machine through the platform controller and a restricted channel | A workshop host, **in a process, user and filesystem separate from the agent's sandbox** (a machine separate from production, with the forge reachable) | Near the production environments, **never in the agent's sandbox or on its filesystem**, with the connection each environment is deployed through |
| **What the agent works on** | A checkout and the application deployed in staging | A checkout, the pull request, the CI/CD runs | The deployed application in production |
| **Tools** | Shell, git, build and test tools, **rootless or throwaway containers that give no access to the host**, requests, a browser automation | Shell, git (push to its own non-protected branches only), build and test tools; **no client that opens or merges a pull request** | Requests through an **egress proxy that allows safe methods only**, a browser automation, and **declared acts** the runner performs for it (deploy a version) |
| **Credentials the agent sees** | None of production | A forge identity that **reads and pushes to `orchestrarr/*` branches only (a ruleset on every other branch refuses it)**; on the test bed it pushes with a credential that the control plane makes for each mission (one repository, an hour at most, revoked on the forge, unable to merge into a branch that deploys (ADR 0118); `workflows` unless the frame forbids the pipeline files, ADR 0057), and the control plane refuses a pipeline change that weakens the pipeline (`PipelineChanges`); the controller reads every other one. Opening a pull request and merging use **another identity** held only by the **act gateway of the Git world** (a runner apart from every agent sandbox) | None. The runner holds the deployment credentials and performs the acts the mandate allows |
| **Network** | Its own staging segment only (no route to another slot, to the hypervisor or to the platform controller), plus the model provider, the package registries | The forge, the registries, the model provider | Production endpoints for verification, the model provider |
| **What it cannot do** | Push, reach production | Weaken a pipeline, merge a protected file, push to a protected branch | Any act the mandate does not list |

### The agent gateway

One abstraction, in the control plane's domain, runs a model in a sandbox: **it takes a toolset, a workspace, an input and a budget, and returns a transcript and files.** Used twice:

- **Worker**: the full toolset of the world, the workspace, the mission's objective; output is the dossier and the evidence.
- **Controller**: **no tools**; the input is the dossier and the facts; output is a decision in a fixed structure.

Both use the maintainer's subscription token, which is **never inside a sandbox**: a **credential proxy outside the sandbox, which is a policy point and not a pass-through** (the messages endpoint only, no provider-side tool that calls out, a cap on the size and the rate of a request, a digest of each request in the audit trail), adds it to the calls to the model provider, and the sandbox holds a dummy or short-lived scoped credential. The worker's sandbox reaches the registries only through read-only mirrors or a caching proxy. [FR-SAF-10]

### Acts and tools: the line between free and gated

The worker agent is **free** inside its workspace: it runs commands, edits, tests. The acts with **consequences outside the workspace** are **gated**: they are performed by the **act gateway of the world** (a runner apart from every agent sandbox) after it has verified the mandate and the certificate itself and obtained the control plane's authorisation of the moment, **only if the mandate lists them and the preconditions hold**, and each is written to the audit trail.

| Free (inside the workspace) | Gated (outside, by mandate) |
|---|---|
| Read, edit, build, test, container tooling inside staging, requests and browser runs | Open a pull request, merge into the integration branch |
| Write the dossier and evidence | Deploy a version to an environment |
| Propose a further mission | Create a staging, restore a snapshot, release a slot |

```mermaid
flowchart LR
    A((Worker agent)) -- free --> WS[Workspace:<br/>edit, build, test, browse]
    A -- asks to act --> G{Act gateway}
    G -- mandate lists the act<br/>and preconditions hold --> X[Forge / staging platform /<br/>production deploy]
    G -- otherwise --> R[Refused and audited]
```

---

## 6. Mandates and the controller

### A mandate

A mandate is a **signed statement of the control plane** that the runner checks before it starts anything.

| Field | Meaning |
|---|---|
| World and place | Staging slot, repository and branches, or environment |
| Mission and problem | What it is for |
| Acts | The gated acts allowed (open PR, merge, deploy, verify) |
| Frame | Repositories and paths allowed and forbidden (secrets, agent files; the pipelines only where the settings forbid them), network |
| Budget | Time, attempts, turns |
| Expiry | After which the runner stops the mission |
| Issued by | Plan validation, standing rule, or the controller's decision |
| Proof of the approval *(target for a deployment with a write power; today the approval is a stored record, ADR 0072)* | The plan validation (or the creation of a standing rule) carries the **second factor, checked by the approval authority** (a service apart from the control plane, which holds the secret the control plane does not: ADR 0017 kept). The authority signs a **certificate** of what it showed and nothing else (the code is not bound to anything the control plane relays: ADR 0017's limit is carried over, and the authority's own channel is what removes it); every mandate carries it, and the **runner checks the certificate** (the authority's signature, the validity, this problem or rule) and **asks the authority** how many mandates it already backed and whether it was withdrawn (a runner that cannot ask refuses) and accepts the mandate only if it falls within it. A compromised control plane can sign mandates **inside** what the maintainer approved, never beyond it; **the residual risk is the content of a standing rule** (see ADR 0031 point 7) |
| Signature *(target, not built: today a mandate is a stored record, ADR 0072)* | **Asymmetric**: signed with a private key held **only by the control plane**; each runner holds the public key. A mandate is **bound to one runner identity and one world** and a runner refuses a mandate for another; it is **single-use** (a nonce is recorded), and the runner checks the kill switch and revocation **before every gated act**. A key shared between runners would let whoever takes a staging runner forge a release mandate |

It reuses what exists: the approvals, the second factor on the maintainer's validation, the journal and the signature checks. A **plan validation** is an approval by the maintainer; a **standing rule** is a delegation; a **mandate** is what either of them produces for a given mission. [FR-MAN, FR-PLAN-5]

### What the code checks and what the controller judges

**At the act, not only at the crossing.** The checks below run when a world is entered, and **again before a merge or a deployment**, by the act gateway on the exact head commit and base branch at that moment: a fix pushed in the Git world to satisfy a pipeline is checked as it is merged, and where a merge may deploy it is a release-world act that needs a release mandate (FR-WLD-11a). The gateway verifies the mandate and the certificate itself and asks the control plane for the authorisation of the moment: the power read now (plan entry, certificate, grant), the stop, the facts, and the audit entry written first.

| The code checks (never left to a judgement) [FR-MAN-7] | The controller judges |
|---|---|
| The plan covers the problem | Whether the objective is met |
| The budget is available, the kill switch is not engaged | Whether the evidence supports the claim |
| The staging requirement is met (the baseline is proven and not stale, or the requirement is a blank machine, where no baseline is needed beforehand, or the application is declared by the maintainer as having no staging: CASE-17) | Whether the change is what the mission asked for, with nothing unexpected |
| The previous dossier exists | Whether the case is as complex as it says, and whether the maintainer should be involved |
| The diff touches no forbidden file | Whether to send back, end or escalate |
| CI is green on the exact commit (release) | |
| The artifact in release is the one proved in staging | |

### The controller

- **Independent** [FR-CTL-2]: its own sandbox, **no tools**, a fresh context for every decision. It reads **the facts that the control plane fetched itself** (the diff and the CI status from the forge on the exact commit, the health from Portarr) **and the dossier, which is untrusted data**: the worker wrote it, so it is fenced as data in the prompt and never obeyed, and a grant never covers a step that the facts do not support. The tests and captures that matter are made or digested by the runner. The worker and the controller use the same model, so their errors can be correlated: this is why the mechanical checks and the facts outside the agent come first.
- **Structured output** [FR-CTL-4]: grant, send back (with remarks), end, escalate; each with reasons.
- **Bounded** [FR-CTL-6]: a number of send-backs per mission, then the mission ends and the maintainer is told.
- **Cannot widen** [FR-CTL-5]: it cannot add acts or worlds that the plan does not allow, nor waive a mechanical check.

```mermaid
sequenceDiagram
    participant W as Worker agent
    participant R as Runner
    participant CP as Control plane
    participant C as Controller (no tools)
    W->>R: claims done, writes dossier and evidence
    R->>CP: dossier
    CP->>CP: mechanical checks (preconditions)
    alt a check fails
        CP-->>R: refuse, with the reason
    else checks pass
        CP->>C: dossier and facts only
        C-->>CP: decision and reasons
        alt grant
            CP->>CP: issue the next mandate, audit
        else send back
            CP-->>R: remarks, mission continues in the same world
        else end or escalate
            CP->>CP: close the mission, notify the maintainer
        end
    end
```

---

## 7. Staging: catalogue, scheduler, platform

### The staging catalogue

For each application: its **requirement** (blank machine, dependencies, full stack), its **dependency set**, **how to bring it up** (the infrastructure code used for production applied to another inventory), its **safe configuration** (no real secret, no real side effect), and its **state** with the last **baseline**. [FR-STG]

The catalogue lives in the control plane and **stores only the verdict** (state, baseline revision, date, evidence digest). The facts (the staging environment exists, what runs there, the dependencies between applications, how an application is brought up) are **read from Portarr or from the description**, not copied. The knowledge that later missions read about an application comes from **Mnemarr** and is untrusted data for the agent. **Open**: whether Portarr shows the verdict, and where the requirement is declared (the description of the perimeter, Portarr, or the repository).

### The scheduler

- **One mission at a time per application, per repository and, in the release world, per target environment** [FR-MIS-6].
- **Staging slots are scarce** (two at once on the laboratory machine): a staging mission waits for a free slot; the slot is reserved for the mission and released, restored to its baseline, at the end [FR-STG-7, FR-STG-8].
- Priority by the problem's priority, **a number from 0 to 100** (50 normal, an urgent one from 70 up; a release that failed goes ahead of the normal problems): it orders the mission a runner is given next (ahead of the world), never the line or the turn of a repository, and never interrupts a mission that runs [FR-MIS-10, FR-FIND-6, ADR 0050].
- **Lanes**: each world works on as many missions at once as it has lanes, one per staging machine, one for the deployment machine and a set number of slots for the Git world; a runner runs one loop per lane, all at once, and a mission is offered to one lane (the choice, the lease of its machine and the offer are one step), so that a machine is never idle while a mission waits for it and the two machines never work on one repository (the line allows one problem in progress on it) [FR-MIS-10, ADR 0053].

### The platform controller

A small component that **creates, starts, restores and stops** staging virtual machines through the hypervisor's API, with a token **limited to the pool of staging machines**. It exposes a few verbs to the scheduler: *reserve a slot*, *restore the baseline snapshot of an application*, *start*, *stop*, *release*. [FR-STG-9]

```mermaid
sequenceDiagram
    participant PL as Plan
    participant SCH as Scheduler
    participant PC as Platform controller
    participant RS as Staging runner
    participant CP as Control plane
    PL->>SCH: problem ready, application has a staging
    SCH->>SCH: state is "baseline proven" and not stale?
    alt not proven
        SCH->>PC: reserve a slot, restore snapshot
        SCH->>RS: baseline mission (the staging and its dependencies)
        RS-->>CP: dossier, evidence
        CP->>CP: state becomes baseline proven or broken
    end
    SCH->>PC: reserve a slot, restore baseline
    SCH->>RS: mandate for the staging mission
    RS->>RS: for a pull request, the application's checks on the unchanged base first, then on the change (built: ADR 0059)
    RS-->>CP: dossier, with whether the base passed (a failure the base shares is not the change's)
    SCH->>PC: restore baseline, release the slot
```

---

## 8. Security: where the frame is enforced

The principle of the maintainer: **the frame is enforced by the environment, never by the agent's good will.** [FR-SAF-2] The layers, from the outside in:

| Layer | What it enforces | Where |
|---|---|---|
| **The forge** | No push to a protected branch; code owners on the pipeline and quality files; the agent's identity cannot merge a change to a protected file into a branch that deploys (an integration branch whose merge does not deploy may take pull requests only: ADR 0118); required checks | GitHub rulesets and code owners (infrastructure as code of the repositories) |
| **Credentials** | One repository, one world, short-lived, never visible to the agent beyond what the world needs; **no production secret in the agent's reach** | The runner and the control plane mint and hold them |
| **Approval** | What the maintainer validated: the problem or rule, the repositories, the highest world, the budget, the expiry | The approval authority signs the certificate; the runner verifies it with every mandate |
| **Mandate** | Which acts, which place, which budget, which expiry; signed | The control plane signs; the runner verifies |
| **The runner** | Isolation of the workspace (a container with no capability, not root, bounded resources), forbidden paths refused, network limited, a stop that kills the sandbox | The runner |
| **The act gateway** | Gated acts only if the mandate lists them, the certificate covers them and the preconditions hold **at the moment of the act, on the exact commit**; the **only holder of the merge identity**, which for a repository that deploys by merge also performs the merge that deploys, **asked for by the release runner** under the same certificate and authorised at each act (a revert is a pull request like any other, ADR 0040) | The act gateway of the Git world (**a host apart from every agent sandbox**) verifies the mandate and the certificate, the signature of the mission runner and the authority's count; the control plane authorises (power read now, stop, audit written first) |
| **Checks by code** | The preconditions of section 6 | Control plane |
| **The controller** | A second look, independent | Control plane |
| **The kill switch** | Stops every mission, revokes every mandate; unknown counts as stopped | Control plane, polled by every runner |
| **The events of the forge** | An event only says where to read again; it is taken only when its body carries the HMAC-SHA256 signature of `GitHub:WebhookSecret` (≥ 32 characters), a delivery is taken once, the body is bounded; no secret, no route | Control plane (`ForgeEventEndpoints`, the provider of the forge; ADR 0060) |
| **The audit trail** | Every mandate, refusal, act and decision, in an order that cannot be rewritten | Control plane, also shipped out of its host |

**Prompt injection** [FR-SAF-3]. What the agent reads (a pull request, a changelog, a repository) can try to steer it. The design assumes that **will happen**: nothing the agent reads can widen its frame, because the frame is not in its instructions. The credential that matters most, the model subscription token, is held outside the workspace and reaches the model provider only.

---

## 9. How a problem travels (sequences)

### End to end

```mermaid
sequenceDiagram
    actor M as Maintainer
    participant AUTH as Approval authority
    participant P as Portarr
    participant CP as Control plane
    participant S as Staging runner
    participant G as Git runner
    participant R as Release runner
    participant C as Controller
    P->>CP: finding
    CP->>CP: problem in the plan
    M->>AUTH: validates on the authority's channel (or a standing rule covers it)
    AUTH-->>CP: certificate
    CP->>CP: staging ready? (baseline proven)
    CP->>S: mandate: staging world
    S-->>CP: dossier and evidence
    CP->>C: dossier
    C-->>CP: grant
    CP->>G: mandate: Git world
    G-->>CP: dossier (PR merged, pipelines green)
    CP->>C: dossier
    C-->>CP: grant
    CP->>R: mandate: release world
    R-->>CP: dossier (deployed, verified)
    CP->>M: mail only if complex, failed, serious
```

### A failure in production

```mermaid
sequenceDiagram
    participant R as Release runner
    participant CP as Control plane
    participant C as Controller
    participant M as Maintainer
    R->>R: verification fails
    R-->>CP: dossier: verification failed (a claim)
    CP->>CP: failure read from the runner's steps (deploy and verify exit codes) and the facts (forge pipelines, health); a grant without both exit=0 is overruled, and without the `datacheck` exit=0 too when the repository declares a check, and without `backup` and `restore` (or `restore:none`) when it declares how its data is saved (ADR 0058, ADR 0073, ADR 0074)
    CP->>C: dossier and facts
    C-->>CP: decision: the release did not verify
    alt the problem was approved by a standing rule (proposed)
        CP->>M: escalated, a person decides
    else the problem was approved by the maintainer
        CP->>CP: loop count + 1, within the limit?
        alt limit reached
            CP->>M: notify, work stops
        else within the limit
            CP->>CP: fixed forward in staging: a free agent on the integration branch, told the failed step (ADR 0058); with no staging, a person decides
        end
    end
```

---

## 10. Where things run

| Piece | Where | Note |
|---|---|---|
| Control plane and its storage | An environment of the production fleet. **Orchestrarr's own repository, images and runners are outside its own perimeter** (or need the maintainer's merge): it never changes the product that holds its mandates [FR-SAF-11] | One container; the model provider and the mail are reached from it |
| Controller sandbox | A runner profile `controller` on a host independent of the worker runners, no tools, no network but the model provider (through the credential proxy) | Independent of the worker's runners |
| Approval authority | A process apart from the control plane, **on another host** (or with a hardware-backed key), with its own key and the second-factor secret | On the same host as the control plane it would protect against a bug, not against the compromise it exists for: that is a residual risk that the maintainer accepts or removes |
| Staging runner | On the platform side of the laboratory machine, outside the staging virtual machines | The slots are configuration |
| Act gateway of the Git world | **A host apart from every agent sandbox**, with the merge identity | **Open**: which host; never the host where the agent works |
| Git runner (workshop) | A machine separate from production; at first the development host | **Open**: a dedicated workshop |
| Release runner | A machine with the connections that production environments are deployed through | **Open**: which machine, which credentials |
| Staging platform | A spare machine with a hypervisor (a few virtual machines, a small disk) | Constrains the number of stagings; the slot count is configuration |

---

## 11. Data and storage

- **Control plane**: one SQLite database (kept: the writer lock, the migrations). Tables for the plan, standing rules, problems, missions, mandates, dossiers and decisions, the staging catalogue and baselines, the audit trail, the accounts, the kill switch.
- **Dossiers and evidence** are **files** (the transcript, captures, request logs, test reports), addressed by their **digest**, stored beside the database; the database holds the digest and the metadata. What a controller decided on is exactly what can be shown afterwards. [FR-VER-3]
- **Runners** keep a small local store (their registration, the mandate being run, a cursor on the trace), never the long history.
- **The audit trail** is also written outside the host of the control plane, so that a compromised host cannot rewrite it. (Existing intention, kept.)
- **Retention**: **Open** (how long dossiers and traces are kept).

---

## 12. The screens and the API

**No new screen is invented here.** The existing ones are adapted, and the information they need is:

| Screen | Becomes |
|---|---|
| **Decisions** (the table) | **The plan**: problems, where each stands, how far it may go, priority; the decisions taken below it (ADR 0056) |
| **Flow** | The factory view: workshops (worlds), their equipment and its state, the buffer in front of each, the operations of each lot where they are (ADR 0056) |
| **Queue** | The dispatch list: what waits, in order, and why; the operator's priority and hold (ADR 0056) |
| **Missions** | One card per problem, live (ADR 0052) |
| **History** | The traveler of an operation, from the audit trail (ADR 0056) |
| **Activity** | The audit trail |
| **Status** | Sources, runners, the staging state per application, the kill switch |
| The bell | Notices (unreadable repositories, a broken staging, a loop that hit its limit, a merge that waits for the maintainer's review, the problems that nothing can act on, with why) |

The **API** stays REST, first, and the live hub carries what changes (topics for the plan, missions, mandates, staging, notices). The routes follow the entities of section 4. **Open**: the detailed route list, written with the implementation.

---

## 13. Choices that remain open

1. **Where the worker and controller agents physically run**, and how the controller sandbox is kept independent from every runner.
2. **How the platform controller reaches the hypervisor**, and what exactly its token may do.
3. **How a runner's identity is established** (the signature of a mandate is decided: asymmetric, ADR 0031), and where the keys that verify it are pinned: the staging runner's key in the configuration of the gateway and the release runner, the authority's key in every runner's own configuration, **never delivered by the control plane**.
4. **The mail path**: through Portarr or directly.
5. **How the rulesets and code owners of each repository are written as code**, and how the agent's identity is created (a GitHub App without the workflows permission, decided in ADR 0035).
6. **The description of the staging requirement**: where it is declared, who writes it.
7. **Retention** of dossiers, traces and evidence.
8. **The workshop and release hosts.**
9. **Where the act gateway of the Git world runs** (a host apart from every agent sandbox) and how its identity on the forge is held.
10. **The form of the approval authority's own channel** (a page of the authority, a push to a device, a separate interface), and that the authority is **a second service to install** next to the control plane's single container (Q-36).

**Configuration, not facts of the product**: the model of each agent role, the integration branch per repository, the number of staging slots.
