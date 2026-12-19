import { historyOf } from 'Flow/HistoryPage';
import { stepName } from 'Metrics/stepNames';
import { usePlanStatus } from 'Missions/useMissions';
import useSystemStatus from 'System/useSystemStatus';
import type { SystemStatus } from 'typings/api';
import { describeWhyShort } from 'Utilities/describe';
import translate from 'Utilities/translate';

// What a notification is about, shown by a colour and an icon, with a legend in the bell (ADR 0090)
export const categories = ['security', 'work', 'agents', 'setup'] as const;
export type NotificationCategory = (typeof categories)[number];

// Where a click on the notification leads: a screen of Orchestrarr, or a page of the forge
export type NotificationLink = { to: string; href?: never } | { href: string; to?: never };

export interface Notification {
  // Stable while the same thing holds: a cleared notification comes back only when its id is a new one
  id: string;
  category: NotificationCategory;
  // An important one is for something that lowers security or stops the work: it gets the exclamation mark and is counted
  important: boolean;
  title: string;
  text: string;
  link?: NotificationLink;
  // When it was said, for what an agent said
  at?: string;
  // The problems of a group, each with its own link
  items?: { text: string; href?: string }[];
}

type Status = SystemStatus;

// A repository is named without its owner, which is the same for the whole scope; the link and the hover give the whole name
const short = (repository: string) => repository.slice(repository.lastIndexOf('/') + 1);

// An agent's words are quoted, never shown as the product's own (FR-NOT-2)
const quoted = (text: string) => `“${text}”`;

const forgePage = (status: Status, path: string): NotificationLink | undefined =>
  status.forge.webUrl ? { href: `${status.forge.webUrl}${path}` } : undefined;

const problemPage = (problemId: string | null | undefined): NotificationLink | undefined =>
  problemId ? { to: historyOf(problemId) } : undefined;

function security(status: Status): Notification[] {
  return [
    // A credential committed in the code: removing it from the code does not revoke it, and only the maintainer can rotate it
    ...status.exposedSecrets.map((repository) => ({
      id: `exposed-secret:${repository}`,
      category: 'security' as const,
      important: true,
      title: translate('NotificationExposedSecretTitle', { repository: short(repository) }),
      text: translate('NotificationExposedSecretText'),
      link: forgePage(status, `${repository}/security/secret-scanning`),
    })),
    // The CI already ran what the agent pushed: a secret it gives to that branch may have left
    ...status.suspectedExposures.map((exposure) => ({
      id: `suspected-exposure:${exposure.repository}:${exposure.reason}`,
      category: 'security' as const,
      important: true,
      title: translate('NotificationSuspectedExposureTitle', { repository: short(exposure.repository) }),
      text: translate('NotificationSuspectedExposureText', { reason: exposure.reason }),
      link: problemPage(exposure.problemId),
    })),
    ...status.controllerFlags.map((flag) => ({
      id: `controller-flag:${flag.repository}:${flag.at}:${flag.text.slice(0, 40)}`,
      category: 'security' as const,
      important: true,
      title: translate('NotificationControllerFlagTitle', { repository: short(flag.repository) }),
      text: quoted(flag.text),
      link: problemPage(flag.problemId),
      at: flag.at,
    })),
  ];
}

function work(status: Status): Notification[] {
  const notifications: Notification[] = [];
  if (status.approvals.killSwitchEngaged) {
    notifications.push({
      id: 'global-stop',
      category: 'work',
      important: true,
      title: translate('NotificationStopTitle'),
      text: translate('NotificationStopText'),
      link: { to: '/system/status' },
    });
  }
  // A merge that waits for the maintainer's review is a person's action: the work goes on by itself once it is given (CASE-15)
  for (const review of status.reviewsWaiting) {
    const onForge =
      review.pullRequest === null ? undefined : forgePage(status, `${review.repository}/pull/${review.pullRequest}`);
    notifications.push({
      id: `review-waiting:${review.repository}:${review.pullRequest ?? ''}`,
      category: 'work',
      important: true,
      title: translate('NotificationReviewWaitingTitle', {
        repository: short(review.repository),
        pullRequest: review.pullRequest === null ? '' : `#${review.pullRequest}`,
      }).trim(),
      text: translate('NotificationReviewWaitingText'),
      link: onForge ?? problemPage(review.problemId),
    });
  }
  // Work that runs beyond its target is looked at while it runs, not hours later (ADR 0105): one notice per problem and step, while it lasts
  for (const overrun of status.overruns) {
    notifications.push({
      id: `overrun:${overrun.problemId}:${overrun.step}:${overrun.startedAt}`,
      category: 'work',
      important: true,
      title: translate('NotificationOverrunTitle', {
        repository: overrun.repository === null ? '' : short(overrun.repository),
        step: stepName(overrun.step),
      }).trim(),
      text: translate('NotificationOverrunText', {
        elapsed: Math.round(overrun.elapsedSeconds / 60),
        target: Math.round(overrun.targetSeconds / 60),
      }),
      link: problemPage(overrun.problemId),
      at: overrun.startedAt,
    });
  }
  // A problem that nothing can act on is not a row of the decisions: it is said here, by reason, with the problems it concerns
  const byWhy = new Map<string, Status['notActionable']>();
  for (const left of status.notActionable) {
    byWhy.set(left.why, [...(byWhy.get(left.why) ?? []), left]);
  }
  for (const [why, lefts] of byWhy) {
    notifications.push({
      id: `not-actionable:${why}`,
      category: 'work',
      important: false,
      title: translate('NotificationNotActionableTitle', { count: lefts.length, why: describeWhyShort(lefts[0].why) }),
      text: translate('NotificationNotActionableText'),
      items: lefts.map((left) => ({
        text: `${short(left.application)}: ${left.description}`,
        href: left.url ?? undefined,
      })),
    });
  }
  return notifications;
}

