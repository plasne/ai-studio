const assert = require('node:assert/strict');
const { execFileSync } = require('node:child_process');
const { createHash } = require('node:crypto');
const fs = require('node:fs/promises');
const path = require('node:path');
const { chromium } = require('playwright');

const baseline = '4fbc243def30fb755890c738ff2cdb243f265c4a';
const design = '8cbc0bbf60b48e65467a5e86ee2a992e37e88039';
const origin = 'http://127.0.0.1:49168';
const [repo, output = path.join(__dirname, 'evidence')] = process.argv.slice(2);
const digest = value => createHash('sha256').update(value).digest('hex');
const git = (...args) => execFileSync('git', ['-C', repo, ...args]);
const assets = ['/index.html', '/styles.css', '/app.js', '/chat-composer.js',
  '/chat-drafts.js', '/chat-first-message.js', '/chat-images.js'];
const person = { id: 'you', kind: 'human', name: 'You' };
const agent = { id: 'atlas', kind: 'agent', name: 'Atlas', canReply: true, chatReplyMode: 'final_only' };
const conversation = { id: 'guide', title: 'Trail guide', participants: ['Atlas'] };
const timestamp = n => new Date(Date.UTC(2026, 11, 14, 14, n)).toISOString();
const post = (n, author, body) => ({
  id: `entry-${n}`, author: author.id, authorName: author.name, kind: author.kind,
  createdAt: timestamp(n), body, images: [],
});
const initial = [
  post(1, person, 'Can you help me make this trail guide easier to scan?'),
  post(2, agent, 'Start with the trailhead, the distance and the last reliable water stop.'),
  post(3, person, 'The trail splits at the old bridge. What should the sign say?'),
  post(4, agent, 'Put the destination first: “Ridge loop — stay left at the bridge.”'),
  post(5, person, 'I’ll add a short note for readers who don’t want to cross.'),
  post(6, agent, 'The riverside route stays on level ground and returns to the same parking lot.'),
  post(7, person, 'Please check the map caption and the accessibility note.'),
  post(8, agent, 'The map caption is ready. It now names the alternate route.'),
  post(9, agent, 'The accessibility note explains where the surface changes to gravel.'),
];
const arriving = [
  post(10, agent, 'One more detail: the bench at the first overlook is shaded.'),
  post(11, agent, 'I added the early closing time to the parking note.'),
];
const threadPath = '/api/chats/fieldnotes/guide';

async function setup(browser, viewport, bundle, variant, unread = false) {
  const context = await browser.newContext({ viewport, colorScheme: 'light', deviceScaleFactor: 1,
    locale: 'en-US', timezoneId: 'UTC', reducedMotion: 'reduce', serviceWorkers: 'block' });
  const errors = [];
  const requests = [];
  let posts = unread ? initial : initial.slice(0, 7);
  const responses = {
    '/api/companies': [{ id: 'fieldnotes', name: 'Fieldnotes' }],
    '/api/sync': {},
    '/api/companies/fieldnotes': { agents: [agent], work: [], runners: [] },
    '/api/companies/fieldnotes/organization': {},
    '/api/companies/fieldnotes/context-repository': {},
  };
  await context.route('**/*', async route => {
    const url = new URL(route.request().url());
    if (url.origin !== origin || route.request().method() !== 'GET') {
      errors.push(`${route.request().method()} ${url.origin}${url.pathname}`);
      return route.abort();
    }
    const pathname = url.pathname === '/' ? '/index.html' : url.pathname;
    const content = bundle[pathname];
    if (content) {
      requests.push(pathname);
      const contentType = pathname.endsWith('.html') ? 'text/html' :
        pathname.endsWith('.css') ? 'text/css' : 'text/javascript';
      return route.fulfill({ contentType, body: content });
    }
    if (pathname === '/favicon.ico') return route.fulfill({ status: 204 });
    if (pathname === '/api/chats/fieldnotes') return route.fulfill({ json: {
      id: person.id, people: [person], agents: [agent],
      threads: [{ ...conversation, updatedAt: posts.at(-1).createdAt, preview: posts.at(-1).body }],
    } });
    if (pathname === threadPath) return route.fulfill({ json: {
      chat: conversation, members: [person, agent], posts, older: null, replies: [], replySnapshots: [],
    } });
    if (Object.hasOwn(responses, pathname)) return route.fulfill({ json: responses[pathname] });
    errors.push(`Unexpected fixture request: ${pathname}`);
    return route.fulfill({ status: 404, json: { error: 'Route not in synthetic fixture.' } });
  });
  await context.addInitScript(ids => {
    localStorage.setItem('ai-studio-company', 'fieldnotes');
    window.fixtureUnreadIds = ids;
  }, unread ? ['entry-8', 'entry-9', 'entry-10', 'entry-11'] : []);
  const page = await context.newPage();
  page.on('pageerror', error => errors.push(error.message));
  await page.goto(`${origin}/#inbox`);
  const row = page.getByRole('button', { name: /^Trail guide/ });
  const heading = page.getByRole('heading', { name: 'Trail guide', exact: true });
  const field = page.getByRole('textbox', { name: 'Message', exact: true });
  const attach = page.getByLabel('Attach images', { exact: true });
  const send = page.getByRole('button', { name: 'Send', exact: true });
  const open = async () => {
    await row.press('Enter');
    await heading.waitFor();
    await field.waitFor();
    await page.waitForFunction(() => document.querySelector('#chat-destination')?.textContent.includes('Reply on completion'));
  };
  const shot = name => page.screenshot({ path: path.join(output, `${viewport.width}-${variant}-${name}.png`) });
  const done = async () => {
    assert.deepEqual(errors, []);
    assert.deepEqual([...new Set(requests)].sort(), Object.keys(bundle).sort());
    await context.close();
  };
  return { page, row, heading, field, attach, send, open, shot, done,
    arrive() { posts = [...posts, ...arriving]; } };
}

