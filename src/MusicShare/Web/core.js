// 纯函数：不碰页面和网络，用 node --test 测试
import { errorMessages, fallbackMessage } from './messages.js';

export function isAccessCode(text) {
  return typeof text === 'string' && /^[0-9]{6}$/.test(text);
}

// 把电脑端的回应变成对象，失败时带 error。body 是解析出的 JSON，不是 JSON 时为 null
export function toReply(status, body) {
  // 没收到回应。Firefox 断开连接时可能仍触发 load
  if (status === 0) return { error: 'network' };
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

export function isAudioName(name) {
  const dot = name.lastIndexOf('.');
  return dot >= 0 && extensions.includes(name.slice(dot + 1).toLowerCase());
}

// 这些原因重试也不会成功，显示「已跳过」，不算失败
const skipReasons = ['unsupported_type', 'too_large', 'empty_file', 'bad_name'];

// 选中文件时就能判断的，不发请求。返回 null 表示可以上传
export function skipReason(name, size) {
  if (!isAudioName(name)) return 'unsupported_type';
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
  if (reply.error === 'bad_request' || reply.error === 'network') return null;
  if (reply.error === 'busy') return { state: 'busy' };
  if (reply.error === 'cancelled') return { state: 'removed' };
  if (reply.error) return { state: stateForError(reply.error), error: reply.error };
  return { state: 'done' };
}

// 连续这么久连不上就不再等；中间收到一次回应就重新计时（设计 v1.3.8）。asked 是这次请求发出的时间
export function unreachable(limit) {
  let since = null;
  return (reply, asked) => {
    if (reply.error !== 'network') {
      since = null;
      return false;
    }
    since ??= asked;
    return Date.now() - since >= limit;
  };
}

// 上传请求没有给出结果时，按传输编号问出结局（设计 4.11、v1.3.7）。query 和 cancel 返回电脑端的回应
export async function lookUpOutcome({ allSent, query, cancel, confirming, wait, stopped, giveUp = () => false }) {
  let asked = Date.now();
  let reply = await query();
  let outcome = outcomeOf(reply);
  if (!allSent) {
    // 电脑还不知道连接断了：取消掉，别让它占着名额
    if (outcome?.state === 'active') outcome = (await cancel()).state === 'done' ? { state: 'done' } : null;
  } else if ((!outcome || outcome.state === 'active') && !stopped()) {
    // 内容已经发完，电脑可能正在查重、马上就存下：不能取消，查到有结果为止。
    // 一直连不上时先放下，让后面的文件继续
    confirming();
    while (!stopped() && !giveUp(reply, asked)) {
      await wait();
      asked = Date.now();
      reply = await query();
      outcome = outcomeOf(reply);
      if (outcome && outcome.state !== 'active') break;
    }
  }
  return outcome ?? { state: 'failed', error: 'network' };
}

// 用哪种下载方式（设计 v1.3.1）。true：先选文件夹、直接存入；false：浏览器自己下载。
// 只看有没有选文件夹的接口不行：夸克有接口但不弹界面
export function isDirectStore({ hasPicker, userAgentData, finePointer }) {
  if (!hasPicker || !userAgentData || userAgentData.mobile !== false) return false;
  const { platform, brands } = userAgentData;
  // 安卓开着「桌面版网站」时也报 Linux，靠主要用什么操作分开
  const desktop = platform === 'Linux' ? finePointer : ['Windows', 'macOS', 'Chrome OS'].includes(platform);
  return desktop && Boolean(brands?.some((b) => b.brand === 'Google Chrome' || b.brand === 'Microsoft Edge'));
}

// 比对分组（设计 4.6）：本地没有同样大小文件的歌不用算哈希就知道是未下载
export function groupBySize(songs, files) {
  const bySize = new Map();
  for (const file of files) {
    if (!bySize.has(file.size)) bySize.set(file.size, []);
    bySize.get(file.size).push(file);
  }
  const missing = [];
  const candidates = [];
  for (const song of songs) {
    const same = bySize.get(song.size);
    if (same) candidates.push({ song, files: same });
    else missing.push(song);
  }
  return { missing, candidates };
}

// 问电脑端哈希的分批：一批最多 20 首（接口上限）。电脑可能要现算，再按总大小限制一次请求的时间
const batchCount = 20;
const batchBytes = 1024 * 1024 * 1024;

export function batches(items, sizeOf) {
  const result = [];
  let current = [];
  let bytes = 0;
  for (const item of items) {
    const size = sizeOf(item);
    if (current.length === batchCount || (current.length && bytes + size > batchBytes)) {
      result.push(current);
      current = [];
      bytes = 0;
    }
    current.push(item);
    bytes += size;
  }
  if (current.length) result.push(current);
  return result;
}

// 歌曲在列表里的状态：null（没比对）、comparing、missing、downloaded、gone
export function songText({ state }) {
  switch (state) {
    case 'comparing': return '比对中';
    case 'missing': return '未下载';
    case 'downloaded': return '已下载';
    case 'gone': return errorText({ error: 'file_missing' });
    default: return '';
  }
}

export function isQuark(userAgent) {
  return userAgent.includes('Quark/');
}

// 浏览器自己下载的项目：waiting、confirming、sending、sent、failed。没有项目时看下载记录
export function downloadText(item, downloaded) {
  switch (item?.state) {
    case 'waiting': return '等待';
    case 'confirming': return '等待浏览器确认';
    case 'sending': return `传输中 ${percent({ sent: item.sent, size: item.total })}%`;
    case 'sent': return '电脑已发完，请在浏览器的下载列表确认';
    case 'failed': return `失败：${errorText({ error: item.error })}`;
    default: return downloaded ? '下载过' : '未下载';
  }
}

// 还没有结果，不能再点下载。comparing 只有直接存入有
export function downloadBusy(item) {
  return ['waiting', 'comparing', 'confirming', 'sending'].includes(item?.state);
}

// 直接存入的项目：waiting、comparing、sending、failed。没有项目时看和本地比对的结果，没比对的算未下载
export function directText(item, song) {
  switch (item?.state) {
    case 'waiting': return '等待';
    case 'comparing': return '比对中';
    case 'sending': return `传输中 ${percent(item)}%`;
    case 'failed': return `失败：${errorText({ error: item.error })}`;
    default: return songText(song) || '未下载';
  }
}

// 本地文件名比较时用：Windows 和 macOS 不区分大小写，同一个字也可能有两种写法
export const foldName = (name) => name.normalize('NFC').toLowerCase();

// 不覆盖本地已有的文件（FR-010 第 4 条）。taken 里是 foldName 过的名字
export function uniqueName(name, taken) {
  const dot = name.lastIndexOf('.');
  const [stem, extension] = dot > 0 ? [name.slice(0, dot), name.slice(dot)] : [name, ''];
  let candidate = name;
  for (let n = 1; taken.has(foldName(candidate)); n++) candidate = `${stem} (${n})${extension}`;
  return candidate;
}

// 写本地文件出错的原因（设计 4.6）
export function writeError(error) {
  return error?.name === 'QuotaExceededError' ? 'local_space' : 'local_write';
}

// 按电脑端的状态更新一项（设计 4.12）。返回要改的字段；null 表示恢复为点下载之前
export function downloadOutcome(item, result) {
  const { sent, total } = result;
  switch (result.state) {
    case 'waiting': return { state: 'confirming', sent, total };
    case 'active': return { state: 'sending', sent, total };
    // 停住不是最终状态，之后取完了还会改
    case 'stalled': return { state: 'failed', error: result.reason, sent, total };
    case 'done': return { state: 'sent', sha256: result.sha256, sent, total };
    case 'failed': return { state: 'failed', error: result.error ?? 'interrupted', sent, total };
    // 过期或电脑端重新开启过：已经有结果的保持原样
    case 'unknown':
      return item.state === 'failed' || item.state === 'sent'
        ? { state: item.state, ...(item.error && { error: item.error }) }
        : null;
    default: return null;
  }
}

// 「全选」不选下载过的（FR-018 第 3 条）和正在下载的
export function selectAll(songs, downloaded, items) {
  return songs.filter((song) => !downloaded.has(song.id) && !downloadBusy(items.get(song.id))).map((song) => song.id);
}
