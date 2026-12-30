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

export function getState() {
  return request('/api/state', { cache: 'no-store' });
}

// 不要给 fetch 设 mode：页面是 no-referrer，非默认的 mode 会让浏览器把 Origin 发成 null，被电脑端拒绝
export function login(code) {
  return request('/api/login', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', 'X-WMP': '1' },
    body: JSON.stringify({ code }),
  });
}
