import { test } from 'node:test';
import assert from 'node:assert/strict';

// wakelock.js 只用到这两样，导入前先放好假的
let visibility = 'visible';
let onVisibilityChange = () => {};
const locks = [];
const held = () => locks.filter((l) => !l.released).length;
Object.defineProperty(globalThis, 'document', {
  configurable: true,
  value: {
    get visibilityState() { return visibility; },
    addEventListener: (name, handler) => { if (name === 'visibilitychange') onVisibilityChange = handler; },
  },
});
Object.defineProperty(globalThis, 'navigator', {
  configurable: true,
  value: {
    wakeLock: {
      async request() {
        const listeners = [];
        const lock = {
          released: false,
          addEventListener: (name, handler) => listeners.push(handler),
          // 真实的锁不是马上放完的
          async release() {
            await new Promise((resolve) => setTimeout(resolve, 5));
            if (lock.released) return;
            lock.released = true;
            listeners.forEach((l) => l());
          },
        };
        locks.push(lock);
        return lock;
      },
    },
  },
});

const { keepAwake } = await import('../../src/MusicShare/Web/wakelock.js');
const settle = () => new Promise((resolve) => setTimeout(resolve, 30));
// 只让拿锁的请求完成，不等释放
const acquired = () => new Promise((resolve) => setImmediate(resolve));

test('一方传完时另一方还在传，屏幕保持常亮', async () => {
  keepAwake('upload', true);
  keepAwake('download', true);
  await settle();
  // 两方几乎同时开始也只能拿一把锁，否则有一把永远放不掉
  assert.equal(held(), 1);

  keepAwake('upload', false);
  await settle();
  assert.equal(held(), 1);

  keepAwake('download', false);
  await settle();
  assert.equal(held(), 0);
});

test('同一方重复请求只算一次', async () => {
  keepAwake('upload', true);
  keepAwake('upload', true);
  await settle();
  keepAwake('upload', false);
  await settle();
  assert.equal(held(), 0);
});

test('刚请求就放开时不留下锁', async () => {
  keepAwake('upload', true);
  keepAwake('upload', false);
  await settle();
  assert.equal(held(), 0);
});

test('回到前台时还在传就重新请求', async () => {
  keepAwake('upload', true);
  await settle();
  // 切到后台时系统收回
  visibility = 'hidden';
  await locks.at(-1).release();
  onVisibilityChange();
  await settle();
  assert.equal(held(), 0);

  visibility = 'visible';
  onVisibilityChange();
  await settle();
  assert.equal(held(), 1);
  keepAwake('upload', false);
  await settle();
  assert.equal(held(), 0);
});

test('一方刚放开、锁还没放完时另一方开始，仍保持常亮', async () => {
  keepAwake('upload', true);
  await settle();
  keepAwake('upload', false);
  keepAwake('download', true);
  await settle();
  assert.equal(held(), 1);
  keepAwake('download', false);
  await settle();
  assert.equal(held(), 0);
});

test('刚拿到就要放开、还没放完时又有人用，仍保持常亮', async () => {
  keepAwake('upload', true);
  keepAwake('upload', false);
  await acquired();
  keepAwake('download', true);
  await settle();
  assert.equal(held(), 1);
  keepAwake('download', false);
  await settle();
  assert.equal(held(), 0);
});
