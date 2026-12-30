import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';

// 假的本地文件夹、浏览器接口和电脑端，导入 save.js 前先放好。定时器快 100 倍：30 秒无数据只要 0.3 秒
const realTimeout = globalThis.setTimeout;
globalThis.setTimeout = (fn, ms) => realTimeout(fn, ms / 100);

const sha = (data) => createHash('sha256').update(data).digest('hex');
const until = async (what, condition) => {
  for (let i = 0; i < 400; i++) {
    if (await condition()) return;
    await new Promise((resolve) => realTimeout(resolve, 5));
  }
  throw new Error(`等不到：${what}`);
};

// 在某一步停住，直到测试放行
function gate() {
  let reached;
  let open;
  const waiting = new Promise((resolve) => { reached = resolve; });
  const opened = new Promise((resolve) => { open = resolve; });
  return { waiting, open, pass: () => { reached(); return opened; } };
}

// 行为和浏览器的一样：close() 之前文件内容不变，move() 之后句柄指向新名字
function createDirectory(initial = {}, hooks = {}) {
  const files = new Map(Object.entries(initial).map(([name, data]) => [name, Buffer.from(data)]));
  const handle = (first) => {
    let name = first;
    return {
      kind: 'file',
      async getFile() {
        const data = files.get(name);
        if (!data) throw new DOMException('没有这个文件', 'NotFoundError');
        return { size: data.length, lastModified: 1, arrayBuffer: async () => data };
      },
      async createWritable() {
        const chunks = [];
        return {
          async write(chunk) {
            await hooks.write?.();
            chunks.push(Buffer.from(chunk));
          },
          async close() {
            await hooks.close?.();
            files.set(name, Buffer.concat(chunks));
          },
          async abort() {},
        };
      },
      async move(next) {
        await hooks.move?.();
        files.set(next, files.get(name));
        files.delete(name);
        name = next;
      },
    };
  };
  return {
    files,
    names: () => [...files.keys()].sort(),
    async getFileHandle(name, { create } = {}) {
      if (!files.has(name)) {
        if (!create) throw new DOMException('没有这个文件', 'NotFoundError');
        files.set(name, Buffer.alloc(0));
      }
      return handle(name);
    },
    async removeEntry(name) {
      if (!files.delete(name)) throw new DOMException('没有这个文件', 'NotFoundError');
    },
    async* keys() {
      yield* [...files.keys()];
    },
    async* entries() {
      for (const name of [...files.keys()]) yield [name, handle(name)];
    },
  };
}

const held = new Map();
const locks = {
  request(name, options, callback) {
    if (typeof options === 'function') return this.request(name, {}, options);
    if (held.has(name)) {
      if (options.ifAvailable) return Promise.resolve(callback(null));
      return held.get(name).then(() => this.request(name, options, callback));
    }
    // 和浏览器一样：返回的 promise 结束时锁已经放开
    const released = Promise.resolve().then(() => callback({ name })).finally(() => held.delete(name));
    held.set(name, released.catch(() => {}));
    return released;
  },
};

globalThis.Worker = class {
  hasher = createHash('sha256');

  postMessage(data) {
    queueMicrotask(async () => {
      if (data.chunk) this.hasher.update(data.chunk);
      else if (data.end) this.onmessage({ data: { sha256: this.hasher.digest('hex') } });
      else this.onmessage({ data: { sha256: sha(await data.arrayBuffer()) } });
    });
  }

  terminate() {}
};

Object.defineProperty(globalThis, 'document', {
  configurable: true,
  value: { visibilityState: 'visible', addEventListener() {} },
});
Object.defineProperty(globalThis, 'navigator', { configurable: true, value: { locks } });

// 电脑上的歌和发给电脑的请求
let computer;

function reply(status, body) {
  return new Response(JSON.stringify(body), { status });
}

// send 控制内容怎么发：默认分两段发完
async function halves(controller, data) {
  controller.enqueue(data.subarray(0, data.length >> 1));
  controller.enqueue(data.subarray(data.length >> 1));
  controller.close();
}

