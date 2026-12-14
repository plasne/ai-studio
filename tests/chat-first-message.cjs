const assert = require('node:assert/strict');
const { execFileSync } = require('node:child_process');
const { mkdtemp, rm, writeFile } = require('node:fs/promises');
const { tmpdir } = require('node:os');
const { join } = require('node:path');
const { chromium } = require('playwright');

const origin = process.env.STUDIO_ORIGIN || 'http://127.0.0.1:44321';
const call = async (path, body, token, method = body ? 'POST' : 'GET') => {
  const response = await fetch(origin + '/api' + path, {
    method,
    headers: { 'Content-Type': 'application/json', ...(token ? { Authorization: 'Bearer ' + token } : {}) },
    body: body ? JSON.stringify(body) : undefined,
  });
  const data = await response.json();
  assert.ok(response.ok, `${path}: ${response.status} ${data.error ?? ''}`);
  return data;
};

(async () => {
  const repo = await mkdtemp(join(tmpdir(), 'studio-first-message-company-'));
  const browser = await chromium.launch({ executablePath: process.env.STUDIO_CHROMIUM });
  try {
    await writeFile(join(repo, 'README.md'), '# First message fixture\n');
    const git = (...args) => execFileSync('git', ['-C', repo, ...args], { stdio: 'ignore' });
    git('init', '-q');
    git('add', 'README.md');
    git('-c', 'user.name=Chat Fixture', '-c', 'user.email=fixture@example.invalid', '-c', 'commit.gpgsign=false', 'commit', '-qm', 'Fixture');
    async function addAgent(company, name) {
      const companyPath = '/companies/' + company;
      const agent = await call(companyPath + '/agents', { name, teamIds: [], roleIds: [] });
      const runner = await call(companyPath + '/runners', { name: `Runner for ${agent.id}` });
      await call('/relay/heartbeat', {
        profiles: [{ id: 'demo', harness: 'demo', account: 'Demo' }], repositories: [],
      }, runner.token);
      await call(companyPath + '/agents/' + agent.id + '/conversation', { runnerId: runner.id, profileId: 'demo' });
      return { id: agent.id, runner: runner.id, token: runner.token };
    }

    for (const width of [1280, 390]) {
      const { id: company } = await call('/companies', { name: `First message at ${width}` });
      await call('/companies/' + company + '/context-repository', { path: repo });
      const path = '/chats/' + company;
      const jo = await call(path + '/people', { name: 'Jo' });
      const page = await browser.newPage({ viewport: { width, height: 900 } });
      const errors = [];
      page.on('pageerror', error => errors.push(error.message));
      await page.addInitScript(id => localStorage.setItem('ai-studio-company', id), company);
      await page.goto(origin + '/#inbox');
      const start = page.getByRole('button', { name: 'New chat', exact: true });
      const picker = page.getByRole('searchbox', { name: 'Find people and agents' });
      const message = page.getByRole('textbox', { name: 'Message' });
      const submit = page.getByRole('button', { name: 'Send', exact: true });
      const selected = page.locator('.chat-list-item[aria-current=true]');
      const fits = () => page.evaluate(() => document.documentElement.scrollWidth <= innerWidth);
      await page.getByRole('heading', { name: 'No chats yet', exact: true }).waitFor();
      await start.click();
      assert.ok(await picker.evaluate(node => node === document.activeElement));
      assert.ok(await submit.isDisabled());
      await picker.fill('Jo');
      await picker.press('ArrowDown');
      await page.keyboard.press('Enter');
      const initialHeight = await message.evaluate(node => node.clientHeight);
      await message.fill(Array.from({ length: 12 }, (_, index) => `Line ${index + 1}`).join('\n'));
      assert.ok(await message.evaluate((node, initial) => node.clientHeight > initial && node.scrollHeight > node.clientHeight, initialHeight));
      await message.fill('One first message');
      assert.ok(await fits());
      assert.equal((await call(path)).threads.length, 0);
      await page.getByRole('button', { name: 'Back', exact: true }).click();
      assert.ok(await start.evaluate(node => node === document.activeElement));
      await page.reload();
      await page.getByRole('button', { name: /Resume draft.*Jo/ }).click();
      assert.equal(await message.inputValue(), 'One first message');

      const pattern = '**/api/chats/*/first-message*';
      let posts = 0;
      let lookups = 0;
      let failedOperation;
      let committedOperation;
      await page.route(pattern, async route => {
        if (route.request().method() === 'GET') {
          lookups++;
          if (lookups === 1) return route.abort();
          return route.continue();
        }
        const payload = route.request().postDataJSON();
        posts++;
        if (posts === 1) {
          failedOperation = payload.operationId;
          return route.fulfill({ status: 400, json: { error: 'Fixture rejection.' } });
        }
        committedOperation = payload.operationId;
        const response = await route.fetch();
        assert.ok(response.ok());
        return route.abort();
      });
      await page.getByRole('button', { name: 'Send', exact: true }).click({ trial: true });
      await message.press('Enter');
      await page.getByRole('alert').filter({ hasText: 'Fixture rejection.' }).waitFor();
      assert.equal(await message.inputValue(), 'One first message');
      assert.equal((await call(path)).threads.length, 0);
      await page.getByRole('button', { name: 'Retry', exact: true }).dblclick();
      await page.getByText('Delivery unconfirmed.', { exact: false }).waitFor();
      assert.equal(await message.inputValue(), 'One first message');
      assert.notEqual(failedOperation, committedOperation);
      await page.reload();
      await page.getByRole('button', { name: /Resume draft.*Jo/ }).click();
      await page.getByRole('button', { name: 'Retry delivery' }).click();
      await page.locator('.chat-post').getByText('One first message', { exact: true }).waitFor();
      const threadId = await selected.getAttribute('data-value');
      const thread = await call(path + '/' + threadId, undefined, jo.token);
      assert.equal(thread.posts.length, 1);
      assert.equal(posts, 2);
      assert.equal(lookups, 2);
      assert.ok(await message.evaluate(node => node === document.activeElement));
      await page.unroute(pattern);

      if (width === 390) {
        assert.ok(await start.isHidden());
        await page.getByRole('button', { name: '‹ Chats' }).click();
        assert.ok(await selected.evaluate(node => node === document.activeElement));
      }
      await start.focus();
      await start.press('Enter');
      await page.getByRole('checkbox', { name: 'Jo · Person' }).check();
      await page.getByRole('textbox', { name: 'Chat name (optional)' }).fill('Another chat');
      await message.fill('Shift inserts a line');
      await message.press('Shift+Enter');
      await page.keyboard.insertText('Second line');
      assert.equal(await message.inputValue(), 'Shift inserts a line\nSecond line');
      await message.evaluate(input => input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', isComposing: true, bubbles: true })));
      assert.equal((await call(path)).threads.length, 1);
      await submit.click();
      await page.getByRole('heading', { name: 'Another chat' }).waitFor();
      const nextId = await selected.getAttribute('data-value');
      assert.notEqual(nextId, threadId);
      assert.equal((await call(path + '/' + nextId)).posts.length, 1);
      assert.ok(await fits());
      const editor = await addAgent(company, 'Editor');
      const secondEditor = await addAgent(company, 'Editor');
      await page.reload();
      await start.click();
      await page.getByRole('checkbox', { name: 'Jo · Person' }).check();
      await page.getByRole('group', { name: 'Agents', exact: true }).getByRole('checkbox', { name: 'Editor · Agent · ' + editor.id }).check();
      await page.getByRole('group', { name: 'Agents', exact: true }).getByRole('checkbox', { name: 'Editor · Agent · ' + secondEditor.id }).check();
      await message.fill('@Editor Please review.');
      assert.ok(await submit.isDisabled());
      await page.getByLabel('Choose identity for @Editor').selectOption(editor.id);
      assert.ok(await submit.isEnabled());
      await page.getByText('Requested replies · Editor · Agent · ' + editor.id, { exact: true }).waitFor();
      await call('/runners/' + editor.runner, undefined, undefined, 'DELETE');
      await submit.click();
      await page.getByRole('button', { name: 'Confirm and send' }).waitFor();
      assert.equal(await message.inputValue(), '@Editor Please review.');
      await page.getByText('Editor · Agent · ' + editor.id + ' · Reply unavailable', { exact: true }).waitFor();
      assert.equal((await call(path)).threads.length, 2);
      await page.getByRole('button', { name: 'Confirm and send' }).click();
      await page.locator('.chat-post').getByText('@Editor Please review.', { exact: true }).waitFor();
      const confirmed = await call(path + '/' + await selected.getAttribute('data-value'));
      assert.equal(confirmed.members.length, 4);
      assert.equal(confirmed.posts.length, 1);
      assert.equal((await call('/relay/claim', {}, secondEditor.token)).conversation, null);
      assert.deepEqual(errors, []);
      console.log(`PASS ${width}px: empty and populated entry, pending draft reload, rejection, lost acknowledgment, first-post uniqueness, composer focus, duplicate identities and availability confirmation.`);
      await page.close();
    }
  } finally {
    await browser.close();
    await rm(repo, { recursive: true, force: true });
  }
})().catch(error => {
  console.error(error);
  process.exitCode = 1;
});
