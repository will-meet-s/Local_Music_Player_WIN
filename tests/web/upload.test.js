import { after, test } from 'node:test';
import assert from 'node:assert/strict';

// 假的浏览器和电脑端，导入 upload.js 前先放好。时间快 100 倍：60 秒只要 600 毫秒
const realTimeout = globalThis.setTimeout;
const realInterval = globalThis.setInterval;
const realNow = Date.now;
const started = realNow();
Date.now = () => started + (realNow() - started) * 100;
globalThis.setTimeout = (fn, ms) => realTimeout(fn, ms / 100).unref();
globalThis.setInterval = (fn, ms) => realInterval(fn, ms / 100).unref();

// 假定时器都 unref 了（没传完的队列不能拖住进程），测试跑着的时候另外撑住
const alive = realInterval(() => {}, 1000);
after(() => clearInterval(alive));

function element() {
  const listeners = {};
  return {
    children: [],
    dataset: {},
    hidden: false,
    append(...nodes) {
      for (const node of nodes) node.parent = this;
      this.children.push(...nodes);
    },
    addEventListener: (name, handler) => { listeners[name] = handler; },
    click: () => listeners.click?.(),
    remove() {
      const all = this.parent.children;
      all.splice(all.indexOf(this), 1);
    },
  };
}

Object.defineProperty(globalThis, 'document', {
  configurable: true,
  value: { visibilityState: 'visible', addEventListener() {}, createElement: element },
});
Object.defineProperty(globalThis, 'navigator', { configurable: true, value: {} });

// 电脑端：编号 → 状态。offline 时所有请求都连不上
const computer = { offline: false, transfers: new Map(), log: [] };
// 浏览器发起的上传请求，按顺序
const uploads = [];

globalThis.XMLHttpRequest = class {
  upload = {};
  open(method, url) {
    this.id = url.split('/')[3].split('?')[0];
    this.name = decodeURIComponent(url.split('name=')[1]);
  }
  setRequestHeader() {}
  send(file) {
    this.size = file.size;
    uploads.push(this);
    if (computer.offline) {
      queueMicrotask(() => this.onerror());
      return;
    }
    computer.transfers.set(this.id, { state: 'active', name: this.name });
    computer.log.push(`put ${this.name}`);
  }
  abort() {
    this.aborted = true;
    this.onabort?.();
  }
  progress(loaded) {
    this.upload.onprogress({ loaded });
  }
  succeed() {
    computer.transfers.get(this.id).state = 'done';
    this.status = 201;
    this.responseText = '{}';
    this.onload();
  }
  drop() {
    this.onerror();
  }
};

globalThis.fetch = async (path, options = {}) => {
  if (computer.offline) throw new TypeError('offline');
  const respond = (status, body) => ({ status, json: async () => body });
  if (path === '/api/uploads/check') return respond(200, { result: 'upload' });
  const [, , , id, cancel] = path.split('/');
  const transfer = computer.transfers.get(id);
  if (cancel) {
    computer.log.push(`cancel ${transfer?.name}`);
    if (transfer && transfer.state !== 'done') transfer.state = 'cancelled';
    return respond(200, { state: transfer?.state ?? 'cancelled' });
  }
  return transfer ? respond(200, { ...transfer }) : respond(404, { error: 'unknown_transfer' });
};

const { createUploads } = await import('../../src/MusicShare/Web/upload.js');

function create() {
  computer.offline = false;
  computer.transfers.clear();
  computer.log.length = 0;
  uploads.length = 0;
  const list = element();
  const retryAll = element();
  const queue = createUploads({ list, hint: {}, retryAll, onUnauthorized() {} });
  const row = (name) => list.children.find((li) => li.children[0].textContent === name);
  const part = (name, className) => row(name).children.find((node) => node.className === className);
  return {
    queue,
    retryAll,
    add: (...names) => queue.add(names.map((name) => ({ name, size: name.startsWith('empty') ? 0 : 100 }))),
    state: (name) => row(name)?.dataset.state,
    retry: (name) => part(name, 'retry'),
    cancel: (name) => part(name, 'cancel'),
  };
}

const pause = (ms) => new Promise((resolve) => realTimeout(resolve, ms));

async function until(condition, what) {
  for (let i = 0; i < 400; i++) {
    if (condition()) return;
    await pause(5);
  }
  assert.fail(`等不到：${what}`);
}

