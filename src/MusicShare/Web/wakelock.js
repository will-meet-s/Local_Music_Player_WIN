// 传输时保持屏幕常亮（Q-11）。浏览器不支持时什么都不做
// 上传和下载会同时进行，按使用者记：全部放开了才释放
const users = new Set();
let lock = null;
let requesting = false;

async function update() {
  if (!users.size) {
    await lock?.release().catch(() => {});
    return;
  }
  if (lock || requesting || !navigator.wakeLock || document.visibilityState !== 'visible') return;
  requesting = true;
  try {
    const acquired = await navigator.wakeLock.request('screen');
    lock = acquired;
    acquired.addEventListener('release', () => {
      if (lock === acquired) lock = null;
    });
    if (!users.size) await acquired.release();
  } catch {
    // 省电模式等情况下会被拒绝
  } finally {
    requesting = false;
  }
}

export function keepAwake(user, on) {
  if (on) users.add(user);
  else users.delete(user);
  update();
}

// 切到后台时系统会收回，回到前台时重新请求
document.addEventListener('visibilitychange', update);
