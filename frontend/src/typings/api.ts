// The resources of the Orchestrarr API (GET /api/v1/...). Enums are camelCase strings. The server sends data and codes; the
// interface words them (Utilities/describe.ts).

export type Severity = 'info' | 'warning' | 'danger';

// notRun: the checks that fail are the ones that cannot run for a bot's pull request (they need secrets)
export type ChecksState = 'unknown' | 'pending' | 'passing' | 'failing' | 'notRun';

export type UpdateKind = 'unknown' | 'patch' | 'minor' | 'major' | 'digest' | 'group';

export type SourceError = 'failed' | 'unreachable' | 'unauthorized' | 'timeout' | 'invalidResponse' | 'rateLimited';

// What an agent said to the maintainer, and the problem whose history tells it
export interface AgentNotice {
  repository: string;
  text: string;
  at: string;
  problemId: string | null;
}

export interface SystemStatus {
  name: string;
  version: string;
  source: { kind: string; configured: boolean; readAt: string | null; error: SourceError | null; stale: boolean };
  forge: { kind: string; configured: boolean; webUrl: string | null };
  approvals: ApprovalStatus;
  storage: StorageStatus;
  // The runners that asked for work: what they say of themselves, and whether they did so lately
  runners: RunnerStatus[];
  // What is wrong with the code of the description as it was read last: told in the bell
  code: {
    problems: { repository: string; reason: string }[];
    warnings: { subject: string; reason: string }[];
    error: string | null;
  };
  // The repositories in which the last read found a credential committed: told in the bell for as long as the scanner reports it
  exposedSecrets: string[];
  // The problems stopped because the change the agent pushed may have sent out a secret that the CI gives to its branch (ADR 0065): the reason names the secret to revoke
  suspectedExposures: { repository: string; reason: string; problemId: string }[];
  // The merges that wait for the maintainer's review, which their repository requires (CASE-15): the work goes on by itself once the review is given
  reviewsWaiting: { repository: string; pullRequest: number | null; problemId: string }[];
  // The problems that the table leaves out because nothing can act on them, with why: told in the bell, never as rows that cannot be ticked
  notActionable: { application: string; description: string; why: CeilingReason; url: string | null }[];
  // What the agents found beside their task in the last day, in their own words (ADR 0079): nothing starts from one by itself
  agentFindings: AgentNotice[];
  // What the controller flags for the maintainer (ADR 0089)
  controllerFlags: AgentNotice[];
  // The work that runs beyond its target now (ADR 0105): a step, or the whole problem ('cycle')
  overruns: Overrun[];
}

export interface Overrun {
  problemId: string;
  repository: string | null;
  step: string;
  startedAt: string;
  elapsedSeconds: number;
  targetSeconds: number;
}

export interface RunnerStatus {
  name: string;
  version: string;
  lastSeen: string;
  connected: boolean;
  repositories: string[];
}

// Where the approvals, the trail and the global stop are kept: "sqlite" survives a restart, "memory" does not.
export type StorageKind = 'sqlite' | 'memory';

export interface StorageStatus {
  kind: StorageKind;
}

// Who is signed in as an approver (the identifier that counts, and the
// name to show), and whether the global stop is engaged.
export interface ApprovalStatus {
  operator: string | null;
  operatorName: string | null;
  // Only an operator is offered approving and the global stop
  isOperator: boolean;
  killSwitchEngaged: boolean;
  // False when the stop is engaged but the file could not take it: it holds until a restart, which would release it
  killSwitchSaved: boolean;
  // Approving asks for the code of the authenticator app, which the runner checks (not this server)
  requiresSecondFactor: boolean;
}

// Who is signed in (GET /auth/me): the subject is the identifier the approvals and the authenticator's enrolment use for this person.
export type RoleName = 'Admin' | 'Operator' | 'Reader';

export interface Session {
  subject: string;
  name: string;
  role: RoleName;
  permissions: string[];
}

export interface Account {
  id: string;
  name: string;
  role: RoleName;
  enabled: boolean;
  createdAt: string;
}

export interface Role {
  name: RoleName;
  description: string;
  permissions: string[];
}

export interface ActivityEntry {
  id: number;
  at: string;
  event: string;
  subject: string;
  reference: string | null;
  detail: string | null;
}

