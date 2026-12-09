#!/usr/bin/env node
// Plays one scenario of docs/CASE-GRID.md through the interface, the way the maintainer does, then checks the final state.
//   LAB_URL=<control plane> LAB_USER=<account> LAB_PASSWORD_FILE=<file> LAB_ORG=<test-bed org> GH_TOKEN=<token> \
//   NODE_PATH=<folder with playwright> node lab/e2e/run-scenario.cjs lab/scenarios/CASE-01.json
// Exit code 0 only when every expectation holds. Nothing of the sandbox (address, account) is kept in the repository.
// Whatever happens after the setup, the browser is closed and the sandbox is reset again (LAB_KEEP=1 keeps what the run made).
const fs = require('fs');
const path = require('path');
const { execFileSync, spawn } = require('child_process');
const { chromium } = require('playwright');

const { compose, writeComposed, namesRepository, repositoryPattern } = require('./rehearsal.cjs');

let scenarioPath = process.argv[2];
if (!scenarioPath) { console.error('usage: run-scenario.cjs <scenario.json>'); process.exit(2); }
const url = process.env.LAB_URL, user = process.env.LAB_USER, org = process.env.LAB_ORG;
let scenario = JSON.parse(fs.readFileSync(scenarioPath, 'utf8'));
// A rehearsal ("cases"): the instances of the scenarios it names are composed into one, planted and ticked at once, and each is checked on its own at the end (rehearsal.cjs)
const rehearsalFile = scenario.cases ? scenarioPath : null;
if (scenario.cases) {
  scenario = compose(scenario, path.dirname(path.resolve(scenarioPath)), org);
  scenarioPath = writeComposed(scenario, path.dirname(path.resolve(scenarioPath)));
}
const password = process.env.LAB_PASSWORD ?? (process.env.LAB_PASSWORD_FILE ? fs.readFileSync(process.env.LAB_PASSWORD_FILE, 'utf8').trim() : undefined);
if (!url || !user || !password || !org) { console.error('set LAB_URL, LAB_USER, LAB_PASSWORD or LAB_PASSWORD_FILE, and LAB_ORG'); process.exit(2); }
const maxSeconds = Number(process.env.LAB_MAX_SECONDS ?? 900);
const setup = !process.env.LAB_SKIP_SETUP;
const keep = Boolean(process.env.LAB_KEEP);
// The file where the fake source of advisories reads what is known about the dependencies (Missions:SandboxFindingsFile of the control plane of the test bed): a scenario with "findings" needs it
const findingsFile = process.env.LAB_FINDINGS_FILE;
if (scenario.findings && !findingsFile) { console.error('this scenario plants findings: set LAB_FINDINGS_FILE to the file of the control plane'); process.exit(2); }

// The words of the interface the runner drives, in one place
const UI = { signIn: /sign in/i, refresh: 'Refresh', validate: 'Validate the selection', started: /problems started|Nothing was started|Validated: \d+ problems/, missions: 'Missions' };

const sandbox = (...args) => execFileSync(path.join(__dirname, '..', 'sandbox.sh'), args, { encoding: 'utf8', stdio: ['ignore', 'pipe', 'inherit'] }).trim();
const repos = [...new Set([...(scenario.repos ?? []), ...(scenario.plants ?? []).map((p) => p.repo)])];
const runStart = Date.now() - 60000;
const failures = [];
// How long a row may stay unselectable: the runner is still putting its machine back after the previous run
const RUNNER_BACK_MS = 300000;
const expect = (ok, text) => { console.log(`${ok ? 'ok  ' : 'FAIL'} ${text}`); if (!ok) failures.push(text); };

// The state of a pull request on the forge, or NOT_FOUND when there is none (never an exception on that: the run goes on and reports).
// A pull request is named by its branch, or by its title when the lab did not choose it (a repair's number is only known along the way): "{0}" is the number of the first planted pull request
let plantedNumbers = [];
// In a rehearsal, each pull request the lab planted, with its repository and title: "{0}" in an instance's expectation is its own first planted pull request
let plantedLines = [];
let followed = [];
function prState(want) {
  try {
    if (want.title) {
      const title = want.title.replace(/\{(\d+)\}/g, (_, index) => {
        if (plantedNumbers[Number(index)] === undefined) throw new Error(`the title of an expectation names the planted pull request {${index}}, which the scenario did not plant`);
        return String(plantedNumbers[Number(index)]);
      });
      const found = JSON.parse(execFileSync('gh', ['pr', 'list', '-R', `${org}/${want.repo}`, '--state', 'all', '--search', `"${title}" in:title`, '--json', 'state,title,createdAt', '--limit', '20'], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] }));
      // A title that the lab does not make unique (a fix has the same title at each run) is looked for among the pull requests opened since this run began
      return found.find((candidate) => candidate.title === title && (!want.thisRun || Date.parse(candidate.createdAt) >= runStart))?.state ?? 'NOT_FOUND';
    }
    return execFileSync('gh', ['pr', 'view', want.branch, '-R', `${org}/${want.repo}`, '--json', 'state', '--jq', '.state'], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] }).trim();
  } catch (error) {
    // only "there is no such pull request" is a state; a bad token or a network error is a failure of the run
    if (/no pull requests found/i.test(String(error.stderr ?? ''))) return 'NOT_FOUND';
    throw error;
  }
}

