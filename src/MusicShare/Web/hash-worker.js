// 在单独的线程里分段算 SHA-256：浏览器自带的接口要先把整个文件读进内存。
// 收到文件就读完算出结果；收到 { chunk } 是下载中的一段内容，{ end } 时给出结果
importScripts('/sha256.umd.min.js');

const chunkSize = 4 * 1024 * 1024;

// 分段传来时用的。每条消息都等同一个 promise，处理顺序和收到的顺序一致
let stream = null;

async function hashFile(file) {
  const hasher = await self.hashwasm.createSHA256();
  for (let offset = 0; offset < file.size; offset += chunkSize) {
    hasher.update(new Uint8Array(await file.slice(offset, offset + chunkSize).arrayBuffer()));
  }
  self.postMessage({ sha256: hasher.digest('hex') });
}

self.onmessage = async ({ data }) => {
  try {
    if (data instanceof Blob) {
      await hashFile(data);
      return;
    }
    stream ??= self.hashwasm.createSHA256();
    const hasher = await stream;
    if (data.chunk) hasher.update(data.chunk);
    else self.postMessage({ sha256: hasher.digest('hex') });
  } catch {
    self.postMessage({ error: 'unknown' });
  }
};
