export const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

// 等到 check 返回真值；超时时报出最后看到的内容
export async function until(what, check, { timeout = 30000, every = 100, seen } = {}) {
  const end = Date.now() + timeout;
  for (;;) {
    const value = await check();
    if (value) return value;
    if (Date.now() >= end) {
      const last = seen ? `，最后看到：${JSON.stringify(await seen())}` : '';
      throw new Error(`${timeout / 1000} 秒内没有等到：${what}${last}`);
    }
    await sleep(every);
  }
}
