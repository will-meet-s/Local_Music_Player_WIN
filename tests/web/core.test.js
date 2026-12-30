import { test } from 'node:test';
import assert from 'node:assert/strict';
import { isAccessCode, errorText, toReply, skipReason, formatSize, uploadText, canCancel, stateForError, outcomeOf, sendOutcome, lookUpOutcome, isDirectStore, isAudioName, groupBySize, batches, songText, isQuark, downloadText, downloadOutcome, downloadBusy, selectAll, directText, uniqueName, writeError } from '../../src/MusicShare/Web/core.js';

test('访问码必须是 6 位半角数字', () => {
  assert.equal(isAccessCode('482913'), true);
  assert.equal(isAccessCode('000000'), true);
  for (const bad of ['', '12345', '1234567', '12345a', '４８２９１３', ' 123456', '123456\n', undefined, null]) {
    assert.equal(isAccessCode(bad), false, JSON.stringify(bad));
  }
});

test('错误码显示设计 2.4 的中文文案', () => {
  assert.equal(errorText({ error: 'bad_code_format' }), '请输入 6 位数字的访问码');
  assert.equal(errorText({ error: 'wrong_code', remaining: 3 }), '访问码不对，还可以再试 3 次');
  assert.equal(errorText({ error: 'not_authenticated' }), '需要重新输入访问码，请看电脑上软件显示的访问码');
});

test('锁定时间按分钟向上取整', () => {
  assert.equal(errorText({ error: 'locked', retryAfterSeconds: 300 }), '输错次数太多，请 5 分钟后再试');
  assert.equal(errorText({ error: 'locked', retryAfterSeconds: 241 }), '输错次数太多，请 5 分钟后再试');
  assert.equal(errorText({ error: 'locked', retryAfterSeconds: 1 }), '输错次数太多，请 1 分钟后再试');
});

test('收不到电脑端回应时提示检查网络和开关', () => {
  assert.equal(errorText({ error: 'network' }),
    '传输中断，请检查网络，并确认电脑上的「网页传歌」已开启，再重试');
});

test('其他错误不显示错误码本身', () => {
  for (const error of ['bad_request', 'bad_origin', 'something_new', undefined]) {
    assert.equal(errorText({ error }), '操作没有成功，请刷新网页后重试');
  }
  assert.equal(errorText({ error: 'constructor' }), '操作没有成功，请刷新网页后重试');
});

test('有回应但内容不是预期的 JSON 时不当成传输中断', () => {
  assert.deepEqual(toReply(204, null), {});
  assert.deepEqual(toReply(200, { authenticated: false }), { authenticated: false });
  assert.deepEqual(toReply(401, { error: 'wrong_code', remaining: 3 }), { error: 'wrong_code', remaining: 3 });
  assert.deepEqual(toReply(500, null), { error: 'unknown' });
  assert.deepEqual(toReply(200, null), { error: 'unknown' });
  assert.equal(errorText(toReply(500, null)), '操作没有成功，请刷新网页后重试');
});

test('选中时就能判断的跳过原因', () => {
  for (const ext of ['mp3', 'm4a', 'aac', 'flac', 'wav', 'wma', 'aiff', 'aif', 'alac']) {
    assert.equal(skipReason(`歌.${ext}`, 1), null);
  }
  assert.equal(skipReason('大写.MP3', 1), null);
  assert.equal(skipReason('混合.FlAc', 1), null);
  for (const name of ['歌词.lrc', '视频.mp4', 'fmt.ogg', 'a.mp3.exe', 'mp3', 'a.']) {
    assert.equal(skipReason(name, 1), 'unsupported_type', name);
  }
  assert.equal(skipReason('空.mp3', 0), 'empty_file');
  assert.equal(skipReason('a.wav', 2147483648), null);
  assert.equal(skipReason('a.wav', 2147483649), 'too_large');
});

test('上传项的状态文字', () => {
  assert.equal(uploadText({ state: 'waiting' }), '等待');
  assert.equal(uploadText({ state: 'comparing' }), '比对中');
  assert.equal(uploadText({ state: 'sending', sent: 50, size: 200 }), '传输中 25%');
  assert.equal(uploadText({ state: 'confirming' }), '正在确认结果');
  assert.equal(uploadText({ state: 'done' }), '已上传完成');
  assert.equal(uploadText({ state: 'skipped', error: 'too_large' }), '已跳过：文件超过 2 GB');
  assert.equal(uploadText({ state: 'failed', error: 'disk_full' }),
    '失败：电脑磁盘空间不足（电脑需要保留 200 MB），请清理后重试');
  assert.equal(uploadText({ state: 'failed', error: 'folder_switched' }),
    '失败：电脑上已更换音乐文件夹，请刷新网页');
});