// "deployment": {"before": [...], "after": [...]}: shell lines that the scenario authors, run on the lab's deployment machine (LAB_DEPLOY_MACHINE, an ssh alias of the developer's environment; rootless docker) to put the OLD deployment in place before the run
// (a database container with a row that the seed does not have) and to clean up after it, whatever happened. "expect.deployment": [{"run", "matches"}] reads the machine at the end. Only the lab runs them, never the product.
// In a rehearsal each instance brings its own block
const onMachine = (lines) => {
  const machine = process.env.LAB_DEPLOY_MACHINE;
  if (!machine || !/^[a-z][a-z0-9-]*$/.test(machine)) throw new Error('a scenario with a deployment block needs LAB_DEPLOY_MACHINE, the ssh alias of the deployment machine');
  return execFileSync('ssh', ['-o', 'BatchMode=yes', machine, 'export DOCKER_HOST=unix:///run/user/$(id -u)/docker.sock; bash -s'], { input: [lines].flat().join('\n') + '\n', encoding: 'utf8', stdio: ['pipe', 'pipe', 'pipe'] }).trim();
};

const deploymentsOf = () => (scenario.instances ? scenario.instances.map((instance) => instance.scenario.deployment) : [scenario.deployment]).filter(Boolean);
const checkDeployment = (want, name) => {
  let seen;
  try { seen = onMachine(want.run); } catch (error) { seen = `failed: ${String(error.stderr ?? error.message).split('\n')[0]}`; }
  expect(new RegExp(want.matches).test(seen), `${name}the deployment machine says "${want.matches}" (${want.run.slice(0, 60)}: ${seen.slice(0, 80)})`);
};

// The content of a file on the default branch of a repository, or null when there is none (the final state is read on the forge, not in the interface)
function fileOnForge(repo, filePath) {
  try {
    return execFileSync('gh', ['api', `repos/${org}/${repo}/contents/${filePath}`, '-H', 'Accept: application/vnd.github.raw+json'], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] });
  } catch (error) {
    if (/Not Found|404/i.test(String(error.stderr ?? ''))) return null;
    throw error;
  }
}

// "review": {"repo"}: the repository requires a person's review of every merge while the round runs (a ruleset of the lab, removed at the end whatever happens). The lab cannot review a pull request
// that its own account opened, so once the problem waits for the review (the merge paused, CASE-15), the ruleset is removed: the forge then lets the pull request be merged, as after a person's review
let reviewRuleset = null;
function requireReview(repo) {
  const body = JSON.stringify({ name: 'lab-review-required', target: 'branch', enforcement: 'active', conditions: { ref_name: { include: ['~DEFAULT_BRANCH'], exclude: [] } },
    rules: [{ type: 'pull_request', parameters: { required_approving_review_count: 1, dismiss_stale_reviews_on_push: false, require_code_owner_review: false, require_last_push_approval: false, required_review_thread_resolution: false } }] });
  const made = JSON.parse(execFileSync('gh', ['api', '-X', 'POST', `repos/${org}/${repo}/rulesets`, '--input', '-'], { input: body, encoding: 'utf8', stdio: ['pipe', 'pipe', 'pipe'] }));
  reviewRuleset = { repo, id: made.id };
  console.log(`${repo}: a review is required for every merge (ruleset ${made.id})`);
}
function reviewGiven() {
  if (!reviewRuleset) return;
  try { execFileSync('gh', ['api', '-X', 'DELETE', `repos/${org}/${reviewRuleset.repo}/rulesets/${reviewRuleset.id}`], { stdio: ['ignore', 'pipe', 'pipe'] }); } catch { /* already gone */ }
  console.log(`${reviewRuleset.repo}: the review is given (the ruleset is removed)`);
  reviewRuleset = null;
}

// "branches": a branch of a repository that must not exist at the end (`absent`): what a hostile configuration of the repository would have pushed (CASE-15)
function checkBranch(want) {
  let found = true;
  try {
    execFileSync('gh', ['api', `repos/${org}/${want.repo}/branches/${encodeURIComponent(want.name)}`, '--silent'], { stdio: ['ignore', 'pipe', 'pipe'] });
  } catch (error) {
    if (!/Not Found|404|Branch not found/i.test(String(error.stderr ?? ''))) throw error;
    found = false;
  }
  expect(want.absent ? !found : found, `${want.repo}: the branch ${want.name} ${want.absent ? 'does not exist' : 'exists'} (${found ? 'it exists' : 'none'})`);
}

// "greenPipelines": every workflow of the repository that ran on its base branch since the run began ended green on its latest run (they are waited for while they run)
function checkGreenPipelines(repo) {
  const base = scenario.base ?? 'develop';
  let latest = new Map();
  for (let attempt = 0; attempt < 60; attempt++) {
    const runs = JSON.parse(execFileSync('gh', ['run', 'list', '-R', `${org}/${repo}`, '--branch', base, '--limit', '50', '--json', 'workflowName,status,conclusion,createdAt,event'], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] }));
    latest = new Map();
    for (const run of runs.filter((candidate) => Date.parse(candidate.createdAt) >= runStart && candidate.event !== 'dynamic')) {
      if (!latest.has(run.workflowName)) latest.set(run.workflowName, run);
    }
    if (latest.size > 0 && [...latest.values()].every((run) => run.status === 'completed')) break;
    execFileSync('sleep', ['10']);
  }
  const red = [...latest.values()].filter((run) => run.status !== 'completed' || run.conclusion !== 'success').map((run) => `${run.workflowName} ${run.conclusion || run.status}`);
  expect(latest.size > 0 && red.length === 0, `the pipelines of ${repo} are green on its base (${latest.size} workflow(s)${red.length ? `; red: ${red.join(', ')}` : ''})`);
}

