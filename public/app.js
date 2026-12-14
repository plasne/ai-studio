import { chatImages, clearChatImages, showChatImages } from './chat-images.js';
import { chatDraftScope, readChatDraft, saveChatDraft, chatDraftStorageFailed, clearChatDraftScope, applyChatHideCursor } from './chat-drafts.js';
import { FirstMessage, isChatView } from './chat-first-message.js';

const $ = (selector) => document.querySelector(selector);
const content = $('#content');
const issueResetStatus = $('#issue-reset-status');
const activityResetStatus = $('#activity-reset-status');
const dialog = $('#dialog');
const dialogBody = $('#dialog-body');
const chatHideDialog = $('#chat-hide-dialog');
const views = { work: 'Work', activity: 'Activity', approvals: 'Approvals', organization: 'Organization', agents: 'Agents', inbox: 'Chats', chat: 'Chats', runners: 'Runners' };
const contextScopes = ['scopeAgentId', 'scopeDepartmentId', 'scopeTeamId', 'scopeRoleId'];
const contextKinds = { memory: 'Memory', wiki: 'Wiki', policy: 'Policy', reference: 'Reference', prompt: 'Prompt' };
const defaultIssueFilters = { repository: '', status: 'open', labels: [] };
const labels = {
  todo: 'To do', queued: 'Queued', running: 'Running', review: 'Needs review',
  done: 'Done', blocked: 'Blocked', canceled: 'Canceled', succeeded: 'Succeeded',
  failed: 'Failed', interrupted: 'Interrupted', online: 'Online', offline: 'Offline', feature: 'Feature',
  issue: 'Issue', task: 'Task', experiment: 'Experiment',
  'signed-in': 'Signed in', 'signed-out': 'Signed out', unverified: 'Sign-in unverified',
  unavailable: 'CLI unavailable', managed: 'External credentials', 
  worker: 'Worker subagent', pending: 'Pending sync', applied: 'Applied', rejected: 'Sync rejected',
};
const state = {
  companies: [], snapshot: null, companyId: readBrowserPreference('ai-studio-company'),
  token: sessionStorage.getItem('ai-studio-token') || '',
  view: viewForHash(),
  online: null, sync: null, authRequired: false, error: '', detail: null, trackerIssues: null,
  agentDetail: null, conversation: null, context: contextState(), organization: null, contextRepository: null,
  activity: activityState(), reviewer: { token: sessionStorage.getItem('ai-studio-reviewer-token') || '', data: null, error: '', pending: false },
  chats: chatState(), chatGuest: { token: sessionStorage.getItem('ai-studio-chat-token') || '', company: null },
};
const dateFormat = new Intl.DateTimeFormat(undefined, { dateStyle: 'medium', timeStyle: 'short' });
const chatTimeFormat = new Intl.DateTimeFormat(undefined, { timeStyle: 'short' });
const chatDateFormat = new Intl.DateTimeFormat(undefined, { dateStyle: 'medium' });
let refreshing = false;
let refreshAgain = false;
let selectionRevision = 0;
let lastPage = '';
const chatSends = new Map();

function escape(value) {
  return String(value ?? '').replace(/[&<>"']/g, (character) => ({
    '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;',
  })[character]);
}

function time(value) {
  const date = new Date(value ?? '');
  return Number.isNaN(date.valueOf()) ? '—' : dateFormat.format(date);
}

function button(text, action, value = '', variant = '') {
  return `<button type="button" class="button ${variant ? `button--${variant}` : ''}" data-action="${action}" data-value="${escape(value)}">${escape(text)}</button>`;
}

function badge(status) {
  return `<span class="badge" data-status="${escape(status)}">${escape(labels[status] ?? status)}</span>`;
}

function header(title, description, action = '') {
  return `<header class="page-header"><div><h1>${escape(title)}</h1>${description ? `<p class="description">${escape(description)}</p>` : ''}</div>${action}</header>`;
}

function empty(title, description, action = '', icon = '▤') {
  return `<div class="empty"><span class="empty-icon" aria-hidden="true">${icon}</span><h3>${escape(title)}</h3>${description ? `<p>${escape(description)}</p>` : ''}${action}</div>`;
}

function panel(title, body, controls = '') {
  return `<section class="panel"><div class="panel-head"><h2>${escape(title)}</h2>${controls}</div>${body}</section>`;
}

function row(title, subtitle, end = '', action = '', value = '') {
  const name = action
    ? `<button class="open-record" type="button" data-action="${action}" data-value="${escape(value)}">${escape(title)}</button>`
    : `<h3>${escape(title)}</h3>`;
  return `<li class="list-row"><div>${name}<div class="subtext">${subtitle}</div></div>${end}</li>`;
}

function agentName(id) {
  return state.snapshot?.agents.find((agent) => agent.id === id)?.name ?? 'Unassigned';
}

function runnerOnline(runner) {
  const age = Date.now() - new Date(runner.lastSeen ?? '').getTime();
  return Number.isFinite(age) && age < 30_000;
}

function toast(message) {
  const item = document.createElement('div');
  item.className = 'toast';
  item.textContent = message;
  $('#toast-region').append(item);
  window.setTimeout(() => item.remove(), 4500);
}

async function api(url, method = 'GET', body, reviewer = false, signal = AbortSignal.timeout(10_000)) {
  const token = reviewer ? state.reviewer.token : state.token;
  const res = await fetch(`/api${url}`, {
    method,
    headers: {
      ...(body !== undefined ? { 'Content-Type': 'application/json' } : {}),
      ...(token ? { Authorization: `Bearer ${token}` } : {}),
    },
    ...(body === undefined ? {} : { body: JSON.stringify(body) }),
    cache: 'no-store',
    signal,
  });
  if (res.status === 401 && !reviewer) {
    state.authRequired = true;
    throw new Error('Enter the server access token to continue.');
  }
  const raw = await res.text();
  let data;
  try { data = raw ? JSON.parse(raw) : null; } catch { throw new Error('The server returned an unexpected response.'); }
  if (!res.ok) throw Object.assign(new Error(data?.error || `Request failed (${res.status}).`), { status: res.status });
  return data;
}

function companyUrl(suffix = '') {
  return `/companies/${encodeURIComponent(state.companyId)}${suffix}`;
}

function contextState() {
  return { agentId: '', query: '', entries: null, error: '', pending: false, revision: 0,
    nextOffset: null, loadedAt: 0, expandedPages: false, collapsed: new Set() };
}

function viewForHash() {
  const view = location.hash.slice(1);
  return view === 'context' ? 'organization' : Object.hasOwn(views, view) ? view : 'work';
}

function readBrowserPreference(key) {
  try { return localStorage.getItem(key); } catch { return null; }
}

function writeBrowserPreference(key, value) {
  try {
    if (value) localStorage.setItem(key, value);
    else localStorage.removeItem(key);
  } catch {
    // The current selection still works when browser storage is unavailable.
  }
}

function saveCompany(id) {
  if (id !== state.companyId) {
    saveChatReadingPosition($('.chat-timeline'));
    selectionRevision += 1;
    state.context = contextState();
    state.organization = null;
    state.contextRepository = null;
    state.activity = activityState();
    state.trackerIssues = null;
    state.chats = chatState();
    if (chatHideDialog.open) chatHideDialog.close();
  }
  state.companyId = id;
  writeBrowserPreference('ai-studio-company', id);
}

async function refresh() {
  if (state.view === 'approvals') return refreshReviewer();
  if (state.view === 'chat') return refreshGuestChats();
  if (!state.authRequired && state.view === 'usage' && !usagePending && usageAccounts === null && !usageError) void refreshUsage();
  if (refreshing) {
    refreshAgain = true;
    return;
  }
  refreshing = true;
  try {
    const requestRevision = selectionRevision;
    state.companies = await api('/companies');
    state.authRequired = false;
    state.sync = await api('/sync');
    if (requestRevision !== selectionRevision) return;
    if (!state.companies.some((company) => company.id === state.companyId)) {
      saveCompany(state.companies[0]?.id ?? null);
    }
    const companyId = state.companyId;
    const [snapshot, organization, contextRepository] = companyId ? await Promise.all([
      api(companyUrl()), api(companyUrl('/organization')),
      api(companyUrl('/context-repository')).catch((error) => ({ error: error.message })),
    ]) : [null, null, null];
    if (companyId === state.companyId) {
      state.snapshot = snapshot;
      state.organization = organization;
      state.contextRepository = contextRepository;
    }
    state.online = true;
    state.error = '';
    if (state.agentDetail && dialog.open) {
      renderAgentConversation(state.agentDetail);
      refreshConversationRoute(state.agentDetail);
    }
    if (state.view === 'organization') refreshContext();
    if (state.view === 'activity') refreshActivity();
    if (state.view === 'work') loadRepositoryIssues();
    if (state.view === 'inbox' && state.companyId) refreshChats();
    if (state.detail && dialog.open) {
      const detail = state.detail;
      const updated = await api(`/work/${encodeURIComponent(detail)}`);
      if (dialog.open && state.detail === detail) renderWorkDetail(updated);
    }
  } catch (error) {
    state.online = false;
    state.error = error.message;
  } finally {
    refreshing = false;
    render();
    if (refreshAgain) {
      refreshAgain = false;
      refresh();
    }
  }
}

function render() {
  document.body.classList.toggle('reviewer-mode', ['approvals', 'chat'].includes(state.view));
  for (const element of document.querySelectorAll('[data-view]')) {
    if (element.dataset.view === state.view) element.setAttribute('aria-current', 'page');
    else element.removeAttribute('aria-current');
  }

  const current = state.companies.find((company) => company.id === state.companyId);
  const switcher = $('#company-switch');
  const switchMarkup = state.authRequired ? '' : `
    ${state.companies.length ? `<select id="company-select" aria-label="Company">
      ${state.companies.map((company) => `<option value="${escape(company.id)}" ${company.id === state.companyId ? 'selected' : ''}>${escape(company.name)}</option>`).join('')}
    </select>` : '<span class="muted company-label">Companies</span>'}
    <button type="button" data-action="new-company" aria-label="Create company" title="Create company">+</button>`;
  if (switcher.dataset.markup !== switchMarkup) {
    switcher.innerHTML = switchMarkup;
    switcher.dataset.markup = switchMarkup;
  }

  $('#connection-label').textContent = state.online === null ? 'Connecting' : state.online ? (state.sync?.role === 'follower' ? (state.sync.syncError ? 'Working offline' : 'Synced peer') : 'Server connected') : 'Server unavailable';
  $('#connection').dataset.online = state.online ?? '';
  $('#breadcrumbs').innerHTML = ['approvals', 'chat'].includes(state.view) ? '<strong>AI Studio</strong>' : current
    ? `${escape(current.name)}<span class="crumb-slash" aria-hidden="true">/</span><strong>${views[state.view]}</strong>`
    : '<strong>Workspace</strong>';

  let markup;
  if (state.view === 'approvals') markup = renderReviewer();
  else if (state.view === 'chat') markup = renderGuestChats();
  else if (state.authRequired) markup = renderAuth();
  else if (state.view === 'usage') markup = renderUsagePage();
  else if (state.online === null) markup = '<p class="loading">Loading workspace…</p>';
  else if (state.error && !state.snapshot) {
    markup = header('Server unavailable', state.error, button('Retry', 'refresh', '', 'primary'));
  } else if (!current) {
    markup = header('Workspace', 'Create a company to organize its agents, work, and runners.') +
      panel('Companies', empty('Create your first company', 'Each company has its own work queue, agents, and inbox.', button('Create company', 'new-company', '', 'primary'), '⊞'));
  } else if (state.snapshot) {
    const view = { work: renderWork, activity: renderActivity, organization: renderOrganization, agents: renderAgents, inbox: renderInbox, runners: renderRunners };
    const banner = state.error ? `<p class="form-error banner" role="status">${escape(state.error)}</p>` : '';
    markup = banner + view[state.view](state.snapshot);
  } else markup = '<p class="loading">Loading company…</p>';

  if (lastPage !== markup) {
    const focused = document.activeElement;
    const action = content.contains(focused) && focused?.matches('button[data-action]')
      ? { action: focused.dataset.action, value: focused.dataset.value }
      : null;
    const issueFilter = state.view === 'work' && focused?.matches('#issue-filters select') ? focused.name : null;
    const activityFilterFocused = focused?.id === 'activity-status-filter';
    if (state.authRequired && content.contains(focused) && focused?.matches('input')) return;
    const search = content.querySelector('#context-search [name=q]');
    const searchValue = search?.value;
    const searchFocused = search && focused === search;
    const chatFocused = focused?.id === 'chat-draft';
    const chatDraftScroll = chatFocused ? focused.scrollTop : 0;
    const firstMessageFocused = focused?.closest('.chat-first-message');
    const firstMessageContent = content.querySelector('.chat-first-content');
    const firstMessageScroll = firstMessageContent?.scrollTop;
    const chatSearchFocused = focused?.id === 'chat-search';
    const chatMoreFocused = focused?.id === 'chat-more-summary';
    const previousMore = content.querySelector('.chat-more');
    const timeline = content.querySelector('.chat-timeline');
    const readingPosition = chatReadingPosition(timeline);
    const openMembers = content.querySelector('.chat-members')?.open;
    const openRevisions = $('#chat-saved-revisions')?.open;
    const chatFocusId = focused?.closest('.chat-layout') ? focused.id : '';
    content.innerHTML = markup;
    const firstMessageRoot = $('#chat-first-message');
    if (firstMessageRoot) {
      state.chats.firstMessage.mount(firstMessageRoot, state.chats.list);
    }
    const composer = $('#chat-composer');
    const images = composer && existingChatImages();
    if (images) {
      images.mount($('#chat-image-composer'), composer, syncExistingImageDraft, Boolean(getChatDraft(activeChatDraftKey()).operation));
      syncExistingImageDraft();
    }
    sizeChatLayout();
    if (firstMessageContent?.isConnected) firstMessageContent.scrollTop = firstMessageScroll;
    if (firstMessageFocused && focused.isConnected) focused.focus({ preventScroll: true });
    if (issueResetStatus.textContent && !content.querySelector('#issue-filters')) issueResetStatus.textContent = '';
    if (activityResetStatus.textContent && !$('#activity-status-filter')) activityResetStatus.textContent = '';
    if (chatFocused) {
      const draft = $('#chat-draft');
      draft?.focus({ preventScroll: true });
      draft?.setSelectionRange(focused.selectionStart, focused.selectionEnd, focused.selectionDirection);
      if (draft) draft.scrollTop = chatDraftScroll;
    }
    if (chatSearchFocused) {
      const search = $('#chat-search');
      search?.focus({ preventScroll: true });
      search?.setSelectionRange(focused.selectionStart, focused.selectionEnd, focused.selectionDirection);
    }
    const history = content.querySelector('.chat-history-scroll');
    if (history) history.scrollTop = state.chats.historyScroll;
    const more = content.querySelector('.chat-more');
    if (more && more.dataset.thread === previousMore?.dataset.thread) {
      more.open = previousMore.open;
      if (chatMoreFocused) more.querySelector('summary').focus({ preventScroll: true });
    }
    const updatedTimeline = content.querySelector('.chat-timeline');
    if (updatedTimeline) {
      const sameThread = updatedTimeline.dataset.thread === timeline?.dataset.thread;
      if (sameThread && openMembers && $('.chat-members')) $('.chat-members').open = true;
      if (sameThread && openRevisions && $('#chat-saved-revisions')) $('#chat-saved-revisions').open = true;
      const restore = state.chats.historyRestore;
      const position = restore?.thread === updatedTimeline.dataset.thread && !restore.pending
        ? restore.position : sameThread ? readingPosition : null;
      applyChatReadingPosition(updatedTimeline, position);
      if (restore?.thread === updatedTimeline.dataset.thread && !restore.pending && updatedTimeline.clientHeight) {
        state.chats.historyRestore = null;
      }
      if (sameThread && chatFocusId && !chatFocused) document.getElementById(chatFocusId)?.focus({ preventScroll: true });
    }
    if (searchValue !== undefined && state.view === 'organization' && search.dataset.company === state.companyId &&
        search.dataset.query === state.context.query) {
      const replacement = content.querySelector('#context-search [name=q]');
      if (replacement) {
        replacement.value = searchValue;
        if (searchFocused) {
          replacement.focus({ preventScroll: true });
          replacement.setSelectionRange(search.selectionStart, search.selectionEnd);
        }
      }
    }
    lastPage = markup;
    if (state.view === 'organization') renderOrganizationTree();
    if (action) {
      [...content.querySelectorAll('button[data-action]')].find((candidate) =>
        candidate.dataset.action === action.action && candidate.dataset.value === action.value)?.focus({ preventScroll: true });
    }
    if (issueFilter) content.querySelector(`#issue-filters select[name="${issueFilter}"]`)?.focus({ preventScroll: true });
    if (activityFilterFocused) $('#activity-status-filter')?.focus({ preventScroll: true });
  }
  if (state.view === 'organization') renderOrganizationTree();
  if (state.chats.focusHeading) {
    const heading = content.querySelector('#chat-detail-heading');
    if (heading) {
      heading.focus({ preventScroll: true });
      state.chats.focusHeading = false;
    }
  }
  if (isChatView(state.view)) {
    if ($('#chat-first-message')) state.chats.firstMessage.mount($('#chat-first-message'), state.chats.list);
    syncExistingImageDraft();
    showChatImages(content, currentChatDraftScope(), chatRequester());
  } else showChatImages(document.createDocumentFragment(), null, null);
  const discoveryStatus = $('#chat-discovery-status');
  const chatStatuses = [...content.querySelectorAll('.chat-layout [data-chat-status]')]
    .filter(status => status.getClientRects().length).map(status => status.textContent).join('. ');
  if (discoveryStatus.textContent !== chatStatuses) discoveryStatus.textContent = chatStatuses;
}

function renderAuth() {
  return header('Connect to AI Studio', 'Enter the access token configured on this server.') +
    `<form id="auth-form" class="panel auth-panel">
      <label class="field"><span>Access token</span><input name="token" type="password" autocomplete="current-password" required></label>
      <div class="actions form-actions"><button class="button button--primary" type="submit">Connect</button></div>
    </form>`;
}

function renderWork({ work, issueRepositories = [] }) {
  const connected = issueRepositories;
  const heading = header('Work', '');
  if (!connected.length) return heading + panel('Repository issues',
    empty('No GitHub issue sources', 'Link a checkout with a GitHub remote in Organization.',
      '<button class="button" type="button" data-view="organization">Open Organization</button>'));

  const listing = state.trackerIssues;
  const filters = listing?.filters ?? defaultIssueFilters;
  const filtersActive = filters.repository !== defaultIssueFilters.repository ||
    filters.status !== defaultIssueFilters.status || filters.labels.length > 0;
  const catalog = listing?.catalog;
  const availableLabels = new Set([
    ...(catalog?.repositories ?? []).filter(source => !filters.repository || source.repository === filters.repository)
      .flatMap(source => source.labels),
    ...(listing?.page?.issues ?? []).flatMap(({ issue }) => issue.labels),
  ]);
  const labelOptions = [...availableLabels].filter(label => !filters.labels.includes(label)).sort((a, b) => a.localeCompare(b));
  const labelPlaceholder = labelOptions.length ? 'Add a label'
    : !catalog || catalog.pending ? 'Loading labels…' : catalog.error ? 'Labels unavailable' : 'No more labels';
  const controls = `<div id="issue-filters" class="issue-filters" role="group" aria-label="Filter issues">
    ${field('repository', 'Repository', 'select', { value: filters.repository,
      options: [['', 'All repositories'], ...connected.map(item => [item.alias, item.trackerRepository])] })}
    ${field('status', 'Status', 'select', { value: filters.status, options: [['open', 'Open'], ['closed', 'Closed'], ['all', 'All statuses']] })}
    ${field('label', 'Label', 'select', { value: '', options: [['', labelPlaceholder], ...labelOptions.map(label => [label, label])] })}
    ${filtersActive ? button('Clear filters', 'clear-issue-filters') : ''}
  </div>${filters.labels.length ? `<div class="actions issue-selected-labels" aria-label="Selected labels">
    ${filters.labels.map(label => `<button class="badge issue-label" data-action="remove-issue-label" data-value="${escape(label)}"
      aria-label="Remove label ${escape(label)}" type="button">${escape(label)} ×</button>`).join('')}
  </div>` : ''}`;
  let body;
  if (!listing || listing.pending) body = '<p class="loading" role="status">Loading issues…</p>';
  else if (listing.error) body = empty('Could not load issues', listing.error);
  else if (!listing.page?.issues.length) {
    body = empty(listing.errors.size ? 'No issues to show' : filtersActive ? 'No matching issues' : 'No open issues', '');
  }
  else {
    const tracked = new Map(work.filter(item => item.trackerId).map(item => [item.trackerId, item]));
    const repositoryNames = new Map(connected.map(repo => [repo.alias, repo.trackerRepository]));
    body = `<ul class="list">${listing.page.issues.map(({ repository, issue }) => {
      const execution = tracked.get(issue.id);
      const labels = issue.labels.map(label => `<button class="badge issue-label" data-action="add-issue-label"
        type="button" data-value="${escape(label)}" aria-label="Filter by label ${escape(label)}">${escape(label)}</button>`).join('');
      const meta = `<a href="${escape(issue.url)}" target="_blank" rel="noopener noreferrer">${escape(repositoryNames.get(repository) ?? repository)} #${issue.number}</a>
        ${badge(issue.state === 'open' ? 'Open' : 'Closed')}${labels}`;
      return row(issue.title, meta,
        execution ? button('View execution', 'open-work', execution.id)
          : state.sync?.role === 'follower' ? '' : button('Prepare run', 'prepare-repository-issue', `${repository}:${issue.number}`));
    }).join('')}</ul>`;
  }
  const errors = listing?.errors.size ? `<ul class="issue-source-errors" role="status">${[...listing.errors].map(([repo, error]) =>
    `<li>${escape(repo)}: ${escape(error)}</li>`).join('')}</ul>` : '';
  const hasPrevious = (listing?.index ?? 0) > 0;
  const hasNext = Boolean(listing?.page?.next);
  const pagination = !listing?.pending && (hasPrevious || hasNext) ? `<nav class="actions issue-pagination" aria-label="Issue pages">
    ${hasPrevious ? button('Previous', 'issue-page', '-1') : ''}
    <span>Page ${listing.index + 1}</span>
    ${hasNext ? button('Next', 'issue-page', '1') : ''}
  </nav>` : '';
  return heading + panel('Repository issues', controls + errors + body + pagination, button('Refresh issues', 'refresh-repository-issues'));
}

function loadRepositoryIssues(filters, { force = false, announceCount = false } = {}) {
  const connected = state.snapshot?.issueRepositories ?? [];
  if (!connected.length) {
    state.trackerIssues = null;
    return;
  }
  const previous = state.trackerIssues;
  const sources = JSON.stringify(connected.map(repo => [repo.alias, repo.trackerRepository]));
  if (!filters && !force && previous?.sources === sources) return;
  const selected = filters ?? previous?.filters ?? defaultIssueFilters;
  const reloadCatalog = force || previous?.sources !== sources;
  const catalog = reloadCatalog ? { repositories: [], pending: true, error: false } : previous.catalog;
  const listing = {
    sources, filters: { ...selected, repository: connected.some(repo => repo.alias === selected.repository) ? selected.repository : '' },
    pending: false, cursors: [null], index: 0, page: null, error: '', errors: new Map(),
    catalog,
  };
  state.trackerIssues = listing;
  return Promise.all([loadIssuePage(0, announceCount), reloadCatalog ? loadRepositoryLabels(catalog) : undefined]);
}

async function loadRepositoryLabels(catalog) {
  try {
    catalog.repositories = await api(companyUrl('/issue-labels'), 'GET', undefined, false, AbortSignal.timeout(30_000));
    catalog.error = catalog.repositories.some(source => source.error);
  } catch {
    catalog.error = true;
  } finally {
    catalog.pending = false;
    if (state.trackerIssues?.catalog === catalog && state.view === 'work') render();
  }
}

async function loadIssuePage(index, announceCount = false) {
  const listing = state.trackerIssues;
  if (!listing || listing.pending || index < 0 || index > listing.cursors.length) return;
  const cursor = index === listing.cursors.length ? listing.page?.next : listing.cursors[index];
  if (index > 0 && !cursor) return;
  listing.pending = true;
  listing.error = '';
  if (issueResetStatus.textContent) issueResetStatus.textContent = '';
  render();
  try {
    const page = await api(companyUrl('/issue-browser'), 'POST', { ...listing.filters, cursor }, false, AbortSignal.timeout(30_000));
    listing.page = page;
    listing.index = index;
    listing.cursors.splice(index, listing.cursors.length - index, cursor);
    for (const failure of page.errors) listing.errors.set(failure.repository, failure.message);
  } catch (error) {
    listing.error = error.message;
    listing.page = null;
  } finally {
    listing.pending = false;
    if (state.trackerIssues === listing && state.view === 'work') {
      render();
      const count = listing.page?.issues.length;
      if (announceCount && (count > 0 || (count === 0 && !listing.errors.size))) {
        issueResetStatus.textContent = count === 1 ? '1 issue shown' : `${count} issues shown`;
      }
    }
  }
}

function orgUnits() {
  const { departments = [], teams = [] } = state.organization ?? {};
  return [
    ...departments.map((unit) => ({ ...unit, kind: 'department' })),
    ...teams.map((unit) => ({ ...unit, kind: 'team', parentId: unit.departmentId })),
  ];
}

