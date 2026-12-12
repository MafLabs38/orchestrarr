import { screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it, vi } from 'vitest';

import { renderWithProviders, status, stubApi } from 'testUtils';

import NotificationBell from './NotificationBell';

afterEach(() => {
  vi.unstubAllGlobals();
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

    expect(screen.getByText('The authenticator code is off')).toBeInTheDocument();
    expect(screen.getByText(/Approvals carry no second proof/)).toBeInTheDocument();
    expect(screen.getByLabelText('Important')).toBeInTheDocument();
  });

  it('says that the missions are off, without an exclamation mark, when the host cannot validate through the plan', async () => {
    stubApi({ '/api/v1/system/status': statusWith(), '/api/v1/plan': { available: false } });
    renderWithProviders(<NotificationBell />);

    const bell = await screen.findByRole('button', { name: 'Notifications (1)' });
    expect(bell).not.toHaveTextContent('!');
    await userEvent.click(bell);

    expect(screen.getByText('The missions are off')).toBeInTheDocument();
    expect(screen.getByText(/Nothing can act on this installation yet/)).toBeInTheDocument();
  });

  it('counts what does not stop the work without an exclamation mark and closes on Escape', async () => {
    stubApi({ '/api/v1/system/status': statusWith({}, []) });
    renderWithProviders(<NotificationBell />);

    const bell = await screen.findByRole('button', { name: 'Notifications (1)' });
    expect(bell).toHaveTextContent('1');
    await userEvent.click(bell);
    expect(screen.getByText('No Runner is connected')).toBeInTheDocument();

    await userEvent.keyboard('{Escape}');

    expect(screen.queryByText('No Runner is connected')).not.toBeInTheDocument();
  });

  it('says that the global stop is engaged as an important notification', async () => {
    stubApi({ '/api/v1/system/status': statusWith({ killSwitchEngaged: true }) });
    renderWithProviders(<NotificationBell />);

    await userEvent.click(await screen.findByRole('button', { name: 'Notifications (1)' }));

    expect(screen.getByText('The global stop is engaged')).toBeInTheDocument();
  });

  it('tells an exposed secret at once, as important, with the rotation left to the maintainer', async () => {
    stubApi({ '/api/v1/system/status': { ...statusWith(), exposedSecrets: ['example/shop', 'example/api'] } });
    renderWithProviders(<NotificationBell />);

    const bell = await screen.findByRole('button', { name: 'Notifications (2)' });
    expect(bell).toHaveTextContent('!');
    await userEvent.click(bell);

    expect(screen.getByText('A secret is exposed in example/shop')).toBeInTheDocument();
    expect(screen.getByText('A secret is exposed in example/api')).toBeInTheDocument();
    expect(screen.getAllByText(/Rotate it where it was issued/)).toHaveLength(2);
    expect(screen.getAllByLabelText('Important')).toHaveLength(2);
  });

  it('tells a secret that may have left through what the agent pushed, as important, with the secret to revoke', async () => {
    stubApi({
      '/api/v1/system/status': {
        ...statusWith(),
        suspectedExposures: [
          { repository: 'example/shop', reason: 'suspected exposure: the change reads SONAR_TOKEN' },
        ],
      },
    });
    renderWithProviders(<NotificationBell />);

    const bell = await screen.findByRole('button', { name: 'Notifications (1)' });
    expect(bell).toHaveTextContent('!');
    await userEvent.click(bell);

    expect(screen.getByText('A secret may have left example/shop')).toBeInTheDocument();
    expect(screen.getByText(/revoke the secret where it was issued.*SONAR_TOKEN/)).toBeInTheDocument();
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
          },
        ],
      },
    });
    renderWithProviders(<NotificationBell />);

    const bell = await screen.findByRole('button', { name: 'Notifications (1)' });
    expect(bell).not.toHaveTextContent('!');
    await userEvent.click(bell);

    expect(screen.getByText('An agent found something at example/shop')).toBeInTheDocument();
    expect(screen.getByText(/health check answers before the database is up/)).toBeInTheDocument();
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
          },
        ],
      },
    });
    renderWithProviders(<NotificationBell />);

    const bell = await screen.findByRole('button', { name: 'Notifications (1)' });
    expect(bell).toHaveTextContent('!');
    await userEvent.click(bell);

    expect(screen.getByText('The controller flags something at example/shop')).toBeInTheDocument();
    expect(screen.getByText(/linked a folder of the machine/)).toBeInTheDocument();
  });

  it("tells a merge that waits for the maintainer's review, as important, with the pull request to review", async () => {
    stubApi({
      '/api/v1/system/status': { ...statusWith(), reviewsWaiting: [{ repository: 'example/shop', pullRequest: 7 }] },
    });
    renderWithProviders(<NotificationBell />);

    const bell = await screen.findByRole('button', { name: 'Notifications (1)' });
    expect(bell).toHaveTextContent('!');
    await userEvent.click(bell);

    expect(screen.getByText('A pull request of example/shop waits for your review')).toBeInTheDocument();
    expect(screen.getByText(/requires a person's review before the merge \(#7\)/)).toBeInTheDocument();
  });

  it('tells the problems that nothing can act on, by reason, instead of rows that cannot be ticked', async () => {
    stubApi({
      '/api/v1/system/status': {
        ...statusWith(),
        notActionable: [
          { application: 'shop', description: 'node 14-alpine → 25-alpine', why: 'notLongTermSupport' },
          { application: 'cart', description: 'node 14-alpine → 25-alpine', why: 'notLongTermSupport' },
        ],
      },
    });
    renderWithProviders(<NotificationBell />);

    await userEvent.click(await screen.findByRole('button', { name: 'Notifications (1)' }));

    expect(screen.getByText('2 problem(s) that Orchestrarr leaves aside')).toBeInTheDocument();
    expect(
      screen.getByText(/not a long-term release.*shop: node 14-alpine → 25-alpine; cart: node 14-alpine → 25-alpine/),
    ).toBeInTheDocument();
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

    expect(screen.getByText('A repository of the description is not read: example/infra')).toBeInTheDocument();
    expect(screen.getByText(/not found or no access/)).toBeInTheDocument();
    expect(screen.getByText("The description names 'prod'")).toBeInTheDocument();
    expect(screen.getByText('The code of the description could not be read')).toBeInTheDocument();
  });
});
