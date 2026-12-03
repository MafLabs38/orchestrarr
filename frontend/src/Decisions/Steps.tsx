import type { ProblemRow } from 'typings/api';
import translate from 'Utilities/translate';

import styles from './Steps.module.css';

type StepKey = 'validate' | 'merge' | 'production';

// What selecting the row will do, step by step. It mirrors what the server approves for this ceiling; the server computes it again.
export function stepsOf(row: ProblemRow, stops: boolean): StepKey[] {
  switch (row.goesUpTo) {
    case 'qualification':
      return ['validate'];
    case 'mergeIntoDevelop':
      return ['validate', 'merge'];
    case 'production':
      return stops ? ['validate', 'merge'] : ['validate', 'merge', 'production'];
    default:
      return [];
  }
}

const short: Record<StepKey, Parameters<typeof translate>[0]> = {
  validate: 'PlanStepValidate',
  merge: 'PlanStepMerge',
  production: 'PlanStepProduction',
};

const long: Record<StepKey, Parameters<typeof translate>[0]> = {
  validate: 'StepChipValidate',
  merge: 'StepChipMerge',
  production: 'StepChipProduction',
};

// The plan of a row on one line: numbered steps. The full sentence of each is its tooltip.
export default function Steps({ row, stops }: Readonly<{ row: ProblemRow; stops: boolean }>) {
  const steps = stepsOf(row, stops);
  if (steps.length === 0) {
    return <span className={styles.none}>{translate('StepsNone')}</span>;
  }
  return (
    <ol className={styles.steps}>
      {steps.map((step, index) => (
        <li key={step} className={styles.step} title={translate(long[step])}>
          <span className={styles.number}>{index + 1}</span>
          {translate(short[step])}
        </li>
      ))}
    </ol>
  );
}