async function geometry(page) {
  return page.evaluate(() => {
    const bounds = selector => {
      const node = document.querySelector(selector);
      const { x, y, width, height } = node.getBoundingClientRect();
      const hit = document.elementFromPoint(x + width / 2, y + height / 2);
      return { x, y, width, height, hit: node.contains(hit) };
    };
    return { viewport: [innerWidth, innerHeight], visualViewport: [visualViewport.width, visualViewport.height, visualViewport.scale],
      document: [document.documentElement.scrollWidth,
      document.documentElement.scrollHeight], scroll: [scrollX, scrollY],
      focus: document.activeElement.id, draft: document.querySelector('#chat-draft').value,
      header: bounds('.chat-thread-heading'), transcript: bounds('#chat-timeline'), composer: bounds('#chat-composer'),
      attach: bounds('.chat-image-picker input'), send: bounds('#chat-send') };
  });
}

function assertLayout(value, candidate) {
  const [width, height] = value.viewport;
  assert.deepEqual(value.visualViewport, [width, height, 1]);
  assert.deepEqual(value.document, value.viewport);
  assert.deepEqual(value.scroll, [0, 0]);
  assert.equal(value.focus, 'chat-draft');
  for (const box of [value.attach, value.send]) {
    assert.ok(box.hit && box.x >= 0 && box.y >= 0 && box.x + box.width <= width && box.y + box.height <= height,
      `Out of reach: ${JSON.stringify(box)}`);
    if (candidate) assert.ok(box.width >= 44 && box.height >= 44, `Undersized: ${JSON.stringify(box)}`);
  }
}

async function reading(page) {
  return page.locator('#chat-timeline').evaluate(timeline => {
    const top = timeline.getBoundingClientRect().top;
    const row = [...timeline.querySelectorAll('[data-post-id]')].find(node => node.getBoundingClientRect().bottom > top);
    return { anchor: row?.dataset.postId, offset: row?.getBoundingClientRect().top - top,
      scrollTop: timeline.scrollTop, focus: document.activeElement.id };
  });
}

async function verifyControls(scenario, candidate) {
  const { page, field, attach, send } = scenario;
  await field.fill('A synthetic draft, not sent');
  await send.click({ trial: true });
  const pointerChooser = page.waitForEvent('filechooser');
  await attach.click();
  await pointerChooser;
  await field.focus();
  await field.press('Tab');
  assert.equal(await attach.evaluate(el => el === document.activeElement), true);
  const chooser = page.waitForEvent('filechooser');
  await attach.press('Enter');
  await chooser;
  await attach.press('Tab');
  if (candidate) assert.match(await page.locator(':focus').getAttribute('aria-label'), /Delivery options:.*Reply on completion/);
  await page.keyboard.press('Tab');
  assert.equal(await send.evaluate(el => el === document.activeElement), true);
  await send.press('Shift+Tab');
  await page.keyboard.press('Shift+Tab');
  assert.equal(await attach.evaluate(el => el === document.activeElement), true);
  await field.focus();
  assertLayout(await geometry(page), candidate);
}

