import { describe, expect, it } from 'vitest';

import type { BoardOperation, ProblemRow } from 'typings/api';

import { rowsToValidateAgain } from './TakenDecisions';

const row = (id: string, more: Partial<ProblemRow> = {}): ProblemRow =>
  ({
    id,
    problemId: `p-${id}`,
    application: 'example/shop',
    source: 'example/shop',
    goesUpTo: 'production',
    inProgress: false,
    headSha: null,
    ...more,
  }) as ProblemRow;

const operation = (problemId: string): BoardOperation =>
  ({ problemId, repository: 'example/shop', state: 'escalated' }) as BoardOperation;

describe('rowsToValidateAgain', () => {
  it('sends the own row of a problem that is not a lot', () => {
    const rows = [row('a'), row('b')];
    expect(rowsToValidateAgain(operation('p-a'), rows).map((chosen) => chosen.id)).toEqual(['a']);
  });

  it('sends the rows a lot carries with the rows of its repository that are decisions to take', () => {
    const rows = [
      row('kept', { lot: 'p-lot', inProgress: true }),
      row('dropped'),
      row('elsewhere', { source: 'example/other', application: 'example/other' }),
      row('busy', { inProgress: true }),
      row('done', { recentlyDone: true }),
      row('nothing', { goesUpTo: 'noAction' }),
    ];
    expect(rowsToValidateAgain(operation('p-lot'), rows).map((chosen) => chosen.id)).toEqual(['kept', 'dropped']);
  });

  it('sends nothing when the table has no row left for the decision', () => {
    expect(rowsToValidateAgain(operation('p-lot'), [row('free')])).toEqual([]);
    expect(rowsToValidateAgain(operation('p-a'), [row('a', { goesUpTo: 'noAction' })])).toEqual([]);
  });
});
