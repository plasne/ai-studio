const assert = require('node:assert/strict');
const { randomUUID } = require('node:crypto');
const { mkdtemp, writeFile } = require('node:fs/promises');
const { execFileSync } = require('node:child_process');
const { tmpdir } = require('node:os');
const { join } = require('node:path');
const { chromium } = require('playwright');

const origin = process.env.STUDIO_ORIGIN || 'http://127.0.0.1:4317';
const deny = { status: 400, json: { error: 'Test rejection' } };
async function call(route, body, token = process.env.STUDIO_ADMIN_TOKEN, status = 200) {
  const response = await fetch(origin + '/api' + route, {
    method: body ? 'POST' : 'GET',
    headers: { ...(body ? { 'Content-Type': 'application/json' } : {}), ...(token ? { Authorization: 'Bearer ' + token } : {}) },
    body: body ? JSON.stringify(body) : undefined,
  });
  const result = await response.json();
  assert.equal(response.status, status, route + ': ' + JSON.stringify(result));
  return result;
}

async function waitValue(input, expected) {
  await input.page().waitForFunction(({ id, value }) => document.getElementById(id)?.value === value,
    { id: await input.getAttribute('id'), value: expected });
}

function deferred() {
  let resolve;
  const promise = new Promise(done => { resolve = done; });
  return { promise, resolve };
}

