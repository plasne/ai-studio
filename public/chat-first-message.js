import { chatImages } from './chat-images.js';

const endpoint = '/first-message';
const chatViews = ['inbox', 'chat'];
const escapePattern = value => value.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
const blank = () => ({ id: crypto.randomUUID(), people: [], agents: [], asks: [], title: '', body: '', mentions: {} });

const strings = value => Array.isArray(value) && value.every(item => typeof item === 'string');
const record = value => value !== null && typeof value === 'object' && !Array.isArray(value);
const uuid = value => typeof value === 'string' && /^[\da-f]{8}(?:-[\da-f]{4}){3}-[\da-f]{12}$/i.test(value);

function readDraft(key, prefix) {
  const draft = JSON.parse(localStorage.getItem(key));
  if (!record(draft) || !uuid(draft.id) || key !== prefix + draft.id ||
      typeof draft.title !== 'string' || typeof draft.body !== 'string' ||
      !strings(draft.people) || !strings(draft.agents) || !strings(draft.asks) || !record(draft.mentions)) return null;
  if (draft.review && (!record(draft.review) || !strings(draft.review.available) || !strings(draft.review.unavailable))) return null;
  if (draft.attachmentReview && (!record(draft.attachmentReview) ||
      !strings(draft.attachmentReview.unsupported) || !strings(draft.attachmentReview.capable))) return null;
  if (draft.operation && (!record(draft.operation) || !uuid(draft.operation.operationId))) return null;
  return draft;
}

export class FirstMessage {
  constructor({ scope, imageScope, request, navigate, back, escape, render, sizeDraft }) {
    Object.assign(this, { key: `ai-studio-chat-first:${scope}`, request, navigate, back, escape, render, sizeDraft, imageScope });
    this.drafts = [];
    this.sending = new Set();
    const prefix = `${this.key}:`;
    try {
      for (const key of Object.keys(localStorage)) {
        if (!key.startsWith(prefix)) continue;
        try {
          const draft = readDraft(key, prefix);
          if (draft) this.drafts.push(draft);
        } catch (error) {
          if (!(error instanceof SyntaxError)) throw error;
        }
      }
    } catch {
      this.storageFailed = true;
    }
  }

  save(draft = this.active) {
    if (!draft || !this.drafts.includes(draft)) return;
    try {
      localStorage.setItem(`${this.key}:${draft.id}`, JSON.stringify(draft));
      this.storageFailed = false;
    } catch {
      this.storageFailed = true;
    }
  }

  clear() {
    for (const draft of [...this.drafts]) this.discard(draft);
    this.close();
  }

  open(id) {
    this.origin = id;
    if (id) {
      this.active = this.drafts.find(draft => draft.id === id);
    } else {
      this.active = blank();
      this.drafts.push(this.active);
      this.save();
    }
    this.makeForm();
    this.render();
    if (this.form) {
      this.mount(document.querySelector("#chat-first-message"), this.list);
      const action = this.form.querySelector('[type=submit]');
      const locked = this.form.elements.query.matches(':disabled');
      const target = locked
        ? (action.disabled ? this.form.querySelector('[data-command=back]') : action)
        : this.form.elements.query;
      target.focus();
    }
  }

  close() {
    this.active = null;
    this.form = null;
  }

  images(draft = this.active) {
    return chatImages(this.imageScope, draft.id, 'draft', this.request);
  }

  discard(draft) {
    void this.images(draft).clear();
    this.drafts = this.drafts.filter(item => item !== draft);
    try {
      localStorage.removeItem(`${this.key}:${draft.id}`);
    } catch {
      this.storageFailed = true;
    }
  }

  actions(list) {
    return this.drafts.filter(draft => draft !== this.active).map(draft => {
      const title = draft.title || this.members(list).filter(member => [...draft.people, ...draft.agents].includes(member.id))
        .map(member => member.name).join(', ');
      return `<button type="button" class="button" data-action="chat-resume-first" data-value="${draft.id}">Resume draft${title ? ` · ${this.escape(title)}` : ''} (local)</button>`;
    }).join('');
  }

  members(list = this.list) {
    return [...list.people.filter(person => person.id !== list.id).map(person => ({ ...person, kind: 'people' })),
      ...list.agents.map(agent => ({ ...agent, kind: 'agents' }))];
  }

  label(member) {
    const duplicate = this.members().some(other => other.id !== member.id && other.name.toLowerCase() === member.name.toLowerCase());
    return `${member.name} · ${member.kind === 'agents' ? 'Agent' : 'Person'}${duplicate ? ` · ${member.id}` : ''}`;
  }