function content(id, signal) {
  const answer = computer.answers.shift();
  if (answer) return reply(...answer);
  const data = computer.songs.get(id);
  if (!data) return reply(404, { error: 'file_missing' });
  const body = new ReadableStream({
    start(controller) {
      signal.addEventListener('abort', () => controller.error(new DOMException('中止', 'AbortError')));
      computer.send(controller, data).catch(() => {});
    },
  });
  return new Response(body, { status: 200, headers: { 'Content-Length': String(data.length) } });
}

globalThis.fetch = async (path, options = {}) => {
  options.signal?.throwIfAborted();
  const url = new URL(path, 'https://computer');
  const [, , kind, id, action] = url.pathname.split('/');
  if (kind === 'songs' && id === 'hashes') {
    const { ids } = JSON.parse(options.body);
    computer.hashed.push(...ids);
    return reply(200, {
      results: ids.map((song) => ({ id: song, sha256: computer.songs.has(song) ? sha(computer.songs.get(song)) : null })),
    });
  }
  if (kind === 'songs' && action === 'content') {
    computer.requests.push({ song: id, transfer: url.searchParams.get('d') });
    return content(id, options.signal);
  }
  if (computer.unreachable) throw new TypeError('连不上');
  if (action === 'cancel') {
    computer.cancelled.push(id);
    return reply(200, { state: 'cancelled' });
  }
  return reply(200, computer.status);
};

const { createSaves } = await import('../../src/MusicShare/Web/save.js');
const { cleanLeftovers, findSame, listAudioFiles } = await import('../../src/MusicShare/Web/folder.js');

const bytes = (length, value) => Buffer.alloc(length, value);
const song = (id, name = `${id}.mp3`) => ({ id, name, size: computer.songs.get(id)?.length ?? 100 });

function setup(songs, local = {}, hooks = {}, { onSaved } = {}) {
  computer = {
    songs: new Map(Object.entries(songs)),
    send: halves,
    answers: [],
    status: { state: 'unknown' },
    unreachable: false,
    requests: [],
    hashed: [],
    cancelled: [],
  };
  const directory = createDirectory(local, hooks);
  const saved = [];
  const states = [];
  let signedOut = 0;
  const hint = {};
  const saves = createSaves({
    hint,
    folder: () => directory,
    findLocal: async (size, sha256, signal) =>
      findSame(await listAudioFiles(directory, signal), size, sha256, signal),
    onChange: (songId) => {
      const item = saves.items.get(songId);
      if (item) states.push(`${songId} ${item.state}`);
    },
    onSaved: onSaved ?? ((songId, value) => saved.push({ songId, ...value })),
    onUnauthorized: () => signedOut++,
  });
  return {
    directory, saves, saved, states, hint,
    get signedOut() { return signedOut; },
    idle: () => until('队列处理完', () => hint.hidden === true && held.size === 0),
    failed: (id) => until(`${id} 失败`, () => saves.items.get(id)?.state === 'failed')
      .then(() => saves.items.get(id).error),
  };
}

test('存进所选文件夹：内容一致，没有临时文件', async () => {
  const data = bytes(100, 1);
  const t = setup({ a: data });
  t.saves.start([song('a')]);
  await until('存好', () => t.saved.length === 1);
  await t.idle();

  assert.deepEqual(t.directory.names(), ['a.mp3']);
  assert.deepEqual(t.directory.files.get('a.mp3'), data);
  assert.equal(t.saved[0].name, 'a.mp3');
  assert.equal(t.saved[0].sha256, sha(data));
  assert.equal(t.saves.items.size, 0);
  // 状态按这个顺序走过
  assert.deepEqual([...new Set(t.states)], ['a waiting', 'a sending']);
  assert.deepEqual(computer.cancelled, []);
});

test('同名不同内容：不覆盖，加序号', async () => {
  const t = setup({ a: bytes(100, 1) }, { 'A.mp3': bytes(100, 2) });
  t.saves.start([song('a')]);
  await until('存好', () => t.saved.length === 1);

  assert.equal(t.saved[0].name, 'a (1).mp3');
  assert.deepEqual(t.directory.names(), ['A.mp3', 'a (1).mp3']);
  assert.deepEqual(t.directory.files.get('A.mp3'), bytes(100, 2));
});

