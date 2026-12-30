import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import fs from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { after, test } from 'node:test';
import {
  closeBrowsers, connect, press, progress, ready, row, rows, status, upload, uploaded,
} from './lib/browser.js';
import { data, fingerprint, formats, GB, makeFile, sha256, tree, workspace } from './lib/files.js';
import { Api, startHost } from './lib/host.js';
import { Phone } from './lib/phone.js';
import { startRelay } from './lib/relay.js';
import { sleep, until } from './lib/wait.js';

after(closeBrowsers);

async function start(t, options) {
  const work = await workspace(t);
  if (options?.before) await options.before(work);
  const host = await startHost(t, work);
  const session = await connect(t, host, options);
  return { work, host, session, page: session.page };
}

test('TC-750-045 一次上传多个文件', async (t) => {
  const { work, page } = await start(t);
  const files = [];
  for (const extension of formats) files.push(await data.fmt(work.client, extension));

  await upload(page, ...files);
  for (const file of files) await uploaded(page, path.basename(file));

  assert.deepEqual(await tree(work.music), files.map((f) => path.basename(f)).sort());
  for (const file of files) {
    assert.equal(await sha256(path.join(work.music, path.basename(file))), await sha256(file), file);
  }
});

test('TC-750-047 混入不支持的格式', async (t) => {
  const { work, page } = await start(t);
  const names = ['fmt.mp3', '歌词.lrc', '视频.mp4', 'fmt.ogg', 'fmt.flac'];
  await upload(page, ...await Promise.all(names.map((name) => makeFile(work.client, name, 100000))));

  await uploaded(page, 'fmt.mp3');
  await uploaded(page, 'fmt.flac');
  for (const name of ['歌词.lrc', '视频.mp4', 'fmt.ogg']) {
    const item = await row(page, 'uploads', name);
    assert.match(item.status, /^已跳过：不支持这种格式/);
    assert.deepEqual(item.buttons, []);
  }
  assert.ok(await page.locator('#retry-uploads').isHidden());
  assert.deepEqual(await tree(work.music), ['fmt.flac', 'fmt.mp3']);
});

test('TC-750-050 网页上选超过 2 GB 的文件', async (t) => {
  const { work, session, page } = await start(t);
  const big = await makeFile(work.client, '超限.wav', 2 * GB + 1);
  await upload(page, big, await data.B(work.client));

  await uploaded(page, '测试歌A.mp3');
  const item = await row(page, 'uploads', '超限.wav');
  assert.equal(item.status, '已跳过：文件超过 2 GB');
  assert.deepEqual(item.buttons, []);
  assert.equal(session.uploads.length, 1);
  assert.deepEqual(await tree(work.music), ['测试歌A.mp3']);
});

test('TC-750-051 内容相同不重复接收', async (t) => {
  let original;
  const { work, session, page } = await start(t, { before: async (w) => { original = await data.A(w.music); } });
  const before = await fingerprint(work.music);
  await fs.copyFile(original, path.join(work.client, '测试歌A.mp3'));

  await upload(page, path.join(work.client, '测试歌A.mp3'));
  await uploaded(page, '测试歌A.mp3');

  assert.equal(session.uploads.length, 0);
  assert.deepEqual(await fingerprint(work.music), before);
});

test('TC-750-052 改过名但内容相同', async (t) => {
  let original;
  const { work, page } = await start(t, { before: async (w) => { original = await data.A(w.music); } });
  await fs.copyFile(original, path.join(work.client, '改名A.mp3'));
  const answers = [];
  page.on('response', async (r) => r.url().endsWith('/api/uploads/check') && answers.push((await r.json()).result));

  await upload(page, path.join(work.client, '改名A.mp3'));
  await uploaded(page, '改名A.mp3');

  await until('电脑返回已存在', () => answers.at(-1) === 'exists');
  assert.deepEqual(await tree(work.music), ['测试歌A.mp3']);
});