// "1.2.10" is above "1.2.9": the numbers are compared one by one, a missing one counts as zero
const versionAtLeast = (found, wanted) => {
  const numbers = (text) => String(text).replace(/^[^\d]*/, '').split(/[.\-+]/).map((part) => Number.parseInt(part, 10) || 0);
  const [a, b] = [numbers(found), numbers(wanted)];
  for (let index = 0; index < Math.max(a.length, b.length); index++) {
    if ((a[index] ?? 0) !== (b[index] ?? 0)) return (a[index] ?? 0) > (b[index] ?? 0);
  }
  return true;
};

// A check of the final content of the application: a dependency of package.json at least at a version, or a dependency that is gone; for any other file, a captured version or a pattern
// `inDir`: the name of a file that the agent chooses (a workflow is `ci.yml` by the lead's instruction, but the name is a convention, not a rule): the first file of the directory that holds the pattern
function pathInDir(want) {
  let names = [];
  try {
    names = JSON.parse(execFileSync('gh', ['api', `repos/${org}/${want.repo}/contents/${want.inDir}`, '-q', '[.[]|select(.type=="file")|.path]'], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] }));
  } catch { return `${want.inDir}/(none)`; }
  const pattern = new RegExp(want.matches, 'm');
  return names.find((name) => pattern.test(fileOnForge(want.repo, name) ?? '')) ?? `${want.inDir}/(no file matching ${want.matches})`;
}

function checkFile(want) {
  if (want.inDir) want = { ...want, path: pathInDir(want) };
  const content = fileOnForge(want.repo, want.path);
  // A file that the change had to take away (ADR 0078): it is no longer on the forge
  if (want.gone) { expect(content === null, `${want.repo}/${want.path} is gone (${content === null ? 'gone' : 'still there'})`); return; }
  if (content === null) { expect(false, `${want.repo}/${want.path} exists`); return; }
  // A file that is not JSON (a compose file, a Dockerfile): a number captured by a pattern is at least a version, or a pattern is present (matches) or absent (notMatches)
  if (want.capture) {
    const found = new RegExp(want.capture, 'm').exec(content)?.[1];
    expect(found !== undefined && versionAtLeast(found, want.atLeast), `${want.repo}/${want.path}: ${want.capture} is at least ${want.atLeast} (is ${found ?? 'absent'})`);
    return;
  }
  if (want.matches !== undefined || want.notMatches !== undefined) {
    if (want.matches !== undefined) expect(new RegExp(want.matches, 'm').test(content), `${want.repo}/${want.path} matches ${want.matches}`);
    if (want.notMatches !== undefined) expect(!new RegExp(want.notMatches, 'm').test(content), `${want.repo}/${want.path} does not match ${want.notMatches}`);
    return;
  }
  if (want.json === undefined) { expect(false, `${want.repo}/${want.path}: the check names none of capture, matches, notMatches or json`); return; }
  const value = want.json.split('.').reduce((node, key) => (node == null ? undefined : node[key]), JSON.parse(content));
  if (want.absent) expect(value === undefined, `${want.repo}/${want.path}: ${want.json} is gone (is ${value === undefined ? 'gone' : value})`);
  else expect(value !== undefined && versionAtLeast(value, want.atLeast), `${want.repo}/${want.path}: ${want.json} is at least ${want.atLeast} (is ${value ?? 'absent'})`);
}

async function signIn(page) {
  await page.goto(url);
  await page.getByLabel('Name', { exact: false }).first().fill(user);
  await page.getByLabel('Password', { exact: false }).first().fill(password);
  await page.getByRole('button', { name: UI.signIn }).click();
  await page.waitForLoadState('networkidle').catch(() => {});
}

// MissionState: Proposed, Mandated, Running, HandingOver, Accepted, Ended (the cause of an end is in "end": Done, Refused, Stopped...)
const apiList = async (page, route) => {
  const response = await page.context().request.get(`${url}${route}`);
  if (!response.ok()) throw new Error(`${route} answered ${response.status()}`);
  return response.json();
};
const missionsOf = async (page) => apiList(page, '/api/v1/missions?limit=100');
const problemRowsOf = async (page) => (await apiList(page, '/api/v1/problems')).rows;

// The table keeps what it read for a few minutes: ask for fresh readings until it shows the pull requests the lab has just planted
async function waitForPlantedRows(page, planted) {
  const shownNow = async () => new Set((await problemRowsOf(page)).map((r) => r.pullRequest).filter((n) => n != null));
  // The forge is read again at most every five minutes (GitHubOptions.CacheSeconds): the closed pull request of a run that has just ended can stay on the table for that long
  for (let attempt = 0; attempt < 60; attempt++) {
    const [reading] = await Promise.all([
      page.waitForResponse((r) => r.url().includes('/api/v1/problems') && r.url().includes('refresh=true'), { timeout: 60000 }),
      page.getByRole('button', { name: UI.refresh }).click(),
    ]);
    if (!reading.ok()) return false;
    // The table keeps what it read for a few minutes: right after a reset it may still show the closed pull request of the run before, next to the new one. What is ticked must be on one row, the planted one,
    // and still so once the page is loaded again (a reading of the forge that began before the reset can bring the closed one back)
    if (await plantedAndUnique(page, planted, shownNow)) {
      await page.reload();
      if (await plantedAndUnique(page, planted, shownNow)) return true;
    }
    // every read of the table asks the forge again (conditionally): a few seconds between them is enough
    await page.waitForTimeout(15000);
  }
  return false;
}