test('只有还没完成的能取消，不能成功的算跳过', () => {
  assert.deepEqual(['waiting', 'comparing', 'sending', 'confirming', 'done', 'failed', 'skipped'].filter(canCancel),
    ['waiting', 'comparing', 'sending']);
  for (const error of ['unsupported_type', 'too_large', 'empty_file', 'bad_name']) {
    assert.equal(stateForError(error), 'skipped');
  }
  for (const error of ['disk_full', 'folder_readonly', 'folder_unavailable', 'network']) {
    assert.equal(stateForError(error), 'failed');
  }
});

test('按电脑端记录的传输结果决定结局', () => {
  assert.equal(outcomeOf({ error: 'network' }), null);
  assert.deepEqual(outcomeOf({ state: 'done' }), { state: 'done' });
  assert.deepEqual(outcomeOf({ state: 'active' }), { state: 'active' });
  assert.deepEqual(outcomeOf({ state: 'cancelled' }), { state: 'removed' });
  assert.deepEqual(outcomeOf({ state: 'failed', error: 'folder_switched' }),
    { state: 'failed', error: 'folder_switched' });
  assert.deepEqual(outcomeOf({ state: 'failed' }), { state: 'failed', error: 'network' });
  // 名额满被拒绝：回到等待，不算失败
  assert.deepEqual(outcomeOf({ state: 'failed', error: 'busy' }), { state: 'busy' });
  assert.deepEqual(outcomeOf({ error: 'unknown_transfer' }), { state: 'failed', error: 'network' });
  assert.equal(formatSize(512), '512 B');
  assert.equal(formatSize(2048), '2 KB');
  assert.equal(formatSize(5 * 1024 * 1024), '5.0 MB');
  assert.equal(formatSize(2147483648), '2.00 GB');
});

test('上传请求收到回应后的结局', () => {
  assert.deepEqual(sendOutcome(toReply(200, { result: 'saved' })), { state: 'done' });
  assert.deepEqual(sendOutcome(toReply(503, { error: 'busy' })), { state: 'busy' });
  assert.deepEqual(sendOutcome(toReply(409, { error: 'cancelled' })), { state: 'removed' });
  assert.deepEqual(sendOutcome(toReply(507, { error: 'disk_full' })), { state: 'failed', error: 'disk_full' });
  assert.deepEqual(sendOutcome(toReply(415, { error: 'unsupported_type' })), { state: 'skipped', error: 'unsupported_type' });
  // 浏览器用同一个编号自动重发时得到 bad_request：不能直接判失败，要按编号问电脑端
  assert.equal(sendOutcome(toReply(400, { error: 'bad_request' })), null);
});

// 电脑端依次给出 replies，记下取消了几次、有没有显示「正在确认结果」
async function lookUp(allSent, replies, { cancelReply = { state: 'cancelled' }, stopped = () => false } = {}) {
  const calls = { queries: 0, cancels: 0, confirming: 0 };
  const outcome = await lookUpOutcome({
    allSent,
    query: async () => {
      assert.ok(calls.queries < replies.length, '查询次数超出预期');
      return replies[calls.queries++];
    },
    cancel: async () => (calls.cancels++, cancelReply),
    confirming: () => calls.confirming++,
    wait: async () => {},
    stopped,
  });
  return { outcome, ...calls };
}

const active = { state: 'active' };
const offline = { error: 'network' };

test('内容已经发完时不取消，一直查到电脑端有结果', async () => {
  assert.deepEqual(await lookUp(true, [active, active, { state: 'done' }]),
    { outcome: { state: 'done' }, queries: 3, cancels: 0, confirming: 1 });
  assert.deepEqual(await lookUp(true, [active, { state: 'failed', error: 'folder_switched' }]),
    { outcome: { state: 'failed', error: 'folder_switched' }, queries: 2, cancels: 0, confirming: 1 });
});

