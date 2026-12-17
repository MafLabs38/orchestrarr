import { lotName } from 'Flow/operationState';
import type { RunningStep } from 'typings/api';
import { formatDuration } from 'Utilities/formatTime';
import translate from 'Utilities/translate';

import styles from './Running.module.css';
import { stepColor } from './stepColor';
import { kindName, stepName, worldName } from './stepNames';

// What is being timed right now: the steps that have begun and not ended, the longest first, counting as they go
export default function Running({ steps, extraSeconds }: Readonly<{ steps: RunningStep[]; extraSeconds: number }>) {
  if (steps.length === 0) {
    return <p className={styles.none}>{translate('MetricsNothingRunning')}</p>;
  }
  return (
    <ul className={styles.list}>
      {steps.map((step) => (
        <li key={`${step.problemId}|${step.world}|${step.step}`} className={styles.item}>
          <span className={styles.dot} style={{ background: stepColor(step.step) }} aria-hidden="true" />
          <span className={styles.what}>
            <strong>{stepName(step.step)}</strong> · {worldName(step.world)}
          </span>
          <span className={styles.on}>
            {kindName(step.kind)}
            {step.repository ? ` · ${lotName(step.repository)}` : ''}
          </span>
          <span className={styles.time}>{formatDuration(step.elapsedSeconds + extraSeconds)}</span>
        </li>
      ))}
    </ul>
  );
}
