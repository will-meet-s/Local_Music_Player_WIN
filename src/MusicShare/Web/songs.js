// 电脑上的歌曲列表，直存浏览器再和本地文件夹比对（设计 4.6）。状态文字和判断在 core.js
import { getSongHashes, getSongs } from './api.js';
import { batches, errorText, formatSize, groupBySize, isDirectStore, songText } from './core.js';
import { createLocalHasher, listAudioFiles, savedFolder, saveFolder } from './folder.js';

const permissionMode = { mode: 'readwrite' };

export function createSongs({ list, message, local, onUnauthorized, onReload }) {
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
  function element(className, text) {
    const node = document.createElement('span');
    node.className = className;
    node.textContent = text;
    return node;
  }

  function createSong({ id, name, size, folder: subfolder }) {
    const song = { id, name, size, state: null, row: document.createElement('li'), status: element('status', '') };
    song.row.append(element('name', name), element('size', formatSize(size)), element('subfolder', subfolder),
      song.status);
    return song;
  }

  function clear() {
    loads++;
    comparing?.abort();
    generation = null;
    songs = [];
    list.replaceChildren();
    showMessage('');
    showProgress('');
  }

  async function load() {
    clear();
    const current = loads;
    const reply = await getSongs();
    if (current !== loads) return;
    if (reply.error) return fail(reply);
    generation = reply.generation;
    songs = reply.songs.map(createSong);
    list.replaceChildren(...songs.map((song) => song.row));
    compare();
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
  };
}
