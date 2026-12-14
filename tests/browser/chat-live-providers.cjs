// Run against an isolated served build with the configured live runner profiles loaded.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { execFileSync } = require('node:child_process');
const { chromium } = require('playwright');

const origin = process.env.STUDIO_TEST_ORIGIN;
const token = fs.readFileSync(process.env.STUDIO_TEST_ADMIN_TOKEN_FILE, 'utf8').trim();
const profiles = process.env.STUDIO_TEST_CHAT_PROFILES?.split(',') ?? [];
assert(origin, 'Supply the isolated server origin.');

async function api(path, body, credential = token) {
  const response = await fetch(origin + '/api' + path, {
    method: body ? 'POST' : 'GET',
    headers: { Authorization: `Bearer ${credential}`, 'Content-Type': 'application/json' },
    body: body ? JSON.stringify(body) : undefined,
  });
  const result = await response.json();
  assert(response.ok, `${path}: HTTP ${response.status} ${result.error ?? ''}`);
  return result;
}

async function waitFor(check, label, timeout = 240_000) {
  const until = Date.now() + timeout;
  while (Date.now() < until) {
    const result = await check();
    if (result) return result;
    await new Promise(resolve => setTimeout(resolve, 125));
  }
  assert.fail(label);
}

async function provision(company, profile, name, mode = 'incremental') {
  const companyPath = `/companies/${company}`;
  const runner = await waitFor(async () => (await api(companyPath)).runners
    .find(item => item.profiles.some(candidate => candidate.id === profile)),
  `${name}: selected profile not advertised`, 30_000);
  const route = runner.profiles.find(candidate => candidate.id === profile);
  assert.equal(route.supportsConversation, true);
  assert.equal(route.chatReplyMode, mode);
  assert.ok(route.choices.some(choice => runner.profiles.some(
    account => account.id === choice.accountId && account.chatReplyMode === mode
  )), `${name}: route has no ${mode} account`);
  return provisionOnRunner(company, runner, profile, name);
}

async function provisionOnRunner(company, runner, profile, name) {
  const companyPath = `/companies/${company}`;
  const chats = `/chats/${company}`;
  const { id: agent } = await api(companyPath + '/agents', { name, teamIds: [], roleIds: [] });
  await api(`${companyPath}/agents/${agent}/conversation`, { runnerId: runner.id, profileId: profile });
  const title = `${name} live provider ${Date.now()}`;
  const { id: thread } = await api(chats, { title, agents: [agent] });
  return { name, title, thread, path: `${chats}/${thread}` };
}

async function openChat(context, company, title) {
  await context.addInitScript(({ company, token }) => {
    localStorage.setItem('ai-studio-company', company);
    sessionStorage.setItem('ai-studio-token', token);
  }, { company, token });
  const page = await context.newPage();
  return {
    page,
    open: async () => {
      await page.goto(origin + '/#inbox');
      await page.getByRole('button', { name: new RegExp(title) }).click();
      await page.locator('#chat-draft').waitFor();
    },
  };
}

