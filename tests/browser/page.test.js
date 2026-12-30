// 页面显示：窄屏、带脚本的名字
import assert from 'node:assert/strict';
import path from 'node:path';
import { after, test } from 'node:test';
import {
  closeBrowsers, connect, enterCode, openBrowser, press, progress, ready, recorded, row, rows, status, upload,
  uploaded,
} from './lib/browser.js';
import { MB, makeFile, workspace } from './lib/files.js';
import { startHost } from './lib/host.js';
import { Phone } from './lib/phone.js';
import { startRelay } from './lib/relay.js';
import { sleep } from './lib/wait.js';

after(closeBrowsers);

const sent = '电脑已发完，请在浏览器的下载列表确认';

for (const viewport of [{ width: 360, height: 640 }, { width: 412, height: 915 }]) {
  test(`TC-750-108 窄屏布局 ${viewport.width}×${viewport.height}`, async (t) => {
    const work = await workspace(t);
    // 没有空格的长名字最容易撑宽页面
    const long = (first, extension) => `${(first + 'LongFileNameWithoutAnySpace'.repeat(3)).slice(0, 60)}.${extension}`;
    const chinese = (first) => `${(first + '很长的中文歌名没有空格'.repeat(6)).slice(0, 60)}.mp3`;
    work.music = path.join(work.music, `${'VeryLongFolderName'.repeat(4)}`.slice(0, 60));
    const folder = '很长的子文件夹名'.repeat(8).slice(0, 60);
    const names = { big: long('A', 'flac'), small: chinese('乙'), unconfirmed: long('C', 'mp3') };
    await makeFile(work.music, names.big, 40 * MB);
    await makeFile(work.music, path.join(folder, names.small), MB);
    await makeFile(work.music, names.unconfirmed, MB + 1);
    const host = await startHost(t, work);
    const relay = await startRelay(t);
    const session = await openBrowser(t, host, { viewport, relay });
    const page = await session.open();
    const phone = new Phone(session);

    const fits = async (what) => {
      const { content, width } = await page.evaluate(() => (
        { content: document.documentElement.scrollWidth, width: document.documentElement.clientWidth }));
      assert.ok(content <= width, `${what}：内容宽 ${content}，页面宽 ${width}`);
    };

    await fits('登录');
    await enterCode(page, '12345');
    await fits('登录提示');
    await enterCode(page, host.code);
    await ready(page);
    assert.equal(await page.evaluate(() => document.documentElement.clientWidth), viewport.width);
    await fits('列表');

    await press(page, 'songs', names.big, 'download');
    const url = await phone.next(names.big);
    await phone.probe(url);
    await status(page, 'songs', names.big, '等待浏览器确认');
    await fits('等待浏览器确认');
    const part = await phone.part(url, 20 * MB);
    await progress(page, 'songs', names.big, 40);
    await fits('下载传输中');
    await part.rest();
    await status(page, 'songs', names.big, sent);
    await fits('电脑已发完');
    await press(page, 'songs', names.small, 'download');
    await phone.save(await phone.next(names.small));
    await status(page, 'songs', names.small, sent);
    await recorded(page);
    await page.reload();
    await ready(page);
    await status(page, 'songs', names.big, '下载过');
    await fits('下载过');

    await press(page, 'songs', names.unconfirmed, 'download');
    await phone.probe(await phone.next(names.unconfirmed));
    await status(page, 'songs', names.unconfirmed, /^失败/, 75000);
    await fits('下载失败');

    relay.uploadRate = 5e6;
    const files = [long('U', 'flac'), long('S', 'txt')];
    await upload(page, await makeFile(work.client, files[0], 40 * MB), await makeFile(work.client, files[1], MB));
    await progress(page, 'uploads', files[0], 20);
    await status(page, 'uploads', files[1], /^已跳过/);
    await fits('上传传输中、已跳过');
    relay.drop();
    await status(page, 'uploads', files[0], /^失败/);
    await fits('上传失败');
  });
}

test('TC-750-141 带脚本的文件名', async (t) => {
  const work = await workspace(t);
  const host = await startHost(t, work);
  const names = ['<img src=x onerror=window.__xss=1>.mp3', '&lt;b&gt;.mp3'];
  const session = await connect(t, host, {
    init: () => {
      window.wmpFetch = async (url, options, original) => {
        if (url !== '/api/songs') return undefined;
        const reply = await (await original(url, options)).json();
        if (!reply.songs) return undefined;
        reply.songs = ['<img src=x onerror=window.__xss=1>.mp3', '&lt;b&gt;.mp3'].map((name, i) => (
          { id: String(i).repeat(32), name, size: 1000, folder: name.replace('.mp3', '') }));
        return new Response(JSON.stringify(reply), { headers: { 'Content-Type': 'application/json' } });
      };
    },
  });
  const { page } = session;
  const clean = async () => {
    await sleep(300);
    assert.equal(await page.evaluate(() => window.__xss), undefined);
    assert.equal(await page.locator('img').count(), 0);
  };

  await page.setInputFiles('#upload-files', names.map((name, i) => (
    { name, mimeType: 'audio/mpeg', buffer: Buffer.alloc(1000 + i, i + 1) })));
  for (const name of names) await uploaded(page, name);
  await clean();

  const songs = await rows(page, 'songs');
  assert.deepEqual(songs.map((r) => r.name), names);
  assert.deepEqual(songs.map((r) => r.folder), names.map((n) => n.replace('.mp3', '')));
  await clean();

  for (const name of names) {
    await press(page, 'songs', name, 'download');
    await status(page, 'songs', name, '失败：电脑上已经没有这个文件，请刷新列表');
    assert.equal((await row(page, 'songs', name)).name, name);
  }
  await clean();
  assert.deepEqual(session.errors, []);
});
