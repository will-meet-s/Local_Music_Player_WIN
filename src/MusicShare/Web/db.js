// 浏览器里存的数据（设计 3）。按访问地址隔离
let database = null;

// 仓库名和主键
const stores = {
  folder: undefined,
  hashes: { keyPath: 'path' },
  downloaded: { keyPath: 'sha256' },
  pending: { keyPath: 'transfer' },
};

function open() {
  database ??= new Promise((resolve, reject) => {
    const request = indexedDB.open('wmp', 2);
    request.onupgradeneeded = () => {
      for (const [name, options] of Object.entries(stores)) {
        if (!request.result.objectStoreNames.contains(name)) request.result.createObjectStore(name, options);
      }
    };
    request.onsuccess = () => resolve(request.result);
    request.onerror = () => reject(request.error);
  });
  return database;
}

// 浏览器不让存时返回 undefined：照常使用，只是下次记不得
export async function withStore(name, mode, action) {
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
