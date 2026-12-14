const chunkSize = 2_000_000;
const maxSize = 10_000_000;
const allowedTypes = new Set(['image/png', 'image/jpeg', 'image/webp']);
const states = new Map();
let database;

function storage() {
  return database ??= new Promise((resolve, reject) => {
    const request = indexedDB.open('ai-studio-chat-images', 1);
    request.onupgradeneeded = () => request.result.createObjectStore('drafts');
    request.onsuccess = () => resolve(request.result);
    request.onerror = () => reject(request.error);
  });
}

async function transact(mode, operation) {
  const db = await storage();
  return new Promise((resolve, reject) => {
    const transaction = db.transaction('drafts', mode);
    const request = operation(transaction.objectStore('drafts'));
    transaction.oncomplete = () => resolve(request.result);
    transaction.onabort = transaction.onerror = () => reject(transaction.error);
  });
}

export function chatImages(scope, destinationId, destinationKind, request) {
  const key = `${scope}:images:${destinationKind}:${destinationId}`;
  if (!states.has(key)) states.set(key, new ChatImages(key, { destinationId, destinationKind }, request));
  const images = states.get(key);
  images.request = request;
  return images;
}

export async function clearChatImages(scope) {
  if (!scope) return;
  const prefix = `${scope}:images:`;
  for (const [key, images] of states) {
    if (key.startsWith(prefix)) {
      await images.clear();
      states.delete(key);
    }
  }
  try {
    const keys = await transact('readonly', store => store.getAllKeys());
    for (const key of keys.filter(key => key.startsWith(prefix)))
      await transact('readwrite', store => store.delete(key));
  } catch {
    // In-memory drafts have already been cleared.
  }
}

function base64url(bytes) {
  let binary = '';
  for (let index = 0; index < bytes.length; index += 32768)
    binary += String.fromCharCode(...bytes.subarray(index, index + 32768));
  return btoa(binary).replaceAll('+', '-').replaceAll('/', '_').replace(/=+$/, '');
}

function decodeChunk(value) {
  return Uint8Array.from(atob(value.replaceAll('-', '+').replaceAll('_', '/')), char => char.charCodeAt(0));
}

class ChatImages {
  constructor(key, destination, request) {
    Object.assign(this, { key, destination, request, items: [], forms: new WeakSet(), loading: true });
    this.panel = document.createElement('section');
    this.panel.className = 'chat-images';
    this.panel.innerHTML = `<label class="button chat-image-picker">Image
      <input type="file" multiple accept="image/png,image/jpeg,image/webp" aria-label="Choose images"></label>
      <span class="subtext">PNG, JPEG or WebP · Up to four images · 10 MB each</span>
      <p role="status" class="subtext" data-image-note></p><ul data-image-items></ul>`;
    this.panel.querySelector('input').addEventListener('change', event => {
      void this.add([...event.target.files]);
      event.target.value = '';
    });
    this.restored = this.restore();
  }

  get ids() { return this.items.map(item => item.id); }
  get ready() { return !this.loading && this.items.every(item => item.status === 'Ready'); }

  mount(root, form, change, locked) {
    if (!root) return;
    this.change = change;
    this.locked = locked;
    if (this.panel.parentNode !== root) root.replaceChildren(this.panel);
    if (!this.forms.has(form)) {
      this.forms.add(form);
      form.addEventListener('dragover', event => {
        if (event.dataTransfer.types.includes('Files')) event.preventDefault();
      });
      form.addEventListener('drop', event => {
        if (!event.dataTransfer.files.length) return;
        event.preventDefault();
        void this.add([...event.dataTransfer.files]);
      });
      form.addEventListener('paste', event => {
        const files = [...event.clipboardData.files].filter(file => file.type.startsWith('image/'));
        if (!files.length) return;
        if (!event.clipboardData.getData('text/plain')) event.preventDefault();
        void this.add(files);
      });
    }
    this.paint();
  }

  async restore() {
    try {
      const items = await transact('readonly', store => store.get(this.key)) ?? [];
      this.items = items.map(({ id, file }) => ({
        id, file, url: URL.createObjectURL(file), status: 'Checking…', uploaded: 0
      }));
      for (const item of this.items) void this.upload(item);
    } catch {
      this.storageFailed = true;
    } finally {
      this.loading = false;
      this.changed();
    }
  }

  async save() {
    try {
      const files = this.items.map(({ id, file }) => ({ id, file }));
      await transact('readwrite', store => files.length ? store.put(files, this.key) : store.delete(this.key));
    } catch {
      this.storageFailed = true;
    }
  }

  async add(files) {
    if (this.locked || this.loading) return;
    for (const file of files) {
      if (!allowedTypes.has(file.type) || !file.size || file.size > maxSize || this.items.length >= 4) {
        this.note = `${file.name}: choose up to four PNG, JPEG or WebP images of 10 MB or less.`;
        continue;
      }
      const item = { id: crypto.randomUUID(), file, url: URL.createObjectURL(file), status: 'Checking…', uploaded: 0 };
      this.items.push(item);
      void this.upload(item);
    }
    await this.save();
    this.changed();
  }

