const assert = require('node:assert/strict');
const { execFileSync } = require('node:child_process');
const { mkdtemp, rm, writeFile } = require('node:fs/promises');
const { tmpdir } = require('node:os');
const { join } = require('node:path');
const { chromium } = require('playwright');

const origin = process.env.STUDIO_ORIGIN || 'http://127.0.0.1:44321';
const zoomExtension = process.env.STUDIO_ZOOM_EXTENSION;
const firstMessagePattern = '**/api/chats/*/first-message*';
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

async function checkAuthorizationFailure(browser, repo, status, initialSend) {
  const label = `HTTP ${status} after ${initialSend} initial send`;
  const { id: company } = await call('/companies', { name: label });
  await call('/companies/' + company + '/context-repository', { path: repo });
  const path = '/chats/' + company;
  const agent = await addAgent(company, 'Reviewer');
  const page = await browser.newPage();
  try {
    await page.addInitScript(id => localStorage.setItem('ai-studio-company', id), company);
    await page.goto(origin + '/#inbox');
    await page.getByRole('button', { name: 'New chat', exact: true }).click();
    await page.getByRole('checkbox', { name: 'Reviewer · Agent' }).check();
    const message = page.getByRole('textbox', { name: 'Message' });
    const body = 'Please review this first message.';
    await message.fill(body);
    const posts = [];
    const lookups = [];
    let authorized = false;
    let delivery;
    const deny = route => route.fulfill({ status, json: { error: 'Fixture authorization rejected.' } });
    await page.route(firstMessagePattern, async route => {
      const request = route.request();
      if (request.method() === 'GET') {
        lookups.push(new URL(request.url()).searchParams.get('operationId'));
        return authorized ? route.continue() : deny(route);
      }
      posts.push(request.postDataJSON());
      if (posts.length === 1 && initialSend === 'rejected') return deny(route);
      if (posts.length === 1 && initialSend === 'uncommitted') return route.abort();
      const response = await route.fetch();
      assert.ok(response.ok());
      ({ delivery } = await response.json());
      return posts.length === 1 ? route.abort() : route.fulfill({ response });
    });
    await message.press('Enter');
    const claim = async () => (await call('/relay/claim', {}, agent.token)).conversation;
    if (initialSend === 'rejected') {
      await page.getByRole('alert').getByText('Message wasn’t sent. Fixture authorization rejected.').waitFor();
      assert.equal(await message.inputValue(), body);
      assert.ok(await message.isEditable());
      assert.equal(lookups.length, 0);
      assert.equal(posts.length, 1);
      assert.equal((await call(path)).threads.length, 0);
      assert.equal(await claim(), null);
      console.log(`PASS ${label}: editable draft, no receipt lookup, chat, post or agent turn.`);
      return;
    }

    const unconfirmed = page.getByText('Delivery unconfirmed. Retry to check for the original message.', { exact: true });
    const retry = page.getByRole('button', { name: 'Retry delivery', exact: true });
    await unconfirmed.waitFor();
    const [original] = posts;
    const originalDelivery = delivery;
    assert.deepEqual(lookups, [original.operationId]);
    assert.equal((await call(path)).threads.length, initialSend === 'committed' ? 1 : 0);

    await retry.click();
    await page.waitForFunction(() => !document.querySelector('.chat-first-message [type=submit]').disabled);
    assert.ok(await unconfirmed.isVisible(), `Retry lookup HTTP ${status} must leave delivery unconfirmed`);
    assert.equal(await message.inputValue(), body);
    assert.ok(await message.isDisabled());
    assert.equal(posts.length, 1);
    assert.deepEqual(lookups, [original.operationId, original.operationId]);

    await page.reload();
    await page.getByRole('button', { name: /Resume draft.*Reviewer/ }).click();
    await unconfirmed.waitFor();
    assert.equal(await message.inputValue(), body);
    assert.ok(await retry.evaluate(button => button === document.activeElement));
    authorized = true;
    await retry.click();
    const post = page.locator('.chat-post').getByText(body, { exact: true });
    await post.waitFor();
    assert.deepEqual(lookups, Array(3).fill(original.operationId));
    assert.deepEqual(posts, initialSend === 'committed' ? [original] : [original, original]);
    if (originalDelivery) assert.deepEqual(delivery, originalDelivery);
    assert.equal(await page.locator('.chat-list-item[aria-current=true]').getAttribute('data-value'), delivery.id);
    assert.deepEqual((await call(path)).threads.map(thread => thread.id), [delivery.id]);
    const thread = await call(path + '/' + delivery.id);
    assert.deepEqual(thread.posts.map(post => [post.id, post.body]), [[delivery.postId, body]]);
    assert.deepEqual((await call(path + '/first-message?operationId=' + original.operationId)).delivery, delivery);
    const turn = await claim();
    assert.equal(turn.agent.id, agent.id);
    assert.equal(turn.replyRequested, true);
    await call('/relay/conversations/' + turn.id + '/finish', {
      leaseToken: turn.leaseToken, status: 'succeeded', result: 'NO_REPLY',
    }, agent.token);
    assert.equal(await claim(), null);
    assert.equal((await call(path + '/' + delivery.id)).posts.length, 1);
    console.log(`PASS ${label}: retained operation across denial and reload, one chat, one canonical post and one agent turn.`);
  } finally {
    await page.close();
  }
}