// An option of the product (GET /options). "lockedReason" says why it cannot be turned off: the host was not started to allow it, or the configuration fixes it.
export interface OptionState {
  id: string;
  value: boolean;
  default: boolean;
  lowersSecurityWhenOff: boolean;
  canTurnOff: boolean;
  lockedReason: 'host' | 'configuration' | null;
}

// How far a problem can go by itself, and why it stops there (ADR 0019): computed by the server from the description of the application,
// what the connected runners accept and the state of the problem.
export type Ceiling = 'noAction' | 'qualification' | 'mergeIntoDevelop' | 'production';

export type CeilingReason =
  | 'none'
  | 'noDescription'
  | 'noActionDefined'
  | 'pullRequestsNotCurrent'
  | 'notGranted'
  | 'missionsOff'
  | 'newCredentialToPlace'
  | 'notInScope'
  | 'codeNotFullyRead'
  | 'mergeMayDeploy'
  | 'imageMadeElsewhere'
  | 'nothingVerifies'
  | 'nothingToRelease'
  | 'stagingCannotBuild'
  | 'descriptionRefused';

export type ProblemKind =
  | 'dependencyUpdate'
  | 'dependencyAlert'
  | 'codeScanningAlert'
  | 'exposedSecret'
  | 'failingCi'
  | 'imageUpdate'
  | 'dependencyScanUnavailable'
  | 'floatingImage'
  | 'dormantRepository'
  | 'pullRequestsNotRead'
  | 'noPipeline'
  | 'backupFailing';

// What a row really is, in the words of a person: the kind says how it was found, the nature says what it concerns
export type ProblemNature =
  | 'other'
  | 'libraryUpdate'
  | 'librariesUpdate'
  | 'pipelineToolUpdate'
  | 'baseImageUpdate'
  | 'securityAlert'
  | 'imageBehind'
  | 'floatingImage'
  | 'failingPipeline'
  | 'missingPipeline'
  | 'failingBackup'
  | 'databaseUpdate';

// One problem, one row. A dependency update carries its pull request and the commit that was read; an alert has a severity and no action yet.
export interface ProblemRow {
  id: string;
  // The problem the row is once validated: what became of it is joined by it
  problemId?: string;
  workItemId: string;
  application: string;
  kind: ProblemKind;
  nature: ProblemNature;
  description: string;
  severity: Severity | null;
  count: number | null;
  updateClass: UpdateKind | null;
  checks: ChecksState | null;
  url: string | null;
  pullRequest: number | null;
  headSha: string | null;
  goesUpTo: Ceiling;
  why: CeilingReason;
  canStopBeforeProduction: boolean;
  inProgress: boolean;
  // Done lately: a decision taken, not one to take, while the fleet still reports what it fixed (ADR 0056)
  recentlyDone?: boolean;
  // Proved in staging at the commit its pull request has, and never merged by Orchestrarr: the merge is the maintainer's (ADR 0094)
  proven?: boolean;
  repairPullRequest?: number | null;
  repairUrl?: string | null;
  // The lot (a problem) that waits for the maintainer and that this row is sent with when that lot is validated again (ADR 0111): the server decides it
  againWith?: string | null;
  // The application a person knows, as the source of the fleet names it, and the name of its icon; the repository or the image stays in `source`
  applicationId: string | null;
  icon: string | null;
  source: string | null;
  // Where the version is written in the code of the scope (ADR 0028)
  locations: CodeLocation[] | null;
  // The repositories of the description that cannot be read and that concern this row: the same warnings as the bell, on the row
  warnings: { repository: string; reason: string }[] | null;
}

// A place in the code of the scope that writes a version: the repository, the file, the line; `managed` names the automation that rewrites it (Flux)
export interface CodeLocation {
  repository: string;
  path: string;
  line: number;
  form: 'imageLine' | 'kustomizeTag' | 'terraformImage';
  image: { name: string; tag: string | null; digest?: string | null };
  managed: string | null;
  environment?: string | null;
}

// The code of the scope as the table found it, and what could not be read of it
export interface CodeScopeStatus {
  inScope: boolean;
  repositories: number;
  files: number;
  readAt: string | null;
  stale: boolean;
  error: string | null;
  problems: { repository: string; reason: string }[];
}

export type HistoryState = 'approved' | 'skipped';

