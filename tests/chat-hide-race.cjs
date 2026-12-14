const assert = require('node:assert/strict');
const { execFileSync } = require('node:child_process');
const { mkdtemp, rm, writeFile } = require('node:fs/promises');
const { tmpdir } = require('node:os');
const { join } = require('node:path');
const { chromium } = require('playwright');

const origin = process.env.STUDIO_ORIGIN || 'http://127.0.0.1:4317';

async function call(path, body, token = process.env.STUDIO_ADMIN_TOKEN) {
  const response = await fetch(origin + '/api' + path, {
    method: body ? 'POST' : 'GET',
    headers: { 'Content-Type': 'application/json', ...(token ? { Authorization: `Bearer ${token}` } : {}) },
    body: body && JSON.stringify(body),
  });
  assert.ok(response.ok, `${path}: HTTP ${response.status}`);
  return response.json();
}

async function verifyHide(repo, browser, noHide) {
  const { id: company } = await call('/companies', { name: noHide ? 'Chat hide reload control fixture' : 'Chat hide race fixture' });
  const companyPath = `/companies/${company}`;
  const chats = `/chats/${company}`;
  await call(companyPath + '/context-repository', { path: repo });
  const alex = await call(chats + '/people', { name: 'Alex' });
  const sam = await call(chats + '/people', { name: 'Sam' });
  const { id: editor } = await call(companyPath + '/agents', { name: 'Editor', teamIds: [], roleIds: [] });
  const runner = await call(companyPath + '/runners', { name: 'Chat hide fixture runner' });
  const profileId = 'demo';
  await call('/relay/heartbeat', { profiles: [{ id: profileId, harness: 'demo', account: 'Demo' }], repositories: [] }, runner.token);
  await call(`${companyPath}/agents/${editor}/conversation`, { runnerId: runner.id, profileId });

  for (const width of [1280, 390]) {
    const pages = [];
    try {
      const title = `Planning ${width}`;
      const { id } = await call(chats, { title, people: [alex.person.id, sam.person.id], agents: [editor] });
      const path = `${chats}/${id}`;
      const original = 'Original shared history';
      const newer = 'Newer post from Sam';
      const restored = 'Post after a successful hide';
      const { id: first } = await call(path, { body: original }, sam.token);

      async function openChat(member) {
        const page = await browser.newPage({ viewport: { width, height: 900 } });
        pages.push(page);
        await page.goto(origin + '/#chat');
        await page.getByLabel('Personal chat token').fill(member.token);
        await page.getByRole('button', { name: 'Join chats' }).click();
        await row(page).click();
        await post(page, original).waitFor();
        return page;
      }

      const row = page => page.locator(`.chat-list-item[data-value="${id}"]`);
      const post = (page, text) => page.locator('.chat-timeline').getByText(text, { exact: true });
      const actor = await openChat(alex);
      const other = await openChat(sam);
      const draft = actor.getByRole('textbox', { name: 'Message' });
      const otherDraft = other.getByRole('textbox', { name: 'Message' });
      const editorRequest = actor.getByRole('checkbox', { name: 'Editor' });
      const exactDraft = '  Keep these spaces\nand this line.  ';
      const dialog = actor.getByRole('dialog');
      const submit = dialog.getByRole('button', { name: 'Hide for me' });
      const hideUrl = '**/api' + path + '/hide';

      async function checkHistory(page, messages) {
        for (const text of messages) await post(page, text).waitFor();
        const detail = await call(path, undefined, page === actor ? alex.token : sam.token);
        assert.deepEqual(detail.posts.map(item => item.body), messages);
        assert.ok(detail.members.some(member => member.id === editor));
      }

      async function checkReload(page, messages, text, asksEditor, label) {
        await page.reload();
        await row(page).click();
        await checkHistory(page, messages);
        assert.deepEqual({
          body: await page.getByRole('textbox', { name: 'Message' }).inputValue(),
          asksEditor: await page.getByRole('checkbox', { name: 'Editor' }).isChecked(),
        }, { body: text, asksEditor }, `${width}px: ${label} after full reload`);
      }

      async function openHide() {
        if (!await actor.locator('.chat-more').evaluate(details => details.open)) {
          await actor.locator('#chat-more-summary').click();
        }
        await actor.locator('[data-action=chat-hide]').click();
        await dialog.waitFor();
      }

      async function confirmHide(cursor, control = submit) {
        const response = actor.waitForResponse(res => res.url().endsWith('/api' + path + '/hide'));
        await control.click();
        const receipt = await response;
        assert.ok(receipt.ok());
        assert.equal(receipt.request().postDataJSON().lastSeen, cursor);
        await dialog.waitFor({ state: 'hidden' });
        return receipt.json();
      }

      await draft.fill(exactDraft);
      await editorRequest.check();
      if (noHide) {
        await checkReload(actor, [original], exactDraft, true, 'no-hide control');
        console.log(`PASS ${width}px: no-hide control restores exact draft and Ask agent after full reload`);
        continue;
      }

      const { id: duplicateId } = await call(chats, { title, people: [alex.person.id] });
      const successor = actor.locator(`.chat-list-item[data-value="${duplicateId}"]`);
      const otherText = 'An independent draft from Sam';
      await otherDraft.fill(otherText);
      await openHide();
      const members = await dialog.locator('#chat-hide-members').textContent();
      assert.deepEqual(members.split(', ').sort(), ['Alex', 'Editor', 'Operator', 'Sam']);
      assert.ok(await dialog.getByRole('button', { name: 'Cancel' }).evaluate(button => button === document.activeElement));
      await actor.keyboard.press('Escape');
      await dialog.waitFor({ state: 'hidden' });
      assert.ok(await actor.locator('#chat-more-summary').evaluate(summary => summary === document.activeElement));
      assert.equal(await draft.inputValue(), exactDraft);
      assert.ok(await editorRequest.isChecked());
      await openHide();
      const outbound = actor.waitForRequest(req => req.url().endsWith('/api' + path + '/hide'));
      let releaseHide;
      const holdHide = new Promise(resolve => { releaseHide = resolve; });
      await actor.route(hideUrl, async route => {
        await holdHide;
        await route.continue();
      }, { times: 1 });
      const confirming = confirmHide(first);
      let raced;
      try {
        await outbound;
        assert.ok(await dialog.getByRole('button', { name: 'Cancel' }).isDisabled());
        ({ id: raced } = await call(path, { body: newer }, sam.token));
      } finally {
        releaseHide();
      }

      const lostRace = await confirming;
      assert.equal(lostRace.visible, true);
      for (const page of [actor, other]) {
        await checkHistory(page, [original, newer]);
        const selected = await row(page).getAttribute('aria-current') ?? await row(page).getAttribute('aria-pressed');
        assert.equal(selected, 'true');
      }
      assert.equal(await draft.inputValue(), exactDraft, `${width}px: exact draft after hide and refresh`);
      assert.ok(await editorRequest.isChecked(), `${width}px: requested agent after hide and refresh`);
      assert.equal(lostRace.hiddenThrough, null);
      assert.equal((await call(chats, undefined, alex.token)).hiddenThrough[id], undefined);
      await checkReload(actor, [original, newer], exactDraft, true, 'newer-post race');
      await checkReload(other, [original, newer], otherText, false, 'other participant');

      await openHide();
      await actor.route(hideUrl, route => route.fulfill({ status: 503 }), { times: 1 });
      await submit.click();
      await dialog.getByText('Couldn’t hide this chat', { exact: true }).waitFor();
      assert.equal(await draft.inputValue(), exactDraft);
      assert.ok(await editorRequest.isChecked());
      const hidden = await confirmHide(raced, dialog.getByRole('button', { name: 'Retry' }));
      assert.equal(hidden.visible, false);
      assert.equal(hidden.hiddenThrough, raced);
      await row(actor).waitFor({ state: 'detached' });
      assert.ok(await successor.evaluate(button => button === document.activeElement));
      assert.equal(await otherDraft.inputValue(), otherText);
      await checkHistory(other, [original, newer]);

      await actor.reload();
      await successor.waitFor();
      assert.equal(await row(actor).count(), 0);
      await call(path, { body: restored }, sam.token);
      await row(actor).click();
      for (const page of [actor, other]) await checkHistory(page, [original, newer, restored]);
      assert.equal(await draft.inputValue(), '');
      assert.equal(await editorRequest.isChecked(), false);
      assert.equal(await otherDraft.inputValue(), otherText);
      await draft.fill('Pending delivery');
      let releaseSend;
      const holdSend = new Promise(resolve => { releaseSend = resolve; });
      await actor.route('**/api' + path, async route => {
        if (route.request().method() !== 'POST') return route.continue();
        await holdSend;
        await route.fulfill({ status: 503 });
      });
      const sending = actor.waitForRequest(req => req.method() === 'POST' && req.url().endsWith('/api' + path));
      await actor.getByRole('button', { name: 'Send', exact: true }).click();
      await sending;
      const more = actor.locator('.chat-more');
      const hide = more.getByRole('button', { name: 'Hide for me' });
      try {
        await more.locator('summary').click();
        assert.ok(await hide.isDisabled());
        await more.getByText('Wait for the current send to finish.').waitFor();
      } finally {
        releaseSend();
      }
      await more.getByText('Resolve unconfirmed delivery before hiding this chat.').waitFor();
      assert.ok(await hide.isDisabled());
      assert.equal(await draft.inputValue(), 'Pending delivery');
      await checkHistory(actor, [original, newer, restored]);
      console.log(`PASS ${width}px: newer-post race survives full reload, retry hides for Alex only, unresolved sends block hiding, both retain shared history`);
    } finally {
      await Promise.all(pages.map(page => page.close()));
    }
  }
}

async function main() {
  const repo = await mkdtemp(join(tmpdir(), 'studio-chat-hide-company-'));
  try {
    await writeFile(join(repo, 'README.md'), '# Chat hide fixture\n');
    const git = (...args) => execFileSync('git', ['-C', repo, ...args], { stdio: 'ignore' });
    git('init', '-q');
    git('add', 'README.md');
    git('-c', 'user.name=Hide Fixture', '-c', 'user.email=hide@example.invalid', '-c', 'commit.gpgsign=false', 'commit', '-qm', 'Seed fixture');

    const browser = await chromium.launch({ executablePath: process.env.STUDIO_TEST_CHROMIUM });
    try {
      if (!process.argv.includes('--no-hide')) await verifyHide(repo, browser, false);
      if (!process.argv.includes('--race')) await verifyHide(repo, browser, true);
    } finally {
      await browser.close();
    }
  } finally {
    await rm(repo, { recursive: true, force: true });
  }
}

main().catch(error => {
  console.error(error);
  process.exitCode = 1;
});
