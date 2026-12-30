// 数据量大的用例：读写磁盘多，会让别的用例误判超时，由 run.js 放在最后单独跑
import assert from 'node:assert/strict';
import fs from 'node:fs/promises';
import path from 'node:path';
import { after, test } from 'node:test';
import {
  closeBrowsers, connect, enterCode, openBrowser, press, progress, ready, row, rows, status, upload, uploaded,
  watchStatus,
} from './lib/browser.js';
import { data, MB, makeFile, sha256, tree, workspace } from './lib/files.js';
import { startHost } from './lib/host.js';
import * as local from './lib/local.js';
import { Phone } from './lib/phone.js';
import { startRelay } from './lib/relay.js';
import { sleep, until } from './lib/wait.js';

after(closeBrowsers);

const sent = '电脑已发完，请在浏览器的下载列表确认';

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
  // 下载最后一首，这时还没比对到它。内容本地已经有了，所以不会再存一份
  const last = await page.locator('#songs > li[data-state=comparing] .name').last().textContent();
  await local.download(page, last);
  await local.show(page, last, local.saved);
  const at = await page.locator('#compare-progress').textContent();
  assert.ok(at, '下载时比对已经结束，这次结果不算');
  t.diagnostic(`「${last}」显示已下载时：${at}`);
  await until('全部显示已下载', async () => await page.locator('#songs > li[data-state=downloaded]').count() === count,
    { timeout: 180000, every: 250 });
  t.diagnostic(`${count} 首比对用了 ${((Date.now() - began) / 1000).toFixed(1)} 秒`);
  assert.equal((await local.names(page)).length, count);
  assert.equal(session.contents.length, 0);
  assert.deepEqual(session.errors, []);
});

// 本地要存 1 GB，临时的浏览器会话放不下，用磁盘上的浏览器数据
async function startLocal(t, songs) {
  const work = await workspace(t);
  for (const make of songs) await make(work.music);
  const host = await startHost(t, work);
  const relay = await startRelay(t);
  const session = await connect(t, host, { kind: 'chrome', relay, profile: path.join(work.base, 'profile') });
  await local.pick(session.page);
  const same = async (name) => assert.equal(await local.sha256(session.page, `${local.local}/${name}`),
    await sha256(path.join(work.music, name)), `${name} 的内容不一致`);
  return { work, relay, session, page: session.page, same };
}

test('TC-750-090、135 取消传输中的下载，再重新下载（直接存入）', async (t) => {
  const G1 = '大文件1.flac';
  const B2 = '新歌B.mp3';
  const { relay, page, same } = await startLocal(t, [data.G1, data.B2]);
  relay.downloadRate = 100e6;
  const watch = watchStatus(page, 'songs', G1, 50);
  await local.download(page, G1);
  await local.download(page, B2);
  await progress(page, 'songs', G1, 30);
  assert.equal((await row(page, 'songs', B2)).status, '等待');
  await press(page, 'songs', G1, 'cancel');
  await local.show(page, G1, local.missing, 5000);
  await local.show(page, B2, local.saved);
  await until('没有残留', async () => (await local.names(page)).length === 1);
  assert.deepEqual(await local.names(page), [B2]);
  await same(B2);
  await watch.stop();
  assert.ok(watch.texts().every((s) => !s.startsWith('失败')), JSON.stringify(watch.texts()));
  assert.equal(watch.texts().at(-1), local.missing);

  relay.downloadRate = null;
  await local.download(page, G1);
  await local.show(page, G1, local.saved, 120000);
  assert.deepEqual(await local.names(page), [G1, B2].sort());
  await same(G1);
});