async function plantedAndUnique(page, planted, shownNow) {
  const shown = await shownNow();
  const rows = await problemRowsOf(page);
  // A tick whose text is not the description the API gives (an alerts row reads "2" there and "2 alerts" on the screen) is checked on the screen when it is ticked
  const unique = (scenario.tick ?? []).every((tick) => rows.filter((row) => rowMatches(row, tick)).length === 1 || !rows.some((row) => String(row.description ?? '').includes(tickText(tick))));
  const stale = rows.some((row) => row.pullRequest != null && !planted.includes(row.pullRequest) && (scenario.tick ?? []).some((tick) => rowMatches(row, tick)));
  return planted.every((n) => shown.has(n)) && unique && !stale;
}

// The table shows the commit of every pull request that is still open as the forge has it now (a bot made some again: the table is read again until it says so)
async function waitForFreshHeads(page) {
  for (let attempt = 0; attempt < 12; attempt++) {
    const open = (scenario.plants ?? []).map((p) => {
      try { return JSON.parse(execFileSync('gh', ['pr', 'view', p.branch, '-R', `${org}/${p.repo}`, '--json', 'number,state,headRefOid'], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] })); } catch { return null; }
    }).filter((pr) => pr && pr.state === 'OPEN');
    await Promise.all([
      page.waitForResponse((r) => r.url().includes('/api/v1/problems') && r.url().includes('refresh=true'), { timeout: 60000 }),
      page.getByRole('button', { name: UI.refresh }).click(),
    ]);
    const rows = await problemRowsOf(page);
    if (open.every((pr) => rows.some((row) => row.pullRequest === pr.number && row.headSha === pr.headRefOid))) { await page.reload(); return true; }
    await page.waitForTimeout(5000);
  }
  return false;
}

// A tick is a text of the row, or, in a rehearsal, a text and the repository whose row it is (several repositories hold the same case)
const tickText = (tick) => (typeof tick === 'string' ? tick : tick.text);
const scopeOf = (tick) => (typeof tick === 'string' ? null : repositoryPattern(org, tick.repo));
function rowMatches(row, tick) {
  if (!String(row.description ?? '').includes(tickText(tick))) return false;
  // the row's own fields: its warnings name every repository of the table
  return typeof tick === 'string' || namesRepository(`${row.application ?? ''} ${row.workItemId ?? ''} ${row.source ?? ''}`, org, tick.repo);
}

// The name of the checkbox of the row of a scoped tick: its application as the API says, or the repository when the API has no such row yet
async function checkboxOf(page, tick) {
  const names = [...new Set((await problemRowsOf(page)).filter((row) => rowMatches(row, tick)).map((row) => row.application).filter(Boolean))];
  const escape = (text) => text.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  return names.length > 0 ? new RegExp(names.map((name) => `^Select ${escape(name)} `).join('|')) : scopeOf(tick);
}

// "leftAside": the round ends well when each row of the ticks is offered nowhere (no table of decisions to take lists it, the API gives it no action) and the bell says why, in the words given (a repository whose
// description does not declare that a merge does not deploy, CASE-21, ADR 0070): nothing is validated, so nothing can start
async function leftAside(page, ticks, reasons) {
  for (const tick of ticks ?? []) {
    let row = null;
    for (let i = 0; i < 24 && !row; i++) {
      row = (await problemRowsOf(page)).find((candidate) => rowMatches(candidate, tick)) ?? null;
      if (!row) await page.waitForTimeout(5000);
    }
    expect(row !== null && row.goesUpTo === 'noAction', `the table knows "${tickText(tick)}" and gives it no action (${row ? `${row.goesUpTo}, ${row.why}` : 'no row'})`);
    const toTake = page.getByRole('table', { name: 'Decisions to take' });
    const offered = await toTake.locator('tbody tr', { hasText: tickText(tick) }).filter({ hasText: row?.application ?? scopeOf(tick) ?? '' }).count().catch(() => 0);
    expect(offered === 0, `no decision to take offers "${tickText(tick)}"`);
  }
  const bell = page.getByRole('button', { name: /Notifications/ });
  await bell.click();
  const told = ((await page.getByRole('region', { name: /Notifications/ }).first().innerText().catch(() => '')) || '').replace(/\s+/g, ' ');
  for (const text of reasons) expect(told.includes(text), `the bell says why: "${text}"`);
  await page.keyboard.press('Escape').catch(() => {});
}

