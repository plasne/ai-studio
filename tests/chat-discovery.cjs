const assert = require('node:assert/strict');
const { execFileSync } = require('node:child_process');
const { mkdtemp, readFile, writeFile } = require('node:fs/promises');
const { tmpdir } = require('node:os');
const { join } = require('node:path');
const { chromium } = require('playwright');

const origin = process.env.STUDIO_ORIGIN || 'http://127.0.0.1:44347';

async function api(path, body, token, status = 200) {
  const response = await fetch(origin + '/api' + path, {
    method: body ? 'POST' : 'GET',
    headers: { ...(body && { 'Content-Type': 'application/json' }), ...(token && { Authorization: 'Bearer ' + token }) },
    body: body && JSON.stringify(body),
  });
  assert.equal(response.status, status, path);
  return response.json();
}

function deferred() {
  let resolve;
  const promise = new Promise(done => { resolve = done; });
  return { promise, resolve };
}

function position(timeline) {
  const top = timeline.getBoundingClientRect().top;
  const post = [...timeline.querySelectorAll('[data-post-id]')].find(row => row.getBoundingClientRect().bottom > top);
  return post && { id: post.dataset.postId, offset: post.getBoundingClientRect().top - top };
}

async function verifyPosition(timeline, expected) {
  const actual = await timeline.evaluate((element, id) => {
    const anchor = element.querySelector('[data-post-id="' + id + '"]');
    return anchor?.getBoundingClientRect().top - element.getBoundingClientRect().top;
  }, expected.id);
  assert.ok(Math.abs(actual - expected.offset) <= 1, JSON.stringify({ actual, expected }));
}

