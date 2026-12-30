// 「下载过」记录（FR-018）
import assert from 'node:assert/strict';
import fs from 'node:fs/promises';
import path from 'node:path';
import { after, test } from 'node:test';
import {
  check, closeBrowsers, connect, enterCode, openBrowser, press, progress, ready, recorded, row, rows, status, upload,
  uploaded,
} from './lib/browser.js';
import { data, GB, MB, makeFile, workspace } from './lib/files.js';
import { startHost } from './lib/host.js';
import { Phone } from './lib/phone.js';
import { sleep, until } from './lib/wait.js';

after(closeBrowsers);

const A = '测试歌A.mp3';
const B2 = '新歌B.mp3';
const D = '新歌D.flac';
const G1 = '大文件1.flac';
const sent = '电脑已发完，请在浏览器的下载列表确认';
const failed = /^失败：/;

async function start(t, songs, options) {
  const work = await workspace(t);
  for (const make of songs) await make(work.music);
  const host = await startHost(t, work);
  const session = await connect(t, host, options?.profile ? { profile: path.join(work.base, 'profile') } : options);
  return { work, host, session, page: session.page, phone: new Phone(session) };
}

const show = (page, name, text, timeout) => status(page, 'songs', name, text, timeout);
const download = (page, name) => press(page, 'songs', name, 'download');

async function save(page, phone, name) {
  await download(page, name);
  await phone.save(await phone.next(name));
  await show(page, name, sent);
  await recorded(page);
}

async function reload(page) {
  await page.reload();
  await ready(page);
}

test('TC-750-176 什么时候记', async (t) => {
  const { host, work, session, page, phone } = await start(t, [data.A, data.B2, data.G1], { profile: true });
  await save(page, phone, A);
  await download(page, B2);
  await phone.probe(await phone.next(B2));
  await show(page, B2, failed, 75000);
  await download(page, G1);
  const big = await phone.next(G1);
  await phone.probe(big);
  (await phone.part(big, GB / 2)).stop();
  await show(page, G1, failed, 20000);

  await session.context.close();
  const again = await openBrowser(t, host, { profile: path.join(work.base, 'profile') });
  const second = await again.open();
  await ready(second);
  await show(second, A, '下载过');
  for (const name of [B2, G1]) {
    await show(second, name, failed, 10000);
    assert.ok((await row(second, 'songs', name)).buttons.includes('重试'));
  }

  // 重启宿主程序。网址不变，浏览器数据才认得
  const restarted = await host.restart();
  assert.equal(restarted.url, host.url, '端口被别的程序占用，网址变了，这次结果不算');
  await second.reload();
  await second.locator('#login').waitFor();
  await enterCode(second, restarted.code);
  await ready(second);
  await show(second, A, '下载过');
  await show(second, B2, '未下载');
  await show(second, G1, '未下载');
});

test('TC-750-177 按内容识别', async (t) => {
  const { work, page, phone } = await start(t, [data.A, data.D]);
  const inMusic = (name) => path.join(work.music, name);
  await save(page, phone, A);
  await save(page, phone, D);

  await fs.copyFile(inMusic(A), inMusic('改名A.mp3'));
  // F-C：和 F-A 大小相同，只差 1 个字节
  const content = await fs.readFile(inMusic(A));
  content[1000] ^= 1;
  await fs.writeFile(inMusic('测试歌C.mp3'), content);
  await fs.rename(inMusic(A), inMusic('新名字.mp3'));
  const other = await fs.readFile(inMusic(D));
  other[1000] ^= 1;
  await fs.writeFile(inMusic(D), other);

  await reload(page);
  await show(page, '新名字.mp3', '下载过');
  await show(page, '改名A.mp3', '下载过');
  await show(page, D, '未下载');
  await show(page, '测试歌C.mp3', '未下载');
});