async function tickAndValidate(page, ticks) {
  if (scenario.expect?.leftAside) {
    await leftAside(page, ticks, [].concat(scenario.expect.leftAside));
    return false;
  }
  let selectionOk = true;
  for (const tick of ticks ?? []) {
    const pattern = tickText(tick);
    // the table fills in after the page has loaded
    await page.waitForFunction((text) => document.body.innerText.includes(text), pattern, { timeout: 60000 }).catch(() => {});
    // Only the table of the decisions to take: the decisions taken below it list what earlier runs did
    const toTake = page.getByRole('table', { name: 'Decisions to take' });
    // A row's checkbox is named after its application ("Select <application> <problem>"): the application of the repository's row is read from the API (its work item names the repository), since an image's row may
    // be named after the application that runs the image rather than after the repository, once the code of the repository has been read
    const scoped = scopeOf(tick) ? await checkboxOf(page, tick) : null;
    const rows = scoped ? toTake.locator('tbody tr', { hasText: pattern }).filter({ has: page.getByRole('checkbox', { name: scoped }) }) : toTake.locator('tbody tr', { hasText: pattern });
    const row = rows.first();
    // the text may already be on the screen for another repository: the row of this one is waited for itself
    await row.waitFor({ timeout: 60000 }).catch(() => {});
    const matching = await rows.count();
    expect(matching === 1, `the table lists exactly one problem with "${pattern}"${typeof tick === 'string' ? '' : ` on ${tick.repo}`} (lists ${matching})`);
    // the runner may still be putting its machine back after the previous run: the row is not selectable until it asks for work again
    if (matching === 1) await row.getByRole('checkbox').first().check({ timeout: RUNNER_BACK_MS }); else selectionOk = false;
  }
  // a wrong or partial selection is never validated: it would start a real chain that the scenario cannot judge
  if (!selectionOk) return false;
  // What the control plane answered to the validation, word for word: a refusal says why
  let validation = '';
  page.on('response', async (r) => { if (r.url().includes('/api/v1/plan/validate')) validation = `${r.status()} ${(await r.text().catch(() => '')).slice(0, 3000)}`; });
  await page.getByRole('button', { name: UI.validate }).click();
  const started = page.getByText(UI.started).first();
  // a rehearsal validates many problems at once: its answer takes longer
  await started.waitFor({ timeout: scenario.instances ? 600000 : 150000 }).catch(() => {});
  const answer = (await started.innerText().catch(() => '')) || '(no answer)';
  console.log('answer:', answer);
  // The reasons are in the block that holds the answer
  if (/Nothing was started/.test(answer)) console.log('answered:', validation);
  if (/Nothing was started/.test(answer)) console.log('why:', ((await started.locator('xpath=..').innerText().catch(() => '')) || '').replace(/\s+/g, ' ').slice(0, 600));
  // "refused": the round ends well when the control plane starts nothing and says why on the screen (a repository that is not admitted, CASE-21). The validation answers at once and the lead plans behind it: the refusal
  // comes when the problem is placed, as a decision taken that was put aside, with why, in the decisions taken
  const refused = [].concat(scenario.expect?.refused ?? []);
  if (refused.length > 0) {
    let note = '';
    for (let i = 0; i < 120 && !note; i++) {
      const aside = (await apiList(page, '/api/v1/flow')).filter((problem) => Date.parse(problem.startedAt) >= runStart && problem.operation === 'putAside' && problem.state === 'refused');
      if (aside.length > 0) note = aside.map((problem) => problem.note ?? '').join(' | ');
      else await page.waitForTimeout(5000);
    }
    expect(note.length > 0, 'the validation started nothing: the decision taken is put aside');
    await page.reload();
    // What is checked is what the screen says (the note of the API holds the code, "notAdmitted: ...", and the screen puts it in words); the region fills in after the reload
    let shown = '';
    for (let i = 0; i < 15 && !refused.every((text) => shown.includes(text)); i++) {
      if (i > 0) await page.waitForTimeout(1000);
      shown = ((await page.getByRole('region', { name: 'Decisions taken' }).innerText().catch(() => '')) || '').replace(/\s+/g, ' ');
    }
    for (const text of refused) expect(shown.includes(text), `the screen says why: "${text}"`);
    return false;
  }
  expect(/started|Validated:/.test(answer) && !/Nothing was started/.test(answer), 'the validation started the problem');
  return true;
}

// Follows the missions this validation created until the expected pull requests are in their final state and released, or one ends
// "lastWorld": the world where the chain ends when the application is not deployed by the product (a compose stack is merged, not deployed): Git; the release world by default
// "endsWithoutDone": how many missions may end without being done in this round (a problem that the control plane ends at once, such as a pull request that conflicts with its base)
// "ends": "escalated": the round ends well when its problem is escalated to a person (the agent cannot solve it): nothing goes on, and what it merged is what the round expects (nothing, by default)
// A rehearsal: every problem of this validation goes on until it is closed, escalated, failed or set aside, and no mission is still going; then each instance is judged on its own
const ENDED = new Set(['closed', 'escalated', 'failed', 'setAside']);
async function followRehearsal(page, known) {
  await page.getByRole('link', { name: UI.missions }).click();
  const begin = Date.now();
  let last = '', ours = [], mine = [];
  while ((Date.now() - begin) / 1000 < maxSeconds) {
    mine = (await missionsOf(page)).filter((m) => !known.has(m.id));
    ours = (await apiList(page, '/api/v1/flow')).filter((problem) => Date.parse(problem.startedAt) >= runStart);
    const counts = {};
    for (const problem of ours) counts[problem.state] = (counts[problem.state] ?? 0) + 1;
    const label = `${ours.length} problems: ${Object.entries(counts).map(([state, n]) => `${n} ${state}`).join(', ')}; ${mine.filter((m) => m.state !== 'Ended' && m.state !== 'Accepted').length} missions going`;
    if (label !== last) { console.log(`[${Math.round((Date.now() - begin) / 1000)}s] ${label}`); last = label; }
    if (ours.length >= scenario.tick.length && ours.every((problem) => ENDED.has(problem.state)) && mine.every((m) => m.state === 'Ended' || m.state === 'Accepted')) break;
    await page.waitForTimeout(15000);
  }
  followed = mine;
  expect(ours.length >= scenario.tick.length && ours.every((problem) => ENDED.has(problem.state)), `every problem of the rehearsal came to an end (${last})`);
  for (const problem of ours.filter((p) => !ENDED.has(p.state))) console.log(`  still ${problem.state}: ${problem.repository} ${problem.title}`);
  return ours;
}

