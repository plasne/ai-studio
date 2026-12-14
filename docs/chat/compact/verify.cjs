const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const { createHash } = require('node:crypto');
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
      const heading = () => page.getByRole('dialog').getByRole('heading').innerText();
      const headerRun = page.locator('#run');
      const switchEvent = button('Quill: Moved to Studio East · View run R18');
      const checks = [];
      await visit('focus');
      assert.equal(await active(), 'message');
      const dimensions = await page.evaluate(() => {
        const box = selector => {
          const {x,y,width,height} = document.querySelector(selector).getBoundingClientRect();
          return {x,y,width,height};
        };
        return { header:box('.toolbar'), composer:box('.composer'), transcript:box('.timeline'), delivery:box('#delivery'),
          attach:box('#attach'), send:box('#send'), focused:document.activeElement.id, documentHeight:document.documentElement.scrollHeight,
          documentWidth:document.documentElement.scrollWidth };
      });
      assert.equal(dimensions.documentHeight, height);
      assert.equal(dimensions.documentWidth, width);
      if (width === 390) {
        assert.ok(dimensions.transcript.height > 241);
        assert.ok(dimensions.composer.height < 108);
        assert.ok(dimensions.delivery.y >= dimensions.attach.y && dimensions.delivery.y + dimensions.delivery.height <= dimensions.attach.y + dimensions.attach.height);
      }
      for (const [id, rect] of Object.entries({delivery:dimensions.delivery, attach:dimensions.attach, send:dimensions.send})) {
        assert.ok(rect.width >= 44 && rect.height >= 44);
        assert.ok(rect.x >= 0 && rect.y >= 0 && rect.x + rect.width <= width && rect.y + rect.height <= height);
        assert.equal(await page.evaluate(({id,x,y}) => document.elementFromPoint(x,y)?.closest('button')?.id,
          {id, x:rect.x + rect.width / 2, y:rect.y + rect.height / 2}), id);
      }
      await shot('idle');
      await page.keyboard.press('Tab');
      assert.equal(await active(), 'send');
      await page.keyboard.press('Shift+Tab');
      await page.keyboard.press('Shift+Tab');
      assert.equal(await active(), 'attach');
      const [chooser] = await Promise.all([page.waitForEvent('filechooser'), button('Attach images').click()]);
      assert.equal(chooser.isMultiple(), true);
      checks.push('Focused idle layout, compact transcript gain, 44px touch targets hit-test, keyboard reaches Send/Attach, Attach opens file chooser, no document overflow');
      assert.equal(await page.locator('.post').count(), 3);
      assert.equal(await page.getByText('No reply', {exact:true}).count(), 0);
      assert.equal(await page.getByText('Routine worker output').count(), 0);
      assert.equal(await page.locator('.event').count(), 1);
      assert.equal(await switchEvent.count(), 1);
      assert.match(await headerRun.innerText(), /Quill\s+Run R18/);
      assert.equal(await headerRun.getAttribute('aria-label'), 'Run summary: Quill · Run R18');
      assert.match(await button('Run R17').locator('xpath=ancestor::article').innerText(), /^Atlas/);
      assert.match(await button('Run R18').locator('xpath=ancestor::article').innerText(), /^Quill/);
      await button('Run R17').click();
      assert.equal(await heading(), 'Atlas · Run R17');
      assert.match(await page.locator('dialog').innerText(), /Studio West[\s\S]*Codex[\s\S]*Unavailable — not reported/);
      await shot('older-run');
      await page.keyboard.press('Escape');
      await page.waitForFunction(() => document.activeElement.textContent === 'Run R17');
      assert.match(await headerRun.innerText(), /Quill\s+Run R18/);
      await button('Run summary: Quill · Run R18').click();
      assert.equal(await heading(), 'Quill · Run R18');
      assert.match(await page.locator('dialog').innerText(), /Studio East[\s\S]*Claude Code[\s\S]*Claude Sonnet 4.6/);
      await shot('run');
      await button('Done').click();
      checks.push('Quiet transcript; two agents with Atlas R17 receipt independent of Quill R18 header; actual and unavailable fields');

      await button('Add people').click();
      const query = page.getByRole('combobox', {name:'Search people and agents'});
      const addSelected = button('Add selected');
      const boundary = page.locator('#history-boundary');
      assert.equal(await active(), 'query');
      assert.match(await page.locator('dialog').innerText(), /Already here: You, Mara Vale, Atlas, Quill/);
      assert.equal(await page.getByRole('option', {name:/Quill/}).count(), 0);
      const boundaryCopy = /New people and agents can’t access messages, attachments, or run details from before they join/;
      assert.match(await boundary.innerText(), boundaryCopy);
      assert.match(await addSelected.getAttribute('aria-describedby'), /\bhistory-boundary\b/);
      await query.fill('fern');
      await query.press('ArrowDown');
      await query.press('Enter');
      assert.equal(await query.getAttribute('aria-activedescendant'), 'option-fern');
      assert.equal(await page.getByRole('option').getAttribute('aria-selected'), 'true');
      assert.equal(await addSelected.isDisabled(), true);
      const disclosureBox = await boundary.boundingBox();
      const confirmationBox = await addSelected.boundingBox();
      assert.ok(disclosureBox.y >= 0 && disclosureBox.y + disclosureBox.height <= confirmationBox.y);
      const dialogBox = await page.getByRole('dialog').boundingBox();
      assert.ok(disclosureBox.y >= dialogBox.y && confirmationBox.y + confirmationBox.height <= dialogBox.y + dialogBox.height);
      await shot('picker');
      await query.press('Shift+Tab');
      assert.equal(await page.evaluate(() => document.activeElement.getAttribute('aria-label')), 'Remove Fern');
      await page.keyboard.press('Enter');
      assert.equal(await active(), 'query');
      assert.equal(await page.getByRole('option').getAttribute('aria-selected'), 'false');
      await page.keyboard.press('Escape');
      await page.waitForFunction(() => document.activeElement.id === 'add');

      await visit('case=add-preview');
      await button('Participants').click();
      assert.match(await page.locator('dialog').innerText(), /Quill · Agent/);
      await page.getByRole('dialog').getByRole('button', {name:'Add people', exact:true}).click();
      assert.match(await page.locator('#picker-gate').innerText(), /Simulation only/);
      await query.fill('ivo');
      await query.press('ArrowDown');
      await query.press('Enter');
      assert.match(await boundary.innerText(), boundaryCopy);
      assert.equal(await addSelected.isEnabled(), true);
      await addSelected.click();
      await page.waitForFunction(() => document.activeElement.id === 'participants');
      await button('Participants').click();
      assert.match(await page.locator('dialog').innerText(), /Ivo Reed · Person/);
      await page.keyboard.press('Escape');
      if (width === 390) await button('Back to chats').click();
      await page.getByRole('button', {name:/Wayfinding signs/}).click();
      await button('Run summary: Quill · Run R19').click();
      assert.equal(await heading(), 'Quill · Run R19');
      assert.match(await page.locator('dialog').innerText(), /Pending — not started[\s\S]*Pending[\s\S]*Pending/);
      await button('Done').click();
      await visit('focus');
      if (width === 390) await button('Back to chats').click();
      await button('+ New chat').click();
      assert.equal(await boundary.count(), 0);
      await query.fill('ivo');
      await query.press('ArrowDown');
      await query.press('Enter');
      await button('Use recipients').click();
      await page.waitForFunction(() => document.activeElement.id === 'add');
      await page.locator('#message').fill('Trailhead signage is ready.');
      await page.locator('#message').press('Enter');
      assert.equal(await page.locator('h1').innerText(), 'Ivo Reed');
      assert.equal(await page.locator('.post.mine').count(), 1);
      checks.push('Pre-confirmation disclosure, disabled existing add, simulated add, keyboard selection/removal and focus return; independent new-chat send; named pending run');

      for (const variant of ['switch','switch-unknown']) {
        await visit(`case=${variant}`);
        assert.equal(await page.locator('.event').count(), 0);
        await button('Run summary: Quill · Run R16').click();
        assert.equal(await heading(), 'Quill · Run R16');
        await button('Simulate next execution').click();
        assert.match(await headerRun.innerText(), /Quill\s+Run R18/);
        assert.equal(await page.locator('.event').count(), 1);
        await switchEvent.click();
        assert.equal(await heading(), 'Quill · Run R18');
        assert.match(await page.locator('dialog').innerText(), variant === 'switch' ?
          /Studio East[\s\S]*Claude Code[\s\S]*Claude Sonnet 4.6/ :
          /Studio East[\s\S]*Harness\s+Unavailable — not reported[\s\S]*Model\s+Unavailable — not reported/);
        if (variant === 'switch-unknown') await shot('unknown-run');
        await button('Done').click();
      }
      checks.push('Verified runner-move copy names Quill once, skips pending/cross-agent replay, opens its run receipt and makes no claim about unavailable fields');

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

      await visit('case=delete-fail&activity=field');
      assert.equal(await page.locator('#chat-unread').isVisible(), true);
      assert.equal(await page.getByLabel('Transcript').getByText('Later fixture message', {exact:true}).isVisible(), true);
      await page.locator('#message').fill('Keep this draft');
      await page.locator('#file').setInputFiles({name:'sample.png', mimeType:'image/png', buffer:pixel});
      await button('Remove sample.png').waitFor();
      const openDelete = async () => { await button('Chat options').click(); await button('Delete thread…').click(); };
      await openDelete();
      assert.equal(await active(), 'cancel-delete');
      assert.match(await heading(), /Trail guide/);
      assert.match(await page.locator('dialog').innerText(), /New messages won’t bring it back[\s\S]*Other participants keep their access and shared history[\s\S]*may retain records/);
      await shot('delete-confirmation');
      await button('Cancel').click();
      await page.waitForFunction(() => document.activeElement.id === 'more');
      await openDelete();
      await page.keyboard.press('Escape');
      await page.waitForFunction(() => document.activeElement.id === 'more');
      assert.equal(await page.locator('#message').inputValue(), 'Keep this draft');
      await openDelete();
      await button('Delete thread').click();
      assert.match(await page.locator('#delete-error').innerText(), /still in your chats, and your draft is unchanged/);
      await shot('delete-failure');
      await button('Cancel').click();
      assert.equal(await page.locator('#message').inputValue(), 'Keep this draft');
      await button('Remove sample.png').waitFor();
      await page.reload();
      assert.equal(await page.locator('#message').inputValue(), 'Keep this draft');
      await button('Remove sample.png').waitFor();
      await openDelete();
      await button('Delete thread').click();
      await button('Retry delete').click();
      await page.waitForFunction(() => document.activeElement.id === 'thread-signs');
      assert.equal(await page.locator('#thread-field').count(), 0);
      if (width === 390) assert.equal(await page.locator('aside').isVisible(), true);
      assert.match(await page.locator('#notice').innerText(), /Thread deleted from your chats/);
      await shot('delete-success');
      await page.reload();
      assert.equal(await page.locator('#thread-field').count(), 0);
      assert.equal(await page.locator('h1').innerText(), 'Wayfinding signs');
      assert.equal(await page.locator('#notice').isVisible(), false);
      await visit('case=delete-fail&activity=field&thread=field');
      await page.waitForFunction(() => document.activeElement.id === 'title');
      assert.equal(await page.locator('h1').innerText(), 'Thread unavailable');
      assert.equal(await page.locator('#composer-wrap').isVisible(), false);
      assert.equal(await page.getByText(/Trail guide|Later fixture message/).count(), 0);
      await shot('delete-link');
      const otherView = await browser.newPage({viewport});
      await otherView.goto(page.url());
      assert.equal(await otherView.locator('h1').innerText(), 'Trail guide');
      assert.equal(await otherView.getByLabel('Transcript').getByText('Later fixture message', {exact:true}).isVisible(), true);
      await otherView.close();

      for (const [thread, title] of [['mara','Mara Vale'], ['signs','Wayfinding signs']]) {
        await visit(`case=delete-types&thread=${thread}`);
        await openDelete();
        assert.ok((await heading()).includes(title));
        await button('Delete thread').click();
        assert.equal(await page.locator(`#thread-${thread}`).count(), 0);
      }
      await visit('case=empty');
      await openDelete();
      await button('Delete thread').click();
      await page.waitForFunction(() => document.activeElement.id === 'new');
      assert.equal(await page.getByText('No chats in your list.').isVisible(), true);
      await page.reload();
      assert.equal(await page.getByText('No chats in your list.').isVisible(), true);
      await shot('delete-empty');
      checks.push('Personal Delete thread for group, direct human and direct agent; cancel/Escape and focus; failure keeps draft/image through reload; retry, successor and empty list; subsequent activity does not resurface or notify; old link unavailable; independent fixture view untouched');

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
      assert.match(await headerRun.innerText(), /Atlas\s+Run R21/);
      await button('Run R17').click();
      assert.equal(await heading(), 'Atlas · Run R17');
      assert.match(await page.locator('dialog').innerText(), /Studio West[\s\S]*Codex[\s\S]*Unavailable — not reported/);
      await button('Done').click();
      assert.equal(await page.locator('.post.mine').count(), 2);
      assert.equal(await page.getByRole('img', {name:'sample.png'}).count(), 1);
      checks.push('Draft text/image restore, Shift+Enter and synthetic IME guard, send rejection/retry, reply stop/partial/retry without repost or rebinding older receipt');

      const unreadVisit = () => visit('case=unread&thread=signs');
      const browse = async () => { if (width === 390) await button('Back to chats').press('Enter'); };
      const field = page.locator('#thread-field');
      const badge = page.locator('#chat-unread');
      const divider = page.getByRole('separator', {name:'New since you last viewed'});
      const firstUnread = () => divider.evaluate(el => el.nextElementSibling.dataset.post);
      const geometry = () => page.evaluate(() => {
        const layout = document.querySelector('.timeline');
        const box = el => {
          const {x,y,width,height} = el.getBoundingClientRect();
          return {x,y,width,height};
        };
        const anchor = [...layout.querySelectorAll('[data-post]')].find(
          el => el.getBoundingClientRect().bottom > layout.getBoundingClientRect().top + 1);
        const controls = Object.fromEntries(['attach','send'].map(id => {
          const rect = box(document.getElementById(id));
          return [id, {...rect, hit:document.elementFromPoint(rect.x + rect.width / 2, rect.y + rect.height / 2)?.closest('button')?.id}];
        }));
        return {focus:document.activeElement.id, scrollTop:layout.scrollTop, scrollHeight:layout.scrollHeight,
          anchor:anchor.dataset.post, anchorY:box(anchor).y, transcript:box(layout), composer:box(document.querySelector('.composer')),
          documentHeight:document.documentElement.scrollHeight, pageScroll:window.scrollY, controls};
      });
      await unreadVisit();
      await browse();
      await badge.waitFor();
      assert.match(await field.ariaSnapshot(), /Trail guide Unread/);
      assert.equal(await page.locator('#thread-signs [data-unread]').isVisible(), false);
      await shot('unread-list');
      await field.press('Enter');
      assert.equal(await active(), 'title');
      assert.equal(await firstUnread(), 'return-reply');
      await page.locator('#message').focus();
      await shot('unread-return');
      await badge.waitFor({state:'hidden'});
      await divider.waitFor({state:'hidden'});
      await unreadVisit();
      await browse();
      assert.doesNotMatch(await field.ariaSnapshot(), /Unread/);
      await field.press('Enter');
      assert.equal(await divider.count(), 0);

      await page.locator('.timeline').evaluate(el => { el.scrollTop = 42; });
      await button('Queue demo arrivals').click();
      await page.locator('#message').focus();
      const before = await geometry();
      assert.ok(before.scrollHeight - before.transcript.height - before.scrollTop > 100);
      await shot('unread-before-arrivals');
      await badge.waitFor();
      const after = await geometry();
      assert.ok(after.scrollHeight > before.scrollHeight);
      assert.deepEqual({...after, scrollHeight:before.scrollHeight}, before);
      assert.equal(after.focus, 'message');
      assert.equal(after.documentHeight, height);
      for (const [id, rect] of Object.entries(after.controls)) {
        assert.ok(rect.width >= 44 && rect.height >= 44);
        assert.ok(rect.x >= 0 && rect.y >= 0 && rect.x + rect.width <= width && rect.y + rect.height <= height);
        assert.equal(rect.hit, id);
      }
      assert.equal(await firstUnread(), 'batch-human');
      assert.equal(await page.locator('[data-post="batch-reply"]').count(), 1);
      assert.equal(await page.locator('[data-post="batch-prejoin"],[data-post="batch-worker"]').count(), 0);
      assert.equal(await page.locator('#unread-announcement').textContent(), 'New activity in Trail guide.');
      await shot('unread-arrivals');
      await page.keyboard.press('Tab');
      assert.equal(await active(), 'send');
      await page.keyboard.press('Shift+Tab');
      await page.keyboard.press('Shift+Tab');
      assert.equal(await active(), 'attach');
      await shot('unread-arrivals-attach');
      await unreadVisit();
      assert.equal(await page.locator('#unread-announcement').textContent(), '');
      await browse();
      assert.match(await field.ariaSnapshot(), /Trail guide Unread/);
      await field.press('Enter');
      assert.equal(await firstUnread(), 'batch-human');
      await divider.waitFor({state:'hidden'});
      await badge.waitFor({state:'hidden'});
      await page.locator('#message').fill('My own follow-up');
      await page.locator('#message').press('Enter');
      assert.equal(await page.getByLabel('Transcript').getByText('My own follow-up', {exact:true}).count(), 1);
      assert.equal(await badge.isVisible(), false);
      assert.equal(await divider.count(), 0);
      await button('Chat options').click();
      await button('Delete thread…').click();
      await button('Delete thread').click();
      await visit('case=unread&thread=field&activity=field');
      assert.equal(await page.locator('#title').textContent(), 'Thread unavailable');
      assert.equal(await field.count(), 0);
      assert.equal(await badge.isVisible(), false);
      assert.equal(await divider.count(), 0);
      assert.equal(await page.locator('#unread-announcement').textContent(), '');
      assert.equal(await page.locator('#notice').isVisible(), false);
      checks.push('Accessible Chat and row unread indicators, keyboard return, named divider before first eligible unread; focus, visible anchor and scroll preserved on simultaneous arrivals; Attach/Send reachable; read and unread survive reload, own sends never count, hidden entries and personally deleted thread stay quiet');
      results.push({viewport,dimensions,unreadArrivals:{before,after},checks});
      await page.close();
    }
    assert.deepEqual(failures, []);
    const prototypeSha256 = createHash('sha256').update(await fs.readFile(path.join(__dirname, 'index.html'))).digest('hex');
    await fs.writeFile(path.join(output, 'results.json'), `${JSON.stringify({surface:'Standalone design prototype, not real app shell',prototypeSha256,chromium:browser.version(),results},null,2)}\n`);
  } finally { await browser.close(); }
}
main().catch(error => { console.error(error); process.exitCode = 1; });
