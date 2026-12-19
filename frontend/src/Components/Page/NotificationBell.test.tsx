import { screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it, vi } from 'vitest';

import { renderWithProviders, status, stubApi } from 'testUtils';

import NotificationBell from './NotificationBell';
import { forgottenAfterMs } from './useDismissed';

afterEach(() => {
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
  localStorage.clear();
});

const runner = {
  name: 'runner-1',
  version: '1',
  lastSeen: '2026-11-11T12:00:00Z',
  connected: true,
  kinds: ['validatePullRequest' as const],
  repositories: ['example/*'],
  delegations: [],
  secondFactorRequired: true,
};

// The status of a host with one runner connected, unless the test says otherwise
const statusWith = (approvals: Parameters<typeof status>[1] = {}, runners = [runner]) => ({
  ...status({}, { requiresSecondFactor: true, ...approvals }),
  runners,
});

describe('NotificationBell', () => {
  it('says nothing needs attention when everything holds, and shows no count', async () => {
    stubApi({ '/api/v1/system/status': statusWith() });
    renderWithProviders(<NotificationBell />);

    const bell = await screen.findByRole('button', { name: 'Notifications (0)' });
    await userEvent.click(bell);

    expect(screen.getByText('Nothing needs your attention.')).toBeInTheDocument();
  });

  it('marks the bell with an exclamation mark when the authenticator code is off, and says it when opened', async () => {
    stubApi({ '/api/v1/system/status': statusWith({ requiresSecondFactor: false }) });
    renderWithProviders(<NotificationBell />);

    const bell = await screen.findByRole('button', { name: 'Notifications (1)' });
    expect(bell).toHaveTextContent('!');
    await userEvent.click(bell);

    expect(screen.getByRole('link', { name: /Authenticator code off/ })).toHaveAttribute('href', '/system/options');
    expect(screen.getByText(/Approvals need no code/)).toBeInTheDocument();
    expect(screen.getByLabelText('Important')).toBeInTheDocument();
  });

  it('says that the missions are off, without an exclamation mark, when the host cannot validate through the plan', async () => {
    stubApi({ '/api/v1/system/status': statusWith(), '/api/v1/plan': { available: false } });
    renderWithProviders(<NotificationBell />);

    const bell = await screen.findByRole('button', { name: 'Notifications (1)' });
    expect(bell).not.toHaveTextContent('!');
    await userEvent.click(bell);

    expect(screen.getByText('Missions off')).toBeInTheDocument();
    expect(screen.getByText(/Nothing can be validated/)).toBeInTheDocument();
  });

  it('counts what does not stop the work without an exclamation mark and closes on Escape', async () => {
    stubApi({ '/api/v1/system/status': statusWith({}, []) });
    renderWithProviders(<NotificationBell />);

    const bell = await screen.findByRole('button', { name: 'Notifications (1)' });
    expect(bell).toHaveTextContent('1');
    await userEvent.click(bell);
    expect(screen.getByText('No runner connected')).toBeInTheDocument();

    await userEvent.keyboard('{Escape}');

    expect(screen.queryByText('No runner connected')).not.toBeInTheDocument();
  });

  it('says that the global stop is engaged as an important notification', async () => {
    stubApi({ '/api/v1/system/status': statusWith({ killSwitchEngaged: true }) });
    renderWithProviders(<NotificationBell />);

    await userEvent.click(await screen.findByRole('button', { name: 'Notifications (1)' }));

    expect(screen.getByRole('link', { name: /Global stop engaged/ })).toHaveAttribute('href', '/system/status');
  });

  it('tells an exposed secret at once, as important, with the rotation left to the maintainer', async () => {
    stubApi({ '/api/v1/system/status': { ...statusWith(), exposedSecrets: ['example/shop', 'example/api'] } });
    renderWithProviders(<NotificationBell />);

    const bell = await screen.findByRole('button', { name: 'Notifications (2)' });
    expect(bell).toHaveTextContent('!');
    await userEvent.click(bell);

    expect(screen.getByRole('link', { name: /Secret exposed: shop/ })).toHaveAttribute(
      'href',
      'https://forge.example/example/shop/security/secret-scanning',
    );
    expect(screen.getByText('Secret exposed: api')).toBeInTheDocument();
    expect(screen.getAllByText(/Rotate it where it was issued/)).toHaveLength(2);
    expect(screen.getAllByLabelText('Important')).toHaveLength(2);
  });

  it('tells a secret that may have left through what the agent pushed, as important, with the secret to revoke', async () => {
    stubApi({
      '/api/v1/system/status': {
        ...statusWith(),
        suspectedExposures: [
          { repository: 'example/shop', reason: 'suspected exposure: the change reads SONAR_TOKEN', problemId: 'p-9' },
        ],
      },
    });
    renderWithProviders(<NotificationBell />);

    const bell = await screen.findByRole('button', { name: 'Notifications (1)' });
    expect(bell).toHaveTextContent('!');
    await userEvent.click(bell);

    expect(screen.getByRole('link', { name: /Secret may have leaked: shop/ })).toHaveAttribute(
      'href',
      '/history?problem=p-9',
    );
    expect(screen.getByText(/Revoke it where it was issued.*SONAR_TOKEN/)).toBeInTheDocument();
  });

  it('tells what an agent found beside its task, in its own words, and as not important', async () => {
    stubApi({
      '/api/v1/system/status': {
        ...statusWith(),
        agentFindings: [
          {
            repository: 'example/shop',
            text: 'the health check answers before the database is up',
            at: '2026-12-07T10:00:00Z',
            problemId: 'p-3',
          },
        ],
      },
    });
    renderWithProviders(<NotificationBell />);

    const bell = await screen.findByRole('button', { name: 'Notifications (1)' });
    expect(bell).not.toHaveTextContent('!');
    await userEvent.click(bell);

    expect(screen.getByRole('link', { name: /Agent note: shop/ })).toHaveAttribute('href', '/history?problem=p-3');
    expect(screen.getByText('“the health check answers before the database is up”')).toBeInTheDocument();
    expect(screen.getByText(/ago$/)).toBeInTheDocument();
  });

  it('tells what the controller flags, as important', async () => {
    stubApi({
      '/api/v1/system/status': {
        ...statusWith(),
        controllerFlags: [
          {
            repository: 'example/shop',
            text: 'the pull request linked a folder of the machine',
            at: '2026-12-12T10:00:00Z',
            problemId: null,
          },
        ],
      },
    });
    renderWithProviders(<NotificationBell />);

    const bell = await screen.findByRole('button', { name: 'Notifications (1)' });
    expect(bell).toHaveTextContent('!');
    await userEvent.click(bell);

    expect(screen.getByText('Controller flag: shop')).toBeInTheDocument();
    expect(screen.getByText(/linked a folder of the machine/)).toBeInTheDocument();
  });

  it("tells a merge that waits for the maintainer's review, as important, with the pull request to review", async () => {
    stubApi({
      '/api/v1/system/status': {
        ...statusWith(),
        reviewsWaiting: [{ repository: 'example/shop', pullRequest: 7, problemId: 'p-1' }],
      },
    });
    renderWithProviders(<NotificationBell />);

    const bell = await screen.findByRole('button', { name: 'Notifications (1)' });
    expect(bell).toHaveTextContent('!');
    await userEvent.click(bell);

    expect(screen.getByRole('link', { name: /Review waiting: shop #7/ })).toHaveAttribute(
      'href',
      'https://forge.example/example/shop/pull/7',
    );
    expect(screen.getByText(/goes on by itself once you approve/)).toBeInTheDocument();
  });

  it('tells a step that runs beyond its target while it runs, with its time and its target (ADR 0105)', async () => {
    stubApi({
      '/api/v1/system/status': {
        ...statusWith(),
        overruns: [
          {
            problemId: 'p-1',
            repository: 'example/shop',
            step: 'agent',
            startedAt: '2026-12-19T14:00:00Z',
            elapsedSeconds: 63 * 60,
            targetSeconds: 25 * 60,
          },
        ],
      },
    });
    renderWithProviders(<NotificationBell />);

    const bell = await screen.findByRole('button', { name: 'Notifications (1)' });
    expect(bell).toHaveTextContent('!');
    await userEvent.click(bell);

    expect(screen.getByRole('link', { name: /shop Agent at work: beyond its target/ })).toHaveAttribute(
      'href',
      '/history?problem=p-1',
    );
    expect(screen.getByText(/63 min, for a target of 25 min/)).toBeInTheDocument();
  });

  it('tells the problems that nothing can act on, by reason, instead of rows that cannot be ticked', async () => {
    stubApi({
      '/api/v1/system/status': {
        ...statusWith(),
        notActionable: [
          {
            application: 'shop',
            description: 'node 14-alpine → 25-alpine',
            why: 'notInScope',
            url: 'https://forge.example/example/shop/pull/3',
          },
          { application: 'cart', description: 'node 14-alpine → 25-alpine', why: 'notInScope', url: null },
        ],
      },
    });
    renderWithProviders(<NotificationBell />);

    await userEvent.click(await screen.findByRole('button', { name: 'Notifications (1)' }));

    expect(screen.getByText('2 left aside: Not in the scope')).toBeInTheDocument();
    expect(screen.getByRole('link', { name: 'shop: node 14-alpine → 25-alpine' })).toHaveAttribute(
      'href',
      'https://forge.example/example/shop/pull/3',
    );
    expect(screen.getByText('cart: node 14-alpine → 25-alpine')).toBeInTheDocument();
  });

  it('tells what is wrong with the code of the description: a repository that is not read, an environment the fleet does not know, a failed reading', async () => {
    stubApi({
      '/api/v1/system/status': {
        ...statusWith(),
        code: {
          problems: [{ repository: 'example/infra', reason: 'not found or no access' }],
          warnings: [{ subject: 'prod', reason: 'no workload of the fleet is in this environment' }],
          error: 'HttpRequestException',
        },
      },
    });
    renderWithProviders(<NotificationBell />);

    await userEvent.click(await screen.findByRole('button', { name: 'Notifications (3)' }));

    expect(screen.getByRole('link', { name: /Repository not read: infra/ })).toHaveAttribute(
      'href',
      'https://forge.example/example/infra',
    );
    expect(screen.getByText(/not found or no access/)).toBeInTheDocument();
    expect(screen.getByText('Unknown name in the description: prod')).toBeInTheDocument();
    expect(screen.getByText('Description unreadable')).toBeInTheDocument();
  });

  it('says the category of each notification in a legend, with how many there are', async () => {
    stubApi({
      '/api/v1/system/status': { ...statusWith({ requiresSecondFactor: false }), exposedSecrets: ['example/shop'] },
    });
    renderWithProviders(<NotificationBell />);

    await userEvent.click(await screen.findByRole('button', { name: 'Notifications (2)' }));

    const legend = screen.getByRole('list', { name: 'Categories' });
    expect(within(legend).getByText('Security')).toHaveTextContent('Security1');
    expect(within(legend).getByText('Setup')).toHaveTextContent('Setup1');
    expect(within(legend).getByText('Agents')).toHaveTextContent('Agents0');
  });

  it('clears one notification, then all, and a cleared one stays cleared while it holds', async () => {
    stubApi({ '/api/v1/system/status': { ...statusWith({}, []), exposedSecrets: ['example/shop', 'example/api'] } });
    const { unmount } = renderWithProviders(<NotificationBell />);

    await userEvent.click(await screen.findByRole('button', { name: 'Notifications (3)' }));
    await userEvent.click(screen.getByRole('button', { name: 'Clear: Secret exposed: shop' }));

    expect(screen.queryByText('Secret exposed: shop')).not.toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Notifications (2)' })).toBeInTheDocument();

    await userEvent.click(screen.getByRole('button', { name: 'Clear all' }));

    expect(screen.getByText('Nothing needs your attention.')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Notifications (0)' })).not.toHaveTextContent('!');
    unmount();
    renderWithProviders(<NotificationBell />);
    expect(await screen.findByRole('button', { name: 'Notifications (0)' })).toBeInTheDocument();
  });

  it('tells again what was cleared once it was gone for a while, not after a reading that failed for a moment', async () => {
    const realNow = Date.now;
    let now = realNow();
    vi.spyOn(Date, 'now').mockImplementation(() => now);
    const readWith = async (secrets: string[], count: number) => {
      stubApi({ '/api/v1/system/status': { ...statusWith(), exposedSecrets: secrets } });
      const view = renderWithProviders(<NotificationBell />);
      await screen.findByRole('button', { name: `Notifications (${count})` });
      return view;
    };
    let view = await readWith(['example/shop'], 1);
    await userEvent.click(screen.getByRole('button', { name: 'Notifications (1)' }));
    await userEvent.click(screen.getByRole('button', { name: 'Clear all' }));
    view.unmount();

    const markedAbsent = () =>
      waitFor(() => expect(localStorage.getItem('orchestrarr.bell.cleared')).toMatch(/example\/shop":\d+/));
    // A reading that misses it, then shows it again a minute later: it stays cleared
    view = await readWith([], 0);
    await markedAbsent();
    view.unmount();
    now += 60_000;
    view = await readWith(['example/shop'], 0);
    view.unmount();

    // Gone for more than ten minutes, then told again: it comes back
    view = await readWith([], 0);
    await markedAbsent();
    view.unmount();
    now += forgottenAfterMs;
    expect(await readWith(['example/shop'], 1)).toBeTruthy();
  });

  it('links nothing to the forge when no forge site is known, and a review with no pull request to its history', async () => {
    stubApi({
      '/api/v1/system/status': {
        ...statusWith(),
        forge: { kind: 'none', configured: false, webUrl: null },
        exposedSecrets: ['example/shop'],
        reviewsWaiting: [{ repository: 'example/api', pullRequest: null, problemId: 'p-2' }],
      },
    });
    renderWithProviders(<NotificationBell />);

    await userEvent.click(await screen.findByRole('button', { name: 'Notifications (2)' }));

    expect(screen.queryByRole('link', { name: /Secret exposed: shop/ })).not.toBeInTheDocument();
    expect(screen.getByText('Secret exposed: shop')).toBeInTheDocument();
    expect(screen.getByRole('link', { name: /Review waiting: api/ })).toHaveAttribute('href', '/history?problem=p-2');
  });
});