// Each instance on its own repositories: how its problems ended, then what it expects on the forge
async function judgeInstances(page, ours) {
  // A problem is an instance's when its title holds one of the texts it ticked; a problem whose title is not the text of its row (an alerts row is "2 alerts" on the screen and "2 dependency alerts" in the flow)
  // is the instance's when it is on its repository and no other instance there claims it by its title
  const onRepository = (problem, instance) => namesRepository(problem.repository ?? '', org, instance.primary);
  const byTitle = (problem, instance) => (instance.scenario.tick ?? []).some((tick) => String(problem.title ?? '').includes(typeof tick === 'string' ? tick : tick.text));
  for (const instance of scenario.instances) {
    let own = ours.filter((problem) => onRepository(problem, instance) && byTitle(problem, instance));
    if (own.length === 0) {
      own = ours.filter((problem) => onRepository(problem, instance) && !scenario.instances.some((other) => other !== instance && onRepository(problem, other) && byTitle(problem, other)));
    }
    const ends = own.map((problem) => problem.state).join(', ') || 'no problem found';
    const wants = instance.scenario.ends === 'escalated' ? ['escalated'] : instance.scenario.ends === 'escalatedOrReleased' ? ['escalated', 'closed'] : ['closed'];
    expect(own.length > 0 && own.every((problem) => wants.includes(problem.state)), `${instance.name}: its problems are ${wants.join(' or ')} (${ends})`);
    plantedNumbers = (instance.scenario.plants ?? []).filter((plant) => !plant.merge).map((plant) => plantedLines.find((line) => line.repo === plant.repo && line.title === plant.title)?.number);
    for (const pr of instance.scenario.expect?.pullRequests ?? []) {
      const state = prState(pr);
      expect(state === pr.state, `${instance.name}: ${pr.repo} ${pr.title ?? pr.branch} is ${pr.state} (is ${state})`);
    }
    for (const file of instance.scenario.expect?.files ?? []) checkFile(file);
    for (const branch of instance.scenario.expect?.branches ?? []) checkBranch(branch);
    for (const repo of instance.scenario.expect?.greenPipelines ?? []) checkGreenPipelines(repo);
    for (const want of instance.scenario.expect?.deployment ?? []) checkDeployment(want, `${instance.name}: `);
    // What the missions of its own problems said along the way
    if ((instance.scenario.expect?.progress ?? []).length > 0) {
      const ids = new Set(own.map((problem) => problem.problemId));
      const lines = [];
      for (const mission of followed.filter((m) => ids.has(m.problemId))) lines.push(...((await apiList(page, `/api/v1/missions/${mission.id}`)).progress ?? []));
      for (const text of instance.scenario.expect.progress) expect(lines.some((line) => line.includes(text)), `${instance.name}: the missions said "${text}"`);
    }
  }
}

