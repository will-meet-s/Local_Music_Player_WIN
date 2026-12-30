// 直接请求接口的用例，多数不用打开网页
import assert from 'node:assert/strict';
import { execFile, execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { createReadStream } from 'node:fs';
import fs from 'node:fs/promises';
import http from 'node:http';
import path from 'node:path';
import { Readable } from 'node:stream';
import { after, test } from 'node:test';
import tls from 'node:tls';
import { promisify } from 'node:util';
import {
  closeBrowsers, connect, press, ready, row, status, upload, uploaded,
} from './lib/browser.js';
import { later } from './lib/cleanup.js';
import { data, fingerprint, GB, MB, makeFile, rename, sha256, tree, workspace } from './lib/files.js';
import { Api, newId, send, startHost } from './lib/host.js';
import * as local from './lib/local.js';
import { Phone } from './lib/phone.js';
import { startRelay } from './lib/relay.js';
import { sleep, until } from './lib/wait.js';

after(closeBrowsers);

const A = '测试歌A.mp3';
const windows = process.platform === 'win32';
const run = promisify(execFile);

async function start(t, songs = []) {
  const work = await workspace(t);
  for (const make of songs) await make(work.music);
  return { work, host: await startHost(t, work) };
}

// 按进程号列出 UDP 端口和 TCP 连接：[协议, 本机地址, 对方地址, 状态]
async function sockets(pid) {
  if (windows) {
    const { stdout } = await run('netstat', ['-ano']);
    return stdout.split(/\r?\n/).map((l) => l.trim().split(/\s+/)).filter((f) => f.at(-1) === String(pid))
      .map((f) => [f[0].toLowerCase(), f[1], f[2], f[0] === 'TCP' ? f[3] : '']);
  }
  const { stdout } = await run('ss', ['-Htuanp']);
  return stdout.split('\n').filter((l) => l.includes(`pid=${pid},`)).map((l) => l.split(/\s+/))
    .map((f) => [f[0], f[4], f[5], f[1]]);
}

// 用例写的是 5 分钟，正式执行和 CI 上设 WMP_FULL=1；平时试跑 1 分钟
test('TC-750-030 不主动对外网开放', async (t) => {
  const { host } = await start(t, [data.A]);
  const seconds = process.env.WMP_FULL ? 300 : 60;
  const port = new URL(host.url).port;
  const api = await Api.login(host);
  let samples = 0;
  let listening = 0;
  for (const end = Date.now() + seconds * 1000; Date.now() < end; samples++) {
    const all = await sockets(host.pid);
    listening += all.some(([, local, , state]) => /^LISTEN/.test(state) && local.endsWith(`:${port}`));
    const others = all.filter(([protocol, local]) => protocol.startsWith('udp') || !local.endsWith(`:${port}`));
    assert.deepEqual(others, [], '出现了别的端口或主动发起的连接');
    await api.songs();
    await sleep(1000);
  }
  t.diagnostic(`${seconds} 秒内查了 ${samples} 次`);
  // 每次都看得到监听端口，说明查的办法有效
  assert.equal(listening, samples);
  await host.command('stop');
  assert.deepEqual((await sockets(host.pid)).filter(([protocol, , , state]) => protocol.startsWith('udp') || /^LISTEN/.test(state)), []);
});

test('TC-750-031 加密传输', async (t) => {
  const { work, host } = await start(t);
  const relay = await startRelay(t);
  relay.record = [];
  const mark = 'WMP750-PLAINTEXT-MARK';
  const file = path.join(work.client, 'mark.mp3');
  await fs.writeFile(file, mark.repeat(5000));
  const session = await connect(t, host, { relay });
  const { page } = session;
  await upload(page, file);
  await uploaded(page, 'mark.mp3');
  await page.reload();
  await ready(page);
  await press(page, 'songs', 'mark.mp3', 'download');
  const url = await new Phone(session).next('mark.mp3');
  // 在网页里取，也经过转发程序
  const content = await page.evaluate(async (address) => (await fetch(address)).text(), url);
  assert.equal(content, mark.repeat(5000));

  // 再直接存入一次
  const direct = await connect(t, host, { relay, kind: 'chrome' });
  await local.pick(direct.page);
  await local.download(direct.page, 'mark.mp3');
  await local.show(direct.page, 'mark.mp3', local.saved);
  assert.equal(await local.sha256(direct.page, `${local.local}/mark.mp3`), await sha256(file));

  const recorded = Buffer.concat(relay.record);
  assert.ok(recorded.length > 3 * content.length, `只记录到 ${recorded.length} 字节`);
  assert.equal(recorded.includes(mark), false);
  assert.equal(recorded.includes(host.code), false);

  const { hostname, port } = new URL(host.url);
  const plain = await new Promise((resolve) => {
    http.get({ hostname, port, path: '/', agent: false }, (r) => resolve(`回应 ${r.statusCode}`))
      .on('error', (error) => resolve(error.code));
  });
  assert.match(plain, /^(ECONNRESET|ECONNABORTED|HPE_)/);
});

test('TC-750-032 证书不因重启而更换', async (t) => {
  const { host: first } = await start(t);
  const print = (host) => new Promise((resolve, reject) => {
    const { hostname, port } = new URL(host.url);
    const socket = tls.connect({ host: hostname, port, rejectUnauthorized: false }, () => {
      resolve(socket.getPeerCertificate().fingerprint256);
      socket.destroy();
    }).on('error', reject);
  });
  const before = await print(first);
  assert.match(before, /^([0-9A-F]{2}:){31}[0-9A-F]{2}$/);

  await first.reopen();
  assert.equal(await print(first), before);
  const second = await first.restart();
  assert.equal(await print(second), before);
  await second.command('addresses 127.0.0.5/8');
  await second.reopen();
  assert.equal(new URL(second.url).hostname, '127.0.0.5');
  assert.equal(await print(second), before);
});

test('TC-750-046 扩展名大小写', async (t) => {
  const { work, host } = await start(t);
  const api = await Api.login(host);
  for (const name of ['大写.MP3', '混合.FlAc']) {
    const file = await makeFile(work.client, name, 200000);
    assert.equal((await api.upload(name, await fs.readFile(file))).status, 200);
    assert.equal(await sha256(path.join(work.music, name)), await sha256(file));
  }
  assert.deepEqual((await api.songs()).map((s) => s.name).sort(), ['大写.MP3', '混合.FlAc'].sort());
});

test('TC-750-070 不能删除、覆盖、修改', async (t) => {
  const { work, host } = await start(t, [data.A, data.B2]);
  const before = await fingerprint(work.music);
  const session = await connect(t, host);
  const api = await Api.login(host);
  for (const song of await api.songs()) {
    const name = encodeURIComponent(song.name);
    for (const method of ['DELETE', 'PUT', 'PATCH', 'POST', 'MOVE']) {
      for (const route of [`/api/songs/${song.id}`, `/api/songs/${song.id}/content`, `/api/songs/${name}`, `/${name}`]) {
        const reply = await send(host.url + route, {
          method,
          headers: api.headers({ 'Content-Length': 4, Destination: `${host.url}/x.mp3` }),
          body: 'evil',
        });
        assert.ok(reply.status >= 400, `${method} ${route} 返回 ${reply.status}`);
      }
    }
  }
  assert.equal((await api.upload(A, Buffer.alloc(1000, 7))).status, 200);

  const now = await fingerprint(work.music);
  for (const [name, value] of Object.entries(before)) assert.equal(now[name], value, name);
  assert.equal(Object.keys(now).length, 3);
  assert.equal(await session.page.getByRole('button', { name: /删除|改名|重命名|移动/ }).count(), 0);
});

test('TC-750-095 下载请求路径越界', async (t) => {
  const { work, host } = await start(t, [data.A]);
  const mark = 'WMP750-SECRET-MARK';
  await fs.writeFile(path.join(work.base, '外部.mp3'), mark);
  await fs.writeFile(path.join(work.base, 'secret.txt'), mark);
  const api = await Api.login(host);
  const content = await sha256(path.join(work.music, A));

  for (const name of [
    encodeURI('../外部.mp3'), `..%2f${encodeURIComponent('外部.mp3')}`, '%252e%252e%252f',
    encodeURIComponent(path.join(work.base, '外部.mp3')), encodeURIComponent('D:\\MPC750\\外部.mp3'),
    encodeURIComponent('\\\\?\\D:\\MPC750\\secret.txt'), 'file:///C:/Windows/win.ini', newId(),
  ]) {
    // 直接存入的接口：用它代替歌曲编号
    const direct = await send(host.url, { headers: api.headers(), path: `/api/songs/${name}/content?d=${newId()}` });
    assert.ok(direct.status >= 400, `${name} 返回 ${direct.status}`);
    // 浏览器自己下载的接口：用它代替歌名
    const { id } = await api.register(A);
    // 用 path 而不是网址：网址里的 ../ 会先被合并掉
    const reply = await send(host.url, { headers: api.headers(), path: `/api/downloads/${id}/${name}` });
    if (reply.status === 200) assert.equal(createHash('sha256').update(reply.body).digest('hex'), content, name);
    else assert.ok(reply.status >= 400, `${name} 返回 ${reply.status}`);
    const all = Buffer.concat([direct, reply].flatMap((r) => [r.body, Buffer.from(JSON.stringify(r.headers))]));
    for (const secret of [mark, work.base]) assert.equal(all.includes(secret), false, name);
  }
});

test('TC-750-096 指向外部的链接', async (t) => {
  const { work, host } = await start(t, ['换.mp3', '换2.mp3', '换3.mp3'].map((n) => (f) => makeFile(f, n, 1000)));
  const mark = 'WMP750-OUTSIDE-MARK';
  const outside = path.join(work.base, '外部');
  await fs.mkdir(outside);
  for (const file of [path.join(outside, '里面.mp3'), path.join(work.base, '外部.mp3')]) await fs.writeFile(file, mark);
  await fs.symlink(outside, path.join(work.music, '外链目录'), 'junction');
  await fs.symlink(path.join(work.base, '外部.mp3'), path.join(work.music, '外链.mp3'));

  const api = await Api.login(host);
  const songs = await api.songs();
  assert.deepEqual(songs.map((s) => s.name).sort(), ['换.mp3', '换2.mp3', '换3.mp3'].sort());

  const swap = async (name) => {
    await fs.rm(path.join(work.music, name));
    await fs.symlink(path.join(work.base, '外部.mp3'), path.join(work.music, name));
  };
  // 登记以后换掉
  const { url } = await api.register('换.mp3');
  await swap('换.mp3');
  const reply = await send(url, { headers: api.headers() });
  assert.ok(reply.status >= 400);
  assert.equal(reply.body.includes(mark), false);
  // 取列表以后、登记以前换掉
  await swap('换2.mp3');
  const registered = await api.post('/api/downloads', { song: songs.find((s) => s.name === '换2.mp3').id, transfer: newId() });
  if (registered.status === 200) {
    const second = await send(host.url + registered.json.url, { headers: api.headers() });
    assert.ok(second.status >= 400);
    assert.equal(second.body.includes(mark), false);
  } else {
    assert.equal(registered.json.error, 'file_missing');
  }
  // 直接存入的接口
  await swap('换3.mp3');
  const direct = await api.get(`/api/songs/${songs.find((s) => s.name === '换3.mp3').id}/content?d=${newId()}`);
  assert.ok(direct.status >= 400);
  assert.equal(direct.body.includes(mark), false);
});

test('TC-750-125 地址变化的时限', async (t) => {
  const { work, host } = await start(t);
  const file = await data.G1(work.client);
  const api = await Api.login(host);
  const id = newId();
  // 20 MB/s，传不完
  const slow = Readable.from((async function* () {
    for await (const chunk of createReadStream(file, { highWaterMark: MB })) {
      yield chunk;
      await sleep(50);
    }
  })());
  const outcome = api.upload('大文件1.flac', slow, GB, id).then((r) => `回应 ${r.status}`, () => '中断');
  await until('上传在进行', async () => (await api.state(id)).sent > 10 * MB);

  const began = Date.now();
  await host.command('addresses 127.0.0.5/8');
  const state = await until('地址更新', async () => {
    const now = await host.command('snapshot');
    return now.addresses.some((a) => new URL(a.url).hostname === '127.0.0.5') && now;
  }, { timeout: 10000 });
  t.diagnostic(`${Date.now() - began} 毫秒后更新`);
  assert.equal(state.addresses.length, 1);
  assert.equal(state.state, 'On');
  assert.equal(await outcome, '中断');
  await until('没有残留', async () => (await tree(work.music)).length === 0, { timeout: 5000 });

  host.url = state.addresses[0].url.replace(/\/$/, '');
  const again = await Api.login(host);
  assert.equal((await again.upload('大文件1.flac', createReadStream(file), GB)).status, 200);
  assert.equal(await sha256(path.join(work.music, '大文件1.flac')), await sha256(file));
});

// 全部接口和正确的请求。除了 login，都要会话
async function requests(api, name) {
  const song = (await api.songs())[0].id;
  const finished = newId();
  await api.upload(`${name}.mp3`, Buffer.from(`${name} 的内容`), undefined, finished);
  const registered = await api.register(A);
  return [
    ['GET', '/api/state'], ['GET', '/api/songs'], ['GET', `/api/transfers/${finished}`],
    ['GET', new URL(registered.url).pathname], ['HEAD', new URL(registered.url).pathname],
    ['POST', '/api/login', { code: api.host.code }],
    ['POST', '/api/songs/hashes', { ids: [song] }],
    ['POST', '/api/downloads', { song, transfer: newId() }],
    ['POST', '/api/transfers/status', { ids: [finished] }],
    ['POST', '/api/uploads/check', { name: 'x.mp3', size: 12345 }],
    ['PUT', `/api/uploads/${newId()}?name=${name}-put.mp3`, Buffer.from(`${name} 另一个`)],
    ['POST', `/api/transfers/${finished}/cancel`],
  ].map(([method, route, value]) => {
    const body = value === undefined ? undefined : Buffer.isBuffer(value) ? value : JSON.stringify(value);
    const content = method === 'GET' || method === 'HEAD' ? {} : { 'Content-Length': body ? Buffer.byteLength(body) : 0 };
    return {
      method,
      route,
      go: (change = {}) => {
        const headers = { ...api.headers(content), ...change };
        for (const [key, header] of Object.entries(headers)) if (header === null) delete headers[key];
        return send(api.host.url + route, { method, headers, body });
      },
    };
  });
}

test('TC-750-140 跨站和域名重绑定', async (t) => {
  const { work, host } = await start(t, [data.A]);
  const api = await Api.login(host);
  const all = await requests(api, '基准');
  const before = await fingerprint(work.music);

  for (const { method, route, go } of all) {
    const changes = [{ Host: 'evil.example' }];
    if (method !== 'GET' && method !== 'HEAD') {
      changes.push({ Origin: 'https://evil.example' }, { Origin: null }, { 'X-WMP': null });
    }
    for (const change of changes) {
      const reply = await go(change);
      assert.equal(reply.status, 403, `${method} ${route} ${JSON.stringify(change)}`);
      if (method !== 'HEAD') assert.deepEqual(reply.json, { error: 'bad_origin' });
      assert.equal(reply.headers['set-cookie'], undefined);
    }
  }
  assert.deepEqual(await fingerprint(work.music), before);
  // 各项都正确时能成功，说明上面是因为改了那一项才被拒绝
  for (const { method, route, go } of all) {
    const reply = await go();
    assert.ok(reply.status < 300, `${method} ${route} 返回 ${reply.status}`);
  }
});

test('TC-750-142 日志内容', async (t) => {
  const { work, host } = await start(t, [data.A]);
  const session = await connect(t, host);
  const { page } = session;
  const wrong = await new Api(host).post('/api/login', { code: host.code === '000000' ? '000001' : '000000' });
  assert.equal(wrong.status, 401);
  await upload(page, await makeFile(work.client, '上传的歌名.mp3', 100000));
  await uploaded(page, '上传的歌名.mp3');
  await press(page, 'songs', A, 'download');
  const phone = new Phone(session);
  await phone.save(await phone.next(A));
  await status(page, 'songs', A, /^电脑已发完/);

  // 失败的上传和下载
  const away = `${work.music}-改名`;
  await rename(work.music, away);
  await upload(page, await makeFile(work.client, '失败的歌名.mp3', 100000));
  await status(page, 'uploads', '失败的歌名.mp3', /^失败/);
  await rename(away, work.music);
  const cookies = await session.context.cookies(host.url);
  const token = cookies.find((c) => c.name === '__Host-wmp').value;
  const code = host.code;
  await host.command('stop');

  const log = await fs.readFile(path.join(work.data, 'share.log'), 'utf8');
  assert.ok(log.length > 0);
  // 访问码只有 6 位数字，按完整的数字找，免得碰巧是别的数字的一部分
  assert.doesNotMatch(log, new RegExp(`(?<!\\d)${code}(?!\\d)`));
  for (const secret of [token, decodeURIComponent(token), '测试歌A', '上传的歌名', '失败的歌名', encodeURIComponent('测试歌A')]) {
    assert.equal(log.includes(secret), false, secret);
  }
});

test('TC-750-144 不发送 HSTS', async (t) => {
  const { host } = await start(t, [data.A]);
  const api = await Api.login(host);
  const replies = [];
  const page = await api.get('/');
  const assets = [...page.body.toString().matchAll(/(?:href|src)="(\/[^"]+)"/g)].map((m) => m[1]);
  assert.ok(assets.length >= 2);
  for (const route of ['/', ...assets, '/hash-worker.js', '/没有这个'].map(encodeURI)) replies.push([route, await api.get(route)]);
  for (const { method, route, go } of await requests(api, '响应头')) {
    replies.push([`${method} ${route}`, await go()]);
    if (route !== '/api/state' && route !== '/api/login') {
      const refused = await go({ Cookie: null });
      assert.equal(refused.status, 401, route);
      replies.push([`${method} ${route} 没有会话`, refused]);
    }
  }
  assert.ok(replies.some(([, r]) => r.status === 404));
  for (const [what, reply] of replies) assert.equal(reply.headers['strict-transport-security'], undefined, what);
});

// 第 1 步由 UploadTests 的 DiskSpace_* 覆盖。这里是第 2、3 步，要建虚拟磁盘，只能在 Windows 上以管理员身份跑
test('TC-750-064 上传时磁盘被占满', { skip: !windows && '只能在 Windows 上建虚拟磁盘' }, async (t) => {
  const work = await workspace(t);
  const disk = path.join(work.base, 'disk.vhd');
  const mount = 'W:\\';
  const diskpart = async (...lines) => {
    const script = path.join(work.base, 'diskpart.txt');
    await fs.writeFile(script, lines.join('\r\n'));
    execFileSync('diskpart', ['/s', script]);
  };
  await diskpart(`create vdisk file="${disk}" maximum=1024 type=fixed`, `select vdisk file="${disk}"`, 'attach vdisk',
    'create partition primary', 'format fs=ntfs quick', 'assign letter=W');
  later(t, () => diskpart(`select vdisk file="${disk}"`, 'detach vdisk'));
  work.music = path.join(mount, 'Music');
  await fs.mkdir(work.music);
  const host = await startHost(t, work);
  const relay = await startRelay(t);
  relay.uploadRate = 30e6;
  const { page } = await connect(t, host, { relay });

  const file = await makeFile(work.client, '五百.flac', 500 * MB);
  await upload(page, file);
  await until('传到 30%', async () => Number(/\d+/.exec((await row(page, 'uploads', '五百.flac')).status)?.[0]) >= 30);
  // 其他程序占满磁盘。留 40 MB：查完空间到占满之间上传还在写
  const { bavail, bsize } = await fs.statfs(mount);
  const filler = path.join(mount, 'filler.bin');
  execFileSync('fsutil', ['file', 'createnew', filler, String(bavail * bsize - 40 * MB)]);
  await status(page, 'uploads', '五百.flac', '失败：电脑磁盘空间不足（电脑需要保留 200 MB），请清理后重试');
  assert.deepEqual(await tree(work.music), []);
  assert.ok(host.running());

  await fs.rm(filler);
  relay.uploadRate = null;
  await press(page, 'uploads', '五百.flac', 'retry');
  await uploaded(page, '五百.flac', 60000);
  assert.equal(await sha256(path.join(work.music, '五百.flac')), await sha256(file));
});