test('两首内容相同：只下载一次，本地只有一份', async () => {
  const t = setup({ a: bytes(100, 1), b: bytes(100, 1) });
  t.saves.start([song('a'), song('b')]);
  await until('两首都有结果', () => t.saved.length === 2);
  await t.idle();

  assert.deepEqual(computer.requests.map((r) => r.song), ['a']);
  assert.deepEqual(t.directory.names(), ['a.mp3']);
  assert.deepEqual(t.saved.map((s) => [s.songId, s.sha256, s.name]),
    [['a', sha(bytes(100, 1)), 'a.mp3'], ['b', sha(bytes(100, 1)), undefined]]);
});

test('名额满：保持「等待」，换编号再试', async () => {
  const t = setup({ a: bytes(100, 1) });
  computer.answers.push([503, { error: 'busy' }], [503, { error: 'busy' }]);
  t.saves.start([song('a')]);
  await until('存好', () => t.saved.length === 1);

  assert.equal(new Set(computer.requests.map((r) => r.transfer)).size, 3);
  assert.ok(!t.states.includes('a failed'));
  assert.deepEqual(computer.cancelled, []);
});

test('一次只下载一首，取消当前的接着下一首', async () => {
  const t = setup({ a: bytes(100, 1), b: bytes(100, 2) });
  computer.send = async (controller, data) => {
    controller.enqueue(data.subarray(0, 40));
    if (data[0] === 2) {
      controller.enqueue(data.subarray(40));
      controller.close();
    }
  };
  t.saves.start([song('a'), song('b')]);
  await until('收到一部分', () => t.saves.items.get('a')?.sent === 40);
  assert.equal(t.saves.items.get('b').state, 'waiting');
  assert.equal(computer.requests.length, 1);

  t.saves.cancel(song('a'));
  assert.equal(t.saves.items.has('a'), false);
  await until('下一首存好', () => t.saved.length === 1);
  await t.idle();
  assert.deepEqual(t.directory.names(), ['b.mp3']);
  assert.deepEqual(computer.cancelled, [computer.requests[0].transfer]);
});

test('排队中取消：不发请求', async () => {
  const t = setup({ a: bytes(100, 1), b: bytes(100, 2) });
  t.saves.start([song('a'), song('b')]);
  t.saves.cancel(song('b'));
  await until('第一首存好', () => t.saved.length === 1);
  await t.idle();
  assert.deepEqual(computer.requests.map((r) => r.song), ['a']);
});

test('close() 时取消：没有歌，也没有临时文件', async () => {
  const closing = gate();
  const t = setup({ a: bytes(100, 1) }, {}, { close: closing.pass });
  t.saves.start([song('a')]);
  await closing.waiting;
  assert.equal(t.saves.items.get('a').renaming, false);
  t.saves.cancel(song('a'));
  closing.open();
  await t.idle();

  assert.deepEqual(t.directory.names(), []);
  assert.deepEqual(t.saved, []);
  assert.equal(t.saves.items.size, 0);
  assert.deepEqual(computer.cancelled, [computer.requests[0].transfer]);
});

test('改名开始后不能取消', async () => {
  const moving = gate();
  const t = setup({ a: bytes(100, 1) }, {}, { move: moving.pass });
  t.saves.start([song('a')]);
  await moving.waiting;
  assert.equal(t.saves.items.get('a').renaming, true);
  t.saves.cancel(song('a'));
  assert.equal(t.saves.items.get('a').state, 'sending');
  moving.open();
  await until('存好', () => t.saved.length === 1);
  await t.idle();

  assert.deepEqual(t.directory.names(), ['a.mp3']);
  assert.deepEqual(computer.cancelled, []);
});

for (const [name, hook, error, code] of [
  ['改名失败', 'move', new DOMException('不行', 'NotAllowedError'), 'local_write'],
  ['改名时空间不足', 'move', new DOMException('满了', 'QuotaExceededError'), 'local_write'],
  ['写入时空间不足', 'write', new DOMException('满了', 'QuotaExceededError'), 'local_space'],
  ['写入出错', 'write', new DOMException('拔掉了', 'NotFoundError'), 'local_write'],
  ['关闭文件时空间不足', 'close', new DOMException('满了', 'QuotaExceededError'), 'local_space'],
]) {
  test(`${name}：报 ${code}，删掉临时文件并通知电脑`, async () => {
    const t = setup({ a: bytes(100, 1) }, {}, { [hook]: async () => { throw error; } });
    t.saves.start([song('a')]);
    assert.equal(await t.failed('a'), code);
    await t.idle();

    assert.deepEqual(t.directory.names(), []);
    assert.deepEqual(t.saved, []);
    assert.deepEqual(computer.cancelled, [computer.requests[0].transfer]);
  });
}

