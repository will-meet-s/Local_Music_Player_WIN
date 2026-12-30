// 和电脑端的请求。失败时返回的对象带 error
import { toReply } from './core.js';

async function request(path, options) {
  let response;
  try {
    response = await fetch(path, options);
  } catch {
    return { error: 'network' };
  }
  return toReply(response.status, await response.json().catch(() => null));
}

// 超时或 signal 触发时中止。不用 AbortSignal.any：iOS 17.4 以前的 Safari 没有
async function requestWithin(ms, path, options, signal) {
  const controller = new AbortController();
  const abort = () => controller.abort();
  const timer = setTimeout(abort, ms);
  signal?.addEventListener('abort', abort);
  if (signal?.aborted) abort();
  try {
    return await request(path, { ...options, signal: controller.signal });
  } finally {
    clearTimeout(timer);
    signal?.removeEventListener('abort', abort);
  }
}

// 传输编号：32 位小写十六进制。不用 randomUUID：老的 iOS Safari 没有
export function newId() {
  return Array.from(crypto.getRandomValues(new Uint8Array(16)), (b) => b.toString(16).padStart(2, '0')).join('');
}

export function startDownload(song, transfer) {
  return requestWithin(15000, '/api/downloads', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', 'X-WMP': '1' },
    body: JSON.stringify({ song, transfer }),
  });
}

// 直接存入：内容由网页自己读（设计 4.6）。超时和取消由调用的地方管
export function fetchSong(song, transfer, signal) {
  return fetch(`/api/songs/${song}/content?d=${transfer}`, { signal, cache: 'no-store' });
}

export function getStatuses(ids) {
  return requestWithin(5000, '/api/transfers/status', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', 'X-WMP': '1' },
    body: JSON.stringify({ ids }),
    cache: 'no-store',
  });
}

export function checkUpload(name, size, sha256, signal) {
  // 电脑可能要现算 2 GB 文件的哈希（设计 4.9）
  return requestWithin(120000, '/api/uploads/check', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', 'X-WMP': '1' },
    body: JSON.stringify({ name, size, sha256 }),
  }, signal);
}

export function getTransfer(id) {
  return requestWithin(5000, `/api/transfers/${id}`, { cache: 'no-store' });
}

export function cancelTransfer(id) {
  return requestWithin(5000, `/api/transfers/${id}/cancel`, { method: 'POST', headers: { 'X-WMP': '1' } });
}

export function getSongs() {
  return request('/api/songs', { cache: 'no-store' });
}

export function getSongHashes(ids, signal) {
  // 电脑可能要现算很多首歌的哈希
  return requestWithin(300000, '/api/songs/hashes', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', 'X-WMP': '1' },
    body: JSON.stringify({ ids }),
  }, signal);
}

export function getState() {
  return requestWithin(5000, '/api/state', { cache: 'no-store' });
}

// 不要给 fetch 设 mode：页面是 no-referrer，非默认的 mode 会让浏览器把 Origin 发成 null，被电脑端拒绝
export function login(code) {
  return request('/api/login', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', 'X-WMP': '1' },
    body: JSON.stringify({ code }),
  });
}
