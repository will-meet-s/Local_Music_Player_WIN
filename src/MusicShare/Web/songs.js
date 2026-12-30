// 电脑上的歌曲列表。直存浏览器和本地文件夹比对（设计 4.6），其他浏览器在这里下载（4.12）。状态文字和判断在 core.js
import { getSongHashes, getSongs } from './api.js';
import {
  batches, directText, downloadBusy, downloadText, errorText, formatSize, groupBySize, isDirectStore, isQuark,
  selectAll,
} from './core.js';
import { createDownloads } from './downloads.js';
import {
  cleanLeftovers, createLocalHasher, findSame, listAudioFiles, rememberHash, savedFolder, saveFolder,
} from './folder.js';
import { createSaves } from './save.js';

const permissionMode = { mode: 'readwrite' };

export function createSongs({ list, message, local, own, onUnauthorized, onReload }) {
  const direct = isDirectStore({
    hasPicker: 'showDirectoryPicker' in window,
    userAgentData: navigator.userAgentData,
    finePointer: matchMedia('(pointer: fine)').matches,
  });
  let songs = [];
  const byId = new Map();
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
  // 勾选的歌
  const selected = new Set();
  // 正在和下载记录或本地文件夹核对，这时不能全选
  let checking = false;
  // 直接存入用：本地文件夹里的音频文件（列出它的 promise），新存的接在后面
  let listing = null;
  // 电脑上歌曲的哈希；这次比对开始后存进去的，比对不能把它们改回「未下载」
  const hashes = new Map();
  const savedSongs = new Set();
  const savedHashes = new Set();

  const onChange = (songId) => {
    if (songId === undefined) songs.forEach(render);
    else if (byId.has(songId)) render(byId.get(songId));
    renderToolbar();
  };
  // 两种下载方式都按歌曲编号保存状态
  const tasks = direct
    ? createSaves({ hint: own.hint, folder: () => folder, findLocal, onChange, onSaved, onUnauthorized })
    : createDownloads({
      hint: own.hint,
      onChange,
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

  // 直接存入：和本地文件夹比对的结果
  function setState(song, state) {
    song.state = state;
    if (state === 'downloaded' || state === 'gone') tasks.forget(song.id);
    render(song);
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

  // 直接存入：本地已经有的、电脑上没了的，不用下载
  const unneeded = (song) => song.state === 'downloaded' || song.state === 'gone';

  function render(song) {
    const item = tasks.items.get(song.id);
    const busy = downloadBusy(item);
    const done = unneeded(song);
    song.status.textContent = direct ? directText(item, song) : downloadText(item, tasks.downloaded.has(song.id));
    song.row.dataset.state = item?.state ?? song.state ?? '';
    song.checkbox.disabled = busy || done;
    if (busy || done) selected.delete(song.id);
    song.checkbox.checked = selected.has(song.id);
    song.progress.hidden = item?.state !== 'sending';
    song.progress.max = song.size;
    song.progress.value = item?.sent ?? 0;
    song.download.hidden = busy || done || item?.state === 'failed';
    song.cancel.hidden = !busy;
    // 改名开始后不能取消（v1.3.14 第 9 条）
    song.cancel.disabled = Boolean(item?.cancelling || item?.renaming);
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
    return songs.filter((song) => tasks.items.get(song.id)?.state === 'failed');
  }

  // 直接存入时没有文件夹要先选，记住的文件夹要先授权（v1.3.14 第 6 条）。取消了就不下载。
  // 选择框只能在点击时弹出，前面不能有别的等待
  async function want(wanted) {
    if (direct && !folder && !(await (remembered ? resume() : pick()))) return false;
    tasks.start(wanted);
    return true;
  }

  function createSong({ id, name, size, folder: subfolder }) {
    const song = { id, name, size, state: null, row: document.createElement('li'), status: element('status', '') };
    const details = [element('size', formatSize(size)), element('subfolder', subfolder), song.status];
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
    song.download = button('download', '下载', () => want([song]));
    song.cancel = button('cancel', '取消', () => tasks.cancel(song));
    song.retry = button('retry', '重试', () => tasks.retry(song));
    song.row.append(title, ...details, song.progress, song.download, song.cancel, song.retry);
    render(song);
    return song;
  }

  // 认出下载过的歌。没核对完时不能全选（设计 4.12）
  async function check() {
    const current = loads;
    checking = true;
    own.selectAll.textContent = '正在核对';
    renderToolbar();
    const error = await tasks.check(songs, (done, total) => {
      own.selectAll.textContent = `正在核对 ${done}/${total}`;
    }, () => current !== loads);
    if (current !== loads) return;
    checking = false;
    songs.forEach(render);
    renderToolbar();
    if (error) fail(error);
  }

  function clear() {
    loads++;
    comparing?.abort();
    generation = null;
    songs = [];
    byId.clear();
    hashes.clear();
    selected.clear();
    checking = false;
    loading = false;
    loadFailed = false;
    list.replaceChildren();
    showMessage('');
    showProgress('');
    renderToolbar();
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
    songs.forEach((song) => byId.set(song.id, song));
    list.replaceChildren(...songs.map((song) => song.row));
    if (direct) {
      compare();
    } else {
      tasks.restore();
      check();
    }
  }

  // 列出现在这个文件夹里的音频文件。列不出来时下次再列
  function listFiles() {
    const files = listAudioFiles(folder, new AbortController().signal);
    listing = files;
    files.catch(() => {
      if (listing === files) listing = null;
    });
    return files;
  }

  // 本地有没有这份内容（设计 4.6 第 4 步）
  async function findLocal(size, expected, signal) {
    return findSame(await (listing ?? listFiles()), size, expected, signal);
  }

  // 存好了一首，或者发现本地已经有了（这时只有 sha256）
  async function onSaved(songId, { directory, name, sha256 }) {
    // 下载中换了文件夹：歌在原来的文件夹里，现在这个没有。重新选了同一个不算换
    if (directory && !(await directory.isSameEntry(folder))) return;
    if (name) {
      try {
        const handle = await directory.getFileHandle(name);
        const { size } = await handle.getFile();
        (await listing)?.push({ path: name, size, handle });
        if (sha256) await rememberHash(name, handle, sha256);
      } catch {
        // 歌已经存好了，下次比对时重新列、重新算
      }
    }
    savedSongs.add(songId);
    if (sha256) {
      savedHashes.add(sha256);
      hashes.set(songId, sha256);
    }
    for (const song of songs) {
      if (song.id === songId || (sha256 && hashes.get(song.id) === sha256)) setState(song, 'downloaded');
    }
    renderToolbar();
  }

  // 打开网页、更换文件夹、重新比对时执行
  async function compare() {
    comparing?.abort();
    showProgress('');
    listing = null;
    savedSongs.clear();
    savedHashes.clear();
    checking = false;
    songs.forEach((song) => setState(song, null));
    renderToolbar();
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
    const found = (song, state, sha256) =>
      setState(song, savedSongs.has(song.id) || savedHashes.has(sha256) ? 'downloaded' : state);
    showMessage('');
    checking = true;
    all.forEach((song) => setState(song, 'comparing'));
    renderToolbar();
    showProgress('比对中');
    try {
      const files = await listFiles();
      signal.throwIfAborted();
      const { missing, candidates } = groupBySize(all, files);
      missing.forEach((song) => found(song, 'missing'));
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
          if (sha256) hashes.set(song.id, sha256);
          found(song, state, sha256);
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
        checking = false;
        renderToolbar();
      }
    }
  }

  async function restore() {
    const handle = await savedFolder();
    if (!handle) return;
    const permission = await handle.queryPermission(permissionMode).catch(() => 'denied');
    // 等的时候用户可能已经另选了一个
    if (folder) return;
    if (permission === 'granted') return use(handle);
    if (permission === 'prompt') remembered = handle;
    showFolder();
    compare();
  }

  function use(handle) {
    folder = handle;
    remembered = null;
    // 上次没写完的临时文件
    cleanLeftovers(handle);
    showFolder();
    compare();
  }

  // 返回是否选好了
  async function pick() {
    let handle;
    try {
      handle = await window.showDirectoryPicker(permissionMode);
    } catch (error) {
      // 用户点了取消时保持原样
      if (error.name !== 'AbortError') showMessage(errorText({ error: 'local_folder' }));
      return false;
    }
    comparing?.abort();
    await saveFolder(handle);
    use(handle);
    return true;
  }

  // 返回是否授权了
  async function resume() {
    const handle = remembered;
    const permission = await handle.requestPermission(permissionMode).catch(() => 'denied');
    if (permission === 'granted') {
      use(handle);
      return true;
    }
    // 授权被拒就重新选择
    if (permission !== 'prompt') remembered = null;
    showFolder();
    compare();
    return false;
  }

  // 其他浏览器不出现选文件夹的步骤（FR-015）
  local.section.hidden = !direct;
  own.section.hidden = direct;
  own.quarkNote.hidden = !isQuark(navigator.userAgent);
  own.selectAll.addEventListener('click', () => {
    const have = direct ? new Set(songs.filter(unneeded).map((song) => song.id)) : tasks.downloaded;
    const all = selectAll(songs, have, tasks.items);
    // 已经全选上时再点一次就是清掉
    const clearing = all.length === selected.size && all.every((id) => selected.has(id));
    selected.clear();
    if (!clearing) all.forEach((id) => selected.add(id));
    songs.forEach(render);
    renderToolbar();
  });
  own.downloadSelected.addEventListener('click', async () => {
    if (!(await want(songs.filter((song) => selected.has(song.id))))) return;
    selected.clear();
    songs.forEach(render);
    renderToolbar();
  });
  own.retryAll.addEventListener('click', () => want(failedSongs()));
  renderToolbar();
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