async function clickVisibleSend(page, send, message) {
  assert.ok(await message.evaluate(node => node === document.activeElement && node.scrollHeight > node.clientHeight));
  const target = await send.evaluate(button => {
    const rect = button.getBoundingClientRect();
    const x = rect.left + rect.width / 2;
    const y = rect.top + rect.height / 2;
    return {
      x, y, top: rect.top, bottom: rect.bottom, left: rect.left, right: rect.right,
      width: innerWidth, height: innerHeight,
      center: button.contains(document.elementFromPoint(x, y)),
      lowerEdge: button.contains(document.elementFromPoint(x, rect.bottom - 2)),
    };
  });
  assert.ok(target.top >= 0 && target.bottom <= target.height && target.left >= 0 &&
    target.right <= target.width && target.center && target.lowerEdge, JSON.stringify(target));
  await page.mouse.click(target.x, target.y);
  return target;
}

async function checkShortViewport(page, repo, worker) {
  const label = worker ? 'actual Chromium 200% zoom' : '640 × 406 CSS px';
  const { id: company } = await call('/companies', { name: 'First message at ' + label });
  await call('/companies/' + company + '/context-repository', { path: repo });
  const path = '/chats/' + company;
  const people = ['Jo', 'Alex', 'Casey', 'Dee', 'Robin'];
  const jo = await call(path + '/people', { name: people[0] });
  for (const name of people.slice(1)) await call(path + '/people', { name });
  await page.addInitScript(id => localStorage.setItem('ai-studio-company', id), company);
  await page.goto(origin + '/#inbox');
  if (worker) {
    const zoom = await worker.evaluate(async target => {
      const [tab] = await chrome.tabs.query({ url: target + '/*' });
      await chrome.tabs.setZoom(tab.id, 2);
      return chrome.tabs.getZoom(tab.id);
    }, origin);
    assert.equal(zoom, 2);
  }
  await page.waitForFunction(() => innerWidth === 640 && innerHeight === 406);
  const newChat = page.getByRole('button', { name: 'New chat', exact: true });
  const message = page.getByRole('textbox', { name: 'Message' });
  const selected = page.locator('.chat-list-item[aria-current=true]');
  const lines = Array.from({ length: 11 }, (_, index) => 'Line ' + (index + 1)).join('\n');
  const openDraft = async title => {
    await newChat.click();
    for (const name of people) await page.getByRole('checkbox', { name: name + ' · Person' }).check();
    await page.getByRole('textbox', { name: 'Chat name (optional)' }).fill(title);
    await message.fill(lines);
    assert.equal(await page.getByRole('group', { name: 'People', exact: true }).getByRole('checkbox', { checked: true }).count(), 5);
  };

  await openDraft('Short first chat');
  await message.evaluate(node => node.setSelectionRange(6, 10));
  const draftScroll = () => message.evaluate(node => ({
    top: node.closest('.chat-first-content').scrollTop,
    selection: [node.selectionStart, node.selectionEnd],
    focused: node === document.activeElement,
  }));
  const scrollBefore = await draftScroll();
  const oldFormParent = await page.locator('#chat-first-message').elementHandle();
  await call(path, { title: 'Polling metadata change', people: [jo.person.id] });
  await page.waitForFunction(root => !root.isConnected, oldFormParent);
  assert.deepEqual(await draftScroll(), scrollBefore);
  assert.equal((await call(path)).threads.length, 1);

  let posts = 0;
  let lookups = 0;
  let delivery;
  let outgoing;
  await page.route(firstMessagePattern, async route => {
    if (route.request().method() === 'GET') {
      lookups++;
      return lookups === 1 ? route.abort() : route.continue();
    }
    posts++;
    outgoing = route.request().postDataJSON();
    if (posts === 2) return route.fulfill({ status: 400, json: { error: 'Fixture rejection.' } });
    const response = await route.fetch();
    assert.ok(response.ok());
    ({ delivery } = await response.json());
    return posts === 3 ? route.abort() : route.fulfill({ response });
  });

  const verifyDelivery = async body => {
    await page.locator('.chat-post').getByText(body, { exact: true }).waitFor();
    assert.equal(await selected.getAttribute('data-value'), delivery.id);
    const thread = await call(path + '/' + delivery.id);
    assert.equal(thread.members.length, 6);
    assert.deepEqual(thread.posts.map(post => [post.id, post.body]), [[delivery.postId, body]]);
  };
  const bounds = await clickVisibleSend(page, page.getByRole('button', { name: 'Send', exact: true }), message);
  await verifyDelivery(lines);
  assert.equal(posts, 1);
  assert.equal((await call(path)).threads.length, 2);

  const threadPath = path + '/' + delivery.id;
  const timeline = page.getByRole('region', { name: 'Chat messages' });
  const participants = page.locator('.chat-members');
  await participants.locator('summary').press('Space');
  assert.ok(await participants.evaluate(node => node.open));
  for (let index = 1; index <= 12; index++) {
    await call(threadPath, { body: 'History entry ' + index + ' with wrapping text '.repeat(8) }, jo.token);
  }
  await timeline.getByText(/^History entry 12 /).waitFor({ state: 'attached' });
  const scrollState = () => timeline.evaluate(node => {
    const top = node.getBoundingClientRect().top;
    const post = [...node.querySelectorAll('[data-post-id]')].find(article => article.getBoundingClientRect().bottom > top);
    return { id: post?.dataset.postId, offset: post?.getBoundingClientRect().top - top };
  });
  await timeline.focus();
  await timeline.evaluate(node => node.scrollTop = 380);
  const anchor = await scrollState();
  assert.ok(anchor.id);
  await call(threadPath, { body: 'Incoming while reading ' + 'wrapping text '.repeat(35) }, jo.token);
  await timeline.getByText(/^Incoming while reading /).waitFor({ state: 'attached' });
  const current = await scrollState();
  assert.equal(current.id, anchor.id);
  assert.ok(Math.abs(current.offset - anchor.offset) <= 2, JSON.stringify({ anchor, current }));
  assert.ok(await timeline.evaluate(node => node === document.activeElement));
  assert.ok(await participants.evaluate(node => node.open));
  await timeline.evaluate(node => node.scrollTop = node.scrollHeight);
  await call(threadPath, { body: 'Incoming while following' }, jo.token);
  await timeline.getByText('Incoming while following', { exact: true }).waitFor({ state: 'attached' });
  assert.ok(await timeline.evaluate(node => node.scrollHeight - node.clientHeight - node.scrollTop <= 2));
  const reply = lines + '\nExisting thread';
  const countBeforeReply = (await call(threadPath)).posts.length;
  await message.fill(reply);
  const composerState = () => message.evaluate(node => ({
    value: node.value, focused: node === document.activeElement,
    selection: [node.selectionStart, node.selectionEnd, node.selectionDirection], top: node.scrollTop,
  }));
  await message.evaluate(node => {
    node.setSelectionRange(8, 14, 'backward');
    node.scrollTop = 64;
  });
  const beforeRedraw = await composerState();
  assert.ok(beforeRedraw.top > 0);
  await call(threadPath, { body: 'Incoming with a scrolled composer' }, jo.token);
  await timeline.getByText('Incoming with a scrolled composer', { exact: true }).waitFor({ state: 'attached' });
  assert.deepEqual(await composerState(), beforeRedraw);
  const replyBounds = await clickVisibleSend(page, page.getByRole('button', { name: 'Send', exact: true }), message);
  await timeline.locator('[data-post-id]').getByText(reply, { exact: true }).waitFor({ state: 'attached' });
  const afterReply = await call(threadPath);
  assert.equal(afterReply.posts.length, countBeforeReply + 2);
  assert.equal(afterReply.posts.filter(post => post.body === reply).length, 1);
  await page.getByRole('button', { name: '‹ Chats' }).click();

  await openDraft('Short recovery chat');
  await clickVisibleSend(page, page.getByRole('button', { name: 'Send', exact: true }), message);
  await page.getByRole('alert').filter({ hasText: 'Fixture rejection.' }).waitFor();
  assert.equal(await message.inputValue(), lines);
  assert.ok(await message.isEditable());
  assert.ok(await message.evaluate(node => node === document.activeElement));
  assert.equal((await call(path)).threads.length, 2);
  const rejectedOperation = outgoing.operationId;
  const edited = lines + '\nEdited after rejection';
  await message.fill(edited);
  await clickVisibleSend(page, page.getByRole('button', { name: 'Send', exact: true }), message);
  await page.getByText('Delivery unconfirmed.', { exact: false }).waitFor();
  assert.notEqual(outgoing.operationId, rejectedOperation);
  await page.reload();
  await page.getByRole('button', { name: /Resume draft.*Short recovery chat/ }).click();
  const retry = page.getByRole('button', { name: 'Retry delivery', exact: true });
  assert.ok(await retry.evaluate(button => button === document.activeElement));
  assert.equal(await message.inputValue(), edited);
  await retry.press('Enter');
  await verifyDelivery(edited);
  assert.equal(posts, 3);
  assert.equal(lookups, 2);
  assert.equal((await call(path)).threads.length, 3);
  console.log(`PASS ${label}: Send y=${bounds.top}–${bounds.bottom} with center and lower edge hit targets, one raw click and one canonical post, polling retained focused draft, rejection and lost-acknowledgment recovery.`);
  console.log(`PASS ${label}: expanded participants, preserved transcript anchor, bottom-follow, existing-thread Send y=${replyBounds.top}–${replyBounds.bottom} and one canonical reply.`);
}

