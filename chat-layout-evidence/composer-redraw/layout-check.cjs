const assert = require('node:assert/strict');
const { mkdir, mkdtemp, writeFile } = require('node:fs/promises');
const { execFileSync } = require('node:child_process');
const { tmpdir } = require('node:os');
const { join } = require('node:path');
const { chromium } = require('playwright');

const origin = process.env.STUDIO_ORIGIN || 'http://127.0.0.1:44320';
const output = process.env.STUDIO_SCREENSHOTS || 'screenshots';
const report = (label) => console.log('PASS', label);
const call = async (path, body, token) => {
  const response = await fetch(origin + '/api' + path, {
    method: body ? 'POST' : 'GET',
    headers: { 'Content-Type': 'application/json', ...(token ? { Authorization: 'Bearer ' + token } : {}) },
    body: body ? JSON.stringify(body) : undefined,
  });
  const data = await response.json();
  assert.ok(response.ok, path + ': ' + response.status + ' ' + (data.error ?? ''));
  return data;
};

(async () => {
  await mkdir(output, { recursive: true });
  const { id: company } = await call('/companies', { name: 'Design verification' });
  const localRepo = await mkdtemp(join(tmpdir(), 'studio-chat-layout-company-'));
  await writeFile(join(localRepo, 'README.md'), '# Fixture company\n');
  const git = (...args) => execFileSync('git', ['-C', localRepo, ...args], { stdio: 'ignore' });
  git('init', '-q');
  git('add', 'README.md');
  git('-c', 'user.name=Layout Fixture', '-c', 'user.email=layout@example.invalid', '-c', 'commit.gpgsign=false', 'commit', '-qm', 'Seed fixture company');
  await call('/companies/' + company + '/context-repository', { path: localRepo });
  const path = '/chats/' + company;
  const jo = await call(path + '/people', { name: 'Jo' });
  const others = [];
  for (const name of ['Alex', 'Casey', 'Dee', 'Robin']) others.push((await call(path + '/people', { name })).person.id);
  const { id: thread } = await call(path, { title: 'Launch brief', people: [jo.person.id, ...others] });
  const { id: empty } = await call(path, { title: 'Empty conversation', people: [jo.person.id] });
  await call(path + '/' + thread, { body: 'Does this headline work?' });
  await call(path + '/' + thread, { body: 'Yes. Lead with the launch date.' }, jo.token);
  await call(path + '/' + thread, { body: 'https://example.invalid/' + 'long-identifier'.repeat(52) });

  const browser = await chromium.launch({ executablePath: process.env.STUDIO_CHROMIUM });
  try {
    const page = await browser.newPage({ viewport: { width: 1280, height: 900 } });
    const errors = [];
    page.on('pageerror', error => errors.push(error.message));
    await page.addInitScript(id => localStorage.setItem('ai-studio-company', id), company);
    await page.goto(origin + '/#inbox');
    const rail = page.getByRole('complementary', { name: 'Chats' });
    const row = rail.getByRole('button', { name: /Launch brief/ });
    const heading = page.getByRole('heading', { name: 'Launch brief' });
    const draft = page.getByRole('textbox', { name: 'Message' });
    const send = page.getByRole('button', { name: 'Send', exact: true });
    const back = page.getByRole('button', { name: '‹ Chats' });
    const grab = (name) => page.screenshot({ path: output + '/' + name + '.png' });
    const shown = (locator) => locator.waitFor({ state: 'visible' });
    const hidden = (locator) => locator.waitFor({ state: 'hidden' });
    const active = async (locator) => assert.ok(await locator.evaluate(node => node === document.activeElement));
    const fits = async () => assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
    await shown(row);
    await row.focus();
    await row.press('Enter');
    await shown(heading);
    await active(heading);
    assert.equal(Math.round((await rail.boundingBox()).width), 292);
    assert.equal(await row.getAttribute('aria-current'), 'true');
    const summary = page.locator('.chat-members summary');
    await summary.focus();
    await summary.press('Space');
    await shown(page.getByText('You · Alex · Casey · Dee · Jo · Robin', { exact: true }));
    assert.equal(await page.locator('.chat-post-meta time[datetime]').count(), 3);
    assert.ok(await page.locator('.chat-timeline').evaluate(el => el.scrollWidth <= el.clientWidth));
    await fits();
    await grab('1280-detail');
    report('1280px rail, selected stripe, heading focus, member expansion, timestamps and long URL wrapping');

    const fitChatWidth = async width => {
      await page.locator('#content').evaluate((el, size) => {
        el.style.boxSizing = 'content-box';
        el.style.inlineSize = size + 'px';
      }, width);
      assert.equal((await page.locator('.chat-layout').boundingBox()).width, width);
    };
    await fitChatWidth(823);
    await hidden(rail);
    await shown(back);
    await shown(heading);
    await grab('823-single-pane');
    console.log('823px available width, viewport', page.viewportSize());
    await fitChatWidth(824);
    await shown(rail);
    await hidden(back);
    await shown(heading);
    await grab('824-two-pane');
    console.log('824px available width, viewport', page.viewportSize());
    await page.locator('#content').evaluate(el => {
      el.style.removeProperty('inline-size');
      el.style.removeProperty('box-sizing');
    });
    report('823px single pane and 824px two panes at available Chat width');

    await page.setViewportSize({ width: 390, height: 844 });
    await hidden(rail);
    await shown(back);
    await back.click();
    await shown(rail);
    await hidden(heading);
    await active(row);
    await grab('390-history');
    await row.press('Enter');
    await shown(heading);
    await active(heading);
    await fits();
    await grab('390-detail');
    report('390px single-pane pointer and keyboard navigation restores originating row focus');

    await draft.focus();
    const originalHeight = (await draft.boundingBox()).height;
    await page.keyboard.insertText('Line 1');
    for (let index = 2; index <= 11; index++) {
      await draft.press('Shift+Enter');
      await page.keyboard.insertText('Line ' + index);
    }
    assert.equal(await draft.inputValue(), Array.from({ length: 11 }, (_, index) => 'Line ' + (index + 1)).join('\n'));
    const height = (await draft.boundingBox()).height;
    assert.ok(height > originalHeight && height <= 210);
    assert.ok(await draft.evaluate(el => el.scrollHeight > el.clientHeight));
    const sendBox = await send.boundingBox();
    assert.ok(sendBox.y + sendBox.height <= 844);
    const sent = await call(path + '/' + thread);
    await draft.dispatchEvent('keydown', { key: 'Enter', isComposing: true, bubbles: true, cancelable: true });
    await draft.dispatchEvent('keydown', { key: 'Enter', keyCode: 229, bubbles: true, cancelable: true });
    await draft.dispatchEvent('keydown', { key: 'Enter', repeat: true, bubbles: true, cancelable: true });
    assert.equal((await call(path + '/' + thread)).posts.length, sent.posts.length);
    await grab('390-composer-cap');

    const url = '**/api' + path + '/' + thread;
    let rejectNext = true;
    let submitted = 0;
    await page.route(url, async route => {
      if (route.request().method() !== 'POST') return route.continue();
      submitted++;
      if (rejectNext) return route.fulfill({ status: 400, json: { error: 'Fixture rejection' } });
      await new Promise(resolve => setTimeout(resolve, 500));
      await route.continue();
    });
    await draft.press('Enter');
    await shown(page.locator('.chat-delivery-error'));
    assert.ok((await draft.inputValue()).startsWith('Line 1'));
    await grab('390-send-rejected');
    rejectNext = false;
    await draft.press('Enter');
    await shown(page.getByRole('button', { name: 'Sending…' }));
    await shown(page.locator('.chat-post').filter({ hasText: 'Sending…' }));
    await grab('390-send-pending');
    await shown(page.locator('.chat-post').filter({ hasText: /Sent.*Line 1/s }));
    assert.equal(submitted, 2);
    assert.equal((await call(path + '/' + thread)).posts.length, sent.posts.length + 1);
    assert.equal((await call(path + '/' + empty)).posts.length, 0);
    assert.equal(await draft.inputValue(), '');
    report('Composer cap, scrolling, Shift+Enter, synthetic IME and repeat guards, confirmed rejection and one successful POST');

    await page.setViewportSize({ width: 320, height: 640 });
    await fits();
    await shown(send);
    await back.press('Enter');
    await page.getByRole('button', { name: /Empty conversation/ }).click();
    await shown(page.getByText('No messages yet', { exact: true }));
    await fits();
    await grab('320-empty-thread');
    report('320px reflow and legacy empty thread');

    const guest = await browser.newPage({ viewport: { width: 390, height: 844 } });
    const outsider = await call(path + '/people', { name: 'Visitor' });
    await guest.goto(origin + '/#chat');
    await guest.getByLabel('Personal chat token').fill(outsider.token);
    await guest.getByRole('button', { name: 'Join chats' }).click();
    await shown(guest.getByText('No chats yet', { exact: true }));
    assert.ok(await guest.getByRole('button', { name: /New chat/ }).isVisible());
    await guest.screenshot({ path: output + '/390-empty-list.png' });
    await guest.getByRole('button', { name: 'Sign out' }).click();
    const listUrl = '**/api' + path;
    let fail = true;
    await guest.route(listUrl, async route => {
      if (!fail) return route.continue();
      await new Promise(resolve => setTimeout(resolve, 900));
      await route.fulfill({ status: 503, json: { error: 'Fixture service unavailable' } });
    });
    await guest.getByLabel('Personal chat token').fill(jo.token);
    await guest.getByRole('button', { name: 'Join chats' }).click();
    await shown(guest.getByText('Loading chats…', { exact: true }));
    await shown(guest.getByText('Couldn’t load chats', { exact: true }));
    await guest.screenshot({ path: output + '/390-list-error.png' });
    fail = false;
    await guest.getByRole('button', { name: 'Retry' }).click();
    await shown(guest.getByRole('button', { name: /Launch brief/ }));
    assert.deepEqual(errors, []);
    report('Guest sign-in, empty list and New chat, distinguishable loading/failure, Retry');
  } finally {
    await browser.close();
  }
})().catch(error => { console.error(error); process.exitCode = 1; });