// What an agent found beside its task is told for a day: the maintainer decides whether it is a problem to work on (ADR 0079)
function agents(status: Status): Notification[] {
  return status.agentFindings.map((finding) => ({
    id: `agent-finding:${finding.repository}:${finding.at}:${finding.text.slice(0, 40)}`,
    category: 'agents' as const,
    important: false,
    title: translate('NotificationAgentFindingTitle', { repository: short(finding.repository) }),
    text: quoted(finding.text),
    link: problemPage(finding.problemId),
    at: finding.at,
  }));
}

function setup(status: Status, missionsAvailable: boolean | undefined): Notification[] {
  const notifications: Notification[] = [];
  if (!status.approvals.requiresSecondFactor) {
    notifications.push({
      id: 'second-factor-off',
      category: 'setup',
      important: true,
      title: translate('NotificationSecondFactorOffTitle'),
      text: translate('NotificationSecondFactorOffText'),
      link: { to: '/system/options' },
    });
  }
  // Without the missions nothing can be validated: said once, here, and not on every screen
  if (missionsAvailable === false) {
    notifications.push({
      id: 'missions-off',
      category: 'setup',
      important: false,
      title: translate('NotificationMissionsOffTitle'),
      text: translate('NotificationMissionsOffText'),
      link: { to: '/missions' },
    });
  }
  if (status.source.error !== null) {
    notifications.push({
      id: 'source-error',
      category: 'setup',
      important: false,
      title: translate('NotificationSourceTitle'),
      text: translate('NotificationSourceText'),
      link: { to: '/system/status' },
    });
  }
  if (!status.runners.some((runner) => runner.connected)) {
    notifications.push({
      id: 'no-runner',
      category: 'setup',
      important: false,
      title: translate('NotificationNoRunnerTitle'),
      text: translate('NotificationNoRunnerText'),
      link: { to: '/system/status' },
    });
  }
  for (const problem of status.code.problems) {
    notifications.push({
      id: `code-problem:${problem.repository}:${problem.reason}`,
      category: 'setup',
      important: false,
      title: translate('NotificationCodeProblemTitle', { repository: short(problem.repository) }),
      text: translate('NotificationCodeProblemText', { reason: problem.reason }),
      link: forgePage(status, problem.repository),
    });
  }
  for (const warning of status.code.warnings) {
    notifications.push({
      id: `code-warning:${warning.subject}`,
      category: 'setup',
      important: false,
      title: translate('NotificationCodeWarningTitle', { subject: warning.subject }),
      text: translate('NotificationCodeWarningText', { reason: warning.reason }),
    });
  }
  if (status.code.error !== null) {
    notifications.push({
      id: 'code-error',
      category: 'setup',
      important: false,
      title: translate('NotificationCodeErrorTitle'),
      text: translate('NotificationCodeErrorText', { error: status.code.error }),
    });
  }
  return notifications;
}

// The newest first among what an agent said; the rest keeps its order
const newestFirst = (a: Notification, b: Notification) => (b.at ?? '').localeCompare(a.at ?? '');

// What the header's bell says, from the status of the host, grouped by category. They are not a log (the Activity screen is): each is a state that
// holds now and goes away when it stops holding. `readAt` is when everything the bell reads was read (none while it is still being read), so that what
// was cleared is not forgotten too soon.
export default function useNotifications(): { notifications: Notification[]; readAt: number | null } {
  const { data: status, dataUpdatedAt } = useSystemStatus();
  const { data: plan, isPending: planPending } = usePlanStatus();
  if (!status) {
    return { notifications: [], readAt: null };
  }
  return {
    notifications: [
      ...security(status).sort(newestFirst),
      ...work(status),
      ...agents(status).sort(newestFirst),
      ...setup(status, plan?.available),
    ],
    readAt: planPending ? null : dataUpdatedAt,
  };
}
