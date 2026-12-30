// 直接存进所选的本地文件夹（电脑 Chrome、Edge）。本地文件夹由浏览器的私有存储代替（lib/local.js）
import assert from 'node:assert/strict';
import fs from 'node:fs/promises';
import path from 'node:path';
import { after, test } from 'node:test';
import {
  check, closeBrowsers, connect, openBrowser, press, progress, ready, row, rows, watchStatus,
} from './lib/browser.js';
import { data, formats, MB, makeFile, rename, sha256, workspace } from './lib/files.js';
import { startHost } from './lib/host.js';
import {
  choose, compared, download, files, flip, local, missing, names, pick, put, recompare, remove, saved,
  sha256 as localSha, show,
} from './lib/local.js';
import { startRelay } from './lib/relay.js';
import { sleep, until } from './lib/wait.js';

after(closeBrowsers);

const A = '测试歌A.mp3';
const B2 = '新歌B.mp3';
const D = '新歌D.flac';
const interrupted = '失败：传输中断，请检查网络，并确认电脑上的「网页传歌」已开启，再重试';

// 网页都经过转发程序，要限速时设 relay.downloadRate
async function start(t, songs, { profile = false } = {}) {
  const work = await workspace(t);
  for (const make of songs) await make(work.music);
  const host = await startHost(t, work);
  const relay = await startRelay(t);
  const options = { kind: 'chrome', relay, profile: profile ? path.join(work.base, 'profile') : undefined };
  const session = await connect(t, host, options);
  // 本地的这个文件和电脑上的内容一致
  const same = async (name, as = name, folder = local) => assert.equal(
    await localSha(session.page, `${folder}/${as}`), await sha256(path.join(work.music, name)), `${as} 的内容不一致`);
  return { work, host, relay, options, session, page: session.page, same };
}

const song = (n, size = 3 * MB) => (folder) => makeFile(folder, `歌${n}.mp3`, size + n);
const text = async (page, name) => (await row(page, 'songs', name)).status;

async function downloadSelected(page, ...wanted) {
  for (const name of wanted) await check(page, name);
  await page.click('#download-selected');
}

test('TC-750-077 没选文件夹时点下载', async (t) => {
  const { session, page, same } = await start(t, [data.A]);
  assert.equal(await text(page, A), missing);
  assert.equal(await page.evaluate(() => window.wmpPicked), 0);

  await choose(page, null);
  await download(page, A);
  await until('先要求选文件夹', () => page.evaluate(() => window.wmpPicked === 1));
  await sleep(1000);
  assert.equal(await text(page, A), missing);
  assert.equal(session.contents.length, 0);

  await choose(page, local);
  await download(page, A);
  await show(page, A, saved);
  assert.equal(await page.evaluate(() => window.wmpPicked), 2);
  assert.deepEqual(await names(page), [A]);
  await same(A);
});

test('TC-750-078 下载单首和多首', async (t) => {
  // 大小各不相同：同样大的要先比对，中间会多一个「比对中」
  const nine = formats.map((format, i) => (folder) => makeFile(folder, `fmt.${format}`, 3 * MB + i));
  const { relay, page, same } = await start(t, [data.A, ...nine]);
  await pick(page);
  relay.downloadRate = 5e6;

  // 依次为等待、传输中（带进度）、已下载。排在最前面的「等待」一闪而过，不一定能看到
  function inOrder(watch, queued) {
    const texts = watch.texts();
    const percents = texts.map((s) => /^传输中 (\d+)%$/.exec(s)).filter(Boolean).map((m) => Number(m[1]));
    assert.ok(percents.some((p) => p > 0 && p < 100), JSON.stringify(texts));
    assert.deepEqual(percents, percents.toSorted((a, b) => a - b));
    const steps = texts.map((s) => s.replace(/ \d+%$/, '')).filter((s, i, all) => s !== all[i - 1]);
    const expected = [missing, '等待', '传输中', saved];
    if (!queued && !steps.includes('等待')) expected.splice(1, 1);
    assert.deepEqual(steps, expected);
  }

  const single = watchStatus(page, 'songs', A, 20);
  await download(page, A);
  await show(page, A, saved);
  await single.stop();
  inOrder(single, false);

  const all = (await rows(page, 'songs')).map((r) => r.name).filter((n) => n !== A);
  assert.equal(all.length, 9);
  for (const name of all) await check(page, name);
  const watches = all.map((name) => watchStatus(page, 'songs', name, 50));
  await page.click('#download-selected');
  for (const name of all) await show(page, name, saved);
  for (const [i, watch] of watches.entries()) {
    await watch.stop();
    inOrder(watch, i > 0);
  }

  assert.deepEqual(await names(page), [A, ...all].sort());
  for (const name of [A, ...all]) await same(name);
});

