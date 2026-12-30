import { test } from 'node:test';
import assert from 'node:assert/strict';

// 假的浏览器和电脑端，导入 downloads.js 前先放好。定时器快 100 倍，一秒的轮询只要 10 毫秒
const realTimeout = globalThis.setTimeout;
const realInterval = globalThis.setInterval;
// 没下完的队列会一直查，unref 让进程能退出
globalThis.setTimeout = (fn, ms) => realTimeout(fn, ms / 100).unref();
globalThis.setInterval = (fn, ms) => realInterval(fn, ms / 100).unref();

const stores = new Map();
const keys = { downloaded: 'sha256', pending: 'transfer' };
const store = (name) => stores.get(name) ?? stores.set(name, new Map()).get(name);

function transaction(name) {
  const result = {};
  const values = store(name);
  const request = (value) => {
    queueMicrotask(() => result.oncomplete());
    return { result: value };
  };
  result.objectStore = () => ({
    getAll: () => request([...values.values()]),
    put: (value) => request(void values.set(value[keys[name]], value)),
    delete: (key) => request(void values.delete(key)),
  });
  return result;
}

globalThis.indexedDB = {
  open() {
    const request = { result: { transaction } };
    queueMicrotask(() => request.onsuccess());
    return request;
  },
};

// 依次记下浏览器打开的地址和发给电脑的请求
const log = [];
const transfers = new Map();

Object.defineProperty(globalThis, 'document', {
  configurable: true,
  value: {
    visibilityState: 'visible',
    addEventListener() {},
    body: { append() {} },
    createElement: () => ({ click() { log.push(`open ${this.download}`); }, remove() {} }),
  },
});
Object.defineProperty(globalThis, 'navigator', { configurable: true, value: { userAgent: 'Firefox' } });

const status = (id) => {
  const { name, ...state } = transfers.get(id) ?? { state: 'unknown', sent: 0, total: 0 };
  return { id, ...state };
};

globalThis.fetch = async (path, options = {}) => {
  const body = options.body && JSON.parse(options.body);
  let reply;
  if (path === '/api/downloads') {
    transfers.set(body.transfer, { name: body.song, state: 'waiting', sent: 0, total: 100 });
    log.push(`register ${body.song}`);
    reply = { url: `/api/downloads/${body.transfer}/x` };
  } else if (path === '/api/transfers/status') {
    reply = { results: body.ids.map(status) };
  } else {
    const id = path.split('/')[3];
    const transfer = transfers.get(id);
    log.push(`cancel ${transfer?.name}`);
    if (transfer && transfer.state !== 'done') transfer.state = 'cancelled';
    reply = transfer?.state === 'done' ? status(id) : { state: 'cancelled' };
  }
  return { status: 200, json: async () => reply };
};

const { createDownloads } = await import('../../src/MusicShare/Web/downloads.js');

const create = () => createDownloads({ hint: {}, onChange() {}, onMessage() {}, onUnauthorized() {} });
// 歌名和编号用同一个字符串，记录里好认
const song = (name) => ({ id: name, name, size: 100 });

async function until(condition, what) {
  for (let i = 0; i < 200; i++) {
    if (condition()) return;
    await new Promise((resolve) => realTimeout(resolve, 5));
  }
  assert.fail(`等不到：${what}`);
}

const transferOf = (name) => [...transfers].findLast(([, value]) => value.name === name)[0];
const set = (name, changes) => Object.assign(transfers.get(transferOf(name)), changes);
const count = (entry) => log.filter((line) => line === entry).length;

// 下载一首，让它超时没确认
async function failOne(downloads, name) {
  downloads.start([song(name)]);
  await until(() => count(`open ${name}`) === 1, '打开地址');
  set(name, { state: 'stalled', reason: 'not_confirmed' });
  await until(() => downloads.items.get(name).state === 'failed', '显示失败');
}

test('失败的歌不点重试、直接再下载：先作废旧地址，再登记新的', async () => {
  const downloads = create();
  await failOne(downloads, 'again');
  const old = transferOf('again');
  log.length = 0;

  downloads.start([song('again')]);
  await until(() => count('open again') === 1, '打开新地址');

  assert.deepEqual(log, ['cancel again', 'register again', 'open again']);
  assert.equal(transfers.get(old).state, 'cancelled');
});

test('失败的歌和没下过的歌一起下载：仍按列表顺序逐首进行', async () => {
  const downloads = create();
  await failOne(downloads, 'first');
  log.length = 0;

  downloads.start([song('first'), song('second')]);
  await until(() => count('open first') === 1, '打开第一首');
  assert.equal(count('register second'), 0);
  set('first', { state: 'done', sha256: 'f1' });
  await until(() => count('open second') === 1, '打开第二首');
});

test('再下载时旧地址其实已经发完：按发完显示，不重下', async () => {
  const downloads = create();
  await failOne(downloads, 'late');
  log.length = 0;

  set('late', { state: 'done', sha256: 'aa', sent: 100 });
  downloads.start([song('late')]);
  await until(() => downloads.items.get('late').state === 'sent', '显示发完');

  assert.equal(count('register late'), 0);
  assert.ok(downloads.downloaded.has('late') || store('downloaded').has('aa'), '记为下载过');
});

test('旧地址还没取消完就点了取消：不再登记新的', async () => {
  const downloads = create();
  await failOne(downloads, 'gone');
  log.length = 0;

  downloads.start([song('gone')]);
  await downloads.cancel(song('gone'));
  await new Promise((resolve) => realTimeout(resolve, 100));

  assert.equal(count('register gone'), 0);
  assert.equal(downloads.items.has('gone'), false);
});

test('电脑端失败后继续查：之后取完了改为发完并记录', async () => {
  const downloads = create();
  downloads.start([song('folder')]);
  await until(() => count('open folder') === 1, '打开地址');
  const transfer = transferOf('folder');
  set('folder', { state: 'failed', error: 'folder_unavailable' });
  await until(() => downloads.items.get('folder').state === 'failed', '显示失败');
  assert.ok(store('pending').has(transfer), '网页关掉再开还要能查');

  set('folder', { state: 'done', sha256: 'bb', sent: 100 });
  await until(() => downloads.items.get('folder').state === 'sent', '改为发完');

  await until(() => store('downloaded').has('bb') && !store('pending').has(transfer), '记为下载过');
});

test('电脑端没有记录了：停止查询，保持失败', async () => {
  const downloads = create();
  await failOne(downloads, 'expired');
  const transfer = transferOf('expired');

  transfers.delete(transfer);
  await until(() => !store('pending').has(transfer), '删掉待查记录');

  assert.equal(downloads.items.get('expired').state, 'failed');
});