test('内容已经发完时，连不上电脑端不算结果', async () => {
  assert.deepEqual(await lookUp(true, [offline, active, offline, { state: 'done' }]),
    { outcome: { state: 'done' }, queries: 4, cancels: 0, confirming: 1 });
});

test('内容已经发完且马上查到结果时，直接按结果处理', async () => {
  assert.deepEqual(await lookUp(true, [{ state: 'done' }]),
    { outcome: { state: 'done' }, queries: 1, cancels: 0, confirming: 0 });
});

test('内容没发完时，电脑端还在等就取消', async () => {
  assert.deepEqual(await lookUp(false, [active]),
    { outcome: { state: 'failed', error: 'network' }, queries: 1, cancels: 1, confirming: 0 });
  assert.deepEqual(await lookUp(false, [active], { cancelReply: { state: 'done' } }),
    { outcome: { state: 'done' }, queries: 1, cancels: 1, confirming: 0 });
  assert.deepEqual(await lookUp(false, [offline]),
    { outcome: { state: 'failed', error: 'network' }, queries: 1, cancels: 0, confirming: 0 });
});

test('用户点了取消后不再查，也不改成「正在确认结果」', async () => {
  const early = await lookUp(true, [active], { stopped: () => true });
  assert.equal(early.queries, 1);
  assert.equal(early.confirming, 0);
  let asked = 0;
  const later = await lookUp(true, [active, active], { stopped: () => ++asked > 2 });
  assert.equal(later.queries, 2);
  assert.equal(later.cancels, 0);
});

test('状态码 0 是没收到回应，上传要按编号问电脑端', () => {
  // Firefox 断开连接时可能触发 load，状态码 0、正文为空
  assert.deepEqual(toReply(0, null), { error: 'network' });
  assert.equal(sendOutcome(toReply(0, null)), null);
});

// TC-750-166 的七种情况（设计 v1.3.1）
const uaData = (platform, brand = 'Google Chrome', mobile = false) =>
  ({ platform, mobile, brands: [{ brand: 'Chromium' }, { brand }, { brand: 'Not)A;Brand' }] });
const direct = (userAgentData, finePointer = true, hasPicker = true) =>
  isDirectStore({ hasPicker, userAgentData, finePointer });

test('① 电脑 Chrome、Edge 在 Windows、macOS、Chrome OS 上直接存入', () => {
  for (const platform of ['Windows', 'macOS', 'Chrome OS']) {
    for (const brand of ['Google Chrome', 'Microsoft Edge']) {
      assert.equal(direct(uaData(platform, brand)), true, `${brand} ${platform}`);
      // 触摸屏电脑也算
      assert.equal(direct(uaData(platform, brand), false), true, `${brand} ${platform} 触摸`);
    }
  }
});

test('② Linux 上用鼠标的 Chrome、Edge 直接存入', () => {
  assert.equal(direct(uaData('Linux')), true);
  assert.equal(direct(uaData('Linux', 'Microsoft Edge')), true);
});

test('③～⑦ 其他情况由浏览器自己下载', () => {
  assert.equal(direct(uaData('Linux'), false), false, '③ Linux 触摸');
  assert.equal(direct(uaData('Android'), false), false, '④ Android');
  assert.equal(direct(uaData('Android'), true), false, '④ Android 接鼠标');
  assert.equal(direct(uaData('Windows', 'Google Chrome', true)), false, '⑤ mobile');
  assert.equal(direct(uaData('Windows', 'Quark')), false, '⑥ 没有 Chrome、Edge');
  assert.equal(direct(undefined), false, '⑦ 没有 userAgentData');
  assert.equal(direct(uaData('Windows'), true, false), false, '⑦ 没有 showDirectoryPicker');
});

test('按扩展名认音频文件', () => {
  for (const name of ['a.mp3', 'a.M4A', 'b.flac', 'c.alac']) assert.equal(isAudioName(name), true, name);
  for (const name of ['a.lrc', 'a.jpg', 'mp3', 'a.mp3.part', 'a.mp3.crswap']) assert.equal(isAudioName(name), false, name);
});

