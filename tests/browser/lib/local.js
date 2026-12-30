// 直接存入：选本地文件夹，查看里面的文件。用浏览器的私有存储代替真的文件夹（选择框自动化点不了）。
// 路径都从私有存储的最外层算起，用 / 分隔，例如 wmp-test/子/fmt.mp3
import path from 'node:path';
import { hashing, press, status } from './browser.js';
import { until } from './wait.js';

export const local = 'wmp-test';
export const missing = '未下载';
export const saved = '已下载';

// 下一次打开选择框时选哪个文件夹。null 表示用户点了取消
export const choose = (page, folder) => page.evaluate((name) => { window.wmpFolder = name; }, folder);

// 选文件夹，等比对完
export async function pick(page, folder = local) {
  await choose(page, folder);
  await page.click('#pick-folder');
  await until(`选好「${folder}」`, async () => await page.locator('#local-name').textContent() === folder);
  await compared(page);
}

export function compared(page) {
  return until('比对完', () => page.evaluate(() => document.getElementById('compare-progress').hidden &&
    !document.getElementById('select-all').disabled &&
    !document.querySelector('#songs > li[data-state=comparing]')),
  { timeout: hashing, seen: () => page.locator('#compare-progress, #songs-message').allTextContents() });
}

export async function recompare(page) {
  await page.evaluate(() => { window.wmpListed = false; });
  await page.click('#recompare');
  await until('列表重新取到', () => page.evaluate(() => window.wmpListed));
  await compared(page);
}

export const download = (page, name) => press(page, 'songs', name, 'download');
export const show = (page, name, text, timeout) => status(page, 'songs', name, text, timeout);

// 把电脑上的文件放进本地文件夹。as 是放到哪里
export async function put(page, file, as = `${local}/${path.basename(file)}`) {
  const input = await page.evaluateHandle(() => Object.assign(document.createElement('input'), { type: 'file' }));
  await input.setInputFiles(file);
  await input.evaluate(async (element, target) => {
    const parts = target.split('/');
    const name = parts.pop();
    let folder = await navigator.storage.getDirectory();
    for (const part of parts) folder = await folder.getDirectoryHandle(part, { create: true });
    const writable = await (await folder.getFileHandle(name, { create: true })).createWritable();
    await writable.write(element.files[0]);
    await writable.close();
  }, as);
}

// 文件夹里的全部文件，含临时文件：路径 → 大小和修改时间
export function files(page, folder = local) {
  return page.evaluate(async (name) => {
    const found = {};
    async function walk(directory, prefix) {
      for await (const [entry, handle] of directory.entries()) {
        if (handle.kind === 'directory') {
          await walk(handle, `${prefix}${entry}/`);
        } else {
          // 列出名字以后文件可能刚好被网页删掉（例如取消时删临时文件），这时当作没有这个文件
          const file = await handle.getFile().catch((error) => {
            if (error.name !== 'NotFoundError') throw error;
          });
          if (file) found[prefix + entry] = `${file.size} ${file.lastModified}`;
        }
      }
    }
    await walk(await (await navigator.storage.getDirectory()).getDirectoryHandle(name, { create: true }), '');
    return found;
  }, folder);
}

export const names = async (page, folder) => Object.keys(await files(page, folder)).sort();

const open = async (target) => {
  const parts = target.split('/');
  const name = parts.pop();
  let folder = await navigator.storage.getDirectory();
  for (const part of parts) folder = await folder.getDirectoryHandle(part);
  return { folder, name };
};

export function remove(page, target) {
  return page.evaluate(`(${open})(${JSON.stringify(target)}).then(({ folder, name }) => folder.removeEntry(name))`);
}

// 改 1 个字节，大小不变，修改时间会更新
export function flip(page, target, at = 1000) {
  return page.evaluate(`(${open})(${JSON.stringify(target)}).then(async ({ folder, name }) => {
    const handle = await folder.getFileHandle(name);
    const [old] = new Uint8Array(await (await handle.getFile()).slice(${at}, ${at + 1}).arrayBuffer());
    const writable = await handle.createWritable({ keepExistingData: true });
    await writable.write({ type: 'write', position: ${at}, data: new Uint8Array([old ^ 1]) });
    await writable.close();
  })`);
}

// 分段算，大文件不会一次读进内存。结果和 Node 算的比，所以借用网页的计算程序没有关系
export function sha256(page, target) {
  return page.evaluate(`(${open})(${JSON.stringify(target)}).then(async ({ folder, name }) => {
    const file = await (await folder.getFileHandle(name)).getFile();
    const worker = new Worker('/hash-worker.js');
    try {
      return await new Promise((resolve, reject) => {
        worker.onmessage = ({ data }) => (data.sha256 ? resolve(data.sha256) : reject(new Error('没有算出哈希')));
        worker.onerror = () => reject(new Error('没有算出哈希'));
        worker.postMessage(file);
      });
    } finally {
      worker.terminate();
    }
  })`);
}
