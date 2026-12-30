// 断网、重试、取消与网络的先后。网页经过转发程序连接电脑，网址和 Host 仍是软件显示的
import assert from 'node:assert/strict';
import fs from 'node:fs/promises';
import path from 'node:path';
import { after, test } from 'node:test';
import {
  closeBrowsers, connect, press, progress, ready, row, rows, status, upload, uploaded, watchStatus,
} from './lib/browser.js';
import { data, GB, MB, makeFile, rename, sha256, tree, workspace } from './lib/files.js';
import { Api, newId, startHost } from './lib/host.js';
import { Phone } from './lib/phone.js';
import { startRelay } from './lib/relay.js';
import { sleep, until } from './lib/wait.js';

after(closeBrowsers);

const A = '测试歌A.mp3';
const B2 = '新歌B.mp3';
const D = '新歌D.flac';
const G1 = '大文件1.flac';
const G2 = '大文件2.flac';
const sent = '电脑已发完，请在浏览器的下载列表确认';
const interrupted = '失败：传输中断，请检查网络，并确认电脑上的「网页传歌」已开启，再重试';

async function start(t, songs = []) {
  const work = await workspace(t);
  for (const make of songs) await make(work.music);
  const host = await startHost(t, work);
  const relay = await startRelay(t);
  const session = await connect(t, host, { relay });
  return { work, host, relay, session, page: session.page, phone: new Phone(session) };
}

const uploadsOf = (session, name) => session.uploads.filter((url) => new URL(url).searchParams.get('name') === name);
const same = async (work, name, file) =>
  assert.equal(await sha256(path.join(work.music, name)), await sha256(file), `${name} 的内容不一致`);

test('TC-750-098 断网后恢复（上传，和浏览器自己下载）', async (t) => {
  const { work, relay, page, phone } = await start(t, [(f) => makeFile(f, '下载小.mp3', 5 * MB), data.G2]);
  relay.uploadRate = 100e6;
  const small = await data.B(work.client);
  const big = await data.G1(work.client);

  await press(page, 'songs', '下载小.mp3', 'download');
  await phone.save(await phone.next('下载小.mp3'));
  await status(page, 'songs', '下载小.mp3', sent);
  await press(page, 'songs', G2, 'download');
  const url = await phone.next(G2);
  await phone.probe(url);
  const part = await phone.part(url, 0.3 * GB);

  await upload(page, small, big);
  await uploaded(page, A);
  await progress(page, 'uploads', G1, 30);
  relay.cut();
  part.stop();

  await status(page, 'uploads', G1, interrupted, 15000);
  await status(page, 'songs', G2, /^失败：没有发完。可能是取消、断网或手机空间不足/, 25000);
  assert.equal((await row(page, 'uploads', A)).status, '已上传完成');
  assert.equal((await row(page, 'songs', '下载小.mp3')).status, sent);

  relay.restore();
  await until('提示消失', () => page.locator('#message').isHidden(), { timeout: 60000 });
  await sleep(12000);
  assert.equal((await row(page, 'uploads', G1)).status, interrupted);
  assert.deepEqual(await tree(work.music), [G2, '下载小.mp3', A].sort());

  await press(page, 'uploads', G1, 'retry');
  await press(page, 'songs', G2, 'retry');
  const saved = await phone.save(await phone.next(G2));
  assert.equal(saved.sha256, await sha256(path.join(work.music, G2)));
  await status(page, 'songs', G2, sent);
  await uploaded(page, G1, 120000);
  await same(work, G1, big);
});

