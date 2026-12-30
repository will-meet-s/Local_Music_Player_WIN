// 网页上的错误文案（设计 2.4）。没有列出的错误码一律用 fallbackMessage，不把代码显示给用户
export const errorMessages = {
  bad_code_format: () => '请输入 6 位数字的访问码',
  wrong_code: (reply) => `访问码不对，还可以再试 ${reply.remaining} 次`,
  locked: (reply) => `输错次数太多，请 ${Math.ceil(reply.retryAfterSeconds / 60)} 分钟后再试`,
  not_authenticated: () => '需要重新输入访问码，请看电脑上软件显示的访问码',
  network: () => '传输中断，请检查网络，并确认电脑上的「网页传歌」已开启，再重试',
  unsupported_type: () => '已跳过：不支持这种格式。支持 mp3、m4a、aac、flac、wav、wma、aiff、aif、alac',
  too_large: () => '已跳过：文件超过 2 GB',
  empty_file: () => '已跳过：文件是空的（0 字节）',
  bad_name: () => '已跳过：文件名无法使用，请改名后重新选择',
  disk_full: () => '电脑磁盘空间不足（电脑需要保留 200 MB），请清理后重试',
  folder_unavailable: () => '音乐文件夹不可用，请在电脑上重新接好硬盘或另选文件夹，再重试',
  folder_readonly: () => '电脑上的音乐文件夹不允许写入，请在电脑上换一个文件夹',
  folder_switched: () => '电脑上已更换音乐文件夹，请刷新网页',
  file_missing: () => '电脑上已经没有这个文件，请刷新列表',
  not_confirmed: () => '没有开始下载。可能没有在浏览器里点确认，或点了取消。请重试',
  interrupted: () => '没有发完。可能是取消、断网或手机空间不足。浏览器如果自己续上，这里会更新',
  local_folder: () => '无法读取所选文件夹，请重新选择文件夹',
  local_space: () => '本设备存储空间不足，请清理后重试',
  local_write: () => '无法保存到所选文件夹，请重新选择文件夹后重试',
};

export const fallbackMessage = '操作没有成功，请刷新网页后重试';
