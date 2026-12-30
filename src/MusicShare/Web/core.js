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

// 和电脑端一致（MusicCore 的 SupportedExtensions）
const extensions = ['mp3', 'm4a', 'aac', 'flac', 'wav', 'wma', 'aiff', 'aif', 'alac'];
export const maxUploadSize = 2147483648;

// 这些原因重试也不会成功，显示「已跳过」，不算失败
const skipReasons = ['unsupported_type', 'too_large', 'empty_file', 'bad_name'];

// 选中文件时就能判断的，不发请求。返回 null 表示可以上传
export function skipReason(name, size) {
  const dot = name.lastIndexOf('.');
  if (dot < 0 || !extensions.includes(name.slice(dot + 1).toLowerCase())) return 'unsupported_type';
  if (size === 0) return 'empty_file';
  return size > maxUploadSize ? 'too_large' : null;
}

export function formatSize(bytes) {
  if (bytes < 1024) return `${bytes} B`;
  if (bytes < 1024 * 1024) return `${Math.round(bytes / 1024)} KB`;
  if (bytes < 1024 * 1024 * 1024) return `${(bytes / 1024 / 1024).toFixed(1)} MB`;
  return `${(bytes / 1024 / 1024 / 1024).toFixed(2)} GB`;
}

// 上传项的状态：waiting、comparing、sending、confirming、done、failed、skipped
export function uploadText(item) {
  switch (item.state) {
    case 'waiting': return '等待';
    case 'comparing': return '比对中';
    case 'sending': return `传输中 ${percent(item)}%`;
    case 'confirming': return '正在确认结果';
    case 'done': return '已上传完成';
    case 'skipped': return errorText({ error: item.error });
    default: return `失败：${errorText({ error: item.error })}`;
  }
}

function percent(item) {
  return item.size ? Math.min(100, Math.floor((item.sent / item.size) * 100)) : 0;
}

export function canCancel(state) {
  return state === 'waiting' || state === 'comparing' || state === 'sending';
}

// 电脑端回了错误：这一项变成什么状态
export function stateForError(error) {
  return skipReasons.includes(error) ? 'skipped' : 'failed';
}

// 按电脑端记录的传输结果决定这一项的结局。null 表示现在查不到
export function outcomeOf(reply) {
  if (reply.error === 'network') return null;
  if (reply.state === 'done') return { state: 'done' };
  if (reply.state === 'active') return { state: 'active' };
  if (reply.state === 'cancelled') return { state: 'removed' };
  // 名额满时被拒绝的：回到等待，稍后再试
  if (reply.state === 'failed' && reply.error === 'busy') return { state: 'busy' };
  // 没有电脑端给出的原因，就是传输中断
  const error = reply.state === 'failed' && reply.error ? reply.error : 'network';
  return { state: stateForError(error), error };
}

// 上传请求收到回应后的结局。null 表示回应说明不了结果，要按编号问电脑端
export function sendOutcome(reply) {
  // 连接被重置后浏览器可能用同一个编号自动重发，得到 bad_request
  if (reply.error === 'bad_request') return null;
  if (reply.error === 'busy') return { state: 'busy' };
  if (reply.error === 'cancelled') return { state: 'removed' };
  if (reply.error) return { state: stateForError(reply.error), error: reply.error };
  return { state: 'done' };
}