async function run(browser, target, company) {
  const { name, title, path, thread } = target;
  const context = await browser.newContext();
  try {
    const { page, open } = await openChat(context, company, title);
    await open();

    const send = async body => {
      await page.locator('#chat-draft').fill(body);
      await page.getByRole('button', { name: 'Send', exact: true }).click();
      const reply = await waitFor(async () => {
        const detail = await api(path);
        const prompt = detail.posts.find(post => post.body === body);
        return detail.replySnapshots.find(item => item.promptPostId === prompt?.id);
      }, `${name}: prompt did not route`);
      assert.equal(reply.threadId, thread);
      return reply;
    };
    const longPrompt = 'Write one final answer of 24 numbered short paragraphs explaining how tree rings record climate. Use only ordinary text. Do not narrate your progress or use any tools.';
    const reply = await send(longPrompt);
    const row = page.locator(`[data-chat-reply="${reply.turnId}"]`);
    const replay = `${path}/replies/${reply.turnId}/events`;
    const grow = async (element, turnId, previous = '') => waitFor(async () => {
      const text = await element.locator('p').textContent({ timeout: 150 }).catch(() => '');
      if (text.length > previous.length && text.startsWith(previous) &&
          await element.getByRole('status').textContent() === 'Responding') return text;
      const state = (await api(`${path}/replies/${turnId}/events`)).snapshot.state;
      assert(!['failed', 'completed', 'no_reply'].includes(state), `${name}: ${state} before the browser showed growing text`);
      return false;
    }, `${name}: no growing reply in the browser`);
    const first = await grow(row, reply.turnId);
    const second = await grow(row, reply.turnId, first);
    assert.equal(await row.count(), 1);
    assert.equal((await api(path)).posts.filter(post => post.kind === 'agent').length, 0);
    console.log(`${name} observed growing DOM ${first.length} -> ${second.length} characters before completion`);

    await context.setOffline(true);
    await row.getByRole('status').filter({ hasText: 'Reconnecting' }).waitFor();
    assert((await row.locator('p').textContent()).startsWith(second));
    await context.setOffline(false);

    const completed = await waitFor(async () => {
      const read = await api(replay);
      assert.notEqual(read.snapshot.state, 'failed', `${name}: completion failed`);
      return read.snapshot.state === 'completed' && read.snapshot;
    }, `${name}: did not complete`);
    const canonical = page.locator(`[data-chat-post="${completed.finalPostId}"]`);
    await canonical.waitFor();
    assert.equal(await canonical.count(), 1);
    assert.equal(await row.count(), 0);
    assert.equal((await api(path)).posts.filter(post => post.kind === 'agent').length, 1);
    await open();
    await canonical.waitFor();
    assert.equal(await canonical.count(), 1);
    assert.equal(completed.attempt, reply.attempt);
    console.log(`${name} turn ${reply.turnId} retained its partial offline, reconnected in place and rendered canonical post ${completed.finalPostId} once before and after reload`);

    const stopped = await send('Write a single final answer with 32 numbered paragraphs about planting fruit trees. Use ordinary text and do not use tools.');
    const stoppedRow = page.locator(`[data-chat-reply="${stopped.turnId}"]`);
    const stoppedReplay = `${path}/replies/${stopped.turnId}/events`;
    const partial = await grow(stoppedRow, stopped.turnId);
    await stoppedRow.getByRole('button', { name: 'Stop reply' }).click();
    await stoppedRow.getByRole('status').filter({ hasText: 'Canceled' }).waitFor();
    const canceled = (await api(stoppedReplay)).snapshot;
    assert.equal(canceled.state, 'canceled');
    assert(canceled.partialText.startsWith(partial));
    assert.equal(await stoppedRow.locator('p').textContent(), canceled.partialText);

    await stoppedRow.getByRole('button', { name: 'Retry reply' }).click();
    await waitFor(async () => (await api(stoppedReplay)).snapshot.attempt === canceled.attempt + 1,
      `${name}: retry did not increment attempt`);
    await context.setOffline(true);
    const recovered = await waitFor(async () => {
      const read = await api(stoppedReplay);
      assert.notEqual(read.snapshot.state, 'failed', `${name}: retry failed`);
      return read.snapshot.state === 'completed' && read.snapshot;
    }, `${name}: retry did not complete while browser was offline`);
    await context.setOffline(false);
    await open();
    const recoveredPost = page.locator(`[data-chat-post="${recovered.finalPostId}"]`);
    await recoveredPost.waitFor();
    assert.equal(await recoveredPost.count(), 1);
    assert.equal(await stoppedRow.count(), 0);
    const snapshot = await api(stoppedReplay);
    const repeat = await api(stoppedReplay + `?after=${snapshot.snapshot.sequence}`);
    assert.deepEqual(repeat.events, []);
    assert.equal(repeat.snapshot.finalPostId, recovered.finalPostId);
    assert.equal((await api(path)).posts.filter(post => post.kind === 'agent').length, 2);
    console.log(`${name} Stop retained ${canceled.partialText.length} characters, offline retry reached attempt ${recovered.attempt}, replay after sequence ${recovered.sequence} was empty, canonical DOM=1`);

    const toolReply = await send('Call the AI Studio chat_list tool now. Return the exact UUID of the only chat you can access, without a preamble. Use the ID from the tool.');
    const toolPost = await waitFor(async () => {
      const detail = await api(path);
      const snapshot = detail.replySnapshots.find(item => item.turnId === toolReply.turnId);
      assert.notEqual(snapshot.state, 'failed', `${name}: MCP turn failed`);
      return detail.posts.find(post => post.id === snapshot.finalPostId);
    }, `${name}: MCP turn did not finish`);
    assert(toolPost.body.includes(thread), `${name}: reply did not contain the thread ID supplied only by the tool`);
    await page.locator(`[data-chat-post="${toolPost.id}"]`).waitFor();
    console.log(`${name} returned the correct chat_list result in its originating conversation`);
  } finally {
    await context.close();
  }
}

