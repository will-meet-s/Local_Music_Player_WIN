// 纯函数：不碰页面和网络，用 node --test 测试
import { errorMessages, fallbackMessage } from './messages.js';

export function isAccessCode(text) {
  return typeof text === 'string' && /^[0-9]{6}$/.test(text);
}

// 把电脑端的回应变成对象，失败时带 error。body 是解析出的 JSON，不是 JSON 时为 null
export function toReply(status, body) {
  if (status === 204) return {};
  if (status >= 200 && status < 300) return body ?? { error: 'unknown' };
  return { ...body, error: body?.error ?? 'unknown' };
}

// reply 是电脑端的错误体；收不到回应时用 { error: 'network' }
export function errorText(reply) {
  const known = Object.hasOwn(errorMessages, reply.error);
  return known ? errorMessages[reply.error](reply) : fallbackMessage;
}
