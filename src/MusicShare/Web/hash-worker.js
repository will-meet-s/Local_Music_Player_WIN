// 在单独的线程里分段算文件的 SHA-256：浏览器自带的接口要先把整个文件读进内存
importScripts('/sha256.umd.min.js');

const chunkSize = 4 * 1024 * 1024;

self.onmessage = async (event) => {
  try {
    const file = event.data;
    const hasher = await self.hashwasm.createSHA256();
    for (let offset = 0; offset < file.size; offset += chunkSize) {
      hasher.update(new Uint8Array(await file.slice(offset, offset + chunkSize).arrayBuffer()));
    }
    self.postMessage({ sha256: hasher.digest('hex') });
  } catch {
    self.postMessage({ error: 'unknown' });
  }
};
