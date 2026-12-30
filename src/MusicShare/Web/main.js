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
const uploads = createUploads({
  list: document.getElementById('uploads'),
  hint: document.getElementById('transfer-hint'),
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
  }
  if (!state.authenticated || !state.folderAvailable) songs.clear();
  else if (reload || songs.generation !== state.generation) songs.load();
  return state.authenticated;
}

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
