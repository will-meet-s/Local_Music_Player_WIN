// 直存浏览器的本地文件夹：记住选过的文件夹和算过的哈希，写入新下载的歌（设计 3、4.6、v1.3.14）
import { foldName, isAudioName, uniqueName } from './core.js';
import { withStore } from './db.js';

export function savedFolder() {
  return withStore('folder', 'readonly', (store) => store.get('folder'));
}

// 换了文件夹，原来的哈希按相对路径记的，不能再用
export async function saveFolder(handle) {
  await withStore('hashes', 'readwrite', (store) => store.clear());
  await withStore('folder', 'readwrite', (store) => store.put(handle, 'folder'));
}

// 递归列出音频文件。读不了的文件和子文件夹跳过；所选文件夹本身读不了时抛出
export async function listAudioFiles(folder, signal) {
  const files = [];
  async function walk(directory, prefix) {
    for await (const [name, handle] of directory.entries()) {
      signal.throwIfAborted();
      try {
        if (handle.kind === 'directory') {
          await walk(handle, `${prefix}${name}/`);
        } else if (isAudioName(name)) {
          files.push({ path: prefix + name, size: (await handle.getFile()).size, handle });
        }
      } catch {
        signal.throwIfAborted();
      }
    }
  }
  await walk(folder, '');
  return files;
}

// 一次比对用一个：算本地文件的哈希，大小和修改时间没变的用上次的结果。读不了时返回 null
export function createLocalHasher(signal) {
  let worker = null;

  function compute(file) {
    return new Promise((resolve) => {
      worker ??= new Worker('/hash-worker.js');
      const done = (result) => {
        signal.removeEventListener('abort', done);
        resolve(result);
      };
      signal.addEventListener('abort', done);
      worker.onmessage = (event) => done(event.data);
      worker.onerror = () => {
        worker.terminate();
        worker = null;
        done({});
      };
      worker.postMessage(file);
    });
  }

  async function hash({ path, handle }) {
    let file;
    try {
      file = await handle.getFile();
    } catch {
      return null;
    }
    const cached = await withStore('hashes', 'readonly', (store) => store.get(path));
    if (cached && cached.size === file.size && cached.modified === file.lastModified) return cached.sha256;

    const { sha256 } = await compute(file);
    signal.throwIfAborted();
    if (!sha256) return null;
    await withStore('hashes', 'readwrite',
      (store) => store.put({ path, size: file.size, modified: file.lastModified, sha256 }));
    return sha256;
  }

  return { hash, close: () => worker?.terminate() };
}

// files 里内容相同的那一个，没有时返回 null。expected 给出要找的哈希：
// 电脑要现算整首，所以没有同样大小的文件时不调用（设计 v1.3.15）
export async function findSame(files, size, expected, signal) {
  const sameSize = files.filter((file) => file.size === size);
  if (!sameSize.length) return null;
  const sha256 = await expected();
  const hasher = createLocalHasher(signal);
  try {
    for (const file of sameSize) {
      if (await hasher.hash(file) === sha256) return file;
    }
    return null;
  } finally {
    hasher.close();
  }
}

// 边收边算下载内容的哈希。finish 在没算出来时返回 null
export function createStreamHasher() {
  const worker = new Worker('/hash-worker.js');
  const result = new Promise((resolve) => {
    worker.onmessage = (event) => resolve(event.data.sha256 ?? null);
    worker.onerror = () => resolve(null);
  });
  return {
    add(bytes) {
      const chunk = bytes.slice();
      worker.postMessage({ chunk }, [chunk.buffer]);
    },
    finish() {
      worker.postMessage({ end: true });
      return result;
    },
    close: () => worker.terminate(),
  };
}

// 记下刚存进去的歌的哈希，下次比对不用再读
export async function rememberHash(path, handle, sha256) {
  const file = await handle.getFile();
  await withStore('hashes', 'readwrite',
    (store) => store.put({ path, size: file.size, modified: file.lastModified, sha256 }));
}

// 临时文件只能放在所选文件夹的最外层：沿用授权时，在子文件夹里改名会被浏览器拒绝（设计 4.6）
const partName = (id) => `wmp-${id}.part`;
// Chrome 写入时另有 .crswap 交换文件
const leftover = /^wmp-([0-9a-f]{32})\.part(\.\d+)?(\.crswap)?$/;
const partLockName = (id) => `wmp-part-${id}`;

// 每首从建临时文件到结束一直拿着它的锁（v1.3.14 第 3 条）
export function partLock(id, action) {
  return navigator.locks.request(partLockName(id), action);
}

export async function createPart(directory, id) {
  const handle = await directory.getFileHandle(partName(id), { create: true });
  return { handle, writable: await handle.createWritable() };
}

export function removePart(directory, id) {
  return directory.removeEntry(partName(id)).catch(() => {});
}

// 清掉以前没写完的。别的标签页正在写的拿不到锁，跳过
export async function cleanLeftovers(directory) {
  try {
    const found = [];
    for await (const [name, handle] of directory.entries()) {
      const id = handle.kind === 'file' && leftover.exec(name)?.[1];
      if (id) found.push({ name, id });
    }
    for (const { name, id } of found) {
      await navigator.locks.request(partLockName(id), { ifAvailable: true },
        (lock) => lock && directory.removeEntry(name).catch(() => {}));
    }
  } catch {
    // 读不了的话下次再清
  }
}

// 把临时文件改成歌名，同名的不覆盖。beforeMove 返回 false 时不改名，这里返回 null。
// 改名只写在这里（v1.3.14 第 2 条）：失败时不换别的写法，直接写成歌名会留下不完整的歌
export function keepAs(directory, handle, wanted, beforeMove) {
  // 从取名到改名完不能让别的标签页插进来
  return navigator.locks.request('wmp-name', async () => {
    const taken = new Set();
    for await (const name of directory.keys()) taken.add(foldName(name));
    const name = uniqueName(wanted, taken);
    if (!beforeMove()) return null;
    await handle.move(name);
    return name;
  });
}