// 发一半后断开
async function breakOff(controller, data) {
  controller.enqueue(data.subarray(0, 50));
  realTimeout(() => controller.error(new TypeError('断开')), 10);
}

for (const [name, prepare, code] of [
  ['电脑记下了原因', () => { computer.status = { state: 'failed', error: 'folder_switched' }; }, 'folder_switched'],
  ['电脑没记原因', () => { computer.status = { state: 'failed' }; }, 'network'],
  ['电脑端关闭了功能', () => { computer.unreachable = true; }, 'network'],
]) {
  test(`传到一半断开，${name}：报 ${code}`, async () => {
    const t = setup({ a: bytes(100, 1) });
    computer.send = breakOff;
    prepare();
    t.saves.start([song('a')]);
    assert.equal(await t.failed('a'), code);
    await t.idle();
    assert.deepEqual(t.directory.names(), []);
  });
}

test('30 秒没有数据按中断处理', async () => {
  const t = setup({ a: bytes(100, 1) });
  computer.send = async (controller, data) => { controller.enqueue(data.subarray(0, 50)); };
  t.saves.start([song('a')]);
  assert.equal(await t.failed('a'), 'network');
  await t.idle();
  assert.deepEqual(t.directory.names(), []);
});

test('内容没收全就结束：按中断处理', async () => {
  const t = setup({ a: bytes(100, 1) });
  computer.send = async (controller, data) => {
    controller.enqueue(data.subarray(0, 50));
    controller.close();
  };
  t.saves.start([song('a')]);
  assert.equal(await t.failed('a'), 'network');
  await t.idle();
  assert.deepEqual(t.directory.names(), []);
});

test('本地没有同样大小的文件：直接下载，不让电脑算哈希', async () => {
  const t = setup({ a: bytes(100, 1) }, { '别的.mp3': bytes(99, 1) });
  t.saves.start([song('a')]);
  await until('存好', () => t.saved.length === 1);

  assert.deepEqual(computer.hashed, []);
  assert.deepEqual(computer.requests.map((r) => r.song), ['a']);
  assert.equal(t.saved[0].sha256, sha(bytes(100, 1)));
});

test('有同样大小但内容不同的：问过哈希后照常下载', async () => {
  const t = setup({ a: bytes(100, 1) }, { '别的.mp3': bytes(100, 2) });
  t.saves.start([song('a')]);
  await until('存好', () => t.saved.length === 1);

  assert.deepEqual(computer.hashed, ['a']);
  assert.deepEqual(computer.requests.map((r) => r.song), ['a']);
  assert.deepEqual(t.directory.names(), ['a.mp3', '别的.mp3']);
  assert.ok(t.states.includes('a comparing'));
});

test('电脑上的文件已经删了：报原因，不写文件', async () => {
  const t = setup({});
  t.saves.start([song('gone')]);
  assert.equal(await t.failed('gone'), 'file_missing');
  await t.idle();
  assert.deepEqual(t.directory.names(), []);
});

test('电脑上的文件已经删了、本地有同样大小的：问哈希时就知道，不请求内容', async () => {
  const t = setup({}, { '别的.mp3': bytes(100, 2) });
  t.saves.start([song('gone')]);
  assert.equal(await t.failed('gone'), 'file_missing');
  await t.idle();
  assert.deepEqual(computer.requests, []);
});

test('本地文件夹读不了：说明重新选择', async () => {
  const t = setup({ a: bytes(100, 1) });
  t.directory.entries = () => { throw new DOMException('没有了', 'NotFoundError'); };
  t.saves.start([song('a')]);
  assert.equal(await t.failed('a'), 'local_folder');
  await t.idle();
  assert.deepEqual(computer.requests, []);
});

