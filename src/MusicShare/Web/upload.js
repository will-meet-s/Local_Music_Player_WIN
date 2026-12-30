// 上传队列：一次传一个（设计 4.3）。状态文字和判断在 core.js
import { cancelTransfer, checkUpload, getTransfer } from './api.js';
import { canCancel, formatSize, lookUpOutcome, outcomeOf, sendOutcome, skipReason, stateForError, toReply, uploadText } from './core.js';
import { keepAwake } from './wakelock.js';

const idleTimeout = 30000;
const pollInterval = 5000;
const busyDelay = 3000;

const delay = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

function newId() {
  return Array.from(crypto.getRandomValues(new Uint8Array(16)), (b) => b.toString(16).padStart(2, '0')).join('');
}

export function createUploads({ list, hint, onUnauthorized }) {
  const items = [];
  let running = false;

  // 文件名一律用 textContent 写入（设计 5.5）
  function element(tag, className, text) {
    const node = document.createElement(tag);
    node.className = className;
    node.textContent = text;
    return node;
  }

  function render(item) {
    item.status.textContent = uploadText(item);
    item.row.dataset.state = item.state;
    item.progress.hidden = item.state !== 'sending';
    item.progress.value = item.sent;
    item.cancelButton.hidden = !canCancel(item.state);
    item.cancelButton.disabled = item.cancelling !== null;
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
  }

  function finish(item, outcome) {
    if (item.removed) return;
    if (outcome.state === 'removed') remove(item);
    else if (outcome.state === 'done') set(item, 'done');
    else fail(item, outcome.error);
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
      stop: new AbortController(),
      row,
      status: element('span', 'status', ''),
      progress: document.createElement('progress'),
      cancelButton: element('button', 'cancel', '取消'),
    };
    item.progress.max = file.size;
    item.cancelButton.type = 'button';
    item.cancelButton.addEventListener('click', () => cancel(item));
    row.append(element('span', 'name', file.name), element('span', 'size', formatSize(file.size)),
      item.status, item.progress, item.cancelButton);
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
    set(item, 'sending');

    return new Promise((resolve) => {
      const xhr = new XMLHttpRequest();
      let idle = null;
      let poll = null;
      let settled = false;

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
          const outcome = outcomeOf(await getTransfer(item.id));
          if (outcome && outcome.state !== 'active' && !settled) {
            settle(outcome);
            xhr.abort();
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
    const reply = await cancelTransfer(item.id);
    if (reply.state === 'done') {
      set(item, 'done');
    } else if (reply.error === 'network' && item.allSent) {
      // 内容已经发完，电脑可能已经存好了：联网后问到结果再定
      set(item, 'confirming');
      let outcome;
      do {
        await delay(pollInterval);
        outcome = outcomeOf(await getTransfer(item.id));
      } while (!outcome || outcome.state === 'active');
      if (outcome.state === 'done') set(item, 'done');
      else remove(item);
    } else {
      remove(item);
    }
  }

  return {
    add(files) {
      for (const file of files) add(file);
      pump();
    },
  };
}
