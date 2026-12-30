// 浏览器自己下载（夸克等）。真正的下载程序由 lib/phone.js 扮演
import assert from 'node:assert/strict';
import { createReadStream } from 'node:fs';
import fs from 'node:fs/promises';
import path from 'node:path';
import { Readable } from 'node:stream';
import { after, describe, test } from 'node:test';
import {
  check, closeBrowsers, connect, press, progress, ready, recorded, row, rows, status, watchStatus,
} from './lib/browser.js';
import { data, GB, MB, makeFile, rename, sha256, workspace } from './lib/files.js';
import { Api, startHost } from './lib/host.js';
import { Phone } from './lib/phone.js';
import { startRelay } from './lib/relay.js';
import { sleep, until } from './lib/wait.js';

after(closeBrowsers);

const A = '测试歌A.mp3';
const B2 = '新歌B.mp3';
const D = '新歌D.flac';
const G1 = '大文件1.flac';
const sent = '电脑已发完，请在浏览器的下载列表确认';
const notConfirmed = '失败：没有开始下载。可能没有在浏览器里点确认，或点了取消。请重试';
const missing = '失败：电脑上已经没有这个文件，请刷新列表';

async function start(t, songs, options) {
  const work = await workspace(t);
  for (const make of songs) await make(work.music);
  const host = await startHost(t, work);
  const session = await connect(t, host, options);
  return { work, host, session, page: session.page, phone: new Phone(session) };
}

const show = (page, name, text, timeout) => status(page, 'songs', name, text, timeout);
const download = (page, name) => press(page, 'songs', name, 'download');

async function downloadSelected(page, ...names) {
  for (const name of names) await check(page, name);
  await page.click('#download-selected');
}

