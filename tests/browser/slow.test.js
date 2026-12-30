// 网速慢、内容发完以后断网（设计 v1.3.12）
import assert from 'node:assert/strict';
import fs from 'node:fs/promises';
import path from 'node:path';
import { after, describe, test } from 'node:test';
import {
  closeBrowsers, connect, press, row, rows, status, upload, uploaded, watchStatus,
} from './lib/browser.js';
import { data, tree, workspace } from './lib/files.js';
import { Api, startHost } from './lib/host.js';
import { startRelay } from './lib/relay.js';
import { sleep, until } from './lib/wait.js';

after(closeBrowsers);

const A = '测试歌A.mp3';
const B2 = '新歌B.mp3';
const D = '新歌D.flac';
const interrupted = '失败：传输中断，请检查网络，并确认电脑上的「网页传歌」已开启，再重试';

async function start(t) {
  const work = await workspace(t);
  const host = await startHost(t, work);
  const relay = await startRelay(t);
  const session = await connect(t, host, { relay });
  return { work, host, relay, session, page: session.page };
}

const uploadsOf = (session, name) => session.uploads.filter((url) => new URL(url).searchParams.get('name') === name);
const allSent = (page, name) => status(page, 'uploads', name, '传输中 100%', 60000);
const transferring = /^传输中 \d+%$/;