test('TC-750-055 一批里有重复也有新歌', async (t) => {
  let original;
  const { work, page } = await start(t, { before: async (w) => { original = await data.A(w.music); } });
  const same = path.join(work.client, '测试歌A.mp3');
  await fs.copyFile(original, same);

  await upload(page, same, await data.B2(work.client), await data.D(work.client));
  for (const name of ['测试歌A.mp3', '新歌B.mp3', '新歌D.flac']) await uploaded(page, name);

  assert.deepEqual(await tree(work.music), ['新歌B.mp3', '新歌D.flac', '测试歌A.mp3'].sort());
});

test('TC-750-056 同一批里两个内容相同', async (t) => {
  const { work, page } = await start(t);
  const first = await makeFile(work.client, '同1.mp3', 3000000);
  const second = path.join(work.client, '同2.mp3');
  await fs.copyFile(first, second);

  await upload(page, first, second);
  await uploaded(page, '同1.mp3');
  await uploaded(page, '同2.mp3');

  assert.deepEqual(await tree(work.music), ['同1.mp3']);
});

test('TC-750-057 同名不同内容', async (t) => {
  const { work, page } = await start(t, { before: (w) => data.A(w.music) });
  const before = await fingerprint(work.music);

  for (const [make, saved] of [[data.B, '测试歌A (1).mp3'], [data.B3, '测试歌A (2).mp3']]) {
    const file = await make(work.client);
    const count = await page.locator('#uploads > li').count();
    await upload(page, file);
    await until('上传完成', async () => {
      const all = await rows(page, 'uploads');
      return all.length === count + 1 && all.every((r) => r.status === '已上传完成');
    });
    assert.equal(await sha256(path.join(work.music, saved)), await sha256(file));
  }
  const now = await fingerprint(work.music);
  assert.equal(Object.keys(now).length, 3);
  assert.equal(now['测试歌A.mp3'], before['测试歌A.mp3']);
});

test('TC-750-062 上传中途关闭网页', async (t) => {
  const relay = await startRelay(t);
  const { work, host, session, page } = await start(t, { relay });
  relay.uploadRate = 100e6;
  const small = await data.B(work.client);
  await upload(page, small, await data.G1(work.client));
  await uploaded(page, '测试歌A.mp3');
  await progress(page, 'uploads', '大文件1.flac', 30);

  await page.close();
  await sleep(60000);

  assert.deepEqual(await tree(work.music), ['测试歌A.mp3']);
  assert.equal(await sha256(path.join(work.music, '测试歌A.mp3')), await sha256(small));
  const again = await session.open();
  await ready(again);
  assert.deepEqual((await rows(again, 'songs')).map((r) => r.name), ['测试歌A.mp3']);
  assert.equal((await host.command('snapshot')).activeTransfers, 0);
});

test('TC-750-063、135 取消传输中的上传，再重新传', async (t) => {
  const relay = await startRelay(t);
  const { work, page } = await start(t, { relay });
  relay.uploadRate = 100e6;
  const big = await data.G1(work.client);
  await upload(page, big, await data.B2(work.client));
  await progress(page, 'uploads', '大文件1.flac', 30);

  await press(page, 'uploads', '大文件1.flac', 'cancel');
  await until('移出列表', async () => !(await row(page, 'uploads', '大文件1.flac')), { timeout: 5000 });
  await uploaded(page, '新歌B.mp3');
  assert.deepEqual((await rows(page, 'uploads')).map((r) => r.name), ['新歌B.mp3']);
  assert.ok(await page.locator('#retry-uploads').isHidden());
  assert.deepEqual(await tree(work.music), ['新歌B.mp3']);
  await page.reload();
  await ready(page);
  assert.deepEqual((await rows(page, 'songs')).map((r) => r.name), ['新歌B.mp3']);

  // 135：重新选同一个文件上传
  relay.uploadRate = null;
  await upload(page, big);
  await uploaded(page, '大文件1.flac', 120000);
  assert.deepEqual(await tree(work.music), ['大文件1.flac', '新歌B.mp3']);
  assert.equal(await sha256(path.join(work.music, '大文件1.flac')), await sha256(big));
});

