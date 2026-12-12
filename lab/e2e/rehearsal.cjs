// A rehearsal: instances of the per-case scenarios of lab/scenarios, each moved onto repositories of the test bed (an original or a copy made with `sandbox.sh copy`), composed into one scenario that is planted, ticked
// and followed at once, the way a busy day would be. Each instance keeps its own expectations, checked at the end on its own repositories.
//   {"case": "REHEARSAL", "cases": [{"scenario": "CASE-04.json"}, {"scenario": "CASE-04.json", "as": {"edge-stack": "edge-stack-b"}}, ...]}
// Several instances may share a repository (the flow takes the problems of one repository one at a time): the author of the rehearsal keeps together only cases that do not contradict each other. Two instances that
// plant findings on one repository, or tick the same text there, are refused: the source of findings holds one list per repository, and a tick must name one row.
const fs = require('node:fs');
const path = require('node:path');

const escape = (text) => text.replaceAll(/[.*+?^${}()|[\]\\]/g, String.raw`\$&`);

// Every name of a repository in a scenario, moved: the fields that name a repository, the keys of the findings, and the full names written in titles ("fix: ... of <org>/<repo>")
function moved(value, as, org) {
  const names = Object.keys(as);
  if (names.length === 0) return value;
  const inText = new RegExp(String.raw`${escape(org)}/(${names.map(escape).join('|')})(?![\w-])`, 'g');
  const walk = (node, key) => {
    if (Array.isArray(node)) return node.map((item) => walk(item, key));
    if (node && typeof node === 'object') return Object.fromEntries(Object.entries(node).map(([k, v]) => [key === 'findings' && as[k] ? as[k] : k, walk(v, k)]));
    if (typeof node !== 'string') return node;
    if ((key === 'repo' || key === 'repos' || key === 'greenPipelines') && as[node]) return as[node];
    return node.replace(inText, (_, name) => `${org}/${as[name]}`);
  };
  return walk(value, undefined);
}

// The repositories that an instance works on, after the move
const reposOf = (scenario) => [...new Set([...(scenario.repos ?? []), ...(scenario.plants ?? []).map((p) => p.repo)])];

function compose(rehearsal, dir, org) {
  const instances = rehearsal.cases.map((entry, index) => {
    const source = JSON.parse(fs.readFileSync(path.join(dir, entry.scenario), 'utf8'));
    if (source.cases || source.then) throw new Error(`${entry.scenario}: a rehearsal holds single-round scenarios only`);
    const scenario = moved(source, entry.as ?? {}, org);
    const repos = reposOf(scenario);
    const copies = entry.as ? ` (${Object.values(entry.as).join(', ')})` : '';
    return { name: `${scenario.case}#${index + 1}${copies}`, scenario, repos, primary: repos[0] };
  });
  const findings = {};
  const ticks = [];
  for (const instance of instances) {
    for (const [repo, list] of Object.entries(instance.scenario.findings ?? {})) {
      if (findings[repo]) throw new Error(`${instance.name}: another instance already plants findings on ${repo}`);
      findings[repo] = list;
    }
    // A tick is a text on the instance's first repository, or {text, repo} when the text names rows of several repositories (the repository is moved with the others)
    for (const tick of instance.scenario.tick ?? []) {
      const text = typeof tick === 'string' ? tick : tick.text;
      const repo = typeof tick === 'string' ? instance.primary : tick.repo;
      if (ticks.some((other) => other.text === text && other.repo === repo)) throw new Error(`${instance.name}: "${text}" is ticked twice on ${repo}`);
      ticks.push({ text, repo, instance: instance.name });
    }
  }
  return {
    case: rehearsal.case ?? 'REHEARSAL',
    title: rehearsal.title,
    repos: [...new Set(instances.flatMap((instance) => instance.repos))],
    plants: instances.flatMap((instance) => instance.scenario.plants ?? []),
    findings: Object.keys(findings).length > 0 ? findings : undefined,
    tick: ticks,
    bot: Math.max(0, ...instances.map((instance) => instance.scenario.bot ?? 0)) || undefined,
    instances,
  };
}

// The composed scenario is written next to the scenarios, so that the lab finds the patches it names; it is removed at the end of the run
function writeComposed(composite, dir) {
  const file = path.join(dir, '.rehearsal.json');
  const { instances, ...plain } = composite;
  fs.writeFileSync(file, JSON.stringify({ ...plain, tick: composite.tick.map((tick) => tick.text) }, null, 2));
  return file;
}

// A row of the table belongs to a repository when it names it whole: shop-api is not shop-api-b
const repositoryPattern = (org, repo) => new RegExp(String.raw`(^|[^\w-])(${escape(org)}/)?${escape(repo)}(?![\w-])`);
const namesRepository = (text, org, repo) => repositoryPattern(org, repo).test(text);

module.exports = { compose, writeComposed, namesRepository, repositoryPattern, moved };