// 多数时间在等 60 秒的时限，同时跑
describe('网速慢和发完后断网', { concurrency: 4 }, () => {
  test('TC-750-199 内容发完后一直连不上', async (t) => {
    const { work, relay, page } = await start(t);
    relay.onUploadReply = () => relay.cut();
    await upload(page, await data.D(work.client), await data.B2(work.client));
    await until('转发程序断开', () => relay.offline);
    const began = Date.now();
    assert.deepEqual(await tree(work.music), [D]);
    const first = watchStatus(page, 'uploads', D);
    await status(page, 'uploads', D, interrupted, 80000);
    const took = Date.now() - began;
    assert.ok(took >= 58000 && took <= 75000, `${took} 毫秒后才显示失败`);
    await status(page, 'uploads', B2, interrupted, 20000);
    assert.deepEqual((await row(page, 'uploads', B2)).buttons, ['重试']);
    await first.stop();
    assert.ok(first.texts().includes('正在确认结果'), JSON.stringify(first.texts()));

    relay.restore();
    await uploaded(page, D, 60000);
    assert.deepEqual(await tree(work.music), [D]);
  });

  test('TC-750-200 网速慢时上传：浏览器先报告发完', async (t) => {
    const { work, host, relay, page } = await start(t);
    const api = await Api.login(host);
    const partial = async () => (await tree(work.music)).filter((n) => n.endsWith('.part')).length;

    // 第 1 步。从报告 100% 到电脑收完要有 12 秒以上，网页才来得及查两次状态；不够就降低限速重做
    let gap = 0;
    let rate = 0.4e6;
    for (; ; rate /= 2) {
      relay.uploadRate = rate;
      await upload(page, await data.B2(work.client));
      await allSent(page, B2);
      const from = Date.now();
      const watch = watchStatus(page, 'uploads', B2, 1000);
      await uploaded(page, B2, 120000);
      gap = Date.now() - from;
      await watch.stop();
      t.diagnostic(`限速 ${rate / 1e6} MB/s：从报告 100% 到电脑收完 ${(gap / 1000).toFixed(1)} 秒`);
      for (const { status: text, buttons } of watch.seen.slice(0, -1)) {
        assert.match(text, transferring);
        assert.deepEqual(buttons, ['取消']);
      }
      assert.equal(watch.seen.at(-1).status, '已上传完成');
      if (gap >= 12000) break;
      assert.ok(rate > 0.06e6, '降低限速后仍然不到 12 秒');
      // 重做：网页和电脑都回到开始的样子
      await fs.rm(path.join(work.music, B2));
      await page.reload();
      await page.locator('#connected').waitFor();
    }

    // 第 2 步：报告 100%、电脑还没收完时取消
    await upload(page, await data.B(work.client));
    await allSent(page, A);
    assert.equal(await partial(), 1);
    const cancelled = watchStatus(page, 'uploads', A, 50);
    await press(page, 'uploads', A, 'cancel');
    await until('移出列表', async () => !(await row(page, 'uploads', A)), { timeout: 10000 });
    await cancelled.stop();
    assert.ok(cancelled.texts().every((s) => !s.startsWith('失败')));
    assert.deepEqual(await tree(work.music), [B2]);

    // 第 3 步：限速减半，拦下状态查询，出现「正在确认结果」后放行
    relay.uploadRate = rate / 2;
    await upload(page, await data.B3(work.client));
    await allSent(page, A);
    await page.evaluate(() => {
      window.wmpFetch = async (url) => {
        if (/^\/api\/transfers\/[0-9a-f]{32}$/.test(url)) throw new TypeError('拦下');
        return undefined;
      };
    });
    await status(page, 'uploads', A, '正在确认结果', 10000);
    await page.evaluate(() => { window.wmpFetch = undefined; });
    await status(page, 'uploads', A, transferring, 10000);
    assert.deepEqual((await row(page, 'uploads', A)).buttons, ['取消']);
    assert.equal(await partial(), 1, '放行时电脑已经收完，这次结果不算');
    await uploaded(page, A, 120000);
    assert.deepEqual((await api.songs()).map((s) => s.name).sort(), [B2, A].sort());
  });

  test('TC-750-201 断网时重试已经发完的上传', async (t) => {
    const { work, relay, session, page } = await start(t);
    relay.onUploadReply = () => relay.cut();
    await upload(page, await data.D(work.client));
    await until('转发程序断开', () => relay.offline);
    await status(page, 'uploads', D, interrupted, 80000);

    await press(page, 'uploads', D, 'retry');
    await sleep(10000);
    await status(page, 'uploads', D, interrupted, 2000);
    await page.click('#retry-uploads');
    await sleep(10000);
    await status(page, 'uploads', D, interrupted, 2000);

    relay.restore();
    await uploaded(page, D, 60000);
    assert.equal(uploadsOf(session, D).length, 1);
    assert.deepEqual(await tree(work.music), [D]);
  });

  // 内容发完、网页还没收到结果时取消，同时断网 75 秒。freeze 让转发程序停止转发，返回被取消的文件
  async function cancelThenOffline(t, { file, next, freeze, outcome }) {
    const { work, relay, session, page } = await start(t);
    const [first, second] = [await file(work.client), await next(work.client)];
    const name = path.basename(first);
    const nextName = path.basename(second);
    const frozen = freeze(relay, page, name);
    await upload(page, first, second);
    await frozen;
    assert.match((await row(page, 'uploads', name)).status, transferring);

    const watch = watchStatus(page, 'uploads', name, 200);
    const following = watchStatus(page, 'uploads', nextName, 200);
    const began = Date.now();
    await press(page, 'uploads', name, 'cancel');
    await sleep(75000);
    await watch.stop();
    await following.stop();

    const confirming = watch.seen.find((s) => s.status === '正在确认结果');
    assert.ok(confirming && confirming.time - began <= 8000, JSON.stringify(watch.seen));
    assert.deepEqual(watch.texts().filter((s) => !transferring.test(s)), ['正在确认结果']);
    assert.ok(watch.seen.every((s) => !s.buttons.includes('重试')));
    // 约 60 秒后开始处理后面的文件
    const moved = following.seen.find((s) => s.status !== '等待');
    assert.ok(moved && moved.time - began >= 55000, JSON.stringify(following.seen));
    if (await page.locator('#retry-uploads').isVisible()) {
      await page.click('#retry-uploads');
      await sleep(1000);
    }
    assert.equal((await row(page, 'uploads', name)).status, '正在确认结果');
    assert.equal(uploadsOf(session, name).length, 1);

    relay.restore();
    await outcome({ work, page, name });
    assert.equal(uploadsOf(session, name).length, 1);
  }

  test('TC-750-202 发完后取消并断网：电脑已收完', (t) => cancelThenOffline(t, {
    file: data.D,
    next: data.B2,
    freeze: (relay) => new Promise((resolve) => {
      relay.onUploadReply = () => {
        relay.frozen = true;
        resolve();
      };
    }),
    async outcome({ work, page, name }) {
      await uploaded(page, name, 60000);
      assert.equal((await tree(work.music)).filter((n) => n === name || n.endsWith('.part')).length, 1);
    },
  }));

  test('TC-750-202 发完后取消并断网：电脑只收到一半', (t) => cancelThenOffline(t, {
    file: data.B,
    next: (folder) => data.fmt(folder, 'mp3'),
    async freeze(relay, page, name) {
      relay.uploadForwardLimit = 2.5e6;
      await allSent(page, name);
      relay.frozen = true;
    },
    async outcome({ work, page, name }) {
      await until('移出列表', async () => !(await rows(page, 'uploads')).some((r) => r.name === name), { timeout: 60000 });
      assert.ok((await tree(work.music)).every((n) => n !== name && !n.endsWith('.part')));
    },
  }));
});
