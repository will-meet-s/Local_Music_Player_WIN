// 启动测试宿主程序（tests/MusicShare.TestHost），并提供不经过网页的请求。每条用例各用一个，互不影响
import { spawn } from 'node:child_process';
import { once } from 'node:events';
import https from 'node:https';
import net from 'node:net';
import path from 'node:path';
import readline from 'node:readline';
import { fileURLToPath } from 'node:url';
import { later } from './cleanup.js';
import { locked } from './lock.js';

const here = path.dirname(fileURLToPath(import.meta.url));
const dll = process.env.WMP_TESTHOST ??
  path.join(here, '../../MusicShare.TestHost/bin/Release/net10.0-windows/MusicShare.TestHost.dll');

export function startHost(t, folders) {
  return locked(() => launch(t, folders));
}

// 软件每次开启都从 48760 起找第一个空的端口。别的用例结束后前面的端口会空出来，网址就变了，
// 所以重新开启时先把前面空着的端口占住
function samePort(url, action) {
  return locked(async () => {
    const holders = [];
    try {
      for (let port = 48760; port < Number(new URL(url).port) && port < 48770; port++) {
        const server = net.createServer();
        await new Promise((resolve) => server.once('error', resolve).listen(port, '0.0.0.0', resolve));
        holders.push(server);
      }
      return await action();
    } finally {
      await Promise.all(holders.map((server) => new Promise((resolve) => server.close(resolve))));
    }
  });
}

async function launch(t, { music, data }) {
  const child = spawn('dotnet', [dll, '--data-dir', data, '--folder', music, '--loopback', '8'],
    { stdio: ['pipe', 'pipe', 'inherit'] });
  const lines = readline.createInterface({ input: child.stdout })[Symbol.asyncIterator]();
  const next = async () => {
    const { value, done } = await lines.next();
    if (done) throw new Error('测试宿主程序已经退出');
    return JSON.parse(value);
  };
  const first = await next();
  if (first.error !== 'None') throw new Error(`测试宿主程序没有开启：${first.error}`);

  // 命令逐条发送，回应按顺序对应
  let last = Promise.resolve();
  const host = {
    pid: first.pid,
    url: first.url.replace(/\/$/, ''),
    code: first.code,
    music,
    data,
    command(text) {
      const result = last.then(() => {
        child.stdin.write(`${text}\n`);
        return next();
      });
      last = result.catch(() => {});
      return result;
    },
    // 关闭再开启：访问码会换
    async reopen() {
      const state = await samePort(host.url, async () => {
        await host.command('stop');
        return host.command('start');
      });
      host.code = state.code;
      host.url = state.addresses[0].url.replace(/\/$/, '');
      return state;
    },
    async kill() {
      if (child.exitCode !== null || child.signalCode !== null) return;
      child.kill('SIGKILL');
      await once(child, 'exit');
    },
    // 强制结束后重新启动，返回新的宿主程序
    restart: () => samePort(host.url, async () => {
      await host.kill();
      return launch(t, { music, data });
    }),
    running: () => child.exitCode === null && child.signalCode === null,
  };
  later(t, () => host.kill());
  return host;
}

// 一次 HTTPS 请求，读到响应头就返回。证书是自签名的。path 按原样发出，不像网址那样先整理
export function open(url, { method = 'GET', headers = {}, body, path: raw } = {}) {
  return new Promise((resolve, reject) => {
    const request = https.request(url, { method, headers, agent: false, rejectUnauthorized: false, ...(raw && { path: raw }) });
    request.on('response', (response) => resolve({ request, response }));
    request.on('error', reject);
    if (body?.pipe) body.on('error', reject).pipe(request);
    else request.end(body);
  });
}

export async function readAll(response) {
  const chunks = [];
  for await (const chunk of response) chunks.push(chunk);
  return Buffer.concat(chunks);
}

export async function send(url, options) {
  const { response } = await open(url, options);
  const body = await readAll(response);
  let json = null;
  try {
    json = JSON.parse(body.toString());
  } catch {
    // 不是 JSON
  }
  return { status: response.statusCode, headers: response.headers, body, json };
}

// 已登录的客户端，不经过网页
export class Api {
  constructor(host) {
    this.host = host;
    this.cookie = null;
  }

  static async login(host) {
    const api = new Api(host);
    const reply = await api.post('/api/login', { code: host.code });
    if (reply.status !== 204) throw new Error(`登录失败：${reply.status}`);
    api.cookie = reply.headers['set-cookie'][0].split(';')[0];
    return api;
  }

  headers(extra = {}) {
    return { Origin: this.host.url, 'X-WMP': '1', ...(this.cookie && { Cookie: this.cookie }), ...extra };
  }

  get(route) {
    return send(this.host.url + route, { headers: this.headers() });
  }

  post(route, value) {
    const body = value === undefined ? '' : JSON.stringify(value);
    return send(this.host.url + route, {
      method: 'POST',
      headers: this.headers({ 'Content-Type': 'application/json', 'Content-Length': Buffer.byteLength(body) }),
      body,
    });
  }

  upload(name, body, size = body.length, id = newId()) {
    return send(`${this.host.url}/api/uploads/${id}?name=${encodeURIComponent(name)}`,
      { method: 'PUT', headers: this.headers({ 'Content-Length': size }), body });
  }

  async songs() {
    const reply = await this.get('/api/songs');
    if (reply.status !== 200) throw new Error(`取歌曲列表失败：${reply.status}`);
    return reply.json.songs;
  }

  async register(name) {
    const song = (await this.songs()).find((s) => s.name === name);
    const id = newId();
    const reply = await this.post('/api/downloads', { song: song.id, transfer: id });
    return { id, url: this.host.url + reply.json.url, reply };
  }

  async state(id) {
    return (await this.get(`/api/transfers/${id}`)).json;
  }
}

export function newId() {
  return Array.from(crypto.getRandomValues(new Uint8Array(16)), (b) => b.toString(16).padStart(2, '0')).join('');
}
