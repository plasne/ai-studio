const assert = require('node:assert/strict');
const { execFileSync, spawn } = require('node:child_process');
const { once } = require('node:events');
const { mkdtemp, rm, writeFile } = require('node:fs/promises');
const { tmpdir } = require('node:os');
const { join } = require('node:path');
const { crc32 } = require('node:zlib');
const { chromium } = require('playwright');

const origin = process.env.STUDIO_ORIGIN;
const admin = process.env.STUDIO_TEST_TOKEN;
const png = 'iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAIAAAD91JpzAAAAFklEQVR42mP8L6fFwMDAxMDAwMDAAAAQUwFLqODtdgAAAABJRU5ErkJggg==';
const webp = 'UklGRjwAAABXRUJQVlA4IDAAAADQAQCdASoCAAIAAUAmJaACdLoB+AADsAD+7nZ//izkYjs83/5aF8tC+Whf8rQAAAA=';

const jpeg = '/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDAsLDBkSEw8UHRofHh0aHBwgJC4nICIsIxwcKDcpLDAxNDQ0Hyc5PTgyPC4zNDL/2wBDAQkJCQwLDBgNDRgyIRwhMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjL/wAARCAACAAIDASIAAhEBAxEB/8QAFQABAQAAAAAAAAAAAAAAAAAAAAX/xAAUEAEAAAAAAAAAAAAAAAAAAAAA/8QAFQEBAQAAAAAAAAAAAAAAAAAABQf/xAAUEQEAAAAAAAAAAAAAAAAAAAAA/9oADAMBAAIRAxEAPwCEADWR/9k=';

function boundaryFixture(name, mimeType, encoded) {
  const image = Buffer.from(encoded, 'base64');
  const limit = 10_000_000;
  const room = limit - image.length;
  let buffer;
  if (mimeType === 'image/png') {
    const chunk = Buffer.alloc(room, 255);
    chunk.writeUInt32BE(room - 12, 0);
    chunk.write('stUd', 4);
    chunk.writeUInt32BE(crc32(chunk.subarray(4, room - 4)), room - 4);
    buffer = Buffer.concat([image.subarray(0, -12), chunk, image.subarray(-12)]);
  } else if (mimeType === 'image/webp') {
    const chunk = Buffer.alloc(room, 255);
    chunk.write('JUNK');
    chunk.writeUInt32LE(room - 8, 4);
    image.writeUInt32LE(limit - 8, 4);
    buffer = Buffer.concat([image, chunk]);
  } else {
    const segments = [];
    for (let remaining = room; remaining;) {
      let size = Math.min(remaining, 65537);
      if (remaining - size > 0 && remaining - size < 4) size -= 4;
      const segment = Buffer.alloc(size, 255);
      segment[1] = 239;
      segment.writeUInt16BE(size - 2, 2);
      segments.push(segment);
      remaining -= size;
    }
    buffer = Buffer.concat([image.subarray(0, 2), ...segments, image.subarray(2)]);
  }
  assert.equal(buffer.length, limit);
  return { name, mimeType, buffer };
}

async function api(path, body, token = admin) {
  const response = await fetch(origin + '/api' + path, {
    method: body ? 'POST' : 'GET',
    headers: { Authorization: 'Bearer ' + token, 'Content-Type': 'application/json' },
    body: body ? JSON.stringify(body) : undefined,
  });
  const data = await response.json();
  assert.ok(response.ok, `${path}: ${response.status} ${data.error ?? ''}`);
  return data;
}