async function main() {
  if (!repo) throw new Error('Provide the exact offline #67 Git checkout as the first argument.');
  await fs.mkdir(output, { recursive: true });
  const source = Object.fromEntries(assets.map(name => [name, git('show', `${baseline}:public${name}`)]));
  const candidate = { ...source,
    '/preview.css': await fs.readFile(path.join(__dirname, 'preview.css')),
    '/preview.js': await fs.readFile(path.join(__dirname, 'preview.js')),
    '/study.js': Buffer.from("import { projectUnread } from './preview.js'; projectUnread('guide', window.fixtureUnreadIds);"),
  };
  candidate['/index.html'] = Buffer.from(source['/index.html'].toString().replace('</head>',
    '<link rel="stylesheet" href="/preview.css"><script type="module" src="/study.js"></script></head>'));
  const identity = bundle => Object.fromEntries(Object.entries(bundle).map(([name, body]) => [name, digest(body)]));
  const browser = await chromium.launch();
  const results = { baseline, design, chromium: browser.version(), platform: process.platform,
    buildAssetsSha256: { baseline: identity(source), candidate: identity(candidate) }, runs: [] };
  try {
    for (const viewport of [{ width: 390, height: 430 }, { width: 1280, height: 800 }]) {
      const run = { viewport };
      for (const [variant, bundle] of [['baseline', source], ['candidate', candidate]]) {
        const s = await setup(browser, viewport, bundle, variant);
        await s.open();
        await s.field.focus();
        assert.equal(await s.send.isDisabled(), true);
        const dimensions = await geometry(s.page);
        assert.equal(dimensions.draft, '');
        assertLayout(dimensions, variant === 'candidate');
        await s.shot('focused-idle');
        await verifyControls(s, variant === 'candidate');
        run[variant] = { dimensions, controls: 'Idle Send disabled as designed; enabled Send pointer hit-tested and reached by Tab; native Attach chooser opened by pointer and keyboard and reached from Send by Shift+Tab.' };
        await s.done();
      }
      const { baseline: before, candidate: after } = run;
      run.delta = {
        transcript: after.dimensions.transcript.height - before.dimensions.transcript.height,
        composer: after.dimensions.composer.height - before.dimensions.composer.height,
      };
      if (viewport.width === 390) assert.ok(run.delta.transcript > 0 && run.delta.composer < 0);

      const s = await setup(browser, viewport, candidate, 'candidate', true);
      const divider = s.page.getByRole('separator', { name: 'New since you last viewed' });
      await s.row.getByText('Unread', { exact: true }).waitFor();
      await s.page.getByRole('button', { name: /Chats.*Unread/ }).waitFor();
      await s.shot('unread-list');
      await s.open();
      assert.equal(await s.heading.evaluate(el => el === document.activeElement), true);
      assert.equal(await divider.evaluate(el => el.nextElementSibling.dataset.postId), 'entry-8');
      assert.equal(await divider.evaluate(el => {
        const bounds = el.closest('#chat-timeline').getBoundingClientRect();
        return [el, el.nextElementSibling].every(node => {
          const box = node.getBoundingClientRect();
          return box.top >= bounds.top && box.bottom <= bounds.bottom;
        });
      }), true);
      await s.shot('unread-return');

      await s.field.focus();
      await s.page.locator('#chat-timeline').evaluate(el => { el.scrollTop = 64; });
      const start = await reading(s.page);
      assert.notEqual(start.anchor, 'entry-8');
      assertLayout(await geometry(s.page), true);
      await s.shot('before-arrivals');
      s.arrive();
      await s.page.locator('[data-post-id="entry-11"]').waitFor({ state: 'attached' });
      await s.page.waitForFunction(() => document.querySelector('.compact-study-divider')?.nextElementSibling?.dataset.postId === 'entry-8');
      const end = await reading(s.page);
      assert.deepEqual(end, start);
      assert.equal(await divider.count(), 1);
      assertLayout(await geometry(s.page), true);
      await s.shot('after-arrivals');
      await verifyControls(s, true);
      run.unread = { firstEligible: 'entry-8', arrivals: ['entry-10', 'entry-11'], before: start, after: end };
      results.runs.push(run);
      await s.done();
    }
  } finally { await browser.close(); }
  await fs.writeFile(path.join(output, 'results.json'), `${JSON.stringify(results, null, 2)}\n`);
}

main().catch(error => { console.error(error); process.exitCode = 1; });
