// Fixture projection only; persisted unread and access rules are exercised by the standalone study.
export function projectUnread(threadId, unreadIds) {
  const nav = document.querySelector('[data-view=inbox]');
  const addBadge = (container, text) => {
    if (!container || container.querySelector('.compact-study-unread')) return;
    const badge = document.createElement('span');
    badge.className = 'compact-study-unread';
    badge.textContent = text;
    container.append(badge);
  };
  const project = () => {
    if (unreadIds.length) {
      addBadge(nav, ' · Unread');
      addBadge([...document.querySelectorAll('.chat-list-item')]
        .find(row => row.dataset.value === threadId), 'Unread');
    }

    const destination = document.querySelector('#chat-destination-summary');
    const status = [...document.querySelectorAll('#chat-destination > *')].map(part => part.textContent);
    if (destination && status.length) destination.setAttribute('aria-label', `Delivery options: ${status.join(' · ')}`);
    const heading = document.querySelector('#chat-detail-heading');
    if (heading && status[1]) {
      let caption = heading.querySelector('.compact-study-route');
      if (!caption) {
        caption = document.createElement('span');
        caption.className = 'compact-study-route';
        caption.setAttribute('aria-hidden', 'true');
        heading.append(caption);
      }
      if (caption.textContent !== status[1]) caption.textContent = status[1];
    }
    const draft = document.querySelector('#chat-draft');
    if (draft && window.matchMedia('(max-width: 660px)').matches) draft.placeholder = 'Write a message';

    const timeline = document.querySelector('#chat-timeline');
    if (timeline?.dataset.thread !== threadId) return;
    const first = [...timeline.querySelectorAll('[data-post-id]')].find(row => unreadIds.includes(row.dataset.postId));
    if (!first) return;
    let divider = timeline.querySelector('.compact-study-divider');
    if (!divider) {
      divider = document.createElement('div');
      divider.className = 'compact-study-divider';
      divider.setAttribute('role', 'separator');
      divider.setAttribute('aria-label', 'New since you last viewed');
      divider.textContent = 'New since you last viewed';
    }
    if (divider.nextElementSibling !== first) first.before(divider);

    const jump = document.querySelector('.chat-thread-notices [data-action=chat-jump-latest]');
    if (jump) document.querySelector('.chat-more .chat-popover').append(jump);
  };
  new MutationObserver(project).observe(document.querySelector('#content'), { childList: true, subtree: true });
  project();
}
