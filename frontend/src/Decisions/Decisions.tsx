import { useState } from 'react';

import Alert from 'Components/Alert';
import Button from 'Components/Button';
import CapabilityHint from 'Components/CapabilityHint';
import PageContent from 'Components/Page/PageContent';
import PageContentBody from 'Components/Page/PageContentBody';
import PageHeading from 'Components/Page/PageHeading';
import PageToolbar from 'Components/Page/PageToolbar';
import * as icons from 'Helpers/Props/icons';
import { kinds } from 'Helpers/Props/kinds';
import { iconSizes } from 'Helpers/Props/sizes';
import useSystemStatus from 'System/useSystemStatus';
import type { Ceiling, ProblemRow, ProblemsReport, WorkshopVerdict } from 'typings/api';
import {
  describeCeiling,
  describeError,
  describeNature,
  describeProblem,
  describeProblemKind,
  describeProblemKindShort,
  describeWhyShort,
  describeWorkshop,
} from 'Utilities/describe';
import formatTime from 'Utilities/formatTime';
import translate from 'Utilities/translate';

import styles from './Decisions.module.css';
import History from './History';
import ProblemTable, { isActionable } from './ProblemTable';
import SelectionBar from './SelectionBar';
import { type Sort, sortRows } from './sortRows';
import TakenDecisions from './TakenDecisions';
import useProblems, { isToTake, useRefreshProblems, useSkipProblems } from './useProblems';

// What a row of the decisions can reach: a row that reaches nothing is never one of them (it is told in the bell)
const ceilingOrder: Ceiling[] = ['production', 'mergeIntoDevelop', 'repair', 'qualification'];
const workshopOrder: WorkshopVerdict[] = ['fails', 'passes', 'repaired', 'unknown'];
export default function Decisions() {
  const { data: report, error, isPending } = useProblems();
  const refresh = useRefreshProblems();

  return (
    <PageContent title={translate('Decisions')}>
      <PageToolbar>
        <Button onClick={() => refresh.mutate()} disabled={refresh.isPending}>
          <icons.REFRESH size={iconSizes.MEDIUM} aria-hidden="true" />
          {translate('Refresh')}
        </Button>
      </PageToolbar>
      <PageContentBody>
        <PageHeading title={translate('Decisions')} description={translate('DecisionsDescription')} />
        {isPending ? <CapabilityHint>{translate('Loading')}</CapabilityHint> : null}
        {error ? <Alert kind={kinds.DANGER}>{translate('CannotReadFleet', { error: error.message })}</Alert> : null}
        {report ? <Table report={report} /> : null}
      </PageContentBody>
    </PageContent>
  );
}

interface Filters {
  application: string;
  type: string;
  goesUp: string;
  workshop: string;
  text: string;
}

const noFilters: Filters = { application: '', type: '', goesUp: '', workshop: '', text: '' };

function matches(row: ProblemRow, filters: Filters): boolean {
  return (
    (!filters.application || row.application === filters.application) &&
    (!filters.type || row.kind === filters.type) &&
    (!filters.goesUp || row.goesUpTo === filters.goesUp) &&
    (!filters.workshop || row.workshop === filters.workshop) &&
    (!filters.text || `${row.application} ${describeProblem(row)}`.toLowerCase().includes(filters.text.toLowerCase()))
  );
}

function Table({ report }: Readonly<{ report: ProblemsReport }>) {
  if (report.error && report.rows.length === 0) {
    return <Alert kind={kinds.DANGER}>{translate('CannotReadFleet', { error: describeError(report.error) })}</Alert>;
  }

  return (
    <>
      {report.stale && report.error ? (
        <Alert kind={kinds.WARNING}>
          {translate('ShowingLastRead', {
            time: formatTime(report.readAt) ?? translate('Never'),
            error: describeError(report.error),
          })}
        </Alert>
      ) : null}
      <Problems report={report} />
    </>
  );
}

