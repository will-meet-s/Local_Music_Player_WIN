import { getState, login } from './api.js';
import { errorText, isAccessCode } from './core.js';

const loginSection = document.getElementById('login');
const connectedSection = document.getElementById('connected');
const form = document.getElementById('login-form');
const input = document.getElementById('code');
const button = document.getElementById('login-button');
const message = document.getElementById('message');
const folderName = document.getElementById('folder-name');

// 文字一律用 textContent 写入（设计 5.5）
function showMessage(text) {
  message.textContent = text;
  message.hidden = !text;
}

async function refresh() {
  const state = await getState();
  if (state.error) {
    showMessage(errorText(state));
    loginSection.hidden = false;
    connectedSection.hidden = true;
    return;
  }
  loginSection.hidden = state.authenticated;
  connectedSection.hidden = !state.authenticated;
  if (state.authenticated) folderName.textContent = state.folderName;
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
  await refresh();
});

refresh();