test('TC-750-099、133 只重试失败的，不含已取消的', async (t) => {
  const { work, relay, session, page } = await start(t);
  // 5 个文件：第 2、4 个传到一半时断开连接，第 5 个取消
  const files = [];
  for (let i = 1; i <= 5; i++) files.push(await makeFile(work.client, `歌${i}.flac`, 60 * MB + i));
  relay.uploadRate = 30e6;
  await upload(page, ...files);
  for (const name of ['歌2.flac', '歌4.flac']) {
    await progress(page, 'uploads', name, 30);
    // 只断这一次：一直断着，后面的文件也会失败
    relay.drop();
    await status(page, 'uploads', name, interrupted);
  }
  await progress(page, 'uploads', '歌5.flac', 10);
  await press(page, 'uploads', '歌5.flac', 'cancel');
  await until('歌5 移出列表', async () => (await rows(page, 'uploads')).length === 4);
  relay.uploadRate = null;

  const before = await rows(page, 'uploads');
  assert.deepEqual(before.map((r) => r.state), ['done', 'failed', 'done', 'failed'], JSON.stringify(before));
  session.uploads.length = 0;
  await page.click('#retry-uploads');
  await uploaded(page, '歌2.flac');
  await uploaded(page, '歌4.flac');

  assert.deepEqual(session.uploads.map((u) => new URL(u).searchParams.get('name')), ['歌2.flac', '歌4.flac']);
  assert.deepEqual(await tree(work.music), ['歌1.flac', '歌2.flac', '歌3.flac', '歌4.flac']);
  for (let i = 0; i < 4; i++) await same(work, path.basename(files[i]), files[i]);
});

test('TC-750-099、133 只重试失败的（浏览器自己下载）', async (t) => {
  const make = (n) => (folder) => makeFile(folder, `歌${n}.mp3`, 3 * MB + n);
  const { work, session, page, phone } = await start(t, [1, 2, 3, 4, 5].map(make));
  await page.click('#select-all');
  await page.click('#download-selected');
  for (const name of ['歌1.mp3', '歌2.mp3', '歌3.mp3', '歌4.mp3', '歌5.mp3']) {
    if (name === '歌5.mp3') {
      await phone.next(name);
      await press(page, 'songs', name, 'cancel');
      await status(page, 'songs', name, '未下载');
    } else if (name === '歌2.mp3' || name === '歌4.mp3') {
      const url = await phone.next(name);
      await phone.probe(url);
      await phone.take(url, `bytes=0-${MB}`);
      await status(page, 'songs', name, /^失败：没有发完/, 20000);
    } else {
      await phone.save(await phone.next(name));
      await status(page, 'songs', name, sent);
    }
  }
  assert.equal(session.downloads.length, 5);
  await page.click('#retry-downloads');
  for (const name of ['歌2.mp3', '歌4.mp3']) {
    const saved = await phone.save(await phone.next(name));
    assert.equal(saved.sha256, await sha256(path.join(work.music, name)));
    await status(page, 'songs', name, sent);
  }
  await sleep(3000);
  assert.equal(session.downloads.length, 7);
  assert.equal((await row(page, 'songs', '歌5.mp3')).status, '未下载');
});

test('TC-750-100 重试从头传', async (t) => {
  const { work, relay, page } = await start(t);
  relay.uploadRate = 150e6;
  const big = await data.G1(work.client);
  await upload(page, big);
  await progress(page, 'uploads', G1, 60);
  relay.cut();
  await status(page, 'uploads', G1, interrupted, 15000);
  relay.offline = false;

  const watch = watchStatus(page, 'uploads', G1, 20);
  await press(page, 'uploads', G1, 'retry');
  await uploaded(page, G1, 120000);
  await watch.stop();
  const first = watch.texts().find((s) => s.startsWith('传输中'));
  assert.ok(Number(/\d+/.exec(first)[0]) < 20, `重试从 ${first} 开始`);
  assert.deepEqual(await tree(work.music), [G1]);
  await same(work, G1, big);
});

test('TC-750-101 重试时已被别人传完', async (t) => {
  const { work, host, relay, session, page } = await start(t);
  const file = await data.D(work.client);
  relay.uploadRate = 10e6;
  await upload(page, file);
  await progress(page, 'uploads', D, 30);
  relay.cut();
  await status(page, 'uploads', D, interrupted, 15000);

  const other = await connect(t, host);
  await upload(other.page, file);
  await uploaded(other.page, D);

  relay.restore();
  await press(page, 'uploads', D, 'retry');
  await uploaded(page, D);
  assert.equal(uploadsOf(session, D).length, 1);
  assert.deepEqual(await tree(work.music), [D]);
});