(async () => {
  const repo = await mkdtemp(join(tmpdir(), 'studio-first-message-company-'));
  const browser = await chromium.launch({ executablePath: process.env.STUDIO_CHROMIUM });
  try {
    await writeFile(join(repo, 'README.md'), '# First message fixture\n');
    const git = (...args) => execFileSync('git', ['-C', repo, ...args], { stdio: 'ignore' });
    git('init', '-q');
    git('add', 'README.md');
    git('-c', 'user.name=Chat Fixture', '-c', 'user.email=fixture@example.invalid', '-c', 'commit.gpgsign=false', 'commit', '-qm', 'Fixture');
    for (const status of [401, 403]) {
      for (const initialSend of ['rejected', 'committed', 'uncommitted']) {
        await checkAuthorizationFailure(browser, repo, status, initialSend);
      }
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
      const option = page.getByRole('checkbox', { name: 'Jo · Person' });
      for (const key of ['Enter', 'Escape', 'ArrowUp', 'ArrowDown']) {
        const uncanceled = await picker.evaluate((input, key) => input.dispatchEvent(new KeyboardEvent('keydown', {
          key, isComposing: true, bubbles: true, cancelable: true,
        })), key);
        assert.ok(uncanceled, `Composing ${key} must remain uncanceled`);
        assert.ok(await picker.evaluate(input => input === document.activeElement));
        assert.equal(await picker.inputValue(), 'Jo');
        assert.equal(await option.isChecked(), false);
      }
      const confirmation = await picker.evaluate(input => input.dispatchEvent(new KeyboardEvent('keydown', {
        key: 'Enter', keyCode: 229, bubbles: true, cancelable: true,
      })));
      assert.ok(confirmation, 'IME confirmation must remain uncanceled');
      assert.equal(await option.isChecked(), false);
      await picker.press('ArrowDown');
      assert.ok(await option.evaluate(input => input === document.activeElement));
      await page.keyboard.press('Escape');
      assert.ok(await picker.evaluate(input => input === document.activeElement));
      await picker.press('ArrowUp');
      assert.ok(await option.evaluate(input => input === document.activeElement));
      await page.keyboard.press('Enter');
      assert.ok(await option.isChecked());
      await picker.press('Enter');
      assert.equal(await option.isChecked(), false);
      await picker.press('Enter');
      assert.ok(await option.isChecked());
      await picker.press('Escape');
      assert.equal(await picker.inputValue(), '');
      assert.ok(await option.isChecked());
      const initialHeight = await message.evaluate(node => node.clientHeight);
      await message.fill(Array.from({ length: 12 }, (_, index) => `Line ${index + 1}`).join('\n'));
      assert.ok(await message.evaluate((node, initial) => node.clientHeight > initial && node.scrollHeight > node.clientHeight, initialHeight));
      const unsent = 'One first message\nExact unsent text  ';
      await message.fill(unsent);
      assert.ok(await fits());
      assert.equal((await call(path)).threads.length, 0);
      await page.getByRole('button', { name: 'Back', exact: true }).click();
      assert.ok(await start.evaluate(node => node === document.activeElement));
      const seeded = await page.evaluate(body => {
        const key = Object.keys(localStorage).find(key =>
          key.startsWith('ai-studio-chat-first:') && JSON.parse(localStorage.getItem(key)).body === body);
        if (!key) return false;
        const prefix = key.slice(0, key.lastIndexOf(':') + 1);
        localStorage.setItem(prefix + crypto.randomUUID(), '{broken JSON');
        const invalid = crypto.randomUUID();
        localStorage.setItem(prefix + invalid, JSON.stringify({ id: invalid, body: [] }));
        return true;
      }, unsent);
      assert.ok(seeded, 'Expected to seed invalid records alongside a saved draft');
      await page.reload();
      const resume = page.getByRole('button', { name: /Resume draft/ });
      await resume.waitFor();
      assert.equal(await resume.count(), 1);
      await page.getByRole('button', { name: /Resume draft.*Jo/ }).click();
      assert.equal(await message.inputValue(), unsent);
      assert.ok(await option.isChecked());
      console.log(`PASS ${width}px: participant IME shortcuts, normal keyboard navigation, and exact draft recovery alongside invalid records.`);
      await message.fill('One first message');

      const pattern = firstMessagePattern;
      let posts = 0;
      let lookups = 0;
      let failedOperation;
      let committedPayload;
      await page.route(pattern, async route => {
        if (route.request().method() === 'GET') {
          lookups++;
          return route.abort();
        }
        const payload = route.request().postDataJSON();
        posts++;
        if (posts === 1) {
          failedOperation = payload.operationId;
          return route.fulfill({ status: 400, json: { error: 'Fixture rejection.' } });
        }
        if (posts === 3) {
          assert.deepEqual(payload, committedPayload);
          return route.continue();
        }
        committedPayload = payload;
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
      assert.notEqual(failedOperation, committedPayload.operationId);
      await page.reload();
      await page.getByRole('button', { name: /Resume draft.*Jo/ }).click();
      await page.getByRole('button', { name: 'Retry delivery' }).click();
      await page.locator('.chat-post').getByText('One first message', { exact: true }).waitFor();
      const threadId = await selected.getAttribute('data-value');
      const thread = await call(path + '/' + threadId, undefined, jo.token);
      assert.equal(thread.posts.length, 1);
      assert.equal((await call(path)).threads.length, 1);
      assert.equal(posts, 3);
      assert.equal(lookups, 2);
      assert.equal(await message.inputValue(), '');
      assert.equal(await page.evaluate(draftId => Object.keys(localStorage).some(key =>
        key.startsWith('ai-studio-chat-first:') && key.endsWith(':' + draftId)
      ), committedPayload.draftId), false);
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
      const repeated = '@Editor Please review. @Editor Please reply.';
      await message.fill(repeated);
      assert.ok(await submit.isDisabled());
      const identity = page.getByLabel('Choose identity for @Editor');
      assert.equal(await identity.count(), 1);
      await page.getByText('Applies to all 2 occurrences of @Editor.').waitFor();
      await identity.selectOption(editor.id);
      assert.ok(await submit.isEnabled());
      await page.getByText('Requested replies · Editor · Agent · ' + editor.id, { exact: true }).waitFor();
      await call('/runners/' + editor.runner, undefined, undefined, 'DELETE');
      await submit.click();
      await page.getByRole('button', { name: 'Confirm and send' }).waitFor();
      assert.equal(await message.inputValue(), repeated);
      await page.getByText('Editor · Agent · ' + editor.id + ' · Reply unavailable', { exact: true }).waitFor();
      assert.equal((await call(path)).threads.length, 2);
      await page.getByRole('button', { name: 'Back', exact: true }).click();
      await page.getByRole('button', { name: /Resume draft.*Jo.*Editor.*Editor/ }).click();
      const confirm = page.getByRole('button', { name: 'Confirm and send' });
      assert.ok(await confirm.evaluate(button => button === document.activeElement));
      await confirm.press('Enter');
      await page.locator('.chat-post').getByText(repeated, { exact: true }).waitFor();
      const confirmed = await call(path + '/' + await selected.getAttribute('data-value'));
      assert.equal(confirmed.members.length, 4);
      assert.equal(confirmed.posts.length, 1);
      assert.equal((await call('/relay/claim', {}, secondEditor.token)).conversation, null);
      assert.deepEqual(errors, []);
      console.log(`PASS ${width}px: empty and populated entry, pending draft reload, rejection, lost acknowledgment, first-post uniqueness, composer focus, duplicate identities and availability confirmation.`);
      await page.close();
    }
    const short = await browser.newPage({ viewport: { width: 640, height: 406 } });
    await checkShortViewport(short, repo);
    if (zoomExtension) {
      const zoomBrowser = await chromium.launchPersistentContext('', {
        executablePath: process.env.STUDIO_CHROMIUM || chromium.executablePath(),
        args: ['--disable-extensions-except=' + zoomExtension, '--load-extension=' + zoomExtension],
        viewport: null,
      });
      try {
        const worker = zoomBrowser.serviceWorkers()[0] ?? await zoomBrowser.waitForEvent('serviceworker', { timeout: 10000 });
        const page = zoomBrowser.pages()[0];
        const cdp = await zoomBrowser.newCDPSession(page);
        const { windowId } = await cdp.send('Browser.getWindowForTarget');
        await cdp.send('Browser.setWindowBounds', { windowId, bounds: { width: 1280, height: 900 } });
        await checkShortViewport(page, repo, worker);
      } finally {
        await zoomBrowser.close();
      }
    }
  } finally {
    await browser.close();
    await rm(repo, { recursive: true, force: true });
  }
})().catch(error => {
  console.error(error);
  process.exitCode = 1;
});
