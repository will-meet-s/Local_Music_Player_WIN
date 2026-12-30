import { test } from 'node:test';
import assert from 'node:assert/strict';
import { isAccessCode, errorText, toReply, skipReason, formatSize, uploadText, canCancel, stateForError, outcomeOf, sendOutcome, lookUpOutcome } from '../../src/MusicShare/Web/core.js';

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