function orgRoles() {
  return state.organization?.roles ?? [];
}

function orgPath(id, units = orgUnits()) {
  const parts = [];
  const seen = new Set();
  let position = units.find((unit) => unit.id === id);
  while (position && !seen.has(position.id)) {
    parts.unshift(position.name);
    seen.add(position.id);
    position = units.find((unit) => unit.id === position.parentId);
  }
  return parts.join(' / ');
}

function orgKind(kind) {
  return kind === 'team' ? 'Team' : 'Department';
}

function orgScope(id) {
  return id ? orgPath(id) || 'Organization scope' : 'Company-wide';
}

function agentRole(agent) {
  return agentRoleIds(agent).map(id => orgRoles().find(role => role.id === id)?.name).filter(Boolean).join(', ') || agent.role;
}

const agentTeamIds = agent => agent.teamIds ?? (agent.teamId ? [agent.teamId] : []);
const agentRoleIds = agent => agent.roleIds ?? (agent.roleId ? [agent.roleId] : []);
const agentTeamNames = agent => agentTeamIds(agent).map(id => orgPath(id)).filter(Boolean).join(', ');

function canEditOrganization() {
  return state.sync?.role !== 'follower';
}

function contextScopeKey(entry) {
  const field = contextScopes.find((key) => entry[key]);
  return field ? `${field}:${entry[field]}` : 'company';
}

function renderOrgNode(node) {
  const expanded = !state.context.collapsed.has(node.key);
  const disclosure = node.children.length
    ? `<button type="button" class="org-disclosure" data-action="toggle-org-node" data-value="${escape(node.key)}"
        aria-expanded="${expanded}" aria-label="${expanded ? 'Collapse' : 'Expand'} ${escape(node.name)}">${expanded ? '▾' : '▸'}</button>`
    : '<span class="org-disclosure" aria-hidden="true"></span>';
  const title = node.action
    ? `<button type="button" class="open-record" data-action="${node.action}" data-value="${escape(node.id)}">${escape(node.name)}</button>`
    : `<strong>${escape(node.name)}</strong>`;
  return `<li data-org-node="${escape(node.key)}">
    <div class="org-record"><div class="org-record-name">${disclosure}${title}<span class="badge org-count">${escape(node.label)}</span>
    ${orgAddMenu(node)}</div></div>
    ${node.children.length ? `<ul class="org-children"${expanded ? '' : ' hidden'}>${node.children.map(renderOrgNode).join('')}</ul>` : ''}
  </li>`;
}

function renderOrganizationTree() {
  const target = $('#organization-tree');
  if (!target || !state.snapshot) return;
  const root = { key: 'company', name: state.snapshot.company.name, label: 'Company', children: [] };
  const nodes = new Map([[root.key, root]]);
  const add = (key, parent, item, label, action) => nodes.set(key, { key, parent, ...item, label, action, children: [] });
  const { entries, error, agentId, query, nextOffset, pending } = state.context;
  const scopedAgents = new Set((entries ?? []).map(entry => entry.scopeAgentId));
  for (const unit of orgUnits())
    add(`${unit.kind === 'department' ? 'scopeDepartmentId' : 'scopeTeamId'}:${unit.id}`,
      unit.parentId ? `scopeDepartmentId:${unit.parentId}` : root.key, unit, orgKind(unit.kind), 'open-org-unit');
  for (const role of orgRoles())
    add(`scopeRoleId:${role.id}`, role.departmentId ? `scopeDepartmentId:${role.departmentId}` : root.key, role, 'Role', 'open-org-role');
  for (const agent of state.snapshot.agents) {
    if (agent.executionWorker && !scopedAgents.has(agent.id) && agentId !== agent.id) continue;
    const [primary, ...otherTeams] = agentTeamIds(agent);
    add(`scopeAgentId:${agent.id}`, primary ? `scopeTeamId:${primary}` : root.key, agent, 'Agent', 'open-agent');
    for (const team of otherTeams)
      add(`teamAgent:${agent.id}:${team}`, `scopeTeamId:${team}`, agent, 'Agent', 'open-agent');
  }
  const aliases = new Set((state.snapshot.repositories ?? []).map(repository => repository.alias));
  for (const work of state.snapshot.work) if (work.repository) aliases.add(work.repository);
  aliases.delete(companyRepositoryAlias());
  for (const alias of [...aliases].sort((left, right) => left.localeCompare(right)))
    add(`repository:${alias}`, root.key, { id: alias, name: alias }, 'Repository', 'open-org-repository');
  for (const entry of entries ?? [])
    add(`context:${entry.id}`, contextScopeKey(entry), { id: entry.id, name: entry.title }, contextKinds[entry.kind] ?? entry.kind, 'open-context');
  for (const node of nodes.values()) {
    if (node !== root) nodes.get(node.parent)?.children.push(node);
  }
  const status = error ? `<p class="form-error context-note" role="status">${escape(error)}</p>`
    : entries === null ? '<p class="muted context-note" role="status">Loading context…</p>'
    : !entries.length && (agentId || query) ? '<p class="muted context-note" role="status">No matching context.</p>' : '';
  const markup = `<ul class="org-tree" aria-label="Company hierarchy">${renderOrgNode(root)}</ul>${status}
    ${nextOffset !== null ? `<div class="org-more">${pending ? '<span role="status">Loading more context…</span>' : button('Show more context', 'more-org-context')}</div>` : ''}`;
  if (target.dataset.markup === markup) return;
  const focused = target.contains(document.activeElement) ? document.activeElement.dataset : null;
  const openMenu = target.querySelector('.org-add-menu[open]')?.closest('[data-org-node]')?.dataset.orgNode;
  target.innerHTML = markup;
  target.dataset.markup = markup;
  if (openMenu) {
    const matchingMenu = [...target.querySelectorAll('.org-add-menu')].find(menu =>
      menu.closest('[data-org-node]')?.dataset.orgNode === openMenu);
    if (matchingMenu) matchingMenu.open = true;
  }
  if (focused?.action) [...target.querySelectorAll('button[data-action]')].find(control =>
    control.dataset.action === focused.action && control.dataset.value === focused.value)?.focus({ preventScroll: true });
}

function renderOrganization(snapshot) {
  const controls = `<div class="actions">${button('Policy proposals', 'policy-proposals')}</div>`;
  const setup = !companyRepositoryReady() && !state.contextRepository?.error
    ? `<div class="org-setup"><p class="muted">Link a company repository to start adding company configuration and context.</p>
      ${canEditOrganization() && localBrowser() ? button('Link company repository', 'context-repository') : ''}</div>` : '';
  return header('Organization', '', controls) +
    panel('Company hierarchy', `${setup}${contextSearchForm(snapshot.agents)}<div id="organization-tree"></div>`);
}

function orgAddMenu(node) {
  const [kind, id = ''] = node.key.split(':');
  if (kind === 'teamAgent') return '';
  const editable = canEditOrganization();
  const locked = !companyRepositoryReady();
  const deleteItem = editable && kind !== 'company' && !node.executionWorker;
  if (kind === 'context' || kind === 'repository') {
    if (!deleteItem) return '';
    return `<details class="org-add-menu">
      <summary aria-label="Options for ${escape(node.name)}" title="Options for ${escape(node.name)}">⋯</summary>
      <div class="org-add-items">${button('Delete', kind === 'context' ? 'delete-context' : 'delete-org-item',
        kind === 'context' ? id : node.key, 'danger')}</div>
    </details>`;
  }
  const settings = kind === 'company' && companyRepositoryAlias();
  if (!editable && !settings) return '';
  const options = [];
  if (kind === 'company' || kind === 'scopeDepartmentId') {
    options.push(['new-department', 'Department', id], ['new-role', 'Role', id]);
  }
  if (kind === 'scopeDepartmentId') options.push(['new-team', 'Team', id]);
  if (kind === 'scopeTeamId') options.push(['add-team-agent', 'Agent', id]);
  options.push(['new-context', 'Context', node.key], ['new-policy', 'Policy', node.key], ['new-prompt', 'Prompt', node.key]);
  if (kind === 'company' && localBrowser()) {
    options.push(['new-work-repository', 'Repository', '']);
  }
  const menuLabel = settings || deleteItem ? `Options for ${node.name}` : `Add under ${node.name}`;
  return `<details class="org-add-menu">
      <summary aria-label="${escape(menuLabel)}" title="${escape(menuLabel)}">⋯</summary>
      <div class="org-add-items">
        ${settings ? button('Repository settings', 'company-repository-settings') : ''}
        ${editable ? `<strong>Add</strong>
          ${options.map(([action, label, value]) => `<button type="button" data-action="${action}"
          data-value="${escape(value)}"${locked ? ' disabled' : ''}>${label}</button>`).join('')}
          ${deleteItem && !locked ? button('Delete', 'delete-org-item', node.key, 'danger') : ''}
          ${locked && !settings ? localBrowser() ? button('Link company repository', 'context-repository')
            : '<span class="muted">Link the company repository on the leader.</span>' : ''}` : ''}
      </div>
    </details>`;
}

function deleteOrganizationItem(key) {
  const [kind, id] = key.split(':');
  const target = {
    scopeDepartmentId: ['departments', orgUnits().find(unit => unit.id === id)?.name],
    scopeTeamId: ['teams', orgUnits().find(unit => unit.id === id)?.name],
    scopeRoleId: ['roles', orgRoles().find(role => role.id === id)?.name],
    scopeAgentId: ['agents', state.snapshot.agents.find(agent => agent.id === id)?.name],
    repository: ['repositories', id],
  }[kind];
  if (!target?.[1]) return;
  const [section, name] = target;
  confirmAction(`Delete ${name}?`,
    section === 'repositories' ? 'This removes the repository from the company and detaches prepared issues that have no runs. The Git repository and local checkout are preserved.'
      : 'This removes the item from the company configuration.',
    'Delete', () => mutate(companyUrl(`/organization/${section}/${encodeURIComponent(id)}`), 'DELETE', {}, 'Organization item deleted'));
}

function orgUnitForm(kind, parentId) {
  if (!canSaveCompanyConfiguration()) return;
  const department = kind === 'department';
  const options = [['', department ? 'Company' : 'Select a department'], ...orgUnits().filter((unit) => unit.kind === 'department')
    .map((unit) => [unit.id, orgPath(unit.id)])];
  const label = orgKind(kind).toLowerCase();
  openForm(`Add ${label}`, [
    field('name', 'Name', 'text', { required: true, maxLength: 160 }),
    field('parentId', 'Under', 'select', { options, value: parentId || '', required: !department }),
  ], `Add ${label}`, ({ name, parentId: parent }) =>
    mutate(companyUrl(department ? '/organization/departments' : '/organization/teams'), 'POST',
      department ? { name, parentId: parent || null } : { name, departmentId: parent }, `${orgKind(kind)} added`));
}

function orgRoleForm(departmentId) {
  if (!canSaveCompanyConfiguration()) return;
  const options = [['', 'Company-wide'], ...orgUnits().filter((unit) => unit.kind === 'department').map((unit) => [unit.id, orgPath(unit.id)])];
  openForm('Add role', [
    field('name', 'Name', 'text', { required: true, maxLength: 160 }),
    field('departmentId', 'Scope', 'select', { options, value: departmentId || '' }),
    field('workerEligible', 'Temporary staffing', 'select', { options: [['yes', 'Available to execution workers'], ['no', 'Standing agents only']] }),
    field('description', 'Description', 'textarea', { maxLength: 12000 }),
  ], 'Add role', ({ departmentId: scope, workerEligible, ...values }) =>
    mutate(companyUrl('/organization/roles'), 'POST', { ...values, departmentId: scope || null, workerEligible: workerEligible === 'yes' }, 'Role added'));
}

function openOrgUnit(id) {
  const units = orgUnits();
  const unit = units.find((entry) => entry.id === id);
  if (!unit) throw new Error('This part of the organization is no longer available.');
  const children = units.filter((entry) => entry.parentId === id);
  const roles = orgRoles().filter((role) => role.departmentId === id);
  const agents = state.snapshot.agents.filter((agent) => agentTeamIds(agent).includes(id) && !agent.executionWorker);
  const actions = canEditOrganization() ? `<div class="actions form-actions">
    ${unit.kind === 'department' ? button('Add department', 'new-department', id) + button('Add team', 'new-team', id) : button('Add agent', 'add-team-agent', id)}
    ${unit.kind === 'department' ? button('Add role', 'new-role', id) : ''}
  </div>` : '';
  openDialog(unit.name, `
    <div class="actions"><span class="badge">${escape(orgKind(unit.kind))}</span><span class="org-path">${escape(orgPath(id, units))}</span></div>
    ${unit.description ? `<p class="text-block">${escape(unit.description)}</p>` : ''}
    ${children.length ? `<div class="detail-section"><h3>Departments and teams</h3><ul class="list">${children.map((child) =>
      row(child.name, escape(orgKind(child.kind)), '', 'open-org-unit', child.id)).join('')}</ul></div>` : ''}
    ${unit.kind === 'department' ? `<div class="detail-section"><h3>Scoped roles</h3>${roles.length ? `<ul class="list">${roles.map((role) =>
      row(role.name, '', '', 'open-org-role', role.id)).join('')}</ul>` : '<p class="muted">No scoped roles yet.</p>'}</div>` : ''}
    ${unit.kind === 'team' ? `<div class="detail-section"><h3>Team agents</h3>${agents.length ? `<ul class="list">${agents.map((agent) =>
      row(agent.name, escape(agentRole(agent)), '', 'open-agent', agent.id)).join('')}</ul>` : '<p class="muted">No agents assigned yet.</p>'}</div>` : ''}
    ${actions}`);
}

function editRoleStaffing(id) {
  if (!canSaveCompanyConfiguration()) return;
  const role = orgRoles().find((entry) => entry.id === id);
  if (!role) throw new Error('This role is no longer available.');
  openForm('Temporary staffing', [
    field('workerEligible', role.name, 'select', { value: role.workerEligible === false ? 'no' : 'yes',
      options: [['yes', 'Available to execution workers'], ['no', 'Standing agents only']] }),
  ], 'Save', ({ workerEligible }) => mutate(companyUrl(`/organization/roles/${encodeURIComponent(id)}`),
    'PATCH', { workerEligible: workerEligible === 'yes' }, 'Staffing updated'));
}

function openOrgRole(id) {
  const role = orgRoles().find((entry) => entry.id === id);
  if (!role) throw new Error('This role is no longer available.');
  const agents = state.snapshot.agents.filter((agent) => agentRoleIds(agent).includes(id) && !agent.executionWorker);
  openDialog(role.name, `
    <p class="org-path">${escape(orgScope(role.departmentId))}</p>
    <div class="actions detail-meta">
      <span class="muted">${role.workerEligible === false ? 'Standing agents only' : 'Available to execution workers'}</span>
      ${canSaveCompanyConfiguration() ? button('Edit staffing', 'edit-role-staffing', id) : ''}
    </div>
    <div class="detail-section"><h3>Description</h3><p class="text-block">${escape(role.description || 'No description recorded.')}</p></div>
    <div class="detail-section"><h3>Assigned agents</h3>${agents.length ? `<ul class="list">${agents.map((agent) =>
      row(agent.name, escape(agentTeamNames(agent) || 'No team'), '', 'open-agent', agent.id)).join('')}</ul>` : '<p class="muted">No agents assigned yet.</p>'}</div>`);
}

function renderAgents({ agents }) {
  const list = agents.length ? `<ul class="list">${agents.map((agent) => row(agent.name,
    [escape(agentRole(agent)), escape(agentTeamNames(agent)), agent.parentId ? `Reports to ${escape(agentName(agent.parentId))}` : ''].filter(Boolean).join(' · '),
    agent.executionWorker ? badge('worker') : '', 'open-agent', agent.id)).join('')}</ul>`
    : empty('No agents yet', 'Add an agent so you can assign it work.', button('Add agent', 'new-agent', '', 'primary'), '◈');
  return header('Agents', 'Assign agents to teams and define how they work.',  button('+ Add agent', 'new-agent', '', 'primary')) + panel('Company roster', list);
}

function party(type, key) {
  if (type === 'agent') return agentName(key);
  if (type === 'human') return key === 'operator' || !key ? 'Operator' : key;
  return key || type || 'Studio';
}

function messageRows(messages) {
  return `<ul class="list">${messages.map((message) => {
    const body = String(message.body || '').trim();
    const preview = body.split('\n')[0].slice(0, 100);
    return row(preview + (body.length > preview.length ? '…' : ''), `${escape(party(message.fromType, message.fromId))} → ${escape(party(message.toType, message.toId))}`, message.syncStatus ? badge(message.syncStatus) : `<time class="subtext" datetime="${escape(message.createdAt)}">${escape(time(message.createdAt))}</time>`, 'open-message', message.id);
  }).join('')}</ul>`;
}

function chatState() {
  return { list: null, selected: '', thread: null, pane: 'history', historyScroll: 0, focusHeading: false,
    query: '', listUpdated: null, listFailed: false, listPending: false,
    mention: null, older: [], cursor: null, error: '', detailRequest: null, historyRestore: null,
    earlierRequest: null, earlierFailed: false, newPosts: 0, hideEpoch: 0, olderReplies: new Map(), reconnecting: false };
}

function chatDraftKey(scope, thread) {
  return scope && thread ? `${scope}${thread}:draft` : '';
}

function currentChatDraftScope() {
  if (state.view === 'chat') return chatDraftScope(state.chatGuest.company, state.chatGuest.actor ?? state.chats.list?.id);
  return chatDraftScope(state.companyId, state.chats.list?.id);
}

function activeChatDraftKey() {
  return chatDraftKey(currentChatDraftScope(), state.chats.selected);
}

function existingChatImages() {
  const scope = currentChatDraftScope();
  return scope && state.chats.selected ? chatImages(scope, state.chats.selected, 'thread', chatRequester()) : null;
}

function directImageRecipients(draft) {
  const members = state.chats.thread?.members ?? [];
  const agents = members.filter(member => member.kind === 'agent');
  if (members.length === 2 && agents.length === 1) return agents;
  return agents.filter(member => {
    if (draft.asks.includes(member.id)) return true;
    const name = member.name.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
    const selected = draft.mentions?.[member.name];
    return (!selected || selected === member.id) &&
      new RegExp(`(?<!\\S)@${name}(?=$|[\\s.,!?:;)])`, 'iu').test(draft.body);
  });
}

function syncExistingImageDraft() {
  const images = existingChatImages();
  const form = $('#chat-composer');
  if (!form || !images) return;
  const draft = getChatDraft(activeChatDraftKey());
  if (!images.loading && Boolean(draft.hasImages) !== Boolean(images.ids.length)) {
    draft.hasImages = Boolean(images.ids.length);
    storeChatDraft(activeChatDraftKey(), draft);
    const badge = content.querySelector(`[data-draft-thread="${CSS.escape(state.chats.selected)}"]`);
    if (badge) badge.hidden = !hasChatDraft(draft);
  }
  const requested = directImageRecipients(draft);
  const unsupported = draft.attachmentReview?.unsupported ?? requested.filter(agent => !agent.canReceiveImages).map(agent => agent.id);
  const capable = draft.attachmentReview?.capable ?? requested.filter(agent => agent.canReceiveImages).map(agent => agent.id);
  const review = $('#chat-image-review');
  const agents = state.chats.thread?.members ?? [];
  const statuses = agents.filter(agent => unsupported.includes(agent.id) || capable.includes(agent.id)).map(agent =>
    `<p>${escape(agent.name)} ${unsupported.includes(agent.id) ? 'can receive text only.' : 'can receive images.'}</p>`).join('');
  const textOnly = unsupported.length > 0 && draft.body.trim() && !draft.operation;
  const notice = images.ids.length && !draft.editingImages ? statuses +
    (textOnly ? `<div class="actions">${button('Keep editing', 'chat-edit-images')}${button('Send text only', 'chat-send-text')}</div>` : '') : '';
  if (review.dataset.markup !== notice) {
    review.dataset.markup = notice;
    review.innerHTML = notice;
  }
  $('#chat-send').disabled = chatSends.has(activeChatDraftKey()) || (!draft.operation &&
    (!images.ready || (!draft.body.trim() && !images.ids.length) || (images.ids.length > 0 && unsupported.length > 0)));
  const discard = $('#chat-discard-draft');
  if (discard) discard.disabled = Boolean(draft.operation) || !(hasChatDraft(draft) || images.ids.length);
}

function getChatDraft(key) {
  return readChatDraft(key) ?? { body: '', asks: [], revision: null, operation: null, rejected: false, saved: [] };
}

function hasChatDraft(draft) {
  return Boolean(draft.body || draft.asks.length || draft.operation || draft.saved.length || draft.attachmentReview || draft.hasImages);
}

function storeChatDraft(key, draft) {
  saveChatDraft(key, hasChatDraft(draft) ? draft : null);
}

function editChatDraft(changes) {
  const { selected } = state.chats;
  const key = chatDraftKey(currentChatDraftScope(), selected);
  const draft = { ...getChatDraft(key), ...changes, attachmentReview: null, editingImages: false, revision: crypto.randomUUID() };
  storeChatDraft(key, draft);
  const row = content.querySelector(`[data-draft-thread="${CSS.escape(selected)}"]`);
  if (row) row.hidden = !hasChatDraft(draft);
  const discard = $('#chat-discard-draft');
  if (discard) discard.disabled = !hasChatDraft(draft) || Boolean(draft.operation);
  const send = $('#chat-send');
  if (send) syncExistingImageDraft();
  const storage = $('#chat-draft-storage');
  if (storage) storage.hidden = !chatDraftStorageFailed(key);
}

function completeChatSend(key, operation, accepted) {
  const draft = getChatDraft(key);
  if (draft.operation?.operationId !== operation.operationId) return;
  draft.operation = null;
  if (draft.revision === operation.revision) {
    draft.rejected = !accepted;
    if (accepted) {
      draft.body = '';
      draft.asks = [];
      draft.mentions = {};
      if (key === chatDraftKey(currentChatDraftScope(), state.chats.selected)) state.chats.mention = null;
    }
  } else if (!accepted) {
    draft.saved = [...draft.saved, { body: operation.originalBody, asks: operation.askAgents, rejected: true }];
  }
  storeChatDraft(key, draft);
}

function changeSavedChatRevision(index, edit) {
  const key = chatDraftKey(currentChatDraftScope(), state.chats.selected);
  const draft = getChatDraft(key);
  const revision = draft.saved[index];
  if (!revision) return;
  draft.saved = draft.saved.filter((_, position) => position !== index);
  if (edit) {
    if (draft.body || draft.asks.length)
      draft.saved.push({ body: draft.body, asks: draft.asks, rejected: draft.rejected });
    Object.assign(draft, revision, { revision: crypto.randomUUID() });
    state.chats.mention = null;
  }
  storeChatDraft(key, draft);
  render();
  if (edit) $('#chat-draft')?.focus();
}

function announceChatSend(message) {
  $('#chat-announcement').textContent = message;
}

async function sendChatDraft(textOnly = false) {
  const chat = state.chats;
  const thread = chat.selected;
  const key = chatDraftKey(currentChatDraftScope(), thread);
  const request = chatRequester();
  const draft = getChatDraft(key);
  const retry = Boolean(draft.operation);
  const images = existingChatImages();
  const attachmentIds = images?.ids ?? [];
  if (!key || chatSends.has(key) || (!retry && (textOnly ? !draft.body.trim() :
    (!images?.ready || (!draft.body.trim() && !attachmentIds.length) || $('#chat-send')?.disabled)))) return;
  const operation = draft.operation ?? { operationId: crypto.randomUUID(), revision: draft.revision,
    originalBody: draft.body, body: draft.body.trim(), askAgents: draft.asks,
    attachmentIds: textOnly ? [] : attachmentIds, submittedImages: attachmentIds, mentions: draft.mentions };
  const path = `/${thread}`;
  const lookup = () => request(`${path}?operationId=${operation.operationId}`);
  const visible = () => state.chats === chat && chat.selected === thread && ['chat', 'inbox'].includes(state.view);
  const finish = accepted => {
    if (getChatDraft(key).operation?.operationId !== operation.operationId) return;
    completeChatSend(key, operation, accepted);
    if (accepted) void images?.clear(operation.submittedImages ?? []);
    if (visible()) announceChatSend(accepted ? 'Message sent.' : 'Message wasn’t sent.');
  };
  storeChatDraft(key, { ...draft, operation, rejected: false });
  chatSends.set(key, retry ? 'checking' : 'sending');
  announceChatSend(retry ? 'Checking delivery.' : 'Sending message.');
  render();
  try {
    const previous = retry ? await lookup() : null;
    const payload = { operationId: operation.operationId, body: operation.body,
      askAgents: operation.askAgents, attachmentIds: operation.attachmentIds, mentions: operation.mentions };
    const result = previous?.postId ? { id: previous.postId } : await request(path, payload);
    if (result.attachmentReview) {
      const current = getChatDraft(key);
      storeChatDraft(key, { ...current, operation: null, attachmentReview: result.attachmentReview, editingImages: false });
      return;
    }
    if (!result.id) throw new Error('Missing delivery acknowledgement.');
    finish(true);
  } catch (error) {
    const rejected = retry ? [400, 413, 422] : [400, 401, 403, 404, 413, 422, 429];
    if (rejected.includes(error.status)) {
      finish(false);
    } else {
      chatSends.set(key, 'checking');
      if (visible()) {
        announceChatSend('Checking delivery.');
        render();
      }
      const receipt = await lookup().catch(() => null);
      if (receipt?.postId) finish(true);
      else if (visible()) announceChatSend('Delivery unconfirmed. Retry delivery to check again.');
    }
  } finally {
    chatSends.delete(key);
    if (state.chats === chat && ['chat', 'inbox'].includes(state.view)) {
      render();
      await refreshChats();
    }
  }
}

