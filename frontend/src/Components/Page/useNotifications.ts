import { usePlanStatus } from 'Missions/useMissions';
import useSystemStatus from 'System/useSystemStatus';
import { describeWhy } from 'Utilities/describe';
import translate from 'Utilities/translate';

export interface Notification {
  id: string;
  // An important one is for something that lowers security or stops the work: it gets the exclamation mark and is counted
  important: boolean;
  title: string;
  text: string;
}

// Without the missions nothing can be validated: said once, here, and not on every screen
function missionsOffNotice(available: boolean | undefined): Notification[] {
  return available === false
    ? [
        {
          id: 'missions-off',
          important: false,
          title: translate('NotificationMissionsOffTitle'),
          text: translate('NotificationMissionsOffText'),
        },
      ]
    : [];
}

// What an agent found beside its task is told for a day: the maintainer decides whether it is a problem to work on, nothing starts from it by itself (ADR 0079)
function agentFindingNotices(findings: { repository: string; text: string; at: string }[]): Notification[] {
  return findings.map((finding) => ({
    id: `agent-finding:${finding.repository}:${finding.at}:${finding.text.slice(0, 40)}`,
    important: false,
    title: translate('NotificationAgentFindingTitle', { repository: finding.repository }),
    text: translate('NotificationAgentFindingText', { text: finding.text }),
  }));
}

function controllerFlagNotices(flags: { repository: string; text: string; at: string }[]): Notification[] {
  return flags.map((flag) => ({
    id: `controller-flag:${flag.repository}:${flag.at}:${flag.text.slice(0, 40)}`,
    important: true,
    title: translate('NotificationControllerFlagTitle', { repository: flag.repository }),
    text: translate('NotificationControllerFlagText', { text: flag.text }),
  }));
}

// What the header's bell says, from the status of the host. They are not a log (the Activity screen is): each is a state that holds now and goes
// away when it stops holding.
export default function useNotifications(): Notification[] {
  const { data: status } = useSystemStatus();
  const { data: plan } = usePlanStatus();
  if (!status) {
    return [];
  }
  const notifications: Notification[] = [];
  if (!status.approvals.requiresSecondFactor) {
    notifications.push({
      id: 'second-factor-off',
      important: true,
      title: translate('NotificationSecondFactorOffTitle'),
      text: translate('NotificationSecondFactorOffText'),
    });
  }
  notifications.push(...missionsOffNotice(plan?.available));
  if (status.approvals.killSwitchEngaged) {
    notifications.push({
      id: 'global-stop',
      important: true,
      title: translate('NotificationStopTitle'),
      text: translate('NotificationStopText'),
    });
  }
  // A credential committed in the code is told at once: removing it from the code does not revoke it, and only the maintainer can rotate it
  for (const repository of status.exposedSecrets) {
    notifications.push({
      id: `exposed-secret:${repository}`,
      important: true,
      title: translate('NotificationExposedSecretTitle', { repository }),
      text: translate('NotificationExposedSecretText'),
    });
  }
  // A merge that waits for the maintainer's review is a person's action: the work goes on by itself once it is given (CASE-15)
  for (const review of status.reviewsWaiting) {
    notifications.push({
      id: `review-waiting:${review.repository}:${review.pullRequest ?? ''}`,
      important: true,
      title: translate('NotificationReviewWaitingTitle', { repository: review.repository }),
      text: translate('NotificationReviewWaitingText', {
        pullRequest: review.pullRequest === null ? '' : `#${review.pullRequest}`,
      }),
    });
  }
  // The CI already ran what the agent pushed: a secret it gives to that branch may have left, and only the maintainer can revoke it
  for (const exposure of status.suspectedExposures) {
    notifications.push({
      id: `suspected-exposure:${exposure.repository}:${exposure.reason}`,
      important: true,
      title: translate('NotificationSuspectedExposureTitle', { repository: exposure.repository }),
      text: translate('NotificationSuspectedExposureText', { reason: exposure.reason }),
    });
  }
  notifications.push(...controllerFlagNotices(status.controllerFlags), ...agentFindingNotices(status.agentFindings));
  // A problem that nothing can act on is not a row of the decisions: it is said here, by reason, with the problems it concerns
  const byWhy = new Map<string, typeof status.notActionable>();
  for (const left of status.notActionable) {
    byWhy.set(left.why, [...(byWhy.get(left.why) ?? []), left]);
  }
  for (const [why, lefts] of byWhy) {
    notifications.push({
      id: `not-actionable:${why}`,
      important: false,
      title: translate('NotificationNotActionableTitle', { count: lefts.length }),
      text: [
        describeWhy(lefts[0].why),
        lefts.map((left) => left.application + ': ' + left.description).join('; '),
      ].join(' '),
    });
  }
  if (status.source.error !== null) {
    notifications.push({
      id: 'source-error',
      important: false,
      title: translate('NotificationSourceTitle'),
      text: translate('NotificationSourceText'),
    });
  }
  if (!status.runners.some((runner) => runner.connected)) {
    notifications.push({
      id: 'no-runner',
      important: false,
      title: translate('NotificationNoRunnerTitle'),
      text: translate('NotificationNoRunnerText'),
    });
  }
  for (const problem of status.code.problems) {
    notifications.push({
      id: `code-problem:${problem.repository}:${problem.reason}`,
      important: false,
      title: translate('NotificationCodeProblemTitle', { repository: problem.repository }),
      text: translate('NotificationCodeProblemText', { reason: problem.reason }),
    });
  }
  for (const warning of status.code.warnings) {
    notifications.push({
      id: `code-warning:${warning.subject}`,
      important: false,
      title: translate('NotificationCodeWarningTitle', { subject: warning.subject }),
      text: translate('NotificationCodeWarningText', { reason: warning.reason }),
    });
  }
  if (status.code.error !== null) {
    notifications.push({
      id: 'code-error',
      important: false,
      title: translate('NotificationCodeErrorTitle'),
      text: translate('NotificationCodeErrorText', { error: status.code.error }),
    });
  }
  return notifications;
}
