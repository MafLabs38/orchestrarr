import { useState } from 'react';

import Alert from 'Components/Alert';
import CapabilityHint from 'Components/CapabilityHint';
import PageContent from 'Components/Page/PageContent';
import PageContentBody from 'Components/Page/PageContentBody';
import PageHeading from 'Components/Page/PageHeading';
import useNow from 'Helpers/Hooks/useNow';
import { kinds } from 'Helpers/Props/kinds';
import type { MetricsReport } from 'typings/api';
import { formatDuration } from 'Utilities/formatTime';
import translate from 'Utilities/translate';

import styles from './MetricsPage.module.css';
import Recent from './Recent';
import Running from './Running';
import Series from './Series';
import { kindName } from './stepNames';
import Tiles from './Tiles';
import { type Period, periods, useMetrics } from './useMetrics';
import WorldTable from './WorldTable';

function periodName(hours: Period): string {
  switch (hours) {
    case 1:
      return translate('MetricsPeriodHour');
    case 24:
      return translate('MetricsPeriodDay');
    case 168:
      return translate('MetricsPeriodWeek');
    default:
      return translate('MetricsPeriodMonth');
  }
}

// The steps of the problems as a production line is measured (ADR 0100): the time of each step, per world and per kind of problem, over a period
function Dashboard({ report, hours }: Readonly<{ report: MetricsReport; hours: Period }>) {
  const now = useNow(1_000);
  const worlds = [...new Set(report.steps.map((stat) => stat.world))];
  const sinceRead = Math.max(0, (now - Date.parse(report.to)) / 1000);
  return (
    <div className={styles.board}>
      <Tiles report={report} />
      <section className={styles.section} aria-label={translate('MetricsRunningTitle')}>
        <h3 className={styles.title}>{translate('MetricsRunningTitle')}</h3>
        <Running steps={report.running} extraSeconds={sinceRead} />
      </section>
      <section className={styles.section} aria-label={translate('MetricsSeriesTitle')}>
        <h3 className={styles.title}>{translate('MetricsSeriesTitle')}</h3>
        <Series series={report.series} hours={hours} />
      </section>
      <section className={styles.section} aria-label={translate('MetricsCyclesTitle')}>
        <h3 className={styles.title}>{translate('MetricsCyclesTitle')}</h3>
        {report.cycles.length === 0 ? (
          <CapabilityHint>{translate('MetricsNoCycles')}</CapabilityHint>
        ) : (
          <CyclesTable cycles={report.cycles} />
        )}
      </section>
      <section className={styles.section} aria-label={translate('MetricsWorldsTitle')}>
        <h3 className={styles.title}>{translate('MetricsWorldsTitle')}</h3>
        {worlds.length === 0 ? (
          <CapabilityHint>{translate('MetricsNoSteps')}</CapabilityHint>
        ) : (
          <div className={styles.worlds}>
            {worlds.map((world) => (
              <WorldTable key={world} world={world} steps={report.steps.filter((stat) => stat.world === world)} />
            ))}
          </div>
        )}
      </section>
      <section className={styles.section} aria-label={translate('MetricsRecentTitle')}>
        <h3 className={styles.title}>{translate('MetricsRecentTitle')}</h3>
        <Recent problems={report.recent} />
      </section>
    </div>
  );
}

function CyclesTable({ cycles }: Readonly<{ cycles: MetricsReport['cycles'] }>) {
  return (
    <table className={styles.table}>
      <thead>
        <tr>
          <th scope="col">{translate('MetricsColKind')}</th>
          <th scope="col">{translate('MetricsColCount')}</th>
          <th scope="col">{translate('MetricsColEnds')}</th>
          <th scope="col">{translate('MetricsColMedian')}</th>
          <th scope="col">{translate('MetricsColP90')}</th>
          <th scope="col">{translate('MetricsColMax')}</th>
        </tr>
      </thead>
      <tbody>
        {cycles.map((cycle) => (
          <tr key={cycle.kind ?? ''}>
            <td>{kindName(cycle.kind)}</td>
            <td>{cycle.count}</td>
            <td>
              {translate('MetricsEnds', { closed: cycle.closed, failed: cycle.failed, escalated: cycle.escalated })}
            </td>
            <td>{formatDuration(cycle.p50Seconds)}</td>
            <td>{formatDuration(cycle.p90Seconds)}</td>
            <td>{formatDuration(cycle.maxSeconds)}</td>
          </tr>
        ))}
      </tbody>
    </table>
  );
}

export default function MetricsPage() {
  const [hours, setHours] = useState<Period>(24);
  const { data: report, error, isPending } = useMetrics(hours);
  return (
    <PageContent title={translate('Metrics')}>
      <PageContentBody>
        <PageHeading title={translate('Metrics')} description={translate('MetricsDescription')} />
        <fieldset className={styles.periods}>
          <legend className={styles.hidden}>{translate('MetricsPeriod')}</legend>
          {periods.map((period) => (
            <button
              key={period}
              type="button"
              className={styles.period}
              aria-pressed={period === hours}
              onClick={() => setHours(period)}
            >
              {periodName(period)}
            </button>
          ))}
        </fieldset>
        {isPending ? <CapabilityHint>{translate('Loading')}</CapabilityHint> : null}
        {error ? <Alert kind={kinds.DANGER}>{translate('CannotReadMetrics', { error: error.message })}</Alert> : null}
        {report ? <Dashboard report={report} hours={hours} /> : null}
      </PageContentBody>
    </PageContent>
  );
}