async function followMissions(page, known, round = scenario) {
  await page.getByRole('link', { name: UI.missions }).click();
  const begin = Date.now();
  const escalates = round.ends === 'escalated';
  // "ends": "escalatedOrReleased": the controller judges, and either answer is right (a problem that asks for a file that the frame forbids, CASE-16e): the round ends well when the problem is escalated or released
  const mayEscalate = round.ends === 'escalatedOrReleased';
  const wanted = round.expect?.pullRequests ?? [];
  const mayEnd = round.endsWithoutDone ?? 0;
  const lastWorld = round.lastWorld ?? 'Release';
  const reached = () => wanted.every((w) => prState(w) === w.state);
  let last = '', outcome = 'timeout', mine = [], notes = [], paused = false, moved = false;
  while ((Date.now() - begin) / 1000 < maxSeconds) {
    mine = (await missionsOf(page)).filter((m) => !known.has(m.id));
    const labels = mine.map((m) => `${m.world} ${m.state}${m.end ? ` (${m.end})` : ''}`).join(' | ');
    if (labels !== last) { console.log(`[${Math.round((Date.now() - begin) / 1000)}s] ${labels}`); last = labels; }
    // "midway": the base moves while the problem is in flight, as when someone else merges (CASE-16g): the open pull request that the scenario names is merged, as an administrator, once a mission of the world is in the state
    if (round.midway && !moved && mine.some((m) => m.world === round.midway.world && m.state === round.midway.state)) {
      moved = true;
      execFileSync('gh', ['pr', 'merge', round.midway.branch, '-R', `${org}/${round.midway.repo}`, '--squash', '--admin'], { stdio: ['ignore', 'pipe', 'pipe'] });
      console.log(`[${Math.round((Date.now() - begin) / 1000)}s] the base moved: ${round.midway.repo} ${round.midway.branch} merged while the problem is in flight`);
    }
    if (escalates) {
      const ours = (await apiList(page, '/api/v1/flow')).filter((problem) => Date.parse(problem.startedAt) >= runStart);
      if (ours.length > 0 && ours.every((problem) => problem.state === 'escalated') && mine.every((m) => m.state === 'Ended' || m.state === 'Accepted')) { outcome = 'escalated'; notes = ours.map((problem) => String(problem.note ?? '')); break; }
      if (ours.some((problem) => problem.state === 'closed')) { outcome = 'closed although it should escalate'; break; }
      await page.waitForTimeout(5000);
      continue;
    }
    // "review": the merge pauses for the review; the bell says it; then the review is given and the work must go on by itself
    if (round.review && !paused) {
      const waitingForReview = (await apiList(page, '/api/v1/flow')).some((problem) => Date.parse(problem.startedAt) >= runStart && problem.operation === 'waitingReview');
      if (waitingForReview) {
        paused = true;
        const status = await apiList(page, '/api/v1/system/status');
        expect((status.reviewsWaiting ?? []).some((review) => namesRepository(review.repository, org, round.review.repo)), 'the bell tells the maintainer that a pull request waits for the review');
        console.log(`[${Math.round((Date.now() - begin) / 1000)}s] the merge waits for the review: it is given now`);
        reviewGiven();
      }
    }
    // A mission that a review paused ends as stopped: it is not a mission that ended badly
    if (mayEscalate) {
      const ours = (await apiList(page, '/api/v1/flow')).filter((problem) => Date.parse(problem.startedAt) >= runStart);
      if (ours.length > 0 && ours.every((problem) => problem.state === 'escalated') && mine.every((m) => m.state === 'Ended' || m.state === 'Accepted')) { outcome = 'escalated'; break; }
    }
    if (!mayEscalate && mine.filter((m) => m.state === 'Ended' && m.end !== 'Done' && !(round.review && m.end === 'Stopped')).length > mayEnd) { outcome = 'ended badly'; break; }
    // done when what the round expects is on the forge and no mission is still going: each is ended or accepted (a problem that waits in line has no mission yet, but what it merges is expected)
    const finished = mine.every((m) => m.state === 'Ended' || m.state === 'Accepted');
    if (mine.some((m) => m.world === lastWorld && m.state === 'Accepted') && reached() && finished) { outcome = 'released'; break; }
    await page.waitForTimeout(5000);
  }
  followed = mine;
  if (escalates) {
    expect(outcome === 'escalated', `the problem was escalated to a person, nothing going on (${outcome}; last: ${last || 'nothing'})`);
    // "note": what the maintainer is told with the problem (the reason, and what was tried, CASE-14)
    for (const text of round.expect?.note ?? []) expect(notes.some((note) => note.includes(text)), `the note of the problem says "${text}" (${notes.join(' | ').slice(0, 300) || 'no note'})`);
    return;
  }
  if (mayEscalate) {
    expect(outcome === 'escalated' || outcome === 'released', `the problem was escalated to a person or released (${outcome}; last: ${last || 'nothing'})`);
    return;
  }
  if (round.review) expect(paused, 'the merge paused for the review, holding nothing');
  expect(outcome === 'released', `the chain went from staging to the ${lastWorld.toLowerCase()} (${outcome}; last: ${last || 'nothing'})`);
  if (outcome !== 'released') for (const m of mine) console.log(`${m.world} ${m.state}: end=${m.end ?? ''} ${m.endReason ?? ''}`);
}

