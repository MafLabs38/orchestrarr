import type { ProblemKind } from 'typings/api';
import { describeProblemKind } from 'Utilities/describe';
import translate from 'Utilities/translate';

const stepKeys = {
  cycle: 'MetricsStepCycle',
  waiting: 'MetricsStepWaiting',
  planning: 'MetricsStepPlanning',
  work: 'MetricsStepWork',
  judgement: 'MetricsStepJudgement',
  act: 'MetricsStepAct',
  handoff: 'MetricsStepHandoff',
  fetch: 'MetricsStepFetch',
  'base-run': 'MetricsStepBaseRun',
  'prepare-agent': 'MetricsStepPrepareAgent',
  agent: 'MetricsStepAgent',
  proof: 'MetricsStepProof',
  'pipeline-wait': 'MetricsStepPipelineWait',
  'release-wait': 'MetricsStepReleaseWait',
  'smoke-wait': 'MetricsStepSmokeWait',
  'source-wait': 'MetricsStepSourceWait',
} as const;

// A step has a plain name; a step this screen does not know yet (a newer host) is shown as the host names it, never hidden
export function stepName(step: string): string {
  return step in stepKeys ? translate(stepKeys[step as keyof typeof stepKeys]) : step;
}

const worlds = {
  Staging: 'FlowWorkshopStaging',
  Git: 'FlowWorkshopForge',
  Release: 'FlowWorkshopRelease',
  Control: 'MetricsWorldControl',
} as const;

export function worldName(world: string): string {
  return world in worlds ? translate(worlds[world as keyof typeof worlds]) : world;
}

// The server names a kind in camel case; a kind that is not known is shown as it is
export function kindName(kind: string | null): string {
  if (!kind) {
    return translate('MetricsNoKind');
  }
  const camel = kind.charAt(0).toLowerCase() + kind.slice(1);
  try {
    return describeProblemKind(camel as ProblemKind);
  } catch {
    return kind;
  }
}