function Problems({ report: all }: Readonly<{ report: ProblemsReport }>) {
  // The decisions to take: a row that was validated is a decision taken, shown below with what became of it (ADR 0056)
  const report = { ...all, rows: all.rows.filter(isToTake) };
  const { data: status } = useSystemStatus();
  const [filters, setFilters] = useState<Filters>(noFilters);
  // The selection remembers the commit that was shown: a row whose pull request moved since is no longer what was chosen
  const [chosenAt, setChosenAt] = useState<Record<string, string>>({});
  const [stops, setStops] = useState<Record<string, boolean>>({});
  const [sort, setSort] = useState<Sort | null>(null);
  const skip = useSkipProblems();

  const numbers = new Map(report.rows.map((row, index) => [row.id, index + 1]));
  const shown = sortRows(
    report.rows.filter((row) => matches(row, filters)),
    numbers,
    sort,
    (row) => ({
      type: describeProblemKindShort(row.kind),
      nature: describeNature(row.nature),
      problem: describeProblem(row),
      why: describeWhyShort(row.why),
    }),
  );
  const chosen = report.rows.filter((row) => isActionable(row) && chosenAt[row.id] === (row.headSha ?? ''));
  const selected = new Set(chosen.map((row) => row.id));
  const applications = [...new Set(report.rows.map((row) => row.application))].sort((a, b) => a.localeCompare(b));
  const types = [...new Set(report.rows.map((row) => row.kind))];
  const set = (change: Partial<Filters>) => setFilters((current) => ({ ...current, ...change }));

  // The commit shown when the row was chosen is what the approval is bound to
  const choose = (rowsToChange: ProblemRow[], on: boolean) =>
    setChosenAt((current) => {
      const changed = new Set(rowsToChange.map((row) => row.id));
      const next = Object.fromEntries(Object.entries(current).filter(([id]) => !changed.has(id)));
      for (const row of rowsToChange) {
        if (on && isActionable(row)) {
          next[row.id] = row.headSha ?? '';
        }
      }
      return next;
    });
  const select = (row: ProblemRow, on: boolean) => choose([row], on);
  const selectAll = (on: boolean) => choose(shown.filter(isActionable), on);

  // Nothing left to decide is when the decisions taken matter most (a large selection was just validated): only the table of the decisions to take gives way to the notice
  return (
    <>
      {report.rows.length === 0 ? (
        <CapabilityHint>
          {translate(report.sourceKind === 'none' ? 'NoSourceConfigured' : 'NothingToDecide')}
        </CapabilityHint>
      ) : (
        <>
          <div className={styles.controls}>
            <label className={styles.filter}>
              {translate('FilterApplication')}
              <select value={filters.application} onChange={(event) => set({ application: event.target.value })}>
                <option value="">{translate('FilterAnyApplication')}</option>
                {applications.map((application) => (
                  <option key={application} value={application}>
                    {application}
                  </option>
                ))}
              </select>
            </label>
            <label className={styles.filter}>
              {translate('FilterType')}
              <select value={filters.type} onChange={(event) => set({ type: event.target.value })}>
                <option value="">{translate('FilterAnyType')}</option>
                {types.map((type) => (
                  <option key={type} value={type}>
                    {describeProblemKind(type)}
                  </option>
                ))}
              </select>
            </label>
            <label className={styles.filter}>
              {translate('FilterWorkshop')}
              <select value={filters.workshop} onChange={(event) => set({ workshop: event.target.value })}>
                <option value="">{translate('FilterAnyWorkshop')}</option>
                {workshopOrder.map((verdict) => (
                  <option key={verdict} value={verdict}>
                    {describeWorkshop(verdict)}
                  </option>
                ))}
              </select>
            </label>
            <label className={styles.filter}>
              {translate('FilterGoesUp')}
              <select value={filters.goesUp} onChange={(event) => set({ goesUp: event.target.value })}>
                <option value="">{translate('FilterAnyGoesUp')}</option>
                {ceilingOrder.map((ceiling) => (
                  <option key={ceiling} value={ceiling}>
                    {describeCeiling(ceiling)}
                  </option>
                ))}
              </select>
            </label>
            <input
              className={styles.search}
              type="search"
              placeholder={translate('SearchProblems')}
              aria-label={translate('SearchProblems')}
              value={filters.text}
              onChange={(event) => set({ text: event.target.value })}
            />
            <span className={styles.count}>
              {translate('ProblemsShown', { shown: shown.length, total: report.rows.length, selected: chosen.length })}
              {report.skipped > 0 ? ` · ${translate('SkippedCount', { count: report.skipped })}` : ''}
            </span>
          </div>
          {skip.isError ? <Alert kind={kinds.DANGER}>{translate('SkipRefused')}</Alert> : null}
          {shown.length === 0 ? (
            <CapabilityHint>{translate('NoProblemMatches')}</CapabilityHint>
          ) : (
            <ProblemTable
              rows={shown}
              numbers={numbers}
              selected={selected}
              stops={stops}
              sort={sort}
              onSort={setSort}
              onSelect={select}
              onSelectAll={selectAll}
              onStop={(row, stop) => setStops((current) => ({ ...current, [row.id]: stop }))}
              onSkip={
                status?.approvals.isOperator
                  ? (row) => {
                      if (!skip.isPending) {
                        skip.mutate([row]);
                      }
                    }
                  : undefined
              }
            />
          )}
        </>
      )}
      <TakenDecisions />
      <SetAside canDecide={status?.approvals.isOperator ?? false} />
      {/* Last, as it sticks to the bottom of the page; kept when nothing is left to decide, so the answer to the validation that emptied the table stays in view */}
      <SelectionBar
        chosen={chosen}
        descriptionsVersion={report.descriptionsVersion}
        stops={stops}
        requiresSecondFactor={status?.approvals.requiresSecondFactor ?? true}
        isOperator={status?.approvals.isOperator ?? false}
        onDone={() => setChosenAt({})}
      />
    </>
  );
}

// The rows set aside (which can be taken back) and the approvals of the first design: read only when it is opened
function SetAside({ canDecide }: Readonly<{ canDecide: boolean }>) {
  const [open, setOpen] = useState(false);
  return (
    <details className={styles.setAside} onToggle={(event) => setOpen(event.currentTarget.open)}>
      <summary>{translate('SetAsideAndEarlier')}</summary>
      {open ? <History canDecide={canDecide} /> : null}
    </details>
  );
}
