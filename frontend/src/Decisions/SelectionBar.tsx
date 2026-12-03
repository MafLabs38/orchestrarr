import type { FormEvent } from 'react';

import Alert from 'Components/Alert';
import Button from 'Components/Button';
import { kinds } from 'Helpers/Props/kinds';
import { usePlanStatus, useValidatePlan } from 'Missions/useMissions';
import type { ProblemRow, ValidatedProblem } from 'typings/api';
import { describePlanRefusal } from 'Utilities/describe';
import translate from 'Utilities/translate';

import styles from './SelectionBar.module.css';

interface SelectionBarProps {
  chosen: ProblemRow[];
  stops: Readonly<Record<string, boolean>>;
  isOperator: boolean;
  onDone: () => void;
}

// What the validation of the selection will do, application by application: one batch each, built and qualified once
function planLines(chosen: ProblemRow[], stops: Readonly<Record<string, boolean>>): string[] {
  const apps = [...new Set(chosen.map((row) => row.application))];
  return apps.flatMap((app) => {
    const all = chosen.filter((row) => row.application === app);
    const repairing = all.filter((row) => row.goesUpTo === 'repair');
    const rows = all.filter((row) => row.goesUpTo !== 'repair');
    const lines = repairing.length > 0 ? [translate('PlanRepair', { app, count: repairing.length })] : [];
    if (rows.length === 0) {
      return lines;
    }
    const promotes = rows.some((row) => row.goesUpTo === 'production' && !stops[row.id]);
    const merges = rows.some((row) => row.goesUpTo === 'mergeIntoDevelop' || row.goesUpTo === 'production');
    let key: 'PlanQualifyOnly' | 'PlanMerge' | 'PlanPromote' = 'PlanQualifyOnly';
    if (promotes) {
      key = 'PlanPromote';
    } else if (merges) {
      key = 'PlanMerge';
    }
    return [...lines, translate(key, { app, count: rows.length })];
  });
}

function started(problems: { missionId: string | null }[]): number {
  return problems.filter((problem) => problem.missionId).length;
}

function queued(problems: { queued?: boolean }[]): number {
  return problems.filter((problem) => problem.queued).length;
}

function planning(problems: { planning?: boolean }[]): number {
  return problems.filter((problem) => problem.planning).length;
}

// What came of the validation through the plan: how many problems started, and why each of the others did not
function PlanResult({ problems }: Readonly<{ problems: ValidatedProblem[] }>) {
  const count = started(problems);
  const waiting = queued(problems);
  const planned = planning(problems);
  return (
    <>
      <Alert kind={count + waiting + planned > 0 ? kinds.SUCCESS : kinds.WARNING}>
        {planned > 0 ? translate('PlanValidatedPlanning', { count: planned }) : null}
        {count > 0 ? translate('PlanValidated', { count }) : null}
        {count + waiting + planned === 0 ? translate('PlanNothingStarted') : null}
        {waiting > 0 ? ` ${translate('PlanQueued', { count: waiting })}` : null}
      </Alert>
      {problems
        .filter((problem) => problem.refusal)
        .map((problem) => (
          <div key={problem.rowId} className={styles.muted}>
            {problem.rowId}: {describePlanRefusal(problem.refusal ?? '')}
            {problem.detail ? ` (${problem.detail})` : null}
          </div>
        ))}
    </>
  );
}

function summary(problems: number, apps: number): string {
  if (apps === 1) {
    return problems === 1 ? translate('SelectionSummaryOne') : translate('SelectionSummaryOneApp', { problems });
  }
  return translate('SelectionSummary', { problems, apps });
}

// The selection and the one code that validates it: the server computes the plan again, this only says what was chosen.
export default function SelectionBar({
  chosen,
  stops,
  isOperator,
  onDone,
}: Readonly<SelectionBarProps>) {
  const plan = useValidatePlan();
  const planStatus = usePlanStatus();
  const viaMissions = planStatus.data?.available === true;
  const apps = new Set(chosen.map((row) => row.application)).size;
  const canSubmit = isOperator && chosen.length > 0 && !plan.isPending && viaMissions;

  function submit(event: FormEvent) {
    event.preventDefault();
    plan.mutate(
      chosen.map((row) => ({ id: row.id, headSha: row.headSha ?? '', stopBeforeProduction: stops[row.id] ?? false })),
      { onSuccess: onDone },
    );
  }

  return (
    <form className={styles.bar} onSubmit={submit} aria-label={translate('ValidateSelection')}>
      <div className={styles.plan}>
        {chosen.length === 0 ? (
          <span className={styles.muted}>{translate('SelectionNone')}</span>
        ) : (
          <>
            <strong>{summary(chosen.length, apps)}</strong>
            {planLines(chosen, stops).map((line) => (
              <div key={line} className={styles.muted}>
                {line}
              </div>
            ))}
          </>
        )}
        {isOperator ? null : <div className={styles.muted}>{translate('OnlyOperatorsValidate')}</div>}
        {plan.isSuccess ? <PlanResult problems={plan.data.problems} /> : null}
        {plan.isError ? <Alert kind={kinds.DANGER}>{translate('PlanNotValidated')}</Alert> : null}
        {planStatus.isSuccess && !viaMissions ? <Alert kind={kinds.WARNING}>{translate('PlanUnavailable')}</Alert> : null}
      </div>
      <Button type="submit" kind={kinds.PRIMARY} disabled={!canSubmit}>
        {plan.isPending ? translate('PlanPlanning', { count: chosen.length }) : translate('ValidateSelection')}
      </Button>
    </form>
  );
}
