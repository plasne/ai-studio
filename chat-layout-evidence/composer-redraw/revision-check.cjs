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

  for (let index = 1; index <= 22; index++) {
    await call(path + '/' + thread, { body: 'Fixture entry ' + index + ' — ' + 'wrapping text '.repeat(index % 4 + 2) });
  }
  const extension = join(__dirname, 'zoom-extension');
  const profile = await mkdtemp(join(tmpdir(), 'studio-pr34-browser-'));
  const browser = await chromium.launchPersistentContext(profile, {
    executablePath: process.env.STUDIO_CHROMIUM,
    args: ['--disable-extensions-except=' + extension, '--load-extension=' + extension],
    viewport: null,
  });
  try {
    console.log('Browser:', await browser.pages()[0].evaluate(() => navigator.userAgent));
    const worker = browser.serviceWorkers()[0] ?? await browser.waitForEvent('serviceworker', { timeout: 10000 });
    const page = browser.pages()[0];
    const cdp = await browser.newCDPSession(page);
    const { windowId } = await cdp.send('Browser.getWindowForTarget');
    await cdp.send('Browser.setWindowBounds', { windowId, bounds: { width: 1280, height: 900 } });
    await page.addInitScript(id => localStorage.setItem('ai-studio-company', id), company);
    await page.goto(origin + '/#inbox');
    const row = page.getByRole('button', { name: /Launch brief/ });
    const timeline = page.getByRole('region', { name: 'Chat messages' });
    const draft = page.getByRole('textbox', { name: 'Message' });
    const send = page.getByRole('button', { name: 'Send', exact: true });
    const history = page.getByRole('complementary', { name: 'Chats' });
    const heading = page.getByRole('heading', { name: 'Launch brief' });
    const back = page.getByRole('button', { name: '‹ Chats' });
    const screenshot = async (label) => {
      const { data } = await cdp.send('Page.captureScreenshot', { format: 'png' });
      await writeFile(join(output, label + '.png'), Buffer.from(data, 'base64'));
    };
    let failures = 0;
    const check = async (label, run) => {
      try { await run(); report(label); } catch (error) {
        failures++;
        console.log('FAIL', label, error.message);
        await screenshot(label).catch(() => {});
      }
    };
    const scrollState = () => timeline.evaluate(el => {
      const top = el.getBoundingClientRect().top;
      const first = [...el.querySelectorAll('article')].find(post => post.getBoundingClientRect().bottom > top);
      return {
        y: el.scrollTop,
        bottom: el.scrollHeight - el.clientHeight - el.scrollTop,
        visible: first?.querySelector('p')?.textContent.slice(0, 45),
        offset: first?.getBoundingClientRect().top - top,
        active: document.activeElement.id,
      };
    });
    await row.waitFor();
    await row.press('Enter');
    await heading.waitFor();
    await check('tab-order-wide', async () => {
      assert.equal(await page.evaluate(() => document.activeElement.id), 'chat-detail-heading');
      const stops = [];
      for (let index = 0; index < 4; index++) {
        await page.keyboard.press('Tab');
        stops.push(await page.evaluate(() => document.activeElement.id));
      }
      console.log('Wide tab stops', stops);
      assert.deepEqual(stops, ['chat-member-summary', 'chat-timeline', 'chat-draft', 'chat-send']);
    });
    await check('poll-preserves-draft-focus-selection-and-scroll-on-metadata-change', async () => {
      await timeline.evaluate(el => el.scrollTop = 380);
      await draft.fill('draft for selection retention');
      await draft.evaluate(el => el.setSelectionRange(6, 9));
      const before = await scrollState();
      const replacement = await draft.elementHandle();
      await call(path, { title: 'Poll metadata change', people: [jo.person.id] });
      await page.waitForFunction(el => !el.isConnected, replacement);
      const after = await scrollState();
      console.log('Poll metadata scroll before/after', before, after);
      assert.equal(after.y, before.y);
      assert.equal(after.active, 'chat-draft');
      assert.deepEqual(await draft.evaluate(el => [el.selectionStart, el.selectionEnd]), [6, 9]);
      assert.equal(await draft.inputValue(), 'draft for selection retention');
    });
    await check('incoming-post-preserves-focused-multiline-draft-scroll', async () => {
      const lines = Array.from({ length: 30 }, (_, index) => 'Draft line ' + (index + 1)).join('\n');
      const draftState = () => draft.evaluate(el => ({
        focused: el === document.activeElement,
        selection: [el.selectionStart, el.selectionEnd, el.selectionDirection],
        y: el.scrollTop,
      }));
      await draft.fill(lines);
      await draft.focus();
      const start = lines.indexOf('Draft line 14');
      await draft.evaluate((el, from) => el.setSelectionRange(from, from + 13, 'backward'), start);
      await draft.hover();
      await page.mouse.wheel(0, -120);
      await page.waitForFunction(() => {
        const el = document.querySelector('#chat-draft');
        return el.scrollTop > 0 && el.scrollTop < el.scrollHeight - el.clientHeight;
      });
      const before = await draftState();
      const oldDraft = await draft.elementHandle();
      await screenshot('multiline-before-poll');
      await call(path + '/' + thread, { body: 'Incoming draft redraw probe' }, jo.token);
      await timeline.getByText('Incoming draft redraw probe', { exact: true }).waitFor({ state: 'attached' });
      await page.waitForFunction(el => !el.isConnected, oldDraft);
      const after = await draftState();
      console.log('Focused multiline before/after', before, after,
        'detached scrollTop', await oldDraft.evaluate(el => el.scrollTop));
      await screenshot('multiline-after-poll');
      assert.equal(await draft.inputValue(), lines);
      assert.deepEqual(after, before);
    });
    await check('poll-keeps-reader-anchor-when-a-message-arrives', async () => {
      await timeline.evaluate(el => el.scrollTop = 380);
      await timeline.focus();
      const before = await scrollState();
      await call(path + '/' + thread, { body: 'Incoming anchor probe ' + 'incoming text '.repeat(65) }, jo.token);
      await timeline.getByText(/Incoming anchor probe/).waitFor({ state: 'attached' });
      const after = await scrollState();
      console.log('Incoming poll scroll before/after', before, after);
      assert.equal(after.active, 'chat-timeline');
      assert.equal(after.visible, before.visible);
      assert.ok(Math.abs(after.offset - before.offset) <= 2, JSON.stringify({ before, after }));
    });
    await check('poll-follows-bottom-when-already-following', async () => {
      await timeline.evaluate(el => el.scrollTop = el.scrollHeight);
      await call(path + '/' + thread, { body: 'Incoming at bottom' }, jo.token);
      await timeline.getByText('Incoming at bottom', { exact: true }).waitFor();
      const after = await scrollState();
      console.log('Bottom poll:', after);
      assert.ok(after.bottom <= 2);
    });
    await check('poll-keeps-open-participant-disclosure', async () => {
      const summary = page.locator('#chat-member-summary');
      await summary.press('Space');
      const previous = await summary.elementHandle();
      await call(path, { title: 'Polling disclosure', people: [jo.person.id] });
      await page.waitForFunction(el => !el.isConnected, previous);
      assert.ok(await summary.evaluate(el => el.parentElement.open && document.activeElement === el));
    });
    await check('actual-200-percent-browser-zoom', async () => {
      const pre = await page.evaluate(() => ({ width: innerWidth, height: innerHeight, dpr: devicePixelRatio }));
      const level = await worker.evaluate(async (target) => {
        const [tab] = await chrome.tabs.query({ url: target + '/*' });
        await chrome.tabs.setZoom(tab.id, 2);
        return chrome.tabs.getZoom(tab.id);
      }, origin);
      assert.equal(level, 2);
      await page.waitForFunction(width => innerWidth <= Math.ceil(width / 2), pre.width);
      const zoom = await page.evaluate(() => ({
        width: innerWidth, height: innerHeight, dpr: devicePixelRatio,
        docWidth: document.documentElement.scrollWidth,
        timeline: document.querySelector('.chat-timeline').getBoundingClientRect().height,
      }));
      console.log('Chrome tabs zoom', level, 'unzoomed', pre, 'zoomed', zoom);
      assert.equal(zoom.dpr, pre.dpr * 2);
      assert.equal(zoom.docWidth, zoom.width);
      assert.ok(!(await history.isVisible()));
      assert.equal(await page.locator('.chat-members').evaluate(el => el.open), true);
      await timeline.evaluate(el => el.scrollTop = 380);
      const reading = await scrollState();
      assert.ok(reading.bottom > 2);
      await call(path + '/' + thread, { body: 'Zoomed incoming while reading ' + 'wrapped text '.repeat(40) }, jo.token);
      await timeline.getByText(/Zoomed incoming while reading/).waitFor({ state: 'attached' });
      const anchored = await scrollState();
      assert.equal(anchored.visible, reading.visible);
      assert.ok(Math.abs(anchored.offset - reading.offset) <= 2);
      await timeline.evaluate(el => el.scrollTop = el.scrollHeight);
      await call(path + '/' + thread, { body: 'Zoomed incoming at bottom' }, jo.token);
      await timeline.getByText('Zoomed incoming at bottom', { exact: true }).waitFor({ state: 'attached' });
      const followed = await scrollState();
      assert.ok(followed.bottom <= 2);
      console.log('Zoomed transcript reading, after arrival, bottom follow', reading, anchored, followed);
      const shortView = await page.evaluate(() => {
        const timeline = document.querySelector('.chat-timeline');
        const composer = document.querySelector('.chat-composer');
        const send = document.querySelector('#chat-send');
        const bounds = send.getBoundingClientRect();
        return { timelineHeight: timeline.clientHeight, composerHeight: composer.clientHeight,
          composerScrollHeight: composer.scrollHeight, sendTop: bounds.top, sendBottom: bounds.bottom,
          bottomHit: document.elementFromPoint(bounds.left + bounds.width / 2, bounds.bottom - 2)?.id };
      });
      console.log('Zoomed short draft', shortView);
      const lines = Array.from({ length: 11 }, (_, index) => 'Zoom line ' + (index + 1)).join('\n');
      await draft.fill(lines);
      await draft.focus();
      const tallView = await page.evaluate(() => {
        const timeline = document.querySelector('.chat-timeline');
        const composer = document.querySelector('.chat-composer');
        const send = document.querySelector('#chat-send');
        const bounds = send.getBoundingClientRect();
        const composerBounds = composer.getBoundingClientRect();
        const hit = document.elementFromPoint(bounds.left + bounds.width / 2, bounds.top + bounds.height / 2);
        return { timelineHeight: timeline.clientHeight, composerHeight: composer.clientHeight,
          composerScrollHeight: composer.scrollHeight, composerBottom: composerBounds.bottom,
          bottomHit: document.elementFromPoint(bounds.left + bounds.width / 2, bounds.bottom - 2)?.id,
          draftHeight: document.querySelector('#chat-draft').clientHeight,
          draftScrollHeight: document.querySelector('#chat-draft').scrollHeight,
          sendTop: bounds.top, sendBottom: bounds.bottom, sendCenter: [bounds.x + bounds.width / 2, bounds.y + bounds.height / 2], centerHit: hit?.id || hit?.className || hit?.tagName };
      });
      console.log('Zoomed 11-line draft', tallView);
      await screenshot('actual-200-percent-multiline');
      assert.equal(await draft.evaluate(el => el === document.activeElement), true);
      assert.ok(tallView.timelineHeight >= 24 && tallView.sendBottom <= Math.min(zoom.height, tallView.composerBottom) &&
        tallView.draftHeight < tallView.draftScrollHeight && tallView.centerHit === 'chat-send' && tallView.bottomHit === 'chat-send', JSON.stringify(tallView));
      const beforeSend = (await call(path + '/' + thread)).posts.length;
      await page.mouse.click(...tallView.sendCenter);
      await timeline.getByText(lines, { exact: true }).waitFor({ state: 'attached' });
      await page.waitForFunction(() => document.querySelector('#chat-draft').value === '');
      assert.equal((await call(path + '/' + thread)).posts.length, beforeSend + 1);
      await back.press('Enter');
      assert.equal(await row.evaluate(el => document.activeElement === el), true);
      await screenshot('actual-200-percent-history');
      await row.press('Space');
      assert.equal(await heading.evaluate(el => document.activeElement === el), true);

    });
    await check('hard-reload-record', async () => {
      await page.reload();
      await history.waitFor();
      await row.waitFor();
      console.log('After hard reload', { detailVisible: await heading.isVisible(), active: await page.evaluate(() => document.activeElement.tagName) });
      await row.press('Enter');
      await heading.waitFor();
      console.log('After reopening', await scrollState(), { draft: await draft.inputValue() });
    });
    console.log('Observed failures:', failures);
    if (failures) process.exitCode = 1;
  } finally {
    await browser.close();
  }
})().catch(error => { console.error(error); process.exitCode = 1; });
