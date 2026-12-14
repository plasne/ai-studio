const prefix = 'ai-studio-chat-drafts:';
const fallback = new Map();

export function chatDraftScope(company, actor) {
  return company && actor ? `${prefix}${encodeURIComponent(company)}:${encodeURIComponent(actor)}:` : '';
}

export function readChatDraft(key) {
  if (!key) return null;
  if (fallback.has(key)) return fallback.get(key);
  try {
    return JSON.parse(localStorage.getItem(key));
  } catch {
    return null;
  }
}

export function saveChatDraft(key, value) {
  if (!key) return;
  try {
    if (value === null) localStorage.removeItem(key);
    else localStorage.setItem(key, JSON.stringify(value));
    fallback.delete(key);
  } catch {
    fallback.set(key, value);
  }
}

export function chatDraftStorageFailed(key) {
  return fallback.has(key);
}

export function clearChatDraftScope(scope) {
  if (!scope) return;
  const keys = new Set(fallback.keys());
  try {
    for (const key of Object.keys(localStorage)) keys.add(key);
  } catch {
    // The in-tab drafts can still be cleared.
  }
  for (const key of keys) if (key.startsWith(scope)) saveChatDraft(key, null);
}

export function applyChatHideCursor(scope, thread, cursor) {
  if (!scope || !cursor) return;
  const key = `${scope}${thread}:`;
  const cursorKey = `${key}hidden-through`;
  if (readChatDraft(cursorKey) === cursor) return;
  saveChatDraft(`${key}draft`, null);
  saveChatDraft(`${key}position`, null);
  saveChatDraft(cursorKey, cursor);
}
