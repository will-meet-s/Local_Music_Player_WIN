// 测试数据（用例 0.4 节）和文件检查
import { createHash, randomBytes } from 'node:crypto';
import { createReadStream } from 'node:fs';
import fs from 'node:fs/promises';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { later } from './cleanup.js';
import { until } from './wait.js';

export const MB = 1024 * 1024;
export const GB = 1024 * MB;
export const formats = ['mp3', 'm4a', 'aac', 'flac', 'wav', 'wma', 'aiff', 'aif', 'alac'];

// 放在磁盘上：有的系统的临时目录在内存里，放不下 1 GB 的文件
const root = process.env.WMP_TEST_TEMP ?? path.join(path.dirname(fileURLToPath(import.meta.url)), '../.tmp');

// 一条用例的目录：music 是音乐文件夹，client 放要上传的文件，data 是软件的数据目录
export async function workspace(t) {
  await fs.mkdir(root, { recursive: true });
  const base = await fs.mkdtemp(path.join(root, 'tc-'));
  const work = { base };
  for (const name of ['music', 'client', 'data']) await fs.mkdir(work[name] = path.join(base, name));
  later(t, () => fs.rm(base, { recursive: true, force: true, maxRetries: 20, retryDelay: 200 }));
  return work;
}

// 大文件只写头、中、尾三处随机内容，其余是空洞，省时间；大小和哈希照样能区分
export async function makeFile(folder, name, size) {
  const file = path.join(folder, name);
  await fs.mkdir(path.dirname(file), { recursive: true });
  if (size <= 128 * MB) {
    await fs.writeFile(file, randomBytes(size));
    return file;
  }
  const handle = await fs.open(file, 'w');
  try {
    await handle.truncate(size);
    for (const at of [0, Math.floor(size / 2), size - 64]) await handle.write(randomBytes(64), 0, 64, at);
  } finally {
    await handle.close();
  }
  return file;
}

// 用例里的编号 → 文件
export const data = {
  A: (folder) => makeFile(folder, '测试歌A.mp3', 5 * MB),
  B: (folder) => makeFile(folder, '测试歌A.mp3', 5 * MB + 1000),
  B2: (folder) => makeFile(folder, '新歌B.mp3', 6 * MB),
  B3: (folder) => makeFile(folder, '测试歌A.mp3', 5 * MB + 2000),
  D: (folder) => makeFile(folder, '新歌D.flac', 30 * MB),
  G1: (folder) => makeFile(folder, '大文件1.flac', GB),
  G2: (folder) => makeFile(folder, '大文件2.flac', GB),
  fmt: (folder, extension) => makeFile(folder, `fmt.${extension}`, 3 * MB),
};

// 改名音乐文件夹。Windows 上里面有文件正打开着时改不了，等它关上
export async function rename(from, to) {
  await until(`改名 ${from}`, () => fs.rename(from, to).then(() => true, (error) => {
    if (error.code !== 'EPERM' && error.code !== 'EBUSY' && error.code !== 'EACCES') throw error;
    return false;
  }), { timeout: 10000 });
}

export async function sha256(file) {
  const hash = createHash('sha256');
  for await (const chunk of createReadStream(file, { highWaterMark: 4 * MB })) hash.update(chunk);
  return hash.digest('hex');
}

// 文件夹里的全部文件（含隐藏的和临时文件），相对路径，用 / 分隔
export async function tree(folder) {
  const entries = await fs.readdir(folder, { recursive: true, withFileTypes: true });
  return entries.filter((e) => !e.isDirectory())
    .map((e) => path.relative(folder, path.join(e.parentPath, e.name)).replaceAll('\\', '/')).sort();
}

// 每个文件的大小、修改时间和哈希，用来确认没有被动过
export async function fingerprint(folder) {
  const result = {};
  for (const name of await tree(folder)) {
    const file = path.join(folder, name);
    const { size, mtimeMs } = await fs.stat(file);
    result[name] = `${size} ${mtimeMs} ${await sha256(file)}`;
  }
  return result;
}
