// 传输时保持屏幕常亮（Q-11）。浏览器不支持时什么都不做
let lock = null;
let wanted = false;

async function update() {
  if (!wanted) {
    await lock?.release().catch(() => {});
    return;
  }
  if (lock || !navigator.wakeLock || document.visibilityState !== 'visible') return;
  try {
    const acquired = await navigator.wakeLock.request('screen');
    lock = acquired;
    acquired.addEventListener('release', () => {
      if (lock === acquired) lock = null;
    });
    if (!wanted) await acquired.release();
  } catch {
    // 省电模式等情况下会被拒绝
  }
}

export function keepAwake(on) {
  wanted = on;
  update();
}

// 切到后台时系统会收回，回到前台时重新请求
document.addEventListener('visibilitychange', update);