test('本地没有同样大小的文件就是未下载，有的才要算哈希', () => {
  const songs = [{ id: 'a', size: 1 }, { id: 'b', size: 2 }, { id: 'c', size: 3 }];
  const files = [{ path: 'x.mp3', size: 2 }, { path: '子/y.mp3', size: 2 }, { path: 'z.mp3', size: 9 }];

  const { missing, candidates } = groupBySize(songs, files);

  assert.deepEqual(missing.map((s) => s.id), ['a', 'c']);
  assert.deepEqual(candidates.map((c) => [c.song.id, c.files.map((f) => f.path)]), [['b', ['x.mp3', '子/y.mp3']]]);
});

test('问电脑端哈希时一批最多 20 首，总大小也有上限', () => {
  const small = Array.from({ length: 45 }, () => ({ size: 1 }));
  assert.deepEqual(batches(small, (s) => s.size).map((b) => b.length), [20, 20, 5]);
  const big = [600, 600, 600, 2000, 10].map((mb) => ({ size: mb * 1024 * 1024 }));
  // 单首超过上限的自己一批
  assert.deepEqual(batches(big, (s) => s.size).map((b) => b.length), [1, 1, 1, 1, 1]);
  assert.deepEqual(batches([], (s) => s.size), []);
});

test('歌曲状态文字', () => {
  assert.equal(songText({ state: null }), '');
  assert.equal(songText({ state: 'comparing' }), '比对中');
  assert.equal(songText({ state: 'missing' }), '未下载');
  assert.equal(songText({ state: 'downloaded' }), '已下载');
  assert.equal(songText({ state: 'gone' }), '电脑上已经没有这个文件，请刷新列表');
});

test('认出夸克', () => {
  assert.equal(isQuark('Mozilla/5.0 (Linux; U; Android 14) Chrome/144.0 Quark/10.24.0.1215 Mobile Safari/537.36'), true);
  assert.equal(isQuark('Mozilla/5.0 (Windows NT 10.0; rv:162.0) Gecko/20100101 Firefox/162.0'), false);
});

test('自带下载的状态文字', () => {
  assert.equal(downloadText(undefined, false), '未下载');
  assert.equal(downloadText(undefined, true), '下载过');
  assert.equal(downloadText({ state: 'waiting' }, false), '等待');
  assert.equal(downloadText({ state: 'confirming' }, false), '等待浏览器确认');
  assert.equal(downloadText({ state: 'sending', sent: 333, total: 1000 }, false), '传输中 33%');
  assert.equal(downloadText({ state: 'sent' }, true), '电脑已发完，请在浏览器的下载列表确认');
  assert.equal(downloadText({ state: 'failed', error: 'not_confirmed' }, false),
    '失败：没有开始下载。可能没有在浏览器里点确认，或点了取消。请重试');
  assert.equal(downloadText({ state: 'failed', error: 'interrupted' }, false),
    '失败：没有发完。可能是取消、断网或手机空间不足。浏览器如果自己续上，这里会更新');
  assert.equal(downloadText({ state: 'failed', error: 'file_missing' }, false),
    '失败：电脑上已经没有这个文件，请刷新列表');
  // 不能写成「已下载」或「已保存」
  assert.doesNotMatch(downloadText({ state: 'sent' }, true), /已下载|已保存/);
});

test('按电脑端的状态更新下载', () => {
  const item = { state: 'confirming' };
  assert.deepEqual(downloadOutcome(item, { state: 'waiting', sent: 0, total: 9 }), { state: 'confirming', sent: 0, total: 9 });
  assert.deepEqual(downloadOutcome(item, { state: 'active', sent: 3, total: 9 }), { state: 'sending', sent: 3, total: 9 });
  assert.deepEqual(downloadOutcome(item, { state: 'stalled', reason: 'not_confirmed', sent: 0, total: 9 }),
    { state: 'failed', error: 'not_confirmed', sent: 0, total: 9 });
  assert.deepEqual(downloadOutcome(item, { state: 'done', sent: 9, total: 9, sha256: null }),
    { state: 'sent', sha256: null, sent: 9, total: 9 });
  assert.deepEqual(downloadOutcome(item, { state: 'failed', error: 'folder_switched', sent: 3, total: 9 }),
    { state: 'failed', error: 'folder_switched', sent: 3, total: 9 });
  assert.equal(downloadOutcome(item, { state: 'failed', sent: 3, total: 9 }).error, 'interrupted');
  assert.equal(downloadOutcome(item, { state: 'cancelled' }), null);
});

