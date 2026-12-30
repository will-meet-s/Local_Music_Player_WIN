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
  let acquired;
  try {
    acquired = await navigator.wakeLock.request('screen');
  } catch {
    // 省电模式等情况下会被拒绝
    return;
  } finally {
    requesting = false;
  }
  lock = acquired;
  acquired.addEventListener('release', () => {
    if (lock === acquired) lock = null;
    // 放开要一点时间，这期间可能又有人要用
    update();
  });
  // 请求期间使用者已经都放开了
  if (!users.size) update();
}

export function keepAwake(user, on) {
  if (on) users.add(user);
  else users.delete(user);
  update();
}

// 切到后台时系统会收回，回到前台时重新请求
document.addEventListener('visibilitychange', update);