test('TC-750-081 显示和更换本地文件夹', async (t) => {
  const { work, page, same } = await start(t, [data.A]);
  await put(page, path.join(work.music, A), `甲/${A}`);
  const before = await files(page, '甲');
  await pick(page, '甲');
  await show(page, A, saved);

  await pick(page, '乙');
  assert.equal(await text(page, A), missing);
  await download(page, A);
  await show(page, A, saved);
  assert.deepEqual(await names(page, '乙'), [A]);
  await same(A, A, '乙');
  assert.deepEqual(await files(page, '甲'), before);
});

test('TC-750-082 同一次访问不重复要求选择', async (t) => {
  const { host, options, session, page } = await start(t, [data.A, data.B2, data.D], { profile: true });
  await pick(page);
  for (const name of [A, B2]) {
    await download(page, name);
    await show(page, name, saved);
  }
  assert.equal(await page.evaluate(() => window.wmpPicked), 1);

  await session.context.close();
  const again = await openBrowser(t, host, options);
  const second = await again.open();
  await ready(second);
  await until('沿用上次的文件夹', async () => await second.locator('#local-name').textContent() === local);
  await compared(second);
  for (const name of [A, B2]) assert.equal(await text(second, name), saved);
  await download(second, D);
  await show(second, D, saved);
  assert.equal(await second.evaluate(() => window.wmpPicked), 0);
  assert.deepEqual(await names(second), [A, B2, D].sort());
});

test('TC-750-083 本地已有的歌显示已下载', async (t) => {
  const { work, session, page, same } = await start(t, [data.A, data.D, data.B2, (f) => data.fmt(f, 'mp3')]);
  await put(page, path.join(work.music, A));
  await put(page, path.join(work.music, D), `${local}/改名A2.mp3`);
  await put(page, path.join(work.music, 'fmt.mp3'), `${local}/子/fmt.mp3`);

  // 拖住电脑的哈希，看没比对完时的样子
  await page.evaluate(() => {
    window.wmpFetch = async (url, options, original) => {
      if (url !== '/api/songs/hashes') return undefined;
      while (!window.wmpHashesGo) await new Promise((resolve) => setTimeout(resolve, 50));
      return original(url, options);
    };
  });
  await page.click('#pick-folder');
  await until('显示比对进度', async () => /^比对中 0\/3$/.test(await page.locator('#compare-progress').textContent()));
  for (const name of [A, D, 'fmt.mp3']) assert.equal(await text(page, name), '比对中');
  assert.equal(await text(page, B2), missing);
  assert.ok(await page.locator('#select-all').isDisabled());
  await page.evaluate(() => { window.wmpHashesGo = true; });
  await compared(page);

  for (const name of [A, D, 'fmt.mp3']) assert.equal(await text(page, name), saved);
  assert.equal(await text(page, B2), missing);
  await page.click('#select-all');
  assert.deepEqual((await rows(page, 'songs')).filter((r) => r.checked).map((r) => r.name), [B2]);
  await page.click('#download-selected');
  await show(page, B2, saved);
  assert.equal(session.contents.length, 1);
  assert.deepEqual(await names(page), [A, B2, '改名A2.mp3', '子/fmt.mp3'].sort());
  await same(B2);
});

test('TC-750-084 大小相同内容不同不误判', async (t) => {
  const { work, page } = await start(t, [data.A]);
  // F-C：和 F-A 大小相同，只差 1 个字节。电脑上只有 F-C，本地只有 F-A
  const content = await fs.readFile(path.join(work.music, A));
  await fs.rename(path.join(work.music, A), path.join(work.client, A));
  content[1000] ^= 1;
  await fs.writeFile(path.join(work.music, '测试歌C.mp3'), content);
  await page.reload();
  await ready(page);
  await put(page, path.join(work.client, A));

  const watch = watchStatus(page, 'songs', '测试歌C.mp3', 10);
  await pick(page);
  await watch.stop();
  assert.equal(await text(page, '测试歌C.mp3'), missing);
  assert.ok(!watch.texts().includes(saved));
});

