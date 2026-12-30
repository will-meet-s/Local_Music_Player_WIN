// 浏览器自己下载（设计 4.12）：逐首交给浏览器，按电脑端记录的状态显示。状态文字和判断在 core.js。
// 状态按歌曲编号保存，不放在列表行里：列表重取后接着显示（设计 v1.3.9）
import { cancelTransfer, getSongHashes, getStatuses, newId, startDownload } from './api.js';
import { batches, downloadBusy, downloadOutcome, isQuark } from './core.js';
import { withStore } from './db.js';
import { keepAwake } from './wakelock.js';

const currentInterval = 1000;
const watchInterval = 5000;
const busyDelay = 3000;
// 这么久问不到电脑端，先按没有发完显示
const lostAfter = 10000;
const statusBatch = 100;

const delay = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

export function createDownloads({ hint, onChange, onMessage, onUnauthorized }) {
  const items = new Map();
  // 显示「下载过」的歌
  const downloaded = new Set();
  const hashes = new Map();
  const records = new Set();
  // 断网时没送到的取消，联网后补发
  const cancels = new Map();
  let queue = [];
  let current = null;
  // 重新登录后，之前发出的请求全部作废
  let epoch = 0;
  let pumping = -1;
  let watching = false;
  let restored = false;
  // 从什么时候起问不到电脑端
  let lostSince = null;

  const savePending = (value) => withStore('pending', 'readwrite', (store) => store.put(value));
  const deletePending = (transfer) => withStore('pending', 'readwrite', (store) => store.delete(transfer));

  function setActive(item) {
    current = item;
    keepAwake('download', item !== null);
    hint.hidden = item === null;
  }

  function reset() {
    epoch++;
    items.clear();
    cancels.clear();
    queue = [];
    restored = false;
    lostSince = null;
    setActive(null);
    onChange();
  }

  function unauthorized() {
    reset();
    onUnauthorized();
  }

  function createItem(songId, name, size, state) {
    return { songId, name, size, state, transfer: null, sent: 0, total: size, error: null };
  }

  function fail(item, error) {
    Object.assign(item, { state: 'failed', error });
    onChange(item.songId);
  }

  function forget(item) {
    if (item.transfer) deletePending(item.transfer);
    items.delete(item.songId);
    onChange(item.songId);
  }

  // 电脑已发完，哈希也算好了：记进下载记录。同样内容的歌一起算下载过
  function record(songId, sha256, size, transfer) {
    records.add(sha256);
    hashes.set(songId, sha256);
    for (const [id, known] of hashes) if (known === sha256) downloaded.add(id);
    withStore('downloaded', 'readwrite', (store) => store.put({ sha256, size, time: Date.now() }));
    deletePending(transfer);
    onChange();
  }

  function apply(item, result) {
    // 已经取消或换成新的一次了
    if (!result || items.get(item.songId) !== item) return;
    const outcome = downloadOutcome(item, result);
    if (!outcome) {
      forget(item);
      return;
    }
    Object.assign(item, outcome);
    // 电脑端没有记录了才停止查。failed 还可能变：文件夹恢复后浏览器能接着取
    if (result.state === 'unknown') {
      item.gone = true;
      if (item.transfer) deletePending(item.transfer);
    }
    if (item.state === 'sent' && item.sha256 && !item.recorded) {
      item.recorded = true;
      record(item.songId, item.sha256, item.total, item.transfer);
    }
    onChange(item.songId);
  }

  // 太久问不到：还没有结果的都先按没有发完显示，联网后按查到的改
  function loseTouch() {
    for (const item of items.values()) {
      if (item.transfer && !item.cancelling && (item.state === 'confirming' || item.state === 'sending')) {
        fail(item, 'interrupted');
      }
    }
  }

  // 返回按传输编号的结果；问不到时返回 null
  async function query(transfers) {
    const asked = Date.now();
    const reply = await getStatuses(transfers);
    if (reply.error === 'not_authenticated') unauthorized();
    if (reply.error) {
      lostSince ??= asked;
      if (Date.now() - lostSince >= lostAfter) loseTouch();
      return null;
    }
    lostSince = null;
    return new Map(reply.results.map((result) => [result.id, result]));
  }

  function cancelLater(transfer, songId, size) {
    const value = { transfer, songId, size, cancel: true };
    cancels.set(transfer, value);
    savePending(value);
  }

  // 交给浏览器下载。登记成功才打开地址，失败时浏览器不会打开错误页
  async function register(item, mine) {
    for (;;) {
      const transfer = newId();
      const reply = await startDownload(item.songId, transfer);
      if (mine !== epoch) return false;
      if (items.get(item.songId) !== item) {
        // 登记的时候用户取消了
        if (reply.url) {
          cancelLater(transfer, item.songId, item.size);
          watch();
        }
        return false;
      }
      if (reply.error === 'busy') {
        await delay(busyDelay);
        if (mine !== epoch || items.get(item.songId) !== item) return false;
        continue;
      }
      if (reply.error === 'not_authenticated') {
        unauthorized();
        return false;
      }
      if (reply.error) {
        // 回应丢了时电脑端可能已经登记，之后让它作废
        if (reply.error === 'network') cancelLater(transfer, item.songId, item.size);
        fail(item, reply.error);
        return false;
      }
      // 登记成功说明连得上
      lostSince = null;
      Object.assign(item, { transfer, state: 'confirming' });
      savePending({ transfer, songId: item.songId, size: item.size, time: Date.now() });
      onChange(item.songId);
      const link = document.createElement('a');
      link.href = reply.url;
      link.download = item.name;
      document.body.append(link);
      link.click();
      link.remove();
      return true;
    }
  }

  // 旧编号作废了才能用新编号下载，免得浏览器存成两份；取消时电脑已经发完的，不重下（设计 4.11）
  async function discard(item, transfer) {
    const mine = epoch;
    const reply = await cancelTransfer(transfer);
    if (mine !== epoch) return;
    if (reply.error === 'not_authenticated') return unauthorized();
    if (reply.state === 'done') {
      if (items.get(item.songId) === item) {
        item.transfer = transfer;
        apply(item, reply);
      } else if (reply.sha256) {
        record(item.songId, reply.sha256, item.size, transfer);
      }
    } else if (reply.error === 'network') {
      cancelLater(transfer, item.songId, item.size);
    } else {
      deletePending(transfer);
    }
  }

  // 一首从登记到有结果
  async function run(item, mine) {
    if (item.discarding) {
      await item.discarding;
      if (mine !== epoch || items.get(item.songId) !== item || !downloadBusy(item)) return;
    }
    if (!item.transfer && !(await register(item, mine))) return;
    const unfinished = () => mine === epoch && items.get(item.songId) === item &&
      (item.state === 'confirming' || item.state === 'sending');
    while (unfinished()) {
      await delay(currentInterval);
      if (!unfinished()) return;
      // 取消还没有回应时先不问，也不开始下一首
      if (item.cancelling) continue;
      const results = await query([item.transfer]);
      if (!unfinished()) return;
      if (item.cancelling) continue;
      if (results) apply(item, results.get(item.transfer));
    }
  }

  // 一次只交给浏览器一首（FR-015 第 3 条）
  async function pump() {
    if (pumping === epoch) return;
    const mine = pumping = epoch;
    while (mine === epoch && queue.length) {
      const item = queue.shift();
      if (items.get(item.songId) !== item) continue;
      setActive(item);
      await run(item, mine);
      if (mine === epoch) setActive(null);
    }
    if (mine === epoch) pumping = -1;
  }

  function finishedBeforeCancel({ transfer, songId, size }, reply) {
    // 同一首歌已经重新开始下载时，只补记录
    if (downloadBusy(items.get(songId))) {
      if (reply.sha256) record(songId, reply.sha256, size, transfer);
      return;
    }
    savePending({ transfer, songId, size, time: Date.now() });
    const item = createItem(songId, '', size, 'sent');
    item.transfer = transfer;
    items.set(songId, item);
    apply(item, reply);
  }

  // 排在后面的、停住的（可能续上）、还没拿到哈希的、没送到的取消
  async function watch() {
    if (watching) return;
    watching = true;
    const mine = epoch;
    try {
      for (const [transfer, value] of cancels) {
        const reply = await cancelTransfer(transfer);
        if (mine !== epoch) return;
        if (reply.error === 'network') break;
        if (reply.error === 'not_authenticated') return unauthorized();
        cancels.delete(transfer);
        // 取消送到之前已经发完了
        if (reply.state === 'done') finishedBeforeCancel(value, reply);
        else deletePending(transfer);
      }
      const watched = [...items.values()].filter((item) => item !== current && item.transfer && !item.gone &&
        !item.recorded && !item.cancelling);
      for (let start = 0; start < watched.length; start += statusBatch) {
        const batch = watched.slice(start, start + statusBatch);
        const results = await query(batch.map((item) => item.transfer));
        if (!results || mine !== epoch) return;
        batch.forEach((item) => apply(item, results.get(item.transfer)));
      }
    } finally {
      watching = false;
    }
  }

  // 网页关掉又打开：上次没有结果的接着查（设计 4.12 第 5 步）
  async function restore() {
    if (restored) return;
    restored = true;
    const mine = epoch;
    const pending = (await withStore('pending', 'readonly', (store) => store.getAll())) ?? [];
    if (mine !== epoch) return;
    const found = [];
    for (const value of pending) {
      if (value.cancel) {
        cancels.set(value.transfer, value);
      } else if (!items.has(value.songId)) {
        const item = createItem(value.songId, '', value.size, 'confirming');
        item.transfer = value.transfer;
        items.set(value.songId, item);
        found.push(item);
      }
    }
    for (let start = 0; start < found.length; start += statusBatch) {
      const batch = found.slice(start, start + statusBatch);
      const results = await query(batch.map((item) => item.transfer));
      if (mine !== epoch) return;
      if (results) batch.forEach((item) => apply(item, results.get(item.transfer)));
    }
    queue.unshift(...found.filter((item) => items.get(item.songId) === item && downloadBusy(item)));
    onChange();
    pump();
  }

  function start(songs) {
    for (const song of songs) {
      const old = items.get(song.id);
      if (downloadBusy(old)) continue;
      const item = createItem(song.id, song.name, song.size, 'waiting');
      items.set(song.id, item);
      if (old?.transfer) {
        if (old.state === 'failed') item.discarding = discard(item, old.transfer);
        else deletePending(old.transfer);
      }
      queue.push(item);
      onChange(song.id);
    }
    onMessage('');
    pump();
  }

  setInterval(watch, watchInterval);

  return {
    items,
    downloaded,
    restore,

    // 按下载记录认出下载过的歌。只问大小对得上的（设计 4.12）。返回电脑端的错误回应或 null
    async check(songs, progress, stale) {
      downloaded.clear();
      hashes.clear();
      const saved = (await withStore('downloaded', 'readonly', (store) => store.getAll())) ?? [];
      if (stale()) return null;
      // 核对期间可能刚记下新的，只增不换
      for (const value of saved) records.add(value.sha256);
      const sizes = new Set(saved.map((value) => value.size));
      const candidates = songs.filter((song) => sizes.has(song.size));
      let done = 0;
      for (const batch of batches(candidates, (song) => song.size)) {
        progress(done, candidates.length);
        const reply = await getSongHashes(batch.map((song) => song.id));
        if (stale()) return null;
        if (reply.error) return reply;
        for (const { id, sha256 } of reply.results) {
          if (!sha256) continue;
          hashes.set(id, sha256);
          if (records.has(sha256)) downloaded.add(id);
        }
        done += batch.length;
        onChange();
      }
      return null;
    },

    start,

    retry(song) {
      if (items.get(song.id)?.state === 'failed') start([song]);
    },

    async cancel({ id: songId, name }) {
      const item = items.get(songId);
      if (!downloadBusy(item) || item.cancelling) return;
      // 还没登记的直接去掉
      if (!item.transfer) {
        items.delete(songId);
        onChange(songId);
        return;
      }
      item.cancelling = true;
      onChange(songId);
      const mine = epoch;
      const reply = await cancelTransfer(item.transfer);
      if (mine !== epoch) return;
      if (reply.error === 'not_authenticated') return unauthorized();
      if (reply.state === 'done') {
        item.cancelling = false;
        apply(item, reply);
        return;
      }
      // 没送到：先恢复原样，联网后补发
      if (reply.error) cancelLater(item.transfer, songId, item.size);
      else deletePending(item.transfer);
      items.delete(songId);
      onChange(songId);
      if (item.sent > 0 && isQuark(navigator.userAgent)) {
        onMessage(`夸克可能留下「${name}.temp」这类不完整的文件，可以自行删除`);
      }
    },
  };
}