async function verifyFinalOnly(browser, company, profile) {
  const target = await provision(company, profile, 'Codex compatibility', 'final_only');
  const context = await browser.newContext();
  try {
    const { page, open } = await openChat(context, company, target.title);
    await open();
    const notice = page.getByText(/shows replies only after completion/);
    await notice.waitFor();
    await page.getByRole('button', { name: 'New chat', exact: true }).click();
    const form = page.locator('#chat-first-message');
    await form.getByRole('checkbox', { name: /Codex compatibility/ }).check();
    await form.getByText(/shows replies only after completion/).waitFor();
    await form.getByRole('button', { name: 'Discard draft', exact: true }).click();
    await open();

    const body = 'Respond only with this sentence: My compatibility reply is complete.';
    await page.locator('#chat-draft').fill(body);
    await notice.waitFor();
    await page.getByRole('button', { name: 'Send', exact: true }).click();
    const completed = await waitFor(async () => {
      const detail = await api(target.path);
      const prompt = detail.posts.find(post => post.body === body);
      const reply = detail.replySnapshots.find(item => item.promptPostId === prompt?.id);
      assert.notEqual(reply?.state, 'failed', 'Compatibility reply failed.');
      return reply?.state === 'completed' && reply;
    }, 'No completed compatibility reply.');
    const replay = await api(`${target.path}/replies/${completed.turnId}/events`);
    assert.ok(!replay.events.some(event => event.state === 'responding'));
    const canonical = page.locator(`[data-chat-post="${completed.finalPostId}"]`);
    await canonical.waitFor();
    await open();
    await canonical.waitFor();
    assert.equal(await canonical.count(), 1);
    assert.equal((await api(target.path)).posts.filter(post => post.kind === 'agent').length, 1);
    console.log(`Codex compatibility disclosed before both Send paths, advertised final_only, and stored one canonical post ${completed.finalPostId} for turn ${completed.turnId} with zero public deltas`);
  } finally {
    await context.close();
  }
}