test('失败后又续完：改为传输中，再改为电脑已发完', () => {
  const failed = { state: 'failed', error: 'not_confirmed' };
  assert.equal(downloadOutcome(failed, { state: 'active', sent: 1, total: 9 }).state, 'sending');
  assert.equal(downloadOutcome(failed, { state: 'done', sent: 9, total: 9 }).state, 'sent');
});

test('电脑端查不到了：失败的保持失败，没有结果的恢复为点下载之前', () => {
  assert.deepEqual(downloadOutcome({ state: 'failed', error: 'interrupted' }, { state: 'unknown' }),
    { state: 'failed', error: 'interrupted' });
  assert.equal(downloadOutcome({ state: 'confirming' }, { state: 'unknown' }), null);
  assert.deepEqual(downloadOutcome({ state: 'sent' }, { state: 'unknown' }), { state: 'sent' });
});

test('还没结果的下载不能再点下载', () => {
  for (const state of ['waiting', 'confirming', 'sending']) assert.equal(downloadBusy({ state }), true, state);
  for (const item of [undefined, { state: 'sent' }, { state: 'failed' }]) assert.equal(downloadBusy(item), false);
});

test('全选默认不选下载过的和正在下载的', () => {
  const songs = [{ id: 'a' }, { id: 'b' }, { id: 'c' }, { id: 'd' }];
  const items = new Map([['c', { state: 'sending' }], ['d', { state: 'failed' }]]);
  assert.deepEqual(selectAll(songs, new Set(['b']), items), ['a', 'd']);
});

// 设计 2.4 的每个错误码都有中文原因和下一步，不把代码显示给用户（TC-750-106）
test('每个错误码都有自己的提示', () => {
  const codes = [
    'bad_code_format', 'wrong_code', 'locked', 'not_authenticated', 'unsupported_type', 'too_large', 'empty_file',
    'bad_name', 'disk_full', 'folder_unavailable', 'folder_readonly', 'folder_switched', 'file_missing', 'network',
    'not_confirmed', 'interrupted',
  ];
  for (const error of codes) {
    const text = errorText({ error, remaining: 2, retryAfterSeconds: 300 });
    assert.notEqual(text, errorText({ error: 'bad_request' }), error);
    assert.doesNotMatch(text, /[a-z]+_[a-z]+|undefined|NaN/, error);
    assert.match(text, /[\u4e00-\u9fff]/, error);
  }
});

test('直接存入的状态文字：传输中的看项目，没有项目看比对结果', () => {
  const song = { state: null };
  assert.equal(directText(undefined, song), '未下载', '没选文件夹时不会显示已下载（FR-010 第 2 条）');
  assert.equal(directText(undefined, { state: 'comparing' }), '比对中');
  assert.equal(directText(undefined, { state: 'downloaded' }), '已下载');
  assert.equal(directText(undefined, { state: 'gone' }), '电脑上已经没有这个文件，请刷新列表');
  assert.equal(directText({ state: 'waiting' }, song), '等待');
  assert.equal(directText({ state: 'comparing' }, { state: 'missing' }), '比对中');
  assert.equal(directText({ state: 'sending', sent: 1, size: 3 }, song), '传输中 33%');
  assert.equal(directText({ state: 'failed', error: 'local_space' }, song), '失败：本设备存储空间不足，请清理后重试');
  assert.equal(directText({ state: 'failed', error: 'local_write' }, song),
    '失败：无法保存到所选文件夹，请重新选择文件夹后重试');
  assert.equal(downloadBusy({ state: 'comparing' }), true);
});

test('取不重复的名字：不区分大小写和 Unicode 写法，序号加在扩展名前', () => {
  const taken = new Set(['歌.mp3', '歌 (1).mp3', 'cafe\u0301.flac'.normalize('NFC'), '没有扩展名']);
  assert.equal(uniqueName('新.mp3', taken), '新.mp3');
  assert.equal(uniqueName('歌.MP3', taken), '歌 (2).MP3');
  assert.equal(uniqueName('CAF\u00c9.flac', taken), 'CAF\u00c9 (1).flac');
  assert.equal(uniqueName('没有扩展名', taken), '没有扩展名 (1)');
});

test('写本地文件出错：空间不足单独说明', () => {
  assert.equal(writeError({ name: 'QuotaExceededError' }), 'local_space');
  assert.equal(writeError({ name: 'NotAllowedError' }), 'local_write');
  assert.equal(writeError(undefined), 'local_write');
});