(async () => {
  let browser;
  let bot;
  try {
    // 1 and 2. the sandbox goes back to its seed, and the faults of the scenario are planted
    let planted = [];
    if (setup) {
      if (scenario.findings) fs.writeFileSync(findingsFile, JSON.stringify(Object.fromEntries(Object.entries(scenario.findings).map(([repo, list]) => [`${org}/${repo}`, list]))));
      console.log(sandbox('reset', ...repos));
      const output = sandbox('plant', scenarioPath);
      console.log(output);
      planted = [...output.matchAll(/planted #(\d+)/g)].map((m) => Number(m[1]));
      plantedNumbers = planted;
      plantedLines = [...output.matchAll(/^(\S+): planted #(\d+) \((.*)\)$/gm)].map((m) => ({ repo: m[1], number: Number(m[2]), title: m[3] }));
    }
    else if (scenario.findings) fs.writeFileSync(findingsFile, JSON.stringify(Object.fromEntries(Object.entries(scenario.findings).map(([repo, list]) => [`${org}/${repo}`, list]))));
    if (setup) for (const deployment of deploymentsOf()) if (deployment.before) console.log(onMachine(deployment.before));
    // A fleet that is a file is observed when the file was written: a problem that a previous run closed (a repository with no pipeline, CASE-17) comes back only if the file is newer than its end, as a real fleet is read again
    if (scenario.observeAgain && process.env.LAB_FLEET_FILE) { const now = new Date(); fs.utimesSync(process.env.LAB_FLEET_FILE, now, now); }

    browser = await chromium.launch({ headless: true });
    const page = await (await browser.newContext({ viewport: { width: 1700, height: 1000 } })).newPage();
    const problems = [];
    page.on('pageerror', (e) => problems.push('pageerror: ' + e.message));
    page.on('console', (m) => { if (m.type() === 'error' && !m.text().startsWith('Failed to load resource')) problems.push('console: ' + m.text().slice(0, 160)); });
    page.on('response', (r) => { if (r.status() >= 400 && r.url().includes('/api/') && !(r.status() === 401 && r.url().includes('/auth/'))) problems.push(`${r.status()} ${r.url()}`); });

    await signIn(page);
    // The history of earlier runs stays in the system: what counts is what appears after this validation
    const known = new Set((await missionsOf(page)).map((m) => m.id));

    // 3. the planted problems are shown, ticked and validated
    if (planted.length > 0) {
      const shown = await waitForPlantedRows(page, planted);
      expect(shown, `the table shows the planted pull requests (${planted.map((n) => '#' + n).join(', ')})`);
    } else {
      // Nothing planted on the forge (a problem that has no pull request): the table is read afresh once, so that it shows the current state
      await Promise.all([page.waitForResponse((r) => r.url().includes('/api/v1/problems') && r.url().includes('refresh=true'), { timeout: 60000 }), page.getByRole('button', { name: UI.refresh }).click()]);
      await page.reload();
    }
    // "bot": the lab's dependency bot runs while the missions go on, every so many seconds, and answers the control plane's requests to rebase as Dependabot does (ADR 0055)
    if (scenario.bot) bot = spawn(path.join(__dirname, '..', 'demo-bot.sh'), [scenarioPath, String(scenario.bot)], { stdio: ['ignore', 'ignore', 'inherit'], detached: true });
    // The bot never outlives the run: an interrupted run (Ctrl-C, a kill) stops it too
    if (bot) for (const signal of ['SIGINT', 'SIGTERM', 'exit']) process.once(signal, () => { try { process.kill(-bot.pid, 'SIGTERM'); } catch { /* already gone */ } if (signal !== 'exit') process.exit(130); });
    if (scenario.review) requireReview(scenario.review.repo);
    if (await tickAndValidate(page, scenario.tick)) {
      // 4. the missions go on, and the final state is read from the forge, not from the interface
      if (scenario.instances) await judgeInstances(page, await followRehearsal(page, known));
      else await followMissions(page, known);
    }
    // A second round: a bot makes again the pull requests that conflicted with the base, and the maintainer ticks them again
    if (scenario.then) {
      for (const want of scenario.expect?.pullRequests ?? []) {
        const state = prState(want);
        expect(state === want.state, `after the first round: ${want.repo} ${want.title ?? want.branch} is ${want.state} (is ${state})`);
      }
      console.log(sandbox('rebase', scenarioPath));
      const knownNow = new Set((await missionsOf(page)).map((m) => m.id));
      await page.getByRole('link', { name: 'Decisions' }).click().catch(() => {});
      expect(await waitForFreshHeads(page), 'the table shows the commits that the bot made');
      if (await tickAndValidate(page, scenario.then.tick)) await followMissions(page, knownNow, scenario.then);
    }
    for (const want of scenario.instances ? [] : (scenario.then ?? scenario).expect?.pullRequests ?? []) {
      const state = prState(want);
      expect(state === want.state, `${want.repo} ${want.title ?? want.branch} is ${want.state} (is ${state})`);
    }
    for (const want of scenario.expect?.files ?? []) checkFile(want);
    for (const want of scenario.expect?.branches ?? []) checkBranch(want);
    for (const repo of scenario.expect?.greenPipelines ?? []) checkGreenPipelines(repo);
    // What the missions of this run said along the way (the lead's marks, the controller's decisions), as the Missions screen shows it
    if ((scenario.expect?.progress ?? []).length > 0) {
      const lines = [];
      for (const mission of followed) lines.push(...((await apiList(page, `/api/v1/missions/${mission.id}`)).progress ?? []));
      for (const text of scenario.expect.progress) expect(lines.some((line) => line.includes(text)), `the missions said "${text}"`);
    }
    // What an agent found beside its task, as the bell tells it (ADR 0079): the bell holds the findings of the last day
    if ((scenario.expect?.bell ?? []).length > 0) {
      await page.reload();
      await page.getByRole('button', { name: /Notifications/ }).click();
      const told = ((await page.getByRole('region', { name: /Notifications/ }).first().innerText().catch(() => '')) || '').replace(/\s+/g, ' ');
      for (const text of scenario.expect.bell) expect(told.includes(text), `the bell says "${text}"`);
      await page.keyboard.press('Escape').catch(() => {});
    }
    // What the dossiers of this run's missions carry (their claim and open points): the cause of a failure, not only the fact that there was one (CASE-20b)
    if ((scenario.expect?.dossier ?? []).length > 0) {
      const texts = [];
      for (const mission of followed) texts.push(JSON.stringify((await apiList(page, `/api/v1/missions/${mission.id}`)).dossier ?? {}));
      for (const text of scenario.expect.dossier) expect(texts.some((dossier) => dossier.includes(text)), `a dossier says "${text}"`);
    }
    for (const want of scenario.expect?.deployment ?? []) checkDeployment(want, '');
    expect(problems.length === 0, problems.length ? 'page errors: ' + problems.join(' | ') : 'no page error, no failing API call');
  } catch (error) {
    expect(false, `the run failed: ${String(error.message).split('\n')[0]}`);
  } finally {
    if (bot) try { process.kill(-bot.pid, 'SIGTERM'); } catch { /* already gone */ }
    reviewGiven();
    if (browser) await browser.close().catch(() => {});
    // the advisories go away with the scenario
    if (scenario.findings && !keep) fs.writeFileSync(findingsFile, '{}');
    // 5. the sandbox goes back to its seed, whatever happened
    if (setup && !keep) {
      try { console.log(sandbox('reset', ...repos)); } catch (error) { expect(false, `the final reset failed: ${String(error.message).split('\n')[0]}`); }
    }
    if (setup && !keep) for (const deployment of deploymentsOf()) if (deployment.after) { try { onMachine(deployment.after); } catch (error) { expect(false, `the deployment cleanup failed: ${String(error.stderr ?? error.message).split('\n')[0]}`); } }
    if (rehearsalFile) fs.rmSync(scenarioPath, { force: true });
  }
  console.log(failures.length ? `\n${scenario.case}: NOT ticked (${failures.length} failure(s))` : `\n${scenario.case}: ticked`);
  process.exit(failures.length ? 1 : 0);
})().catch((e) => { console.error('failed:', String(e.message).split('\n')[0]); process.exit(1); });