async function verifyAnnouncements(browser, company) {
  const { id: runner, token: runnerToken } = await api(`/companies/${company}/runners`, { name: 'Announcement fixture' });
  const relay = (path, body) => api('/relay' + path, body, runnerToken);
  const profile = 'announcement-fixture';
  await relay('/heartbeat', { profiles: [{ id: profile, harness: 'demo' }], repositories: [] });
  for (const width of [1280, 390]) {
    const target = await provisionOnRunner(company, { id: runner }, profile, `Announcement ${width}`);
    const context = await browser.newContext({ viewport: { width, height: 900 } });
    try {
      const { page, open } = await openChat(context, company, target.title);
      await context.addInitScript(() => {
        window.replyAnnouncements = [];
        new MutationObserver(records => {
          for (const record of records) {
            if (record.target.id === 'chat-reply-announcement') {
              for (const item of record.addedNodes) window.replyAnnouncements.push(item.textContent);
            }
          }
        }).observe(document, { childList: true, subtree: true });
      });
      await open();
      const status = page.locator('#chat-reply-announcement');
      assert.equal(await status.getAttribute('role'), 'status');
      assert.equal(await status.locator('xpath=ancestor::*[@aria-live="off"]').count(), 0);
      const prompt = `Announcement prompt ${width}`;
      await page.locator('#chat-draft').fill(prompt);
      await page.getByRole('button', { name: 'Send', exact: true }).click();
      const turn = await waitFor(async () => (await relay('/claim', {})).conversation, 'No controlled turn');
      const row = page.locator(`[data-chat-reply="${turn.id}"]`);
      const publish = (revision, text) => relay(`/conversations/${turn.id}/reply`, { leaseToken: turn.leaseToken, revision, text });
      await publish(1, 'First partial');
      await row.getByText('First partial', { exact: true }).waitFor();
      await publish(2, 'First partial plus growth');
      await row.getByText('First partial plus growth', { exact: true }).waitFor();
      await publish(2, 'First partial plus growth');
      assert.equal(await row.getAttribute('aria-live'), 'off');
      assert.deepEqual(await page.evaluate(() => window.replyAnnouncements), []);
      const answer = 'Canonical answer';
      await relay(`/conversations/${turn.id}/finish`, { leaseToken: turn.leaseToken, status: 'succeeded', result: answer });
      const post = page.getByRole('region', { name: 'Chat messages' }).getByText(answer, { exact: true });
      await post.waitFor();
      const expected = `Announcement ${width}: ${answer}`;
      assert.deepEqual(await page.evaluate(() => window.replyAnnouncements), [expected]);
      assert.equal(await post.count(), 1);
      assert.equal(await row.count(), 0);
      const back = page.locator('[data-action="chat-back"]');
      if (await back.isVisible()) await back.click();
      await page.locator('.chat-list-item[aria-current=true]').click();
      await post.waitFor();
      assert.deepEqual(await page.evaluate(() => window.replyAnnouncements), [expected]);
      await page.reload();
      await page.getByRole('button', { name: new RegExp(target.title) }).click();
      await post.waitFor();
      assert.deepEqual(await page.evaluate(() => window.replyAnnouncements), []);
      console.log(`${width}px: zero partial announcements, one canonical sender and message announcement, zero history announcements on reload`);
    } finally {
      await context.close();
    }
  }
}

async function verifyClaudeFallback(browser, company, profile) {
  const target = await provision(company, profile, 'Claude fallback');
  const context = await browser.newContext();
  try {
    const { page, open } = await openChat(context, company, target.title);
    await open();
    const answer = 'Claude fallback check complete.';
    const prompt = `Reply with exactly this sentence: ${answer} Do not use tools or call chat_send. Return the sentence as your final answer.`;
    await page.locator('#chat-draft').fill(prompt);
    await page.getByRole('button', { name: 'Send', exact: true }).click();
    const reply = await waitFor(async () => {
      const detail = await api(target.path);
      const promptPost = detail.posts.find(post => post.body === prompt);
      const snapshot = detail.replySnapshots.find(item => item.promptPostId === promptPost?.id);
      assert.notEqual(snapshot?.state, 'failed');
      return snapshot?.state === 'completed' && snapshot;
    }, 'Claude fallback did not complete');
    assert.equal(reply.attempt, 1);
    assert.ok(reply.finalPostId);
    const post = page.locator(`[data-chat-post="${reply.finalPostId}"]`);
    await post.getByText(answer, { exact: true }).waitFor();
    const replay = await api(`${target.path}/replies/${reply.turnId}/events`);
    assert.equal(replay.snapshot.finalPostId, reply.finalPostId);
    assert(!replay.events.some(event => /authenticate|bearer|weekly limit/i.test(event.text ?? '')));

    await page.reload();
    await page.getByRole('button', { name: new RegExp(target.title) }).click();
    await post.getByText(answer, { exact: true }).waitFor();
    assert.equal(await post.count(), 1);
    const agentPosts = (await api(target.path)).posts.filter(item => item.kind === 'agent');
    assert.deepEqual(agentPosts.map(item => item.id), [reply.finalPostId]);
    console.log(`${profile}: turn ${reply.turnId}, attempt ${reply.attempt}, canonical post ${reply.finalPostId} remained unique after reload. Match this turn to the relay account switch.`);
  } finally {
    await context.close();
  }
}

