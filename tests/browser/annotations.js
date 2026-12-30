// 在 GitHub Actions 上把失败的用例写成 annotations，不登录也能看到
export default async function* (source) {
  const failed = [];
  let passed = 0;
  let skipped = 0;
  for await (const { type, data } of source) {
    // 分组和文件本身不算
    const single = data?.name?.startsWith('TC-750-');
    if (type === 'test:pass' && single) data.skip === undefined ? passed++ : skipped++;
    // 分组、文件里有用例失败时不重复算；整个文件出错或超时要报出来，这时有的用例没有跑
    if (type === 'test:fail' && data.details.error?.failureType !== 'subtestsFailed') {
      failed.push(data);
    }
    if (type === 'test:diagnostic' && /限速|用了|查了|毫秒/.test(data.message)) yield line('notice', '记录', data.message);
  }
  yield line('notice', '网页自动测试', `${passed} 通过，${failed.length} 失败，${skipped} 跳过`);
  // 每一步最多显示 10 条
  for (const { name, details } of failed.slice(0, 9)) {
    const error = details.error.cause ?? details.error;
    yield line('error', name, String(error.stack ?? error).slice(0, 1500));
  }
}

const escape = (text) => text.replaceAll('%', '%25').replaceAll('\r', '').replaceAll('\n', '%0A');

function line(level, title, message) {
  return `::${level} title=${escape(title).replaceAll(':', '%3A').replaceAll(',', '%2C')}::${escape(message)}\n`;
}
