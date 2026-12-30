// 直存浏览器的本地文件夹：记住选过的文件夹和算过的哈希（设计 3、4.6）
import { isAudioName } from './core.js';

let database = null;

function open() {
  database ??= new Promise((resolve, reject) => {
    const request = indexedDB.open('wmp', 1);
    request.onupgradeneeded = () => {
      request.result.createObjectStore('folder');
      request.result.createObjectStore('hashes', { keyPath: 'path' });
    };
    request.onsuccess = () => resolve(request.result);
    request.onerror = () => reject(request.error);
  });
  return database;
}

// 浏览器不让存时返回 undefined：只是下次要重新选、重新算
async function withStore(name, mode, action) {
  try {
    const db = await open();
    return await new Promise((resolve, reject) => {
      const transaction = db.transaction(name, mode);
      const request = action(transaction.objectStore(name));
      transaction.oncomplete = () => resolve(request.result);
      transaction.onabort = () => reject(transaction.error);
    });
  } catch {
    return undefined;
  }
}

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