test('TC-750-086 本地删除后重新比对', async (t) => {
  const { page, same } = await start(t, [data.A]);
  await pick(page);
  await download(page, A);
  await show(page, A, saved);

  await remove(page, `${local}/${A}`);
  await recompare(page);
  assert.equal(await text(page, A), missing);
  await download(page, A);
  await show(page, A, saved);
  assert.deepEqual(await names(page), [A]);
  await same(A);
});

test('TC-750-087 本地同名不同内容', async (t) => {
  const { work, page, same } = await start(t, [data.A]);
  const other = await data.B(work.client);
  await put(page, other);
  const before = await files(page);
  await pick(page);
  assert.equal(await text(page, A), missing);

  await download(page, A);
  await show(page, A, saved);
  const now = await files(page);
  assert.deepEqual(Object.keys(now).sort(), ['测试歌A (1).mp3', A]);
  await same(A, '测试歌A (1).mp3');
  assert.equal(now[A], before[A]);
  assert.equal(await localSha(page, `${local}/${A}`), await sha256(other));
});

test('TC-750-103 三类失败原因能分清', async (t) => {
  const { work, host, relay, page } = await start(t, [data.A, data.B2, data.D]);
  await pick(page);
  const failedWith = async (name, reason) => {
    await show(page, name, reason);
    assert.ok((await row(page, 'songs', name)).buttons.includes('重试'));
  };

  // ① 电脑上的文件已删
  await fs.rm(path.join(work.music, A));
  await download(page, A);
  await failedWith(A, '失败：电脑上已经没有这个文件，请刷新列表');

  // ② 音乐文件夹不可用
  const away = `${work.music}-改名`;
  await rename(work.music, away);
  try {
    await download(page, B2);
    await failedWith(B2, '失败：音乐文件夹不可用，请在电脑上重新接好硬盘或另选文件夹，再重试');
  } finally {
    await rename(away, work.music);
  }
  // 网页发现文件夹恢复后会重新取列表
  await until('音乐文件夹恢复', async () => (await host.command('snapshot')).folderAvailable !== false &&
    await page.locator('#message').isHidden() && (await row(page, 'songs', D))?.buttons.includes('下载'),
  { timeout: 30000, every: 500 });
  await compared(page);

  // ③ 传输中关闭功能
  relay.downloadRate = 5e6;
  await download(page, D);
  await progress(page, 'songs', D, 20);
  await host.command('stop');
  await failedWith(D, interrupted);
  await until('临时文件已删', async () => (await names(page)).length === 0);
});

test('TC-750-138 内容变了但大小不变', async (t) => {
  // 用磁盘上的浏览器数据：临时会话里，改写下载来的文件不会更新修改时间，和真的文件夹不一样
  const { page, same } = await start(t, [data.A], { profile: true });
  await pick(page);
  await download(page, A);
  await show(page, A, saved);
  await recompare(page);
  assert.equal(await text(page, A), saved);

  const before = (await files(page))[A];
  await flip(page, `${local}/${A}`);
  const changed = (await files(page))[A];
  assert.notEqual(changed, before, '修改时间没有更新，这次结果不算');
  const content = await localSha(page, `${local}/${A}`);
  await recompare(page);
  assert.equal(await text(page, A), missing);

  await download(page, A);
  await show(page, A, saved);
  assert.deepEqual(await names(page), ['测试歌A (1).mp3', A]);
  await same(A, '测试歌A (1).mp3');
  assert.equal((await files(page))[A], changed);
  assert.equal(await localSha(page, `${local}/${A}`), content);
});

test('TC-750-146 电脑上有两首内容相同的歌', async (t) => {
  const { work, page } = await start(t, [(f) => makeFile(f, '同1.mp3', 3 * MB)]);
  await fs.mkdir(path.join(work.music, '子'));
  await fs.copyFile(path.join(work.music, '同1.mp3'), path.join(work.music, '子', '同2.mp3'));
  await page.reload();
  await ready(page);
  await pick(page);
  await page.click('#select-all');
  await page.click('#download-selected');
  await show(page, '同1.mp3', saved);
  await show(page, '同2.mp3', saved);

  const found = await names(page);
  assert.equal(found.length, 1, JSON.stringify(found));
  assert.equal(await localSha(page, `${local}/${found[0]}`), await sha256(path.join(work.music, '同1.mp3')));
});

