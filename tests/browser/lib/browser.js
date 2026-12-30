// 打开网页，读网页上显示的内容
import { chromium } from 'playwright-core';
import { sleep, until } from './wait.js';
import { later } from './cleanup.js';

// WMP_BROWSER：chrome、msedge 用本机安装的正式版；不设时用 Playwright 自带的 Chromium
const channel = process.env.WMP_BROWSER;

const agents = {
  // 夸克：有选文件夹的接口但不弹界面，每首都要用户确认
  quark: {
    userAgent: 'Mozilla/5.0 (Linux; Android 14; Pixel 8) AppleWebKit/537.36 (KHTML, like Gecko) Version/4.0 ' +
      'Chrome/123.0.0.0 Quark/7.4.5.680 Mobile Safari/537.36',
    data: { mobile: true, platform: 'Android', brands: [{ brand: 'Chromium', version: '123' }] },
  },
  firefox: {
    userAgent: 'Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:140.0) Gecko/20100101 Firefox/140.0',
    data: undefined,
  },
  // 电脑 Chrome：先选文件夹、直接存入
  chrome: {
    userAgent: undefined,
    data: { mobile: false, platform: 'Windows', brands: [{ brand: 'Google Chrome', version: '140' }] },
  },
};

// 在网页自己的脚本之前执行
function prepare({ data, saveDownloads }) {
  Object.defineProperty(Navigator.prototype, 'userAgentData', { configurable: true, get: () => data });

  // 网页交给浏览器下载时不真的下载，只记下地址，由脚本扮演下载程序（lib/phone.js）
  const click = HTMLAnchorElement.prototype.click;
  HTMLAnchorElement.prototype.click = function () {
    if (this.hasAttribute('download') && saveDownloads) window.wmpDownload({ url: this.href, time: Date.now() });
    else click.call(this);
  };

  // 选文件夹的界面自动化点不了，记下有没有被调用，返回浏览器内部的一个文件夹（lib/local.js）
  window.wmpPicked = 0;
  window.wmpFolder = 'wmp-test';
  window.showDirectoryPicker = async () => {
    window.wmpPicked++;
    if (window.wmpFolder === null) throw new DOMException('用户取消', 'AbortError');
    return (await navigator.storage.getDirectory()).getDirectoryHandle(window.wmpFolder, { create: true });
  };

  // 测试可以设 window.wmpFetch 来拦下网页发的请求。返回 undefined 表示照常发出
  const original = window.fetch;
  window.fetch = async (path, options) => {
    const response = await window.wmpFetch?.(path, options, original) ?? await original(path, options);
    // 网页读完回应、显示出列表之后再记
    if (path === '/api/songs') response.clone().text().then(() => setTimeout(() => { window.wmpListed = true; }, 50));
    return response;
  };
}

let shared = null;

function launchOptions() {
  return { channel, args: ['--no-first-run'] };
}

function contextOptions(kind, { relay, viewport }) {
  return {
    ignoreHTTPSErrors: true,
    userAgent: agents[kind].userAgent,
    viewport: viewport ?? { width: 900, height: 1200 },
    ...(relay && { proxy: relay.proxy }),
  };
}

// 一个独立的浏览器会话。profile 是目录时，关闭后用同一个目录能再打开
export async function openBrowser(t, host, { kind = 'quark', relay, viewport, profile, init } = {}) {
  let context;
  if (profile) {
    context = await chromium.launchPersistentContext(profile,
      { ...launchOptions(), ...contextOptions(kind, { relay, viewport }) });
  } else {
    shared ??= chromium.launch(launchOptions());
    context = await (await shared).newContext(contextOptions(kind, { relay, viewport }));
  }
  later(t, () => context.close());

  const session = { context, host, downloads: [], uploads: [], contents: [], errors: [], open: () => openPage(session) };
  await context.exposeFunction('wmpDownload', (value) => session.downloads.push(value));
  await context.addInitScript(prepare, { data: agents[kind].data, saveDownloads: true });
  if (init) await context.addInitScript(init);
  context.on('page', (page) => page.on('pageerror', (error) => session.errors.push(String(error))));
  context.on('request', (request) => {
    if (request.method() === 'PUT') session.uploads.push(request.url());
    // 直接存入取歌曲内容，记下歌曲编号
    const song = /\/api\/songs\/([0-9a-f]{32})\/content/.exec(request.url());
    if (song) session.contents.push(song[1]);
  });
  return session;
}

async function openPage(session) {
  const page = await session.context.newPage();
  await page.goto(session.host.url);
  await until('登录框或主界面', () => page.locator('#login, #connected').evaluateAll((all) => all.some((e) => !e.hidden)));
  return page;
}

export async function enterCode(page, code) {
  await page.fill('#code', code);
  await page.click('#login-button');
}