async function verifyOlderRetry(browser, company) {
  const companyPath = `/companies/${company}`;
  const { id: runner, token: runnerToken } = await api(companyPath + '/runners', { name: 'Browser replay fixture' });
  const profileId = 'browser-replay';
  const relay = (path, body) => api('/relay' + path, body, runnerToken);
  await relay('/heartbeat', { profiles: [{ id: profileId, harness: 'demo', account: 'Browser fixture' }], repositories: [] });
  const { id: agent } = await api(companyPath + '/agents', { name: 'Older replay fixture', teamIds: [], roleIds: [] });
  await api(`${companyPath}/agents/${agent}/conversation`, { runnerId: runner, profileId });
  const chats = `/chats/${company}`;
  const title = 'Older retry browser verification';
  const { id: thread } = await api(chats, { title, agents: [agent] });
  const threadPath = `${chats}/${thread}`;
  const claim = async () => (await relay('/claim', {})).conversation;
  const finish = (turn, status, result) => relay(`/conversations/${turn.id}/finish`, { leaseToken: turn.leaseToken, status, result });
  const create = async body => {
    await api(threadPath, { body });
    return claim();
  };
  const stop = turn => api(`${threadPath}/replies/${turn.id}/cancel`, { attempt: 2 });
  const completeTurn = await create('Original older prompt for success');
  await finish(completeTurn, 'failed');
  const canceledTurn = await create('Original older prompt for cancellation');
  await finish(canceledTurn, 'failed');
  for (let index = 0; index < 51; index++) {
    await finish(await create(`Newer prompt ${index}`), 'succeeded', 'NO_REPLY');
  }
  assert(!(await api(threadPath + '/replies')).replies.some(item => item.turnId === canceledTurn.id || item.turnId === completeTurn.id));

  const context = await browser.newContext();
  try {
    const { page, open } = await openChat(context, company, title);
    await open();
    await page.getByRole('button', { name: 'Earlier messages' }).click();
    const completedRow = page.locator(`[data-chat-reply="${completeTurn.id}"]`);
    const canceledRow = page.locator(`[data-chat-reply="${canceledTurn.id}"]`);
    await completedRow.getByRole('button', { name: 'Retry reply' }).click();
    const completedRetry = await waitFor(claim, "Older success retry was not queued");
    assert.equal(completedRetry.id, completeTurn.id);
    await completedRow.getByRole('status').filter({ hasText: 'Working' }).waitFor();
    await context.setOffline(true);
    await completedRow.getByRole('status').filter({ hasText: 'Interrupted · Reconnecting' }).waitFor();
    await finish(completedRetry, 'succeeded', 'Canonical older retry answer.');
    const completed = (await api(`${threadPath}/replies/${completedRetry.id}/events`)).snapshot;
    assert.equal(completed.attempt, 2);
    assert.equal(completed.state, 'completed');
    assert.ok(completed.finalPostId);
    assert.equal(await page.locator(`[data-chat-post="${completed.finalPostId}"]`).count(), 0);
    await context.setOffline(false);
    // Keep the chat open so polling has to reconcile the retry with the canonical post.
    const canonical = page.locator('[data-chat-post]').getByText('Canonical older retry answer.', { exact: true });
    await canonical.waitFor();
    assert.equal(await canonical.count(), 1);
    assert.equal(await page.locator(`[data-chat-post="${completed.finalPostId}"]`).count(), 1);
    assert.equal(await completedRow.count(), 0);
    assert.deepEqual((await api(threadPath)).posts.filter(post => post.kind === 'agent')
      .map(post => post.id), [completed.finalPostId]);

    const earlier = page.getByRole('button', { name: 'Earlier messages', exact: true });
    await waitFor(async () => await canceledRow.isVisible() || await earlier.isVisible(),
      'Older reply history did not restore');
    if (!await canceledRow.isVisible()) await earlier.click();
    await canceledRow.getByRole('button', { name: 'Retry reply' }).click();
    const canceledRetry = await waitFor(claim, "Older cancellation retry was not queued");
    assert.equal(canceledRetry.id, canceledTurn.id);
    await relay(`/conversations/${canceledRetry.id}/reply`, { leaseToken: canceledRetry.leaseToken, revision: 1, text: 'Retained older partial.' });
    await canceledRow.getByText('Retained older partial.').waitFor();
    await context.setOffline(true);
    await stop(canceledRetry);
    await context.setOffline(false);
    await open();
    await canceledRow.getByRole('button', { name: 'Retry reply' }).waitFor();
    assert.equal(await canceledRow.getAttribute('data-reply-attempt'), '2');
    assert.equal(await canceledRow.locator('p').textContent(), 'Retained older partial.');
    assert.equal(await canceledRow.getByRole('status').textContent(), 'Canceled');
    console.log(`Older retry ${completedRetry.id} recovered canonical post ${completed.finalPostId} exactly once in the open chat after reconnect. The canceled retry retained its partial and Retry after reopening.`);
  } finally {
    await context.close();
  }
}