export type HistoryOutcome =
  'skipped' | 'inProgress' | 'passed' | 'failed' | 'repaired' | 'refused' | 'expired' | 'ended';

// A line of the history: the photograph of the row when it was approved or set aside, and what became of it
export interface HistoryLine {
  id: number;
  state: HistoryState;
  outcome: HistoryOutcome;
  application: string;
  kind: ProblemKind;
  description: string;
  repository: string | null;
  pullRequest: number | null;
  headSha: string | null;
  batchId: string | null;
  at: string;
  by: string;
  reason: string | null;
}

export interface HistoryReport {
  lines: HistoryLine[];
  next: number | null;
}

export interface ProblemsReport {
  readAt: string | null;
  sourceKind: string;
  stale: boolean;
  error: SourceError | null;
  descriptionsVersion: string;
  rows: ProblemRow[];
  skipped: number;
  code: CodeScopeStatus | null;
}

// Where one world of a problem stands, what it does now and what it waits for (the Missions screen follows these, FUNCTIONAL 5.12)
export interface FlowStep {
  world: 'Staging' | 'Git' | 'Release';
  state: 'notStarted' | 'waiting' | 'running' | 'reading' | 'done' | 'ended';
  missionId: string | null;
  attempts: number;
}

export interface FlowWaiting {
  code: 'turn' | 'machine' | 'busy' | 'bot' | 'review' | 'held' | 'planning' | 'runner' | 'pickup';
  subject: string | null;
}

export interface FlowActivity {
  kind: 'running' | 'controller' | 'waiting';
  text: string | null;
  at: string | null;
  waiting: FlowWaiting | null;
}

export interface FlowProblem {
  problemId: string;
  title: string;
  kind: string | null;
  repository: string;
  state: 'queued' | 'inProgress' | 'escalated' | 'closed' | 'failed' | 'setAside' | 'inPlan';
  priority: number;
  startedAt: string;
  steps: FlowStep[];
  activity: FlowActivity | null;
  note: string | null;
  // What it does now, one rule for every screen (ADR 0056)
  operation: OperationState;
}

// A mission of a problem, in the world where it works (FUNCTIONAL 5.12), with what its runner reported and the dossier it handed over
export interface MissionView {
  id: string;
  problemId: string;
  applicationId: string;
  world: 'Staging' | 'Git' | 'Release';
  objective: string;
  state: string;
  end: string | null;
  endReason: string | null;
  sendBacks: number;
  problemState: string | null;
  mandate: {
    id: string;
    runnerId: string;
    source: string;
    acts: string[];
    issuedAt: string;
    expiresAt: string;
    revoked: boolean;
  } | null;
  dossier: {
    claim: string;
    whatChangedAndWhy: string;
    openPoints: string[];
    complex: boolean;
    complexReason: string | null;
  } | null;
  progress: string[] | null;
}

export interface PlanStatus {
  available: boolean;
}

export interface ValidatedProblem {
  rowId: string;
  problemId: string | null;
  missionId: string | null;
  world: string | null;
  refusal: string | null;
  // It waits for its turn on its repository, where another problem is being done
  queued?: boolean;
  // What decided a refusal when its code does not say it all (a repository that is not admitted: what the forge showed of it)
  detail?: string | null;
  // The lead plans it behind the answer: it takes its place in the line when its plan is ready, or is put aside with why in the decisions taken
  planning?: boolean;
}

// A lab machine and its state, as for equipment in a clean room (ADR 0047), with its statistics over a window
export type MachineStateName = 'Qualifying' | 'Idle' | 'InProcess' | 'Finished' | 'Down';

export interface MachineCheckView {
  name: string;
  passed: boolean;
  detail: string;
}

export interface MachineStatsView {
  from: string;
  to: string;
  availability: number;
  utilisation: number;
  lots: number;
  meanLotSeconds: number;
  downEvents: number;
  meanTimeToRepairSeconds: number;
  secondsInState: Record<string, number>;
}

export interface MachineView {
  id: string;
  role: string;
  state: MachineStateName;
  since: string;
  missionId: string | null;
  reason: string | null;
  runner: string;
  qualifiedAt: string | null;
  qualificationPassed: boolean | null;
  checks: MachineCheckView[];
  stats: MachineStatsView;
}