function chatRequester() {
  const token = state.view === 'chat' ? state.chatGuest.token : state.token;
  const company = state.view === 'chat' ? state.chatGuest.company : state.companyId;
  return (path, body, signal) => sendChatRequest(company, token, path, body, signal);
}

function chatRequest(path, body) {
  return chatRequester()(path, body);
}

async function sendChatRequest(company, token, path = '', body, signal) {
  const route = path === '/session' ? path : `/${encodeURIComponent(company)}${path}`;
  const response = await fetch(`/api/chats${route}`, {
    method: body ? 'POST' : 'GET',
    headers: { ...(body ? { 'Content-Type': 'application/json' } : {}), ...(token ? { Authorization: `Bearer ${token}` } : {}) },
    ...(body ? { body: JSON.stringify(body) } : {}),
    signal: signal ? AbortSignal.any([signal, AbortSignal.timeout(10_000)]) : AbortSignal.timeout(10_000),
  });
  const result = await response.json();
  if (!response.ok) throw Object.assign(new Error(result.error || 'Could not load chats.'), { status: response.status });
  return result;
}

async function refreshGuestChats() {
  const guest = state.chatGuest;
  if (!guest.token) return render();
  if (!guest.company) {
    if (guest.pending) return;
    guest.pending = true;
    try {
      const session = await chatRequest('/session');
      if (!session.companyId) throw new Error('Use your personal chat token.');
      if (state.chatGuest !== guest) return;
      guest.company = session.companyId;
      guest.actor = session.id;
      guest.error = '';
      sessionStorage.setItem('ai-studio-chat-token', guest.token);
      render();
    } catch (error) {
      guest.error = error.message;
      guest.token = '';
      sessionStorage.removeItem('ai-studio-chat-token');
    } finally {
      guest.pending = false;
    }
  }
  if (guest.company) await refreshChats();
  else render();
}

function chatIsCurrent(chat) {
  return state.chats === chat && ['inbox', 'chat'].includes(state.view);
}

async function refreshChats(detailOnly = false) {
  const chat = state.chats;
  const request = chatRequester();
  await Promise.all([detailOnly ? null : refreshChatList(chat, request), refreshChatDetail(chat, request)]);
}

async function refreshChatList(chat, request) {
  if (chat.listPending) return;
  chat.listPending = true;
  const hideEpoch = chat.hideEpoch;
  try {
    const list = await request();
    if (state.chats !== chat || chat.hideEpoch !== hideEpoch) return;
    chat.list = list;
    const scope = currentChatDraftScope();
    for (const [id, cursor] of Object.entries(list.hiddenThrough ?? {})) {
      if (scope && cursor && readChatDraft(`${scope}${id}:hidden-through`) !== cursor)
        void chatImages(scope, id, 'thread', request).clear();
      applyChatHideCursor(scope, id, cursor);
    }
    chat.listUpdated = new Date();
    chat.listFailed = false;
  } catch {
    chat.listFailed = true;
  } finally {
    chat.listPending = false;
    if (chatIsCurrent(chat)) render();
  }
}

async function refreshChatDetail(chat, request) {
  const selected = chat.selected;
  if (!selected || !chat.list || chat.detailRequest) return;
  const load = {};
  chat.detailRequest = load;
  const current = () => state.chats === chat && chat.detailRequest === load;
  try {
    const thread = await request(`/${selected}`);
    if (!current()) return;
    const opening = !chat.thread;
    let arriving = [];
    if (opening) chat.cursor = thread.older;
    else if (!chat.thread.posts.length) {
      chat.cursor = thread.older;
      arriving = thread.posts;
    } else arriving = await mergeChatUpdates(chat, thread, request, current);
    if (!current()) return;
    for (const reply of thread.replySnapshots ?? []) {
      const known = chat.olderReplies.get(reply.turnId);
      if (known && known.sequence <= reply.sequence) chat.olderReplies.set(reply.turnId, reply);
    }
    chat.thread = thread;
    if (chatIsCurrent(chat) && chat.pane === 'detail' && !chat.firstMessage?.active)
      announceCompletedChatReplies(arriving, thread.replySnapshots);
    chat.reconnecting = false;
    chat.error = '';
    const scope = currentChatDraftScope();
    const key = chatDraftKey(scope, selected);
    const { operation } = getChatDraft(key);
    if (operation && thread.posts.some(post => post.operationId === operation.operationId)) {
      completeChatSend(key, operation, true);
      void chatImages(scope, selected, 'thread', request).clear(operation.submittedImages ?? []);
      if (chatSends.has(key)) announceChatSend('Message sent.');
    }
    if (opening) {
      restoreChatReadingPosition(chat, selected, request);
      if (operation && getChatDraft(key).operation && !chatSends.has(key)) {
        request(`/${selected}?operationId=${operation.operationId}`).then(receipt => {
          if (receipt.postId) {
            completeChatSend(key, operation, true);
            void chatImages(scope, selected, 'thread', request).clear(operation.submittedImages ?? []);
            if (chatIsCurrent(chat)) render();
          }
        }).catch(() => {});
      }
    }
  } catch (error) {
    if (!current()) return;
    if (error.status === 404) {
      Object.assign(chat, { thread: null, older: [], cursor: null, historyRestore: null, earlierRequest: null });
    }
    chat.reconnecting = Boolean(chat.thread);
    chat.error = error.status === 404 ? 'This chat is unavailable.' : 'Try again to get the latest messages.';
  } finally {
    if (current()) {
      chat.detailRequest = null;
      if (chatIsCurrent(chat)) {
        render();
        if (chat.focusComposer && chat.thread?.chat.id === chat.focusComposer && !chat.firstMessage?.active) {
          $('#chat-draft')?.focus();
          chat.focusComposer = null;
        }
      }
    }
  }
}

async function mergeChatUpdates(chat, thread, request, current) {
  const last = chat.thread.posts.at(-1)?.id;
  if (last === thread.posts.at(-1)?.id) return [];
  // Bridge the gap if more than one page arrived while this tab was away.
  let page = thread;
  const bridge = [];
  while (current() && last && !page.posts.some(post => post.id === last) && page.older) {
    page = await request(`/${chat.selected}?before=${encodeURIComponent(page.older)}`);
    bridge.unshift(...page.posts);
  }
  if (!current()) return;
  const arriving = [...bridge, ...thread.posts];
  const index = arriving.findIndex(post => post.id === last);
  const timeline = $('#chat-timeline');
  if (index >= 0 && (timeline?.clientHeight ? !chatReadingPosition(timeline)?.follow
    : readChatDraft(chatPositionKey(chat.selected))?.postId)) {
    chat.newPosts += arriving.length - index - 1;
  }
  const latestIds = new Set(thread.posts.map(post => post.id));
  chat.older = [...new Map([...chat.older, ...chat.thread.posts, ...bridge]
    .filter(post => !latestIds.has(post.id)).map(post => [post.id, post])).values()];
  return index >= 0 ? arriving.slice(index + 1) : [];
}

function announceCompletedChatReplies(posts, replies = []) {
  const completed = new Set(replies.filter(reply => reply.state === 'completed').map(reply => reply.finalPostId));
  const announcements = posts.filter(post => completed.has(post.id)).map(post => {
    const line = document.createElement('p');
    line.textContent = `${post.authorName}: ${post.body}`;
    return line;
  });
  if (announcements.length) $('#chat-reply-announcement').replaceChildren(...announcements);
}

function selectChat(id, focusComposer = false) {
  const chat = state.chats;
  chat.firstMessage?.close();
  chat.focusComposer = focusComposer ? id : null;
  if (chat.selected !== id) {
    saveChatReadingPosition($('.chat-timeline'));
    Object.assign(chat, { selected: id, thread: null, older: [], cursor: null, mention: null, error: '',
      detailRequest: null, earlierRequest: null, earlierFailed: false, historyRestore: null, positionNotice: '', newPosts: 0, olderReplies: new Map(), reconnecting: false });
    announceChatSend('');
    $('#chat-reply-announcement').replaceChildren();
  } else if (chat.pane === 'history' && chat.thread && !chat.historyRestore?.pending) {
    restoreChatReadingPosition(chat, id, chatRequester());
  }
  const history = content.querySelector('.chat-history-scroll');
  if (history?.clientHeight) chat.historyScroll = history.scrollTop;
  chat.pane = 'detail';
  chat.focusHeading = !focusComposer;
  render();
  if (chat.thread) return;
  return refreshChats();
}

function moveAfterHide(chat, id, previous) {
  const visible = new Set(chat.list.threads.map(item => item.id));
  const index = previous.findIndex(item => item.id === id);
  const next = previous.slice(index + 1).find(item => visible.has(item.id));
  const prior = index >= 0 && previous.slice(0, index).reverse().find(item => visible.has(item.id));
  const successor = (next || prior || chat.list.threads[0])?.id ?? '';
  if (successor) selectChat(successor);
  else Object.assign(chat, { selected: '', thread: null, older: [], cursor: null, pane: 'history', detailRequest: null });
}

function focusChatAfterHide(chat) {
  const row = [...content.querySelectorAll('.chat-list-item')].find(item => item.dataset.value === chat.selected);
  (row ?? content.querySelector('[data-action="chat-new"]'))?.focus();
}

function hideChat(id) {
  const chat = state.chats;
  const thread = chat.thread;
  if (id !== chat.selected || thread?.chat.id !== id || chatSends.has(activeChatDraftKey())) return;

  const form = $('#chat-hide-form');
  const cancel = $('#chat-hide-cancel');
  const submit = $('#chat-hide-submit');
  const title = $('#chat-hide-title');
  const error = $('#chat-hide-error');
  const lastSeen = thread.posts.at(-1)?.id ?? null;
  let pending = false;
  title.textContent = `Hide “${thread.chat.title}” for me?`;
  $('#chat-hide-members').textContent = thread.members.map(member => member.name).join(', ');
  $('#chat-hide-activity').textContent = `Latest activity · ${time(thread.chat.updatedAt)}`;
  error.textContent = '';
  submit.textContent = 'Hide for me';
  const restoreFocus = () => {
    if (state.chats !== chat || !['inbox', 'chat'].includes(state.view)) return;
    if (chat.selected === id) $('#chat-more-summary')?.focus();
    else focusChatAfterHide(chat);
  };
  cancel.onclick = () => {
    chatHideDialog.close();
    restoreFocus();
  };
  chatHideDialog.oncancel = event => {
    event.preventDefault();
    if (!pending) cancel.click();
  };
  chatHideDialog.onkeydown = event => {
    if (event.key !== 'Tab') return;
    const from = event.shiftKey ? cancel : submit;
    if (pending || document.activeElement === from) {
      event.preventDefault();
      if (!pending) (event.shiftKey ? submit : cancel).focus();
    }
  };
  form.onsubmit = async event => {
    event.preventDefault();
    if (pending || state.chats !== chat) return;
    pending = true;
    cancel.disabled = submit.disabled = true;
    error.textContent = '';
    submit.textContent = 'Hiding…';
    title.focus();
    try {
      const result = await chatRequest(`/${id}/hide`, { lastSeen });
      if (state.chats !== chat || !chatHideDialog.open) return;
      chat.hideEpoch++;
      chat.detailRequest = null;
      if (!result.visible) {
        chat.list.hiddenThrough = { ...chat.list.hiddenThrough, [id]: result.hiddenThrough };
        const scope = currentChatDraftScope();
        applyChatHideCursor(scope, id, result.hiddenThrough);
        if (scope) void chatImages(scope, id, 'thread', chatRequester()).clear();
        const previous = chat.list.threads;
        chat.list.threads = previous.filter(item => item.id !== id);
        if (chat.selected === id) moveAfterHide(chat, id, previous);
      }
      chatHideDialog.close();
      render();
      restoreFocus();
      toast(result.visible ? 'A new message kept this chat in your list.' : 'Chat hidden for you.');
      await refreshChats();
    } catch {
      error.textContent = 'Couldn’t hide this chat';
      submit.textContent = 'Retry';
      submit.disabled = false;
      submit.focus();
    } finally {
      pending = false;
      cancel.disabled = submit.disabled = false;
    }
  };
  chatHideDialog.showModal();
  cancel.focus();
}

function showChatHistory(resumeId) {
  const chat = state.chats;
  saveChatReadingPosition($('.chat-timeline'));
  chat.firstMessage?.close();
  chat.pane = 'history';
  chat.focusHeading = false;
  chat.focusComposer = null;
  render();
  const row = [...content.querySelectorAll('.chat-list-item')].find(item => item.dataset.value === chat.selected);
  const resume = [...content.querySelectorAll('[data-action="chat-resume-first"]')]
    .find(button => button.dataset.value === resumeId);
  const target = resume ?? (resumeId === undefined ? row : null) ?? content.querySelector('[data-action="chat-new"]');
  target?.focus({ preventScroll: target !== resume });
  if (target === row && row) {
    const rail = row.closest('.chat-history-scroll');
    const item = row.getBoundingClientRect();
    const bounds = rail.getBoundingClientRect();
    if (item.top < bounds.top) rail.scrollTop += item.top - bounds.top;
    else if (item.bottom > bounds.bottom) rail.scrollTop += item.bottom - bounds.bottom;
  }
}

function chatPositionKey(thread) {
  const scope = currentChatDraftScope();
  return scope && thread ? `${scope}${thread}:position` : '';
}

function chatReadingPosition(timeline, anchorOnly = false) {
  if (!timeline?.clientHeight) return null;
  const remaining = timeline.scrollHeight - timeline.scrollTop - timeline.clientHeight;
  if (!anchorOnly && remaining <= 48) return { follow: true };
  const top = timeline.getBoundingClientRect().top;
  const post = [...timeline.querySelectorAll('[data-post-id]')].find(row => row.getBoundingClientRect().bottom > top);
  return post ? { postId: post.dataset.postId, offset: post.getBoundingClientRect().top - top } : null;
}

function applyChatReadingPosition(timeline, position) {
  if (!timeline.clientHeight) return;
  const post = position?.postId && timeline.querySelector(`[data-post-id="${CSS.escape(position.postId)}"]`);
  if (post) timeline.scrollTop += post.getBoundingClientRect().top - timeline.getBoundingClientRect().top - position.offset;
  else timeline.scrollTop = timeline.scrollHeight;
}

function saveChatReadingPosition(timeline) {
  if (!timeline || state.chats.historyRestore?.pending) return;
  const position = chatReadingPosition(timeline);
  if (!position) return;
  const key = chatPositionKey(timeline.dataset.thread);
  const saved = readChatDraft(key);
  if (position.follow) {
    if (saved) saveChatDraft(key, null);
  } else if (position.postId !== saved?.postId || position.offset !== saved.offset) {
    saveChatDraft(key, position);
  }
}

async function restoreChatReadingPosition(chat, selected, request) {
  const position = readChatDraft(chatPositionKey(selected));
  if (!position?.postId) return;
  const restore = { thread: selected, position, pending: true };
  chat.historyRestore = restore;
  const current = () => state.chats === chat && chat.historyRestore === restore && chat.selected === selected;
  const hasPost = () => [...chat.older, ...chat.thread.posts].some(post => post.id === position.postId);
  try {
    while (current() && !hasPost() && chat.cursor) {
      const page = await request(`/${selected}?before=${encodeURIComponent(chat.cursor)}`);
      if (!current()) return;
      chat.older = [...page.posts, ...chat.older];
      chat.cursor = page.older;
    }
  } catch {
    if (current()) chat.positionNotice = 'Saved position unavailable.';
  } finally {
    if (current()) {
      if (!hasPost()) {
        chat.positionNotice = 'Saved position unavailable.';
        saveChatDraft(chatPositionKey(selected), null);
      }
      restore.pending = false;
      if (chatIsCurrent(chat)) render();
    }
  }
}

function sizeChatLayout() {
  const layout = content.querySelector('.chat-layout');
  if (!layout) return;
  const viewport = window.visualViewport;
  const height = viewport?.height ?? window.innerHeight;
  const offset = viewport?.scale === 1 && height < window.innerHeight ? -viewport.offsetTop : window.scrollY;
  layout.style.setProperty('--chat-viewport', `${height}px`);
  layout.style.setProperty('--chat-top', `${Math.max(0, layout.getBoundingClientRect().top + offset)}px`);
  const draft = layout.querySelector('[data-chat-draft]');
  if (draft) sizeChatDraft(draft);
}

function sizeChatDraft(draft) {
  draft.style.height = 'auto';
  draft.style.height = `${draft.scrollHeight + draft.offsetHeight - draft.clientHeight}px`;
}

function chatTime(value) {
  const date = new Date(value ?? '');
  if (Number.isNaN(date.valueOf())) return '';
  const format = date.toDateString() === new Date().toDateString() ? chatTimeFormat : chatDateFormat;
  return `<time datetime="${escape(value)}" title="${escape(time(value))}">${escape(format.format(date))}</time>`;
}

function chatStatus(title, message = '', action = '') {
  return `<div class="chat-state"><h3 data-chat-status>${escape(title)}</h3>${message ? `<p>${escape(message)}</p>` : ''}${action}</div>`;
}

function renderGuestChats() {
  if (state.chatGuest.company) return renderInbox();
  return header('Chats', '') + `<form id="chat-login" class="panel auth-panel">
    ${field('token', 'Personal chat token', 'password', { required: true })}
    ${state.chatGuest.error ? `<p class="form-error">${escape(state.chatGuest.error)}</p>` : ''}
    <div class="actions form-actions"><button class="button button--primary" type="submit">Join chats</button></div>
  </form>`;
}

const activeChatReply = reply => ['queued', 'working', 'responding'].includes(reply.state);

function visibleChatReplies(chat) {
  return [...new Map([...chat.olderReplies.values(), ...(chat.thread?.replySnapshots ?? [])]
    .map(reply => [reply.turnId, reply])).values()];
}

function renderChatReplies(chat) {
  if (!chat.thread.replySnapshots) {
    return chat.thread.replies.some(reply => reply.status !== 'succeeded')
      ? '<p class="subtext" role="status">Waiting for updates</p>' : '';
  }
  const status = {
    queued: 'Queued', working: 'Working', responding: 'Responding',
    failed: 'Reply failed', canceled: 'Canceled', no_reply: 'No reply',
  };
  return visibleChatReplies(chat).filter(reply => reply.state !== 'completed').map(reply => `
    <article class="chat-post" aria-live="off" data-chat-reply="${escape(reply.turnId)}" data-reply-attempt="${reply.attempt}">
      <div class="chat-post-meta"><strong>${escape(reply.agentName)}</strong>
        <span class="subtext" role="status">${chat.reconnecting && activeChatReply(reply) ? 'Interrupted · Reconnecting' : escape(status[reply.state])}</span>
      </div>
      ${reply.partialText && reply.state !== 'no_reply' ? `<p>${escape(reply.partialText)}</p>` : ''}
      ${reply.canCancel && !chat.reconnecting ? button('Stop reply', 'chat-cancel-reply', reply.turnId) : ''}
      ${reply.canRetry && !chat.reconnecting ? button('Retry reply', 'chat-retry-reply', reply.turnId) : ''}
    </article>`).join('');
}

async function controlChatReply(turnId, action) {
  const chat = state.chats;
  const selected = chat.selected;
  const reply = visibleChatReplies(chat).find(item => item.turnId === turnId);
  if (!reply) return;
  try {
    await chatRequest(`/${selected}/replies/${turnId}/${action}`, { attempt: reply.attempt });
  } finally {
    if (state.chats === chat && chat.selected === selected) await refreshChats(true);
  }
}

function renderInbox() {
  const chat = state.chats;
  const list = chat.list;
  const thread = chat.thread;
  const retry = button('Retry', 'chat-retry-list');
  const firstMessage = list ? (chat.firstMessage ??= setupFirstMessage(chat, list)) : null;
  if (firstMessage) firstMessage.mount(null, list);
  const query = chat.query.trim().toLocaleLowerCase();
  const matches = list?.threads.filter(item => !query ||
    [item.title, ...(item.participants ?? []), item.preview].some(value => value?.toLocaleLowerCase().includes(query)));
  const actions = `${list?.canAddPeople ? button('Add person', 'chat-add-person') : ''}
    ${state.view === 'chat' ? button('Sign out', 'chat-sign-out') : ''}`;
  const scope = currentChatDraftScope();
  const threads = matches?.length ? `<ul class="chat-list">${matches.map(item => `<li>
    <button class="chat-list-item" type="button" data-action="chat-select" data-value="${escape(item.id)}"${!firstMessage?.active && chat.selected === item.id ? ' aria-current="true"' : ''}>
      <span class="chat-list-meta"><strong>${escape(item.title)}</strong>${chatTime(item.updatedAt)}
        <span class="chat-draft-badge" data-draft-thread="${escape(item.id)}"${hasChatDraft(getChatDraft(chatDraftKey(scope, item.id))) ? '' : ' hidden'}>Draft</span></span>
      ${item.participants?.length ? `<span class="chat-participants">${escape(item.participants.join(' · '))}</span>` : ''}
      <span class="chat-preview">${escape(item.preview || 'No messages yet')}</span>
    </button></li>`).join('')}</ul>` : list
      ? query ? chatStatus('No results', '', button('Clear search', 'chat-clear-search'))
        : chatStatus('No chats yet', 'Choose New chat to start.')
      : chat.listFailed ? chatStatus('Couldn’t load chats', '', retry) : chatStatus('Loading chats…');
  const details = firstMessage?.active ? '<div id="chat-first-message"></div>' : thread ? renderChatThread(chat, list, thread)
    : chat.selected ? chat.error ? chatStatus('Couldn’t load chat', chat.error, button('Retry', 'chat-refresh'))
      : chatStatus('Loading chat…') : chatStatus('Select a chat');
  return `<section class="panel chat-layout" data-pane="${chat.pane}" aria-label="Chats">
    <aside class="chat-history" aria-labelledby="chat-history-heading">
      <header class="chat-history-heading"><h1 id="chat-history-heading">Chats</h1>
        ${list ? button('New chat', 'chat-new', '', 'primary') + firstMessage.actions(list)
          : '<button type="button" class="button button--primary" disabled>New chat</button>'}
        <input id="chat-search" type="text" role="searchbox" inputmode="search" autocomplete="off"
          aria-label="Search chats" placeholder="Search chats" value="${escape(chat.query)}"></header>
      <div class="chat-history-scroll">${list && chat.listFailed
        ? chatStatus('Couldn’t refresh chats', `Last updated ${time(chat.listUpdated)}.`, retry) : ''}
        ${threads}</div>
      ${actions.trim() ? `<div class="actions chat-history-actions">${actions}</div>` : ''}
    </aside>
    <section class="chat-detail" aria-label="Conversation">
      ${chat.selected && !firstMessage?.active ? `<div class="chat-back">${button('‹ Chats', 'chat-back')}</div>` : ''}
      ${details}
    </section>
  </section>`;
}

