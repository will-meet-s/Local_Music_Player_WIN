// 电脑上的歌曲列表。直存浏览器和本地文件夹比对（设计 4.6），其他浏览器在这里下载（4.12）。状态文字和判断在 core.js
import { getSongHashes, getSongs } from './api.js';
import {
  batches, downloadBusy, downloadText, errorText, formatSize, groupBySize, isDirectStore, isQuark, selectAll, songText,
} from './core.js';
import { createDownloads } from './downloads.js';
import { createLocalHasher, listAudioFiles, savedFolder, saveFolder } from './folder.js';

const permissionMode = { mode: 'readwrite' };

export function createSongs({ list, message, local, own, onUnauthorized, onReload }) {
  const direct = isDirectStore({
    hasPicker: 'showDirectoryPicker' in window,
    userAgentData: navigator.userAgentData,
    finePointer: matchMedia('(pointer: fine)').matches,
  });
  let songs = [];
  let generation = null;
  let loads = 0;
  // 已经可以读的本地文件夹
  let folder = null;
  // 记住的文件夹，还要用户点一下授权
  let remembered = null;
  let comparing = null;
  // 列表正在取、上次没取到
  let loading = false;
  let loadFailed = false;
  // 自带下载的浏览器：勾选的歌
  const selected = new Set();
  let checking = false;
  const downloads = direct ? null : createDownloads({
    hint: own.hint,
    onChange: (songId) => {
      for (const song of songs) if (songId === undefined || song.id === songId) renderDownload(song);
      renderToolbar();
    },
    onMessage: (text) => {
      own.message.textContent = text;
      own.message.hidden = !text;
    },
    onUnauthorized,
  });

  function showMessage(text) {
    message.textContent = text;
    message.hidden = !text;
  }

  function showProgress(text) {
    local.progress.textContent = text;
    local.progress.hidden = !text;
  }

  function showFolder() {
    local.name.textContent = folder?.name ?? '';
    local.current.hidden = !folder;
    local.resume.textContent = remembered ? `继续使用「${remembered.name}」` : '';
    local.resume.hidden = !remembered;
    local.pick.textContent = folder || remembered ? '更换' : '选择本地文件夹';
    local.recompare.hidden = !folder;
  }

  function fail(reply) {
    showMessage(errorText(reply));
    if (reply.error === 'not_authenticated') onUnauthorized();
  }

  function setState(song, state) {
    song.state = state;
    song.status.textContent = songText(song);
    song.row.dataset.state = state ?? '';
  }

  // 文件名和文件夹名一律用 textContent 写入（设计 5.5）
  function element(className, text, tag = 'span') {
    const node = document.createElement(tag);
    node.className = className;
    node.textContent = text;
    return node;
  }

  function button(className, text, action) {
    const node = element(className, text, 'button');
    node.type = 'button';
    node.addEventListener('click', action);
    return node;
  }

  function renderDownload(song) {
    const item = downloads.items.get(song.id);
    const busy = downloadBusy(item);
    song.status.textContent = downloadText(item, downloads.downloaded.has(song.id));
    song.row.dataset.state = item?.state ?? '';
    song.checkbox.disabled = busy;
    if (busy) selected.delete(song.id);
    song.checkbox.checked = selected.has(song.id);
    song.progress.hidden = item?.state !== 'sending';
    song.progress.max = song.size;
    song.progress.value = item?.sent ?? 0;
    song.download.hidden = busy || item?.state === 'failed';
    song.cancel.hidden = !busy;
    song.cancel.disabled = Boolean(item?.cancelling);
    song.retry.hidden = item?.state !== 'failed';
  }

  function renderToolbar() {
    own.selectAll.disabled = checking || !songs.length;
    if (!checking) own.selectAll.textContent = '全选';
    own.downloadSelected.disabled = !selected.size;
    own.downloadSelected.textContent = selected.size ? `下载所选（${selected.size} 首）` : '下载所选';
    own.retryAll.hidden = !failedSongs().length;
  }

  function failedSongs() {
    return songs.filter((song) => downloads.items.get(song.id)?.state === 'failed');
  }

  function createSong({ id, name, size, folder: subfolder }) {
    const song = { id, name, size, state: null, row: document.createElement('li'), status: element('status', '') };
    const details = [element('size', formatSize(size)), element('subfolder', subfolder), song.status];
    if (direct) {
      song.row.append(element('name', name), ...details);
      return song;
    }

    const title = element('name', '', 'label');
    song.checkbox = document.createElement('input');
    song.checkbox.type = 'checkbox';
    song.checkbox.addEventListener('change', () => {
      if (song.checkbox.checked) selected.add(id);
      else selected.delete(id);
      renderToolbar();
    });
    title.append(song.checkbox, element('', name));
    song.progress = document.createElement('progress');
    song.download = button('download', '下载', () => downloads.start([song]));
    song.cancel = button('cancel', '取消', () => downloads.cancel(song));
    song.retry = button('retry', '重试', () => downloads.retry(song));
    song.row.append(title, ...details, song.progress, song.download, song.cancel, song.retry);
    renderDownload(song);
    return song;
  }

  // 认出下载过的歌。没核对完时不能全选（设计 4.12）
  async function check() {
    const current = loads;
    checking = true;
    own.selectAll.textContent = '正在核对';
    renderToolbar();
    const error = await downloads.check(songs, (done, total) => {
      own.selectAll.textContent = `正在核对 ${done}/${total}`;
    }, () => current !== loads);
    if (current !== loads) return;
    checking = false;
    songs.forEach(renderDownload);
    renderToolbar();
    if (error) fail(error);
  }

  function clear() {
    loads++;
    comparing?.abort();
    generation = null;
    songs = [];
    selected.clear();
    checking = false;
    loading = false;
    loadFailed = false;
    list.replaceChildren();
    showMessage('');
    showProgress('');
    if (!direct) renderToolbar();
  }

  async function load() {
    clear();
    const current = loads;
    loading = true;
    const reply = await getSongs();
    if (current !== loads) return;
    loading = false;
    if (reply.error) {
      loadFailed = true;
      return fail(reply);
    }
    generation = reply.generation;
    songs = reply.songs.map(createSong);
    list.replaceChildren(...songs.map((song) => song.row));
    if (direct) {
      compare();
    } else {
      downloads.restore();
      check();
    }
  }

  // 打开网页、更换文件夹、重新比对时执行
  async function compare() {
    comparing?.abort();
    showProgress('');
    songs.forEach((song) => setState(song, null));
    if (!folder || !songs.length) return;

    const controller = new AbortController();
    comparing = controller;
    const { signal } = controller;
    const all = songs;
    const hasher = createLocalHasher(signal);
    // 本次比对算过的本地文件。同样大小的歌很多时，每个文件也只查一次
    const known = new Map();
    const localHash = async (file) => {
      if (!known.has(file.path)) known.set(file.path, await hasher.hash(file));
      signal.throwIfAborted();
      return known.get(file.path);
    };
    showMessage('');
    all.forEach((song) => setState(song, 'comparing'));
    showProgress('比对中');
    try {
      const files = await listAudioFiles(folder, signal);
      const { missing, candidates } = groupBySize(all, files);
      missing.forEach((song) => setState(song, 'missing'));
      let done = 0;
      showProgress(`比对中 ${done}/${candidates.length}`);
      for (const batch of batches(candidates, (c) => c.song.size)) {
        const reply = await getSongHashes(batch.map((c) => c.song.id), signal);
        signal.throwIfAborted();
        if (reply.error) {
          fail(reply);
          break;
        }
        for (const [index, { song, files: sameSize }] of batch.entries()) {
          const { sha256 } = reply.results[index];
          let state = sha256 ? 'missing' : 'gone';
          for (const file of sha256 ? sameSize : []) {
            // 查过的直接取，不为每个文件让出一次
            if ((known.get(file.path) ?? await localHash(file)) === sha256) {
              state = 'downloaded';
              break;
            }
          }
          setState(song, state);
          showProgress(`比对中 ${++done}/${candidates.length}`);
        }
      }
    } catch {
      if (!signal.aborted) showMessage(errorText({ error: 'local_folder' }));
    } finally {
      hasher.close();
      if (!signal.aborted) {
        all.filter((song) => song.state === 'comparing').forEach((song) => setState(song, null));
        showProgress('');
      }
    }
  }

  async function restore() {
    const handle = await savedFolder();
    if (!handle) return;
    const permission = await handle.queryPermission(permissionMode).catch(() => 'denied');
    // 等的时候用户可能已经另选了一个
    if (folder) return;
    if (permission === 'granted') folder = handle;
    else if (permission === 'prompt') remembered = handle;
    showFolder();
    compare();
  }

  async function pick() {
    let handle;
    try {
      handle = await window.showDirectoryPicker(permissionMode);
    } catch (error) {
      // 用户点了取消时保持原样
      if (error.name !== 'AbortError') showMessage(errorText({ error: 'local_folder' }));
      return;
    }
    comparing?.abort();
    await saveFolder(handle);
    folder = handle;
    remembered = null;
    showFolder();
    compare();
  }

  async function resume() {
    const handle = remembered;
    const permission = await handle.requestPermission(permissionMode).catch(() => 'denied');
    if (permission === 'granted') folder = handle;
    // 授权被拒就重新选择
    if (permission !== 'prompt') remembered = null;
    showFolder();
    compare();
  }

  // 其他浏览器不出现选文件夹的步骤（FR-015）
  local.section.hidden = !direct;
  own.section.hidden = direct;
  if (!direct) {
    own.quarkNote.hidden = !isQuark(navigator.userAgent);
    own.selectAll.addEventListener('click', () => {
      const all = selectAll(songs, downloads.downloaded, downloads.items);
      // 已经全选上时再点一次就是清掉
      const clearing = all.length === selected.size && all.every((id) => selected.has(id));
      selected.clear();
      if (!clearing) all.forEach((id) => selected.add(id));
      songs.forEach(renderDownload);
      renderToolbar();
    });
    own.downloadSelected.addEventListener('click', () => {
      const wanted = songs.filter((song) => selected.has(song.id));
      selected.clear();
      songs.forEach(renderDownload);
      downloads.start(wanted);
      renderToolbar();
    });
    own.retryAll.addEventListener('click', () => downloads.start(failedSongs()));
    renderToolbar();
  }
  if (direct) {
    local.pick.addEventListener('click', pick);
    local.resume.addEventListener('click', resume);
    local.recompare.addEventListener('click', onReload);
    showFolder();
    restore();
  }

  return {
    load,
    clear,
    get generation() {
      return generation;
    },
    get loading() {
      return loading;
    },
    get failed() {
      return loadFailed;
    },
  };
}
