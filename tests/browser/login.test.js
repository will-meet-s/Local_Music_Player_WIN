import assert from 'node:assert/strict';
import { after, test } from 'node:test';
import { closeBrowsers, connect, enterCode, openBrowser, ready, rows } from './lib/browser.js';
import { data, workspace } from './lib/files.js';
import { Api, startHost } from './lib/host.js';
import path from 'node:path';

after(closeBrowsers);

async function start(t) {
  const work = await workspace(t);
  await data.A(work.music);
  let host = await startHost(t, work);
  // 000000 要用来当错的码
  while (host.code === '000000') await host.reopen();
  return { work, host };
}

const text = (page) => page.locator('#message').textContent();
const loggedIn = (page) => page.locator('#connected').isVisible();

test('TC-750-037 输对访问码', async (t) => {
  const { host } = await start(t);
  const { page } = await connect(t, host);

  assert.deepEqual((await rows(page, 'songs')).map((r) => r.name), ['测试歌A.mp3']);
  assert.ok(await page.locator('#upload-files').isVisible());
  assert.ok(await page.locator('#songs button.download').isVisible());
  assert.ok(await page.locator('#login').isHidden());
});

test('TC-750-038 没输或输错访问码', async (t) => {
  const { host } = await start(t);
  const session = await openBrowser(t, host);
  const page = await session.open();
  const logins = [];
  page.on('request', (r) => r.url().endsWith('/api/login') && logins.push(r.postData()));

  for (const [code, message, sent] of [
    ['', '请输入 6 位数字的访问码', 0],
    ['000000', '访问码不对，还可以再试 4 次', 1],
    ['12345', '请输入 6 位数字的访问码', 1],
  ]) {
    await enterCode(page, code);
    await page.locator('#message', { hasText: message }).waitFor();
    assert.equal(await loggedIn(page), false);
    assert.ok(await page.locator('#login').isVisible());
    assert.equal(await page.locator('#songs li').count(), 0);
    assert.equal(await page.locator('#upload-files').isVisible(), false);
    // 格式不对时网页直接提示，不发请求
    assert.equal(logins.length, sent);
  }

  const api = new Api(host);
  for (let i = 0; i < 6; i++) {
    const reply = await api.post('/api/login', { code: '12345' });
    assert.deepEqual([reply.status, reply.json.error], [400, 'bad_code_format']);
  }
  assert.equal((await api.post('/api/login', { code: host.code })).status, 204);
});

test('TC-750-040 刷新或重开网页不用再输', async (t) => {
  const { work, host } = await start(t);
  const profile = path.join(work.base, 'profile');
  const first = await connect(t, host, { profile });

  await first.page.reload();
  await ready(first.page);
  assert.ok(await loggedIn(first.page));

  await first.page.close();
  const tab = await first.open();
  await ready(tab);
  assert.ok(await loggedIn(tab));

  await first.context.close();
  const second = await openBrowser(t, host, { profile });
  const page = await second.open();
  await ready(page);
  assert.ok(await loggedIn(page));
  assert.equal(await page.locator('#songs li').count(), 1);
});

test('TC-750-041 重新开启后换新码', async (t) => {
  const { host } = await start(t);
  const clients = [await connect(t, host), await connect(t, host)];
  const old = host.code;

  await host.reopen();
  // 随机碰巧相同时重做一次
  if (host.code === old) await host.reopen();
  assert.notEqual(host.code, old);

  for (const { page } of clients) {
    await page.reload();
    await page.locator('#login').waitFor();
    assert.equal(await loggedIn(page), false);
    assert.equal(await page.evaluate(async () => (await fetch('/api/songs')).status), 401);

    await enterCode(page, old);
    await page.locator('#message', { hasText: '访问码不对' }).waitFor();
    assert.equal(await loggedIn(page), false);

    await enterCode(page, host.code);
    await ready(page);
    assert.equal(await text(page), '');
  }
});
