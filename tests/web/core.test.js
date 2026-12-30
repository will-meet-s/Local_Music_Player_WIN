import { test } from 'node:test';
import assert from 'node:assert/strict';
import { isAccessCode, errorText, toReply } from '../../src/MusicShare/Web/core.js';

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
