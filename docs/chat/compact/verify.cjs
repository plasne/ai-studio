const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const { pathToFileURL } = require('node:url');
const { chromium } = require('playwright');

const output = process.argv[2] ?? path.join(__dirname, 'evidence');
const url = pathToFileURL(path.join(__dirname, 'index.html')).href;
const pixel = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a0uUAAAAASUVORK5CYII=', 'base64');

async function main() {
  await fs.mkdir(output, { recursive: true });
  const browser = await chromium.launch();
  const failures = [];
  const results = [];
  try {
    for (const viewport of [{width:1280,height:800}, {width:390,height:430}]) {
      const {width,height} = viewport;
      const page = await browser.newPage({ viewport, colorScheme:'light' });
      page.setDefaultTimeout(4000);
      page.on('pageerror', e => failures.push(e.message));
      const button = name => page.getByRole('button', {name, exact:true});
      const active = () => page.evaluate(() => document.activeElement.id);
      const visit = query => page.goto(`${url}?${query}`);
      const shot = name => page.screenshot({path:path.join(output, `${width}-${name}.png`)});
      const checks = [];
      await visit('focus');
      assert.equal(await active(), 'message');
      const dimensions = await page.evaluate(() => {
        const box = selector => {
          const {x,y,width,height} = document.querySelector(selector).getBoundingClientRect();
          return {x,y,width,height};
        };
        return { header:box('.toolbar'), composer:box('.composer'), transcript:box('.timeline'),
          attach:box('#attach'), send:box('#send'), documentHeight:document.documentElement.scrollHeight,
          documentWidth:document.documentElement.scrollWidth };
      });
      assert.equal(dimensions.documentHeight, height);
      assert.equal(dimensions.documentWidth, width);
      assert.ok(dimensions.transcript.height >= 240);
      for (const rect of [dimensions.attach, dimensions.send]) {
        assert.ok(rect.width >= 44 && rect.height >= 44);
        assert.ok(rect.x >= 0 && rect.x + rect.width <= width && rect.y + rect.height <= height);
      }
      await shot('idle');
      checks.push('Focused idle layout, reachable 44px attach/send, no document overflow');
      assert.equal(await page.locator('.post').count(), 3);
      assert.equal(await page.getByText('No reply', {exact:true}).count(), 0);
      assert.equal(await page.getByText('Routine worker output').count(), 0);
      assert.equal(await page.getByText(/Execution environment changed/).count(), 1);
      await button('Run R17').click();
      assert.match(await page.locator('dialog').innerText(), /Studio West[\s\S]*Codex[\s\S]*Unavailable/);
      await page.keyboard.press('Escape');
      await page.waitForFunction(() => document.activeElement.textContent === 'Run R17');
      await button('Run summary').click();
      assert.match(await page.locator('dialog').innerText(), /Studio East[\s\S]*Claude Code[\s\S]*Claude Sonnet 4.6/);
      if (width === 1280) await shot('run');
      await button('Done').click();
      checks.push('Quiet transcript, environment dedupe, historical reply binding, actual and unavailable fields');

      await button('Add people').click();
      const query = page.getByRole('combobox', {name:'Search people and agents'});
      assert.equal(await active(), 'query');
      assert.match(await page.locator('dialog').innerText(), /Already here: You, Mara Vale, Atlas/);
      await query.fill('quill');
      await query.press('ArrowDown');
      await query.press('Enter');
      assert.equal(await query.getAttribute('aria-activedescendant'), 'option-quill');
      assert.equal(await page.getByRole('option').getAttribute('aria-selected'), 'true');
      await query.press('Shift+Tab');
      assert.equal(await page.evaluate(() => document.activeElement.getAttribute('aria-label')), 'Remove Quill');
      await page.keyboard.press('Enter');
      assert.equal(await active(), 'query');
      assert.equal(await page.getByRole('option').getAttribute('aria-selected'), 'false');
      await query.press('Enter');
      if (width === 390) await shot('picker');
      await button('Add selected').click();
      await page.waitForFunction(() => document.activeElement.id === 'add');
      await button('Participants').click();
      assert.match(await page.locator('dialog').innerText(), /Quill · Agent/);
      await page.keyboard.press('Escape');
      if (width === 390) await button('Back to chats').click();
      await page.getByRole('button', {name:/Wayfinding signs/}).click();
      await button('Run summary').click();
      assert.match(await page.locator('dialog').innerText(), /Pending — not started/);
      await button('Done').click();
      if (width === 390) await button('Back to chats').click();
      await button('+ New chat').click();
      await query.fill('ivo');
      await query.press('ArrowDown');
      await query.press('Enter');
      await button('Use recipients').click();
      await page.waitForFunction(() => document.activeElement.id === 'add');
      await page.locator('#message').fill('Trailhead signage is ready.');
      await page.locator('#message').press('Enter');
      assert.equal(await page.locator('h1').innerText(), 'Ivo Reed');
      assert.equal(await page.locator('.post.mine').count(), 1);
      checks.push('Existing and new picker: keyboard filter/select/remove, focus return, participant list, create on send; pending run');

      await visit('case=switch');
      assert.equal(await page.getByText(/Execution environment changed/).count(), 0);
      await button('Run summary').click();
      await button('Simulate next execution').click();
      await button('↳ Execution environment changed · View run R18').click();
      assert.match(await page.locator('dialog').innerText(), /Studio East/);
      await button('Done').click();
      assert.equal(await page.getByText(/View run R18/).count(), 1);
      checks.push('Simulated observed environment switch adds one event and opens its run receipt');

      await visit('case=action');
      await button('Action required: review request').click();
      assert.match(await page.locator('dialog').innerText(), /Approval needed/);
      await button('Done').click();
      await button('Chat options').click();
      assert.equal(await button('View diagnostics').count(), 0);
      await visit('case=action&role=operator');
      await button('Chat options').click();
      await button('View diagnostics').click();
      assert.match(await page.locator('dialog').innerText(), /operator preview/);
      checks.push('Action-required disclosure and separate authorized diagnostics preview');

      await visit('case=hide-fail');
      await page.locator('#message').fill('Keep this draft');
      const openHide = async () => { await button('Chat options').click(); await button('Hide for me').click(); };
      await openHide();
      assert.equal(await active(), 'cancel-hide');
      await page.keyboard.press('Escape');
      await page.waitForFunction(() => document.activeElement.id === 'more');
      assert.equal(await page.locator('#message').inputValue(), 'Keep this draft');
      await openHide();
      await button('Hide for me').click();
      assert.match(await page.locator('#hide-error').innerText(), /draft is still here/);
      if (width === 1280) await shot('hide-failure');
      await button('Retry hide').click();
      await page.waitForFunction(() => document.activeElement.id === 'thread-signs');
      assert.equal(await page.locator('#thread-field').count(), 0);
      if (width === 390) assert.equal(await page.locator('aside').isVisible(), true);
      await visit('case=empty');
      await openHide();
      await button('Hide for me').click();
      await page.waitForFunction(() => document.activeElement.id === 'new');
      assert.equal(await page.getByText('No chats in your list.').isVisible(), true);
      await visit('case=hide-race');
      await page.locator('#message').fill('Race draft');
      await openHide();
      await button('Hide for me').click();
      assert.equal(await page.locator('#message').inputValue(), 'Race draft');
      assert.match(await page.locator('#notice').innerText(), /new message kept this chat/);
      checks.push('Personal hide Escape/focus, failure and retry, successor and last-chat empty state, newer-message draft protection');

      await visit('case=send-fail');
      await page.locator('#file').setInputFiles({name:'sample.png', mimeType:'image/png', buffer:pixel});
      await button('Remove sample.png').waitFor();
      await page.locator('#message').fill('A draft with a photo');
      await page.locator('#message').press('Shift+Enter');
      await page.locator('#message').press('End');
      assert.equal(await page.locator('#message').inputValue(), 'A draft with a photo\n');
      await page.reload();
      assert.equal(await page.locator('#message').inputValue(), 'A draft with a photo\n');
      await button('Remove sample.png').waitFor();
      await page.locator('#message').evaluate(el => el.dispatchEvent(new KeyboardEvent('keydown', {key:'Enter', bubbles:true, isComposing:true})));
      assert.equal(await page.locator('.post.mine').count(), 1);
      await page.getByRole('button', {name:/Delivery options/}).click();
      await page.locator('#ask').selectOption('atlas');
      await button('Done').click();
      await button('Send message').click();
      assert.match(await page.locator('#send-error').innerText(), /was not sent/);
      await button('Remove sample.png').waitFor();
      await button('Send message').click();
      await page.getByText('I can turn those notes into', {exact:true}).waitFor();
      await button('Stop reply').click();
      assert.equal(await page.getByText('I can turn those notes into', {exact:true}).count(), 1);
      await button('Retry reply').click();
      await page.getByText('I can turn those notes into a one-page field checklist.').waitFor({timeout:8000});
      assert.equal(await page.locator('.post.mine').count(), 2);
      assert.equal(await page.getByRole('img', {name:'sample.png'}).count(), 1);
      checks.push('Draft text and image restore on reload, Shift+Enter and synthetic IME guard, send rejection/retry once, reply stop/partial/retry without repost');
      results.push({viewport,dimensions,checks});
      await page.close();
    }
    assert.deepEqual(failures, []);
    await fs.writeFile(path.join(output, 'results.json'), `${JSON.stringify({chromium:browser.version(),results},null,2)}\n`);
  } finally { await browser.close(); }
}
main().catch(error => { console.error(error); process.exitCode = 1; });