test('TC-750-178 全选不含下载过的', async (t) => {
  const make = (n) => (folder) => makeFile(folder, `歌${n}.mp3`, 300000 + n * 1000);
  const { session, page, phone } = await start(t, [1, 2, 3, 4, 5].map(make));
  await save(page, phone, '歌1.mp3');
  await save(page, phone, '歌2.mp3');

  // 核对没完成时：拖住电脑的哈希回应
  await session.context.addInitScript(() => {
    window.wmpFetch = async (url, options, original) => {
      if (url !== '/api/songs/hashes' || window.wmpHashesGo) return undefined;
      while (!window.wmpHashesGo) await new Promise((resolve) => setTimeout(resolve, 50));
      return original(url, options);
    };
  });
  await page.reload();
  const all = page.locator('#select-all');
  await until('显示核对进度', async () => /^正在核对 \d+\/2$/.test(await all.textContent()));
  assert.ok(await all.isDisabled());
  await page.evaluate(() => { window.wmpHashesGo = true; });
  await ready(page);

  await all.click();
  const checked = (await rows(page, 'songs')).filter((r) => r.checked).map((r) => r.name);
  assert.deepEqual(checked, ['歌3.mp3', '歌4.mp3', '歌5.mp3']);
  await page.click('#download-selected');
  for (const name of checked) {
    await phone.save(await phone.next(name));
    await show(page, name, sent);
  }
  assert.equal(session.downloads.length, 5);

  await check(page, '歌1.mp3');
  await page.click('#download-selected');
  await phone.save(await phone.next('歌1.mp3'));
  await show(page, '歌1.mp3', sent);
  await download(page, '歌2.mp3');
  await phone.save(await phone.next('歌2.mp3'));
  await show(page, '歌2.mp3', sent);
});

test('TC-750-179 说明和换浏览器', async (t) => {
  const { work, host, page, phone } = await start(t, [data.A]);
  const notes = await page.locator('#own-download').innerText();
  assert.match(notes, /手机上删了歌不会更新/);
  assert.match(notes, /电脑地址变化、清除浏览器数据、无痕模式或换浏览器后，会全部显示「未下载」/);
  await save(page, phone, A);
  await reload(page);
  await show(page, A, '下载过');

  const other = await connect(t, host);
  await show(other.page, A, '未下载');

  await upload(page, await data.B2(work.client));
  await uploaded(page, B2);
  await reload(page);
  await show(page, B2, '未下载');
  assert.equal(await page.getByRole('button', { name: /清除|清空/ }).count(), 0);
});

test('TC-750-180 地址变化后', async (t) => {
  const { host, session, page, phone } = await start(t, [data.A]);
  await save(page, phone, A);
  const original = host.url;

  const change = async (address) => {
    await host.command(`addresses ${address}/8`);
    const state = await until('地址更新', async () => {
      const now = await host.command('snapshot');
      return now.addresses.some((a) => a.url.includes(`//${address}:`)) && now;
    });
    host.url = state.addresses[0].url.replace(/\/$/, '');
  };

  await change('127.0.0.5');
  const second = await session.open();
  await enterCode(second, host.code);
  await ready(second);
  await show(second, A, '未下载');
  await save(second, phone, A);

  await change('127.0.0.1');
  assert.equal(host.url, original);
  const back = await session.open();
  if (await back.locator('#login').isVisible()) await enterCode(back, host.code);
  await ready(back);
  await show(back, A, '下载过');
});

test('TC-750-181 网页关闭期间下载完', async (t) => {
  const { host, session, page, phone } = await start(t, [data.A, data.B2, data.D]);

  // 传输中关闭网页，脚本继续取完
  await download(page, D);
  const first = await phone.next(D);
  await phone.probe(first);
  const part = await phone.part(first, 15 * MB);
  await progress(page, 'songs', D, 40);
  await page.close();
  assert.equal(await part.rest(), 30 * MB);
  const second = await session.open();
  await ready(second);
  await show(second, D, new RegExp(`^(下载过|${sent})$`));
  await recorded(second);
  await reload(second);
  await show(second, D, '下载过');

  // 等待确认时刷新，再取完
  await download(second, A);
  const url = await phone.next(A);
  await phone.probe(url);
  await show(second, A, '等待浏览器确认');
  await reload(second);
  await show(second, A, '等待浏览器确认');
  await phone.take(url);
  await show(second, A, sent);

  // 等待确认时关闭网页，电脑上关闭再开启
  await download(second, B2);
  await phone.probe(await phone.next(B2));
  await second.close();
  await host.reopen();
  const third = await session.open();
  await enterCode(third, host.code);
  await ready(third);
  await show(third, B2, '未下载', 10000);
  await save(third, phone, B2);
});

test('TC-750-182 浏览器不能保存记录', async (t) => {
  const { session, page, phone } = await start(t, [data.A], {
    init: () => {
      IDBFactory.prototype.open = () => { throw new DOMException('不能用', 'SecurityError'); };
    },
  });
  await download(page, A);
  await phone.save(await phone.next(A));
  await show(page, A, sent);
  // 没有记录可以等。留出时间让网页拿到哈希、试着写，出错时能看到
  await sleep(1500);
  await reload(page);
  await show(page, A, '未下载');
  assert.deepEqual(session.errors, []);
  assert.ok(await page.locator('#songs-message').isHidden());
});
