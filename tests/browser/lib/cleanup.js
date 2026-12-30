// 用例结束时按相反的顺序收拾：先关浏览器和宿主程序，最后删目录（Windows 上打开着的文件删不掉）
const stacks = new WeakMap();

export function later(t, action) {
  let stack = stacks.get(t);
  if (!stack) {
    stacks.set(t, stack = []);
    t.after(async () => {
      while (stack.length) {
        try {
          await stack.pop()();
        } catch (error) {
          t.diagnostic(`收拾时出错：${error.message}`);
        }
      }
    });
  }
  stack.push(action);
}
