// One colour per step, the same on every panel, so that a step is recognised by its colour from the table to the bars.
// What is only waiting is grey; two steps that touch each other in one bar never share a colour.
const colors: Readonly<Record<string, string>> = {
  waiting: 'var(--inkMuted)',
  planning: 'var(--secondary)',
  handoff: 'var(--infoColor)',
  work: 'var(--purple)',
  fetch: 'hsl(200deg 75% 62%)',
  'base-run': 'var(--warningColor)',
  'prepare-agent': 'hsl(280deg 55% 72%)',
  agent: 'var(--accent)',
  proof: 'var(--successColor)',
  judgement: 'hsl(335deg 70% 72%)',
  'pipeline-wait': 'var(--infoColor)',
  'release-wait': 'var(--pink)',
  'smoke-wait': 'hsl(160deg 55% 60%)',
  'source-wait': 'hsl(45deg 80% 65%)',
  act: 'var(--secondary)',
};

export function stepColor(step: string): string {
  return colors[step] ?? 'var(--inkMuted)';
}