// 多数时间在等 60 秒的时限，同时跑
describe('浏览器自己下载', { concurrency: process.env.CI ? 2 : 3 }, () => {
  test('TC-750-094 下载时文件已删除', async (t) => {
    const { work, session, page, phone } = await start(t, [data.A, data.B2, data.D, (f) => data.fmt(f, 'mp3')]);
    await fs.rm(path.join(work.music, B2));
    await fs.rename(path.join(work.music, D), path.join(work.client, D));

    for (const name of [A, B2, D, 'fmt.mp3']) {
      await download(page, name);
      if (name === B2 || name === D) {
        await show(page, name, missing);
      } else {
        const saved = await phone.save(await phone.next(name));
        assert.equal(saved.sha256, await sha256(path.join(work.music, name)));
        await show(page, name, sent);
      }
    }
    assert.equal(session.downloads.length, 2);
  });

  test('TC-750-167 不出现选文件夹的步骤', async (t) => {
    for (const kind of ['quark', 'firefox']) {
      const { session, page, phone } = await start(t, [data.A], { kind });
      assert.ok(await page.locator('#local').isHidden());
      await download(page, A);
      await phone.next(A);
      await show(page, A, '等待浏览器确认');
      assert.equal(await page.evaluate(() => window.wmpPicked), 0);
      assert.equal(session.downloads.length, 1);
    }
  });

  test('TC-750-168 说明和每个状态的文字', async (t) => {
    const { page, phone } = await start(t, [data.D]);
    const notes = await page.locator('#own-download').innerText();
    assert.match(notes, /歌会存到浏览器自己的下载位置，网页不能指定/);
    assert.match(notes, /每首歌都要在夸克里点一次确认/);

    await show(page, D, '未下载');
    const watch = watchStatus(page, 'songs', D, 20);
    await download(page, D);
    const url = await phone.next(D);
    await phone.probe(url);
    await sleep(10000);
    await phone.take(url, `bytes=0-${15 * MB - 1}`);
    await progress(page, 'songs', D, 40);
    await phone.take(url, `bytes=${15 * MB}-`);
    await show(page, D, sent);
    await watch.stop();

    const texts = watch.texts();
    const percents = texts.map((s) => /^传输中 (\d+)%$/.exec(s)).filter(Boolean).map((m) => Number(m[1]));
    assert.ok(percents.length > 0);
    assert.deepEqual(percents, percents.toSorted((a, b) => a - b));
    // 「等待」只在登记的一瞬间出现，不一定能看到
    assert.deepEqual(texts.filter((s) => !s.startsWith('传输中') && s !== '等待'), ['未下载', '等待浏览器确认', sent]);
    assert.doesNotMatch(await page.locator('body').innerText(), /已下载|已保存/);
  });

  test('TC-750-169 逐首交给浏览器，没确认的不挡住后面', async (t) => {
    const { session, page, phone } = await start(t, [data.A, data.B2, data.D]);
    await downloadSelected(page, A, B2, D);
    const order = (await rows(page, 'songs')).map((r) => r.name);

    await phone.save(await phone.next(order[0]));
    await show(page, order[0], sent);
    const second = await phone.next(order[1]);
    await phone.probe(second);
    const opened = session.downloads[1].time;
    await until('60 秒后显示失败', async () => (await row(page, 'songs', order[1])).status === notConfirmed,
      { timeout: 75000, every: 500 });
    assert.ok((await row(page, 'songs', order[1])).buttons.includes('重试'));

    await phone.save(await phone.next(order[2]));
    await show(page, order[2], sent);
    assert.ok(session.downloads[2].time - opened >= 59000, `只隔了 ${session.downloads[2].time - opened} 毫秒`);
    assert.equal(session.downloads.length, 3);
  });

  test('TC-750-170 显示失败以后又取完', async (t) => {
    const { host, page, phone } = await start(t, [data.A, data.B2, data.D]);
    await downloadSelected(page, A, D);
    // 按列表的顺序下载。Windows 和 Linux 排出来的不一样
    const [one, two] = (await rows(page, 'songs')).map((r) => r.name).filter((n) => n !== B2);
    const first = await phone.next(one);
    await phone.probe(first);
    await show(page, one, notConfirmed, 75000);

    const second = await phone.next(two);
    await phone.probe(second);
    await show(page, two, '等待浏览器确认');
    // 甲取到一半时显示传输中，停住的时间要够网页查到（排在后面的每 5 秒查一次）
    const part = await phone.part(first, MB);
    await show(page, one, /^传输中/, 15000);
    await part.rest();
    await show(page, one, sent, 15000);
    await show(page, two, '等待浏览器确认');
    await phone.take(second);
    await show(page, two, sent);
    await recorded(page);
    await page.reload();
    await ready(page);
    await show(page, A, '下载过');
    await show(page, D, '下载过');

    await download(page, B2);
    await phone.probe(await phone.next(B2));
    await show(page, B2, notConfirmed, 75000);
    await page.evaluate(() => {
      window.wmpFetch = async (url, options) => {
        if (url !== '/api/transfers/status') return undefined;
        const { ids } = JSON.parse(options.body);
        window.wmpUnknown = (window.wmpUnknown ?? 0) + 1;
        return new Response(JSON.stringify({ results: ids.map((id) => ({ id, state: 'unknown' })) }),
          { status: 200, headers: { 'Content-Type': 'application/json' } });
      };
    });
    await until('网页查到 unknown', () => page.evaluate(() => window.wmpUnknown), { timeout: 15000 });
    await sleep(1000);
    const item = await row(page, 'songs', B2);
    assert.equal(item.status, notConfirmed);
    assert.ok(item.buttons.includes('重试'));
    assert.ok(host.running());
  });

  test('TC-750-171 等待浏览器确认时取消', async (t) => {
    const { page, phone } = await start(t, [data.A, data.B2, data.D]);
    // 按列表的顺序下载：取消前两首，第三首接着开始。先让第二首成为「下载过」
    const [one, two, last] = (await rows(page, 'songs')).map((r) => r.name);
    await download(page, two);
    await phone.save(await phone.next(two));
    await show(page, two, sent);
    await recorded(page);
    await page.reload();
    await ready(page);
    await show(page, two, '下载过');

    await downloadSelected(page, A, B2, D);
    const urls = [];
    const initial = { [one]: '未下载', [two]: '下载过' };
    for (const name of [one, two]) {
      const url = await phone.next(name);
      urls.push(url);
      await phone.probe(url);
      await show(page, name, '等待浏览器确认');
      await press(page, 'songs', name, 'cancel');
      await show(page, name, initial[name], 5000);
    }
    await phone.next(last);

    for (const url of urls) assert.equal(await phone.refused(url), 410);
    await sleep(6000);
    for (const name of [one, two]) assert.equal((await row(page, 'songs', name)).status, initial[name]);
    await page.reload();
    await ready(page);
    await show(page, one, '未下载');
  });

  test('TC-750-172 传输中取消', async (t) => {
    for (const kind of ['quark', 'firefox']) {
      const { host, page, phone } = await start(t, [data.G1], { kind });
      await download(page, G1);
      const url = await phone.next(G1);
      await phone.probe(url);
      const part = await phone.part(url, 0.3 * GB);
      await progress(page, 'songs', G1, 30);
      await press(page, 'songs', G1, 'cancel');

      await show(page, G1, '未下载', 5000);
      const total = await part.rest();
      assert.ok(total < GB, '电脑没有停止发送');
      assert.equal((await host.command('snapshot')).activeTransfers, 0);
      const message = page.locator('#download-message');
      if (kind === 'quark') assert.match(await message.textContent(), /大文件1\.flac\.temp.*可以自行删除/);
      else assert.ok(await message.isHidden());
      assert.ok(await page.locator('#retry-downloads').isHidden());
    }
  });

  test('TC-750-173 断网时取消', async (t) => {
    const relay = await startRelay(t);
    const { page, phone } = await start(t, [data.A, data.G1], { relay });

    // F-1G 传输中断网并取消。下载程序不经过转发程序，断网时一起断开
    await download(page, G1);
    const big = await phone.next(G1);
    await phone.probe(big);
    const part = await phone.part(big, 0.3 * GB);
    await progress(page, 'songs', G1, 30);
    relay.cut();
    part.stop();
    await press(page, 'songs', G1, 'cancel');
    await show(page, G1, '未下载', 10000);
    relay.restore();
    await until('取消送到电脑', async () => await phone.state(big) === 'cancelled', { timeout: 20000, every: 500 });
    assert.equal(await phone.refused(big), 410);
    assert.equal((await row(page, 'songs', G1)).status, '未下载');

    // F-A 已经取完，网页还没查到时断网并取消
    await download(page, A);
    const small = await phone.next(A);
    await phone.probe(small);
    await show(page, A, '等待浏览器确认');
    relay.cut();
    await phone.take(small);
    await press(page, 'songs', A, 'cancel');
    await show(page, A, '未下载', 10000);
    relay.restore();
    await show(page, A, sent, 20000);
    await recorded(page);
    await page.reload();
    await ready(page);
    await show(page, A, '下载过');
    await show(page, G1, '未下载');
  });

  test('TC-750-174 重试', async (t) => {
    const { session, page, phone } = await start(t,
      [data.A, data.B2, data.D, (f) => data.fmt(f, 'mp3'), (f) => data.fmt(f, 'wav')]);

    // 失败后用 again 再下载一次：旧地址作废，只有新地址能取完
    async function failThen(name, again) {
      const old = await phone.next(name);
      await phone.probe(old);
      await show(page, name, notConfirmed, 75000);
      return async () => {
        await again();
        const url = await phone.next(name);
        assert.notEqual(url, old);
        assert.equal(await phone.refused(old), 410);
        await phone.save(url);
        await show(page, name, sent);
      };
    }

    await downloadSelected(page, A, B2, D);
    const again = {};
    for (const name of (await rows(page, 'songs')).map((r) => r.name).filter((n) => [A, B2, D].includes(n))) {
      if (name === B2) {
        again[name] = await failThen(name, () => press(page, 'songs', B2, 'retry'));
      } else {
        await phone.save(await phone.next(name));
        await show(page, name, sent);
      }
    }
    await again[B2]();
    // 三首各一次，加 F-B2 的重试
    assert.equal(session.downloads.length, 4);

    await download(page, 'fmt.mp3');
    await (await failThen('fmt.mp3', () => downloadSelected(page, 'fmt.mp3')))();

    await download(page, 'fmt.wav');
    await (await failThen('fmt.wav', async () => {
      await page.click('#select-all');
      assert.deepEqual((await rows(page, 'songs')).filter((r) => r.checked).map((r) => r.name), ['fmt.wav']);
      await page.click('#download-selected');
    }))();
    assert.equal(session.downloads.length, 8);
  });

  test('TC-750-175 分清两类失败原因', async (t) => {
    const { work, session, page, phone } = await start(t, [data.A, data.B2, data.D, data.G1, data.G2]);
    const unavailable = '失败：音乐文件夹不可用，请在电脑上重新接好硬盘或另选文件夹，再重试';
    const failedWith = async (name, text, timeout) => {
      await show(page, name, text, timeout);
      assert.ok((await row(page, 'songs', name)).buttons.includes('重试'));
    };

    // ① 下载前删除
    await fs.rm(path.join(work.music, A));
    await download(page, A);
    await failedWith(A, missing);
    assert.equal(session.downloads.length, 0);

    // ② 等待确认时删除
    await download(page, B2);
    const second = await phone.next(B2);
    await phone.probe(second);
    await fs.rm(path.join(work.music, B2));
    assert.equal(await phone.refused(second), 404);
    await failedWith(B2, missing);

    // ③ 取到一半断开，改名音乐文件夹，再来取剩下的
    await download(page, G1);
    const third = await phone.next(G1);
    await phone.probe(third);
    await phone.take(third, `bytes=0-${GB / 2 - 1}`);
    const away = `${work.music}-改名`;
    await rename(work.music, away);
    try {
      assert.notEqual(await phone.refused(third), 200);
      await failedWith(G1, unavailable, 10000);
    } finally {
      await rename(away, work.music);
    }
    await until('电脑恢复音乐文件夹', async () => (await phone.take(third)).status === 200, { timeout: 30000, every: 1000 });
    await show(page, G1, sent, 15000);
    // 网页要先知道文件夹恢复了，刷新前等 10 秒。下载记录要等电脑算完哈希才写
    await sleep(10000);
    await recorded(page, GB);
    await page.reload();
    await ready(page);
    await show(page, G1, '下载过', 30000);

    // ④ 没有确认
    await download(page, D);
    await phone.probe(await phone.next(D));
    await failedWith(D, notConfirmed, 75000);

    // ⑤ 取到一半断开，不续
    await download(page, '大文件2.flac');
    const fifth = await phone.next('大文件2.flac');
    await phone.probe(fifth);
    (await phone.part(fifth, GB / 2)).stop();
    await failedWith('大文件2.flac', '失败：没有发完。可能是取消、断网或手机空间不足。浏览器如果自己续上，这里会更新', 20000);
  });

  test('TC-750-197 名额满时下载', async (t) => {
    const { work, host, page, phone, session } = await start(t, [data.A, data.B2]);
    await download(page, A);
    const first = await phone.next(A);
    await phone.probe(first);
    await show(page, A, notConfirmed, 75000);

    // 8 个会话同时上传，占满名额：先发一半，等放行再发另一半
    const uploads = [];
    for (let i = 1; i <= 8; i++) {
      const file = await makeFile(work.client, `占位${i}.flac`, 200 * MB);
      const api = await Api.login(host);
      let release;
      const released = new Promise((resolve) => { release = resolve; });
      const body = Readable.from((async function* () {
        yield* createReadStream(file, { end: 100 * MB - 1 });
        await released;
        yield* createReadStream(file, { start: 100 * MB });
      })());
      uploads.push({ file, release, done: api.upload(path.basename(file), body, 200 * MB) });
    }
    t.after(() => uploads.forEach((u) => u.release()));
    await until('8 个上传都占着名额', async () => (await host.command('snapshot')).activeTransfers === 8);

    const answers = [];
    page.on('response', async (r) => {
      if (r.url().endsWith('/api/downloads')) answers.push((await r.json().catch(() => null))?.error ?? 'ok');
    });
    await download(page, B2);
    await until('登记返回 busy', () => answers.includes('busy'));
    await sleep(4000);
    assert.equal((await row(page, 'songs', B2)).status, '等待');
    assert.equal(session.downloads.length, 1);
    assert.ok(answers.every((a) => a === 'busy'));

    await phone.take(first);
    await show(page, A, sent, 15000);

    uploads[0].release();
    assert.equal((await uploads[0].done).status, 200);
    await show(page, B2, '等待浏览器确认', 15000);
    await phone.save(await phone.next(B2));
    await show(page, B2, sent);

    uploads.forEach((u) => u.release());
    for (const { file, done } of uploads) {
      assert.equal((await done).status, 200);
      assert.equal(await sha256(path.join(work.music, path.basename(file))), await sha256(file));
    }
  });
});
