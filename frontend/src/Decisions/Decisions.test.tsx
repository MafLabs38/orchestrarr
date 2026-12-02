import { fireEvent, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';

import { problem, problemsReport, readerOnly, renderWithProviders, status, stubApi } from 'testUtils';
import type { HistoryLine, HistoryReport, ProblemRow, ProblemsReport } from 'typings/api';

import Decisions from './Decisions';

const head = (letter: string) => letter.repeat(40);
const rows: ProblemRow[] = [
  problem(),
  problem({
    id: 'pr:example/shop#1',
    description: 'lodash 4.17.4 → 4.17.21',
    updateClass: 'patch',
    checks: 'failing',
    goesUpTo: 'qualification',
    why: 'checksFailing',
    canStopBeforeProduction: false,
    pullRequest: 1,
    headSha: head('b'),
  }),
  problem({
    id: 'pr:example/web-portal#4',
    application: 'example/web-portal',
    workItemId: 'repository:example/web-portal',
    description: 'react 17.0.2 → 18.3.1',
    updateClass: 'major',
    goesUpTo: 'mergeIntoDevelop',
    why: 'updateClassStopsBeforeProduction',
    canStopBeforeProduction: false,
    pullRequest: 4,
    headSha: head('c'),
  }),
  problem({
    id: 'finding:repository:example/api:SecretScanningAlerts',
    workItemId: 'repository:example/api',
    application: 'example/api',
    kind: 'exposedSecret',
    description: '1',
    severity: 'warning',
    count: 1,
    updateClass: null,
    checks: null,
    url: null,
    pullRequest: null,
    headSha: null,
    goesUpTo: 'noAction',
    why: 'noActionDefined',
    canStopBeforeProduction: false,
  }),
];

// The tests that are not about the tabs look at every row in one place

function stub(
  report: ProblemsReport = problemsReport(rows),
  approvals: Record<string, unknown> = {},
  refused?: Response,
  history: HistoryReport = { lines: [], next: null },
  skipAnswer?: Response,
) {
  const fetchMock = vi.fn((input: string, init?: RequestInit) => {
    const path = String(input);
    const method = init?.method ?? 'GET';
    if (method === 'POST' && (path === '/api/v1/problems/skip' || path === '/api/v1/problems/unskip')) {
      return Promise.resolve(skipAnswer ?? new Response(JSON.stringify({ skipped: 1 }), { status: 200 }));
    }
    if (method === 'POST' && path === '/api/v1/problems/approve') {
      return Promise.resolve(refused ?? new Response(JSON.stringify({ approvals: [{}, {}] }), { status: 201 }));
    }
    const bodies: Record<string, unknown> = {
      '/api/v1/problems': report,
      '/api/v1/problems/history': history,
      '/api/v1/problems/history?state=skipped': {
        lines: history.lines.filter((line) => line.state === 'skipped'),
        next: null,
      },
      '/api/v1/system/status': status({}, { requiresSecondFactor: true, ...approvals }),
    };
    return Promise.resolve(
      path in bodies
        ? new Response(JSON.stringify(bodies[path]), { status: 200 })
        : new Response('{}', { status: 404 }),
    );
  });
  vi.stubGlobal('fetch', fetchMock);
  return fetchMock;
}

const posted = (fetchMock: ReturnType<typeof stub>) => {
  const call = fetchMock.mock.calls.find(([, init]) => (init as RequestInit | undefined)?.method === 'POST');
  return call
    ? (JSON.parse(String((call[1] as RequestInit).body)) as {
        rows: unknown[];
        secondFactorCode?: string;
        descriptionsVersion?: string;
      })
    : undefined;
};

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('Decisions', () => {
  it('says what each row really is in a few words and, in a bubble, what that is and what a tool of the pipeline does', async () => {
    stub(
      problemsReport([
        problem({ id: 'pr:example/shop#1', description: 'actions/checkout 3 → 7', nature: 'pipelineToolUpdate' }),
        problem({ id: 'pr:example/shop#2', description: 'actions/setup-ruby 1 → 2', nature: 'pipelineToolUpdate' }),
        problem({ id: 'pr:example/shop#3', description: 'lodash 4.17.4 → 4.17.21', nature: 'libraryUpdate' }),
        problem({ id: 'finding:example/shop:Secret', kind: 'exposedSecret', description: '1', nature: 'other' }),
      ]),
    );

    renderWithProviders(<Decisions />);

    expect(await screen.findAllByText('Pipeline tool')).toHaveLength(2);
    expect(screen.getAllByText('CI tool, not the application')).toHaveLength(2);
    expect(screen.getByText('Library')).toBeInTheDocument();
    expect(screen.queryByText(/fetches the code of the repository/)).not.toBeInTheDocument();
    await userEvent.click(screen.getByRole('button', { name: /What is example\/shop actions\/checkout 3 → 7/ }));
    expect(
      screen.getByText(/fetches the code of the repository at the start of every pipeline run/),
    ).toBeInTheDocument();
    expect(screen.getByRole('columnheader', { name: /What it is/ })).toBeInTheDocument();
  });

  it('shows one numbered line per problem: what it is, the forge and the workshop, the plan step by step and why in a few words', async () => {
    stub(problemsReport(rows));

    renderWithProviders(<Decisions />);

    expect(await screen.findByText('express 4.16.0 → 4.21.2')).toBeInTheDocument();
    const lines = within(screen.getByRole('table')).getAllByRole('row').slice(1);
    expect(lines).toHaveLength(3);
    expect(lines[0]).toHaveTextContent(/^1.*shop.*Update.*express 4.16.0 → 4.21.2.*1Validate2Merge3Prod.*Whole chain/);
    expect(lines[1]).toHaveTextContent(/^2.*lodash 4.17.4 → 4.17.21.*1Validate.*CI red/);
    expect(lines[2]).toHaveTextContent(/^3.*web-portal.*react 17.0.2 → 18.3.1.*1Validate2Merge.*Stops at develop/);
    expect(screen.queryByText(/example\/api/)).not.toBeInTheDocument();
  });

  it('names the severity of an alert for a screen reader, not by colour alone, and a repair row offers no merge', async () => {
    const alert = problem({
      id: 'finding:x',
      kind: 'dependencyAlert',
      severity: 'danger',
      count: 3,
      pullRequest: null,
      headSha: null,
      goesUpTo: 'mergeIntoDevelop',
      why: 'none',
      url: null,
      checks: null,
      canStopBeforeProduction: false,
    });
    const failing = problem({
      id: 'pr:example/shop#9',
      description: 'express 4 → 5',
      pullRequest: 9,
      headSha: head('d'),
      goesUpTo: 'repair',
      why: 'qualificationFailed',
      workshop: 'fails',
      canStopBeforeProduction: false,
    });
    stub(problemsReport([alert, failing]));
    renderWithProviders(<Decisions />);
    await screen.findByText('express 4 → 5');

    expect(screen.getByRole('img', { name: 'Urgent' })).toBeInTheDocument();
    const line = within(screen.getByRole('table'))
      .getAllByRole('row')
      .find((row) => row.textContent?.includes('express 4 → 5'));
    expect(line).toHaveTextContent(/1Validate2Repair/);
    expect(line).not.toHaveTextContent(/Merge/);
  });

  it('puts the long reason in a bubble beside the short one, so that a line stays one line', async () => {
    stub();
    renderWithProviders(<Decisions />);
    await screen.findByText('express 4.16.0 → 4.21.2');
    expect(screen.queryByText(/The checks fail on the forge/)).not.toBeInTheDocument();

    await userEvent.click(screen.getByRole('button', { name: /Why: example\/shop lodash/ }));

    expect(screen.getByRole('note')).toHaveTextContent(/The CI of this pull request fails/);
  });

  it('leaves out a problem that nothing can act on: a line that cannot be ticked is not a decision, the bell tells it', async () => {
    stub(problemsReport(rows));
    renderWithProviders(<Decisions />);

    await screen.findByText('express 4.16.0 → 4.21.2');

    expect(screen.queryByLabelText(/Select example\/api/)).not.toBeInTheDocument();
  });

  it('offers the stop switch only to a row that can reach production', async () => {
    stub();
    renderWithProviders(<Decisions />);

    await screen.findByText('express 4.16.0 → 4.21.2');

    expect(screen.getAllByLabelText(/Stop before production:/)).toHaveLength(1);
  });

  it('filters by application, type, goes up to and text', async () => {
    stub(problemsReport(rows));
    renderWithProviders(<Decisions />);
    await screen.findByText('express 4.16.0 → 4.21.2');

    await userEvent.selectOptions(screen.getByLabelText('Application'), 'example/web-portal');
    expect(screen.queryByText('express 4.16.0 → 4.21.2')).not.toBeInTheDocument();
    expect(screen.getByText('react 17.0.2 → 18.3.1')).toBeInTheDocument();

    await userEvent.selectOptions(screen.getByLabelText('Application'), '');
    await userEvent.selectOptions(screen.getByLabelText('Plan'), 'mergeIntoDevelop');
    expect(screen.getByText('react 17.0.2 → 18.3.1')).toBeInTheDocument();
    expect(screen.queryByText('express 4.16.0 → 4.21.2')).not.toBeInTheDocument();

    await userEvent.selectOptions(screen.getByLabelText('Plan'), '');
    await userEvent.selectOptions(screen.getByLabelText('Type'), 'dependencyUpdate');
    expect(screen.getAllByRole('row')).toHaveLength(4);

    await userEvent.selectOptions(screen.getByLabelText('Type'), '');
    await userEvent.type(screen.getByLabelText('Search a package or a text'), 'lodash');
    expect(screen.getByText('lodash 4.17.4 → 4.17.21')).toBeInTheDocument();
    expect(screen.queryByText('react 17.0.2 → 18.3.1')).not.toBeInTheDocument();
  });

  it('says there is no match when the filters leave nothing', async () => {
    stub();
    renderWithProviders(<Decisions />);
    await screen.findByText('express 4.16.0 → 4.21.2');

    await userEvent.type(screen.getByLabelText('Search a package or a text'), 'nothing like this');

    expect(screen.getByText('No problem matches these filters.')).toBeInTheDocument();
  });

  it('groups the selection by application, one batch each, and says what each batch does', async () => {
    stub(problemsReport(rows));
    renderWithProviders(<Decisions />);
    await userEvent.click(await screen.findByLabelText(/Select example\/shop express/));
    await userEvent.click(screen.getByLabelText(/Select example\/web-portal react/));

    expect(screen.getByText('2 problems in 2 applications → 2 batches, one code')).toBeInTheDocument();
    expect(screen.getByText(/example\/shop: .*production allowed, not built yet/)).toBeInTheDocument();
    expect(screen.getByText(/example\/web-portal: .*merge into develop → stops before production/)).toBeInTheDocument();
    expect(screen.getByText('3 of 3 problems · 2 selected')).toBeInTheDocument();
  });

  it('says a row that stops before production no longer promotes', async () => {
    stub();
    renderWithProviders(<Decisions />);
    await userEvent.click(await screen.findByLabelText(/Select example\/shop express/));
    await userEvent.click(screen.getByLabelText(/Stop before production: example\/shop/));

    expect(screen.getByText(/example\/shop: .*merge into develop → stops before production/)).toBeInTheDocument();
  });

  it('shows a pull request that fails as a repair, says what it will do and sends the ceiling it saw', async () => {
    const failing = problem({
      id: 'pr:example/shop#9',
      description: 'express 4.16.0 → 5.3.0',
      updateClass: 'major',
      checks: 'failing',
      goesUpTo: 'repair',
      why: 'qualificationFailed',
      canStopBeforeProduction: false,
      pullRequest: 9,
      headSha: head('d'),
    });
    const fetchMock = stub(problemsReport([failing]), { requiresSecondFactor: false });
    renderWithProviders(<Decisions />);

    await userEvent.click(await screen.findByLabelText(/Select example\/shop express/));

    const line = within(screen.getByRole('table')).getAllByRole('row')[1];
    expect(line).toHaveTextContent(/1Validate2Repair.*Fails here/);
    expect(
      screen.getByText(/example\/shop: an agent tries to repair 1 in the Orchestrarr Runner.*nothing is pushed/),
    ).toBeInTheDocument();
    expect(screen.queryByLabelText(/Try to repair/)).not.toBeInTheDocument();
    await userEvent.click(screen.getByRole('button', { name: 'Validate the selection' }));
    await waitFor(() => expect(posted(fetchMock)).toBeDefined());
    expect(posted(fetchMock)).toMatchObject({ rows: [{ id: 'pr:example/shop#9', goesUpTo: 'repair' }] });
  });

  it('sends the selection to the plan, with the commit that was seen, when the host validates through the missions', async () => {
    const failing = problem({
      id: 'pr:example/shop#9',
      description: 'lodash 4.17.4 → 4.18.1',
      headSha: head('d'),
      pullRequest: 9,
    });
    const base = stub(problemsReport([failing]), { requiresSecondFactor: false });
    const answer = (body: unknown, status = 200) => Promise.resolve(new Response(JSON.stringify(body), { status }));
    const wrapped = vi.fn((input: string, init?: RequestInit) => {
      if (String(input) === '/api/v1/plan') {
        return answer({ available: true });
      }
      if (String(input) === '/api/v1/plan/validate') {
        return answer(
          { problems: [{ rowId: failing.id, problemId: 'p-1', missionId: 'm-1', world: 'Staging', refusal: null }] },
          201,
        );
      }
      return base(input, init);
    });
    vi.stubGlobal('fetch', wrapped);
    renderWithProviders(<Decisions />);

    await userEvent.click(await screen.findByLabelText(/Select example\/shop lodash/));
    await userEvent.click(screen.getByRole('button', { name: 'Validate the selection' }));

    expect(await screen.findByText(/Validated: 1 problems started/)).toBeInTheDocument();
    const call = wrapped.mock.calls.find(([path]) => String(path) === '/api/v1/plan/validate');
    expect(JSON.parse(String((call?.[1] as RequestInit).body))).toEqual({
      rows: [{ id: 'pr:example/shop#9', headSha: head('d'), stopBeforeProduction: false }],
    });
    expect(base.mock.calls.some(([path]) => String(path) === '/api/v1/problems/approve')).toBe(false);
  });

  it('says how many problems wait for their turn on a repository, and counts a problem that waits as started work', async () => {
    const first = problem({
      id: 'pr:example/shop#9',
      description: 'lodash 4.17.4 → 4.18.1',
      headSha: head('d'),
      pullRequest: 9,
    });
    const second = problem({
      id: 'pr:example/shop#10',
      description: 'express 4.16.0 → 4.16.4',
      headSha: head('e'),
      pullRequest: 10,
    });
    const base = stub(problemsReport([first, second]), { requiresSecondFactor: false });
    const answer = (body: unknown, status = 200) => Promise.resolve(new Response(JSON.stringify(body), { status }));
    vi.stubGlobal(
      'fetch',
      vi.fn((input: string, init?: RequestInit) => {
        if (String(input) === '/api/v1/plan') {
          return answer({ available: true });
        }
        if (String(input) === '/api/v1/plan/validate') {
          return answer(
            {
              problems: [
                { rowId: first.id, problemId: 'p-1', missionId: 'm-1', world: 'Staging', refusal: null },
                { rowId: second.id, problemId: 'p-2', missionId: null, world: null, refusal: null, queued: true },
              ],
            },
            201,
          );
        }
        return base(input, init);
      }),
    );
    renderWithProviders(<Decisions />);

    await userEvent.click(await screen.findByLabelText(/Select example\/shop lodash/));
    await userEvent.click(screen.getByLabelText(/Select example\/shop express/));
    await userEvent.click(screen.getByRole('button', { name: 'Validate the selection' }));

    expect(await screen.findByText(/Validated: 1 problems started\..*1 more wait for their turn/)).toBeInTheDocument();
  });

  it('shows no "nothing started" warning when every row of the selection waits for its turn', async () => {
    const first = problem({
      id: 'pr:example/shop#9',
      description: 'lodash 4.17.4 → 4.18.1',
      headSha: head('d'),
      pullRequest: 9,
    });
    const base = stub(problemsReport([first]), { requiresSecondFactor: false });
    const answer = (body: unknown, status = 200) => Promise.resolve(new Response(JSON.stringify(body), { status }));
    vi.stubGlobal(
      'fetch',
      vi.fn((input: string, init?: RequestInit) => {
        if (String(input) === '/api/v1/plan') {
          return answer({ available: true });
        }
        if (String(input) === '/api/v1/plan/validate') {
          return answer(
            {
              problems: [
                { rowId: first.id, problemId: 'p-1', missionId: null, world: null, refusal: null, queued: true },
              ],
            },
            201,
          );
        }
        return base(input, init);
      }),
    );
    renderWithProviders(<Decisions />);

    await userEvent.click(await screen.findByLabelText(/Select example\/shop lodash/));
    await userEvent.click(screen.getByRole('button', { name: 'Validate the selection' }));

    expect(await screen.findByText(/1 more wait for their turn/)).toBeInTheDocument();
    expect(screen.queryByText('Nothing was started.')).not.toBeInTheDocument();
  });

  it('selects a problem that has no pull request, as it is, and sends it to the plan with no commit', async () => {
    const alert = problem({
      id: 'finding:repository:example/shop:DependencyAlerts',
      workItemId: 'repository:example/shop',
      application: 'example/shop',
      kind: 'dependencyAlert',
      description: '6',
      pullRequest: null,
      headSha: null,
      goesUpTo: 'qualification',
      why: 'qualificationNotDescribed',
    });
    const base = stub(problemsReport([alert]), { requiresSecondFactor: false });
    const answer = (body: unknown, status = 200) => Promise.resolve(new Response(JSON.stringify(body), { status }));
    const wrapped = vi.fn((input: string, init?: RequestInit) => {
      if (String(input) === '/api/v1/plan') {
        return answer({ available: true });
      }
      if (String(input) === '/api/v1/plan/validate') {
        return answer(
          { problems: [{ rowId: alert.id, problemId: 'p-1', missionId: 'm-1', world: 'Staging', refusal: null }] },
          201,
        );
      }
      return base(input, init);
    });
    vi.stubGlobal('fetch', wrapped);
    renderWithProviders(<Decisions />);

    await userEvent.click(await screen.findByLabelText(/Select example\/shop/));
    await userEvent.click(screen.getByRole('button', { name: 'Validate the selection' }));

    expect(await screen.findByText(/Validated: 1 problems started/)).toBeInTheDocument();
    const call = wrapped.mock.calls.find(([path]) => String(path) === '/api/v1/plan/validate');
    expect(JSON.parse(String((call?.[1] as RequestInit).body))).toEqual({
      rows: [{ id: alert.id, headSha: '', stopBeforeProduction: false }],
    });
  });

  it('shows no row that nothing can act on, and does not select a pull request row that has no commit', async () => {
    stub(
      problemsReport([
        problem({
          id: 'finding:repository:example/shop:CodeScanningAlerts',
          kind: 'codeScanningAlert',
          application: 'example/shop',
          pullRequest: null,
          headSha: null,
          goesUpTo: 'noAction',
        }),
        problem({
          id: 'finding:repository:example/shop:DependencyAlerts',
          kind: 'dependencyAlert',
          application: 'example/shop',
          pullRequest: null,
          headSha: null,
          goesUpTo: 'noAction',
        }),
        problem({
          id: 'pr:example/shop#9',
          application: 'example/shop',
          description: 'lodash 4.17.4 → 4.18.1',
          pullRequest: 9,
          headSha: null,
          goesUpTo: 'qualification',
        }),
      ]),
    );
    renderWithProviders(<Decisions />);

    const boxes = await screen.findAllByLabelText(/Select example\/shop/);

    expect(boxes).toHaveLength(1);
    expect(boxes[0]).toBeDisabled();
  });

  it('says that nothing started, and why, when the plan refuses every row', async () => {
    const row = problem({
      id: 'pr:example/shop#9',
      description: 'lodash 4.17.4 → 4.18.1',
      headSha: head('d'),
      pullRequest: 9,
    });
    const base = stub(problemsReport([row]), { requiresSecondFactor: false });
    const answer = (body: unknown, status = 200) => Promise.resolve(new Response(JSON.stringify(body), { status }));
    vi.stubGlobal(
      'fetch',
      vi.fn((input: string, init?: RequestInit) => {
        if (String(input) === '/api/v1/plan') {
          return answer({ available: true });
        }
        if (String(input) === '/api/v1/plan/validate') {
          return answer(
            {
              problems: [
                { rowId: row.id, problemId: null, missionId: null, world: null, refusal: 'thePullRequestMoved' },
              ],
            },
            201,
          );
        }
        return base(input, init);
      }),
    );
    renderWithProviders(<Decisions />);

    await userEvent.click(await screen.findByLabelText(/Select example\/shop lodash/));
    await userEvent.click(screen.getByRole('button', { name: 'Validate the selection' }));

    expect(await screen.findByText('Nothing was started.')).toBeInTheDocument();
    expect(screen.getByText(/the pull request moved since it was read/)).toBeInTheDocument();
    expect(screen.queryByText(/problems started/)).not.toBeInTheDocument();
  });

  it('says what the forge showed of a repository that is not admitted to the Git world', async () => {
    const row = problem({
      id: 'pr:example/shop#9',
      description: 'lodash 4.17.4 → 4.18.1',
      headSha: head('d'),
      pullRequest: 9,
    });
    const base = stub(problemsReport([row]), { requiresSecondFactor: false });
    const answer = (body: unknown, status = 200) => Promise.resolve(new Response(JSON.stringify(body), { status }));
    vi.stubGlobal(
      'fetch',
      vi.fn((input: string, init?: RequestInit) => {
        if (String(input) === '/api/v1/plan') {
          return answer({ available: true });
        }
        if (String(input) === '/api/v1/plan/validate') {
          return answer(
            {
              problems: [
                {
                  rowId: row.id,
                  problemId: null,
                  missionId: null,
                  world: null,
                  refusal: 'notAdmitted',
                  detail: 'the workflow .github/workflows/release.yml runs on a push to develop and publishes',
                },
              ],
            },
            201,
          );
        }
        return base(input, init);
      }),
    );
    renderWithProviders(<Decisions />);

    await userEvent.click(await screen.findByLabelText(/Select example\/shop lodash/));
    await userEvent.click(screen.getByRole('button', { name: 'Validate the selection' }));

    expect(await screen.findByText('Nothing was started.')).toBeInTheDocument();
    expect(screen.getByText(/the repository is not admitted to the Git world/)).toBeInTheDocument();
    expect(screen.getByText(/release\.yml runs on a push to develop and publishes/)).toBeInTheDocument();
    expect(screen.queryByText(/problems started/)).not.toBeInTheDocument();
  });

  it('says how many started and why each of the others did not, when only some rows are started', async () => {
    const first = problem({
      id: 'pr:example/shop#9',
      description: 'lodash 4.17.4 → 4.18.1',
      headSha: head('d'),
      pullRequest: 9,
    });
    const second = problem({
      id: 'pr:example/shop#10',
      description: 'minimist 0.0.8 → 1.2.8',
      headSha: head('e'),
      pullRequest: 10,
    });
    const base = stub(problemsReport([first, second]), { requiresSecondFactor: false });
    vi.stubGlobal(
      'fetch',
      vi.fn((input: string, init?: RequestInit) => {
        if (String(input) === '/api/v1/plan') {
          return Promise.resolve(new Response(JSON.stringify({ available: true }), { status: 200 }));
        }
        if (String(input) === '/api/v1/plan/validate') {
          const problems = [
            { rowId: first.id, problemId: 'p-1', missionId: 'm-1', world: 'Staging', refusal: null },
            { rowId: second.id, problemId: null, missionId: null, world: null, refusal: 'noApproval' },
          ];
          return Promise.resolve(new Response(JSON.stringify({ problems }), { status: 201 }));
        }
        return base(input, init);
      }),
    );
    renderWithProviders(<Decisions />);

    await userEvent.click(await screen.findByLabelText(/Select example\/shop lodash/));
    await userEvent.click(screen.getByLabelText(/Select example\/shop minimist/));
    await userEvent.click(screen.getByRole('button', { name: 'Validate the selection' }));

    expect(await screen.findByText(/Validated: 1 problems started/)).toBeInTheDocument();
    expect(screen.getByText(/pr:example\/shop#10: already in progress or not approved/)).toBeInTheDocument();
  });

  it('says so when the plan cannot be reached, and does not use the approval path for it', async () => {
    const row = problem({
      id: 'pr:example/shop#9',
      description: 'lodash 4.17.4 → 4.18.1',
      headSha: head('d'),
      pullRequest: 9,
    });
    const base = stub(problemsReport([row]), { requiresSecondFactor: false });
    vi.stubGlobal(
      'fetch',
      vi.fn((input: string, init?: RequestInit) => {
        if (String(input) === '/api/v1/plan') {
          return Promise.resolve(new Response(JSON.stringify({ available: true }), { status: 200 }));
        }
        if (String(input) === '/api/v1/plan/validate') {
          return Promise.resolve(new Response('{}', { status: 500 }));
        }
        return base(input, init);
      }),
    );
    renderWithProviders(<Decisions />);

    await userEvent.click(await screen.findByLabelText(/Select example\/shop lodash/));
    await userEvent.click(screen.getByRole('button', { name: 'Validate the selection' }));

    expect(await screen.findByText('The selection could not be validated.')).toBeInTheDocument();
    expect(base.mock.calls.some(([path]) => String(path) === '/api/v1/problems/approve')).toBe(false);
  });

  it('does not ask for the code when the host validates through the plan', async () => {
    const row = problem({
      id: 'pr:example/shop#9',
      description: 'lodash 4.17.4 → 4.18.1',
      headSha: head('d'),
      pullRequest: 9,
    });
    const base = stub(problemsReport([row]), { requiresSecondFactor: true });
    vi.stubGlobal(
      'fetch',
      vi.fn((input: string, init?: RequestInit) =>
        String(input) === '/api/v1/plan'
          ? Promise.resolve(new Response(JSON.stringify({ available: true }), { status: 200 }))
          : base(input, init),
      ),
    );
    renderWithProviders(<Decisions />);

    await userEvent.click(await screen.findByLabelText(/Select example\/shop lodash/));

    await waitFor(() => expect(screen.queryByLabelText('Authenticator code')).not.toBeInTheDocument());
    expect(screen.getByRole('button', { name: 'Validate the selection' })).toBeEnabled();
  });

  it('sorts by a column when its header is clicked, ascending then descending then back, and a line keeps its number', async () => {
    stub(problemsReport(rows));
    renderWithProviders(<Decisions />);
    await screen.findByText('express 4.16.0 → 4.21.2');
    const order = () =>
      within(screen.getByRole('table'))
        .getAllByRole('row')
        .slice(1)
        .map((line) => line.textContent?.match(/^\d+/)?.[0]);
    expect(order()).toEqual(['1', '2', '3']);

    await userEvent.click(screen.getByRole('button', { name: 'Sort by Plan' }));
    expect(order()).toEqual(['2', '3', '1']);
    expect(screen.getByRole('columnheader', { name: /Plan/ })).toHaveAttribute('aria-sort', 'ascending');

    await userEvent.click(screen.getByRole('button', { name: 'Sort by Plan' }));
    expect(order()).toEqual(['1', '3', '2']);
    expect(screen.getByRole('columnheader', { name: /Plan/ })).toHaveAttribute('aria-sort', 'descending');

    await userEvent.click(screen.getByRole('button', { name: 'Sort by Plan' }));
    expect(order()).toEqual(['1', '2', '3']);
  });

  it('sorts by application so that the lines of one application come together, whatever the filters', async () => {
    stub(problemsReport(rows));
    renderWithProviders(<Decisions />);
    await screen.findByText('express 4.16.0 → 4.21.2');

    await userEvent.click(screen.getByRole('button', { name: 'Sort by Application' }));

    const apps = within(screen.getByRole('table'))
      .getAllByRole('row')
      .slice(1)
      .map((line) => line.textContent);
    expect(apps[0]).toMatch(/shop/);
    expect(apps.at(-1)).toMatch(/web-portal/);
  });

  it('sets a row aside with the description it showed, and says how many are set aside', async () => {
    const fetchMock = stub(problemsReport(rows, { skipped: 2 }));
    renderWithProviders(<Decisions />);
    await screen.findByText('express 4.16.0 → 4.21.2');
    expect(screen.getByText(/2 set aside/)).toBeInTheDocument();

    await userEvent.click(await screen.findByRole('button', { name: /Skip example\/shop express 4.16.0/ }));

    await waitFor(() => expect(posted(fetchMock)).toBeDefined());
    expect(posted(fetchMock)).toMatchObject({
      rows: [{ id: 'pr:example/shop#2', description: 'express 4.16.0 → 4.21.2' }],
    });
  });

  it('says so when a row cannot be set aside, because it changed since it was shown', async () => {
    stub(
      problemsReport(rows),
      {},
      undefined,
      { lines: [], next: null },
      new Response('{"error":"planChanged"}', { status: 409 }),
    );
    renderWithProviders(<Decisions />);

    await userEvent.click(await screen.findByRole('button', { name: /Skip example\/shop express 4.16.0/ }));

    expect(await screen.findByText(/could not be set aside/)).toBeInTheDocument();
  });

  it('offers no skip button on a danger, which is dealt with at its source', async () => {
    stub(
      problemsReport([
        problem({
          id: 'finding:x:secret',
          severity: 'danger',
          goesUpTo: 'qualification',
          why: 'none',
        }),
      ]),
    );
    renderWithProviders(<Decisions />);
    expect(await screen.findByRole('table')).toBeInTheDocument();
    expect(screen.getByLabelText(/Select example\/shop/)).toBeInTheDocument();

    expect(screen.queryByRole('button', { name: /^Skip / })).not.toBeInTheDocument();
  });

  it('offers no skip button to someone who may not decide', async () => {
    stub(problemsReport(rows, { skipped: 0 }), readerOnly);
    renderWithProviders(<Decisions />);
    await screen.findByText('express 4.16.0 → 4.21.2');

    expect(screen.queryByRole('button', { name: /Skip example/ })).not.toBeInTheDocument();
  });

  it('shows the icon of the application when the source has one, and the two letters when the picture cannot be read', async () => {
    stub(problemsReport([problem({ application: 'Jellyfin', icon: 'jellyfin', source: 'example/media' })]));
    renderWithProviders(<Decisions />);

    await screen.findAllByText('Jellyfin');

    const image = document.querySelector('img');
    expect(image).toHaveAttribute('src', '/api/v1/icons/jellyfin');
    expect(screen.queryByText('JE')).not.toBeInTheDocument();
    fireEvent.error(image as HTMLImageElement);
    expect(await screen.findByText('JE')).toBeInTheDocument();
    expect(screen.getAllByTitle('Jellyfin · example/media').length).toBeGreaterThan(0);
  });

  it('moves a validated row out of the decisions to take and shows it in the decisions taken, with what became of it', async () => {
    stubApi({
      '/api/v1/problems': problemsReport([
        problem({ inProgress: true, description: 'express 4 → 5' }),
        problem({ id: 'pr:example/shop#3', recentlyDone: true, description: 'mocha 8 → 10' }),
        problem({ id: 'pr:example/shop#4', description: 'lodash 4.17.4 → 4.17.21' }),
      ]),
      '/api/v1/flow/board': {
        places: ['queue', 'Staging', 'Git', 'out'],
        workshops: [],
        lots: [
          {
            repository: 'example/shop',
            operations: [
              {
                problemId: 'p-1',
                title: 'express 4 → 5',
                kind: 'DependencyUpdate',
                repository: 'example/shop',
                place: 'Staging',
                state: 'working',
                detail: null,
                priority: 50,
                since: new Date().toISOString(),
                equipment: 'leipzig',
              },
              {
                problemId: 'p-2',
                title: 'mocha 8 → 10',
                kind: 'DependencyUpdate',
                repository: 'example/shop',
                place: 'out',
                state: 'done',
                detail: null,
                priority: 50,
                since: new Date().toISOString(),
                equipment: null,
              },
            ],
          },
        ],
        counters: { queued: 0, inProcess: 1, waiting: 0, done: 1, putAside: 0, oldestQueuedSince: null, held: 0 },
      },
    });
    renderWithProviders(<Decisions />);

    const toTake = await screen.findByRole('table', { name: 'Decisions to take' });
    expect(within(toTake).getByText(/lodash/)).toBeInTheDocument();
    expect(within(toTake).queryByText(/express/)).not.toBeInTheDocument();
    expect(within(toTake).queryByText(/mocha/)).not.toBeInTheDocument();
    const taken = screen.getByRole('region', { name: 'Decisions taken' });
    expect(await within(taken).findByText('express 4 → 5')).toBeInTheDocument();
    expect(within(taken).getByText('in process')).toBeInTheDocument();
    expect(within(taken).getByText('done')).toBeInTheDocument();
  });

  it('still shows the decisions taken when every row was validated and nothing is left to decide', async () => {
    stubApi({
      '/api/v1/problems': problemsReport([problem({ inProgress: true, description: 'express 4 → 5' })]),
      '/api/v1/flow/board': {
        places: ['queue', 'Staging', 'Git', 'out'],
        workshops: [],
        lots: [
          {
            repository: 'example/shop',
            operations: [
              {
                problemId: 'p-1',
                title: 'express 4 → 5',
                kind: 'DependencyUpdate',
                repository: 'example/shop',
                place: 'Staging',
                state: 'working',
                detail: null,
                priority: 50,
                since: new Date().toISOString(),
                equipment: 'leipzig',
              },
            ],
          },
        ],
        counters: { queued: 0, inProcess: 1, waiting: 0, done: 0, putAside: 0, oldestQueuedSince: null, held: 0 },
      },
    });
    renderWithProviders(<Decisions />);

    expect(await screen.findByText(/Nothing needs a decision/)).toBeInTheDocument();
    const taken = screen.getByRole('region', { name: 'Decisions taken' });
    expect(await within(taken).findByText('express 4 → 5')).toBeInTheDocument();
    expect(screen.getByRole('form', { name: 'Validate the selection' })).toBeInTheDocument();
  });

  describe('validating again from the decisions taken', () => {
    const escalated = (state: 'escalated' | 'putAside') => ({
      places: ['queue', 'Staging', 'Git', 'out'],
      workshops: [],
      lots: [
        {
          repository: 'example/shop',
          operations: [
            {
              problemId: 'p-9',
              title: 'express 4 → 5',
              kind: 'DependencyUpdate',
              repository: 'example/shop',
              place: 'out',
              state,
              detail: 'the budget is used up',
              priority: 50,
              since: new Date().toISOString(),
              equipment: null,
            },
          ],
        },
      ],
      counters: { queued: 0, inProcess: 0, waiting: 0, done: 0, putAside: 0, oldestQueuedSince: null, held: 0 },
    });

    function stubAgain(
      state: 'escalated' | 'putAside',
      isOperator: boolean,
      goesUpTo: 'production' | 'noAction' = 'production',
    ) {
      const base = stubApi({
        '/api/v1/problems': problemsReport([
          problem({
            id: 'pr:example/shop#9',
            problemId: 'p-9',
            inProgress: true,
            goesUpTo,
            headSha: head('a'),
            pullRequest: 9,
          }),
        ]),
        '/api/v1/flow/board': escalated(state),
        '/api/v1/system/status': status({}, { isOperator }),
        '/api/v1/plan/validate': { problems: [] },
      });
      vi.stubGlobal('fetch', base);
      return base;
    }

    it.each(['escalated', 'putAside'] as const)(
      'sends the row of an operation that is %s to the plan, once, from its own button',
      async (state) => {
        const fetchMock = stubAgain(state, true);
        renderWithProviders(<Decisions />);

        await userEvent.click(await screen.findByRole('button', { name: /Validate again: express 4 → 5/ }));

        await waitFor(() =>
          expect(fetchMock.mock.calls.some(([path]) => String(path) === '/api/v1/plan/validate')).toBe(true),
        );
      },
    );

    it('shows no button to someone who is not an operator, and none for a row that has no action', async () => {
      stubAgain('escalated', false);
      const reader = renderWithProviders(<Decisions />);
      await screen.findByText('express 4 → 5');
      expect(screen.queryByRole('button', { name: /Validate again/ })).not.toBeInTheDocument();
      reader.unmount();

      stubAgain('putAside', true, 'noAction');
      renderWithProviders(<Decisions />);
      await screen.findByText('express 4 → 5');
      expect(screen.queryByRole('button', { name: /Validate again/ })).not.toBeInTheDocument();
    });
  });

  it('reads the rows set aside only when they are opened, newest first, and takes a skip back', async () => {
    const line = (id: number, state: HistoryLine['state'], outcome: HistoryLine['outcome']): HistoryLine => ({
      id,
      state,
      outcome,
      application: 'example/shop',
      kind: 'dependencyUpdate',
      description: `express ${id}`,
      repository: 'example/shop',
      pullRequest: id,
      headSha: null,
      batchId: null,
      at: '2026-11-12T10:00:00Z',
      by: 'alice',
      reason: state === 'skipped' ? 'not now' : null,
    });
    const fetchMock = stub(problemsReport(rows), {}, undefined, {
      lines: [line(3, 'skipped', 'skipped'), line(2, 'approved', 'repaired'), line(1, 'approved', 'failed')],
      next: null,
    });
    renderWithProviders(<Decisions />);
    await screen.findByText('express 4.16.0 → 4.21.2');
    expect(fetchMock.mock.calls.some(([path]) => String(path).startsWith('/api/v1/problems/history'))).toBe(false);
    const setAside = screen.getByText('Rows set aside, and the approvals of the first design').closest('details');
    expect(setAside).not.toBeNull();
    if (setAside) {
      setAside.open = true;
      fireEvent(setAside, new Event('toggle'));
    }

    expect(await screen.findByText('express 3')).toBeInTheDocument();
    expect(screen.getByText('Repaired')).toBeInTheDocument();
    expect(screen.getByText('Failed')).toBeInTheDocument();
    expect(screen.getByText('not now')).toBeInTheDocument();
    await userEvent.click(screen.getByRole('button', { name: /Take back the skip of example\/shop express 3/ }));
    await waitFor(() => expect(posted(fetchMock)).toMatchObject({ id: 3 }));
  });

  it('shows what the Runner said of the commit and filters on it', async () => {
    const failed = problem({
      id: 'pr:example/shop#9',
      description: 'express 4.16.0 → 5.3.0',
      pullRequest: 9,
      headSha: head('d'),
      workshop: 'fails',
      goesUpTo: 'repair',
      why: 'qualificationFailed',
      canStopBeforeProduction: false,
    });
    const passed = problem({
      id: 'pr:example/shop#8',
      description: 'mocha 8 → 12',
      pullRequest: 8,
      headSha: head('e'),
      workshop: 'passes',
      goesUpTo: 'qualification',
      why: 'passesHereChecksFailing',
      canStopBeforeProduction: false,
    });
    stub(problemsReport([failed, passed]), { requiresSecondFactor: false });
    renderWithProviders(<Decisions />);
    await screen.findByText('express 4.16.0 → 5.3.0');
    const table = within(screen.getByRole('table'));
    expect(table.getByText('fails')).toBeInTheDocument();
    expect(table.getByText('passes')).toBeInTheDocument();

    await userEvent.selectOptions(screen.getByLabelText('Runner'), 'fails');

    expect(screen.queryByText('mocha 8 → 12')).not.toBeInTheDocument();
    expect(screen.getByText('express 4.16.0 → 5.3.0')).toBeInTheDocument();
  });

  it('selects every problem shown that can be done, and none of the others', async () => {
    stub(problemsReport(rows));
    renderWithProviders(<Decisions />);

    await userEvent.click(await screen.findByLabelText('Select every problem shown that can be done'));

    expect(screen.getByText(/3 problems in 2 applications/)).toBeInTheDocument();
    expect(screen.queryByLabelText(/Select example\/api/)).not.toBeInTheDocument();
  });

  it('validates the selection with one code, sends the commit that was shown and the switches, then clears it', async () => {
    const fetchMock = stub();
    renderWithProviders(<Decisions />);
    await userEvent.click(await screen.findByLabelText(/Select example\/shop express/));
    await userEvent.click(screen.getByLabelText(/Select example\/web-portal react/));
    await userEvent.click(screen.getByLabelText(/Stop before production: example\/shop/));
    const validate = screen.getByRole('button', { name: 'Validate the selection' });
    expect(validate).toBeDisabled();

    await userEvent.type(screen.getByLabelText('Authenticator code'), '123 456');
    await userEvent.click(validate);

    await waitFor(() => expect(posted(fetchMock)).toBeDefined());
    expect(posted(fetchMock)).toEqual({
      rows: [
        {
          id: 'pr:example/shop#2',
          headSha: head('a'),
          goesUpTo: 'production',
          stopBeforeProduction: true,
        },
        {
          id: 'pr:example/web-portal#4',
          headSha: head('c'),
          goesUpTo: 'mergeIntoDevelop',
          stopBeforeProduction: false,
        },
      ],
      secondFactorCode: '123 456',
      descriptionsVersion: 'abc123',
    });
    expect(await screen.findByText(/Approved: 2 pull requests in one batch/)).toBeInTheDocument();
    await waitFor(() => expect(screen.getByText('Select problems to validate them together.')).toBeInTheDocument());
  });

  it('asks for no code when the option is off, and sends none', async () => {
    const fetchMock = stub(problemsReport(rows), { requiresSecondFactor: false });
    renderWithProviders(<Decisions />);
    await userEvent.click(await screen.findByLabelText(/Select example\/shop express/));

    expect(screen.queryByLabelText('Authenticator code')).not.toBeInTheDocument();
    await userEvent.click(screen.getByRole('button', { name: 'Validate the selection' }));

    await waitFor(() => expect(posted(fetchMock)).toBeDefined());
    expect(posted(fetchMock)?.secondFactorCode).toBeUndefined();
  });

  it('says why when the server refuses, and keeps the selection', async () => {
    stub(
      problemsReport(rows),
      { requiresSecondFactor: false },
      new Response(JSON.stringify({ error: 'planChanged' }), { status: 409 }),
    );
    renderWithProviders(<Decisions />);
    await userEvent.click(await screen.findByLabelText(/Select example\/shop express/));

    await userEvent.click(screen.getByRole('button', { name: 'Validate the selection' }));

    expect(await screen.findByRole('alert')).toHaveTextContent(/changed since you looked at them/);
    expect(screen.getByLabelText(/Select example\/shop express/)).toBeChecked();
  });

  it('lets only an operator validate', async () => {
    stub(problemsReport(rows), { requiresSecondFactor: false, isOperator: false });
    renderWithProviders(<Decisions />);

    await userEvent.click(await screen.findByLabelText(/Select example\/shop express/));

    expect(screen.getByText('Only an operator can validate.')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Validate the selection' })).toBeDisabled();
  });

  it('drops a selected row whose pull request moved to another commit', async () => {
    const moved = [{ ...rows[0], headSha: head('f') }, ...rows.slice(1)];
    // The table is read again by the refresh: from then on it shows the pull request at its new commit (other readers of the table share the first answer)
    let refreshed = false;
    const fetchMock = vi.fn((input: string) => {
      const path = String(input);
      if (path.startsWith('/api/v1/problems')) {
        refreshed ||= path.includes('refresh=true');
        return Promise.resolve(new Response(JSON.stringify(problemsReport(refreshed ? moved : rows)), { status: 200 }));
      }
      return Promise.resolve(
        new Response(JSON.stringify(status({}, { requiresSecondFactor: false })), { status: 200 }),
      );
    });
    vi.stubGlobal('fetch', fetchMock);
    renderWithProviders(<Decisions />);
    await userEvent.click(await screen.findByLabelText(/Select example\/shop express/));
    expect(screen.getByLabelText(/Select example\/shop express/)).toBeChecked();

    await userEvent.click(screen.getByRole('button', { name: 'Refresh' }));

    await waitFor(() => expect(screen.getByLabelText(/Select example\/shop express/)).not.toBeChecked());
  });

  it('says the pull requests are being read, the source is missing, or nothing needs deciding', async () => {
    stub(problemsReport([], { sourceKind: 'none' }));
    const none = renderWithProviders(<Decisions />);
    expect(await screen.findByText(/No source of findings is configured/)).toBeInTheDocument();
    none.unmount();

    stub(problemsReport([]));
    renderWithProviders(<Decisions />);
    expect(await screen.findByText(/Nothing needs a decision/)).toBeInTheDocument();
  });

  it('warns when what is shown is the last read and the last read failed', async () => {
    stub(problemsReport(rows, { stale: true, error: 'unreachable' }));
    renderWithProviders(<Decisions />);

    expect(await screen.findByText(/Showing what was read at/)).toBeInTheDocument();
  });

  it('shows the error when the table cannot be read at all', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(() => Promise.resolve(new Response('{}', { status: 500 }))),
    );
    renderWithProviders(<Decisions />);

    expect(await screen.findByRole('alert')).toHaveTextContent(/Cannot read the fleet/);
    expect(within(screen.getByRole('alert')).queryByText('undefined')).not.toBeInTheDocument();
  });
});