function renderChatThread(chat, list, thread) {
  const agents = thread.members.filter(member => member.kind === 'agent');
  const directAgent = thread.members.length === 2 && agents.length === 1 ? agents[0] : null;
  const memberNames = ['You', ...thread.members.filter(member => member.id !== list.id).map(member => member.name)];
  const memberSummary = memberNames.length > 4
    ? `<details class="chat-members"><summary id="chat-member-summary">${escape(memberNames.slice(0, 3).join(' · '))} · +${memberNames.length - 3} more</summary>
        <p>${escape(memberNames.join(' · '))}</p></details>`
    : `<p>${escape(memberNames.join(' · '))}</p>`;
  const posts = [...new Map([...chat.older, ...thread.posts].map(post => [post.id, post])).values()];
  const key = chatDraftKey(currentChatDraftScope(), thread.chat.id);
  const draft = getChatDraft(key);
  const delivery = chatSends.get(key);
  const pending = draft.operation && delivery === 'sending';
  return `<header class="chat-heading"><h2 id="chat-detail-heading" tabindex="-1">${escape(thread.chat.title)}</h2>${memberSummary}
      <details class="chat-more" data-thread="${escape(thread.chat.id)}"><summary id="chat-more-summary">More</summary>
        ${button('Hide for me', 'chat-hide', thread.chat.id)}
      </details></header>
    <div class="chat-thread-notices">
    ${chat.error ? chatStatus('Chat update failed', chat.error, button('Retry', 'chat-refresh')) : ''}
    ${chat.historyRestore?.pending || chat.newPosts ? `<div class="actions chat-history-notice">
      <span data-chat-status>${chat.historyRestore?.pending ? 'Restoring saved position…'
        : `${chat.newPosts} new ${chat.newPosts === 1 ? 'post' : 'posts'}`}</span>
      ${button('Jump to latest', 'chat-jump-latest')}</div>` : ''}
    ${chat.positionNotice ? `<p class="chat-history-notice" data-chat-status>${escape(chat.positionNotice)}</p>` : ''}
    </div>
    <div class="chat-timeline" role="region" aria-label="Chat messages" data-thread="${escape(thread.chat.id)}" tabindex="0" id="chat-timeline">
    ${chat.cursor && !chat.historyRestore?.pending ? button(chat.earlierFailed ? 'Retry earlier messages' : 'Earlier messages', 'chat-earlier') : ''}
    ${chat.earlierFailed ? '<p class="subtext" data-chat-status>Couldn’t load earlier messages.</p>' : ''}
    ${posts.map(post => renderChatPost(post, list.id, thread.chat.id)).join('')}
    ${pending ? `<article class="chat-post">
      <div class="chat-post-meta"><strong>You</strong><span>Sending…</span></div><p>${escape(draft.operation.body)}</p>
    </article>` : posts.length ? '' : '<p class="subtext">No messages yet</p>'}
    ${renderChatReplies(chat)}
    </div>
    <form id="chat-composer" class="chat-composer" aria-label="Compose a message">
      <textarea id="chat-draft" data-chat-draft name="body" rows="1" maxlength="20000" aria-label="Message" placeholder="Write a message or @mention someone">\n${escape(draft.body)}</textarea>
      <div id="chat-mentions">${chatMentionChoices(chat)}</div>
      <div id="chat-image-composer"></div><div id="chat-image-review" aria-live="polite"></div>
      <p id="chat-draft-storage" class="subtext" role="status"${chatDraftStorageFailed(key) ? '' : ' hidden'}>Draft only available in this tab.</p>
      ${draft.rejected ? '<p class="chat-delivery-error">Message wasn’t sent. Review the message and try again.</p>'
        : delivery === 'checking' ? '<p class="subtext">Checking delivery…</p>'
          : draft.operation && !delivery ? '<p class="chat-delivery-error">Delivery unconfirmed. Retry delivery to check for the original message.</p>' : ''}
      ${draft.saved.length ? `<details id="chat-saved-revisions"><summary>Review failed message</summary>
        ${draft.saved.map((message, index) => `<div class="chat-saved-revision">
          <p>${escape(message.body)}</p><div class="actions">
            ${button('Edit this message', 'chat-edit-revision', index)}${button('Discard this revision', 'chat-discard-revision', index)}
          </div></div>`).join('')}
      </details>` : ''}
      <div class="actions chat-send-actions">
        ${directAgent ? `<p class="subtext">${escape(directAgent.name)} ${directAgent.canReply ? 'is asked to reply.' : 'needs a conversation profile to reply.'}</p>`
          : agents.length ? `<fieldset class="chat-ask"><legend>Ask to reply</legend>
          ${agents.map((member, index) =>
            `<label><input id="chat-ask-${index}" type="checkbox" name="askAgents" value="${escape(member.id)}"${draft.asks.includes(member.id) ? ' checked' : ''}${member.canReply ? '' : ' disabled'}>
            ${escape(member.name)}${member.canReply ? '' : ' (no profile)'}</label>`).join('')}</fieldset>` : ''}
        ${agents.filter(agent => agent.chatReplyMode === 'final_only').map(agent =>
          `<p class="subtext">${escape(agent.name)} shows replies only after completion.</p>`).join('')}
        <button id="chat-discard-draft" class="button" type="button" data-action="chat-discard-draft"${hasChatDraft(draft) && !draft.operation ? '' : ' disabled'}>Discard draft</button>
        <button id="chat-send" class="button button--primary" type="submit"${delivery || (!draft.operation && !draft.body.trim()) ? ' disabled' : ''}>
          ${delivery === 'checking' ? 'Checking delivery…' : delivery === 'sending' ? 'Sending…'
            : draft.operation ? 'Retry delivery' : draft.rejected ? 'Retry' : 'Send'}</button>
      </div>
    </form>`;
}

function renderChatPost(post, identity, threadId) {
  const mine = post.kind === 'human' && post.author === identity;
  return `<article class="chat-post" data-chat-post="${escape(post.id)}" data-post-id="${escape(post.id)}">
    <div class="chat-post-meta"><strong>${escape(mine ? 'You' : post.authorName)}</strong>
    ${mine ? '<span>Sent</span>' : post.kind === 'agent' ? '<span>Agent</span>' : ''}${chatTime(post.createdAt)}</div>
    ${post.body ? `<p>${escape(post.body)}</p>` : ''}
    ${(post.images ?? []).map(image => `<figure class="chat-post-image" data-post-image="${escape(image.id)}"
      data-thread-id="${escape(threadId)}" data-image-name="${escape(image.fileName)}"
      data-image-type="${escape(image.contentType)}" data-image-size="${escape(image.byteCount)}">
      <img hidden alt="${escape(image.fileName)}"><figcaption>${escape(image.fileName)}</figcaption>
      <a hidden target="_blank" rel="noopener">View full size</a> <a hidden download="${escape(image.fileName)}">Download</a>
      <span role="status" class="subtext">Loading image…</span></figure>`).join('')}
  </article>`;
}

function chatMentionChoices(chat) {
  if (!chat.mention) return '';
  const matches = (chat.thread?.members ?? []).filter(member => member.id !== chat.list?.id &&
    member.name.toLowerCase().includes(chat.mention.query)).slice(0, 8);
  return matches.length ? `<div class="actions chat-mentions" aria-label="Mention participants">${matches.map(member =>
    button(`@${member.name}`, 'chat-mention', member.id)).join('')}</div>` : '';
}

function openFirstChat(id) {
  const chat = state.chats;
  if (chat.firstMessage) {
    chat.pane = 'detail';
    chat.focusHeading = false;
    chat.focusComposer = null;
    chat.firstMessage.open(id);
  }
}

function setupFirstMessage(chat, list) {
  const request = chatRequester();
  const view = state.view;
  return new FirstMessage({
    imageScope: currentChatDraftScope(),
    scope: `${state.view === 'chat' ? state.chatGuest.company : state.companyId}:${list.id}`,
    request,
    escape,
    back: resumeId => showChatHistory(resumeId ?? ''),
    render,
    sizeDraft: sizeChatDraft,
    navigate: (id, active) => {
      if (state.chats !== chat || state.view !== view) return;
      if (active) selectChat(id, true);
      else refreshChats();
    },
  });
}

function chatPersonForm() {
  openForm('Add person', [field('name', 'Name', 'text', { required: true, maxLength: 160 })], 'Create personal token', async ({ name }) => {
    const { token } = await chatRequest('/people', { name });
    openDialog('Personal chat token', `<p>Give ${escape(name)} this token and the <a href="#chat" target="_blank" rel="noopener">personal chat sign-in page</a>.</p>
      <textarea id="relay-token" class="secret" aria-label="Personal chat token" readonly>${escape(token)}</textarea>
      <div class="actions form-actions">${button('Copy token', 'copy-token')}</div>`);
    await refreshChats();
  });
}

function contextUrl(id = '') {
  return companyUrl('/context' + (id ? `/${encodeURIComponent(id)}` : ''));
}

function contextScope(entry) {
  if (entry.scopeAgentId) return `Agent · ${agentName(entry.scopeAgentId)}`;
  if (entry.scopeDepartmentId) return `Department · ${orgScope(entry.scopeDepartmentId)}`;
  if (entry.scopeTeamId) return `Team · ${orgScope(entry.scopeTeamId)}`;
  if (entry.scopeRoleId) return `Role · ${orgRoles().find((role) => role.id === entry.scopeRoleId)?.name || 'Organization role'}`;
  return 'Company-wide';
}

function localBrowser() {
  return ['localhost', '127.0.0.1', '[::1]'].includes(location.hostname);
}

function companyRepositoryAlias() {
  return state.contextRepository?.alias ?? state.snapshot?.company.contextRepoAlias;
}

function companyRepositoryReady() {
  const revision = state.contextRepository?.revision ?? state.snapshot?.company.contextRepoRevision;
  return Boolean(companyRepositoryAlias() && revision && (!localBrowser() || state.contextRepository?.path));
}

function canSaveCompanyConfiguration() {
  if (canEditOrganization() && companyRepositoryReady()) return true;
  openDialog('Company repository required', `<p>Link the company repository on the leader before saving company configuration.</p>${
    localBrowser() && canEditOrganization()
      ? `<div class="actions form-actions">${button('Link company repository', 'context-repository')}</div>` : ''
  }`);
  return false;
}

function openOrgRepository(alias) {
  const repository = state.contextRepository;
  const isContext = alias === (repository?.alias ?? state.snapshot.company.contextRepoAlias);
  const runners = state.snapshot.runners.filter(runner => runner.repositories?.includes(alias));
  const workRepository = state.snapshot.repositories?.find(entry => entry.alias === alias);
  const issueRepository = state.snapshot.issueRepositories?.find(entry => entry.alias === alias);
  const rows = isContext ? [
    ['Current commit', repository?.revision ?? state.snapshot.company.contextRepoRevision],
    ['Local checkout', repository?.path],
    ['GitHub Issues', issueRepository?.trackerRepository],
  ].filter(([, value]) => value) : [];
  openDialog(isContext ? `${state.snapshot.company.name} repository settings` : alias, `
    ${rows.length ? `<div class="repo-config">${rows.map(([label, value]) =>
      `<div class="repo-pair"><span>${escape(label)}</span><code>${escape(value)}</code></div>`).join('')}</div>` : ''}
    ${isContext && repository?.error ? `<p class="form-error">${escape(repository.error)}</p>` : ''}
    ${!isContext && workRepository ? `<div class="detail-section"><h3>Agent checkout</h3>
      <p>${workRepository.sparsePaths?.length ? 'Sparse checkout' : 'Full checkout'}</p>
      ${workRepository.sparsePaths?.length
        ? `<ul>${workRepository.sparsePaths.map(path => `<li><code>${escape(path)}</code></li>`).join('')}</ul>` : ''}
      ${localBrowser() && canEditOrganization() ? button('Edit checkout scope', 'edit-checkout-scope', alias) : ''}
    </div><div class="detail-section"><h3>GitHub Issues</h3>
      <p>${escape(issueRepository?.trackerRepository ?? 'No GitHub remote detected')}</p>
    </div>` : ''}
    <div class="detail-section"><h3>Runners</h3>
      ${runners.length ? `<ul class="list">${runners.map(runner => row(runner.name, '', badge(runnerOnline(runner) ? 'online' : 'offline'),
        'open-runner', runner.id)).join('')}</ul>` : '<p class="muted">No runners advertise this repository yet.</p>'}
    </div>
    ${localBrowser() ? `<div class="actions form-actions">${isContext
      ? button('Link local checkout', 'context-repository')
      : button('Link local checkout', 'new-work-repository', alias)}</div>` : ''}`);
}

function checkoutScopeForm(alias) {
  const repository = state.snapshot.repositories?.find(entry => entry.alias === alias);
  if (!repository || !canSaveCompanyConfiguration()) return;
  openForm('Edit checkout scope', [
    field('directories', 'Sparse checkout directories', 'textarea', {
      value: (repository.sparsePaths ?? []).join('\n'),
      hint: 'Enter one repository-relative directory per line. Leave blank for a full checkout.',
    }),
  ], 'Save checkout scope', values => mutate(companyUrl('/work-repositories'), 'PATCH', {
    alias, sparsePaths: values.directories.split('\n').map(line => line.trim()).filter(Boolean),
  }, 'Checkout scope saved'));
}

function workRepositoryForm(alias) {
  if (!alias && !canSaveCompanyConfiguration()) return;
  openForm(alias ? 'Link local checkout' : 'Link work repository', [
    alias ? `<p class="muted">Choose this computer’s checkout for <strong>${escape(alias)}</strong>.</p>`
      : '<p class="muted">Choose a local Git checkout. AI Studio uses its GitHub remote to find issues.</p>',
    `<div data-checkout-picker>
      <div class="checkout-selection">
        ${button('Choose folder…', 'choose-checkout')}
        <p class="subtext checkout-path" data-selected-checkout>No folder selected</p>
      </div>
      <input type="hidden" name="path">
      <p class="subtext checkout-status" data-checkout-status role="status"></p>
    </div>`,
  ], alias ? 'Link checkout' : 'Add repository', values => {
    if (!values.path?.trim()) throw new Error('Choose a local Git checkout.');
    return mutate(companyUrl('/work-repositories'), 'POST', {
      ...values, ...(alias ? { alias } : {}),
    }, 'Work repository linked');
  });
}

function contextRepositoryForm() {
  const path = state.contextRepository?.path ?? '';
  openForm('Link company repository', [
    `<p class="muted">${companyRepositoryAlias()
      ? 'Choose this computer’s checkout of the company repository for context and shared skills.'
      : 'Choose an existing Git checkout or an empty folder. AI Studio can initialize the company repository for you.'}</p>`,
    checkoutPicker(path),
  ], 'Link checkout', values => {
    if (!values.path) throw new Error('Select a Git checkout first.');
    return saveCompanyRepository(values, 'Company repository linked');
  });
}

function checkoutPicker(path = '', required = true) {
  return `<div data-checkout-picker>
    <div class="checkout-selection">
      ${field('path', 'Local Git checkout', 'text', { value: path, required, maxLength: 1600, placeholder: 'Paste an absolute folder path' })}
      ${button('Choose folder…', 'choose-checkout')}
    </div>
    <p class="subtext checkout-status" data-checkout-status role="status"></p>
  </div>`;
}

async function chooseCheckout() {
  const picker = dialog.querySelector('[data-checkout-picker]');
  if (!picker || !dialog.open) return;
  const choose = picker.querySelector('[data-action=choose-checkout]');
  const status = picker.querySelector('[data-checkout-status]');
  const path = picker.querySelector('[name=path]');
  const abort = new AbortController();
  const cancel = () => abort.abort();
  choose.disabled = true;
  status.textContent = 'Waiting for the system folder picker…';
  dialog.addEventListener('close', cancel, { once: true });
  path.addEventListener('input', cancel, { once: true });
  try {
    const folder = await api('/local-folders/pick', 'POST', {}, false, abort.signal);
    if (!abort.signal.aborted && folder.path) {
      path.value = folder.path;
      showSelectedCheckout(picker);
    }
    status.textContent = '';
  } catch (error) {
    status.textContent = abort.signal.aborted ? '' : error.message +
      (path.type === 'hidden' ? '' : ' You can enter the folder path manually.');
  } finally {
    dialog.removeEventListener('close', cancel);
    path.removeEventListener('input', cancel);
    choose.disabled = false;
    if (!abort.signal.aborted && picker.isConnected && dialog.open) {
      (path.getClientRects().length ? path : choose).focus();
    }
  }
}

function showSelectedCheckout(picker) {
  const summary = picker.querySelector('[data-selected-checkout]');
  if (summary) summary.textContent = picker.querySelector('[name=path]').value.trim() || 'No folder selected';
}

async function saveCompanyRepository(values, message) {
  const company = state.companyId;
  const repository = await mutate(companyUrl('/context-repository'), 'POST', values, message);
  if (company === state.companyId) {
    state.contextRepository = repository;
    render();
    await refreshContext(true);
  }
}

function contextSearchForm(agents) {
  const context = state.context;
  const options = [['', 'All company context'], ...agents.map(({ id, name }) => [id, name])];
  return `<form id="context-search" class="context-search" role="search" aria-label="Search context">
    <label class="field"><span>Search context</span>
      <input name="q" type="search" placeholder="Search titles and content" maxlength="500"
        data-company="${escape(state.companyId)}" data-query="${escape(context.query)}" value="${escape(context.query)}">
    </label>
    ${field('agentId', 'Visible to', 'select', { options, value: context.agentId })}
    <button class="button" type="submit">Search</button>
  </form>`;
}

async function refreshContext(force = false, more = false) {
  if (state.view !== 'organization' || !state.snapshot) return;
  const context = state.context;
  if (more && (context.pending || context.nextOffset === null)) return;
  if (!force && !more && (context.pending || context.expandedPages || Date.now() - context.loadedAt < 15_000)) return;
  context.pending = true;
  const offset = more ? context.nextOffset : 0;
  const revision = ++context.revision;
  const data = new URLSearchParams({ offset });
  if (context.query) data.set('q', context.query);
  if (context.agentId) data.set('agentId', context.agentId);
  try {
    const { entries, nextOffset } = await api(`${contextUrl()}?${data}`);
    if (context.revision !== revision) return;
    context.entries = more ? [...new Map([...context.entries, ...entries].map(entry => [entry.id, entry])).values()] : entries;
    context.nextOffset = nextOffset;
    context.expandedPages = more;
    context.error = '';
  } catch (error) {
    if (context.revision === revision) context.error = error.message;
  } finally {
    if (context.revision === revision) {
      context.pending = false;
      context.loadedAt = Date.now();
      if (state.context === context) renderOrganizationTree();
    }
  }
}

let policyProposals = [];

async function openPolicyProposals() {
  const company = state.companyId;
  const proposals = await api(companyUrl('/context-proposals'));
  if (company !== state.companyId) return;
  policyProposals = proposals;
  const list = proposals.length ? `<ul class="list">${proposals.map(proposal => row(
    proposal.title, escape(proposal.agentName), proposal.status === 'pending' && proposal.activityStatus
      ? activityBadge(proposal.activityStatus) : proposal.status === 'pending' ? '<span class="badge">Needs review</span>' : badge(proposal.status),
    'open-policy-proposal', proposal.id)).join('')}</ul>`
    : '<p class="muted">No policy changes have been proposed.</p>';
  openDialog('Policy proposals', list);
}

async function openPolicyProposal(id) {
  const proposal = policyProposals.find(item => item.id === id && item.companyId === state.companyId);
  if (!proposal) throw new Error('Policy proposal not found.');
  const policy = await api(contextUrl(proposal.contextId)).catch(() => null);
  if (proposal.companyId !== state.companyId) return;
  const gateReady = !proposal.activityId || proposal.activityStatus === 'ready';
  const actions = proposal.status === 'pending' && state.sync?.role !== 'follower'
    ? `<div class="actions form-actions">${button('Dismiss', 'dismiss-policy-proposal', id)}
      ${policy && gateReady ? button('Apply change', 'apply-policy-proposal', id, 'primary') : ''}</div>` : '';
  openDialog(proposal.title, `
    <p class="subtext">Proposed by ${escape(proposal.agentName)}</p>
    ${proposal.activityId ? `<div class="actions detail-meta">${activityBadge(proposal.activityStatus)}
      ${button('View approval activity', 'open-activity', proposal.activityId)}</div>` : ''}
    <div class="detail-section"><h3>Reason and evidence</h3><p class="text-block">${escape(proposal.reason)}</p></div>
    <div class="detail-section"><h3>Current policy</h3><p class="text-block">${escape(policy?.body ?? 'The original policy is unavailable.')}</p></div>
    <div class="detail-section"><h3>Proposed policy</h3><p class="text-block">${escape(proposal.proposedBody)}</p></div>
    ${actions}`);
}

async function decidePolicyProposal(id, decision) {
  await api(companyUrl('/context-proposals/' + encodeURIComponent(id)), 'POST', { decision });
  toast(decision === 'apply' ? 'Policy updated' : 'Proposal dismissed');
  await refreshContext(true);
  await openPolicyProposals();
}

function filterContext(agentId, query) {
  const context = state.context;
  context.agentId = agentId;
  context.query = query;
  context.entries = null;
  context.nextOffset = null;
  context.collapsed.clear();
  context.error = '';
  render();
  refreshContext(true);
}

async function openContext(id) {
  const company = state.companyId;
  const entry = await api(contextUrl(id));
  if (company !== state.companyId) return;
  showContext(entry);
}

function showContext(entry) {
  const actions = state.sync?.role === 'follower' ? '' : `
    <div class="actions">${button('Edit', 'edit-context', entry.id, 'primary')}</div>`;
  openDialog(entry.title, `
    <div class="document-header">
      <div class="actions"><span class="badge">${escape(entry.kind === 'policy' ? 'Required policy' : contextKinds[entry.kind] ?? entry.kind)}</span>
        <span class="muted">${escape(contextScope(entry))}</span>
      </div>${actions}
    </div>
    <p class="subtext context-updated">Updated ${escape(time(entry.updatedAt))}</p>
    <article class="markdown-content" data-document-body><p class="muted">Rendering document…</p></article>
    ${entry.revision ? `<p class="subtext">Git commit <code>${escape(entry.revision)}</code></p>` : ''}
    ${entry.sourceRef ? `<div class="detail-section"><h3>Source</h3><p class="text-block">${escape(entry.sourceRef)}</p></div>` : ''}`, true);
  void renderMarkdown(entry.body, dialogBody.querySelector('[data-document-body]'));
}

function contextForm(entry, scope = 'company', kind = entry?.kind) {
  const fixedKind = ['prompt', 'policy'].includes(kind) ? kind : null;
  if ((!entry || fixedKind) && !canSaveCompanyConfiguration()) return;
  const placement = entry ? contextScopeKey(entry) : scope;
  const initialScope = placement === 'company' ? '' : placement;
  const scopes = [
    ['', 'Company-wide'],
    ...orgUnits().map((unit) => [
      `${unit.kind === 'team' ? 'scopeTeamId' : 'scopeDepartmentId'}:${unit.id}`, `${orgKind(unit.kind)} · ${orgPath(unit.id)}`,
    ]),
    ...orgRoles().map((role) => [`scopeRoleId:${role.id}`, `Role · ${role.name} · ${orgScope(role.departmentId)}`]),
    ...state.snapshot.agents.map(({ id, name }) => [`scopeAgentId:${id}`, `Agent · ${name}`]),
  ];
  const label = fixedKind ?? 'context entry';
  openForm(entry ? entry.title : `Add ${label}`, [
    ...(entry ? [] : [`<div class="document-templates">
      <label class="field"><span>Template</span>
        <select data-document-template disabled><option value="">Loading templates…</option></select>
      </label>
      <button type="button" class="button" data-use-template disabled>Use template</button>
    </div>
    <p class="subtext" data-template-status role="status" hidden></p>`]),
    field('title', 'Title', 'text', { required: true, value: entry?.title, maxLength: 180 }),
    ...(fixedKind ? [] : [field('kind', 'Type', 'select', {
      options: Object.entries(contextKinds).filter(([value]) => value !== 'prompt' && value !== 'policy'), value: entry?.kind || 'memory',
    })]),
    field('scope', 'Scope', 'select', { options: scopes, value: initialScope }),
    markdownEditor(entry?.body, fixedKind),
    ...(fixedKind === 'prompt' ? [] : [field('sourceRef', 'Source', 'text', { value: entry?.sourceRef, maxLength: 800 })]),
  ], 'Save', async ({ scope, sourceRef, ...values }) => {
    const [scopeKind, scopeId] = scope.split(':');
    const assignment = Object.fromEntries(contextScopes.map((kind) => [kind, scopeKind === kind ? scopeId : null]));
    const editor = dialogBody.querySelector('form');
    const saved = await api(contextUrl(entry?.id), entry ? 'PATCH' : 'POST', {
      ...values, ...assignment, ...(fixedKind ? { kind: fixedKind } : {}),
      sourceRef: fixedKind === 'prompt' ? entry?.sourceRef ?? null : sourceRef || null,
      revision: entry?.revision,
    });
    if (dialog.open && editor.isConnected) showContext(saved);
    toast(`${contextKinds[saved.kind] ?? 'Document'} saved`);
    await refreshContext(true);
  }, { fullScreen: true, cancelAction: entry ? 'open-context' : 'close-dialog', cancelValue: entry?.id });
  if (!entry) void setUpDocumentTemplates(dialogBody.querySelector('form'), fixedKind);
}

async function setUpDocumentTemplates(form, fixedKind) {
  const picker = form.querySelector('[data-document-template]');
  const use = form.querySelector('[data-use-template]');
  const status = form.querySelector('[data-template-status]');
  try {
    const catalog = await api('/document-templates');
    if (!form.isConnected || !dialog.open) return;
    const templates = catalog.filter(template => fixedKind
      ? template.kind === fixedKind : !['prompt', 'policy'].includes(template.kind));
    picker.replaceChildren(new Option(templates.length ? 'Choose a template' : 'No templates available', ''),
      ...templates.map(template => new Option(template.title, template.id)));
    picker.disabled = templates.length === 0;
    picker.addEventListener('change', () => { use.disabled = !picker.value; });
    use.addEventListener('click', () => {
      const template = templates.find(item => item.id === picker.value);
      if (!template) return;
      const title = form.elements.namedItem('title');
      const body = form.elements.namedItem('body');
      const kind = form.elements.namedItem('kind');
      if ((title.value.trim() || body.value.trim()) &&
          !window.confirm('Replace the draft title and content with this template?')) return;
      title.value = template.title;
      body.value = template.body;
      if (kind) kind.value = template.kind;
      const preview = form.querySelector('.markdown-preview');
      if (!preview.hidden) void renderMarkdown(body.value, preview);
      title.focus();
    });
  } catch (error) {
    if (!form.isConnected || !dialog.open) return;
    picker.replaceChildren(new Option('Templates unavailable', ''));
    status.textContent = error.message;
    status.hidden = false;
  }
}

const markdownFormats = {
  bold: ['Bold', '**', '**'], italic: ['Italic', '*', '*'], heading: ['Heading', '## ', ''],
  list: ['List', '- ', ''], code: ['Code block', '```\n', '\n```'], link: ['Link', '[', '](https://)'],
};

function markdownEditor(body, kind) {
  const label = kind === 'prompt' ? 'Agent instructions' : kind === 'policy' ? 'Required policy' : 'Content';
  return `<div class="markdown-editor">
    <div class="actions markdown-toolbar">
      <label for="document-markdown">${label}</label>
      ${Object.entries(markdownFormats).map(([format, [text]]) => button(text, 'format-markdown', format)).join('')}
      <button type="button" class="button" data-action="preview-markdown" aria-pressed="false">Preview</button>
    </div>
    <textarea id="document-markdown" name="body" required maxlength="${kind === 'prompt' ? 6000 : 30000}" spellcheck="true">\n${escape(body)}</textarea>
    <article class="markdown-content markdown-preview" hidden></article>
  </div>`;
}

