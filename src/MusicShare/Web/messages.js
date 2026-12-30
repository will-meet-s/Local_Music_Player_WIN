// 网页上的错误文案（设计 2.4）。没有列出的错误码一律用 fallbackMessage，不把代码显示给用户
export const errorMessages = {
  bad_code_format: () => '请输入 6 位数字的访问码',
  wrong_code: (reply) => `访问码不对，还可以再试 ${reply.remaining} 次`,
  locked: (reply) => `输错次数太多，请 ${Math.ceil(reply.retryAfterSeconds / 60)} 分钟后再试`,
  not_authenticated: () => '需要重新输入访问码，请看电脑上软件显示的访问码',
  network: () => '传输中断，请检查网络，并确认电脑上的「网页传歌」已开启，再重试',
};

export const fallbackMessage = '操作没有成功，请刷新网页后重试';