export interface MachinesResponse {
  machines: MachineView[];
  windowHours: number;
}

// The factory view of the flow (ADR 0056): workshops (worlds) with their equipment, lots (repositories) with their operations placed where they are
export type EquipmentState = 'inProcess' | 'idle' | 'qualifying' | 'down';

export interface BoardEquipment {
  id: string;
  kind: 'machine' | 'slot';
  state: EquipmentState;
  problemId: string | null;
  title: string | null;
  repository: string | null;
  since: string | null;
  reason: string | null;
  operationKind: string | null;
}

export type OperationState =
  | 'working'
  | 'judging'
  | 'waitingMachine'
  | 'waitingLane'
  | 'waitingPickup'
  | 'waitingRunner'
  | 'waitingTurn'
  | 'waitingBot'
  | 'waitingReview'
  | 'held'
  | 'planning'
  | 'done'
  | 'putAside'
  | 'escalated';

export interface BoardWorkshop {
  world: string;
  equipment: BoardEquipment[];
  inProcess: number;
  waiting: number;
  why: OperationState[];
}

export interface BoardOperation {
  problemId: string;
  title: string;
  kind: string | null;
  repository: string;
  place: string;
  state: OperationState;
  detail: string | null;
  priority: number;
  since: string;
  equipment: string | null;
}

export interface BoardLot {
  repository: string;
  operations: BoardOperation[];
}

export interface BoardCounters {
  queued: number;
  inProcess: number;
  waiting: number;
  done: number;
  putAside: number;
  escalated: number;
  oldestQueuedSince: string | null;
  held: number;
}

export interface FlowBoard {
  places: string[];
  workshops: BoardWorkshop[];
  lots: BoardLot[];
  counters: BoardCounters;
}

// The dispatch list (ADR 0056): the line in the order it goes, and the operations in process
export interface HeldBy {
  by: string;
  at: string;
  reason: string;
}

export interface DispatchEntry {
  position: number;
  problemId: string;
  title: string;
  kind: string | null;
  repository: string;
  priority: number;
  rank: number;
  since: string;
  state: 'waitingTurn' | 'waitingBot' | 'held' | 'planning';
  detail: string | null;
  held: HeldBy | null;
  next: boolean;
}

export interface InProcessEntry {
  problemId: string;
  title: string;
  kind: string | null;
  repository: string;
  place: string;
  priority: number;
}

export interface DispatchView {
  line: DispatchEntry[];
  inProcess: InProcessEntry[];
}

// The traveler of an operation (ADR 0056): its steps one after the other, read from the audit trail
export interface TravelerStep {
  at: string;
  event: string;
  world: string | null;
  text: string | null;
  times: number;
}

export interface TravelerView {
  problemId: string;
  title: string;
  kind: string | null;
  repository: string;
  state: string;
  priority: number;
  note: string | null;
  steps: TravelerStep[];
}

// The times of the steps (ADR 0100): what the dashboard of the Metrics screen shows of a period, in seconds
export interface StepStat {
  world: string;
  kind: string | null;
  step: string;
  count: number;
  meanSeconds: number;
  p50Seconds: number;
  p90Seconds: number;
  maxSeconds: number;
  totalSeconds: number;
}

export interface CycleStat {
  kind: string | null;
  count: number;
  closed: number;
  failed: number;
  escalated: number;
  p50Seconds: number;
  p90Seconds: number;
  maxSeconds: number;
}

export interface SeriesPoint {
  at: string;
  closed: number;
  notClosed: number;
  p50Seconds: number;
}

export interface RunningStep {
  problemId: string;
  world: string;
  kind: string | null;
  repository: string | null;
  step: string;
  elapsedSeconds: number;
}

export interface BarPart {
  world: string;
  step: string;
  offsetSeconds: number;
  seconds: number;
  outcome: string;
}

export interface ProblemBar {
  problemId: string;
  kind: string | null;
  repository: string | null;
  outcome: string;
  startedAt: string;
  totalSeconds: number;
  parts: BarPart[];
}

export interface MetricsReport {
  from: string;
  to: string;
  bucketSeconds: number;
  steps: StepStat[];
  cycles: CycleStat[];
  series: SeriesPoint[];
  running: RunningStep[];
  recent: ProblemBar[];
}