for (const [name, local] of [['下载完', {}], ['本地已经有', { '别的.mp3': bytes(100, 1) }]]) {
  test(`${name}后记录出错：不算失败，文件保留`, async () => {
    let called = false;
    const t = setup({ a: bytes(100, 1) }, local, {}, {
      async onSaved() {
        called = true;
        throw new DOMException('不行', 'InvalidStateError');
      },
    });
    t.saves.start([song('a')]);
    await until('记录', () => called);
    await t.idle();

    assert.equal(t.saves.items.size, 0);
    assert.ok(!t.states.includes('a failed'));
    assert.deepEqual(t.directory.names(), Object.keys(local).length ? ['别的.mp3'] : ['a.mp3']);
    assert.deepEqual(computer.cancelled, []);
  });
}

test('比对之后才删：按电脑端的回应报', async () => {
  const t = setup({ a: bytes(100, 1) });
  computer.answers.push([404, { error: 'file_missing' }]);
  t.saves.start([song('a')]);
  assert.equal(await t.failed('a'), 'file_missing');
  await t.idle();
  assert.deepEqual(t.directory.names(), []);
});

test('重试用新编号从头下载', async () => {
  const t = setup({ a: bytes(100, 1) });
  computer.send = breakOff;
  t.saves.start([song('a')]);
  await t.failed('a');
  await t.idle();

  computer.send = halves;
  t.saves.retry(song('a'));
  await until('存好', () => t.saved.length === 1);
  assert.notEqual(computer.requests[1].transfer, computer.requests[0].transfer);
  assert.deepEqual(t.directory.files.get('a.mp3'), bytes(100, 1));
});

test('登录失效：清掉队列，回到登录', async () => {
  const t = setup({ a: bytes(100, 1), b: bytes(100, 2) });
  computer.answers.push([401, { error: 'not_authenticated' }]);
  t.saves.start([song('a'), song('b')]);
  await until('回到登录', () => t.signedOut === 1);
  await t.idle();
  assert.equal(t.saves.items.size, 0);
  assert.equal(computer.requests.length, 1);
});

test('清理遗留文件：别的标签页正在写的不删', async () => {
  const [live, dead] = ['1'.repeat(32), '2'.repeat(32)];
  const directory = createDirectory({
    [`wmp-${live}.part`]: 'x',
    [`wmp-${live}.part.crswap`]: 'x',
    [`wmp-${dead}.part`]: 'x',
    [`wmp-${dead}.part.crswap`]: 'x',
    [`wmp-${dead}.part.1.crswap`]: 'x',
    'wmp-note.part': 'x',
    '歌.mp3': 'x',
  });
  let release;
  const writing = locks.request(`wmp-part-${live}`, () => new Promise((resolve) => { release = resolve; }));
  await cleanLeftovers(directory);
  assert.deepEqual(directory.names(),
    [`wmp-${live}.part`, `wmp-${live}.part.crswap`, 'wmp-note.part', '歌.mp3']);

  release();
  await writing;
  await cleanLeftovers(directory);
  assert.deepEqual(directory.names(), ['wmp-note.part', '歌.mp3']);
});

test('下载中一直拿着临时文件的锁', async () => {
  const t = setup({ a: bytes(100, 1) });
  computer.send = async (controller, data) => { controller.enqueue(data.subarray(0, 50)); };
  t.saves.start([song('a')]);
  await until('收到一部分', () => t.saves.items.get('a')?.sent === 50);
  const part = `wmp-${computer.requests[0].transfer}.part`;
  await cleanLeftovers(t.directory);
  assert.deepEqual(t.directory.names(), [part]);

  t.saves.cancel(song('a'));
  await t.idle();
  assert.deepEqual(t.directory.names(), []);
});

test('查本地文件时换了文件夹：按新的文件夹查', async () => {
  const data = bytes(100, 1);
  setup({ a: data });
  const before = createDirectory({ 'a.mp3': data });
  const after = createDirectory();
  let current = before;
  const saved = [];
  const hint = {};
  const saves = createSaves({
    hint,
    folder: () => current,
    async findLocal(size, sha256, signal) {
      const found = await findSame(await listAudioFiles(current, signal), size, sha256, signal);
      current = after;
      return found;
    },
    onChange() {},
    onSaved: (songId, value) => saved.push(value),
    onUnauthorized() {},
  });
  saves.start([song('a')]);
  await until('有结果', () => saved.length === 1 && hint.hidden);
  assert.deepEqual(after.names(), ['a.mp3']);
  assert.equal(saved[0].directory, after);
});
