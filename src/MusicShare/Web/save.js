// 直接存进所选的本地文件夹（设计 4.6、v1.3.14）：逐首下载。状态按歌曲编号保存，不放在列表行里
import { cancelTransfer, fetchSong, getSongHashes, getTransfer, newId } from './api.js';
import { downloadBusy, toReply, writeError } from './core.js';
import { createPart, createStreamHasher, keepAs, partLock, removePart } from './folder.js';
import { keepAwake } from './wakelock.js';

const busyDelay = 3000;
// 这么久没有新数据按传输中断处理（设计 4.9）
const idleTimeout = 30000;

// 不用 code 这个名字：DOMException 自带数字的 code
const failure = (reason) => Object.assign(new Error(reason), { reason });

const delay = (ms, signal) => new Promise((resolve) => {
  const done = () => {
    clearTimeout(timer);
    signal.removeEventListener('abort', done);
    resolve();
  };
  const timer = setTimeout(done, ms);
  signal.addEventListener('abort', done);
  if (signal.aborted) done();
});

// folder() 是现在选的文件夹。findLocal 在里面找内容相同的文件，读不了时抛出
export function createSaves({ hint, folder, findLocal, onChange, onSaved, onUnauthorized }) {
  const items = new Map();
  let queue = [];
  // 重新登录后，之前的队列作废
  let epoch = 0;
  let pumping = -1;

  function setActive(active) {
    keepAwake('download', active);
    hint.hidden = !active;
  }

  const alive = (item) => items.get(item.songId) === item;

  function set(item, values) {
    Object.assign(item, values);
    if (alive(item)) onChange(item.songId);
  }

  function fail(item, error) {
    set(item, { state: 'failed', error, renaming: false });
  }

  function drop(item) {
    if (!alive(item)) return;
    items.delete(item.songId);
    onChange(item.songId);
  }

  function unauthorized() {
    epoch++;
    const all = [...items.values()];
    items.clear();
    queue = [];
    all.forEach((item) => item.stop.abort());
    setActive(false);
    onChange();
    onUnauthorized();
  }

  // 歌已经在本地了：记录时出错不算下载失败
  async function finish(item, value) {
    try {
      await onSaved(item.songId, value);
    } catch {
      // 下次比对时会认出来
    }
    drop(item);
  }

  // 读网络出错：问一次电脑端有没有记下原因（最多等 5 秒）
  async function computerReason(transfer) {
    const reply = await getTransfer(transfer);
    if (reply.error === 'not_authenticated') return reply.error;
    return reply.state === 'failed' && reply.error && reply.error !== 'busy' ? reply.error : 'network';
  }

  // 用一个传输编号下载一次。返回 'busy' 表示名额满了，要换编号再试
  async function receive(item, directory, transfer) {
    const { signal } = item.stop;
    const network = new AbortController();
    const abort = () => network.abort();
    signal.addEventListener('abort', abort);
    if (signal.aborted) abort();

    // 只算等电脑的时间，写本地文件慢不算
    const fromComputer = async (promise) => {
      const timer = setTimeout(abort, idleTimeout);
      try {
        return await promise;
      } catch {
        throw failure('network');
      } finally {
        clearTimeout(timer);
      }
    };
    const toDisk = (promise) => promise.catch((error) => {
      throw failure(writeError(error));
    });

    let writable = null;
    let hasher = null;
    let saved = null;
    let code = null;
    try {
      const response = await fromComputer(fetchSong(item.songId, transfer, network.signal));
      if (!response.ok) {
        const body = await fromComputer(response.json().catch(() => null));
        throw failure(toReply(response.status, body).error);
      }
      set(item, { state: 'sending', sent: 0 });
      const part = await toDisk(createPart(directory, transfer));
      writable = part.writable;
      hasher = createStreamHasher();
      const reader = response.body.getReader();
      for (;;) {
        const { done, value } = await fromComputer(reader.read());
        if (done) break;
        await toDisk(writable.write(value));
        hasher.add(value);
        set(item, { sent: item.sent + value.byteLength });
      }
      if (item.sent !== Number(response.headers.get('Content-Length'))) throw failure('network');
      await toDisk(writable.close());
      writable = null;
      const sha256 = await hasher.finish();
      // 改名开始前都能取消（v1.3.14 第 9 条）
      const name = await keepAs(directory, part.handle, item.name, () => {
        if (signal.aborted) return false;
        set(item, { renaming: true });
        return true;
      }).catch(() => {
        throw failure('local_write');
      });
      if (name) saved = { directory, name, sha256 };
    } catch (error) {
      code = error.reason ?? 'local_write';
      if (code === 'network' && !signal.aborted) code = await computerReason(transfer);
    } finally {
      signal.removeEventListener('abort', abort);
      hasher?.close();
      if (!saved) {
        network.abort();
        await writable?.abort().catch(() => {});
        await removePart(directory, transfer);
      }
    }

    if (saved) {
      await finish(item, saved);
      return null;
    }
    if (code === 'busy' && !signal.aborted) return code;
    // 让电脑马上放掉这个编号。最多等 5 秒，失败不处理，这里不用等（v1.3.14 第 8 条）
    cancelTransfer(transfer);
    if (signal.aborted || code === 'cancelled') drop(item);
    else if (code === 'not_authenticated') unauthorized();
    else fail(item, code);
    return null;
  }

  async function save(item) {
    const { signal } = item.stop;

    // 电脑上这首的哈希，本地有同样大小的文件时才问（设计 v1.3.15）
    let asked = null;
    const expected = () => asked ??= (async () => {
      set(item, { state: 'comparing' });
      const reply = await getSongHashes([item.songId], signal);
      if (reply.error) throw failure(reply.error);
      if (!reply.results[0].sha256) throw failure('file_missing');
      return reply.results[0].sha256;
    })();

    // 开始前再看一次本地有没有（设计 4.6 第 4 步）。查的时候换了文件夹就到新的里面查
    let directory;
    let found;
    do {
      directory = folder();
      try {
        found = await findLocal(item.size, expected, signal);
      } catch (error) {
        if (signal.aborted) return;
        if (error.reason === 'not_authenticated') return unauthorized();
        return fail(item, error.reason ?? 'local_folder');
      }
      if (signal.aborted) return;
    } while (directory !== folder());
    if (found) return finish(item, { sha256: await expected() });

    while (!signal.aborted) {
      set(item, { state: 'waiting' });
      const transfer = newId();
      if (await partLock(transfer, () => receive(item, directory, transfer)) !== 'busy') return;
      await delay(busyDelay, signal);
    }
  }

  // 一次只下载一首
  async function pump() {
    if (pumping === epoch) return;
    const mine = pumping = epoch;
    while (mine === epoch && queue.length) {
      const item = queue.shift();
      if (!alive(item)) continue;
      setActive(true);
      await save(item).catch(() => fail(item, 'local_write'));
      if (mine === epoch) setActive(false);
    }
    if (mine === epoch) pumping = -1;
  }

  function start(songs) {
    for (const song of songs) {
      if (downloadBusy(items.get(song.id))) continue;
      const item = {
        songId: song.id, name: song.name, size: song.size, state: 'waiting',
        sent: 0, error: null, renaming: false, stop: new AbortController(),
      };
      items.set(song.id, item);
      queue.push(item);
      onChange(song.id);
    }
    pump();
  }

  return {
    items,
    start,

    retry(song) {
      if (items.get(song.id)?.state === 'failed') start([song]);
    },

    // 马上从列表上去掉；正在写的由 receive 中止写入、删临时文件、通知电脑
    cancel(song) {
      const item = items.get(song.id);
      if (!downloadBusy(item) || item.renaming) return;
      item.stop.abort();
      drop(item);
    },

    // 比对发现这首已经有了或电脑上没了，之前的失败不再显示
    forget(songId) {
      if (items.get(songId)?.state === 'failed') items.delete(songId);
    },
  };
}