function formatMarkdown(format) {
  const editor = $('#document-markdown');
  if (editor.hidden) {
    editor.hidden = false;
    dialog.querySelector('.markdown-preview').hidden = true;
    dialog.querySelector('[data-action=preview-markdown]').setAttribute('aria-pressed', 'false');
  }
  const [, prefix, suffix] = markdownFormats[format];
  const start = editor.selectionStart;
  const end = editor.selectionEnd;
  const selection = editor.value.slice(start, end);
  editor.setRangeText(prefix + selection + suffix, start, end);
  editor.focus();
  editor.setSelectionRange(start + prefix.length, start + prefix.length + selection.length);
}

function previewMarkdown() {
  const editor = $('#document-markdown');
  const preview = dialog.querySelector('.markdown-preview');
  const show = preview.hidden;
  preview.hidden = !show;
  editor.hidden = show;
  dialog.querySelector('[data-action=preview-markdown]').setAttribute('aria-pressed', String(show));
  if (show) void renderMarkdown(editor.value, preview);
  else editor.focus();
}

const markdownTags = new Set('P H1 H2 H3 H4 H5 H6 STRONG EM DEL BLOCKQUOTE UL OL LI PRE CODE HR BR A TABLE THEAD TBODY TR TH TD'.split(' '));
const markdownRequests = new WeakMap();

function safeMarkdown(html) {
  const template = document.createElement('template');
  template.innerHTML = html;
  for (const node of template.content.querySelectorAll('*')) {
    if (!markdownTags.has(node.tagName)) {
      node.replaceWith(document.createTextNode(node.getAttribute('alt') ?? node.textContent));
      continue;
    }
    const href = node.tagName === 'A' ? node.getAttribute('href') : null;
    const start = node.tagName === 'OL' ? node.getAttribute('start') : null;
    for (const attr of [...node.attributes]) node.removeAttribute(attr.name);
    if (href && /^https?:\/\//i.test(href)) {
      node.setAttribute('href', href);
      node.setAttribute('target', '_blank');
      node.setAttribute('rel', 'noopener noreferrer');
    }
    if (start && /^-?\d+$/.test(start)) node.setAttribute('start', start);
  }
  return template;
}

async function renderMarkdown(value, target) {
  const request = {};
  markdownRequests.set(target, request);
  const current = () => target.isConnected && markdownRequests.get(target) === request;
  target.textContent = 'Rendering Markdown…';
  try {
    const { html } = await api('/markdown', 'POST', { markdown: value });
    if (!current()) return;
    target.replaceChildren(safeMarkdown(html).content);
  } catch {
    if (current()) target.textContent = value;
  }
}

const accountLabels = { codex: 'Codex', claude: 'Claude Code', copilot: 'GitHub Copilot' };
const sandboxLabels = { 'workspace-write': 'Workspace sandbox', 'danger-full-access': 'Full access' };
const canManageLocalAccounts = () => ['127.0.0.1', 'localhost', '[::1]'].includes(location.hostname);
let localAccountProfiles = [];

let selectedRunnerId = null;
let routingProfiles = [];
let runnerSettingsState = '';

async function openLocalAccounts() {
  if (dialog.open) dialog.close();
  const runnerId = selectedRunnerId;
  runnerSettingsState = 'Loading accounts and profiles…';
  render();
  try {
    const [accounts, routing] = await Promise.all([api('/local-accounts'), api('/local-accounts/routing-profiles')]);
    if (runnerId !== selectedRunnerId) return;
    localAccountProfiles = accounts.profiles;
    routingProfiles = routing.profiles;
    runnerSettingsState = '';
  } catch (error) {
    if (runnerId !== selectedRunnerId) return;
    runnerSettingsState = error.message;
  }
  render();
}

const routingSecurity = {
  'account-default': 'Account defaults',
  restricted: 'Restricted',
  workspace: 'Workspace sandbox',
  'full-access': 'Full access',
};
const routingEfforts = ['', 'minimal', 'low', 'medium', 'high', 'xhigh', 'max'];

function editRoutingProfile(id) {
  const existing = routingProfiles.find(profile => profile.id === id);
  let entries = existing?.entries.map(entry => ({ ...entry })) ?? [{ accountId: '', model: '', reservePercent: 0 }];
  const effortOptions = fallback => routingEfforts.map(effort => [effort, effort || fallback]);
  openDialog(existing ? 'Edit profile' : 'New profile', `<form id="routing-form">
    ${field('name', 'Profile name', 'text', { value: existing?.name, required: true, maxLength: 100 })}
    ${field('security', 'Execution permissions', 'select', { options: Object.entries(routingSecurity), value: existing?.security ?? 'workspace' })}
    ${field('defaultEffort', 'Default reasoning effort', 'select', { options: effortOptions('Provider default'), value: existing?.defaultEffort ?? '' })}
    <div class="detail-section"><h3>Account and model order</h3>
      <p class="subtext">The runner tries these choices from top to bottom. Reserve is the minimum capacity to keep free on the account.</p>
      <div id="routing-entries"></div>
      <button type="button" data-entry="add">Add account and model</button>
    </div>
    <p class="form-error" role="alert"></p>
    <div class="actions form-actions"><button type="submit" class="button button--primary">Save profile</button></div>
  </form>`);
  const form = $('#routing-form');
  const list = $('#routing-entries');
  const available = localAccountProfiles.filter(p => ['codex', 'claude', 'copilot'].includes(p.harness));
  const catalogs = new Map();
  const suggestModels = async row => {
    const account = row.querySelector('[name=accountId]').value;
    row.querySelector('datalist').replaceChildren();
    if (!account) return;
    if (!catalogs.has(account)) catalogs.set(account, api(`/local-accounts/profiles/${encodeURIComponent(account)}/models`)
      .then(result => result.models).catch(() => []));
    const models = await catalogs.get(account);
    if (row.querySelector('[name=accountId]').value !== account) return;
    row.querySelector('datalist').innerHTML = models.map(model =>
      `<option value="${escape(model.id)}">${escape(model.name)}</option>`).join('');
  };
  const draw = () => {
    list.innerHTML = entries.map((entry, index) => `<fieldset class="routing-entry">
      <legend>Choice ${index + 1}</legend>
      ${field('accountId', 'Account', 'select', { value: entry.accountId, required: true,
        options: [['', 'Choose an account'], ...available.map(p => [p.id, `${p.account} · ${accountLabels[p.harness]}`])] })}
      <label class="field"><span>Model</span>
        <input name="model" type="text" list="routing-models-${index}" maxlength="120" value="${escape(entry.model)}" required>
        <datalist id="routing-models-${index}"></datalist>
      </label>
      ${field('effort', 'Reasoning effort', 'select', { value: entry.effort ?? '', options: effortOptions('Profile default') })}
      ${field('reservePercent', 'Account reserve (%)', 'number', { value: entry.reservePercent, min: 0, max: 100, required: true })}
      <div class="actions">
        <button type="button" data-entry="up" data-index="${index}" ${index === 0 ? 'disabled' : ''}>Move up</button>
        <button type="button" data-entry="down" data-index="${index}" ${index + 1 === entries.length ? 'disabled' : ''}>Move down</button>
        <button type="button" data-entry="remove" data-index="${index}" ${entries.length === 1 ? 'disabled' : ''}>Remove</button>
      </div>
    </fieldset>`).join('');
    for (const row of list.children) void suggestModels(row);
  };
  const read = () => [...list.querySelectorAll('fieldset')].map(row => ({
    accountId: row.querySelector('[name=accountId]').value,
    model: row.querySelector('[name=model]').value.trim(),
    effort: row.querySelector('[name=effort]').value || null,
    reservePercent: Number(row.querySelector('[name=reservePercent]').value),
  }));
  draw();
  form.addEventListener('change', event => {
    const input = event.target;
    if (!['accountId', 'reservePercent'].includes(input.name)) return;
    const row = input.closest('fieldset');
    const account = row.querySelector('[name=accountId]').value;
    if (input.name === 'accountId') void suggestModels(row);
    if (!account) return;
    const matching = [...list.querySelectorAll('fieldset')].filter(other =>
      other !== row && other.querySelector('[name=accountId]').value === account);
    const reserve = row.querySelector('[name=reservePercent]');
    if (input.name === 'accountId' && matching[0]) reserve.value = matching[0].querySelector('[name=reservePercent]').value;
    if (input.name === 'reservePercent')
      for (const other of matching) other.querySelector('[name=reservePercent]').value = reserve.value;
  });
  form.addEventListener('click', event => {
    const button = event.target.closest('button[data-entry]');
    if (!button) return;
    entries = read();
    const index = Number(button.dataset.index);
    switch (button.dataset.entry) {
      case 'add': entries.push({ accountId: '', model: '', reservePercent: 0 }); break;
      case 'remove': entries.splice(index, 1); break;
      case 'up': [entries[index - 1], entries[index]] = [entries[index], entries[index - 1]]; break;
      case 'down': [entries[index], entries[index + 1]] = [entries[index + 1], entries[index]]; break;
    }
    draw();
    (list.children[Math.min(entries.length - 1, Math.max(0, index || 0))]?.querySelector('select'))?.focus();
  });
  const profileId = existing?.id ?? `profile-${crypto.randomUUID()}`;
  form.addEventListener('submit', async event => {
    event.preventDefault();
    const submit = form.querySelector('[type=submit]');
    submit.disabled = true;
    const data = new FormData(form);
    try {
      await api(`/local-accounts/routing-profiles/${encodeURIComponent(profileId)}`, 'PUT', {
        name: data.get('name'), security: data.get('security'), defaultEffort: data.get('defaultEffort') || null, entries: read(),
      });
      await openLocalAccounts();
      await refresh();
    } catch (error) {
      form.querySelector('.form-error').textContent = error.message;
    } finally {
      submit.disabled = false;
    }
  });
}

const accountUsagePages = {
  codex: 'https://chatgpt.com/codex/settings/usage',
  claude: 'https://claude.ai/settings/usage',
  copilot: 'https://github.com/settings/copilot',
};
const usageNumbers = new Intl.NumberFormat(undefined, { maximumFractionDigits: 1 });

let usageAccounts = null;
let usagePending = false;
let usageError = '';

async function refreshUsage() {
  if (usagePending || !canManageLocalAccounts()) return;
  usagePending = true;
  usageError = '';
  render();
  try {
    ({ accounts: usageAccounts } = await api('/local-accounts/usage'));
  } catch (error) {
    usageError = error.message;
  } finally {
    usagePending = false;
    render();
  }
}

function renderUsagePage() {
  const local = canManageLocalAccounts();
  const accounts = usageAccounts?.length
    ? `<ul class="list runner-usage-list">${usageAccounts.map(renderAccountUsage).join('')}</ul>`
    : usageAccounts ? '<p class="subtext detail-section">No accounts on this computer yet.</p>' : '';
  const otherRunners = (state.snapshot?.runners ?? []).filter(runner => !local || !runner.builtIn || runner.ownerNode !== state.sync?.nodeId)
    .filter(runner => runner.profiles?.some(profile => profile.harness !== 'routing' && profile.harness !== 'demo'));
  return header('Usage', '', local ? button(usagePending ? 'Refreshing…' : 'Refresh usage', 'refresh-usage') : '')
    + (local ? panel('This computer', `${usagePending && !usageAccounts ? '<p class="loading" role="status">Checking account usage…</p>' : ''}
      ${usageError ? `<p class="form-error" role="alert">${escape(usageError)}</p>` : ''}${accounts}`) : '')
    + otherRunners.map(runner => panel(runner.name, `<ul class="list runner-usage-list">${runner.profiles
      .filter(profile => profile.harness !== 'routing' && profile.harness !== 'demo')
      .map(profile => {
        const usage = profile.usage;
        const windows = (usage?.windows ?? []).filter(window => !window.resetsAt || window.resetsAt * 1000 > Date.now());
        return renderAccountUsage({ ...profile, windows, checkedAt: windows.length ? usage.checkedAt : null, source: 'provider_report' });
      }).join('')}</ul>`)).join('')
    + (!local && !otherRunners.length ? '<p class="muted">Open Usage on the runner’s computer to check its account limits.</p>' : '');
}

function renderAccountUsage(account) {
  const number = (value) => usageNumbers.format(value);
  const status = { allowed: 'Within limit', allowed_warning: 'Near limit', rejected: 'Limit reached' };
  const windows = account.windows.map(window => {
    const percent = window.usedPercent;
    const reset = Number.isFinite(window.resetsAt) && window.resetsAt > 0 ? time(window.resetsAt * 1000) : '';
    return `<div class="usage-window">
      <div><strong>${escape(window.label)}</strong><span>${percent == null ? escape(status[window.status] || 'Usage percentage unavailable')
        : `${escape(number(percent))}% used`}</span></div>
      ${percent == null ? '' : `<progress aria-label="${escape(window.label)}" max="100" value="${Math.min(100, percent)}"></progress>`}
      ${reset ? `<small class="muted">Resets ${escape(reset)}</small>` : ''}
    </div>`;
  }).join('');
  const provider = accountUsagePages[account.harness];
  const observed = account.checkedAt ? escape(time(account.checkedAt)) : '';
  return `<li class="runner-usage-account">
    <div class="usage-account-heading">
      <div><strong>${escape(account.account)}</strong><span class="muted">${escape(accountLabels[account.harness] ?? account.harness)}</span></div>
      ${provider ? `<a href="${escape(provider)}" target="_blank" rel="noopener noreferrer">Provider usage</a>` : ''}
    </div>
    ${windows ? `<div class="usage-windows">${windows}</div>` : '<p class="muted">Provider limits unavailable here.</p>'}
    ${observed ? `<p class="muted">${account.source === 'recent_run' ? 'From a run started' : 'Checked'} ${observed}</p>` : ''}
    ${account.lifetimeTokens == null ? '' : `<p>${escape(number(account.lifetimeTokens))} lifetime account tokens</p>`}
    <p>${escape(number(account.runsLast30Days))} AI Studio runs in the last 30 days</p>
    ${account.reportedTokens == null ? '' : `<p class="muted">${escape(number(account.reportedTokens))} tokens reported across
      ${escape(number(account.measuredRuns))} of ${escape(number(account.inspectedRuns))} recent runs</p>`}
  </li>`;
}

function addLocalAccount() {
  openForm('Add account', [
    field('harness', 'Provider', 'select', {
      required: true, options: [['', 'Choose a provider'], ...Object.entries(accountLabels)],
    }),
    field('account', 'Account name', 'text', { required: true, maxLength: 140 }),
  ], 'Sign in', beginAccountSignIn);
}

function renameLocalAccount(id) {
  const profile = localAccountProfiles.find(account => account.id === id);
  if (!profile) return;
  openForm('Rename account', [
    field('account', 'Account name', 'text', { required: true, maxLength: 140, value: profile.account }),
  ], 'Save name', async body => {
    await api(`/local-accounts/profiles/${encodeURIComponent(id)}`, 'PATCH', body);
    await openLocalAccounts();
    await refresh();
  });
}

async function beginAccountSignIn(body) {
  const session = await api('/local-accounts/sign-in', 'POST', body);
  openDialog(`Sign in to ${accountLabels[session.harness]}`, `
    <div data-account-session="${escape(session.id)}">
      <div id="account-sign-in-status" role="status"></div>
      <form id="account-code-form" hidden>
        <label class="field"><span>One-time code, if Claude shows one</span><input name="code" type="password" autocomplete="one-time-code" required></label>
        <div class="actions form-actions"><button type="submit" class="button">Submit code</button></div>
        <p class="form-error" role="alert" hidden></p>
      </form>
    </div>`);
  renderAccountSignIn(session);
  $('#account-code-form').addEventListener('submit', async event => {
    event.preventDefault();
    const form = event.currentTarget;
    const error = form.querySelector('.form-error');
    error.hidden = true;
    try {
      await api(`/local-accounts/sign-in/${session.id}`, 'POST', { code: new FormData(form).get('code') });
      form.reset();
    } catch (failure) {
      error.textContent = failure.message;
      error.hidden = false;
    }
  });
  void pollAccountSignIn(session.id);
}

function renderAccountSignIn(session) {
  const status = $('#account-sign-in-status');
  if (!status) return;
  $('#account-code-form').hidden = !session.acceptsCode;
  let markup;
  if (session.status === 'succeeded') {
    markup = `<p>Sign-in completed for <strong>${escape(session.account)}</strong>.</p>
      <div class="actions form-actions">${button('Back to profiles', 'local-accounts', '', 'primary')}</div>`;
  } else if (session.status === 'failed' || session.status === 'canceled') {
    markup = `<p>${escape(session.error || 'Sign-in canceled.')}</p>
      <div class="actions form-actions">${button('Back to profiles', 'local-accounts')}</div>`;
  } else {
    const link = session.url ?? (session.deviceCode ? 'https://github.com/login/device' : null);
    markup = `<p>Finish authorizing the account with ${escape(accountLabels[session.harness])}.</p>
      ${session.deviceCode ? `<p>Device code <code>${escape(session.deviceCode)}</code></p>` : ''}
      ${link?.startsWith('https://') ? `<p><a href="${escape(link)}" target="_blank" rel="noopener noreferrer">Open provider sign-in</a></p>` : ''}
      <div class="actions form-actions">${button('Cancel sign-in', 'cancel-account-sign-in', session.id)}</div>`;
  }
  if (status.dataset.markup !== markup) {
    status.innerHTML = markup;
    status.dataset.markup = markup;
  }
}

async function pollAccountSignIn(id) {
  for (;;) {
    await new Promise(resolve => window.setTimeout(resolve, 1200));
    if (!dialog.open || !dialogBody.querySelector(`[data-account-session="${id}"]`)) return;
    try {
      const session = await api(`/local-accounts/sign-in/${id}`);
      if (!dialog.open || !dialogBody.querySelector(`[data-account-session="${id}"]`)) return;
      renderAccountSignIn(session);
      if (session.status !== 'running') {
        if (session.status === 'succeeded') await refresh();
        return;
      }
    } catch (failure) {
      toast(failure.message);
      return;
    }
  }
}

const awaitingFirstConnection = 'Awaiting first connection';

function renderRunners({ runners }) {
  const selected = runners.find(runner => runner.id === selectedRunnerId);
  if (selected) return renderRunner(selected);
  const list = runners.length ? `<ul class="list">${runners.map((runner) => row(runner.name,
    runner.lastSeen ? `Last seen ${escape(time(runner.lastSeen))}` : awaitingFirstConnection,
    runner.lastSeen ? badge(runnerOnline(runner) ? 'online' : 'offline') : '', 'open-runner', runner.id)).join('')}</ul>`
    : empty('No runners connected', 'The built-in runner connects automatically. Register another computer to use its harnesses and accounts.', button('Register runner', 'new-runner', '', 'primary'), '⊞');
  const sync = state.sync;
  const syncPanel = sync?.enabled ? panel('Peer sync', `<div class="sync-detail">
    <p><strong>${sync.role === 'master' ? 'This install is the master' : 'This install syncs with the master'}</strong></p>
    <p class="subtext">Master <code>${escape(sync.masterOrigin ?? 'Awaiting connection')}</code> · Term ${escape(sync.epoch)}</p>
    ${sync.role === 'follower' ? `<p class="subtext">Last sync ${escape(time(sync.lastSyncedAt))} · ${sync.pending} pending · ${sync.rejected} rejected</p>
      ${sync.syncError ? '<p class="error">The master is currently unavailable.</p>' : ''}
      ${sync.masterId ? button('Move master here', 'promote-peer') : ''}` : ''}
  </div>`) : '';
  const action = sync?.role !== 'follower' ? button('+ Register remote runner', 'new-runner', '', 'primary') : '';
  return header('Runners', 'Choose a runner to see its accounts and profiles.', action) + syncPanel + panel('Registered machines', list);
}

function option(value, text, selected, disabled = false) {
  return `<option value="${escape(value)}"${value === selected ? ' selected' : ''}${disabled ? ' disabled' : ''}>${escape(text)}</option>`;
}

function field(name, label, type, settings = {}) {
  const { required, value = '', options, hint, min, max, maxLength, placeholder = '' } = settings;
  const attributes = `name="${name}"${required ? ' required' : ''}${maxLength ? ` maxlength="${maxLength}"` : ''}`;
  let input;
  if (type === 'textarea') input = `<textarea ${attributes} placeholder="${escape(placeholder)}">${escape(value)}</textarea>`;
  else if (type === 'select') input = `<select ${attributes}>${options.map(([key, text, disabled]) => option(key, text, value, disabled)).join('')}</select>`;
  else input = `<input ${attributes} type="${type}" value="${escape(value)}" placeholder="${escape(placeholder)}"${min === undefined ? '' : ` min="${min}"`}${max === undefined ? '' : ` max="${max}"`}>`;
  return `<label class="field"><span>${escape(label)}</span>${input}${hint ? `<span class="subtext">${escape(hint)}</span>` : ''}</label>`;
}

function openDialog(title, body, fullScreen = false) {
  state.agentDetail = null;
  state.conversation = null;
  $('#dialog-title').textContent = title;
  dialog.classList.toggle('document-dialog', fullScreen);
  dialogBody.innerHTML = body;
  if (!dialog.open) dialog.showModal();
}

function openForm(title, fields, submitLabel, action, { fullScreen = false, cancelAction = 'close-dialog', cancelValue } = {}) {
  state.detail = null;
  openDialog(title, `<form><div class="form-fields">${fields.join('')}<p class="form-error" role="alert" hidden></p></div>
    <div class="actions form-actions">${button('Cancel', cancelAction, cancelValue)}<button type="submit" class="button button--primary">${escape(submitLabel)}</button></div>
  </form>`, fullScreen);
  const form = dialogBody.querySelector('form');
  form.addEventListener('submit', async (event) => {
    event.preventDefault();
    const submit = form.querySelector('button[type=submit]');
    const error = form.querySelector('.form-error');
    submit.disabled = true;
    error.hidden = true;
    try {
      await action(Object.fromEntries(new FormData(form)));
    } catch (failure) {
      error.textContent = failure.message;
      error.hidden = false;
    } finally {
      submit.disabled = false;
    }
  });
}

async function mutate(path, method, data, message) {
  const result = await api(path, method, data);
  dialog.close();
  if (result?.syncStatus === 'pending') toast('Saved locally. Pending sync.');
  else if (message) toast(message);
  await refresh();
  return result;
}

function companyForm() {
  openForm('Create company', [field('name', 'Name', 'text', { required: true })], 'Create company', async (values) => {
    const result = await api('/companies', 'POST', values);
    saveCompany(result.id);
    state.snapshot = null;
    dialog.close();
    toast('Company created');
    selectView('organization');
    await refresh();
  });
}

function roleOptionsForTeam(teamId) {
  const units = orgUnits();
  const scope = new Set();
  let current = units.find((unit) => unit.id === teamId);
  while (current && !scope.has(current.id)) {
    scope.add(current.id);
    current = units.find((unit) => unit.id === current.parentId);
  }
  const roles = orgRoles().filter((role) => !role.departmentId || scope.has(role.departmentId));
  return [['', 'Select a role'], ...roles.map((role) => [role.id, `${role.name} · ${orgScope(role.departmentId)}`])];
}

function organizationAssignmentPickers(teamIds = [], roleIds = []) {
  const selections = { teams: new Set(teamIds), roles: new Set(roleIds) };
  const choices = {
    roles: orgRoles().map(role => [role.id, role.name, orgScope(role.departmentId)]),
    teams: orgUnits().filter(unit => unit.kind === 'team').map(team => [team.id, team.name, orgScope(team.parentId)]),
  };
  const fields = ['roles', 'teams'].map(kind => {
    const title = kind === 'roles' ? 'Roles' : 'Teams';
    const options = choices[kind].sort((a, b) => a[2].localeCompare(b[2]) || a[1].localeCompare(b[1]));
    return `<fieldset class="assignment-picker" data-assignment="${kind}">
      <legend>${title} <span class="muted">optional</span></legend>
      ${options.length ? `<label class="field"><span>Search ${kind}</span><input type="search" data-assignment-search></label>
        <div class="assignment-options">${options.map(([id, name, scope]) =>
          `<label class="assignment-option" data-assignment-option>
            <input type="checkbox" value="${escape(id)}"${selections[kind].has(id) ? ' checked' : ''}>
            <span>${escape(name)} <small class="muted">${escape(scope)}</small></span>
          </label>`).join('')}</div><p class="subtext" data-assignment-empty hidden>No matching ${kind}.</p>
          ${kind === 'teams' ? '<p class="subtext" data-run-team></p>' : ''}`
        : `<p class="subtext">No ${kind} in the organization yet.</p>`}
    </fieldset>`;
  });
  return {
    fields,
    values: () => ({ teamIds: [...selections.teams], roleIds: [...selections.roles] }),
    bind() {
      for (const picker of dialogBody.querySelectorAll('[data-assignment]')) {
        const kind = picker.dataset.assignment;
        const selection = selections[kind];
        const updatePrimaryTeam = () => {
          const status = picker.querySelector('[data-run-team]');
          const team = choices.teams.find(([id]) => id === selection.values().next().value);
          if (status) status.textContent = team ? `Run workflows use ${team[1]}.` : '';
        };
        picker.addEventListener('change', event => {
          const input = event.target;
          if (input.type !== 'checkbox') return;
          if (input.checked) selection.add(input.value);
          else selection.delete(input.value);
          updatePrimaryTeam();
        });
        picker.querySelector('[data-assignment-search]')?.addEventListener('input', event => {
          const query = event.target.value.trim().toLowerCase();
          const options = [...picker.querySelectorAll('[data-assignment-option]')];
          for (const option of options) option.hidden = !option.textContent.toLowerCase().includes(query);
          picker.querySelector('[data-assignment-empty]').hidden = options.some(option => !option.hidden);
        });
        updatePrimaryTeam();
      }
    },
  };
}

