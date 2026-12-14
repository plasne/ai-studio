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

async function verifyHide(repo, browser) {
  const { id: company } = await call('/companies', { name: 'Chat hide race fixture' });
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

      async function openHide() {
        if (!await actor.locator('.chat-more').evaluate(details => details.open)) {
          await actor.locator('#chat-more-summary').click();
        }
        await actor.locator('[data-action=chat-hide]').click();
        await dialog.waitFor();
      }

      async function confirmHide(cursor) {
        const response = actor.waitForResponse(res => res.url().endsWith('/api' + path + '/hide'));
        await submit.click();
        const receipt = await response;
        assert.ok(receipt.ok());
        assert.equal(receipt.request().postDataJSON().lastSeen, cursor);
        await dialog.waitFor({ state: 'hidden' });
        return receipt.json();
      }

      await draft.fill(exactDraft);
      await editorRequest.check();
      await otherDraft.fill('An independent draft from Sam');
      await openHide();
      const { id: raced } = await call(path, { body: newer }, sam.token);
      const lostRace = await confirmHide(first);
      assert.equal(lostRace.visible, true);
      for (const page of [actor, other]) {
        await post(page, original).waitFor();
        await post(page, newer).waitFor();
        assert.equal(await row(page).getAttribute('aria-current'), 'true');
      }
      assert.equal(await draft.inputValue(), exactDraft, `${width}px: exact draft after hide and refresh`);
      assert.ok(await editorRequest.isChecked(), `${width}px: requested agent after hide and refresh`);
      assert.equal(lostRace.hiddenThrough, null);
      assert.equal((await call(chats, undefined, alex.token)).hiddenThrough[id], undefined);

      await openHide();
      const hidden = await confirmHide(raced);
      assert.equal(hidden.visible, false);
      assert.equal(hidden.hiddenThrough, raced);
      await row(actor).waitFor({ state: 'detached' });
      await row(other).waitFor({ state: 'attached' });
      await post(other, newer).waitFor();
      assert.equal(await otherDraft.inputValue(), 'An independent draft from Sam');

      const back = actor.getByRole('button', { name: '‹ Chats' });
      if (await back.isVisible()) await back.click();
      await call(path, { body: restored }, sam.token);
      await row(actor).click();
      for (const page of [actor, other]) {
        for (const text of [original, newer, restored]) await post(page, text).waitFor();
        const detail = await call(path, undefined, page === actor ? alex.token : sam.token);
        assert.deepEqual(detail.posts.map(item => item.body), [original, newer, restored]);
        assert.ok(detail.members.some(member => member.id === editor));
      }
      assert.equal(await draft.inputValue(), '');
      assert.equal(await editorRequest.isChecked(), false);
      assert.equal(await otherDraft.inputValue(), 'An independent draft from Sam');
      console.log(`PASS ${width}px: exact draft and agent request survive the race, ordinary hide clears only Alex’s draft, both retain shared history`);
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
      await verifyHide(repo, browser);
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
