import type { StepStat } from 'typings/api';
import { formatDuration } from 'Utilities/formatTime';
import translate from 'Utilities/translate';

import { stepColor } from './stepColor';
import { kindName, stepName, worldName } from './stepNames';
import styles from './WorldTable.module.css';

// One panel per world: for each kind of problem and each step the world took, how many times and how long (median, 90th percentile, longest)
export default function WorldTable({ world, steps }: Readonly<{ world: string; steps: StepStat[] }>) {
  const slowest = Math.max(1, ...steps.map((stat) => stat.p90Seconds));
  const total = steps.reduce((sum, stat) => sum + stat.totalSeconds, 0);
  return (
    <section className={styles.panel} aria-label={worldName(world)}>
      <h3 className={styles.title}>{worldName(world)}</h3>
      <p className={styles.sum}>{translate('MetricsWorldTotal', { time: formatDuration(total) })}</p>
      <table className={styles.table}>
        <thead>
          <tr>
            <th scope="col">{translate('MetricsColKind')}</th>
            <th scope="col">{translate('MetricsColStep')}</th>
            <th scope="col" className={styles.num}>
              {translate('MetricsColCount')}
            </th>
            <th scope="col" className={styles.num}>
              {translate('MetricsColMedian')}
            </th>
            <th scope="col" className={styles.num}>
              {translate('MetricsColP90')}
            </th>
            <th scope="col" className={styles.num}>
              {translate('MetricsColMax')}
            </th>
            <th scope="col">
              <span className={styles.hidden}>{translate('MetricsColBar')}</span>
            </th>
          </tr>
        </thead>
        <tbody>
          {steps.map((stat) => (
            <tr key={`${stat.kind}|${stat.step}`}>
              <td>{kindName(stat.kind)}</td>
              <td>{stepName(stat.step)}</td>
              <td className={styles.num}>{stat.count}</td>
              <td className={styles.num}>{formatDuration(stat.p50Seconds)}</td>
              <td className={styles.num}>{formatDuration(stat.p90Seconds)}</td>
              <td className={styles.num}>{formatDuration(stat.maxSeconds)}</td>
              <td className={styles.barCell}>
                <span
                  aria-hidden="true"
                  className={styles.bar}
                  style={{
                    width: `${Math.max((stat.p90Seconds / slowest) * 100, 2)}%`,
                    background: stepColor(stat.step),
                  }}
                />
              </td>
            </tr>
          ))}
        </tbody>
      </table>
    </section>
  );
}