function agentForm(teamId = '') {
  if (!canSaveCompanyConfiguration()) return;
  const assignment = organizationAssignmentPickers(teamId ? [teamId] : []);
  openForm('Add agent', [
    field('name', 'Name', 'text', { required: true }),
    ...assignment.fields,
    field('responsibilities', 'Responsibilities', 'textarea', { required: true }),
    field('parentId', 'Reports to', 'select', { options: [['', 'No manager'], ...state.snapshot.agents.filter((agent) => !agent.executionWorker).map(({ id, name }) => [id, name])] }),
  ], 'Add agent', ({ parentId, ...values }) => mutate(companyUrl('/agents'), 'POST', {
    ...values, ...assignment.values(), ...(parentId ? { parentId } : {}),
  }, 'Agent added'));
  assignment.bind();
}

function editAgentAssignment(id) {
  if (!canSaveCompanyConfiguration()) return;
  const agent = state.snapshot.agents.find((entry) => entry.id === id);
  if (!agent) throw new Error('This agent is no longer available.');
  const assignment = organizationAssignmentPickers(agentTeamIds(agent), agentRoleIds(agent));
  openForm('Organization assignment', assignment.fields, 'Save assignment', () =>
    mutate(companyUrl(`/organization/agents/${encodeURIComponent(id)}`), 'PATCH', assignment.values(), 'Assignment saved'));
  assignment.bind();
}

async function prepareRepositoryIssue(key) {
  const listing = state.trackerIssues;
  const match = listing?.page?.issues.find(({ repository, issue }) => `${repository}:${issue.number}` === key);
  if (!match) return;
  const execution = await api(companyUrl(`/tracked-issues/${encodeURIComponent(match.repository)}`), 'POST', { number: match.issue.number });
  if (state.trackerIssues !== listing || state.view !== 'work') return;
  await refresh();
  await openWork(execution.id);
}

function workForm(item) {
  if (!item) return;
  const fields = item.tracker ? [] : [
    field('title', 'Title', 'text', { required: true, value: item.title }),
    field('description', 'Description', 'textarea', { value: item.description }),
  ];
  fields.push(
    field('agentId', 'Assigned agent', 'select', {
      value: item.agentId || '',
      options: [['', 'Unassigned'], ...state.snapshot.agents.map(({ id, name }) => [id, name])],
    }),
    field('repository', 'Repository alias', 'text', { value: item.repository ?? '', hint: 'Use an alias configured on the runner. Leave blank for work without a repository.' }),
  );
  openForm(item.tracker ? 'Edit execution settings' : 'Edit work', fields, 'Save changes', ({ agentId, ...values }) =>
    mutate(`/work/${encodeURIComponent(item.id)}`, 'PATCH', { ...values, agentId: agentId || null }, 'Work updated'));
}

function messageForm(agentId) {
  const options = [['human:operator', 'Operator'], ...state.snapshot.agents.map(({ id, name }) => [`agent:${id}`, name])];
  openForm('New message', [
    field('recipient', 'To', 'select', { value: agentId && state.snapshot.agents.some((agent) => agent.id === agentId) ? `agent:${agentId}` : options[0][0], options }),
    field('body', 'Message', 'textarea', { required: true }),
  ], 'Send', ({ recipient, body }) => {
    const [toType, toId] = recipient.split(':');
    return mutate(companyUrl('/messages'), 'POST', { toType, toId, body }, 'Message sent');
  });
}

function runnerForm() {
  openForm('Register runner', [field('name', 'Machine name', 'text', { required: true, placeholder: 'PCVR' })], 'Register runner', async (values) => {
    const runner = await api(companyUrl('/runners'), 'POST', values);
    openDialog('Connect your runner', `
      <p>Save this relay token now. It is shown only once.</p>
      <textarea class="secret" id="relay-token" aria-label="Relay token" readonly>${escape(runner.token)}</textarea>
      <div class="actions">${button('Copy token', 'copy-token')}</div>
      <div class="detail-section"><h3>Start the relay on ${escape(runner.name ?? values.name)}</h3>
        <p>Set <code>AI_STUDIO_RELAY_TOKEN</code> to this token and <code>STUDIO_SERVER_URL</code> to the server’s reachable address. Configure profiles and repository aliases in <code>relay.local.json</code>.</p>
        <pre>ai-studio --headless</pre>
        <p class="subtext runner-help">The project README includes a configuration example.</p>
      </div>`);
    await refresh();
  });
}

async function openWork(id) {
  const detail = await api(`/work/${encodeURIComponent(id)}`);
  state.detail = id;
  openDialog(detail.work.title, '<div id="work-detail"></div>');
  renderWorkDetail(detail);
}

function safeResult(value) {
  if (value == null || value === '') return '';
  return typeof value === 'string' ? value : JSON.stringify(value, null, 2);
}

function recentRunUpdates(logs) {
  const updates = [];
  for (const line of logs.split('\n')) {
    if (!line.startsWith('{')) continue;
    try {
      const event = JSON.parse(line);
      const notes = event.type === 'item.completed' && event.item?.type === 'agent_message' && event.item.phase === 'commentary'
        ? [event.item.text]
        : event.type === 'assistant' && Array.isArray(event.message?.content)
          ? event.message.content.filter((block) => block.type === 'text').map((block) => block.text)
          : [];
      for (const note of notes) {
        if (typeof note === 'string' && note.trim() && updates.at(-1) !== note.trim()) updates.push(note.trim());
      }
    } catch {
      // A log chunk can start or end in the middle of a JSON event.
    }
  }
  return updates.slice(-3);
}

function renderRun(run, index) {
  const runner = state.snapshot?.runners.find((entry) => entry.id === run.runnerId);
  const profile = runner?.profiles?.find((entry) => entry.id === run.profileId);
  const checkpoint = run.checkpoint;
  const result = safeResult(run.result);
  const logs = safeResult(run.logs);
  const updates = run.status === 'running' ? recentRunUpdates(logs) : [];
  return `<details class="run-details" data-run="${escape(run.id)}"${index === 0 ? ' open' : ''}>
    <summary><span>${escape(runner?.name ?? 'Runner')} <span class="muted">${escape(profile?.account || run.profileId || '')}</span></span>${badge(run.status)}</summary>
    <div class="run-body">
      <p class="subtext">${escape(time(run.createdAt))}</p>
      ${run.workerAgentId ? `<div class="actions run-worker">${badge('worker')}
        <button type="button" class="open-record inline" data-action="open-agent" data-value="${escape(run.workerAgentId)}">${escape(state.snapshot?.agents.find((agent) => agent.id === run.workerAgentId)?.name ?? 'Worker details')}</button>
      </div>` : ''}
      ${run.error ? `<p class="error">${escape(safeResult(run.error))}</p>` : ''}
      ${result ? `<h4>Result</h4><pre>${escape(result)}</pre>` : ''}
      ${updates.length ? `<h4>Recent updates</h4><ul class="run-updates">${updates.map((note) => `<li>${escape(note)}</li>`).join('')}</ul>` : ''}
      ${checkpoint ? `<details class="nested" data-section="checkpoint"><summary>Checkpoint</summary><pre>${escape(safeResult(checkpoint))}</pre></details>` : ''}
      ${logs ? `<details class="nested" data-section="logs"><summary>Raw logs</summary><pre>${escape(logs)}</pre></details>` : ''}
      ${!result && !checkpoint && !logs && !run.error ? '<p class="muted">No output yet.</p>' : ''}
    </div>
  </details>`;
}

function renderWorkDetail({ work, runs, schedules = [], reviews = [] }) {
  const container = $('#work-detail');
  if (!container) return;
  const active = ['queued', 'running'].includes(work.status);
  const editable = ['todo', 'blocked', 'canceled'].includes(work.status);
  const parent = state.snapshot?.work.find((entry) => entry.id === work.parentId);
  const child = state.snapshot?.work.filter((entry) => entry.parentId === work.id) ?? [];
  const runActions = work.syncStatus || state.sync?.role === 'follower' ? [] : editable ? [
    button((runs ?? []).length ? 'Run again' : 'Run', 'queue-work', work.id, 'primary'),
    button('Edit', 'edit-work', work.id),
    button('Schedule', 'schedule-work', work.id),
  ] : active ? (runs[0]?.cancelRequested ? ['<span class="muted">Cancel requested</span>'] : [button('Cancel run', 'cancel-work', work.id, 'danger')]) :
    work.status === 'review' ? [button('Approve', 'approve-work', work.id, 'primary'), button('Request changes', 'change-work', work.id)] : [];
  const markup = `
    <div class="actions">${badge(work.syncStatus || work.status)} ${badge(work.kind)} <span class="muted">${escape(agentName(work.agentId))}</span></div>
    ${work.tracker === 'github' && work.trackerUrl?.startsWith('https://github.com/') ? `<div class="actions detail-meta">
      <a href="${escape(work.trackerUrl)}" target="_blank" rel="noopener noreferrer">Open GitHub issue</a>
      <span class="muted">${work.trackerState === 'closed' ? 'Closed on GitHub' : 'Open on GitHub'}</span>
      ${state.sync?.role === 'follower' ? '' : button('Refresh issue', 'refresh-issue', work.id)}
    </div>` : ''}
    ${work.syncError ? `<p class="error">${escape(work.syncError)}</p>` : ''}
    ${work.repository ? `<p class="subtext detail-meta">Repository <code>${escape(work.repository)}</code></p>` : ''}
    ${work.description ? `<div class="text-block">${escape(work.description)}</div>` : ''}
    ${parent ? `<p class="subtext">Parent work <button class="open-record inline" data-action="open-work" data-value="${escape(parent.id)}">${escape(parent.title)}</button></p>` : ''}
    ${reviews.length ? `<div class="detail-section"><h3>Review history</h3><ul class="list">${reviews.map((review) => row(
      review.decision === 'approve' ? 'Approved' : 'Changes requested', `<span class="review-note">${escape(review.note)}</span>`,
      `<time class="muted" datetime="${escape(review.createdAt)}">${escape(time(review.createdAt))}</time>`,
    )).join('')}</ul></div>` : ''}
    ${runActions.length ? `<div class="actions detail-meta">${runActions.join('')}</div>` : ''}
    ${child.length ? `<div class="detail-section"><h3>Related work</h3><ul class="list">${child.map((item) => row(item.title, escape(labels[item.kind] ?? item.kind), badge(item.status), 'open-work', item.id)).join('')}</ul></div>` : ''}
    ${schedules.length ? `<div class="detail-section"><h3>Schedules</h3><ul class="list">${schedules.map((schedule) => row(
      `Every ${schedule.intervalMinutes} minutes`, schedule.nextAt ? `Next ${escape(time(schedule.nextAt))}` : '',
      schedule.enabled === false ? '<span class="muted">Disabled</span>' : button('Disable', 'disable-schedule', schedule.id),
    )).join('')}</ul></div>` : ''}
    <div class="detail-section"><h3>Runs</h3>${(runs ?? []).length ? runs.map(renderRun).join('') : '<p class="muted">No runs yet.</p>'}</div>`;
  if (container.dataset.markup === markup) return;
  const focus = container.contains(document.activeElement) ? document.activeElement : null;
  const lastAction = focus?.dataset.action;
  const lastValue = focus?.dataset.value;
  const previous = new Map([...container.querySelectorAll('[data-run]')].map((detail) => [
    detail.dataset.run, { open: detail.open, sections: new Map([...detail.querySelectorAll('[data-section]')].map((section) =>
      [section.dataset.section, section.open])) },
  ]));
  const scroll = dialog.scrollTop;
  container.innerHTML = markup;
  container.dataset.markup = markup;
  for (const detail of container.querySelectorAll('[data-run]')) {
    const saved = previous.get(detail.dataset.run);
    if (saved) {
      detail.open = saved.open;
      detail.querySelectorAll('[data-section]').forEach((section) => {
        if (saved.sections.has(section.dataset.section)) section.open = saved.sections.get(section.dataset.section);
      });
    }
  }
  if (lastAction) {
    [...container.querySelectorAll('button[data-action]')].find((element) =>
      element.dataset.action === lastAction && element.dataset.value === lastValue)?.focus({ preventScroll: true });
  }
  dialog.scrollTop = scroll;
  $('#dialog-title').textContent = work.title;
}

function findWork(id) {
  const item = state.snapshot.work.find((entry) => entry.id === id);
  if (!item) throw new Error('This work item is no longer available.');
  return item;
}

function queueForm(id, schedule = false) {
  const work = findWork(id);
  const profiles = state.snapshot.runners.flatMap((runner) => {
    if (work.repository && !runner.repositories?.includes(work.repository)) return [];
    return (runner.profiles ?? []).filter(isRunnerProfile).map((profile) => ({
      runnerId: runner.id, profileId: profile.id,
      label: [runner.name, profile.harness === 'routing' ? null : accountLabels[profile.harness] ?? profile.harness, profile.account || profile.id, sandboxLabels[profile.sandboxMode],
        runnerOnline(runner) ? null : 'Offline'].filter(Boolean).join(' · '),
    }));
  });
  if (!profiles.length) {
    state.detail = null;
    openDialog(schedule ? 'Schedule work' : 'Run work',
      `<p>${work.repository ? `No runner has a harness profile and the repository alias <code>${escape(work.repository)}</code>.` : 'Register and start a runner to make its harness profiles available.'}</p>
      <div class="actions form-actions">${button('View runners', 'goto-runners', '', 'primary')}</div>`);
    return;
  }
  const fields = [field('profile', 'Runner and profile', 'select', { options: profiles.map((profile, index) => [String(index), profile.label]), value: '0' })];
  if (schedule) fields.push(field('intervalMinutes', 'Run every (minutes)', 'number', { required: true, value: '60', min: 1, max: 43200 }));
  openForm(schedule ? 'Schedule work' : 'Queue run', fields, schedule ? 'Save schedule' : 'Queue run', ({ profile, intervalMinutes }) => {
    const { runnerId, profileId } = profiles[Number(profile)];
    const data = { runnerId, profileId, ...(schedule ? { intervalMinutes: Number(intervalMinutes) } : {}) };
    return mutate(`/work/${encodeURIComponent(id)}/${schedule ? 'schedules' : 'run'}`, 'POST', data, schedule ? 'Schedule saved' : 'Run queued');
  });
}

function reviewForm(id, decision) {
  const approved = decision === 'approve';
  openForm(approved ? 'Approve work' : 'Request changes', [
    field('note', 'Review note', 'textarea', { required: !approved }),
  ], approved ? 'Approve work' : 'Request changes', ({ note }) =>
    mutate(`/work/${encodeURIComponent(id)}/review`, 'POST', { decision, note }, approved ? 'Work approved' : 'Changes requested'));
}

function confirmAction(title, description, label, callback) {
  openForm(title, [`<p>${escape(description)}</p>`], label, callback);
}

function openAgent(id) {
  const agent = state.snapshot.agents.find((entry) => entry.id === id);
  if (!agent) throw new Error('This agent is no longer available.');
  const children = state.snapshot.agents.filter((entry) => entry.parentId === id);
  const reports = children.filter((entry) => !entry.executionWorker);
  const workers = children.filter((entry) => entry.executionWorker);
  state.detail = null;
  openDialog(agent.name, `
    <div class="actions"><p>${escape(agentRole(agent))}${agent.parentId ? ` <span class="muted">· ${agent.executionWorker ? 'Launched by' : 'Reports to'} ${escape(agentName(agent.parentId))}</span>` : ''}</p>
      ${agent.executionWorker ? badge('worker') : ''}</div>
    ${agentTeamNames(agent) ? `<p class="org-path">${escape(agentTeamNames(agent))}</p>` : ''}
    ${!agent.executionWorker && canEditOrganization() ? `<div class="actions detail-meta">${button('Edit organization assignment', 'edit-agent-assignment', id)}</div>` : ''}
    <div class="detail-section"><h3>Responsibilities</h3><p class="text-block">${escape(agent.responsibilities || 'No responsibilities recorded.')}</p></div>
    ${reports.length ? `<div class="detail-section"><h3>Direct reports</h3><ul class="list">${reports.map((report) => row(report.name, escape(report.role), '', 'open-agent', report.id)).join('')}</ul></div>` : ''}
    ${workers.length ? `<div class="detail-section"><h3>Execution workers</h3><ul class="list">${workers.map((worker) =>
      row(worker.name, escape(worker.role), badge('worker'), 'open-agent', worker.id)).join('')}</ul></div>` : ''}
    <div class="detail-section"><div class="conversation-heading"><h3>Recent messages</h3>
      ${button('Send message', 'new-message', id)}
    </div>${agent.executionWorker ? '' : '<div id="conversation-route"></div>'}<div id="agent-conversation"></div></div>
    <div class="actions">${button('View inherited context', 'agent-context', id)}</div>`);
  state.agentDetail = id;
  renderAgentConversation(id);
  refreshConversationRoute(id);
}

function renderAgentConversation(id) {
  const conversation = $('#agent-conversation');
  if (!conversation) return;
  const messages = state.snapshot.messages.filter((message) =>
    (message.fromType === 'agent' && message.fromId === id) ||
    (message.toType === 'agent' && message.toId === id)).slice(0, 30);
  const markup = messages.length ? messageRows(messages) : '<p class="muted">No messages yet.</p>';
  if (conversation.dataset.markup !== markup) {
    conversation.innerHTML = markup;
    conversation.dataset.markup = markup;
  }
}

async function refreshConversationRoute(id) {
  const container = $('#conversation-route');
  if (!container || state.agentDetail !== id) return;
  const companyId = state.companyId;
  if (state.conversation?.id === id && state.conversation.pending) return;
  const request = { id, pending: true };
  state.conversation = request;
  let markup;
  try {
    const { route, turns } = await api(companyUrl(`/agents/${encodeURIComponent(id)}/conversation`));
    const runner = state.snapshot.runners.find((entry) => entry.id === route?.runnerId);
    const profile = runner?.profiles.find((entry) => entry.id === route.profileId);
    const activeProfile = profile && isRunnerProfile(profile) && profile.supportsConversation;
    const selection = state.sync?.role === 'follower' ? '' : button(activeProfile ? 'Change profile' : 'Choose profile', 'conversation-profile', id);
    const latest = turns[0];
    markup = `<div class="conversation-route"><div>
      <p><strong>Conversation profile</strong></p>
      <p class="muted">${activeProfile ? escape([runner.name, profile.account || route.profileId].join(' · ')) : 'Choose a runner profile to reply to messages.'}</p>
      ${latest ? `<div class="actions conversation-status">${badge(latest.status)} <span class="muted">${escape(time(latest.createdAt))}</span></div>` : ''}
      ${latest?.error ? `<p class="form-error">${escape(latest.error)}</p>` : ''}
    </div>${selection}</div>`;
    request.route = route;
  } catch (error) {
    markup = `<p class="form-error" role="status">${escape(error.message)}</p>`;
  } finally {
    request.pending = false;
  }

  if (state.companyId !== companyId || state.agentDetail !== id || state.conversation !== request) return;
  if (container.dataset.markup !== markup) {
    const focusAction = container.contains(document.activeElement) ? document.activeElement?.dataset.action : null;
    container.innerHTML = markup;
    container.dataset.markup = markup;
    if (focusAction) container.querySelector('[data-action="conversation-profile"]')?.focus({ preventScroll: true });
  }
}

function conversationProfileForm(id) {
  const existing = state.conversation?.route;
  const profiles = state.snapshot.runners.flatMap((runner) =>
    (runner.profiles ?? []).filter(profile => isRunnerProfile(profile) && profile.supportsConversation).map((profile) => ({
      runnerId: runner.id, profileId: profile.id,
      label: [runner.name, profile.harness === 'routing' ? null : accountLabels[profile.harness] ?? profile.harness, profile.account || profile.id, runnerOnline(runner) ? null : 'Offline'].filter(Boolean).join(' · '),
    })));
  if (!profiles.length) {
    openDialog('Conversation profile', `<p>Create a profile with a Codex or Claude Code account on a runner, then choose it here.</p>
      <div class="actions form-actions">${button('View runners', 'goto-runners', '', 'primary')}</div>`);
    return;
  }
  const selected = profiles.findIndex((profile) => profile.runnerId === existing?.runnerId && profile.profileId === existing?.profileId);
  openForm('Conversation profile', [
    field('profile', 'Runner and profile', 'select', {
      options: profiles.map((profile, index) => [String(index), profile.label]), value: String(Math.max(0, selected)),
    }),
  ], 'Save profile', async ({ profile }) => {
    const { runnerId, profileId } = profiles[Number(profile)];
    await api(companyUrl(`/agents/${encodeURIComponent(id)}/conversation`), 'POST', { runnerId, profileId });
    toast('Conversation profile saved');
    openAgent(id);
  });
}

function openMessage(id) {
  const message = state.snapshot.messages.find((entry) => entry.id === id);
  if (!message) throw new Error('This message is no longer available.');
  state.detail = null;
  openDialog('Message', `
    <p><strong>${escape(party(message.fromType, message.fromId))}</strong> → ${escape(party(message.toType, message.toId))}</p>
    <p class="subtext">${escape(time(message.createdAt))}</p>
    <div class="detail-section"><p class="text-block">${escape(message.body)}</p></div>`);
}

function isRunnerProfile(profile) {
  return ['routing', 'demo'].includes(profile.harness);
}

function canEditRunner(runner) {
  return runner.builtIn && runner.ownerNode === state.sync?.nodeId && canManageLocalAccounts();
}

function openRunner(id) {
  const runner = state.snapshot.runners.find(entry => entry.id === id);
  if (!runner) throw new Error('This runner is no longer available.');
  selectedRunnerId = id;
  if (canEditRunner(runner)) return openLocalAccounts();
  render();
}

function renderRunner(runner) {
  const editable = canEditRunner(runner);
  const profiles = editable ? routingProfiles : (runner.profiles ?? []).filter(p => p.harness === 'routing')
    .map(p => ({ name: p.account, entries: p.choices ?? [], security: p.security, defaultEffort: p.defaultEffort }));
  const demoRows = (runner.profiles ?? []).filter(p => p.harness === 'demo')
    .map(p => `<li class="runner-setting"><strong>${escape(p.account)}</strong></li>`).join('');
  const profileRows = demoRows + profiles.map(profile => `<li class="runner-setting">
    <div><strong>${escape(profile.name)}</strong>
      <p class="muted">${escape([routingSecurity[profile.security], profile.defaultEffort ? `Default effort ${profile.defaultEffort}` : null].filter(Boolean).join(' · '))}</p>
      <ol>${profile.entries.map(entry => `<li>${escape(entry.model)} · ${escape(
        localAccountProfiles.find(p => editable && p.id === entry.accountId)?.account ?? entry.account ?? 'Account')}
        ${entry.reservePercent ? ` · ${entry.reservePercent}% reserve` : ''}</li>`).join('')}</ol>
    </div>${editable ? button('Edit profile', 'edit-routing-profile', profile.id) : ''}
  </li>`).join('');
  const accounts = editable ? localAccountProfiles : (runner.profiles ?? []).filter(p => !isRunnerProfile(p));
  const accountRows = accounts.filter(profile => !isRunnerProfile(profile)).map(profile => `<li class="runner-setting">
    <div><strong>${escape(profile.account)}</strong><p class="muted">${escape([accountLabels[profile.harness] ?? profile.harness, ({
      incremental: 'Incremental Chat replies', final_only: 'Completed Chat replies only', unsupported: 'Chat replies unavailable',
    })[(runner.profiles ?? []).find(account => account.id === profile.id)?.chatReplyMode]].filter(Boolean).join(' · '))}</p></div>
    ${editable ? `<div class="actions">${badge(profile.status)}
      ${button('Rename', 'rename-account', profile.id)}
      ${['managed', 'unavailable'].includes(profile.status) ? '' : button(profile.status === 'signed-in' ? 'Sign in again' : 'Sign in', 'sign-in-account', profile.id)}</div>` : ''}
  </li>`).join('');
  const heartbeat = runner.lastSeen
    ? `${runnerOnline(runner) ? 'Online' : 'Offline'} · Last seen ${time(runner.lastSeen)}`
    : awaitingFirstConnection;
  return header(runner.name, heartbeat, button('Back to runners', 'runner-list'))
    + (editable && runnerSettingsState ? `<p role="status" class="muted">${escape(runnerSettingsState)}</p>` : '')
    + panel('Profiles', profileRows ? `<ul class="list">${profileRows}</ul>` : '<p class="runner-setting muted">No routing profiles yet.</p>',
      editable ? button('New profile', 'edit-routing-profile', '', 'primary') : '')
    + panel('Accounts', accountRows ? `<ul class="list">${accountRows}</ul>` : '<p class="runner-setting muted">No accounts yet.</p>',
      editable ? button('Add account', 'add-local-account') : '')
    + (editable ? '' : '<p class="subtext">Configure accounts and profiles on this runner’s own computer.</p>')
    + (!runner.builtIn ? button('Revoke runner', 'revoke-runner', runner.id, 'danger') : '');
}

