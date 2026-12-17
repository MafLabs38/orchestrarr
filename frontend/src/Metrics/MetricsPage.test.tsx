import { fireEvent, screen, waitFor, within } from '@testing-library/react';

import { renderWithProviders, stubApi } from 'testUtils';
import type { MetricsReport } from 'typings/api';

import MetricsPage from './MetricsPage';

const report: MetricsReport = {
  from: '2026-12-16T15:00:00Z',
  to: '2026-12-17T15:00:00Z',
  bucketSeconds: 3600,
  steps: [
    {
      world: 'Staging',
      kind: 'failingCi',
      step: 'agent',
      count: 2,
      meanSeconds: 1800,
      p50Seconds: 1500,
      p90Seconds: 2400,
      maxSeconds: 2400,
      totalSeconds: 3600,
    },
    {
      world: 'Staging',
      kind: 'failingCi',
      step: 'base-run',
      count: 2,
      meanSeconds: 240,
      p50Seconds: 240,
      p90Seconds: 260,
      maxSeconds: 260,
      totalSeconds: 480,
    },
    {
      world: 'Git',
      kind: 'failingCi',
      step: 'pipeline-wait',
      count: 2,
      meanSeconds: 300,
      p50Seconds: 300,
      p90Seconds: 420,
      maxSeconds: 420,
      totalSeconds: 600,
    },
    {
      world: 'Release',
      kind: null,
      step: 'a-step-of-a-newer-host',
      count: 1,
      meanSeconds: 5,
      p50Seconds: 5,
      p90Seconds: 5,
      maxSeconds: 5,
      totalSeconds: 5,
    },
  ],
  cycles: [
    {
      kind: 'failingCi',
      count: 3,
      closed: 2,
      failed: 0,
      escalated: 1,
      p50Seconds: 5400,
      p90Seconds: 9000,
      maxSeconds: 9000,
    },
  ],
  series: Array.from({ length: 24 }, (_, index) => ({
    at: new Date(Date.UTC(2026, 11, 16, 15 + index)).toISOString(),
    closed: index === 20 ? 2 : 0,
    notClosed: index === 21 ? 1 : 0,
    p50Seconds: index === 20 ? 5400 : 0,
  })),
  running: [
    {
      problemId: 'p-9',
      world: 'Staging',
      kind: 'failingCi',
      repository: 'org/shop-api',
      step: 'agent',
      elapsedSeconds: 125,
    },
  ],
  recent: [
    {
      problemId: 'p-1',
      kind: 'failingCi',
      repository: 'org/shop-api',
      outcome: 'closed',
      startedAt: '2026-12-17T10:00:00Z',
      totalSeconds: 5400,
      parts: [
        { world: 'Staging', step: 'agent', offsetSeconds: 60, seconds: 3000, outcome: 'done' },
        { world: 'Git', step: 'pipeline-wait', offsetSeconds: 3100, seconds: 900, outcome: 'done' },
      ],
    },
  ],
};

const day = '/api/v1/metrics/steps?hours=24';

describe('MetricsPage', () => {
  it('shows the numbers of the period in tiles', async () => {
    stubApi({ [day]: report });
    renderWithProviders(<MetricsPage />);
    const tiles = await screen.findAllByRole('listitem');
    const text = tiles.map((tile) => tile.textContent).join('|');
    expect(text).toContain('3problems ended');
    expect(text).toContain('67 %closed');
    expect(text).toContain('1failed or escalated');
    expect(text).toContain('1steps running now');
  });

  it('gives each world a panel with the time of each step of each kind', async () => {
    stubApi({ [day]: report });
    renderWithProviders(<MetricsPage />);
    const staging = await screen.findByRole('region', { name: 'Staging' });
    const agent = within(staging).getByRole('row', { name: /Agent at work/ });
    expect(within(agent).getByText('CI failing')).toBeInTheDocument();
    expect(within(agent).getByText('25 min')).toBeInTheDocument();
    expect(within(agent).getAllByText('40 min')).toHaveLength(2);
    expect(
      within(screen.getByRole('region', { name: 'Forge' })).getByText('Wait for the pipeline'),
    ).toBeInTheDocument();
  });

  it('shows a step it does not know as the host names it, and a problem with no kind as such', async () => {
    stubApi({ [day]: report });
    renderWithProviders(<MetricsPage />);
    const release = await screen.findByRole('region', { name: 'Release' });
    expect(within(release).getByText('a-step-of-a-newer-host')).toBeInTheDocument();
    expect(within(release).getByText('No kind')).toBeInTheDocument();
  });

  it('lists what runs now with how long it has been running', async () => {
    stubApi({ [day]: { ...report, to: new Date().toISOString() } });
    renderWithProviders(<MetricsPage />);
    const running = await screen.findByRole('region', { name: 'Running now' });
    expect(within(running).getByText(/Agent at work/)).toBeInTheDocument();
    expect(within(running).getByText(/shop-api/)).toBeInTheDocument();
    expect(within(running).getByText(/^\d+ (?:min|s)$/)).toBeInTheDocument();
  });

  it('draws the last problems as bars with their steps', async () => {
    stubApi({ [day]: report });
    renderWithProviders(<MetricsPage />);
    const recent = await screen.findByRole('region', { name: /last problems that ended/ });
    expect(within(recent).getByRole('img', { name: '1 h 30 min, closed' })).toBeInTheDocument();
    expect(within(recent).getByText('Wait for the pipeline')).toBeInTheDocument();
  });

  it('reads another period when one is chosen', async () => {
    const fetchMock = stubApi({
      [day]: report,
      '/api/v1/metrics/steps?hours=168': { ...report, cycles: [], steps: [], running: [], recent: [] },
    });
    renderWithProviders(<MetricsPage />);
    await screen.findByRole('region', { name: 'Staging' });
    fireEvent.click(screen.getByRole('button', { name: 'Last 7 days' }));
    await waitFor(() => expect(fetchMock).toHaveBeenCalledWith('/api/v1/metrics/steps?hours=168', expect.anything()));
    expect(await screen.findByText('No step has ended over this period.')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Last 7 days' })).toHaveAttribute('aria-pressed', 'true');
    expect(screen.getByText('No step is running.')).toBeInTheDocument();
  });

  it('says so when the times cannot be read', async () => {
    stubApi({});
    renderWithProviders(<MetricsPage />);
    expect(await screen.findByRole('alert')).toHaveTextContent('The times cannot be read');
  });
});