test('TC-750-073 0 字节的文件', async (t) => {
  const { work, host, page } = await start(t);
  await upload(page, await makeFile(work.client, '空.mp3', 0), await data.B(work.client));

  await uploaded(page, '测试歌A.mp3');
  const item = await row(page, 'uploads', '空.mp3');
  assert.equal(item.status, '已跳过：文件是空的（0 字节）');
  assert.deepEqual(item.buttons, []);

  const reply = await (await Api.login(host)).upload('空.mp3', Buffer.alloc(0));
  assert.deepEqual([reply.status, reply.json.error], [400, 'empty_file']);
  assert.deepEqual(await tree(work.music), ['测试歌A.mp3']);
});

test('TC-750-075 歌曲列表内容', async (t) => {
  const { page } = await start(t, {
    before: async (w) => {
      for (const extension of formats) await makeFile(w.music, `fmt.${extension}`, 3000);
      for (const name of ['歌词.lrc', '封面.jpg', '说明.txt', '周杰伦/子歌.mp3', '../外部.mp3']) {
        await makeFile(w.music, name, 5000);
      }
    },
  });

  const shown = (await rows(page, 'songs')).map((r) => [r.name, r.size, r.folder]);
  const expected = [...formats.map((e) => [`fmt.${e}`, '3 KB', '']), ['子歌.mp3', '5 KB', '周杰伦']];
  assert.deepEqual(shown.sort(), expected.sort());
});

test('TC-750-076 空文件夹', async (t) => {
  const { work, session, page } = await start(t);
  assert.equal(await page.locator('#songs li').count(), 0);
  assert.ok(await page.locator('#songs-message').isHidden());
  assert.ok(await page.locator('#message').isHidden());

  await upload(page, await data.B(work.client));
  await uploaded(page, '测试歌A.mp3');
  assert.deepEqual(session.errors, []);
});

test('TC-750-131 文件名无法使用', async (t) => {
  // 音乐文件夹的完整路径 240 个字符，剩下的不够放文件名
  let folder;
  const { work, session, page } = await start(t, {
    before: async (w) => {
      folder = w.music;
      while (folder.length < 240) {
        const left = 240 - folder.length - 1;
        // 最后一段不能只剩 0 个字符
        folder = path.join(folder, 'x'.repeat(left > 101 ? 100 : left));
      }
      assert.equal(folder.length, 240);
      await fs.mkdir(folder, { recursive: true });
      w.top = w.music;
      w.music = folder;
    },
  });

  await upload(page, await data.B(work.client));
  await status(page, 'uploads', '测试歌A.mp3', '已跳过：文件名无法使用，请改名后重新选择');
  assert.deepEqual((await row(page, 'uploads', '测试歌A.mp3')).buttons, []);
  assert.equal(session.uploads.length, 0);
  assert.deepEqual(await tree(work.top), []);
});

test('TC-750-149 音乐文件夹只读', async (t) => {
  const { work, session, page } = await start(t, { before: (w) => data.A(w.music) });
  const phone = new Phone(session);
  const user = os.userInfo().username;
  // (WD,AD)：不许建文件和子文件夹
  const deny = process.platform === 'win32'
    ? () => execFileSync('icacls', [work.music, '/deny', `${user}:(OI)(CI)(WD,AD)`])
    : () => fs.chmod(work.music, 0o555);
  const allow = process.platform === 'win32'
    ? () => execFileSync('icacls', [work.music, '/remove:d', user])
    : () => fs.chmod(work.music, 0o755);

  await deny();
  try {
    await upload(page, await data.B(work.client));
    await status(page, 'uploads', '测试歌A.mp3', '失败：电脑上的音乐文件夹不允许写入，请在电脑上换一个文件夹');

    await press(page, 'songs', '测试歌A.mp3', 'download');
    const saved = await phone.save(await phone.next('测试歌A.mp3'));
    assert.equal(saved.sha256, await sha256(path.join(work.music, '测试歌A.mp3')));
    await status(page, 'songs', '测试歌A.mp3', /^电脑已发完/);
  } finally {
    await allow();
  }
  await press(page, 'uploads', '测试歌A.mp3', 'retry');
  await uploaded(page, '测试歌A.mp3');
  assert.deepEqual(await tree(work.music), ['测试歌A (1).mp3', '测试歌A.mp3'].sort());
});