async function main() {
  const { id: company } = await call('/companies', { name: 'Draft verification' });
  const repo = await mkdtemp(join(tmpdir(), 'studio-chat-drafts-company-'));
  await writeFile(join(repo, 'README.md'), '# Draft verification fixture\n');
  const git = (...args) => execFileSync('git', ['-C', repo, ...args], { stdio: 'ignore' });
  git('init', '-q');
  git('add', 'README.md');
  git('-c', 'user.name=Draft Fixture', '-c', 'user.email=drafts@example.invalid', '-c', 'commit.gpgsign=false', 'commit', '-qm', 'Seed fixture');
  await call('/companies/' + company + '/context-repository', { path: repo });
  const chats = '/chats/' + company;
  const guest = await call(chats + '/people', { name: 'Draft Guest' });
  const outsider = await call(chats + '/people', { name: 'Outsider' });
  const { id: agent } = await call('/companies/' + company + '/agents', { name: 'Editor', teamIds: [], roleIds: [] });
  const runner = await call('/companies/' + company + '/runners', { name: 'Draft runner' });
  await call('/relay/heartbeat', { profiles: [{ id: 'demo', harness: 'demo', account: 'Demo' }], repositories: [] }, runner.token);
  await call('/companies/' + company + '/agents/' + agent + '/conversation', { runnerId: runner.id, profileId: 'demo' });
  const { id: a } = await call(chats, { title: 'Draft Alpha', people: [guest.person.id], agents: [agent] });
  const { id: b } = await call(chats, { title: 'Draft Beta', people: [guest.person.id] });
  const alphaPath = chats + '/' + a;
  const betaPath = chats + '/' + b;
  const textCount = async (route, body) => (await call(route)).posts.filter(post => post.body === body).length;
  const body = { operationId: randomUUID(), body: 'Concurrent receipt' };
  const receipts = await Promise.all([call(betaPath, body), call(betaPath, body)]);
  assert.equal(receipts[0].id, receipts[1].id);
  assert.equal(await textCount(betaPath, body.body), 1);
  assert.equal((await call(betaPath + '?operationId=' + body.operationId)).postId, receipts[0].id);
  assert.equal((await call(betaPath + '?operationId=' + body.operationId, undefined, guest.token)).postId, null);
  await call(betaPath + '?operationId=' + body.operationId, undefined, outsider.token, 404);
  await call(alphaPath, body, undefined, 409);
  await call(betaPath, { ...body, body: 'Changed payload' }, undefined, 409);
  for (let index = 0; index < 47; index++) await call(betaPath, { body: 'History item ' + index });
  console.log('PASS receipt lookup, actor and destination isolation, changed-payload rejection and concurrent replay');

  const browser = await chromium.launch({ executablePath: process.env.STUDIO_CHROMIUM });
  try {
    const page = await browser.newPage({ viewport: { width: 1280, height: 900 } });
    const errors = [];
    page.on('pageerror', error => errors.push(error.message));
    await page.addInitScript(({ company, operatorToken }) => {
      localStorage.setItem('ai-studio-company', company);
      if (operatorToken) sessionStorage.setItem('ai-studio-token', operatorToken);
    }, { company, operatorToken: process.env.STUDIO_ADMIN_TOKEN });
    await page.goto(origin + '/#inbox');
    const field = page.getByRole('textbox', { name: 'Message', exact: true });
    const row = name => page.getByRole('button', { name: new RegExp('Draft ' + name) });
    const timeline = page.getByRole('region', { name: 'Chat messages' });
    const open = async name => {
      if (!(await row(name).isVisible())) {
        const back = page.getByRole('button', { name: '‹ Chats' });
        if (await back.isVisible()) await back.click();
      }
      await row(name).click();
      await page.getByRole('heading', { name: 'Draft ' + name }).waitFor();
      await field.waitFor();
    };
    await open('Alpha');
    await field.fill('Alpha survives');
    await page.getByRole('checkbox', { name: 'Editor' }).check();
    await row('Alpha').getByText('Draft', { exact: true }).waitFor();
    if (process.env.STUDIO_CHECK_FIRST_DRAFT) {
      const newChat = page.getByRole('button', { name: /^\+?\s*New chat$/i });
      const firstForm = page.locator('#chat-first-message');
      const firstBody = firstForm.getByRole('textbox', { name: 'Message', exact: true });
      await newChat.click();
      assert.equal(await firstBody.inputValue(), '');
      await firstForm.getByRole('checkbox', { name: 'Draft Guest · Person' }).check();
      const firstText = '\nFirst message stays separate.\n  Keep this indentation.  ';
      await firstBody.fill(firstText);
      await firstForm.getByRole('button', { name: 'Back', exact: true }).click();
      await open('Alpha');
      await waitValue(field, 'Alpha survives');
      await newChat.click();
      await firstForm.getByRole('textbox', { name: 'Chat name (optional)' }).fill('Second local draft');
      await firstBody.fill('Second unsent body');
      await firstForm.getByRole('button', { name: 'Back', exact: true }).click();
      await page.evaluate(company => {
        const prefix = 'ai-studio-chat-first:' + company + ':operator:';
        const valid = Object.keys(localStorage).filter(key => key.startsWith(prefix));
        if (valid.length !== 2) throw new Error('Expected two stored first-message drafts');
        const first = localStorage.getItem(valid[0]);
        localStorage.removeItem(valid[0]);
        const invalidJson = crypto.randomUUID();
        localStorage.setItem(prefix + invalidJson, '{');
        const invalidShape = crypto.randomUUID();
        localStorage.setItem(prefix + invalidShape, JSON.stringify({ id: invalidShape, people: 12 }));
        localStorage.setItem(valid[0], first);
      }, company);
      await page.reload();
      await page.getByRole('button', { name: /Resume draft.*Draft Guest/ }).click();
      assert.equal(await firstBody.inputValue(), firstText);
      await firstForm.getByRole('button', { name: 'Discard draft' }).click();
      await page.getByRole('button', { name: /Resume draft.*Second local draft/ }).click();
      assert.equal(await firstBody.inputValue(), 'Second unsent body');
      await firstForm.getByRole('button', { name: 'Discard draft' }).click();
      await open('Alpha');
      await waitValue(field, 'Alpha survives');
      console.log('PASS #21 new-chat draft survives malformed records, navigation, reload and discard');
    }
    await open('Beta');
    assert.equal(await field.inputValue(), '');
    await field.fill('Beta survives');
    await page.getByRole('button', { name: 'Earlier messages' }).click();
    const historyPost = timeline.getByText('History item 2', { exact: true });
    await historyPost.scrollIntoViewIfNeeded();
    await page.waitForFunction(() => Object.keys(localStorage).some(key => key.endsWith(':position')));
    const offset = await historyPost.evaluate(post => post.getBoundingClientRect().top - post.closest('.chat-timeline').getBoundingClientRect().top);
    await open('Alpha');
    assert.equal(await field.inputValue(), 'Alpha survives');
    assert.equal(await page.getByRole('checkbox', { name: 'Editor' }).isChecked(), true);
    await page.reload();
    await open('Beta');
    await waitValue(field, 'Beta survives');
    await historyPost.waitFor();
    const restored = await historyPost.evaluate(post => post.getBoundingClientRect().top - post.closest('.chat-timeline').getBoundingClientRect().top);
    assert.ok(Math.abs(restored - offset) <= 2, `History offset changed from ${offset} to ${restored}`);
    await page.getByRole('button', { name: 'Discard draft', exact: true }).click();
    await waitValue(field, '');
    await page.reload();
    await open('Beta');
    await waitValue(field, '');
    await page.setViewportSize({ width: 390, height: 844 });
    await open('Alpha');
    await waitValue(field, 'Alpha survives');
    console.log('PASS desktop and narrow navigation, saved body and asks, reload, paged reading position and discard');

    const postAlpha = '**/api' + alphaPath + '*';
    let posts = 0;
    let mode = 'deny';
    let held = deferred();
    let release = deferred();
    const operations = [];
    await page.route(postAlpha, async route => {
      if (route.request().method() === 'GET') {
        if (mode === 'drop' && route.request().url().includes('operationId=')) return route.abort();
        return route.continue();
      }
      posts++;
      operations.push(route.request().postDataJSON().operationId);
      if (mode === 'deny') return route.fulfill(deny);
      if (mode === 'hold' || mode === 'hold-deny') {
        held.resolve();
        await release.promise;
        if (mode === 'hold-deny') return route.fulfill(deny);
      }
      if (mode === 'drop') {
        assert.equal((await route.fetch()).status(), 200);
        return route.abort();
      }
      return route.continue();
    });

    await field.evaluate(node => node.setSelectionRange(node.value.length, node.value.length));
    await field.press('Shift+Enter');
    assert.equal(await field.inputValue(), 'Alpha survives\n');
    await field.dispatchEvent('keydown', { key: 'Enter', isComposing: true });
    await field.evaluate(node => node.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', keyCode: 229, bubbles: true })));
    assert.equal(posts, 0);
    await field.press('Enter');
    await page.getByText('Message wasn’t sent. Review the message and try again.').waitFor();
    assert.equal(await field.inputValue(), 'Alpha survives\n');
    assert.equal(await page.getByRole('checkbox', { name: 'Editor' }).isChecked(), true);
    assert.equal(await textCount(alphaPath, 'Alpha survives'), 0);

    mode = 'hold';
    await field.press('Enter');
    await held.promise;
    await field.dispatchEvent('keydown', { key: 'Enter', repeat: true, bubbles: true });
    await field.press('Enter');
    await field.fill('Newer edit stays');
    await open('Beta');
    await waitValue(field, '');
    const committed = page.waitForResponse(response => response.request().method() === 'POST' && response.url().endsWith(alphaPath) && response.ok());
    release.resolve();
    await committed;
    await open('Alpha');
    await waitValue(field, 'Newer edit stays');
    await timeline.getByText('Alpha survives', { exact: true }).waitFor();
    assert.equal(posts, 2);
    assert.notEqual(operations[0], operations[1]);
    assert.equal(await textCount(alphaPath, 'Alpha survives'), 1);
    console.log('PASS #7 Shift+Enter, composing Enter, key 229, repeat and in-flight guard; failed retry, cross-thread acknowledgement and newer edits');

    mode = 'hold-deny';
    held = deferred();
    release = deferred();
    await page.getByRole('button', { name: 'Send', exact: true }).click();
    await held.promise;
    await field.fill('Latest revision');
    release.resolve();
    await page.getByText('Review failed message', { exact: true }).click();
    await page.getByRole('button', { name: 'Edit this message' }).click();
    await waitValue(field, 'Newer edit stays');
    await page.getByText('Latest revision', { exact: true }).waitFor({ state: 'attached' });
    await page.getByRole('button', { name: 'Discard draft', exact: true }).click();

    mode = 'drop';
    await field.fill('Committed before reply loss');
    await page.getByRole('button', { name: 'Send', exact: true }).click();
    await page.waitForFunction(() => [...document.querySelectorAll('#chat-send')].some(button => button.textContent.includes('Retry delivery') || document.getElementById('chat-draft').value === ''));
    mode = 'pass';
    await page.reload();
    await open('Alpha');
    await waitValue(field, '');
    assert.equal(await textCount(alphaPath, 'Committed before reply loss'), 1);
    assert.equal(await page.getByRole('checkbox', { name: 'Editor' }).isChecked(), false);
    await field.fill('   ');
    await field.press('Enter');
    assert.equal(await page.getByRole('button', { name: 'Send', exact: true }).isDisabled(), true);
    assert.equal(posts, 4);
    console.log('PASS failed revision recovery, lost acknowledgement across reload, clearing confirmed text and asks, and blank send guard');

    await open('Beta');
    const betaOperations = [];
    let rejectNetwork = true;
    await page.route('**/api' + betaPath + '*', route => {
      if (route.request().method() === 'GET') return route.continue();
      betaOperations.push(route.request().postDataJSON().operationId);
      return rejectNetwork ? route.abort() : route.continue();
    });
    await field.fill('Retry the original operation');
    await field.press('Enter');
    await page.getByRole('button', { name: 'Retry delivery', exact: true }).waitFor();
    assert.equal(await textCount(betaPath, 'Retry the original operation'), 0);
    await page.reload();
    await open('Beta');
    await waitValue(field, 'Retry the original operation');
    rejectNetwork = false;
    await page.getByRole('button', { name: 'Retry delivery', exact: true }).click();
    await waitValue(field, '');
    assert.equal(await textCount(betaPath, 'Retry the original operation'), 1);
    assert.equal(betaOperations.length, 2);
    assert.equal(betaOperations[0], betaOperations[1]);
    console.log('PASS undelivered operation survives reload and resends with the same key');

    await page.evaluate(() => {
      const setItem = Storage.prototype.setItem;
      Storage.prototype.setItem = function (key, value) {
        if (key.startsWith('ai-studio-chat-drafts:')) throw new DOMException('Test quota', 'QuotaExceededError');
        return setItem.call(this, key, value);
      };
    });
    await field.fill('In-tab fallback');
    await page.getByText('Draft only available in this tab.').waitFor();
    await open('Alpha');
    await open('Beta');
    await waitValue(field, 'In-tab fallback');
    await page.reload();
    await open('Beta');
    await waitValue(field, '');
    console.log('PASS storage failure keeps a draft in the tab and discloses the limitation');

    await open('Alpha');
    await field.fill('Operator only');
    await page.evaluate(token => {
      sessionStorage.setItem('ai-studio-chat-token', token);
      location.hash = 'chat';
    }, guest.token);
    await page.reload();
    await open('Alpha');
    await waitValue(field, '');
    await field.fill('Guest only');
    await open('Beta');
    await page.getByRole('button', { name: '‹ Chats' }).click();
    await page.getByRole('button', { name: 'Sign out' }).click();
    await page.getByRole('textbox', { name: 'Personal chat token' }).fill(guest.token);
    await page.getByRole('button', { name: 'Join chats' }).click();
    await open('Alpha');
    await waitValue(field, '');
    await page.goto(origin + '/#inbox');
    await open('Alpha');
    await waitValue(field, 'Operator only');
    await open('Beta');
    await field.fill('Clear when hidden elsewhere');
    if (process.env.STUDIO_CHECK_HIDE_CURSOR) {
      const { posts: history } = await call(betaPath);
      const hidden = await call(betaPath + '/hide', { lastSeen: history.at(-1).id });
      assert.equal(hidden.visible, false);
      await waitValue(field, '');
      await call(betaPath, { body: 'Restored by another member' }, guest.token);
      await page.locator(`.chat-list-item[data-value="${b}"]`).waitFor({ state: 'attached' });
    } else {
      const hideCursor = randomUUID();
      await page.route('**/api' + chats, async route => {
        const response = await route.fetch();
        const list = await response.json();
        await route.fulfill({ response, json: { ...list, hiddenThrough: { ...list.hiddenThrough, [b]: hideCursor } } });
      });
      await waitValue(field, '');
    }
    await field.fill('Composed after restoration');
    await page.reload();
    await open('Beta');
    await waitValue(field, 'Composed after restoration');
    await open('Alpha');
    await waitValue(field, 'Operator only');
    assert.deepEqual(errors, []);
    console.log('PASS #22 visibility cursor clears the targeted draft once and preserves drafts composed after restoration');
    console.log('PASS account separation and sign-out clearing without touching the operator draft');
  } finally {
    await browser.close();
  }
}

main().catch(error => { console.error(error); process.exitCode = 1; });
