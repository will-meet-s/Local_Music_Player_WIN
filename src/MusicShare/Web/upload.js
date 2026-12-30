// 上传队列：一次传一个（设计 4.3）。状态文字和判断在 core.js
import { cancelTransfer, checkUpload, getTransfer, newId } from './api.js';
import {
  canCancel, formatSize, lookUpOutcome, outcomeOf, sendOutcome, skipReason, stateForError, toReply, unreachable, uploadText,
} from './core.js';
import { keepAwake } from './wakelock.js';

const idleTimeout = 30000;
const pollInterval = 5000;
const busyDelay = 3000;
// 内容发完后连续这么久连不上，先按失败显示
const confirmLimit = 60000;
// 联网后电脑还当没发完的在传：再等这么久，仍是就取消
const settleDelay = 10000;

const delay = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

export function createUploads({ list, hint, retryAll, onUnauthorized }) {
  const items = [];
  let running = false;

  // 文件名一律用 textContent 写入（设计 5.5）
  function element(tag, className, text) {
    const node = document.createElement(tag);
    node.className = className;
    node.textContent = text;
    return node;
  }

  const retryable = (item) => item.state === 'failed';

  function renderRetryAll() {
    retryAll.hidden = !items.some(retryable);
  }

  function render(item) {
    item.status.textContent = uploadText(item);
    item.row.dataset.state = item.state;
    item.progress.hidden = item.state !== 'sending';
    item.progress.value = item.sent;
    item.cancelButton.hidden = !canCancel(item.state);
    item.cancelButton.disabled = item.cancelling !== null;
    item.retryButton.hidden = !retryable(item);
    renderRetryAll();
  }

  function set(item, state, error = null) {
    item.state = state;
    item.error = error;
    render(item);
  }

  function fail(item, error) {
    set(item, stateForError(error), error);
    if (error === 'not_authenticated') onUnauthorized();
  }

  function remove(item) {
    item.removed = true;
    item.stop.abort();
    item.row.remove();
    items.splice(items.indexOf(item), 1);
    renderRetryAll();
  }

  function finish(item, outcome) {
    if (item.removed) return;
    if (outcome.state === 'removed') remove(item);
    else if (outcome.state === 'done') set(item, 'done');
    else {
      // 传输中断不代表电脑没收下：联网后按编号问清楚
      item.unresolved = outcome.error === 'network' && item.id !== null;
      fail(item, outcome.error);
    }
  }

  function add(file) {
    const row = document.createElement('li');
    const item = {
      file,
      size: file.size,
      sent: 0,
      state: 'waiting',
      error: null,
      id: null,
      // 算过的哈希留着，等名额时不用重算
      sha256: null,
      waitingForSlot: false,
      removed: false,
      cancelling: null,
      // 取消过、结果还不明
      cancelled: false,
      unresolved: false,
      discarding: null,
      stop: new AbortController(),
      row,
      status: element('span', 'status', ''),
      progress: document.createElement('progress'),
      cancelButton: element('button', 'cancel', '取消'),
      retryButton: element('button', 'retry', '重试'),
    };
    item.progress.max = file.size;
    item.cancelButton.type = 'button';
    item.cancelButton.addEventListener('click', () => cancel(item));
    item.retryButton.type = 'button';
    item.retryButton.addEventListener('click', () => retry(item));
    row.append(element('span', 'name', file.name), element('span', 'size', formatSize(file.size)),
      item.status, item.progress, item.cancelButton, item.retryButton);
    list.append(row);
    items.push(item);

    const skip = skipReason(file.name, file.size);
    if (skip) set(item, 'skipped', skip);
    else render(item);
  }

  async function pump() {
    if (running) return;
    running = true;
    keepAwake('upload', true);
    hint.hidden = false;
    let item;
    while ((item = items.find((i) => i.state === 'waiting'))) {
      try {
        await run(item);
      } catch {
        if (!item.removed) fail(item, 'unknown');
      }
    }
    running = false;
    keepAwake('upload', false);
    hint.hidden = true;
  }

  // 电脑端名额满了：保持「等待」，过一会儿再试（设计 4.3）
  async function waitForSlot(item) {
    item.waitingForSlot = true;
    set(item, 'waiting');
    await delay(busyDelay);
  }

  // 返回时这一项已经有结局或被移走；仍是 waiting 表示要再试一次
  async function run(item) {
    if (item.discarding) {
      await item.discarding;
      item.discarding = null;
      if (item.removed || item.state !== 'waiting') return;
    }
    // 等名额期间反复试的时候一直显示「等待」
    if (!item.waitingForSlot) set(item, 'comparing');
    let reply = await checkUpload(item.file.name, item.size, item.sha256, item.stop.signal);
    if (!item.removed && reply.result === 'need_hash') {
      set(item, 'comparing');
      const hashed = await hash(item);
      if (item.removed) return;
      if (hashed.error) return fail(item, hashed.error);
      item.sha256 = hashed.sha256;
      reply = await checkUpload(item.file.name, item.size, item.sha256, item.stop.signal);
    }
    if (item.removed) return;
    if (reply.error === 'busy') return waitForSlot(item);
    if (reply.error) return fail(item, reply.error);
    if (reply.result === 'exists') return set(item, 'done');

    const outcome = await send(item);
    // 正在取消时，结局由取消的回应决定
    if (item.cancelling) await item.cancelling;
    else if (outcome.state === 'busy') await waitForSlot(item);
    else finish(item, outcome);
  }

  function hash(item) {
    return new Promise((resolve) => {
      const worker = new Worker('/hash-worker.js');
      const done = (result) => {
        worker.terminate();
        item.stop.signal.removeEventListener('abort', done);
        resolve(result);
      };
      item.stop.signal.addEventListener('abort', done);
      worker.onmessage = (event) => done(event.data);
      worker.onerror = () => done({ error: 'unknown' });
      worker.postMessage(item.file);
    });
  }

  // 用 XMLHttpRequest：fetch 报不出上传进度
  function send(item) {
    item.id = newId();
    item.sent = 0;
    item.allSent = false;
    item.giveUp = unreachable(confirmLimit);
    set(item, 'sending');

    return new Promise((resolve) => {
      const xhr = new XMLHttpRequest();
      let idle = null;
      let poll = null;
      let settled = false;
      let asking = false;

      const settle = (outcome) => {
        if (settled) return;
        settled = true;
        clearTimeout(idle);
        clearInterval(poll);
        resolve(outcome);
      };
      const watch = () => {
        clearTimeout(idle);
        idle = setTimeout(() => xhr.abort(), idleTimeout);
      };
      // 没有收到电脑端的回应时，按传输编号问结果（设计 4.3）
      const ask = async () => {
        if (settled) return;
        settled = true;
        clearTimeout(idle);
        clearInterval(poll);
        resolve(await lookUp(item));
      };

      xhr.open('PUT', `/api/uploads/${item.id}?name=${encodeURIComponent(item.file.name)}`);
      xhr.setRequestHeader('X-WMP', '1');
      // 内容发完后电脑可能还在查重，不按 30 秒算，改为定时查结果
      const sentAll = () => {
        if (item.allSent || settled) return;
        clearTimeout(idle);
        item.allSent = true;
        poll = setInterval(async () => {
          // 取消中的由取消那边决定结局
          if (asking || item.cancelling) return;
          asking = true;
          const asked = Date.now();
          const reply = await getTransfer(item.id);
          asking = false;
          if (settled || item.cancelling) return;
          let outcome = outcomeOf(reply);
          if (item.giveUp(reply, asked)) outcome = { state: 'failed', error: 'network' };
          if (outcome && outcome.state !== 'active') {
            settle(outcome);
            xhr.abort();
          } else {
            // 网速慢时浏览器先报告发完，电脑其实还在收：保持「传输中」，可以取消。查不到才是结果不明（v1.3.12）
            set(item, outcome ? 'sending' : 'confirming');
          }
        }, pollInterval);
      };
      // Firefox 要等电脑回应才触发 upload.onload，发没发完以进度为准
      xhr.upload.onprogress = (event) => {
        item.sent = event.loaded;
        render(item);
        if (event.loaded >= item.size) sentAll();
        else if (!item.allSent) watch();
      };
      xhr.upload.onload = sentAll;
      xhr.onload = () => {
        let body = null;
        try {
          body = JSON.parse(xhr.responseText);
        } catch {
          // 不是 JSON 时按未知错误处理
        }
        const outcome = sendOutcome(toReply(xhr.status, body));
        if (outcome) settle(outcome);
        else ask();
      };
      xhr.onerror = ask;
      xhr.onabort = () => {
        if (item.removed) settle({ state: 'removed' });
        else ask();
      };
      item.stop.signal.addEventListener('abort', () => xhr.abort());
      // 断开请求，按编号问结果
      item.drop = () => xhr.abort();
      // 结局已经由别处定了（取消的回应）：不再等这个请求
      item.end = () => {
        settle({ state: 'removed' });
        xhr.abort();
      };
      watch();
      xhr.send(item.file);
    });
  }

  function lookUp(item) {
    return lookUpOutcome({
      allSent: item.allSent,
      query: () => getTransfer(item.id),
      cancel: () => cancelTransfer(item.id),
      confirming: () => set(item, 'confirming'),
      wait: () => delay(pollInterval),
      // 用户点了取消就由取消那边决定结局
      stopped: () => item.cancelling !== null,
      giveUp: item.giveUp,
    });
  }

  function cancel(item) {
    if (item.state !== 'sending') {
      remove(item);
      return;
    }
    item.cancelling = cancelSending(item);
    render(item);
  }

  // 先告诉电脑，按它的回应决定（设计 4.11）
  async function cancelSending(item) {
    const giveUp = unreachable(confirmLimit);
    let asked = Date.now();
    let reply = await cancelTransfer(item.id);
    if (reply.state === 'done') {
      set(item, 'done');
    } else if (reply.error === 'network' && item.allSent) {
      // 内容已经发完，电脑可能已经存好了：联网后问到结果再定
      set(item, 'confirming');
      for (;;) {
        if (giveUp(reply, asked)) {
          // 一直连不上：让后面的文件继续。取消的不显示为失败（FR-017），联网后再定
          item.cancelled = true;
          item.unresolved = true;
          break;
        }
        await delay(pollInterval);
        asked = Date.now();
        reply = await getTransfer(item.id);
        const outcome = outcomeOf(reply);
        if (outcome && outcome.state !== 'active') {
          if (outcome.state === 'done') set(item, 'done');
          else remove(item);
          break;
        }
      }
    } else {
      remove(item);
    }
    item.end();
  }

  // 重试前先让旧编号作废：放出名额和预留空间；电脑已经收下的不重传（设计 4.11）
  function retry(item) {
    if (!retryable(item)) return;
    Object.assign(item, { unresolved: false, waitingForSlot: false, stop: new AbortController() });
    if (item.id !== null) item.discarding = discard(item);
    set(item, 'waiting');
    pump();
  }

  async function discard(item) {
    const reply = await cancelTransfer(item.id);
    if (item.removed) return;
    if (reply.state === 'done') set(item, 'done');
    else if (reply.error === 'network') {
      // 电脑可能早已收下：留着旧编号和「发完没有」，联网后照常查，不另传一份（v1.3.12）
      item.unresolved = true;
      fail(item, 'network');
    }
  }

  // 联网后问清结果不明的一项（设计 4.11、v1.3.8）
  async function recoverOne(item) {
    const id = item.id;
    const stale = () => item.removed || !item.unresolved || item.id !== id;
    const ask = async (request) => {
      const asked = Date.now();
      const reply = await request(id);
      if (stale()) return null;
      if (reply.error === 'not_authenticated') {
        onUnauthorized();
        return null;
      }
      // 正在确认时又连不上了：同样有 60 秒上限
      if (item.giveUp(reply, asked) && item.state === 'confirming' && !item.cancelled) fail(item, 'network');
      return outcomeOf(reply);
    };

    let outcome = await ask(getTransfer);
    if (outcome?.state === 'active') {
      // 内容发完了的，电脑可能还在查重，不能取消（v1.3.7）
      if (item.allSent) {
        if (!item.cancelled) set(item, 'confirming');
        return;
      }
      await delay(settleDelay);
      if (stale()) return;
      outcome = await ask(getTransfer);
      if (outcome?.state === 'active') outcome = await ask(cancelTransfer);
    }
    if (!outcome || stale()) return;

    item.unresolved = false;
    if (outcome.state === 'done') set(item, 'done');
    else if (item.cancelled) remove(item);
    // 电脑端给了原因的换成它的；刚取消掉的、没有记录的，仍是传输中断
    else if (outcome.state === 'failed' || outcome.state === 'skipped') set(item, outcome.state, outcome.error);
    else set(item, 'failed', 'network');
  }

  retryAll.addEventListener('click', () => items.filter(retryable).forEach(retry));
  renderRetryAll();

  return {
    add(files) {
      for (const file of files) add(file);
      pump();
    },

    // 有没有结果不明、联网后要问的
    unresolved: () => items.some((item) => item.unresolved),

    recover() {
      return Promise.all(items.filter((item) => item.unresolved && !item.recovering).map(async (item) => {
        item.recovering = true;
        try {
          await recoverOne(item);
        } finally {
          item.recovering = false;
        }
      }));
    },

    // 回到前台：传输中的先查结果（设计 4.7）。电脑那边已经有结局的，不用等 30 秒超时
    async resume() {
      const item = items.find((i) => i.state === 'sending' && !i.allSent && !i.cancelling);
      if (!item) return;
      const id = item.id;
      const reply = await getTransfer(id);
      if (reply.state && reply.state !== 'active' && item.id === id && item.state === 'sending') item.drop();
    },
  };
}