  mount(root, list) {
    const directory = JSON.stringify([list.people, list.agents]);
    const changed = directory !== this.directory;
    this.list = list;
    if (!root || !this.form) return;
    this.directory = directory;
    if (this.form.parentNode !== root) {
      root.append(this.form);
      this.sizeDraft(this.form.elements.body);
    }
    if (changed || !this.populated) {
      this.update();
      this.populated = true;
    }
  }

  makeForm() {
    if (!this.active) return;
    const draft = this.active;
    const form = this.form = document.createElement('form');
    form.className = 'chat-first-message';
    form.innerHTML = `<div class="chat-first-content">
        <div class="chat-heading"><h2>New chat</h2></div>
        <fieldset class="chat-first-fields">
          <legend class="chat-first-legend">Visible to</legend>
          <label class="field"><span>Find people and agents</span><input name="query" type="search" autocomplete="off"></label>
          <div data-first="picker"></div>
          <label class="field"><span>Chat name (optional)</span><input name="title" maxlength="160" value="${this.escape(draft.title)}"></label>
          <label class="field"><span>Message</span><textarea data-chat-draft name="body" rows="1" maxlength="20000" placeholder="Write a message or @mention someone">
${this.escape(draft.body)}</textarea></label>
          <div data-first="mentions"></div>
          <div data-first="asks"></div>
        </fieldset>
        <div data-first="images"></div>
      </div>
      <div class="chat-first-notices">
        <div data-first="image-review" aria-live="polite"></div>
        <div data-first="review"></div>
        <p class="form-error" data-first="error" role="alert" hidden></p>
        <p class="subtext" data-first="status" role="status"></p>
      </div>
      <div class="actions chat-first-actions">
        <button class="button" type="button" data-command="back">Back</button>
        <button class="button" type="button" data-command="discard">Discard draft</button>
        <button class="button button--primary" type="submit">Send</button>
      </div>`;
    this.populated = false;
    form.addEventListener('input', event => this.input(event.target));
    form.addEventListener('change', event => this.change(event.target));
    form.addEventListener('click', event => this.click(event.target.closest('button[data-command]')));
    form.addEventListener('keydown', event => this.keydown(event));
    form.addEventListener('submit', event => {
      event.preventDefault();
      if (!form.querySelector('[type=submit]').disabled) this.send(draft);
    });
  }