(async () => {
  const { id: company } = await api('/companies', { name: 'Chat live provider verification' });
  const checkout = fs.mkdtempSync(path.join(os.tmpdir(), 'studio-chat-live-context-'));
  execFileSync('git', ['init', '-q', checkout]);
  execFileSync('git', ['-C', checkout, '-c', 'user.name=AI Studio Test', '-c', 'user.email=test@example.invalid',
    '-c', 'commit.gpgsign=false', '-c', 'core.hooksPath=/dev/null', 'commit', '-qm', 'Test context', '--allow-empty']);
  await api(`/companies/${company}/context-repository`, { path: checkout });
  const browser = await chromium.launch({ executablePath: process.env.STUDIO_TEST_CHROMIUM });
  try {
    if (process.argv.includes('--announcements')) {
      await verifyAnnouncements(browser, company);
      return;
    }
    if (process.argv.includes('--final-only')) {
      assert.equal(profiles.length, 1, 'Supply the explicitly configured completion-only Codex route.');
      await verifyFinalOnly(browser, company, profiles[0]);
      return;
    }
    if (process.argv.includes('--fallback')) {
      assert.equal(profiles.length, 1, 'Supply the Claude profile with a configured fallback.');
      await verifyClaudeFallback(browser, company, profiles[0]);
      return;
    }
    if (process.argv.includes('--older-retry')) {
      await verifyOlderRetry(browser, company);
      return;
    }
    assert.equal(profiles.length, 2, 'Supply the selected Codex,Claude profile IDs.');
    const targets = [await provision(company, profiles[0], 'Codex'), await provision(company, profiles[1], 'Claude')];
    const results = await Promise.allSettled(targets.map(target => run(browser, target, company)));
    for (const result of results) if (result.status === 'rejected') console.error(result.reason);
    if (results.some(result => result.status === 'rejected')) process.exitCode = 1;
  } finally {
    await browser.close();
  }
})().catch(error => { console.error(error); process.exitCode = 1; });