async function verify() {
  for (const file of ['index.html', 'app.js', 'styles.css', 'chat-drafts.js']) {
    const response = await fetch(origin + '/' + file);
    assert.equal(response.status, 200);
    assert.ok((await response.text()) === await readFile(join(__dirname, '..', 'public', file), 'utf8'),
      file + ' must match the checkout');
  }
  const { id: company } = await api('/companies', { name: 'Discovery verification' });
  const repo = await mkdtemp(join(tmpdir(), 'discovery-fixture-'));
  await writeFile(join(repo, 'README.md'), '# Discovery fixture\n');
  const git = (...args) => execFileSync('git', ['-C', repo, ...args], { stdio: 'ignore' });
  git('init', '-q');
  git('add', 'README.md');
  git('-c', 'user.name=Discovery Fixture', '-c', 'user.email=discovery@example.invalid',
    '-c', 'commit.gpgsign=false', 'commit', '-qm', 'Seed fixture');
  await api('/companies/' + company + '/context-repository', { path: repo });
  const chats = '/chats/' + company;
  const jo = await api(chats + '/people', { name: 'Jo Rivera' });
  const alex = await api(chats + '/people', { name: 'Alex Chen' });
  const outsider = await api(chats + '/people', { name: 'Outside Reader' });
  const { id: editor } = await api('/companies/' + company + '/agents', { name: 'Editor', teamIds: [], roleIds: [] });
  const { id: alpha } = await api(chats, { title: 'Launch brief', people: [jo.person.id], agents: [editor] });
  const { id: beta } = await api(chats, { title: 'Launch brief', people: [alex.person.id] });
  const { id: empty } = await api(chats, { title: 'Legacy empty thread', people: [jo.person.id] });
  for (let i = 0; i < 95; i++) await api(chats + '/' + alpha, { body: 'Planning item ' + i });
  await api(chats + '/' + beta, { body: 'Distinct preview Beta' });
  const operator = await api(chats);
  assert.deepEqual(operator.threads.find(thread => thread.id === alpha).participants, ['Editor', 'Jo Rivera']);
  assert.deepEqual((await api(chats, undefined, jo.token)).threads.map(thread => thread.id), [alpha, empty]);
  assert.equal((await api(chats, undefined, outsider.token)).threads.length, 0);
  await api(chats + '/' + beta, undefined, jo.token, 404);
  console.log('PASS authorized member summaries, latest activity order, account isolation and member-only detail');

  const browser = await chromium.launch({ executablePath: process.env.STUDIO_CHROMIUM });
  try {
    const page = await browser.newPage({ viewport: { width: 1280, height: 900 } });
    const jsErrors = [];
    page.on('pageerror', error => jsErrors.push(error.message));
    await page.addInitScript(id => localStorage.setItem('ai-studio-company', id), company);
    const listPath = '/api' + chats;
    const first = deferred();
    const release = deferred();
    let failList = true;
    await page.route('**' + listPath, async route => {
      first.resolve();
      await release.promise;
      if (failList) await route.fulfill({ status: 503, json: { error: 'Fixture list outage' } });
      else await route.continue();
    });
    await page.goto(origin + '/#inbox', { waitUntil: 'domcontentloaded' });
    await first.promise;
    await page.getByRole('heading', { name: 'Loading chats…' }).waitFor();
    release.resolve();
    await page.getByRole('heading', { name: 'Couldn’t load chats' }).waitFor();
    failList = false;
    await page.getByRole('button', { name: 'Retry', exact: true }).press('Enter');

    const search = page.getByRole('searchbox', { name: 'Search chats' });
    const row = id => page.locator('.chat-list-item[data-value="' + id + '"]');
    const heading = page.getByRole('heading', { name: 'Launch brief', exact: true });
    const timeline = page.getByRole('region', { name: 'Chat messages' });
    const draft = page.getByRole('textbox', { name: 'Message', exact: true });
    const isFocused = locator => locator.evaluate(element => element === document.activeElement);
    const select = async (id, method = 'click') => {
      if (method === 'click') await row(id).click();
      else await row(id).press(method);
      await page.locator('.chat-timeline[data-thread="' + id + '"]').waitFor();
    };
    await row(alpha).waitFor();
    assert.equal(await page.locator('.chat-list-item').first().getAttribute('data-value'), beta);
    for (const [query, ids] of [['laUncH', [beta, alpha]], ['EDITOR', [alpha]], ['jo RIV', [alpha, empty]], ['preview BETA', [beta]]]) {
      await search.fill(query);
      assert.deepEqual(await page.locator('.chat-list-item').evaluateAll(rows => rows.map(item => item.dataset.value)), ids);
      assert.ok(await isFocused(search));
    }
    await search.fill('missing');
    await page.getByRole('heading', { name: 'No results' }).waitFor();
    await page.getByRole('button', { name: 'New chat' }).waitFor();
    await page.getByRole('button', { name: 'Clear search' }).press('Space');
    assert.ok(await isFocused(search));
    assert.equal(await search.inputValue(), '');
    assert.ok(await row(alpha).getByText('Editor · Jo Rivera').isVisible());
    assert.ok(await row(alpha).locator('time[title][datetime]').isVisible());

    // Allow a slower detail response to return after selection has changed.
    const oldStarted = deferred();
    const oldResponse = deferred();
    await page.route('**' + listPath + '/' + alpha, async route => {
      const response = await route.fetch();
      oldStarted.resolve();
      await oldResponse.promise;
      await route.fulfill({ response });
    }, { times: 1 });
    await row(alpha).press('Enter');
    await oldStarted.promise;
    await select(beta);
    assert.ok(await isFocused(heading));
    const completed = page.waitForResponse(response => response.url() === origin + listPath + '/' + alpha);
    oldResponse.resolve();
    await completed;
    await page.getByText('Distinct preview Beta', { exact: true }).last().waitFor();
    assert.equal(await timeline.getAttribute('data-thread'), beta);
    assert.equal(await row(beta).getAttribute('aria-current'), 'true');
    failList = true;
    await page.getByRole('heading', { name: 'Couldn’t refresh chats' }).waitFor();
    assert.ok(await page.getByText(/Last updated/).isVisible());
    assert.ok(await timeline.getByText('Distinct preview Beta').isVisible());
    failList = false;
    await page.getByRole('button', { name: 'Retry', exact: true }).click();
    await page.getByRole('heading', { name: 'Couldn’t refresh chats' }).waitFor({ state: 'hidden' });
    await select(empty);
    await timeline.getByText('No messages yet').waitFor();
    console.log('PASS list loading, initial error, retry, stale rows, duplicate-title selection, search/clear, keyboard and empty transcript');

    await select(alpha);
    assert.equal(await timeline.locator('[data-post-id]').count(), 40);
    await timeline.evaluate(node => { node.scrollTop = 0; });
    const anchor = await timeline.evaluate(position);
    const earlier = page.getByRole('button', { name: 'Earlier messages', exact: true });
    await earlier.press('Enter');
    await timeline.getByText('Planning item 15', { exact: true }).waitFor({ state: 'attached' });
    await verifyPosition(timeline, anchor);
    const nextAnchor = await timeline.evaluate(position);
    await earlier.evaluate(button => button.click());
    await timeline.getByText('Planning item 0', { exact: true }).waitFor({ state: 'attached' });
    await verifyPosition(timeline, nextAnchor);
    await timeline.evaluate(node => { node.scrollTop = 172; });
    const saved = await timeline.evaluate(position);
    await draft.fill('Private unsent discovery note');
    assert.ok(await row(alpha).getByText('Draft', { exact: true }).isVisible());
    await search.fill('private unsent');
    await page.getByRole('heading', { name: 'No results' }).waitFor();
    await search.fill('');
    await select(beta);
    assert.equal(await draft.inputValue(), '');
    await select(alpha);
    await page.waitForFunction(id => document.querySelector('[data-post-id="' + id + '"]'), saved.id);
    await verifyPosition(timeline, saved);
    assert.equal(await draft.inputValue(), 'Private unsent discovery note');
    await page.reload();
    await select(alpha);
    await page.waitForFunction(id => document.querySelector('[data-post-id="' + id + '"]'), saved.id);
    await verifyPosition(timeline, saved);
    await api(chats + '/' + alpha, { body: 'New post below reader' }, jo.token);
    await page.locator('.chat-history-notice').getByText('1 new post', { exact: true }).waitFor();
    await verifyPosition(timeline, saved);
    await page.getByRole('button', { name: 'Jump to latest' }).press('Enter');
    assert.ok(await isFocused(timeline));
    assert.ok(await timeline.evaluate(node => node.scrollHeight - node.clientHeight - node.scrollTop <= 1));
    console.log('PASS two 40-post pages with fixed anchor, draft privacy, anchored switch/reload, unread count and Jump to latest');

    const seedPosition = (id) => page.evaluate(({ company, alpha, id }) => {
      localStorage.setItem('ai-studio-chat-drafts:' + company + ':operator:' + alpha + ':position',
        JSON.stringify({ postId: id, offset: -5 }));
    }, { company, alpha, id });
    await select(beta);
    await seedPosition('00000000-0000-4000-8000-000000000001');
    await select(alpha);
    await page.locator('.chat-history-notice').getByText('Saved position unavailable.').waitFor();
    assert.ok(await timeline.evaluate(node => node.scrollHeight - node.clientHeight - node.scrollTop <= 1));
    await select(beta);
    await seedPosition(saved.id);
    const pageArrived = deferred();
    const releasePage = deferred();
    await page.route('**' + listPath + '/' + alpha + '?before=*', async route => {
      const response = await route.fetch();
      pageArrived.resolve();
      await releasePage.promise;
      await route.fulfill({ response });
    }, { times: 1 });
    await select(alpha);
    await pageArrived.promise;
    await page.locator('.chat-history-notice').getByText('Restoring saved position…').waitFor();
    const earlierResponse = page.waitForResponse(response => response.url().includes('/' + alpha + '?before='));
    await page.getByRole('button', { name: 'Jump to latest' }).click();
    releasePage.resolve();
    await earlierResponse;
    assert.equal(await timeline.locator('[data-post-id]').count(), 40);
    assert.ok(await timeline.evaluate(node => node.scrollHeight - node.clientHeight - node.scrollTop <= 1));
    console.log('PASS unavailable saved post falls back to latest; Jump cancels a pending restoration');

    await page.setViewportSize({ width: 390, height: 844 });
    const back = page.getByRole('button', { name: '‹ Chats' });
    await back.press('Enter');
    await search.fill('jo');
    await select(alpha, 'Space');
    assert.ok(await isFocused(heading));
    await back.press('Enter');
    assert.equal(await search.inputValue(), 'jo');
    assert.ok(await isFocused(row(alpha)));
    await page.setViewportSize({ width: 320, height: 760 });
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
    const guest = await browser.newPage({ viewport: { width: 390, height: 844 } });
    await guest.addInitScript(token => sessionStorage.setItem('ai-studio-chat-token', token), outsider.token);
    await guest.goto(origin + '/#chat');
    await guest.getByRole('heading', { name: 'No chats yet' }).waitFor();
    await guest.getByRole('button', { name: 'New chat', exact: true }).press('Enter');
    await guest.getByRole('heading', { name: 'New chat', exact: true }).waitFor();
    assert.deepEqual(jsErrors, []);
    console.log('PASS 390px keyboard Back restores search and originating row, 320px reflow, empty guest New chat and no page errors');

    if (process.env.STUDIO_CHECK_HIDE === '1') {
      await page.setViewportSize({ width: 1280, height: 900 });
      const last = (await api(chats + '/' + alpha)).posts.at(-1).id;
      assert.equal((await api(chats + '/' + alpha + '/hide', { lastSeen: last })).visible, false);
      await row(alpha).waitFor({ state: 'hidden' });
      assert.ok(await row(empty).isVisible());
      await search.fill('Editor');
      await page.getByRole('heading', { name: 'No results' }).waitFor();
      assert.ok((await api(chats, undefined, jo.token)).threads.some(thread => thread.id === alpha));
      assert.equal((await api(chats + '/' + alpha, undefined, jo.token)).posts.at(-1).id, last);
      await api(chats + '/' + alpha, { body: 'Restored by another participant' }, jo.token);
      await row(alpha).waitFor();
      assert.equal(await row(alpha).getByText('Draft', { exact: true }).isVisible(), false);
      await select(alpha);
      assert.ok(await timeline.getByText('Restored by another participant', { exact: true }).isVisible());
      console.log('PASS #22 server visibility drives search for the acting account, preserves the other account and restores the same ID');
    }
  } finally {
    await browser.close();
  }
}

verify().catch(error => { console.error(error); process.exitCode = 1; });