const activityTabs = { activities: 'Activities', workflows: 'Workflows', watchers: 'Watchers', people: 'People' };
// Raw Activities status values from the activities constraint in schema.sql.
const activityStatuses = new Set(['pending', 'awaiting_approval', 'ready', 'running', 'succeeded', 'failed', 'canceled', 'rejected']);

function activityState() {
  return { tab: 'activities', data: null, pending: false, error: '', filter: null };
}

function activityFilterKey() {
  // The operator API has one logical operator per browser origin.
  return `ai-studio-activity-status:operator:${state.companyId}`;
}

function setActivityFilter(value) {
  state.activity.filter = value;
  writeBrowserPreference(activityFilterKey(), value);
  activityResetStatus.textContent = '';
  render();
}

function clearActivityFilter() {
  const count = state.activity.data.activities.length;
  setActivityFilter('');
  $('#activity-status-filter')?.focus();
  activityResetStatus.textContent = count === 1 ? '1 activity shown' : `${count} activities shown`;
}

function activityUrl(section, suffix = '') {
  return companyUrl('/' + section + (suffix ? '/' + suffix : ''));
}

function activityKindName(kind) {
  return {
    run: 'Execution run',
    'run-review': 'Run review',
    'pull-request-review': 'Pull request review',
    'pull-request-update': 'Pull request update',
    'policy-change': 'Policy change',
  }[kind] ?? String(kind ?? '').replaceAll('-', ' ');
}

function activityStatus(value, kind) {
  const display = {
    pending: 'Waiting for checks', ready: 'Ready', run_queued: 'Queued', run_review_ready: 'Awaiting run review',
    waiting: 'Waiting for gate', awaiting: 'Awaiting approval', awaiting_approval: 'Awaiting approval',
    pending_approval: 'Awaiting approval', pending_checks: 'Waiting for checks', draft: 'Draft',
    active: 'Active', inactive: 'Superseded', accepted: 'Approved', rejected: 'Rejected',
  };
  return display[activityStatusKey(value, kind)] ?? labels[value] ?? String(value || '').replaceAll('_', ' ');
}

function activityStatusKey(status, kind) {
  if (status === 'ready' && kind === 'run') return 'run_queued';
  if (status === 'ready' && kind === 'run-review') return 'run_review_ready';
  return status;
}

function activityBadge(value, kind) {
  return `<span class="badge" data-status="${escape(value)}">${escape(activityStatus(value, kind))}</span>`;
}

