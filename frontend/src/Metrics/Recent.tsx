import { lotName } from 'Flow/operationState';
import type { ProblemBar } from 'typings/api';
import { formatDuration } from 'Utilities/formatTime';
import translate from 'Utilities/translate';

import styles from './Recent.module.css';
import { stepColor } from './stepColor';
import { kindName, stepName, worldName } from './stepNames';

// The last problems that ended, each as one bar of its steps one after the other: where the time of a problem went
export default function Recent({ problems }: Readonly<{ problems: ProblemBar[] }>) {
  if (problems.length === 0) {
    return <p className={styles.none}>{translate('MetricsNoRecent')}</p>;
  }
  const longest = Math.max(1, ...problems.map((problem) => problem.totalSeconds));
  const used = [...new Set(problems.flatMap((problem) => problem.parts.map((part) => part.step)))];
  return (
    <div className={styles.recent}>
      <ul className={styles.list}>
        {problems.map((problem) => (
          <li key={`${problem.problemId}|${problem.startedAt}`} className={styles.row}>
            <span className={styles.name} title={problem.problemId}>
              {kindName(problem.kind)}
              {problem.repository ? ` · ${lotName(problem.repository)}` : ''}
            </span>
            <span
              className={styles.track}
              role="img"
              aria-label={translate('MetricsBarLabel', {
                time: formatDuration(problem.totalSeconds),
                outcome: problem.outcome,
              })}
            >
              <span className={styles.scale} style={{ width: `${(problem.totalSeconds / longest) * 100}%` }}>
                {problem.parts.map((part) => (
                  <span
                    key={`${part.world}|${part.step}|${part.offsetSeconds}`}
                    className={styles.part}
                    title={`${worldName(part.world)} · ${stepName(part.step)}: ${formatDuration(part.seconds)}`}
                    style={{
                      left: `${(part.offsetSeconds / Math.max(problem.totalSeconds, 1)) * 100}%`,
                      width: `${Math.max((part.seconds / Math.max(problem.totalSeconds, 1)) * 100, 0.6)}%`,
                      background: stepColor(part.step),
                    }}
                  />
                ))}
              </span>
            </span>
            <span className={styles.total} data-outcome={problem.outcome}>
              {formatDuration(problem.totalSeconds)}
            </span>
          </li>
        ))}
      </ul>
      <p className={styles.legend}>
        {used.map((step) => (
          <span key={step} className={styles.key}>
            <span className={styles.swatch} style={{ background: stepColor(step) }} aria-hidden="true" />
            {stepName(step)}
          </span>
        ))}
      </p>
    </div>
  );
}