  call(action, id, extra, signal) {
    return this.request('/image-uploads', { action, id, ...this.destination, ...extra }, signal);
  }

  async upload(item) {
    const controller = item.controller = new AbortController();
    try {
      item.status = 'Uploading…';
      item.error = '';
      this.changed();
      const image = await createImageBitmap(item.file);
      image.close();
      const status = await this.call('status', item.id, null, controller.signal)
        .catch(error => { if (error.status === 404) return null; throw error; });
      item.uploaded = status?.uploaded ?? 0;
      while (item.uploaded < item.file.size) {
        const bytes = new Uint8Array(await item.file.slice(item.uploaded, item.uploaded + chunkSize).arrayBuffer());
        const next = await this.call('append', item.id, {
          fileName: item.file.name, contentType: item.file.type, byteCount: item.file.size,
          offset: item.uploaded, data: base64url(bytes)
        }, controller.signal);
        item.uploaded = next.uploaded;
        this.paint();
      }
      item.status = 'Ready';
    } catch (error) {
      if (!controller.signal.aborted) {
        item.status = 'Upload failed';
        item.error = error.message || 'Choose the image again or retry.';
      }
    } finally {
      this.changed();
    }
  }

  async remove(item) {
    this.items = this.items.filter(other => other !== item);
    item.controller?.abort();
    URL.revokeObjectURL(item.url);
    this.note = '';
    this.changed();
    await Promise.all([this.save(), this.call('remove', item.id).catch(() => {})]);
  }

  async clear(ids) {
    await this.restored;
    await Promise.all(this.items.filter(item => !ids || ids.includes(item.id)).map(item => this.remove(item)));
  }

  changed() {
    this.paint();
    this.change?.();
  }

  paint() {
    const input = this.panel.querySelector('input');
    input.disabled = this.locked || this.loading;
    const note = this.panel.querySelector('[data-image-note]');
    note.textContent = this.note || (this.storageFailed ? 'Images are available only in this tab.' : '');
    const list = this.panel.querySelector('ul');
    const active = list.contains(document.activeElement) ? document.activeElement.dataset.imageAction : null;
    list.replaceChildren(...this.items.map(item => {
      const row = document.createElement('li');
      const image = new Image();
      image.src = item.url;
      image.alt = item.file.name;
      const label = document.createElement('span');
      label.textContent = [item.file.name, item.status,
        item.status === 'Uploading…' ? `${Math.floor(item.uploaded * 100 / item.file.size)}%` : item.error].filter(Boolean).join(' · ');
      row.append(image, label);
      const action = (text, fn) => {
        const button = document.createElement('button');
        button.className = 'button';
        button.type = 'button';
        button.textContent = text;
        button.dataset.imageAction = `${item.id}:${text}`;
        button.setAttribute('aria-label', `${text} ${item.file.name}`);
        button.disabled = this.locked;
        button.addEventListener('click', fn);
        row.append(button);
        if (button.dataset.imageAction === active) queueMicrotask(() => button.focus());
      };
      if (item.status === 'Upload failed') action('Retry upload', () => void this.upload(item));
      action(item.status === 'Uploading…' ? 'Cancel upload' : 'Remove', () => void this.remove(item));
      return row;
    }));
  }
}

const displayed = new Map();
let displayedScope;
export function showChatImages(root, scope, request) {
  if (displayedScope !== scope) {
    displayedScope = scope;
    for (const promise of displayed.values()) void promise.then(URL.revokeObjectURL, () => {});
    displayed.clear();
  }
  for (const box of root.querySelectorAll('[data-post-image]')) {
    if (box.dataset.loaded) continue;
    box.dataset.loaded = 'true';
    const { postImage: id, threadId, imageType, imageName, imageSize } = box.dataset;
    if (!displayed.has(id)) displayed.set(id, read());
    void displayed.get(id).then(url => {
      if (!box.isConnected) return;
      const image = box.querySelector('img');
      image.src = url;
      image.hidden = false;
      const full = box.querySelector('a');
      full.href = url;
      full.hidden = false;
      const download = box.querySelector('[download]');
      download.href = url;
      download.hidden = false;
      box.querySelector('[role=status]').textContent = '';
    }, () => {
      displayed.delete(id);
      if (!box.isConnected) return;
      box.querySelector('[role=status]').textContent = 'Image unavailable.';
    });

    async function read() {
      const blocks = [];
      for (let offset = 0; offset < Number(imageSize);) {
        const response = await request('/images', { id, threadId, offset });
        const bytes = decodeChunk(response.data);
        if (!bytes.length) throw new Error('Image download incomplete.');
        blocks.push(bytes);
        offset += bytes.length;
      }
      return URL.createObjectURL(new File(blocks, imageName, { type: imageType }));
    }
  }
}