(async () => {
  const repo = await mkdtemp(join(tmpdir(), 'studio-image-company-'));
  const browser = await chromium.launch({ executablePath: process.env.STUDIO_CHROMIUM });
  let relay;
  try {
    await writeFile(join(repo, 'README.md'), '# Synthetic image verification\n');
    const git = (...args) => execFileSync('git', ['-C', repo, ...args], { stdio: 'ignore' });
    git('init', '-q');
    git('add', 'README.md');
    git('-c', 'user.name=Fixture', '-c', 'user.email=fixture@example.invalid', '-c', 'commit.gpgsign=false', 'commit', '-qm', 'Fixture');

    for (const width of [1280, 390]) {
      const { id: company } = await api('/companies', { name: `Image chat ${width}` });
      const home = '/companies/' + company;
      const chats = '/chats/' + company;
      await api(home + '/context-repository', { path: repo });
      const person = await api(chats + '/people', { name: 'Image reader' });
      const native = await api(home + '/agents', { name: 'Image assistant', teamIds: [], roleIds: [] });
      const text = await api(home + '/agents', { name: 'Text assistant', teamIds: [], roleIds: [] });
      const runner = await api(home + '/runners', { name: 'Image test relay' });
      const live = width === 1280 && process.env.STUDIO_TEST_LIVE_CODEX === '1';
      const model = process.env.STUDIO_TEST_CODEX_MODEL || 'gpt-5.4';
      const entries = ['codex-text', 'codex-images'].map(accountId => ({ accountId, model, reservePercent: 0 }));
      const routing = { id: 'native', name: 'Image verification', security: 'restricted', entries };
      const accounts = [
        { id: 'codex-text', harness: 'codex', account: 'Text-capable Codex', nativeChatImages: false },
        { id: 'codex-images', harness: 'codex', account: 'Image-capable Codex', nativeChatImages: true },
        { id: 'text', harness: 'demo', account: 'Text-only verification' }
      ];
      if (live) {
        const config = join(repo, 'live-relay.json');
        await writeFile(config, JSON.stringify({ enableDemoProfile: true, profiles: accounts, routingProfiles: [routing] }));
        const env = { ...process.env, STUDIO_SERVER_URL: origin, STUDIO_LOCAL_PROFILES: config, AI_STUDIO_RELAY_TOKEN: runner.token };
        delete env.DATABASE_URL;
        relay = spawn('dotnet', [process.env.STUDIO_TEST_ASSEMBLY], { env, cwd: repo, stdio: ['ignore', 'ignore', 'inherit'] });
        const deadline = Date.now() + 30_000;
        while (true) {
          const advertised = (await api(home)).runners.find(candidate => candidate.id === runner.id)?.profiles ?? [];
          if (advertised.some(profile => profile.id === routing.id && profile.supportsConversation && profile.nativeChatImages)) break;
          assert.ok(relay.exitCode === null && Date.now() < deadline, 'Live relay did not advertise the image route.');
          await new Promise(resolve => setTimeout(resolve, 250));
        }
      } else {
        await api('/relay/heartbeat', { profiles: [...accounts, {
          id: routing.id, harness: 'routing', supportsConversation: true, nativeChatImages: true,
          choices: entries.map((entry, index) => ({ ...entry, harness: 'codex', account: accounts[index].account }))
        }], repositories: [] }, runner.token);
      }
      await api(home + '/agents/' + native.id + '/conversation', { runnerId: runner.id, profileId: routing.id });
      await api(home + '/agents/' + text.id + '/conversation', { runnerId: runner.id, profileId: 'text' });

      const page = await browser.newPage({ viewport: { width, height: 900 } });
      const errors = [];
      page.on('pageerror', error => errors.push(error.message));
      await page.addInitScript(({ token, company }) => {
        sessionStorage.setItem('ai-studio-token', token);
        localStorage.setItem('ai-studio-company', company);
      }, { token: admin, company });
      await page.goto(origin + '/#inbox');
      await page.getByRole('button', { name: 'New chat', exact: true }).click();
      await page.locator(`[name=people][value="${person.person.id}"]`).check();
      await page.locator(`[name=agents][value="${native.id}"]`).check();
      await page.locator(`[name=agents][value="${text.id}"]`).check();
      await page.locator(`[name=asks][value="${native.id}"]`).check();
      const submit = page.getByRole('button', { name: 'Send', exact: true });
      assert.equal(await submit.isDisabled(), true);
      const uploadPath = '**/api/chats/*/image-uploads';
      let failed = false;
      await page.route(uploadPath, route => {
        if (!failed && route.request().postDataJSON().action === 'append' && route.request().postDataJSON().fileName === 'picked.png') {
          failed = true;
          return route.fulfill({ status: 503, json: { error: 'Temporary upload failure.' } });
        }
        return route.continue();
      });
      const files = live ? [
        boundaryFixture('picked.png', 'image/png', png), boundaryFixture('picked.jpg', 'image/jpeg', jpeg),
        boundaryFixture('picked.webp', 'image/webp', webp), boundaryFixture('fourth.png', 'image/png', png)
      ] : [{ name: 'picked.png', mimeType: 'image/png', buffer: Buffer.from(png, 'base64') }];
      await page.getByLabel('Choose images').setInputFiles(files);
      await page.getByRole('button', { name: 'Retry upload picked.png' }).click();
      for (const file of files) await page.getByText(`${file.name} · Ready`, { exact: true }).waitFor();
      await page.reload();
      await page.getByRole('button', { name: /Resume draft.*Image reader/ }).click();
      for (const file of files) await page.getByText(`${file.name} · Ready`, { exact: true }).waitFor();
      assert.equal(await submit.isEnabled(), true);
      if (live)
        await page.getByRole('textbox', { name: 'Message' }).fill(
          'Count the attached image inputs and identify their common solid color in your first sentence. Then write 12 short numbered sentences describing the visible color and how each attachment appears. Give your answer directly without calling tools.');
      await submit.click();
      for (const file of files)
        await page.locator('.chat-post-image').getByRole('img', { name: file.name }).waitFor();
      const thread = (await api(chats)).threads[0].id;
      const delivered = (await api(chats + '/' + thread, undefined, person.token)).posts[0].images;
      assert.deepEqual(delivered.map(image => [image.fileName, image.byteCount]), files.map(file => [file.name, file.buffer.length]));
      if (live) {
        const answer = page.locator('.chat-post[data-post-id]').filter({ hasText: /(?:four|4).*red/i });
        await answer.waitFor({ timeout: 90_000 });
        const path = chats + '/' + thread;
        const detail = await api(path);
        const reply = detail.replySnapshots.find(item => item.state === 'completed');
        assert.ok(reply, 'Expected the attached turn to complete.');
        const replay = await api(path + '/replies/' + reply.turnId + '/events');
        const updates = replay.events.filter(event => event.state === 'responding');
        assert.ok(updates.length >= 2, 'Expected at least two public updates before the attached turn completed.');
        assert.equal(replay.snapshot.finalPostId, reply.finalPostId);
        assert.equal(detail.posts.filter(post => post.kind === 'agent').length, 1);
        console.log(`Codex image turn ${reply.turnId} published ${updates.length} public updates before canonical post ${reply.finalPostId}`);
        await page.reload();
        await page.locator(`button.chat-list-item[data-value="${thread}"]`).click();
        await answer.waitFor();
        assert.equal(await answer.count(), 1);
        console.log('PASS: live Codex received four selected 10 MB PNG, JPEG, WebP and PNG files and identified their color.');
      }
      const form = page.locator('#chat-composer');
      await form.locator('textarea').evaluate((element, image) => {
        const transfer = new DataTransfer();
        const bytes = Uint8Array.from(atob(image), c => c.charCodeAt(0));
        transfer.items.add(new File([bytes], 'pasted.png', { type: 'image/png' }));
        element.dispatchEvent(new ClipboardEvent('paste', { clipboardData: transfer, bubbles: true, cancelable: true }));
      }, png);
      await form.evaluate((element, image) => {
        const transfer = new DataTransfer();
        const bytes = Uint8Array.from(atob(image), c => c.charCodeAt(0));
        transfer.items.add(new File([bytes], 'dropped.webp', { type: 'image/webp' }));
        element.dispatchEvent(new DragEvent('drop', { dataTransfer: transfer, bubbles: true, cancelable: true }));
      }, webp);
      await form.getByText('pasted.png · Ready', { exact: true }).waitFor();
      await form.getByText('dropped.webp · Ready', { exact: true }).waitFor();
      await form.getByRole('button', { name: 'Remove pasted.png' }).click();
      await form.getByRole('checkbox', { name: 'Text assistant' }).check();
      await form.getByText('Text assistant can receive text only.', { exact: true }).waitFor();
      assert.equal(await submit.isDisabled(), true);
      await form.getByRole('textbox', { name: 'Message' }).fill('Text-only confirmation');
      await form.getByRole('button', { name: 'Send text only', exact: true }).click();
      await page.locator('.chat-post[data-post-id]').getByText('Text-only confirmation', { exact: true }).waitFor();
      assert.equal((await api(chats + '/' + thread)).posts.find(post => post.body === 'Text-only confirmation').images.length, 0);
      await form.getByLabel('Choose images').setInputFiles({ name: 'retry.png', mimeType: 'image/png', buffer: Buffer.from(png, 'base64') });
      await form.getByText('retry.png · Ready', { exact: true }).waitFor();
      await form.getByRole('textbox', { name: 'Message' }).fill('Retry in original chat');
      let attempts = 0;
      await page.route(`**/api/chats/${company}/${thread}`, async route => {
        if (route.request().method() !== 'POST') return route.continue();
        if (attempts++ === 0) return route.fulfill({ status: 422, json: { error: 'Injected send rejection.' } });
        await route.fetch();
        return route.abort();
      });
      await submit.click();
      const retry = form.getByRole('button', { name: 'Retry', exact: true });
      await retry.waitFor();
      assert.equal(await form.getByRole('textbox', { name: 'Message' }).inputValue(), 'Retry in original chat');
      await form.getByText('retry.png · Ready', { exact: true }).waitFor();
      await retry.click();
      await page.locator('.chat-post-image').getByRole('img', { name: 'retry.png' }).waitFor();
      const accepted = (await api(chats + '/' + thread)).posts.filter(post => post.body === 'Retry in original chat');
      assert.equal(accepted.length, 1);
      assert.equal(accepted[0].images[0].fileName, 'retry.png');
      assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);
      assert.deepEqual(errors, []);
      await page.close();
    }
    console.log('PASS: Chromium at 1280px and 390px verifies chooser, failed upload and retry, reload, paste, drop, remove, image-only and explicit text-only delivery.');
    if (process.env.STUDIO_TEST_LIVE_CODEX === '1') console.log('PASS: browser selection reached live Codex through Studio’s leased download.');
  } finally {
    if (relay?.exitCode === null) {
      const stopped = once(relay, 'exit');
      relay.kill();
      await stopped;
    }
    await browser.close();
    await rm(repo, { recursive: true, force: true });
  }
})().catch(error => { console.error(error); process.exitCode = 1; });
