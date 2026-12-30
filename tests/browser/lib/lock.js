// 几个测试文件同时跑时，宿主程序依次占用端口。关闭再开启的空档里端口可能被别的用例拿走，网址就变了，
// 所以开启、重新开启都在同一把锁里进行。锁是一个目录，跨进程有效
import fs from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { sleep } from './wait.js';

const folder = path.join(os.tmpdir(), 'wmp-browser-tests.lock');
const stale = 60000;

export async function locked(action) {
  for (;;) {
    try {
      await fs.mkdir(folder);
      break;
    } catch (error) {
      if (error.code !== 'EEXIST' && error.code !== 'EPERM') throw error;
      const info = await fs.stat(folder).catch(() => null);
      // 上次被强制结束时没放开
      if (info && Date.now() - info.mtimeMs > stale) await fs.rmdir(folder).catch(() => {});
      await sleep(50);
    }
  }
  try {
    return await action();
  } finally {
    await fs.rmdir(folder).catch(() => {});
  }
}