function activitySource(activity) {
  if (['pull-request-update', 'pull-request-review'].includes(activity.kind) &&
      /^https:\/\/github\.com\/[A-Za-z0-9-]+\/[A-Za-z0-9_.-]+\/pull\/[1-9]\d*(?:#pullrequestreview-\d+)?$/.test(activity.reference)) {
    const label = activity.reference.includes('#') ? 'Open PR review' : 'Open pull request';
    return `<a class="button" href="${escape(activity.reference)}" target="_blank" rel="noopener noreferrer">${label}</a>`;
  }
  return activity.evidence?.workId ? button('Open work', 'open-work', activity.evidence.workId) : '';
}

function activityTeamName(id) {
  return id ? orgPath(id) || 'Team' : 'Company-wide';
}

function activityRoleName(id) {
  return orgRoles().find((role) => role.id === id)?.name ?? 'Named role';
}

function activityTeams(value = '') {
  return field('teamId', 'Scope', 'select', {
    options: [['', 'Company-wide'], ...orgUnits().filter((unit) => unit.kind === 'team').map((unit) => [unit.id, orgPath(unit.id)])], value,
  });
}

async function refreshActivity() {
  if (state.view !== 'activity' || !state.snapshot || state.activity.pending) return;
  const selected = state.activity;
  if (selected.filter === null) {
    const saved = readBrowserPreference(activityFilterKey());
    selected.filter = activityStatuses.has(saved) ? saved : '';
  }
  selected.pending = true;
  try {
    const [activities, workflows, watchers, people, alerts] = await Promise.all(
      ['activities', 'activity-workflows', 'activity-watchers', 'activity-people', 'activity-alerts']
        .map((section) => api(activityUrl(section))),
    );
    selected.data = { activities, workflows, watchers, people, alerts };
    selected.error = '';
  } catch (error) {
    selected.error = error.message;
  } finally {
    selected.pending = false;
    if (state.activity === selected) render();
  }
}

function renderActivity() {
  const { tab, data, error } = state.activity;
  const actions = `<div class="actions">${button('Reviewer access', 'reviewer-access')}${
    canEditOrganization() ? button('+ New activity', 'new-activity', '', 'primary') : ''
  }</div>`;
  const tabs = `<div class="segment activity-subnav" role="group" aria-label="Activity views">${Object.entries(activityTabs).map(([id, label]) =>
    `<button type="button" data-action="activity-tab" data-value="${id}" aria-pressed="${tab === id}">${label}</button>`,
  ).join('')}</div>`;
  let body = '<p class="loading">Loading activity…</p>';
  if (data) {
    const renderer = { activities: renderActivityList, workflows: renderActivityWorkflows, watchers: renderActivityWatchers, people: renderActivityPeople };
    body = renderer[tab](data);
  }
  if (error) body = `<p class="form-error banner" role="status">${escape(error)}</p>` + (data ? body : button('Retry', 'refresh-activity'));
  return header('Activity', 'Track outcomes, apply workflow gates, and surface items that need attention.', actions) + tabs + body;
}

function renderActivityList({ activities }) {
  const { filter } = state.activity;
  const statuses = [...new Set(activities.map(({ status }) => status))];
  if (filter && !statuses.includes(filter)) statuses.push(filter);
  const controls = `<div class="activity-filter-controls">
    <label class="activity-filter"><span class="muted">Status</span>
      <select id="activity-status-filter">${option('', 'All statuses', filter)}
        ${statuses.map((status) => option(status, activityStatus(status), filter)).join('')}</select></label>
    ${filter ? button('Clear status filter', 'clear-activity-filter') : ''}
  </div>`;
  const records = activities.filter((activity) => !filter || activity.status === filter);
  const list = records.length ? `<ul class="list activity-list">${records.map((activity) => row(activity.title,
    `${escape(activityKindName(activity.kind))} · ${escape(activityTeamName(activity.teamId))} · ${escape(time(activity.finishedAt || activity.startedAt || activity.createdAt))}`,
    `<div class="actions">${activityBadge(activity.status, activity.kind)}${activitySource(activity)}</div>`, 'open-activity', activity.id,
  )).join('')}</ul>` : empty(activities.length ? 'No activities with this status' : 'No activities recorded yet',
    activities.length ? '' : 'Record a release, build, review, incident, or another outcome.', '', '◷');
  return panel('Activity log', list, controls);
}

function renderActivityWorkflows({ workflows }) {
  const content = workflows.length ? `<ul class="list">${workflows.map((workflow) => row(workflow.name,
    `${escape(workflow.kind)} · ${escape(activityTeamName(workflow.teamId))} · Version ${escape(workflow.version)} · ${workflow.steps?.length ?? 0} gates`,
    activityBadge(workflow.active ? 'active' : 'inactive'), 'open-activity-workflow', workflow.id,
  )).join('')}</ul>` : empty('No workflows defined', 'Define ordered checks and named-role approvals for an activity type.', '', '▤');
  return panel('Workflow definitions', content,
    canEditOrganization() ? button('Add workflow', 'new-activity-workflow', '', 'primary') : '');
}

function describeWatcher(watcher) {
  return watcher.trigger === 'overdue'
    ? `Overdue after ${watcher.seconds} seconds`
    : `Event · ${watcher.eventType}`;
}

function renderActivityWatchers({ watchers, alerts }) {
  const list = watchers.length ? `<ul class="list">${watchers.map((watcher) => row(watcher.name,
    `${escape(watcher.kind)} · ${escape(activityTeamName(watcher.teamId))} · ${escape(describeWatcher(watcher))} · ${watcher.action === 'create-task' ? 'Create task and notify' : 'Notify'} ${escape(watcher.agentId ? agentName(watcher.agentId) : 'Operator')}`,
    canEditOrganization() ? `<div class="actions">${button('Edit', 'edit-activity-watcher', watcher.id)}${button('Remove', 'delete-activity-watcher', watcher.id, 'danger')}</div>` : '',
  )).join('')}</ul>` : empty('No watchers configured', 'Create a watcher for overdue activity or a specific event.', '', '◉');
  const notifications = alerts.length ? `<ul class="list">${alerts.map((alert) => {
    const watcher = watchers.find((entry) => entry.id === alert.watcherId);
    return row(alert.message ?? alert.title ?? watcher?.name ?? 'Activity alert',
      escape(time(alert.createdAt)), alert.followUpWorkId ? button('Open follow-up', 'open-work', alert.followUpWorkId) : '',
      alert.activityId ? 'open-activity' : '', alert.activityId);
  }).join('')}</ul>` : empty('No alerts', 'Alert history appears here when watchers match.', '', '◉');
  return panel('Watchers', list, canEditOrganization() ? button('Add watcher', 'new-activity-watcher', '', 'primary') : '') +
    panel('Alerts', notifications);
}

function renderActivityPeople({ people }) {
  const records = people.length ? `<ul class="list">${people.map((person) => row(person.name,
    (person.roles ?? []).map(({ roleId, teamId }) => escape(`${activityRoleName(roleId)} · ${activityTeamName(teamId)}`)).join('<br>'),
    person.revokedAt ? activityBadge('revoked') : canEditOrganization() ? `<div class="actions">${
      button('Add role', 'add-activity-person-role', person.id)
    }${button('Revoke', 'revoke-activity-person', person.id, 'danger')}</div>` : '',
  )).join('')}</ul>` : empty('No named approvers', 'Add a person with the role and team scope required by an approval gate.', '', '◈');
  return panel('Named approvers', records, canEditOrganization() ? button('Add approver', 'new-activity-person', '', 'primary') : '');
}

function activityKindField(value = '') {
  return field('kind', 'Activity type', 'text', {
    required: true, maxLength: 60, value, placeholder: 'release, build, or incident',
    hint: 'Use lowercase letters, digits, and hyphens. Match the type on activities, workflows, and watchers.',
  });
}

function activityEvidenceFields(activity) {
  return [
    field('reference', 'Reference', 'text', { value: activity?.reference ?? '', maxLength: 1000, placeholder: 'Build ID, PR, or other tracking reference' }),
    field('evidence', 'Evidence', 'textarea', { value: typeof activity?.evidence === 'object' ? (Object.keys(activity.evidence || {}).length ? safeResult(activity.evidence) : '') : activity?.evidence ?? '', maxLength: 32000, placeholder: 'Record results, links, or other evidence.' }),
    field('checks', 'Check results', 'textarea', {
      value: activity?.checks ? Object.entries(activity.checks).map(([key, passed]) => `${key}=${passed ? 'pass' : 'fail'}`).join('\n') : '',
      placeholder: 'tests=pass\nsecurity-review=pass',
      hint: 'One check per line using its workflow key, followed by =pass or =fail.',
    }),
  ];
}

function parseActivityChecks(input) {
  const checks = Object.create(null);
  for (const line of input.split('\n').map((entry) => entry.trim()).filter(Boolean)) {
    const result = /^([^=\s]+)\s*=\s*(pass|fail|true|false)$/i.exec(line);
    if (!result) throw new Error('Use key=pass or key=fail for each check result.');
    const [, key, status] = result;
    if (Object.hasOwn(checks, key)) throw new Error(`Check ${key} appears more than once.`);
    checks[key] = ['pass', 'true'].includes(status.toLowerCase());
  }
  return checks;
}

function activityEvidence({ reference, evidence, checks }) {
  let content = evidence.trim();
  if (content.startsWith('{')) {
    try {
      const parsed = JSON.parse(content);
      if (parsed && typeof parsed === 'object' && !Array.isArray(parsed)) content = parsed;
    } catch {}
  }
  return { reference: reference.trim(), evidence: content, checks: parseActivityChecks(checks) };
}

async function saveActivity(path, method, values, notice) {
  const result = await api(path, method, values);
  dialog.close();
  if (notice) toast(notice);
  if (state.activity.pending) {
    state.activity = { ...state.activity, pending: false };
  }
  await refreshActivity();
  return result;
}

function newActivityForm() {
  openForm('New activity', [
    field('title', 'Title', 'text', { required: true, maxLength: 240 }),
    activityKindField(),
    activityTeams(),
    ...activityEvidenceFields(),
  ], 'Create activity', ({ title, kind, teamId, ...details }) =>
    saveActivity(activityUrl('activities'), 'POST', { title, kind, teamId: teamId || null, ...activityEvidence(details) }, 'Activity created'));
}

function activityStepName(step) {
  return step.label || (step.type === 'approval' ? activityRoleName(step.roleId) : step.key);
}

function activityStepRows(steps, stepIndex, status) {
  return `<ol class="workflow-steps">${steps.map((step, index) => {
    const scope = step.type === 'approval' ? `Approval · ${activityRoleName(step.roleId)}` : `Check · ${step.key}`;
    return `<li><div><strong>${escape(activityStepName(step))}</strong><div class="muted">${escape(scope)}</div></div>
      ${Number.isInteger(stepIndex) && index <= stepIndex ? activityBadge(index < stepIndex ? 'succeeded' : ['rejected', 'canceled'].includes(status) ? status : 'waiting') : ''}</li>`;
  }).join('')}</ol>`;
}

function openActivityWorkflow(id) {
  const workflow = state.activity.data?.workflows.find((item) => item.id === id);
  if (!workflow) throw new Error('This workflow is no longer available.');
  openDialog(workflow.name, `
    <div class="activity-meta">${activityBadge(workflow.active ? 'active' : 'inactive')}
      <span class="muted">${escape(workflow.kind)} · ${escape(activityTeamName(workflow.teamId))} · Version ${escape(workflow.version)}</span>
    </div>
    <div class="detail-section"><h3>Workflow gates</h3>${activityStepRows(workflow.steps ?? [])}</div>
    ${workflow.active && canEditOrganization() ? `<div class="actions form-actions">${button('Deactivate', 'retire-activity-workflow', id)}${button('Create new version', 'edit-activity-workflow', id, 'primary')}</div>` : ''}`);
}

function workflowStepEditor(step, team) {
  const check = step.type === 'check';
  const section = document.createElement('fieldset');
  section.className = 'workflow-editor-step';
  section.dataset.stepType = step.type;
  section.innerHTML = `<legend>${check ? 'Check' : 'Approval'}</legend>
    ${field('gateLabel', 'Label', 'text', { required: true, value: step.label || '', maxLength: 180 })}
    ${check ? field('gateKey', 'Check key', 'text', { required: true, value: step.key || '', placeholder: 'release-tests', maxLength: 60 })
      : field('gateRole', 'Approver role', 'select', {
        required: true, value: step.roleId || '', options: roleOptionsForTeam(team),
      })}
    <div class="actions workflow-editor-actions"><button type="button" class="button" data-step-move="up">Move up</button>
      <button type="button" class="button" data-step-move="down">Move down</button>
      <button type="button" class="button button--danger" data-step-move="remove">Remove gate</button>
    </div>`;
  section.addEventListener('click', (event) => {
    const move = event.target.closest('[data-step-move]')?.dataset.stepMove;
    if (move === 'up' && section.previousElementSibling) section.previousElementSibling.before(section);
    if (move === 'down' && section.nextElementSibling) section.nextElementSibling.after(section);
    if (move === 'remove') section.remove();
    else if (move) event.target.focus();
  });
  return section;
}

function activityWorkflowForm(workflow) {
  if (!canSaveCompanyConfiguration()) return;
  const title = workflow ? 'Create workflow version' : 'Add workflow';
  openForm(title, [
    field('name', 'Name', 'text', { required: true, maxLength: 180, value: workflow?.name }),
    ...(workflow ? [`<p class="muted">${escape(workflow.kind)} · ${escape(activityTeamName(workflow.teamId))}</p>`]
      : [activityKindField(), activityTeams()]),
    `<section class="workflow-editor"><h3>Ordered gates</h3><div id="activity-step-editor"></div>
      <div class="actions"><button type="button" class="button" data-add-step="check">Add check</button>
        <button type="button" class="button" data-add-step="approval">Add approval</button></div></section>`,
  ], workflow ? 'Save new version' : 'Create workflow', ({ name, kind, teamId }) => {
    const steps = [...$('#activity-step-editor').children].map((step) => {
      const type = step.dataset.stepType;
      const label = step.querySelector('[name=gateLabel]').value;
      return type === 'check'
        ? { type, label, key: step.querySelector('[name=gateKey]').value }
        : { type, label, roleId: step.querySelector('[name=gateRole]').value };
    });
    if (steps.length < 1 || steps.length > 12) throw new Error('Define between one and twelve gates.');
    return saveActivity(activityUrl('activity-workflows'), 'POST',
      { name, kind: workflow?.kind ?? kind, teamId: workflow ? (workflow.teamId || null) : (teamId || null), steps, ...(workflow ? { replacesId: workflow.id } : {}) }, 'Workflow saved');
  });
  const container = $('#activity-step-editor');
  const team = dialogBody.querySelector('[name=teamId]');
  for (const step of workflow?.steps ?? [{ type: 'check' }]) container.append(workflowStepEditor(step, team?.value ?? workflow?.teamId ?? ''));
  team?.addEventListener('change', () => {
    for (const role of container.querySelectorAll('[name=gateRole]')) {
      const selected = role.value;
      role.innerHTML = roleOptionsForTeam(team.value).map(([id, name]) => option(id, name, selected)).join('');
    }
  });
  for (const control of dialogBody.querySelectorAll('[data-add-step]')) {
    control.addEventListener('click', () => {
      if (container.children.length >= 12) {
        toast('A workflow can have up to twelve gates.');
        return;
      }
      const step = workflowStepEditor({ type: control.dataset.addStep }, team?.value ?? workflow?.teamId ?? '');
      container.append(step);
      step.querySelector('input')?.focus();
    });
  }
}

const activityEventNames = {
  requested: 'Requested', approval_requested: 'Approval requested', ready: 'Ready',
  started: 'Started', succeeded: 'Succeeded', failed: 'Failed', canceled: 'Canceled',
  decision: 'Decision recorded', completed: 'Completed', superseded: 'Revision superseded',
};

function activityEventName(event) {
  return activityEventNames[event] ?? String(event || '').replaceAll('_', ' ');
}

function activityRecordDetails(activity) {
  const evidence = typeof activity.evidence === 'object' && activity.evidence !== null
    ? (Object.keys(activity.evidence).length ? JSON.stringify(activity.evidence, null, 2) : '')
    : activity.evidence;
  const descriptions = Object.entries(activity.checks ?? {});
  return `<div class="activity-meta">
      ${activityBadge(activity.status, activity.kind)} <span class="muted">${escape(activityKindName(activity.kind))} · Revision ${escape(activity.revision)}</span>
    </div>
    ${activity.reference ? `<p class="subtext activity-evidence detail-meta">Reference <code>${escape(activity.reference)}</code></p>` : ''}
    ${evidence ? `<div class="detail-section activity-evidence"><h3>Evidence</h3><pre class="activity-payload">${escape(evidence)}</pre></div>` : ''}
    ${descriptions.length ? `<div class="detail-section"><h3>Check results</h3><ul class="list">${descriptions.map(([key, passed]) =>
      row(key, '', activityBadge(passed ? 'succeeded' : 'failed'))).join('')}</ul></div>` : ''}`;
}

function activityDecisionMarkup(decision) {
  const name = decision.personName ?? decision.approverName ?? decision.name ?? 'Named approver';
  return row(`${name} · ${decision.decision === 'approve' ? 'Approved' : 'Rejected'}`,
    escape(decision.note ?? ''), `<span class="muted">Revision ${escape(decision.revision)}</span>`);
}

function activityEventMarkup(event) {
  const timestamp = event.occurredAt || event.createdAt;
  return row(activityEventName(event.eventType), `Revision ${escape(event.revision)}${event.evidence?.note ? ` · ${escape(event.evidence.note)}` : ''}`,
    `<time class="muted" datetime="${escape(timestamp)}">${escape(time(timestamp))}</time>`);
}

async function openActivity(id) {
  const company = state.companyId;
  const detail = await api(activityUrl('activities', encodeURIComponent(id)));
  if (company !== state.companyId) return;
  const { activity, workflow, events, decisions } = detail;
  const terminal = ['succeeded', 'failed', 'canceled'].includes(activity.status);
  const generic = activity.sourceType === 'generic';
  const controlNames = {
    start: 'Start', succeed: 'Mark succeeded', fail: 'Mark failed', cancel: 'Cancel activity', revise: 'Revise evidence',
  };
  const available = !generic || !canEditOrganization() || terminal ? [] : activity.status === 'running'
    ? ['succeed', 'fail', 'cancel']
    : ['revise', ...(activity.status === 'ready' ? ['start'] : []), ...(activity.status === 'rejected' ? [] : ['cancel'])];
  const controls = available.map((action) =>
    button(controlNames[action], 'transition-activity', `${activity.id}:${action}`, action === 'start' ? 'primary' : '')).join('');
  const source = activity.kind === 'policy-change' && activity.sourceId
    ? button('View policy proposal', 'activity-policy-source', activity.sourceId)
    : activitySource(activity);
  const workflowSummary = workflow ? `<div class="detail-section"><h3>${escape(workflow.name)}</h3>
    <p class="muted">Workflow version ${escape(workflow.version)} · ${escape(activityTeamName(activity.teamId))}</p>
    ${activityStepRows(workflow.steps ?? [], activity.stepIndex, activity.status)}</div>` : '';
  state.detail = null;
  openDialog(activity.title, `
    ${activityRecordDetails(activity)}
    ${workflowSummary}
    ${activity.status === 'awaiting_approval' ? '<p class="muted">This revision needs a decision from a named approver.</p>' : ''}
    ${controls || source ? `<div class="actions detail-meta">${controls}${source}</div>` : ''}
    <div class="detail-section"><h3>Decision history</h3>${decisions?.length ? `<ul class="list">${decisions.map(activityDecisionMarkup).join('')}</ul>` : '<p class="muted">No decisions yet.</p>'}</div>
    <div class="detail-section"><h3>Timeline</h3>${events?.length ? `<ul class="list">${events.map(activityEventMarkup).join('')}</ul>` : '<p class="muted">No recorded events.</p>'}</div>`);
}

async function transitionActivity(value) {
  const [id, action] = value.split(':');
  const destination = activityUrl('activities', `${encodeURIComponent(id)}/transition`);
  if (action === 'start' || action === 'cancel') {
    const start = action === 'start';
    confirmAction(start ? 'Start activity' : 'Cancel activity',
      start ? 'This records the activity’s start time.' : 'This marks the activity canceled.',
      start ? 'Start activity' : 'Cancel activity',
      () => saveActivity(destination, 'POST', { action }, start ? 'Activity started' : 'Activity canceled'));
    return;
  }
  const { activity } = await api(activityUrl('activities', encodeURIComponent(id)));
  const revise = action === 'revise';
  openForm(revise ? 'Revise activity evidence' : action === 'succeed' ? 'Mark activity succeeded' : 'Mark activity failed', [
    ...(revise ? ['<p>Revising the evidence starts a new revision and evaluates its gates again.</p>'] : []),
    ...(revise ? activityEvidenceFields(activity) : [field('note', 'Outcome note', 'textarea', { maxLength: 10000 })]),
  ], revise ? 'Save revision' : 'Record outcome', (details) =>
    saveActivity(destination, 'POST', { action, ...(revise ? activityEvidence(details) : details) }, revise ? 'Activity revised' : 'Outcome recorded'));
}

function watcherForm(watcher) {
  if (!canSaveCompanyConfiguration()) return;
  const eventKinds = ['requested', 'started', 'succeeded', 'failed', 'canceled', 'decision', 'completed', 'superseded'];
  openForm(watcher ? 'Edit watcher' : 'Add watcher', [
    field('name', 'Name', 'text', { required: true, value: watcher?.name, maxLength: 160 }),
    activityKindField(watcher?.kind),
    activityTeams(watcher?.teamId ?? ''),
    field('action', 'When it matches', 'select', {
      value: watcher?.action ?? 'notify', options: [['notify', 'Send an alert'], ['create-task', 'Create a task and send an alert']],
    }),
    field('agentId', 'Alert recipient', 'select', {
      value: watcher?.agentId ?? '',
      options: [['', 'Operator'], ...state.snapshot.agents.filter((agent) => !agent.executionWorker).map((agent) => [agent.id, agent.name])],
    }),
    field('trigger', 'Trigger', 'select', { value: watcher?.trigger ?? 'overdue', options: [
      ['overdue', 'Overdue'],
      ['event', 'Activity event'],
    ] }),
    field('seconds', 'Threshold (seconds)', 'number', {
      value: watcher?.seconds ?? 900, min: 1, max: 31536000,
      hint: 'Starts counting once the activity is marked running.',
    }),
    field('eventType', 'Event', 'select', {
      value: watcher?.eventType ?? 'completed',
      options: eventKinds.map((event) => [event, activityEventName(event)]),
    }),
  ], 'Save watcher', ({ name, kind, teamId, action, agentId, trigger, seconds, eventType }) =>
    saveActivity(activityUrl('activity-watchers', watcher?.id ?? ''), watcher ? 'PATCH' : 'POST',
      { name, kind, teamId: teamId || null, action, agentId: agentId || null, trigger, ...(trigger === 'overdue' ? { seconds: Number(seconds) } : { eventType }) }, 'Watcher saved'));
  const form = dialogBody.querySelector('form');
  const { trigger, seconds, eventType } = form.elements;
  const update = () => {
    const overdue = trigger.value === 'overdue';
    seconds.closest('label').hidden = !overdue;
    seconds.required = overdue;
    seconds.disabled = !overdue;
    eventType.closest('label').hidden = overdue;
    eventType.disabled = overdue;
  };
  trigger.addEventListener('change', update);
  update();
}

function activityPersonForm(person) {
  if (!canSaveCompanyConfiguration()) return;
  const options = roleOptionsForTeam('');
  if (!orgRoles().length) {
    openDialog('Add approver', `<p>Define an organization role before adding a named approver.</p>
      <div class="actions form-actions">${button('View organization', 'goto-organization', '', 'primary')}</div>`);
    return;
  }
  openForm(person ? 'Add approver role' : 'Add named approver', [
    ...(person ? [`<p>${escape(person.name)}</p>`] : [field('name', 'Name', 'text', { required: true, maxLength: 160 })]),
    activityTeams(),
    field('roleId', 'Approver role', 'select', { required: true, options }),
  ], person ? 'Add role' : 'Issue personal token', async ({ name, roleId, teamId }) => {
    if (person) return saveActivity(activityUrl('activity-people', `${encodeURIComponent(person.id)}/roles`), 'POST',
      { roleId, teamId: teamId || null }, 'Approver role added');
    const result = await api(activityUrl('activity-people'), 'POST', { name, roleId, teamId: teamId || null });
    const url = new URL(location.href);
    url.hash = 'approvals';
    openDialog(`Approver access for ${result.name || name}`, `
      <p>The personal token is shown once. Share it with the approver and send them the review page address.</p>
      <label class="field detail-meta"><span>Personal token</span><textarea class="credential-value" id="approver-token" readonly>${escape(result.token)}</textarea></label>
      <label class="field detail-meta"><span>Review page</span><input id="approver-url" value="${escape(url.href)}" readonly></label>
      <div class="actions form-actions">
        ${button('Copy token', 'copy-activity-field', 'approver-token')}
        ${button('Copy review link', 'copy-activity-field', 'approver-url')}
      </div>`);
    refreshActivity();
  });
  const form = dialogBody.querySelector('form');
  form.elements.teamId.addEventListener('change', () => {
    const selected = form.elements.roleId.value;
    form.elements.roleId.innerHTML = roleOptionsForTeam(form.elements.teamId.value)
      .map(([id, name]) => option(id, name, selected)).join('');
  });
}

async function refreshReviewer() {
  if (state.view !== 'approvals') return;
  const reviewer = state.reviewer;
  if (!reviewer.token || reviewer.pending) {
    render();
    return;
  }
  reviewer.pending = true;
  try {
    reviewer.data = await api('/approvals', 'GET', undefined, true);
    reviewer.error = '';
  } catch (error) {
    reviewer.error = error.message;
    if (error.status === 401 && state.reviewer === reviewer) {
      reviewer.data = null;
      reviewer.token = '';
      sessionStorage.removeItem('ai-studio-reviewer-token');
    }
  } finally {
    reviewer.pending = false;
    if (state.reviewer === reviewer && state.view === 'approvals') render();
  }
}

function renderReviewer() {
  const { error, data, token } = state.reviewer;
  const controls = `<div class="actions">${button('Workspace', 'admin-workspace')}
    ${token ? button('Sign out', 'reviewer-sign-out') : ''}</div>`;
  const login = `<form id="reviewer-form" class="panel auth-panel">
    <label class="field"><span>Personal approval token</span><input name="token" type="password" autocomplete="current-password" required></label>
    <div class="actions form-actions"><button class="button button--primary" type="submit">Open approvals</button></div></form>`;
  const list = data === null ? login : data.length ? `<ul class="list">${data.map(({ activity, step, approver }) => row(
    activity.title,
    `${escape(activity.kind)} · ${escape(activityStepName(step))}${approver?.name ? ` · ${escape(approver.name)}` : ''}`,
    activityBadge('awaiting_approval'), 'open-personal-approval', activity.id,
  )).join('')}</ul>` : empty('No approvals assigned', 'Requests for your named roles and teams will appear here.', '', '◷');
  return header('Approvals', 'Review evidence and record a decision using your personal token.', controls) +
    (error ? `<p class="form-error banner" role="status">${escape(error)}</p>` : '') +
    (data === null ? list : panel('Pending decisions', list));
}

function openPersonalApproval(id) {
  const entry = state.reviewer.data?.find(({ activity }) => activity.id === id);
  if (!entry) throw new Error('This approval is no longer pending.');
  const { activity, step, approver } = entry;
  openDialog(activity.title, `
    ${activityRecordDetails(activity)}
    <div class="detail-section"><h3>${escape(activityStepName(step))}</h3>${approver?.name ? `<p class="muted">Recorded as ${escape(approver.name)}</p>` : ''}</div>
    <div class="actions form-actions">${button('Reject', 'reject-personal-approval', id, 'danger')}
      ${button('Approve', 'approve-personal-approval', id, 'primary')}</div>`);
}

function personalDecision(id, decision) {
  const entry = state.reviewer.data?.find(({ activity }) => activity.id === id);
  if (!entry) throw new Error('This approval is no longer pending.');
  const { activity, step } = entry;
  const action = decision === 'approve' ? 'Approve' : 'Reject';
  openForm(`${action} activity`, [
    `<p>${escape(activity.title)} · Revision ${escape(activity.revision)}</p>`,
    field('note', 'Decision note', 'textarea', { maxLength: 10000 }),
  ], action, async ({ note }) => {
    try {
      await api(`/approvals/${encodeURIComponent(id)}`, 'POST',
        { stepId: step.id, revision: activity.revision, decision, ...(note.trim() ? { note: note.trim() } : {}) }, true);
      dialog.close();
      toast(decision === 'approve' ? 'Approval recorded' : 'Rejection recorded');
    } finally {
      await refreshReviewer();
    }
  });
}

function clearReviewer() {
  sessionStorage.removeItem('ai-studio-reviewer-token');
  state.reviewer = { token: '', data: null, error: '', pending: false };
  render();
}

function selectView(view) {
  if (!Object.hasOwn(views, view)) return;
  const leavingReviewer = ['approvals', 'chat'].includes(state.view) && !['approvals', 'chat'].includes(view);
  if (state.view !== view) saveChatReadingPosition($('.chat-timeline'));
  if ((state.view === 'chat') !== (view === 'chat')) state.chats = chatState();
  if (state.view !== view && isChatView(state.view)) {
    state.chats.firstMessage?.close();
    state.chats.focusComposer = null;
  }
  if (state.view !== view && dialog.open) dialog.close();
  if (state.view !== view && chatHideDialog.open) chatHideDialog.close();
  state.view = view;
  if (location.hash !== `#${view}`) history.pushState(null, '', `#${view}`);
  render();
  if (view === 'organization') refreshContext();
  if (view === 'activity') refreshActivity();
  if (view === 'work') loadRepositoryIssues();
  if (view === 'approvals') refreshReviewer();
  if (view === 'inbox' && state.companyId) refreshChats();
  if (view === 'chat') refreshGuestChats();
  if (view === 'usage') refreshUsage();
  if (leavingReviewer) refresh();
}

const actions = {
  'chat-new': () => openFirstChat(),
  'chat-resume-first': id => openFirstChat(id),
  'chat-sign-out': () => {
    void clearChatImages(currentChatDraftScope());
    clearChatDraftScope(currentChatDraftScope());
    state.chats.firstMessage?.clear();
    state.chatGuest = { token: '', company: null };
    state.chats = chatState();
    sessionStorage.removeItem('ai-studio-chat-token');
    render();
  },
  'chat-add-person': chatPersonForm,
  'chat-select': selectChat,
  'chat-back': () => showChatHistory(),
  'chat-refresh': refreshChats,
  'chat-retry-list': async () => {
    await refreshChatList(state.chats, chatRequester());
    if (document.activeElement === document.body) $('#chat-search')?.focus({ preventScroll: true });
  },
  'chat-clear-search': () => {
    state.chats.query = '';
    state.chats.historyScroll = 0;
    render();
    $('#chat-search')?.focus({ preventScroll: true });
  },
  'chat-jump-latest': () => {
    const chat = state.chats;
    chat.historyRestore = { thread: chat.selected, position: { follow: true }, pending: false };
    chat.newPosts = 0;
    chat.positionNotice = '';
    saveChatDraft(chatPositionKey(chat.selected), null);
    render();
    $('#chat-timeline')?.focus({ preventScroll: true });
  },
  'chat-send-text': () => sendChatDraft(true),
  'chat-edit-images': () => {
    const key = activeChatDraftKey();
    storeChatDraft(key, { ...getChatDraft(key), editingImages: true });
    syncExistingImageDraft();
    $('#chat-draft')?.focus();
  },
  'chat-discard-draft': () => {
    const key = chatDraftKey(currentChatDraftScope(), state.chats.selected);
    if (getChatDraft(key).operation) return;
    saveChatDraft(key, null);
    void existingChatImages()?.clear();
    state.chats.mention = null;
    render();
    $('#chat-draft')?.focus();
  },
  'chat-edit-revision': index => changeSavedChatRevision(Number(index), true),
  'chat-discard-revision': index => changeSavedChatRevision(Number(index), false),
  'chat-hide': hideChat,
  'chat-cancel-reply': id => controlChatReply(id, 'cancel'),
  'chat-retry-reply': id => controlChatReply(id, 'retry'),
  'chat-mention': (id) => {
    const chat = state.chats;
    const member = chat.thread?.members.find(person => person.id === id);
    const input = $('#chat-draft');
    if (!chat.mention || !member || !input) return;
    const prefix = `${input.value.slice(0, chat.mention.start)}@${member.name} `;
    input.value = prefix + input.value.slice(chat.mention.end);
    editChatDraft({ body: input.value, mentions: { ...getChatDraft(activeChatDraftKey()).mentions, [member.name]: member.id } });
    chat.mention = null;
    sizeChatDraft(input);
    $('#chat-mentions').innerHTML = '';
    input.focus();
    input.setSelectionRange(prefix.length, prefix.length);
  },
  'chat-earlier': async () => {
    const chat = state.chats;
    const { selected, cursor } = chat;
    if (!cursor || chat.earlierRequest || chat.historyRestore?.pending) return;
    const load = {};
    chat.earlierRequest = load;
    const current = () => state.chats === chat && chat.earlierRequest === load;
    try {
      const page = await chatRequest(`/${selected}?before=${encodeURIComponent(cursor)}`);
      if (!current()) return;
      const position = chatReadingPosition($('#chat-timeline'), true);
      chat.older = [...page.posts, ...chat.older];
    for (const reply of page.replySnapshots ?? []) {
        const known = chat.olderReplies.get(reply.turnId);
        if (!known || known.sequence <= reply.sequence) chat.olderReplies.set(reply.turnId, reply);
      }
      chat.cursor = page.older;
      chat.earlierFailed = false;
      chat.historyRestore = { thread: selected, position, pending: false };
    } catch {
      if (current()) chat.earlierFailed = true;
    } finally {
      if (current()) {
        chat.earlierRequest = null;
        if (chatIsCurrent(chat)) {
          render();
          if (document.activeElement === document.body) $('#chat-timeline')?.focus({ preventScroll: true });
        }
      }
    }
  },
  'refresh-activity': refreshActivity,
  'clear-activity-filter': clearActivityFilter,
  'activity-tab': (tab) => { if (Object.hasOwn(activityTabs, tab)) { state.activity.tab = tab; render(); } },
  'new-activity': newActivityForm,
  'open-activity': openActivity,
  'activity-policy-source': async (id) => {
    policyProposals = await api(companyUrl('/context-proposals'));
    return openPolicyProposal(id);
  },
  'transition-activity': transitionActivity,
  'new-activity-workflow': () => activityWorkflowForm(),
  'edit-activity-workflow': (id) => activityWorkflowForm(state.activity.data.workflows.find((workflow) => workflow.id === id)),
  'open-activity-workflow': openActivityWorkflow,
  'retire-activity-workflow': (id) => confirmAction('Deactivate workflow',
    'Future activities will stop using this version. Existing activities keep their assigned gates.', 'Deactivate workflow',
    () => saveActivity(activityUrl('activity-workflows', encodeURIComponent(id)), 'DELETE', undefined, 'Workflow deactivated')),
  'new-activity-watcher': () => watcherForm(),
  'edit-activity-watcher': (id) => watcherForm(state.activity.data.watchers.find((watcher) => watcher.id === id)),
  'delete-activity-watcher': (id) => confirmAction('Remove watcher',
    'This stops new alerts from this watcher. Its previously recorded alerts remain.', 'Remove watcher',
    () => saveActivity(activityUrl('activity-watchers', encodeURIComponent(id)), 'DELETE', undefined, 'Watcher removed')),
  'new-activity-person': () => activityPersonForm(),
  'revoke-activity-person': (id) => confirmAction('Revoke personal token',
    'This removes approval access for this person. Their earlier decisions remain in activity history.', 'Revoke token',
    () => saveActivity(activityUrl('activity-people', encodeURIComponent(id)), 'DELETE', undefined, 'Token revoked')),
  'add-activity-person-role': (id) => activityPersonForm(state.activity.data.people.find((person) => person.id === id)),
  'copy-activity-field': async (id) => {
    const field = document.getElementById(id);
    try {
      await navigator.clipboard.writeText(field.value);
      toast('Copied');
    } catch {
      field.focus();
      field.select();
    }
  },
  'reviewer-access': () => selectView('approvals'),
  'admin-workspace': () => selectView('activity'),
  'reviewer-sign-out': clearReviewer,
  'open-personal-approval': openPersonalApproval,
  'approve-personal-approval': (id) => personalDecision(id, 'approve'),
  'reject-personal-approval': (id) => personalDecision(id, 'reject'),
  'promote-peer': () => confirmAction('Move master here', 'The current master must be reachable and all runs must finish or be canceled. This moves coordination for every company in the installation.', 'Move master', () =>
    mutate('/sync/promote', 'POST', {}, 'This install is now the master')),
  'new-company': companyForm,
  'new-agent': () => agentForm(),
  'new-department': (id) => orgUnitForm('department', id),
  'new-team': (id) => orgUnitForm('team', id),
  'new-role': orgRoleForm,
  'toggle-org-node': (key) => {
    const { collapsed } = state.context;
    if (!collapsed.delete(key)) collapsed.add(key);
    renderOrganizationTree();
  },
  'more-org-context': () => refreshContext(false, true),
  'open-org-repository': openOrgRepository,
  'company-repository-settings': () => {
    const alias = companyRepositoryAlias();
    if (alias) openOrgRepository(alias);
  },
  'new-work-repository': workRepositoryForm,
  'edit-checkout-scope': checkoutScopeForm,
  'open-org-unit': openOrgUnit,
  'open-org-role': openOrgRole,
  'edit-role-staffing': editRoleStaffing,
  'add-team-agent': agentForm,
  'edit-agent-assignment': editAgentAssignment,
  'goto-organization': () => { dialog.close(); selectView('organization'); },
  'new-context': (scope) => contextForm(undefined, scope),
  'new-policy': (scope) => contextForm(undefined, scope, 'policy'),
  'new-prompt': (scope) => contextForm(undefined, scope, 'prompt'),
  'format-markdown': formatMarkdown,
  'preview-markdown': previewMarkdown,
  'policy-proposals': openPolicyProposals,
  'open-policy-proposal': openPolicyProposal,
  'dismiss-policy-proposal': (id) => decidePolicyProposal(id, 'dismiss'),
  'apply-policy-proposal': (id) => decidePolicyProposal(id, 'apply'),
  'context-repository': contextRepositoryForm,
  'choose-checkout': chooseCheckout,
  'open-context': openContext,
  'edit-context': async (id) => contextForm(await api(contextUrl(id))),
  'delete-org-item': deleteOrganizationItem,
  'delete-context': (id) => confirmAction('Delete context entry', 'This removes the entry from agent context.', 'Delete entry', async () => {
    await mutate(contextUrl(id), 'DELETE', {}, 'Context entry deleted');
    refreshContext(true);
  }),
  'agent-context': (id) => {
    dialog.close();
    selectView('organization');
    filterContext(id, '');
  },
  'conversation-profile': conversationProfileForm,
  'prepare-repository-issue': prepareRepositoryIssue,
  'refresh-repository-issues': () => loadRepositoryIssues(undefined, { force: true }),
  'clear-issue-filters': () => {
    const request = loadRepositoryIssues(defaultIssueFilters, { announceCount: true });
    $('#issue-filters select[name=repository]')?.focus();
    return request;
  },
  'issue-page': (direction) => loadIssuePage(state.trackerIssues.index + Number(direction)),
  'add-issue-label': (label) => {
    const filters = state.trackerIssues.filters;
    if (!filters.labels.includes(label)) return loadRepositoryIssues({ ...filters, labels: [...filters.labels, label] });
  },
  'remove-issue-label': (label) => {
    const filters = state.trackerIssues.filters;
    return loadRepositoryIssues({ ...filters, labels: filters.labels.filter(value => value !== label) });
  },
  'refresh-issue': async (id) => {
    await api(`/work/${encodeURIComponent(id)}/refresh-issue`, 'POST', {});
    await refresh();
    await openWork(id);
  },
  'new-message': messageForm,
  'new-runner': runnerForm,
  'local-accounts': openLocalAccounts,
  'add-local-account': addLocalAccount,
  'refresh-usage': refreshUsage,
  'runner-list': () => { selectedRunnerId = null; render(); },
  'edit-routing-profile': editRoutingProfile,
  'rename-account': renameLocalAccount,
  'sign-in-account': (id) => {
    const profile = localAccountProfiles.find(item => item.id === id);
    if (profile) return beginAccountSignIn({ profileId: id, harness: profile.harness });
  },
  'cancel-account-sign-in': async (id) => {
    await api(`/local-accounts/sign-in/${id}`, 'DELETE');
    await openLocalAccounts();
  },
  'open-work': openWork,
  'edit-work': (id) => workForm(findWork(id)),
  'open-agent': openAgent,
  'open-message': openMessage,
  'open-runner': openRunner,
  'queue-work': (id) => queueForm(id),
  'schedule-work': (id) => queueForm(id, true),
  'close-dialog': () => dialog.close(),
  'goto-runners': () => { dialog.close(); selectView('runners'); },
  'copy-token': async () => {
    const token = $('#relay-token');
    try {
      await navigator.clipboard.writeText(token.value);
      toast('Relay token copied');
    } catch {
      token.focus();
      token.select();
      toast('Relay token selected');
    }
  },
  'cancel-work': (id) => confirmAction('Cancel run', 'This asks the runner to stop the active task.', 'Cancel run', () =>
    mutate(`/work/${encodeURIComponent(id)}/cancel`, 'POST', {}, 'Run canceled')),
  'approve-work': (id) => reviewForm(id, 'approve'),
  'change-work': (id) => reviewForm(id, 'changes'),
  'disable-schedule': (id) => confirmAction('Disable schedule', 'The schedule will stop creating new runs.', 'Disable schedule', () =>
    mutate(`/schedules/${encodeURIComponent(id)}`, 'DELETE', undefined, 'Schedule disabled')),
  'revoke-runner': (id) => confirmAction('Revoke runner', 'This removes the runner’s access. It needs a fresh token to reconnect.', 'Revoke runner', () =>
    mutate(`/runners/${encodeURIComponent(id)}`, 'DELETE', undefined, 'Runner revoked')),
  refresh,
};

document.addEventListener('click', async (event) => {
  const menu = event.target.closest('.org-add-menu');
  for (const open of document.querySelectorAll('.org-add-menu[open]')) {
    if (open !== menu || event.target.closest('button[data-action]')) open.open = false;
  }
  const control = event.target.closest('button[data-action],button[data-view]');
  if (!control) return;
  try {
    if (control.dataset.view) selectView(control.dataset.view);
    else await actions[control.dataset.action]?.(control.dataset.value);
  } catch (error) {
    toast(error.message);
  }
});

document.addEventListener('keydown', (event) => {
  if (event.key === 'Enter' && event.target.matches('[data-chat-draft]')) {
    // IME confirmation can arrive after compositionend with isComposing already false.
    if (event.defaultPrevented || event.shiftKey || event.altKey || event.ctrlKey || event.metaKey ||
        event.isComposing || event.keyCode === 229) return;
    event.preventDefault();
    if (!event.repeat) event.target.form.requestSubmit();
    return;
  }
  if (event.key !== 'Escape') return;
  const menu = event.target.closest('.org-add-menu[open]');
  if (!menu) return;
  menu.open = false;
  menu.querySelector('summary').focus();
});

document.addEventListener('change', (event) => {
  if (event.target.matches('#chat-composer [name=askAgents]')) {
    const key = chatDraftKey(currentChatDraftScope(), state.chats.selected);
    const { asks } = getChatDraft(key);
    const { value, checked } = event.target;
    editChatDraft({ asks: checked ? [...new Set([...asks, value])] : asks.filter(id => id !== value) });
    return;
  }
  if (event.target.matches('#issue-filters select')) {
    const filters = state.trackerIssues?.filters ?? defaultIssueFilters;
    const { name, value } = event.target;
    if (name === 'label') {
      if (value && !filters.labels.includes(value)) loadRepositoryIssues({ ...filters, labels: [...filters.labels, value] });
    } else {
      loadRepositoryIssues({ ...filters, [name]: value });
    }
    return;
  }
  if (event.target.id === 'activity-status-filter') {
    setActivityFilter(event.target.value);
    return;
  }
  if (event.target.id !== 'company-select') return;
  saveCompany(event.target.value);
  state.snapshot = null;
  render();
  refresh();
});

content.addEventListener('scroll', event => {
  if (event.target.matches('.chat-history-scroll') && event.target.clientHeight) state.chats.historyScroll = event.target.scrollTop;
  if (event.target.matches('.chat-timeline')) {
    const chat = state.chats;
    saveChatReadingPosition(event.target);
    if (chat.newPosts && chatReadingPosition(event.target)?.follow) {
      chat.newPosts = 0;
      render();
    }
  }
}, true);
window.addEventListener('storage', event => {
  const scope = currentChatDraftScope();
  if (scope && ['chat', 'inbox'].includes(state.view) &&
      (!event.key || (event.key.startsWith(scope) && event.key.endsWith(':draft')))) render();
});
window.addEventListener('resize', sizeChatLayout);
window.addEventListener('pagehide', () => saveChatReadingPosition($('#chat-timeline')));
window.visualViewport?.addEventListener('resize', sizeChatLayout);

document.addEventListener('input', event => {
  if (event.target.id === 'chat-search') {
    state.chats.query = event.target.value;
    state.chats.historyScroll = 0;
    render();
    return;
  }
  if (event.target.id !== 'chat-draft') return;
  const chat = state.chats;
  const input = event.target;
  editChatDraft({ body: input.value });
  sizeChatDraft(input);
  const partial = /(?:^|\s)@([^@\n]{0,100})$/.exec(input.value.slice(0, input.selectionStart));
  chat.mention = partial ? { start: input.selectionStart - partial[1].length - 1,
    end: input.selectionStart, query: partial[1].trimStart().toLowerCase() } : null;
  $('#chat-mentions').innerHTML = chatMentionChoices(chat);
});

document.addEventListener('submit', async (event) => {
  if (event.target.id === 'chat-login') {
    event.preventDefault();
    state.chatGuest.token = new FormData(event.target).get('token').trim();
    await refreshGuestChats();
    return;
  }
  if (event.target.id === 'chat-composer') {
    event.preventDefault();
    await sendChatDraft();
    return;
  }
  if (event.target.id === 'reviewer-form') {
    event.preventDefault();
    const token = new FormData(event.target).get('token').trim();
    if (!token) return;
    state.reviewer = { token, data: null, error: '', pending: false };
    await refreshReviewer();
    if (state.reviewer.token === token && state.reviewer.data !== null) {
      sessionStorage.setItem('ai-studio-reviewer-token', token);
    }
    return;
  }
  if (event.target.id === 'context-search') {
    event.preventDefault();
    const values = new FormData(event.target);
    filterContext(values.get('agentId'), values.get('q').trim());
    return;
  }
  if (event.target.id !== 'auth-form') return;
  event.preventDefault();
  const form = event.target;
  const token = new FormData(form).get('token').trim();
  state.token = token;
  sessionStorage.setItem('ai-studio-token', token);
  await refresh();
  if (state.authRequired) toast('The server did not accept that token.');
});

$('#close-dialog').addEventListener('click', () => dialog.close());
dialog.addEventListener('close', () => {
  if (!dialog.open) {
    state.detail = null;
    state.agentDetail = null;
    state.conversation = null;
  }
});
window.addEventListener('popstate', () => selectView(viewForHash()));
window.setInterval(() => { if (!document.hidden && (!state.authRequired || ['approvals', 'chat'].includes(state.view))) refresh(); }, 2_500);
window.setInterval(() => {
  const chat = state.chats;
  if (!document.hidden && ['inbox', 'chat'].includes(state.view) && chat.selected &&
      (chat.reconnecting || visibleChatReplies(chat).some(activeChatReply))) refreshChats(true);
}, 600);
document.addEventListener('visibilitychange', () => { if (!document.hidden && (!state.authRequired || ['approvals', 'chat'].includes(state.view))) refresh(); });
if (location.hash === '#context') history.replaceState(null, '', '#organization');
refresh();