const sent = async (count) => {
  await until(() => uploads.length === count, `第 ${count} 个上传请求`);
  return uploads[count - 1];
};

// 内容没发完就断开，且连不上电脑
async function interrupt(page, name) {
  page.add(name);
  const xhr = await sent(uploads.length + 1);
  xhr.progress(30);
  computer.offline = true;
  xhr.drop();
  await until(() => page.state(name) === 'failed', '显示失败');
  computer.offline = false;
  return xhr;
}

// 内容全部发完后断网
async function loseAfterAllSent(page, name) {
  page.add(name);
  const xhr = await sent(uploads.length + 1);
  xhr.progress(100);
  computer.offline = true;
  return xhr;
}

const puts = (name) => computer.log.filter((line) => line === `put ${name}`).length;

test('失败后点「重试」：先取消旧编号，再从头传', async () => {
  const page = create();
  await interrupt(page, 'a.mp3');
  assert.equal(page.retry('a.mp3').hidden, false);
  computer.log.length = 0;

  page.retry('a.mp3').click();
  const xhr = await sent(2);
  assert.deepEqual(computer.log, ['cancel a.mp3', 'put a.mp3']);
  assert.notEqual(xhr.id, uploads[0].id);
  xhr.succeed();
  await until(() => page.state('a.mp3') === 'done', '传完');
  assert.equal(page.retry('a.mp3').hidden, true);
});

test('重试时电脑其实已经收下了：直接显示完成，不重传', async () => {
  const page = create();
  const first = await interrupt(page, 'b.mp3');
  computer.transfers.get(first.id).state = 'done';

  page.retry('b.mp3').click();
  await until(() => page.state('b.mp3') === 'done', '显示完成');
  assert.equal(uploads.length, 1);
});

test('「重试全部失败」只重传失败的：不含完成、取消和跳过的', async () => {
  const page = create();
  page.add('ok.mp3', 'empty.mp3');
  (await sent(1)).succeed();
  await until(() => page.state('ok.mp3') === 'done', '传完');
  assert.equal(page.retryAll.hidden, true);
  await interrupt(page, 'bad.mp3');
  page.add('gone.mp3');
  await sent(3);
  page.cancel('gone.mp3').click();
  await until(() => page.state('gone.mp3') === undefined, '移出列表');
  assert.equal(page.retryAll.hidden, false);
  computer.log.length = 0;

  page.retryAll.click();
  (await sent(4)).succeed();
  await until(() => page.state('bad.mp3') === 'done', '传完');
  await pause(50);
  assert.equal(uploads.length, 4);
  assert.equal(page.state('empty.mp3'), 'skipped');
  assert.equal(page.retryAll.hidden, true);
});

test('联网后查到已经收下：改为完成', async () => {
  const page = create();
  const xhr = await interrupt(page, 'c.mp3');
  computer.transfers.get(xhr.id).state = 'done';
  assert.equal(page.queue.unresolved(), true);

  await page.queue.recover();
  assert.equal(page.state('c.mp3'), 'done');
  assert.equal(page.queue.unresolved(), false);
});

test('没发完的，联网 10 秒后电脑还当它在传：取消掉', async () => {
  const page = create();
  const xhr = await interrupt(page, 'd.mp3');
  computer.log.length = 0;

  const recovering = page.queue.recover();
  await pause(30);
  assert.deepEqual(computer.log, [], '10 秒内不取消');
  await recovering;
  assert.deepEqual(computer.log, ['cancel d.mp3']);
  assert.equal(computer.transfers.get(xhr.id).state, 'cancelled');
  assert.equal(page.state('d.mp3'), 'failed');
  assert.equal(page.queue.unresolved(), false);
});

test('发完后连续 60 秒连不上：失败，接着传下一个；联网后改为完成', async () => {
  const page = create();
  const xhr = await loseAfterAllSent(page, 'e.mp3');
  page.add('f.mp3');
  await until(() => page.state('e.mp3') === 'confirming', '正在确认结果');
  const from = realNow();
  await until(() => page.state('e.mp3') === 'failed', '60 秒后失败');
  assert.ok(realNow() - from > 400, '不到 60 秒不能放弃');
  await until(() => page.state('f.mp3') === 'failed', '下一个也接着处理了');

  computer.offline = false;
  computer.transfers.get(xhr.id).state = 'done';
  await page.queue.recover();
  assert.equal(page.state('e.mp3'), 'done');
});