test('TC-750-102 完成的瞬间断网', async (t) => {
  const { work, relay, page } = await start(t);
  const file = await data.D(work.client);
  relay.onUploadReply = () => relay.cut();
  await upload(page, file);
  await until('电脑收完、转发程序断开', () => relay.offline);
  assert.deepEqual(await tree(work.music), [D]);
  await sleep(3000);
  relay.restore();
  await uploaded(page, D, 60000);
  assert.deepEqual((await row(page, 'uploads', D)).buttons, []);
  assert.deepEqual(await tree(work.music), [D]);
  await same(work, D, file);
});

test('TC-750-132 取消等待中和比对中的上传', async (t) => {
  const { work, page } = await start(t, [(f) => makeFile(f, '同样大.flac', GB)]);
  const big = await makeFile(work.client, '比对大.flac', GB);
  const small = [];
  for (let i = 1; i <= 3; i++) small.push(await makeFile(work.client, `小${i}.mp3`, MB + i));
  await upload(page, big, ...small);
  await status(page, 'uploads', '比对大.flac', '比对中', 5000);
  await press(page, 'uploads', '小2.mp3', 'cancel');
  assert.equal((await row(page, 'uploads', '比对大.flac')).status, '比对中');
  await press(page, 'uploads', '比对大.flac', 'cancel');

  await uploaded(page, '小1.mp3');
  await uploaded(page, '小3.mp3');
  assert.deepEqual((await rows(page, 'uploads')).map((r) => r.name), ['小1.mp3', '小3.mp3']);
  assert.deepEqual(await tree(work.music), ['同样大.flac', '小1.mp3', '小3.mp3'].sort());
  assert.equal(await page.getByRole('button', { name: '全部取消' }).count(), 0);
});

test('TC-750-134 快传完时取消（上传）', async (t) => {
  const { work, relay, page } = await start(t);
  const file = await data.D(work.client);
  let replied = false;
  relay.onUploadReply = async () => {
    replied = true;
    await sleep(5000);
  };
  await upload(page, file);
  await until('电脑已收完，回应被扣下', () => replied);
  await press(page, 'uploads', D, 'cancel');
  // 电脑上已经有完整的文件，所以算完成
  await uploaded(page, D, 10000);
  assert.deepEqual(await tree(work.music), [D]);
  await same(work, D, file);
});

test('TC-750-153 取消与网络的先后', async (t) => {
  const { work, host, relay, page } = await start(t);
  const api = await Api.login(host);
  const id = newId();
  assert.equal((await api.post(`/api/transfers/${id}/cancel`)).json.state, 'cancelled');
  const reply = await api.upload(B2, await fs.readFile(await data.B2(work.client)), 6 * MB, id);
  assert.equal(reply.status, 409);
  assert.deepEqual(await tree(work.music), []);

  relay.uploadRate = 100e6;
  await upload(page, await data.G1(work.client));
  await progress(page, 'uploads', G1, 30);
  const watch = watchStatus(page, 'uploads', G1, 50);
  // 先冻结再取消：断开连接后网页会立刻把它记为失败，就没有「取消」可点了
  relay.frozen = true;
  await press(page, 'uploads', G1, 'cancel');
  relay.cut();
  await until('移出列表', async () => !(await row(page, 'uploads', G1)), { timeout: 15000 });
  await watch.stop();
  assert.ok(watch.texts().every((s) => !s.startsWith('失败')), JSON.stringify(watch.texts()));

  relay.restore();
  await sleep(60000);
  assert.deepEqual(await rows(page, 'uploads'), []);
  assert.deepEqual(await tree(work.music), []);
  await page.reload();
  await ready(page);
  assert.deepEqual(await rows(page, 'songs'), []);
});

test('TC-750-198 音乐文件夹恢复后自动更新', async (t) => {
  const { work, page } = await start(t, [data.A]);
  const away = `${work.music}-改名`;
  await rename(work.music, away);
  try {
    await page.reload();
    await page.locator('#message', { hasText: '音乐文件夹不可用' }).waitFor();
    assert.ok(await page.locator('#upload-files').isDisabled());
    assert.deepEqual(await rows(page, 'songs'), []);
  } finally {
    await rename(away, work.music);
  }
  await status(page, 'songs', A, '未下载', 15000);
  await until('不可用的提示消失', () => page.locator('#message').isHidden(), { timeout: 2000 });
  await upload(page, await data.B(work.client));
  await uploaded(page, A);
  assert.equal((await tree(work.music)).length, 2);
});