// 打开网页并登录，等歌曲列表核对完
export async function connect(t, host, options) {
  const session = await openBrowser(t, host, options);
  const page = await session.open();
  await enterCode(page, host.code);
  await page.locator('#connected').waitFor();
  session.page = page;
  await ready(page);
  return session;
}

// 等电脑算文件哈希的时限。计算在 Windows 上是后台优先级，构建机忙时 1 GB 可能要半分钟以上；网页自己允许 5 分钟
export const hashing = 120000;

// 歌曲列表取到、下载记录核对完
export async function ready(page) {
  await until('歌曲列表核对完', () => page.evaluate(() => {
    if (document.getElementById('connected').hidden || !window.wmpListed) return false;
    const own = !document.getElementById('own-download').hidden;
    return !own || !document.getElementById('select-all').textContent.startsWith('正在核对');
  }), { timeout: hashing, seen: () => page.locator('#message, #select-all, #songs-message').allTextContents() });
}

// 显示「电脑已发完」以后网页才写下载记录，写完会删掉 pending 里的这一条。马上刷新会打断它。
// 给了 size 就只等这个大小的
export async function recorded(page, size) {
  const left = async () => (await page.evaluate(() => new Promise((resolve, reject) => {
    const request = indexedDB.open('wmp');
    request.onerror = () => reject(request.error);
    request.onsuccess = () => {
      const db = request.result;
      // 两个库一起读，等前面写 downloaded 的也写完
      const pending = db.transaction(['pending', 'downloaded']).objectStore('pending').getAll();
      pending.onsuccess = () => resolve(pending.result);
      pending.onerror = () => reject(pending.error);
      db.close();
    };
  }))).filter((value) => size === undefined || value.size === size);
  await until('下载记录写完', async () => (await left()).length === 0, { timeout: hashing, seen: left });
}

export async function closeBrowsers() {
  await (await shared)?.close();
  shared = null;
}

// 上传队列或歌曲列表现在显示的内容
export function rows(page, list) {
  return page.locator(`#${list} > li`).evaluateAll((all) => all.map((row) => ({
    name: row.querySelector('.name').textContent,
    size: row.querySelector('.size').textContent,
    folder: row.querySelector('.subfolder')?.textContent ?? '',
    status: row.querySelector('.status').textContent,
    state: row.dataset.state,
    checked: row.querySelector('input')?.checked ?? false,
    buttons: [...row.querySelectorAll('button')].filter((b) => !b.hidden && !b.disabled).map((b) => b.textContent),
  })));
}

export async function row(page, list, name) {
  return (await rows(page, list)).find((r) => r.name === name);
}

function rowLocator(page, list, name) {
  const exact = new RegExp(`^${name.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')}$`);
  return page.locator(`#${list} > li`).filter({ has: page.locator('.name', { hasText: exact }) });
}

export function press(page, list, name, button) {
  return rowLocator(page, list, name).locator(`button.${button}`).click();
}

export function check(page, name) {
  return rowLocator(page, 'songs', name).locator('input').check();
}

// 等某一行的状态文字符合。text 是字符串时要完全相同
export async function status(page, list, name, text, timeout = 30000) {
  const matches = (value) => (typeof text === 'string' ? value === text : text.test(value ?? ''));
  await until(`「${name}」显示 ${text}`, async () => matches((await row(page, list, name))?.status),
    { timeout, seen: () => rows(page, list) });
}

export function upload(page, ...files) {
  return page.setInputFiles('#upload-files', files);
}

export const uploaded = (page, name, timeout) => status(page, 'uploads', name, '已上传完成', timeout);

// 上传进度到了这个百分比。电脑上有同样大小的歌时，要先算完哈希才开始传
export function progress(page, list, name, percent, timeout = hashing) {
  return until(`「${name}」传到 ${percent}%`, async () => {
    const found = /^传输中 (\d+)%$/.exec((await row(page, list, name))?.status ?? '');
    return found && Number(found[1]) >= percent;
  }, { timeout, every: 50, seen: () => rows(page, list) });
}

// 每隔一段时间记下状态，变化时才加一条
export function watchStatus(page, list, name, every = 200) {
  const seen = [];
  let running = true;
  async function look() {
    const now = await row(page, list, name).catch(() => null);
    const value = now ? now.status : '（不在列表里）';
    if (seen.at(-1)?.status !== value) seen.push({ time: Date.now(), status: value, buttons: now?.buttons ?? [] });
  }
  const loop = (async () => {
    while (running) {
      await look();
      await sleep(every);
    }
    await look();
  })();
  return {
    seen,
    texts: () => seen.map((s) => s.status),
    async stop() {
      running = false;
      await loop;
      return seen;
    },
  };
}
