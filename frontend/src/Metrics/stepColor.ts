// One colour per step, the same on every panel, so that a step is recognised by its colour from the table to the bars
const palette = [
  'var(--accent)',
  'var(--secondary)',
  'var(--infoColor)',
  'var(--purple)',
  'var(--pink)',
  'var(--warningColor)',
  'var(--successColor)',
] as const;

const order = [
  'waiting',
  'planning',
  'handoff',
  'work',
  'fetch',
  'base-run',
  'prepare-agent',
  'agent',
  'proof',
  'pipeline-wait',
  'release-wait',
  'judgement',
  'act',
];

export function stepColor(step: string): string {
  const index = order.indexOf(step);
  return palette[(index < 0 ? order.length : index) % palette.length] ?? 'var(--inkMuted)';
}