test('发完后中间收到过一次回应：重新计时；电脑还在处理的不取消', async () => {
  const page = create();
  const xhr = await loseAfterAllSent(page, 'g.mp3');
  await pause(350);
  computer.offline = false;
  await pause(150);
  computer.offline = true;
  await pause(350);
  assert.equal(page.state('g.mp3'), 'confirming');

  computer.offline = false;
  xhr.succeed();
  await until(() => page.state('g.mp3') === 'done', '完成');
  assert.equal(computer.log.filter((line) => line.startsWith('cancel')).length, 0);
});

test('请求出错后电脑还在处理发完的内容：不取消，一直确认', async () => {
  const page = create();
  page.add('h.mp3');
  const xhr = await sent(1);
  xhr.progress(100);
  computer.offline = true;
  xhr.drop();
  await until(() => page.state('h.mp3') === 'failed', '60 秒后失败');
  computer.offline = false;
  computer.log.length = 0;

  await page.queue.recover();
  assert.equal(page.state('h.mp3'), 'confirming');
  assert.equal(page.queue.unresolved(), true);
  assert.deepEqual(computer.log, []);
  computer.transfers.get(xhr.id).state = 'done';
  await page.queue.recover();
  assert.equal(page.state('h.mp3'), 'done');
});

for (const [result, expected, what] of [['done', 'done', '显示完成'], ['cancelled', undefined, '移出列表']]) {
  test(`取消时断网超过 60 秒：一直「正在确认结果」，让出队列；联网后${what}`, async () => {
    const page = create();
    const name = `${result}.mp3`;
    const xhr = await loseAfterAllSent(page, name);
    const from = realNow();
    page.cancel(name).click();
    page.add('next.mp3');
    // 后面的文件轮到了，说明这一项放行了
    await until(() => page.state('next.mp3') === 'failed', '后面的文件接着处理');
    assert.ok(realNow() - from > 400, '不到 60 秒不能放行');
    assert.equal(page.state(name), 'confirming');
    assert.equal(page.retry(name).hidden, true);
    assert.equal(page.queue.unresolved(), true);

    computer.offline = false;
    computer.transfers.get(xhr.id).state = result;
    await page.queue.recover();
    assert.equal(page.state(name), expected);
    assert.equal(puts(name), 1);
  });
}

test('请求还在、电脑还在收：保持「传输中」并可取消；查不到时才是「正在确认结果」', async () => {
  const page = create();
  page.add('slow.mp3');
  const xhr = await sent(1);
  // 网速慢时浏览器先报告 100%
  xhr.progress(100);
  await pause(150);
  assert.equal(page.state('slow.mp3'), 'sending');
  assert.equal(page.cancel('slow.mp3').hidden, false);

  computer.offline = true;
  await until(() => page.state('slow.mp3') === 'confirming', '正在确认结果');
  computer.offline = false;
  await until(() => page.state('slow.mp3') === 'sending', '改回传输中');

  page.cancel('slow.mp3').click();
  await until(() => page.state('slow.mp3') === undefined, '移出列表');
  assert.equal(computer.transfers.get(xhr.id).state, 'cancelled');
});

test('发完后断网，断网时点「重试」：不另传；联网后查到已收下就是完成', async () => {
  const page = create();
  const xhr = await loseAfterAllSent(page, 'kept.mp3');
  await until(() => page.state('kept.mp3') === 'failed', '60 秒后失败');

  page.retry('kept.mp3').click();
  await until(() => page.state('kept.mp3') === 'failed', '仍是失败');
  page.retryAll.click();
  await until(() => page.state('kept.mp3') === 'failed', '仍是失败');
  await pause(50);
  assert.equal(uploads.length, 1);
  assert.equal(page.queue.unresolved(), true);

  computer.offline = false;
  computer.transfers.get(xhr.id).state = 'done';
  await page.queue.recover();
  assert.equal(page.state('kept.mp3'), 'done');
  assert.equal(uploads.length, 1);
});

test('没发完就断的，断网时点「重试」：联网后再点，仍先取消旧编号', async () => {
  const page = create();
  await interrupt(page, 'again.mp3');
  computer.offline = true;
  page.retry('again.mp3').click();
  await until(() => page.state('again.mp3') === 'failed', '仍是失败');
  assert.equal(uploads.length, 1);

  computer.offline = false;
  computer.log.length = 0;
  page.retry('again.mp3').click();
  await sent(2);
  assert.deepEqual(computer.log, ['cancel again.mp3', 'put again.mp3']);
});
