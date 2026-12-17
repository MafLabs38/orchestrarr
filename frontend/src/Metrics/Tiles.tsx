import type { MetricsReport } from 'typings/api';
import { formatDuration } from 'Utilities/formatTime';
import translate from 'Utilities/translate';

import styles from './Tiles.module.css';

// The four numbers of the period: how many problems ended, how many were closed, how long the middle one took, and what runs now
export default function Tiles({ report }: Readonly<{ report: MetricsReport }>) {
  const ended = report.cycles.reduce((sum, cycle) => sum + cycle.count, 0);
  const closed = report.cycles.reduce((sum, cycle) => sum + cycle.closed, 0);
  const slowest = report.cycles.reduce((max, cycle) => Math.max(max, cycle.p90Seconds), 0);
  const notClosed = ended - closed;
  return (
    <ul className={styles.tiles}>
      <li className={styles.tile}>
        <span className={styles.value}>{ended}</span>
        <span className={styles.label}>{translate('MetricsTileEnded')}</span>
      </li>
      <li className={styles.tile}>
        <span className={styles.value}>{ended === 0 ? '–' : `${Math.round((closed / ended) * 100)} %`}</span>
        <span className={styles.label}>{translate('MetricsTileClosed')}</span>
      </li>
      <li className={styles.tile}>
        <span className={styles.value}>{notClosed}</span>
        <span className={styles.label}>{translate('MetricsTileNotClosed')}</span>
      </li>
      <li className={styles.tile}>
        <span className={styles.value}>{ended === 0 ? '–' : formatDuration(slowest)}</span>
        <span className={styles.label}>{translate('MetricsTileSlowest')}</span>
      </li>
      <li className={styles.tile}>
        <span className={styles.value}>{report.running.length}</span>
        <span className={styles.label}>{translate('MetricsTileRunning')}</span>
      </li>
    </ul>
  );
}
