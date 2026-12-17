import type { SeriesPoint } from 'typings/api';
import { formatDuration } from 'Utilities/formatTime';
import translate from 'Utilities/translate';

import styles from './Series.module.css';

const width = 600;
const height = 150;
const top = 14;
const bottom = 22;

// The period in buckets: the problems that ended in each (closed above the others) and the median of their cycle time as a line
export default function Series({ series, hours }: Readonly<{ series: SeriesPoint[]; hours: number }>) {
  const maxCount = Math.max(1, ...series.map((point) => point.closed + point.notClosed));
  const maxTime = Math.max(1, ...series.map((point) => point.p50Seconds));
  const step = width / Math.max(series.length, 1);
  const plot = height - top - bottom;
  const line = series
    .map((point, index) =>
      point.p50Seconds > 0 ? `${index * step + step / 2},${top + plot - (point.p50Seconds / maxTime) * plot}` : null,
    )
    .filter((value): value is string => value !== null)
    .join(' ');
  const total = series.reduce((sum, point) => sum + point.closed + point.notClosed, 0);
  return (
    <figure className={styles.series}>
      <figcaption className={styles.hidden}>{translate('MetricsSeriesLabel', { total, hours })}</figcaption>
      <svg viewBox={`0 0 ${width} ${height}`} aria-hidden="true" className={styles.chart}>
        <line x1="0" x2={width} y1={top + plot} y2={top + plot} className={styles.axis} />
        {series.map((point, index) => {
          const closed = (point.closed / maxCount) * plot;
          const other = (point.notClosed / maxCount) * plot;
          const x = index * step + step * 0.15;
          return (
            <g key={point.at}>
              <title>
                {new Date(point.at).toLocaleString()}:{' '}
                {translate('MetricsSeriesPoint', {
                  closed: point.closed,
                  other: point.notClosed,
                  median: formatDuration(point.p50Seconds),
                })}
              </title>
              <rect x={x} y={top + plot - closed} width={step * 0.7} height={closed} className={styles.closed} />
              <rect x={x} y={top + plot - closed - other} width={step * 0.7} height={other} className={styles.other} />
            </g>
          );
        })}
        {line ? <polyline points={line} className={styles.median} /> : null}
        <text x="0" y="10" className={styles.scale}>
          {translate('MetricsScaleCount', { n: maxCount })}
        </text>
        <text x={width} y="10" textAnchor="end" className={styles.scale}>
          {translate('MetricsScaleMedian', { time: formatDuration(maxTime) })}
        </text>
        <text x="0" y={height - 6} className={styles.scale}>
          {translate('MetricsSeriesFrom', { time: series[0] ? new Date(series[0].at).toLocaleString() : '' })}
        </text>
        <text x={width} y={height - 6} textAnchor="end" className={styles.scale}>
          {translate('MetricsSeriesNow')}
        </text>
      </svg>
      <p className={styles.legend}>
        <span className={styles.keyClosed}>{translate('MetricsLegendClosed')}</span>
        <span className={styles.keyOther}>{translate('MetricsLegendNotClosed')}</span>
        <span className={styles.keyMedian}>{translate('MetricsLegendMedian')}</span>
      </p>
    </figure>
  );
}
