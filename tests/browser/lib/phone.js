// 扮演手机浏览器的下载程序：带着网页的 Cookie 直接取下载地址。
// 夸克的顺序：先读一下就断开（用户还没确认），确认后再整首或分段来取（设计 4.12）
import { createHash } from 'node:crypto';
import { open, readAll } from './host.js';
import { sleep, until } from './wait.js';

export class Phone {
  constructor(session) {
    this.session = session;
    this.used = 0;
  }

  async headers(extra) {
    const cookies = await this.session.context.cookies(this.session.host.url);
    return { Cookie: cookies.map((c) => `${c.name}=${c.value}`).join('; '), ...extra };
  }

  // 等网页打开下一个下载地址
  async next(name, timeout = 30000) {
    const found = await until(`网页打开「${name}」的下载地址`, () => this.session.downloads[this.used], { timeout });
    if (!decodeURIComponent(found.url).endsWith(`/${name}`)) {
      throw new Error(`应当打开「${name}」，实际是 ${decodeURIComponent(found.url)}`);
    }
    this.used++;
    return found.url;
  }

  async get(url, range, headers) {
    const { response } = await open(url, { headers: headers ?? await this.headers(range && { Range: range }) });
    response.on('error', () => {});
    return response;
  }

  // 用户还没确认：读到响应头就断开。要在 3 秒以内，否则电脑会当成开始下载了
  async probe(url) {
    // 向浏览器要 Cookie 在忙的机器上可能很久，这时电脑还没收到请求，不算在内
    const headers = await this.headers();
    const began = Date.now();
    const response = await this.get(url, null, headers);
    if (response.statusCode !== 200) throw new Error(`读响应头：${response.statusCode}`);
    response.destroy();
    const took = Date.now() - began;
    // 电脑发现断开以后仍应当是等待确认
    await sleep(200);
    const state = await this.state(url);
    if (state === 'waiting') return;
    // 3 秒从电脑收到请求算起，这边量到的只会更长：接近 3 秒时分不清是谁的问题
    if (took > 2500) throw new Error(`脚本过了 ${took} 毫秒才断开，电脑端的状态是 ${state}：机器太忙，这次结果不算`);
    throw new Error(`${took} 毫秒就断开了，电脑端的状态却是 ${state}`);
  }

  // 取一段，返回内容的哈希和长度
  async take(url, range) {
    const response = await this.get(url, range);
    const hash = createHash('sha256');
    let length = 0;
    let last = Date.now();
    // 中途最长停了多久。超过 10 秒网页就会显示没有发完
    let pause = 0;
    for await (const chunk of response) {
      pause = Math.max(pause, Date.now() - last);
      hash.update(chunk);
      length += chunk.length;
      last = Date.now();
    }
    return { status: response.statusCode, length, sha256: hash.digest('hex'), pause };
  }

  // 确认下载：先读一下断开，再整首取完
  async save(url) {
    await this.probe(url);
    return this.take(url);
  }

  // 从头取这么多字节就停下，连接还开着。返回断开用的函数
  async part(url, bytes) {
    const response = await this.get(url);
    let length = 0;
    let stopAt = bytes;
    await new Promise((resolve, reject) => {
      response.on('data', (chunk) => {
        length += chunk.length;
        if (length >= stopAt) {
          response.pause();
          resolve();
        }
      });
      response.on('end', () => reject(new Error('没到要停的位置就取完了')));
      response.on('close', () => reject(new Error('没到要停的位置连接就断了')));
    });
    return {
      received: length,
      closed: () => response.destroyed,
      stop: () => response.destroy(),
      // 接着取完
      async rest() {
        stopAt = Infinity;
        const closed = response.destroyed || new Promise((resolve) => response.once('close', resolve));
        response.resume();
        await closed;
        return length;
      },
    };
  }

  // 应当被拒绝的请求，返回状态码。没被拒绝时不取内容，免得算成下载完
  async refused(url) {
    const response = await this.get(url);
    response.destroy();
    return response.statusCode;
  }

  // 电脑端记录的状态
  async state(url) {
    const { origin, pathname } = new URL(url);
    const response = await this.get(`${origin}/api/transfers/${pathname.split('/')[3]}`);
    return JSON.parse(await readAll(response)).state;
  }
}