  keydown(event) {
    if (event.isComposing || event.keyCode === 229) return;
    if (event.target.name === 'query') {
      const options = [...this.form.querySelectorAll('[data-first=picker] input')];
      if (event.key === 'ArrowDown' || event.key === 'ArrowUp' || event.key === 'Escape' || event.key === 'Enter') {
        event.preventDefault();
        if (event.key === 'ArrowDown') options[0]?.focus();
        if (event.key === 'ArrowUp') options.at(-1)?.focus();
        if (event.key === 'Escape') { event.target.value = ''; this.update(); }
        if (event.key === 'Enter' && !event.repeat && options.length === 1) options[0].click();
      }
    } else if (event.target.matches('[data-first=picker] input')) {
      const options = [...this.form.querySelectorAll('[data-first=picker] input')];
      if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
        event.preventDefault();
        (options[options.indexOf(event.target) + (event.key === 'ArrowDown' ? 1 : -1)] ?? this.form.elements.query).focus();
      }
      if (event.key === 'Escape') { event.preventDefault(); this.form.elements.query.focus(); }
      if (event.key === 'Enter' && !event.repeat) { event.preventDefault(); event.target.click(); }
    }
  }

  input(control) {
    if (control.name === 'query') {
      this.update();
    } else if (['title', 'body'].includes(control.name)) {
      this.active[control.name] = control.value;
      if (control.name === 'body') this.sizeDraft(control);
      this.edited();
    }
  }

  change(control) {
    const draft = this.active;
    if (['people', 'agents', 'asks'].includes(control.name)) {
      draft[control.name] = control.checked ? [...draft[control.name], control.value] :
        draft[control.name].filter(id => id !== control.value);
      if (control.name === 'agents' && !control.checked) draft.asks = draft.asks.filter(id => id !== control.value);
    } else if (control.dataset.suggestName) {
      if (!control.value) return;
      const member = this.members().find(item => item.id === control.value);
      if (!member) return;
      const index = Number(control.dataset.index);
      const name = control.dataset.suggestName;
      const prefix = draft.body.slice(0, index) + '@' + member.name;
      draft.body = prefix + draft.body.slice(index + name.length + 1);
      draft.mentions = { ...draft.mentions, [member.name]: member.id };
      this.form.elements.body.value = draft.body;
      this.sizeDraft(this.form.elements.body);
      this.form.elements.body.focus();
      this.form.elements.body.setSelectionRange(prefix.length, prefix.length);
    } else if (control.dataset.mention) {
      draft.mentions = { ...draft.mentions, [control.dataset.mention]: control.value };
    } else return;
    this.edited();
  }

  click(control) {
    if (!control) return;
    const draft = this.active;
    switch (control.dataset.command) {
      case 'back':
      case 'discard':
        if (control.dataset.command === 'discard') this.discard(draft);
        this.back(this.origin);
        break;
      case 'remove': {
        const { group, value } = control.dataset;
        draft[group] = draft[group].filter(id => id !== value);
        draft.asks = draft.asks.filter(id => id !== value);
        this.edited();
        this.form.elements.query.focus();
        break;
      }
      case 'plain': {
        const index = Number(control.dataset.index);
        draft.body = draft.body.slice(0, index) + draft.body.slice(index + 1);
        const input = this.form.elements.body;
        input.value = draft.body;
        this.sizeDraft(input);
        input.focus();
        input.setSelectionRange(index, index);
        this.edited();
        break;
      }
      case 'text-only':
        void this.send(draft, true);
        break;
      case 'image-edit':
        draft.editingImages = true;
        this.update();
        this.form.elements.body.focus();
        break;
      case 'edit':
        delete draft.review;
        this.edited();
        this.form.elements.body.focus();
        break;
    }
  }

  edited() {
    delete this.active.error;
    delete this.active.review;
    delete this.active.attachmentReview;
    delete this.active.editingImages;
    delete this.active.confirmTextOnly;
    this.save();
    this.update();
  }

  mentions(selected, body, choices) {
    const alternatives = [...new Set(selected.map(member => member.name))]
      .sort((a, b) => b.length - a.length).map(name => `${escapePattern(name)}(?=$|[\\s.,!?:;)])`);
    const pattern = new RegExp(`(?<!\\S)@(${[...alternatives, '[\\p{L}\\p{N}][^\\s.,!?:;)]*'].join('|')})`, 'giu');
    return [...body.matchAll(pattern)].map(match => {
      const name = match[1];
      const candidates = selected.filter(member => member.name.toLowerCase() === name.toLowerCase());
      const choice = candidates.find(member => member.id === choices[name]) ?? (candidates.length === 1 ? candidates[0] : null);
      return { name, candidates, choice, index: match.index };
    });
  }

  update() {
    const { active: draft, form, list, escape } = this;
    if (!draft || !form || !list) return;
    const all = this.members();
    const selected = [...draft.people, ...draft.agents].map(id => all.find(member => member.id === id) ??
      { id, name: 'Unavailable participant', kind: draft.people.includes(id) ? 'people' : 'agents' });
    const tokens = this.mentions(selected, draft.body, draft.mentions);
    const ambiguous = Map.groupBy(tokens.filter(token => token.candidates.length > 1), token => token.name);
    const agents = selected.filter(member => member.kind === 'agents');
    const direct = selected.length === 1 && agents.length === 1;
    const requested = new Set([...draft.asks, ...tokens.filter(token => token.choice?.kind === 'agents').map(token => token.choice.id),
      ...(direct ? [agents[0].id] : [])]);
    const available = draft.review ? new Set(draft.review.available) : new Set(agents.filter(agent => agent.canReply).map(agent => agent.id));
    const query = form.elements.query.value.toLowerCase();
    const eligible = all.filter(member => member.kind === 'people' || member.canReply || draft.agents.includes(member.id));
    const images = this.images(draft);
    const imageIds = images.ids;
    const unsupported = draft.attachmentReview?.unsupported ?? agents.filter(agent =>
      requested.has(agent.id) && !agent.canReceiveImages).map(agent => agent.id);
    const capable = draft.attachmentReview?.capable ?? agents.filter(agent =>
      requested.has(agent.id) && agent.canReceiveImages).map(agent => agent.id);
    const needed = !selected.length ? 'Choose at least one other participant.' :
      !draft.body.trim() && !imageIds.length ? 'Enter a message or add an image.' :
      tokens.some(token => !token.choice) ? 'Resolve mentions or use plain text.' : '';
    const busy = this.sending.has(draft);
    const locked = busy || Boolean(draft.operation || draft.review);
    form.querySelector('fieldset').disabled = locked;
    images.mount(form.querySelector('[data-first=images]'), form, () => {
      if (this.active === draft) this.update();
    }, locked);
    const focused = document.activeElement;
    const retained = form.contains(focused) && focused.matches('[data-first] input, [data-first] select')
      ? { name: focused.name, value: focused.value, mention: focused.dataset.mention } : null;
    const set = (section, markup) => {
      const root = form.querySelector(`[data-first=${section}]`);
      if (root.dataset.markup !== markup) {
        root.dataset.markup = markup;
        root.innerHTML = markup;
      }
    };
    set('picker', `<p class="subtext">You (${escape(list.name)}) are included.</p>
      <div class="actions">${selected.map(member => `<button type="button" class="button" data-command="remove" data-group="${member.kind}"
        data-value="${escape(member.id)}" aria-label="Remove ${escape(this.label(member))}">${escape(member.name)} ×</button>`).join('')}</div>
      ${['people', 'agents'].map(kind => {
        const options = eligible.filter(member => member.kind === kind && this.label(member).toLowerCase().includes(query));
        return options.length ? `<fieldset class="assignment-picker"><legend>${kind === 'people' ? 'People' : 'Agents'}</legend>
          <div class="assignment-options">${options.map(member => `<label class="assignment-option">
            <input type="checkbox" name="${kind}" value="${escape(member.id)}"${draft[kind].includes(member.id) ? ' checked' : ''}>
            <span>${escape(this.label(member))}</span></label>`).join('')}</div></fieldset>` : '';
      }).join('')}
      ${!eligible.length ? '<p>No other participants are available. Contact your operator.</p>' :
        !eligible.some(member => this.label(member).toLowerCase().includes(query)) ? '<p>No matching participants.</p>' : ''}
      <p class="subtext" role="status">${selected.length} selected</p>`);
    const identityChoices = [...ambiguous].map(([name, occurrences]) => {
      const [{ candidates, choice }] = occurrences;
      return `<div class="actions">
        <label>Choose identity for @${escape(name)}
          <select data-mention="${escape(name)}"><option value="">Choose</option>${candidates.map(member =>
            `<option value="${escape(member.id)}"${choice?.id === member.id ? ' selected' : ''}>${escape(this.label(member))}</option>`).join('')}</select>
        </label>
        ${occurrences.length > 1 ? `<p class="subtext">Applies to all ${occurrences.length} occurrences of @${escape(name)}.</p>` : ''}
        ${occurrences.map((token, index) => `<button class="button" type="button" data-command="plain" data-index="${token.index}">Use plain text${occurrences.length > 1 ? ` for occurrence ${index + 1}` : ''}</button>`).join('')}
      </div>`;
    });
    const unknownChoices = tokens.filter(token => !token.candidates.length).map(token => `<div class="actions">
      <label>Unknown mention @${escape(token.name)}
        <select data-suggest-name="${escape(token.name)}" data-index="${token.index}"><option value="">Choose a participant</option>
        ${selected.map(member => `<option value="${escape(member.id)}">${escape(this.label(member))}</option>`).join('')}</select>
      </label>
      <button class="button" type="button" data-command="plain" data-index="${token.index}">Use plain text</button>
      </div>`);
    set('mentions', [...identityChoices, ...unknownChoices].join(''));
    set('asks', `<fieldset class="assignment-picker"><legend>Ask to reply</legend>
      ${direct ? '<p class="subtext">Direct chats ask their agent when available.</p>' : agents.filter(agent => agent.canReply || requested.has(agent.id))
        .map(agent => `<label><input type="checkbox" name="asks" value="${escape(agent.id)}"${draft.asks.includes(agent.id) ? ' checked' : ''}> ${escape(this.label(agent))}</label>`).join('')}
      <p>Requested replies · ${agents.filter(agent => requested.has(agent.id) && available.has(agent.id))
        .map(agent => escape(this.label(agent))).join(', ') || 'None'}</p>
      ${agents.filter(agent => requested.has(agent.id) && !available.has(agent.id)).map(agent =>
        `<p>${escape(this.label(agent))} · Reply unavailable</p>`).join('')}
      ${agents.filter(agent => agent.chatReplyMode === 'final_only').map(agent =>
        `<p>${escape(this.label(agent))} shows replies only after completion.</p>`).join('')}
      ${tokens.some(token => token.choice?.kind === 'agents') ? '<p class="subtext">Remove a mention to remove its reply request.</p>' : ''}
      </fieldset>`);
    set('image-review', imageIds.length && !draft.editingImages ? agents
      .filter(agent => unsupported.includes(agent.id) || capable.includes(agent.id))
      .map(agent => `<p>${escape(this.label(agent))} ${unsupported.includes(agent.id)
        ? 'can receive text only.' : 'can receive images.'}</p>`).join('') +
      (unsupported.length && draft.body.trim() && !needed && !busy && !draft.operation
        ? `<button class="button" type="button" data-command="image-edit">Keep editing</button>
           <button class="button" type="button" data-command="text-only">Send text only</button>` : '') : '');
    set('review', draft.review ? `<p role="alert">Reply availability changed. Review the revised requests before sending.</p>
      <button class="button" type="button" data-command="edit">Keep editing</button>` : '');
    const error = form.querySelector('[data-first=error]');
    if (error.textContent !== (draft.error || '')) error.textContent = draft.error || '';
    error.hidden = !draft.error;
    const status = form.querySelector('[data-first=status]');
    const message = busy ? (draft.checking ? 'Checking delivery…' : 'Sending…') :
      draft.operation ? 'Delivery unconfirmed. Retry to check for the original message.' : needed;
    const statusText = [message, this.storageFailed ? 'Draft only available in this tab.' : ''].filter(Boolean).join(' ');
    if (status.textContent !== statusText) status.textContent = statusText;
    const send = form.querySelector('[type=submit]');
    send.textContent = draft.operation ? 'Retry delivery' : draft.review ? 'Confirm and send' : draft.error ? 'Retry' : 'Send';
    send.disabled = busy || (!draft.operation && Boolean(needed || !images.ready ||
      imageIds.length && unsupported.length && !draft.confirmTextOnly));
    form.querySelector('[data-command=discard]').disabled = Boolean(draft.operation);
    if (retained && !focused.isConnected) {
      [...form.querySelectorAll('[data-first] input, [data-first] select')].find(input => retained.mention
        ? input.dataset.mention === retained.mention
        : input.name === retained.name && input.value === retained.value)?.focus();
    }
  }

  async send(draft, textOnly = false) {
    if (this.sending.has(draft)) return;
    const form = this.form;
    const focused = document.activeElement;
    const retry = Boolean(draft.operation);
    textOnly ||= Boolean(draft.confirmTextOnly);
    if (!retry && (textOnly ? !draft.body.trim() : this.form?.querySelector('[type=submit]').disabled)) return;
    if (!retry) {
      if (textOnly) draft.confirmTextOnly = true;
      const selected = this.members().filter(member => [...draft.people, ...draft.agents].includes(member.id));
      const mentions = Object.fromEntries(this.mentions(selected, draft.body, draft.mentions).map(token => [token.name, token.choice?.id]));
      draft.operation = { operationId: crypto.randomUUID(), title: draft.title, body: draft.body, people: draft.people,
        agents: draft.agents, askAgents: draft.asks, mentions, confirmedUnavailable: draft.review?.unavailable ?? [],
        draftId: draft.id, attachmentIds: textOnly ? [] : this.images(draft).ids };
    }
    this.sending.add(draft);
    draft.checking = retry;
    delete draft.error;
    this.save();
    this.update();
    const lookup = () => this.request(`${endpoint}?operationId=${draft.operation.operationId}`);
    let receiptUnavailable = false;
    try {
      let previous;
      if (retry) {
        try {
          previous = await lookup();
        } catch (error) {
          // A denied lookup leaves delivery unconfirmed and keeps the original operation.
          if (error.status && error.status < 500 && ![408, 429].includes(error.status)) return;
          receiptUnavailable = true;
        }
      }
      const result = previous?.delivery ? previous : await this.request(endpoint, draft.operation);
      this.finish(draft, result);
    } catch (error) {
      if (!receiptUnavailable && error.status >= 400 && error.status < 500 && ![408, 409, 429].includes(error.status)) {
        delete draft.operation;
        delete draft.review;
        draft.error = `Message wasn’t sent. ${error.message}`;
      } else {
        draft.checking = true;
        this.update();
        const result = await lookup().catch(() => null);
        if (result?.delivery) this.finish(draft, result);
      }
    } finally {
      delete draft.checking;
      this.sending.delete(draft);
      this.save(draft);
      this.update();
      if (draft.error && form === this.form && form.contains(focused) && document.activeElement === document.body) {
        form.elements.body.focus();
      }
    }
  }

  finish(draft, result) {
    if (result.delivery) {
      this.discard(draft);
      const active = this.active === draft;
      if (active) this.close();
      this.navigate(result.delivery.id, active);
    } else if (result.attachmentReview) {
      delete draft.operation;
      draft.attachmentReview = result.attachmentReview;
      delete draft.editingImages;
    } else if (result.replyReview) {
      delete draft.operation;
      draft.review = result.replyReview;
    }
  }
}

export const isChatView = view => chatViews.includes(view);
