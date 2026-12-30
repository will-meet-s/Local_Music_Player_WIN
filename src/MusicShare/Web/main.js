import { getState, login } from './api.js';
import { errorText, isAccessCode } from './core.js';
import { createSongs } from './songs.js';
import { createUploads } from './upload.js';

const loginSection = document.getElementById('login');
const connectedSection = document.getElementById('connected');
const form = document.getElementById('login-form');
const input = document.getElementById('code');
const button = document.getElementById('login-button');
const message = document.getElementById('message');
const folderName = document.getElementById('folder-name');
const picker = document.getElementById('upload-files');
const recoverInterval = 5000;
// 上一次问状态没问到
let offline = false;
let unavailable = false;
let checking = false;
const uploads = createUploads({
  list: document.getElementById('uploads'),
  hint: document.getElementById('transfer-hint'),
  retryAll: document.getElementById('retry-uploads'),
  onUnauthorized: () => refresh(),
});

const songs = createSongs({
  list: document.getElementById('songs'),
  message: document.getElementById('songs-message'),
  local: {
    section: document.getElementById('local'),
    current: document.getElementById('local-current'),
    name: document.getElementById('local-name'),
    resume: document.getElementById('resume-folder'),
    pick: document.getElementById('pick-folder'),
    recompare: document.getElementById('recompare'),
    progress: document.getElementById('compare-progress'),
  },
  own: {
    section: document.getElementById('own-download'),
    quarkNote: document.getElementById('quark-note'),
    selectAll: document.getElementById('select-all'),
    downloadSelected: document.getElementById('download-selected'),
    hint: document.getElementById('download-hint'),
    message: document.getElementById('download-message'),
    retryAll: document.getElementById('retry-downloads'),
  },
  onUnauthorized: () => refresh(),
  onReload: () => refresh(true),
});

// 文字一律用 textContent 写入（设计 5.5）
function showMessage(text) {
  message.textContent = text;
  message.hidden = !text;
}

// 返回现在是否已登录。歌曲列表在文件夹换过或要求重读时才重新取
async function refresh(reload = false) {
  const state = await getState();
  const wasOffline = offline;
  offline = Boolean(state.error);
  if (state.error) {
    showMessage(errorText(state));
    // 已经连上的页面保留（设计 v1.3.9）：会话多半还有效，退回登录框会打断正在进行的传输
    if (connectedSection.hidden) loginSection.hidden = false;
    return false;
  }
  loginSection.hidden = state.authenticated;
  connectedSection.hidden = !state.authenticated;
  if (state.authenticated) {
    folderName.textContent = state.folderName;
    // 文件夹不可用时不能上传
    picker.disabled = !state.folderAvailable;
    showMessage(state.folderAvailable ? '' : errorText({ error: 'folder_unavailable' }));
  } else if (wasOffline) {
    showMessage('');
  }
  unavailable = state.authenticated && !state.folderAvailable;
  if (!state.authenticated || !state.folderAvailable) songs.clear();
  else if (reload || (songs.generation !== state.generation && !songs.loading)) songs.load();
  return state.authenticated;
}

// 问一次状态，连上了再问结果不明的上传（设计 4.11）。下载自己会按编号查
async function catchUp() {
  checking = true;
  try {
    if (await refresh()) uploads.recover();
  } finally {
    checking = false;
  }
}

// 有结果不明的、连不上、列表没取到或文件夹不可用时，在前台每 5 秒问一次（设计 4.11、v1.3.11）
setInterval(() => {
  if (checking || document.visibilityState !== 'visible') return;
  // 停在登录框时没有要接着办的
  if (connectedSection.hidden && !offline) return;
  if (offline || unavailable || songs.failed || uploads.unresolved()) catchUp();
}, recoverInterval);

// 切到后台再回来、网络刚恢复：马上问一次，不等下一轮（设计 4.7）
async function comeBack() {
  if (document.visibilityState !== 'visible' || checking) return;
  await catchUp();
  uploads.resume();
}

document.addEventListener('visibilitychange', comeBack);
window.addEventListener('online', comeBack);

form.addEventListener('submit', async (event) => {
  event.preventDefault();
  const code = input.value.trim();
  // 格式不对直接提示，不发请求
  if (!isAccessCode(code)) {
    showMessage(errorText({ error: 'bad_code_format' }));
    return;
  }

  button.disabled = true;
  showMessage('');
  const reply = await login(code);
  button.disabled = false;

  if (reply.error) {
    showMessage(errorText(reply));
    return;
  }
  input.value = '';
  // 访问码对了却仍是未登录：浏览器没有存下 Cookie。不能只回到空的登录框
  if (!(await refresh()) && message.hidden) showMessage(errorText({ error: 'unknown' }));
});

picker.addEventListener('change', () => {
  uploads.add(picker.files);
  // 清掉选择，同一个文件可以再选一次
  picker.value = '';
});

refresh();