test('TC-750-132 取消等待中的下载（直接存入）', async (t) => {
  const { relay, page, same } = await start(t, [1, 2, 3, 4].map((n) => song(n)));
  await pick(page);
  relay.downloadRate = 3e6;
  await downloadSelected(page, '歌1.mp3', '歌2.mp3', '歌3.mp3', '歌4.mp3');
  await progress(page, 'songs', '歌1.mp3', 10);
  assert.equal(await text(page, '歌3.mp3'), '等待');
  await press(page, 'songs', '歌3.mp3', 'cancel');
  await show(page, '歌3.mp3', missing, 2000);

  for (const n of [1, 2, 4]) {
    await show(page, `歌${n}.mp3`, saved);
    await same(`歌${n}.mp3`);
  }
  assert.equal(await text(page, '歌3.mp3'), missing);
  assert.deepEqual(await names(page), ['歌1.mp3', '歌2.mp3', '歌4.mp3']);
  assert.equal(await page.getByRole('button', { name: '全部取消' }).count(), 0);
});

test('TC-750-099、133 只重试失败的，不含已取消的（直接存入）', async (t) => {
  const all = [1, 2, 3, 4, 5].map((n) => `歌${n}.mp3`);
  const { relay, session, page, same } = await start(t, [1, 2, 3, 4, 5].map((n) => song(n, 10 * MB)));
  await pick(page);
  relay.downloadRate = 10e6;
  await downloadSelected(page, ...all);
  // 第 2、4 个传到一半时断开，第 5 个取消
  for (const name of ['歌2.mp3', '歌4.mp3']) {
    await progress(page, 'songs', name, 20);
    relay.drop();
    await show(page, name, interrupted);
  }
  await progress(page, 'songs', '歌5.mp3', 10);
  await press(page, 'songs', '歌5.mp3', 'cancel');
  await show(page, '歌5.mp3', missing, 2000);
  assert.deepEqual((await rows(page, 'songs')).map((r) => r.status), [saved, interrupted, saved, interrupted, missing]);
  await until('临时文件已删', async () => (await names(page)).length === 2);

  relay.downloadRate = null;
  const first = session.contents.slice();
  session.contents.length = 0;
  await page.click('#retry-downloads');
  await show(page, '歌2.mp3', saved);
  await show(page, '歌4.mp3', saved);
  await sleep(2000);
  // 第一次按 1～5 的顺序取，重试的是其中第 2、4 个
  assert.equal(first.length, 5);
  assert.deepEqual(session.contents, [first[1], first[3]]);
  assert.equal(await text(page, '歌5.mp3'), missing);
  assert.deepEqual(await names(page), all.slice(0, 4));
  for (const name of all.slice(0, 4)) await same(name);
});

test('TC-750-134 快存完时取消（直接存入）', async (t) => {
  const { page, same } = await start(t, [data.B2]);
  await pick(page);
  // 让 close()、move() 停住，等放行
  await page.evaluate(() => {
    window.wmpPaused = null;
    for (const [prototype, name] of [[FileSystemWritableFileStream.prototype, 'close'], [FileSystemFileHandle.prototype, 'move']]) {
      const original = prototype[name];
      prototype[name] = async function (...args) {
        if (window.wmpPause === name) {
          await new Promise((resolve) => { window.wmpPaused = { name, go: resolve }; });
        }
        return original.apply(this, args);
      };
    }
  });
  const pauseAt = async (name) => {
    await page.evaluate((value) => { window.wmpPause = value; window.wmpPaused = null; }, name);
    await download(page, B2);
    await until(`停在 ${name}()`, () => page.evaluate((value) => window.wmpPaused?.name === value, name));
  };
  const go = () => page.evaluate(() => window.wmpPaused.go());

  // 第 2 步：写完、改名前取消
  await pauseAt('close');
  await press(page, 'songs', B2, 'cancel');
  await show(page, B2, missing, 5000);
  await go();
  await until('没有残留', async () => (await names(page)).length === 0);
  await sleep(1000);
  assert.deepEqual(await names(page), []);
  assert.equal(await text(page, B2), missing);

  // 第 3 步：改名中不能取消
  await pauseAt('move');
  const item = await row(page, 'songs', B2);
  assert.match(item.status, /^传输中/);
  assert.ok(!item.buttons.includes('取消'), JSON.stringify(item));
  await page.locator('#songs button.cancel').evaluate((button) => button.click());
  await sleep(500);
  assert.match(await text(page, B2), /^传输中/);
  await go();
  await show(page, B2, saved);
  assert.deepEqual(await names(page), [B2]);
  await same(B2);
});
