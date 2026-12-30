// 数据量大的用例：读写磁盘多，会让别的用例误判超时，由 run.js 放在最后单独跑
import assert from 'node:assert/strict';
import fs from 'node:fs/promises';
import path from 'node:path';
import { after, test } from 'node:test';
import {
  closeBrowsers, connect, enterCode, openBrowser, press, ready, row, rows, status, upload, uploaded,
} from './lib/browser.js';
import { MB, makeFile, sha256, tree, workspace } from './lib/files.js';
import { startHost } from './lib/host.js';
import { Phone } from './lib/phone.js';
import { startRelay } from './lib/relay.js';
import { sleep, until } from './lib/wait.js';

after(closeBrowsers);

const sent = '电脑已发完，请在浏览器的下载列表确认';

// 只有比对这一部分。「比对中下载一首」要等直接存入做完
test('TC-750-097 大量歌曲的比对', async (t) => {
  const work = await workspace(t);
  const count = 1000;
  const host = await startHost(t, work);
  // 临时的浏览器会话存不下 1 GB，用磁盘上的浏览器数据
  const session = await openBrowser(t, host, { kind: 'chrome', profile: path.join(work.base, 'profile') });
  const page = await session.open();
  // 两边用同样的办法生成内容：开头是编号，大小各不相同的有 100 种
  await page.evaluate(async (total) => {
    const root = await (await navigator.storage.getDirectory()).getDirectoryHandle('wmp-test', { create: true });
    for (let i = 0; i < total; i++) {
      const content = new Uint8Array(1024 * 1024 + (i % 100));
      new DataView(content.buffer).setUint32(0, i);
      const file = await (await root.getFileHandle(`本地${i}.mp3`, { create: true })).createWritable();
      await file.write(content);
      await file.close();
    }
  }, count);
  for (let i = 0; i < count; i++) {
    const content = Buffer.alloc(MB + (i % 100));
    content.writeUInt32BE(i);
    await fs.writeFile(path.join(work.music, `歌${i}.mp3`), content);
  }
  await enterCode(page, host.code);
  await ready(page);
  assert.equal(await page.locator('#songs > li').count(), count);

  const began = Date.now();
  await page.click('#pick-folder');
  await page.locator('#songs > li[data-state=comparing]').first().waitFor();
  await until('显示比对进度', async () => /^比对中 \d+\/1000$/.test(await page.locator('#compare-progress').textContent()),
    { every: 10 });
  await page.mouse.wheel(0, 3000);
  await until('页面能滚动', () => page.evaluate(() => window.scrollY > 0), { timeout: 2000, every: 20 });
  assert.ok(await page.locator('#compare-progress').textContent(), '滚动时比对已经结束，这次结果不算');
  await until('全部显示已下载', async () => await page.locator('#songs > li[data-state=downloaded]').count() === count,
    { timeout: 180000, every: 250 });
  t.diagnostic(`${count} 首比对用了 ${((Date.now() - began) / 1000).toFixed(1)} 秒`);
  assert.deepEqual(session.errors, []);
});

test('TC-750-119 3 台设备同时传', async (t) => {
  const work = await workspace(t);
  const devices = [1, 2, 3];
  const songs = [1, 2, 3, 4, 5];
  for (const d of devices) {
    for (const n of songs) {
      await makeFile(work.music, `下载${d}-${n}.flac`, 100 * MB);
      await makeFile(work.client, `上传${d}-${n}.flac`, 100 * MB);
    }
  }
  const host = await startHost(t, work);
  const bad = [];
  let pause = 0;

  await Promise.all(devices.map(async (d) => {
    const session = await connect(t, host);
    const { page } = session;
    const phone = new Phone(session);
    let running = true;
    const watch = (async () => {
      while (running) {
        const all = [...await rows(page, 'uploads'), ...await rows(page, 'songs')];
        bad.push(...all.filter((r) => /失败|跳过/.test(r.status)).map((r) => `${r.name} ${r.status}`));
        await sleep(200);
      }
    })();
    await upload(page, ...songs.map((n) => path.join(work.client, `上传${d}-${n}.flac`)));
    for (const n of songs) await press(page, 'songs', `下载${d}-${n}.flac`, 'download');
    for (const n of songs) {
      const name = `下载${d}-${n}.flac`;
      const saved = await phone.save(await phone.next(name, 120000));
      pause = Math.max(pause, saved.pause);
      assert.equal(saved.sha256, await sha256(path.join(work.music, name)));
      await status(page, 'songs', name, sent, 60000);
    }
    for (const n of songs) await uploaded(page, `上传${d}-${n}.flac`, 120000);
    running = false;
    await watch;
  }));

  t.diagnostic(`下载中途最长停了 ${pause} 毫秒`);
  assert.deepEqual(bad, [], `下载中途最长停了 ${pause} 毫秒：${bad[0]}`);
  assert.ok(host.running());
  assert.equal((await tree(work.music)).length, 30);
  for (const d of devices) {
    for (const n of songs) {
      const name = `上传${d}-${n}.flac`;
      assert.equal(await sha256(path.join(work.music, name)), await sha256(path.join(work.client, name)));
    }
  }
});

// 只有上传：10 个会话各传 1 个。直接存入的下载要等做完
test('TC-750-147 传输数超过上限（上传）', async (t) => {
  const work = await workspace(t);
  const host = await startHost(t, work);
  const relay = await startRelay(t);
  relay.uploadRate = 10e6;
  const names = Array.from({ length: 10 }, (_, i) => `同时${i}.flac`);
  const pages = [];
  for (const name of names) {
    await makeFile(work.client, name, 100 * MB);
    pages.push((await connect(t, host, { relay })).page);
  }
  await Promise.all(pages.map((page, i) => upload(page, path.join(work.client, names[i]))));

  const texts = () => Promise.all(pages.map(async (page, i) => (await row(page, 'uploads', names[i]))?.status ?? ''));
  await until('8 个在传、2 个等待', async () => {
    const now = await texts();
    return now.filter((s) => s.startsWith('传输中')).length === 8 && now.filter((s) => s === '等待').length === 2;
  }, { seen: texts });
  assert.equal((await host.command('snapshot')).activeTransfers, 8);
  await until('全部完成', async () => {
    const now = await texts();
    assert.ok(now.every((s) => !s.startsWith('失败')), JSON.stringify(now));
    return now.every((s) => s === '已上传完成');
  }, { timeout: 120000, seen: texts });
  for (const name of names) assert.equal(await sha256(path.join(work.music, name)), await sha256(path.join(work.client, name)));
});
