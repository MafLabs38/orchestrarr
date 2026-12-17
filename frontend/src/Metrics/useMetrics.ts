import useApiQuery, { refreshIntervalMs } from 'Helpers/Hooks/useApiQuery';
import type { MetricsReport } from 'typings/api';

export const metricsPath = '/api/v1/metrics/steps';

// The periods of the dashboard, in hours: the host reads at most thirty days
export const periods = [1, 24, 168, 720] as const;
export type Period = (typeof periods)[number];

// The host announces every step that begins or ends (the metrics topic), so this reads again at once; the interval is only a fallback
export function useMetrics(hours: Period) {
  return useApiQuery<MetricsReport>(`${metricsPath}?hours=${hours}`, { refetchInterval: refreshIntervalMs });
}