test('TC-750-098 断网后恢复（上传，和直接存入）', async (t) => {
  const interrupted = '失败：传输中断，请检查网络，并确认电脑上的「网页传歌」已开启，再重试';
  const [A, G1, G2, small] = ['测试歌A.mp3', '大文件1.flac', '大文件2.flac', '下载小.mp3'];
  const { work, relay, page, same } = await startLocal(t, [(f) => makeFile(f, small, 5 * MB), data.G2]);
  const files = [await data.B(work.client), await data.G1(work.client)];
  await local.download(page, small);
  await local.show(page, small, local.saved);
  Object.assign(relay, { uploadRate: 30e6, downloadRate: 30e6 });
  await upload(page, ...files);
  await uploaded(page, A);
  // 上传前要先算 1 GB 的哈希，慢的机器上要很久。上传真正开始了再下载，断网时两个才都还在传
  await progress(page, 'uploads', G1, 10, 180000);
  await local.download(page, G2);
  await progress(page, 'songs', G2, 30);
  await progress(page, 'uploads', G1, 30);
  assert.match((await row(page, 'songs', G2)).status, /^传输中/, '断网前下载已经结束，这次结果不算');
  relay.cut();

  await status(page, 'uploads', G1, interrupted, 15000);
  await local.show(page, G2, interrupted, 15000);
  assert.equal((await row(page, 'uploads', A)).status, '已上传完成');
  assert.equal((await row(page, 'songs', small)).status, local.saved);
  await until('没有残留', async () => (await local.names(page)).length === 1);

  relay.restore();
  await until('提示消失', () => page.locator('#message').isHidden(), { timeout: 60000 });
  await sleep(12000);
  assert.equal((await row(page, 'uploads', G1)).status, interrupted);
  assert.equal((await row(page, 'songs', G2)).status, interrupted);
  assert.equal((await row(page, 'songs', small)).status, local.saved);
  assert.deepEqual(await tree(work.music), [G2, small, A].sort());

  await press(page, 'uploads', G1, 'retry');
  await press(page, 'songs', G2, 'retry');
  await uploaded(page, G1, 120000);
  await local.show(page, G2, local.saved, 120000);
  assert.deepEqual(await local.names(page), [G2, small].sort());
  await same(G2);
  assert.equal(await sha256(path.join(work.music, G1)), await sha256(files[1]));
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

test('TC-750-147 传输数超过上限', async (t) => {
  const work = await workspace(t);
  const numbers = [1, 2, 3, 4, 5];
  for (const n of numbers) {
    await makeFile(work.music, `下载${n}.flac`, 100 * MB);
    // 大小和音乐文件夹里的都不同，电脑不用先算哈希比对，上传能早点开始
    await makeFile(work.client, `上传${n}.flac`, 100 * MB + n * 1000);
  }
  const host = await startHost(t, work);
  const relay = await startRelay(t);
  // 每个要 50 秒：上传要先算哈希，开始得晚，等它们都开始时先开始的还不能传完
  Object.assign(relay, { uploadRate: 2e6, downloadRate: 2e6 });
  const pages = [];
  for (const _ of numbers) {
    const { page } = await connect(t, host, { relay, kind: 'chrome' });
    await local.pick(page);
    pages.push(page);
  }
  // 每个会话上传 1 个、直接存入 1 个
  await Promise.all(pages.flatMap((page, i) => [
    upload(page, path.join(work.client, `上传${i + 1}.flac`)),
    local.download(page, `下载${i + 1}.flac`),
  ]));

  const texts = async () => (await Promise.all(pages.flatMap((page, i) => [
    row(page, 'uploads', `上传${i + 1}.flac`), row(page, 'songs', `下载${i + 1}.flac`),
  ]))).map((r) => r?.status ?? '');
  await until('8 个在传、2 个等待', async () => {
    const now = await texts();
    return now.filter((s) => s.startsWith('传输中')).length === 8 && now.filter((s) => s === '等待').length === 2;
  }, { timeout: 45000, seen: texts });
  assert.equal((await host.command('snapshot')).activeTransfers, 8);
  Object.assign(relay, { uploadRate: null, downloadRate: null });
  await until('全部完成', async () => {
    const now = await texts();
    assert.ok(now.every((s) => !s.startsWith('失败')), JSON.stringify(now));
    return now.every((s) => s === '已上传完成' || s === local.saved);
  }, { timeout: 120000, seen: texts });
  for (const n of numbers) {
    assert.equal(await sha256(path.join(work.music, `上传${n}.flac`)), await sha256(path.join(work.client, `上传${n}.flac`)));
    assert.equal(await local.sha256(pages[n - 1], `${local.local}/下载${n}.flac`),
      await sha256(path.join(work.music, `下载${n}.flac`)));
  }
});
