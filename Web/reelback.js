'use strict';

const $ = selector => document.querySelector(selector);
const video = $('video'), menu = $('#menu'), dialog = $('#formats');
const clipSearch = $('#clipSearch'), clearSearch = $('#clearSearch'), appFilters = $('#appFilters');
const clipList = $('#clips');
const channel = window.webkit?.messageHandlers.reelback ?? window.chrome?.webview;
const send = (type, fields = {}) => channel.postMessage({ type, ...fields });
let state, draft, selected, cues = [], current = [], skipped = new Set(), toastTimer;
// Indexes into cues: where a range starts, and the first and last line in it.
let anchor = null, range = null, dragging = null;
let rewording = null; // The line being edited.
let revision, picks = null, previewFrame, userMuted = false;
let clips = new Map(), matchedLines = [], pendingSeek = null, refreshId = null;
let searchQuery = '', appFilter = null, searchSeq = 0, searchTimer = null, openOnReply = false;

function node(tag, text, className) {
  const element = document.createElement(tag);
  if (className) element.className = className;
  if (text) element.textContent = text;
  return element;
}

function icon(name) {
  const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
  svg.setAttribute('class', 'icon');
  svg.setAttribute('viewBox', '0 0 24 24');
  svg.setAttribute('aria-hidden', 'true');
  const use = document.createElementNS(svg.namespaceURI, 'use');
  use.setAttribute('href', '#i-' + name);
  svg.append(use);
  return svg;
}
document.querySelectorAll('[data-icon]').forEach(el => el.replaceWith(icon(el.dataset.icon)));

const clock = seconds => `${Math.floor(seconds / 60)}:${String(Math.floor(seconds % 60)).padStart(2, '0')}`;
const size = bytes => bytes >= 1e9 ? `${(bytes / 1e9).toFixed(1)} GB` : `${(bytes / 1e6).toFixed(1)} MB`;
const clipStamp = id => id.replace(/^(?:Reelback|Rewind Cat) /, '');
const time = id => clipStamp(id).slice(11, 19).replaceAll('.', ':');
function day(id) {
  const date = new Date(clipStamp(id).slice(0, 10) + 'T12:00:00');
  const now = new Date();
  if (date.toDateString() === now.toDateString()) return 'Today';
  now.setDate(now.getDate() - 1);
  if (date.toDateString() === now.toDateString()) return 'Yesterday';
  return date.toLocaleDateString('en', { month: 'short', day: 'numeric', year: 'numeric' });
}
const appName = id => clipStamp(id).slice(26);
const recordedAt = id => `${day(id)}, ${time(id)}`;
const escapeRegex = text => text.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
const searchPattern = () => searchQuery && new RegExp(escapeRegex(searchQuery), 'gi');
function highlightNodes(text, pattern) {
  if (!pattern) return [text];
  const parts = [];
  let last = 0;
  for (const match of text.matchAll(pattern)) {
    if (match.index > last) parts.push(text.slice(last, match.index));
    parts.push(node('mark', match[0]));
    last = match.index + match[0].length;
  }
  if (last < text.length) parts.push(text.slice(last));
  return parts.length ? parts : [text];
}
function snippetNodes(text, pattern) {
  if (!pattern) return [text];
  const index = text.search(pattern);
  if (index <= 32) return highlightNodes(text, pattern);
  let start = Math.max(0, index - 22);
  const space = text.indexOf(' ', start);
  if (space !== -1 && space < index - 4) start = space + 1;
  return ['…', ...highlightNodes(text.slice(start), pattern)];
}
const formats = [
  ['discord', 'Discord', 'MP4 up to 10 MB, playback mix only'],
  ['mp4', 'MP4', 'Original quality unless captioned'],
  ['mov', 'MOV', 'QuickTime and video editors'],
  ['mkv', 'MKV', 'Matroska for media players'],
  ['m4a', 'M4A', 'Audio only, playback mix'],
];
for (const [value, label, description] of formats) {
  const button = node('button', label);
  button.type = 'button';
  button.value = value;
  button.title = description;
  $('#exportFormat').append(button);
}

function keys(value) {
  const mac = { Ctrl: '⌃', Cmd: '⌘', Alt: '⌥', Shift: '⇧' };
  return value.split('+').map(k => node('kbd', state.mac && mac[k] || k));
}

// One switch per audio track. Keep the buttons in place so a click never
// loses keyboard focus, and let `changed` redraw whatever depends on `off`.
function trackSwitches(selector, names, off, changed) {
  const group = $(selector);
  group.hidden = !names.length;
  if (JSON.stringify(names) !== JSON.stringify(Array.from(group.children, b => b.value))) {
    group.replaceChildren(...names.map(name => {
      const button = node('button', name);
      button.type = 'button';
      button.value = button.title = name;
      return button;
    }));
  }
  for (const button of group.children) {
    button.setAttribute('aria-pressed', !off.has(button.value));
    button.onclick = () => {
      if (!off.delete(button.value)) off.add(button.value);
      changed();
    };
  }
}

function notice(message) {
  $('#toast').textContent = message;
  $('#toast').hidden = false;
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => { $('#toast').hidden = true; }, 2400);
}

// Settings are a local draft until the native shortcut and folder are accepted.
function preferences() {
  video.pause();
  draft = { ...state.settings, login: state.login };
  const first = draft.enabled == null;
  $('#toast').hidden = true;
  $('#library').hidden = true;
  $('#preferences').hidden = false;
  $('#formTitle').textContent = first ? 'Set up replay' : 'Settings';
  $('#privacy').textContent = `Processed on this ${state.mac ? 'Mac' : 'PC'} only`;
  $('#cancel').hidden = first;
  $('#apply').disabled = $('#resumeApps').disabled = false;
  $('#settings').querySelectorAll('input').forEach(input => { input.checked = draft[input.id]; });
  $('#phrase').value = '';
  showTab($('#captureTab'));
  updateFields();
}

function showTab(tab) {
  for (const button of $('.tabs').children) {
    button.setAttribute('aria-selected', button === tab);
    button.tabIndex = button === tab ? 0 : -1;
    document.getElementById(button.getAttribute('aria-controls')).hidden = button !== tab;
  }
  $('.fields').scrollTop = 0;
}
$('.tabs').onclick = e => { if (e.target.matches('button')) showTab(e.target); };
$('.tabs').onkeydown = e => {
  if (!['ArrowLeft', 'ArrowRight', 'Home', 'End'].includes(e.key)) return;
  e.preventDefault();
  const tabs = Array.from($('.tabs').children);
  const index = tabs.indexOf(e.target) + (e.key === 'ArrowLeft' ? -1 : 1);
  const next = e.key === 'Home' ? tabs[0] : e.key === 'End' ? tabs.at(-1) : tabs.at(index % tabs.length);
  showTab(next);
  next.focus();
};

let dismissedUpdate;
$('#checkUpdate').onclick = () => send('check-update');
$('#downloadUpdate').onclick = () => send('download-update');
$('#installUpdate').onclick = () => send('install-update');
$('#viewUpdate').onclick = () => {
  preferences();
  showTab($('#updatesTab'));
  $('#updatesTab').focus();
};
$('#hideUpdate').onclick = () => {
  dismissedUpdate = state.updates.available;
  $('#updateBanner').hidden = true;
};

function showUpdates({ current, available, phase, percent, error }) {
  const ready = phase === 'ready', downloading = phase === 'downloading', verifying = phase === 'verifying';
  $('#installedVersion').textContent = current;
  $('#checkUpdate').disabled = downloading || verifying || ready || phase === 'checking';
  $('#updateStatus').classList.toggle('invalid', Boolean(error));
  $('#updateStatus').textContent = error || (phase === 'checking' ? 'Checking GitHub…'
    : phase === 'current' ? 'You’re up to date.' : 'Installed version');
  $('#updateBanner').hidden = !available || dismissedUpdate === available;
  $('#release').hidden = !available;
  if (!available) return;
  const title = downloading ? `Downloading Rewind Cat ${available} · ${percent}%`
    : verifying ? 'Verifying installer…' : `Rewind Cat ${available} is ${ready ? 'ready to install' : 'available'}`;
  $('#updateBanner span').textContent = $('#releaseTitle').textContent = title;
  $('#downloadProgress').hidden = !downloading;
  $('#downloadProgress').value = percent;
  $('#downloadUpdate').hidden = phase !== 'available';
  $('#installUpdate').hidden = !ready;
  $('#installUpdate').disabled = !state.canInstall;
  $('#releaseInfo').textContent = ready && !state.canInstall ? 'Wait for recording and clip jobs to finish before installing.'
    : ready ? 'Quitting clears unsaved replay and discards unsaved settings. ' + (state.mac
      ? 'Drag Rewind Cat into Applications and choose Replace.' : 'Follow the steps in Windows Setup.')
    : downloading || verifying ? 'You can keep using Rewind Cat.'
    : 'Download the installer from GitHub. Your saved clips and settings stay in place.';
}

function hint(error) {
  const restart = Boolean(draft.applications) !== Boolean(state.settings.applications) ||
    ['seconds', 'systemAudio', 'mic', 'currentWindow', 'matchAudio', 'audioApps']
    .some(k => JSON.stringify(draft[k]) !== JSON.stringify(state.settings[k]));
  const removed = draft.applications && state.settings.applications?.some(name => !draft.applications.includes(name));
  $('#hint').classList.toggle('invalid', Boolean(error));
  $('#hint').textContent = error || (draft.enabled == null ? 'Replay stays on when you close this window.'
    : state.settings.enabled && restart ? 'This change clears unsaved replay.'
    : state.settings.enabled && removed ? 'Removed apps lose their unsaved replay.' : '');
}

function setPressed(group, value) {
  for (const button of $(group).children) button.setAttribute('aria-pressed', button.value === value);
}

function updateAppStatus() {
  const paused = state.settings.enabled === false && !state.running;
  $('#resumeApps').hidden = !paused || !draft.applications.length;
  $('#watchHint').textContent = !draft.applications.length ? 'No apps selected. Nothing will be captured.'
    : paused ? `${pauseLabel()}. Saving changes keeps capture paused.`
    : 'Replay starts when an app opens and stops when it closes.';
  for (const [i, name] of draft.applications.entries()) {
    const index = state.settings.applications?.findIndex(n => n.toLowerCase() === name.toLowerCase());
    const status = state.appStates?.[index] ?? 'pending';
    const label = $('#watched').children[i].querySelector('small');
    label.dataset.state = status;
    label.textContent = { pending: paused ? 'New' : 'Starts on save', live: 'Recording', waiting: 'Waiting for window',
      starting: 'Starting…', blocked: 'Stopped', paused: 'Paused' }[status];
  }
}

function updateFields() {
  const n = draft.seconds;
  $('#length').textContent = n === 30 ? '30 seconds.' : n === 60 ? '1 minute.' : `${n / 60} minutes.`;
  $('#summary').textContent = draft.applications
    ? 'Rewind Cat keeps each app’s replay in memory. One shortcut saves a separate clip for each app.'
    : draft.currentWindow ? 'Follow the window you’re using. Switch apps and save them together in one clip.'
    : 'Your screen stays in memory until you save a clip. Older moments drop out as you go.';
  $('#folder').textContent = $('#folder').title = draft.folder;
  setPressed('#times', String(n));
  setPressed('#exportFormat', draft.exportFormat);
  $('#shortcut').classList.remove('listening');
  $('#shortcut').setAttribute('aria-label', `Change save shortcut, currently ${draft.shortcut}`);
  $('#shortcut .keys').replaceChildren(...keys(draft.shortcut));
  $('#currentWindow').setAttribute('aria-pressed', Boolean(draft.currentWindow));
  $('#display').setAttribute('aria-pressed', !draft.currentWindow && !draft.applications);
  $('#apps').setAttribute('aria-pressed', Boolean(draft.applications));
  $('#apply').replaceChildren(...(draft.enabled == null ? [draft.applications ? 'Save settings' : 'Start replay', icon('arrow')] : ['Save changes']));
  $('#watchList').hidden = !draft.applications;
  $('#resumeApps').hidden = true;
  if (draft.applications) {
    $('#editApps').textContent = draft.applications.length === 3 ? 'Edit apps' : '+ Add application';
    $('#watched').replaceChildren(...draft.applications.map((name, i) => {
      const row = node('li'), remove = node('button', '', 'plain');
      remove.type = 'button';
      remove.title = `Remove ${name}`;
      remove.setAttribute('aria-label', remove.title);
      remove.append(icon('close'));
      remove.onclick = () => {
        draft.applications = draft.applications.filter(n => n !== name);
        updateFields();
        ($('#watched').children[i]?.lastChild || $('#editApps')).focus();
      };
      row.append(node('span', name), node('small'), remove);
      row.firstChild.title = name;
      return row;
    }));
    updateAppStatus();
    if ($('#watchList').nextElementSibling !== $('#loginField')) $('#watchList').after($('#loginField'));
  } else if ($('#loginField').nextElementSibling) {
    $('#captureFields').append($('#loginField'));
  }
  $('#loginHint').textContent = draft.applications ? 'Watch for these apps as soon as you sign in.'
    : `Run in the ${state.mac ? 'menu bar' : 'system tray'} when you sign in.`;
  $('#soundList').hidden = !draft.audioApps;
  const label = $('#soundList strong');
  label.title = label.textContent = draft.audioApps?.join(', ') || '';
  $('#audioMode [value=match]').disabled = !draft.applications || !state.appAudioSupported;
  $('#audioMode [value=choose]').disabled = !state.appAudioSupported;
  setPressed('#audioMode', draft.systemAudio ? 'system' : draft.matchAudio ? 'match' : draft.audioApps ? 'choose' : 'off');
  $('#audioHint').textContent = !state.appAudioSupported ? 'App audio needs Windows 11.'
    : draft.matchAudio ? 'Each app’s own sound.' : draft.systemAudio ? 'All apps and notifications.' : '';
  $('#audioHint').hidden = !$('#audioHint').textContent;
  const tracks = Number(draft.mic) + (draft.audioApps?.length || Number(draft.systemAudio || draft.matchAudio));
  $('#separateTracks').disabled = tracks < 2;
  $('#separateTracks').checked = tracks >= 2 && draft.separateTracks;
  $('#trackHint').textContent = tracks < 2 ? 'Select two or more audio sources.' : 'Save each source alongside the playback mix.';
  updateVoice();
  const silent = tracks === 0;
  $('#transcribe').disabled = silent;
  $('#transcribe').checked = !silent && draft.transcribe;
  $('#language').textContent = silent ? 'Select an audio source first' : 'English, as a matching .txt file';
  const names = $('#transcribe').checked && $('#separateTracks').checked ? sourceTracks() : [];
  const off = new Set(draft.skipTracks);
  const none = names.length > 0 && names.every(name => off.has(name));
  trackSwitches('#skipTracks', names, off, () => { draft.skipTracks = [...off]; updateFields(); });
  $('#voices').hidden = !names.length;
  $('#voicesHint').textContent = none ? 'Choose a track to get a transcript.' : 'Each line shows its track.';
  $('#burn').disabled = silent || !draft.transcribe || none;
  $('#burn').checked = !$('#burn').disabled && draft.burn;
  hint();
}

// Only inputs captured on their own can trigger a save, never the system mix.
const voiceApps = () => draft.audioApps || (draft.matchAudio && draft.applications) || [];
const canListen = () => draft.mic || voiceApps().length > 0;
function updateVoice() {
  const apps = voiceApps(), enabled = canListen() && draft.voiceTrigger;
  draft.voiceApps = draft.voiceApps?.filter(name => apps.includes(name)) || [];
  if (!draft.voiceApps.length) draft.voiceApps = null;
  $('#voiceTrigger').disabled = !canListen();
  $('#voiceTrigger').checked = enabled;
  $('#voiceHint').textContent = canListen() ? 'Pause for a moment, then say a phrase to save a clip.' : 'Turn on Microphone or choose audio apps first.';
  $('#voiceFields').hidden = !enabled;
  $('#phrases').replaceChildren(...draft.voicePhrases.map(phrase => {
    const button = node('button');
    button.type = 'button';
    button.title = `Remove “${phrase}”`;
    button.setAttribute('aria-label', button.title);
    button.disabled = draft.voicePhrases.length === 1;
    button.append(node('span', phrase), icon('close'));
    button.onclick = () => {
      draft.voicePhrases = draft.voicePhrases.filter(p => p !== phrase);
      updateFields();
      $('#phrase').focus();
    };
    return button;
  }));
  $('#newPhrase').hidden = draft.voicePhrases.length >= 5;
  $('#voiceSources').replaceChildren(...[...(draft.mic ? [null] : []), ...apps].map(name => {
    const button = node('button');
    button.type = 'button';
    button.title = name ?? 'Microphone';
    button.append(node('span', button.title));
    const paint = () => button.setAttribute('aria-pressed', name === null ? draft.voiceMic : Boolean(draft.voiceApps?.includes(name)));
    paint();
    button.onclick = () => {
      if (name === null) draft.voiceMic = !draft.voiceMic;
      else {
        const chosen = draft.voiceApps || [];
        draft.voiceApps = chosen.includes(name) ? chosen.filter(n => n !== name) : [...chosen, name];
        if (!draft.voiceApps.length) draft.voiceApps = null;
      }
      paint();
      hint();
    };
    return button;
  }));
  for (const button of $('#voiceSeconds').children) button.disabled = +button.value >= draft.seconds;
  setPressed('#voiceSeconds', draft.voiceSeconds && draft.voiceSeconds < draft.seconds ? String(draft.voiceSeconds) : 'full');
}
function addPhrase() {
  const phrase = $('#phrase').value.trim().replace(/\s+/g, ' ');
  $('#phrase').value = '';
  if (phrase && !draft.voicePhrases.includes(phrase)) draft.voicePhrases = [...draft.voicePhrases, phrase];
  updateFields();
}
$('#addPhrase').onclick = () => { addPhrase(); $('#phrase').focus(); };
$('#phrase').onkeydown = e => {
  if (e.isComposing || e.key !== 'Enter') return;
  e.preventDefault();
  addPhrase();
  $('#phrase').focus();
};

// The names Rewind Cat gives the isolated tracks in the next clips.
function sourceTracks() {
  const apps = draft.systemAudio ? ['System audio'] : voiceApps();
  return [...new Set([...apps, draft.mic && 'Microphone'].filter(Boolean))];
}

function audioMode(mode, names = null) {
  draft.systemAudio = mode === 'system';
  draft.matchAudio = mode === 'match';
  draft.audioApps = names;
}
$('#currentWindow').onclick = $('#display').onclick = event => {
  if (draft.matchAudio) {
    if (draft.applications.length) audioMode('choose', draft.applications);
    else audioMode('off');
  }
  draft.currentWindow = event.currentTarget === $('#currentWindow');
  draft.applications = null;
  updateFields();
};
$('#apps').onclick = $('#editApps').onclick = () => chooseApps('applications');
$('#editAudio').onclick = () => chooseApps('audioApps');
$('#settings').onchange = e => {
  if (e.target.type !== 'checkbox') return;
  draft[e.target.id] = e.target.checked;
  updateFields();
  if (e.target.id === 'voiceTrigger' && e.target.checked) $('#voiceFields').scrollIntoView({ block: 'nearest' });
};
for (const button of document.querySelectorAll('.segments button[value]')) {
  button.onclick = () => {
    const value = button.value;
    switch (button.parentElement.id) {
      case 'times': draft.seconds = +value; break;
      case 'exportFormat': draft.exportFormat = value; break;
      case 'voiceSeconds': draft.voiceSeconds = value === 'full' ? null : +value; break;
      case 'audioMode':
        if (value === 'choose') return chooseApps('audioApps');
        audioMode(value);
        break;
    }
    updateFields();
  };
}

// Keep exact names, not window titles or transient process IDs. The same
// picker handles running apps and rules for apps that haven't started yet.
const picker = $('#picker'), search = $('#appName');
let choosing, chosen, runningApps;
function chooseApps(field) {
  choosing = field;
  chosen = [...(draft[field] || [])];
  runningApps = [];
  search.value = '';
  $('#pickerTitle').textContent = field === 'applications' ? 'Automatically capture' : 'Audio to include';
  $('#pickerHint').textContent = field === 'applications'
    ? 'Choose up to three apps. Once you save your settings, replay starts whenever their windows open.'
    : 'Include up to three apps in every clip. Other computer audio stays out.';
  showApps();
  picker.showModal();
  send('applications');
}
function showApps() {
  const list = $('#appOptions');
  list.replaceChildren();
  const query = search.value.trim().replace(/\.(exe|app)$/i, '').trim();
  const same = (a, b) => a.toLowerCase() === b.toLowerCase();
  const names = [...chosen, ...runningApps.filter(name => !chosen.some(n => same(n, name)))];
  const matches = names.filter(n => n.toLowerCase().includes(query.toLowerCase()));
  const exact = matches.findIndex(n => same(n, query));
  if (exact > 0) matches.unshift(...matches.splice(exact, 1));
  const custom = query && exact === -1 && !/[/\\]/.test(query);
  if (custom) matches.unshift(query);
  for (const name of matches) {
    const button = node('button');
    if (same(name, query)) button.id = 'exactApp';
    const selected = chosen.includes(name);
    button.setAttribute('aria-pressed', selected);
    button.disabled = !selected && chosen.length >= 3;
    const status = custom && name === query ? 'Add by name' : runningApps.some(n => same(name, n)) ? 'Open' : 'When opened';
    button.append(icon('check'), node('span', name), node('small', status));
    button.onclick = () => {
      if (selected) chosen.splice(chosen.indexOf(name), 1);
      else chosen.push(name);
      search.value = '';
      showApps();
      search.focus();
    };
    list.append(button);
  }
  if (!matches.length) list.append(node('p', query ? 'Enter an app name without its folder.' : 'Type an app name to watch it next time it opens.'));
  $('#appCount').textContent = `${chosen.length} of 3 selected`;
  $('#done').disabled = !chosen.length && !(choosing === 'applications' && draft.applications?.length);
}
search.oninput = showApps;
search.onkeydown = e => {
  if (e.isComposing) return;
  if (e.key === 'Enter') $('#exactApp')?.click();
  if (e.key === 'ArrowDown') { e.preventDefault(); $('#appOptions button:enabled')?.focus(); }
};
function closePicker() {
  picker.close();
  $('#appOptions').replaceChildren();
  runningApps = [];
  updateFields();
}
$('#done').onclick = () => {
  if (choosing === 'applications') {
    if (!draft.applications && draft.systemAudio) audioMode(state.appAudioSupported ? 'match' : 'off');
    draft.currentWindow = false;
    draft.applications = chosen;
  } else audioMode('choose', chosen);
  closePicker();
};
$('#closePicker').onclick = picker.oncancel = closePicker;

$('#shortcut').onclick = () => {
  $('#shortcut').focus(); // WebKit doesn't focus buttons on mouse clicks.
  $('#shortcut').classList.add('listening');
  $('#shortcut').setAttribute('aria-label', 'Press a new save shortcut or Escape to cancel');
  $('#shortcut .keys').textContent = 'Press shortcut…';
  hint();
};
$('#shortcut').onblur = () => { if ($('#shortcut').classList.contains('listening')) updateFields(); };
$('#shortcut').onkeydown = e => {
  if (!$('#shortcut').classList.contains('listening') || e.key === 'Tab') return;
  e.preventDefault();
  e.stopPropagation();
  if (e.key === 'Escape') return updateFields();
  if (['Control', 'Alt', 'Shift', 'Meta'].includes(e.key)) return;
  const key = e.code.replace(/^(Key|Digit)/, '');
  if (!(e.ctrlKey || e.metaKey || e.altKey) || (e.metaKey && !state.mac) || !/^([A-Z0-9]|F([1-9]|1[012]))$/.test(key)) {
    hint(`Use ${state.mac ? '⌘, ⌃ or ⌥' : 'Ctrl or Alt'} with a letter, number or F1 to F12.`);
    return;
  }
  draft.shortcut = [e.ctrlKey && 'Ctrl', e.metaKey && 'Cmd', e.altKey && 'Alt', e.shiftKey && 'Shift', key].filter(Boolean).join('+');
  updateFields();
};
$('#choose').onclick = () => send('choose');
$('#settings').onsubmit = e => {
  e.preventDefault();
  if ($('#phrase').value.trim() && !$('#voiceFields').hidden) addPhrase();
  $('#apply').disabled = $('#resumeApps').disabled = true;
  const {login, ...settings} = draft;
  settings.voiceTrigger = $('#voiceTrigger').checked;
  settings.skipTracks = sourceTracks().filter(name => settings.skipTracks?.includes(name));
  send('apply', { settings, login, resume: e.submitter === $('#resumeApps') });
};

function library() {
  $('#preferences').hidden = true;
  $('#library').hidden = false;
  if (draft?.enabled != null) $('#configure').focus({ preventScroll: true });
  draft = null;
}
$('#cancel').onclick = library;
$('#configure').onclick = () => { if (editing) closeEditor(); preferences(); };
const saver = $('#clipSaver');
$('#cancelSave').onclick = saver.oncancel = () => {
  send('cancel-saver');
  saver.close();
};
saver.onkeydown = e => e.stopPropagation(); // Keep editor shortcuts out of the dialog.

const replayTime = seconds => seconds < 1 ? '< 1s' : clock(seconds);

function showSaver(sources) {
  video.pause();
  const windows = $('#saveWindows');
  windows.replaceChildren();
  const counts = new Map();
  for (const {name, seconds} of sources) {
    const row = node('label');
    const check = node('input');
    check.type = 'checkbox';
    check.checked = true;
    const instance = (counts.get(name) || 0) + 1;
    counts.set(name, instance);
    const label = instance > 1 ? `${name} (${instance})` : name || 'Main screen';
    row.append(check, node('span', label), node('time', replayTime(seconds)));
    windows.append(row);
  }
  updateSaveSelection();
  saver.showModal();
}

function updateSaveSelection() {
  const selected = [...saver.querySelectorAll('input')].flatMap((check, i) => check.checked ? [i] : []);
  $('#saveSelected span').textContent = selected.length ? `Save ${selected.length} clip${selected.length === 1 ? '' : 's'}` : 'Save clips';
  $('#saveSelected').disabled = !selected.length || state.saving;
  $('#saveSelected').onclick = () => {
    send('save-selected', { selected });
    saver.close();
  };
}
$('#saveWindows').onchange = updateSaveSelection;
$('#addApps').onclick = () => { preferences(); chooseApps('applications'); };
const pauseOptions = $('#pauseOptions');
$('#toggle').onclick = e => {
  if (!e.currentTarget.popoverTargetElement) return send('toggle');
  const rect = e.currentTarget.getBoundingClientRect();
  pauseOptions.style.top = `${rect.bottom + 5}px`;
  pauseOptions.style.left = `${rect.left}px`;
};
pauseOptions.onclick = e => {
  if (!e.target.matches('button')) return;
  pauseOptions.hidePopover();
  send('pause', { minutes: +e.target.value });
};
function pauseLabel() {
  const until = state.settings.pausedUntil;
  return until ? `Paused until ${new Date(until).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })}` : 'All capture paused';
}
$('#openFolder').onclick = () => send('folder');
$('#dismiss').onclick = () => send('dismiss');
$('#refresh').onclick = () => {
  if (searchQuery || appFilter) refreshId = selected;
  else selected = null;
  send('refresh');
};

function updateState(next) {
  const previous = state;
  state = next;
  if (!previous) state.settings.enabled == null ? preferences() : library();
  if (state.updates && (previous?.canInstall !== state.canInstall || JSON.stringify(previous?.updates) !== JSON.stringify(state.updates)))
    showUpdates(state.updates);
  if (previous && previous.settings.folder !== state.settings.folder) {
    clips.clear();
    selected = null;
    resetSearch();
    clearPlayer();
  }
  const searchShortcut = state.mac ? '⌘F' : 'Ctrl F';
  $('#searchHint').textContent = searchShortcut;
  clipSearch.title = `Search transcripts and apps (${searchShortcut})`;
  const { settings, sources, running } = state;
  if (draft?.applications) updateAppStatus();
  const waiting = state.state === 'waiting';
  const noApps = settings.applications?.length === 0;
  const multiple = settings.applications && sources.filter(s => s.seconds > 0).length > 1;
  $('.status').dataset.state = state.state === 'paused' && settings.applications ? 'apps-paused' : state.state;
  $('#status').textContent = { starting: 'Starting…', waiting: settings.currentWindow ? 'Waiting for a window' : noApps ? 'No apps selected' : 'Auto-capture on',
    live: 'Replay on', paused: settings.applications ? pauseLabel() : 'Paused', blocked: 'Stopped' }[state.state];
  // Ignore sub-second encoder skew so the labels don't jump on every tick.
  const shortest = sources.length ? Math.min(...sources.map(s => s.seconds)) : 0;
  const separateTimes = state.state === 'live' && (shortest === 0 || state.seconds - shortest >= 1);
  const limit = settings.seconds === 30 ? '30 sec' : `${settings.seconds / 60} min`;
  $('#available').textContent = state.state === 'live' && !separateTimes ? `${replayTime(shortest)} available` : '';
  $('#limit').textContent = state.state === 'live' ? `${limit} max` : '';
  $('.status').title = `Replay length: ${limit}. ${size(state.bytes)} in replay buffers`;
  $('#voice').hidden = !state.voice;
  if (state.voice) {
    $('#voice').dataset.state = state.voice;
    $('#voice span').textContent = { listening: 'Voice trigger on', resting: 'Voice trigger paused', waiting: 'Voice trigger waiting' }[state.voice];
    const inputs = [settings.mic && settings.voiceMic && 'Microphone', ...(settings.voiceApps || [])].filter(Boolean).join(', ');
    $('#voice').title = {
      listening: `Say ${settings.voicePhrases.map(p => `“${p}”`).join(' or ')} to save a clip. Listening to ${inputs}.`,
      resting: 'The voice trigger resumes when Rewind Cat finishes its current job, at least 20 seconds after a voice save.',
      waiting: `Waiting for ${inputs}.`,
    }[state.voice];
    $('#voice').setAttribute('aria-label', `${$('#voice span').textContent}. ${$('#voice').title}`);
  }
  $('#sources').hidden = !running || noApps || (waiting && settings.currentWindow);
  if (!$('#sources').hidden) {
    const picture = $('#videoSources');
    if (separateTimes) {
      picture.replaceChildren(...sources.flatMap(({ name, seconds }) => {
        const label = node('span', name);
        label.title = name;
        return [label, seconds ? node('time', replayTime(seconds)) : node('small', 'Not ready')];
      }));
      picture.removeAttribute('title');
    } else {
      const names = sources.map(s => s.name).join(', ');
      picture.textContent = picture.title = names || (settings.applications ? `Waiting for ${settings.applications.join(', ')}` : 'Main screen');
    }
    const sound = settings.audioApps?.map(name => state.waitingAudio?.includes(name) ? `${name} (waiting)` : name).join(', ')
      || (settings.matchAudio ? 'Per-app audio' : settings.systemAudio ? 'System audio' : '');
    $('#recordedAudio').hidden = waiting;
    $('#computerSource').hidden = !sound && settings.mic;
    $('#audioSources').textContent = $('#audioSources').title = sound || 'No audio';
    $('#micSource').hidden = !settings.mic;
  }
  if (previous?.running !== running || Boolean(previous?.settings.applications) !== Boolean(settings.applications)) {
    if (pauseOptions.matches(':popover-open')) pauseOptions.hidePopover();
    $('#toggle').popoverTargetElement = running && settings.applications ? pauseOptions : null;
    $('#toggle').replaceChildren(icon(running ? 'pause' : 'play'), node('span', running ? 'Pause' : 'Resume'));
    $('#toggle').title = settings.applications ? (running ? 'Pause all capture' : 'Resume capture')
      : running ? 'Pause and clear unsaved replay' : 'Resume replay';
    $('#toggle').setAttribute('aria-label', $('#toggle').title);
  }
  $('#save').disabled = !state.canSave;
  $('#save').onclick = () => send(multiple ? 'open-saver' : 'save');
  $('#save span').textContent = state.saving ? 'Saving…' : multiple ? 'Open clip saver' : 'Save replay';
  if (multiple) $('#save').setAttribute('aria-haspopup', 'dialog');
  else $('#save').removeAttribute('aria-haspopup');
  $('#save .keys').hidden = multiple;
  if (saver.open && !running) saver.close();
  if (saver.open && previous.saving !== state.saving) updateSaveSelection();
  $('#error').hidden = !state.warning;
  $('#dismiss').hidden = !state.canDismiss;
  if (previous?.warning !== state.warning) $('#error span').textContent = state.warning || '';
  if (previous?.exporting !== state.exporting || previous?.transcribing.includes(selected) !== busy(selected)) updateActions();
  if (!previous || previous.settings.shortcut !== state.settings.shortcut) {
    for (const target of ['#save .keys', '#empty .keys']) $(target).replaceChildren(...keys(state.settings.shortcut));
  }
  const blocked = state.state === 'blocked';
  $('#addApps').hidden = !noApps;
  $('#empty h2').textContent = blocked ? 'Recording stopped' : noApps ? 'Choose your apps' : waiting ? 'Waiting for an app to open'
    : running ? 'Ready for your first clip' : settings.applications ? 'Capture paused' : 'Replay is off';
  $('#empty p').textContent = blocked ? 'Check the message above before saving your first clip.'
    : noApps ? 'Add an application to keep a replay whenever its window is open.'
    : waiting && settings.currentWindow ? 'Switch to another app to start replay. Rewind Cat skips its own window.'
    : waiting ? `Replay starts automatically when you open ${settings.applications.join(' or ')}.`
    : !running && settings.applications ? (settings.pausedUntil ? 'Capture will resume automatically. Choose Resume to start sooner.' : 'No apps are being recorded. Choose Resume to capture your selected apps again.')
    : !running ? 'Resume replay to start a new buffer. Saved clips will appear here.'
    : multiple ? 'Open the clip saver to choose windows, or use your shortcut to save them all.'
    : settings.applications ? 'Save one clip per active app with your shortcut.'
    : settings.currentWindow ? 'Your shortcut saves one clip across window switches. Click “Clip saved” to watch it.'
    : 'Use your shortcut in any app to save the last moments of your screen.';
  $('#empty .keys').hidden = !running || waiting || blocked;
}

// Generate thumbnails on demand, never for every file in a large folder.
const thumbnails = new IntersectionObserver(entries => {
  for (const {target, isIntersecting} of entries) {
    if (!isIntersecting) continue;
    thumbnails.unobserve(target);
    const clip = clips.get(target.dataset.id);
    if (clip && !clip.poster && !clip.requested && !busy(clip.id)) {
      clip.requested = true;
      send('poster', { id: clip.id });
    }
  }
}, { root: clipList, rootMargin: '90px' });

function paintPoster(clip) {
  if (!clip.row?.isConnected || !clip.poster?.image) return;
  const img = new Image();
  img.alt = '';
  img.src = 'data:image/jpeg;base64,' + clip.poster.image;
  clip.row.querySelector('.thumb').replaceChildren(img, node('time', clock(Math.round(clip.poster.seconds))));
}

function poster(message) {
  const clip = clips.get(message.id);
  if (!clip || !message.image) return;
  clip.poster = message;
  paintPoster(clip);
  if (clip.id === selected) updateActions();
}

const busy = id => state.transcribing.includes(id);

function syncSearchControls() {
  const hasText = clipSearch.value.length > 0;
  clearSearch.hidden = !hasText;
  $('#librarySearch').classList.toggle('has-query', hasText);
}

function cancelSearch() {
  clearTimeout(searchTimer);
  searchSeq++;
  openOnReply = false;
  clipList.removeAttribute('aria-busy');
}

function resetSearch() {
  cancelSearch();
  searchQuery = '';
  appFilter = null;
  clipSearch.value = '';
  syncSearchControls();
  appFilters.hidden = true;
  appFilters.replaceChildren();
}

function updateAppFilters() {
  const names = [...new Set(Array.from(clips.values(), c => appName(c.id)).filter(Boolean))]
    .sort((a, b) => a.localeCompare(b, undefined, { sensitivity: 'base' }));
  if (names.length < 2) {
    appFilter = null;
    appFilters.hidden = true;
    appFilters.replaceChildren();
    return;
  }
  if (appFilter && !names.includes(appFilter)) appFilter = null;
  appFilters.hidden = false;
  appFilters.replaceChildren();
  for (const name of [null, ...names]) {
    const button = node('button');
    button.type = 'button';
    button.dataset.app = name ?? '';
    button.setAttribute('aria-pressed', appFilter === name);
    const label = name ?? 'All';
    button.title = label;
    button.append(node('span', label));
    button.onclick = () => {
      appFilter = name && appFilter === name ? null : name;
      for (const chip of appFilters.children) {
        chip.setAttribute('aria-pressed', (chip.dataset.app || null) === appFilter);
      }
      runSearch(true);
    };
    appFilters.append(button);
  }
}

function drawMatchTicks() {
  const duration = video.duration * 1000;
  const ticks = $('#matchTicks');
  ticks.replaceChildren();
  if (!Number.isFinite(duration) || !duration) return;
  for (const cue of matchedLines) {
    if (cue.start > duration) continue;
    const tick = node('i');
    tick.style.left = cue.start / duration * 100 + '%';
    ticks.append(tick);
  }
}

function updateMatch() {
  const count = matchedLines.length;
  if (!count && $('#matchNav').hidden) return;
  clipList.querySelector('.match[aria-current]')?.removeAttribute('aria-current');
  $('#matchNav').hidden = !count;
  if (!count) return;
  $('#prevMatch').hidden = count === 1;
  const index = matchedLines.findLastIndex(cue => current.includes(cue));
  const total = count === 1 ? '1 match' : `${count} matches`;
  const label = index < 0 || count === 1 ? total : `${index + 1} of ${count}`;
  if ($('#matchIndex').textContent !== label) $('#matchIndex').textContent = label;
  if (index < 0) return;
  const box = clips.get(selected)?.row?.nextElementSibling;
  box?.querySelector(`.match[data-start="${matchedLines[index].start}"]`)?.setAttribute('aria-current', 'true');
}

function highlightTranscript() {
  const pattern = selected && (!appFilter || appName(selected) === appFilter) && searchPattern();
  matchedLines = [];
  if (!picks) {
    for (const cue of cues) {
      cue.span.replaceChildren(...highlightNodes(cue.text, pattern));
      if (shown(cue) && cue.span.childElementCount) matchedLines.push(cue);
    }
  }
  drawMatchTicks();
  updateMatch();
}

function jumpToMatch(backwards) {
  const position = (pendingSeek?.seconds ?? video.currentTime) * 1000;
  const activeMatch = matchedLines.findLast(cue => current.includes(cue));
  const target = backwards
    ? matchedLines.findLast(c => c.start < position && c !== activeMatch) ?? matchedLines.at(-1)
    : matchedLines.find(c => c.start > position && c !== activeMatch) ?? matchedLines[0];
  if (target) selectClip(selected, false, target.start / 1000);
}
$('#prevMatch').onclick = () => jumpToMatch(true);
$('#nextMatch').onclick = () => jumpToMatch(false);

function runSearch(immediate = false) {
  cancelSearch();
  searchQuery = clipSearch.value.trim();
  syncSearchControls();
  highlightTranscript();
  if (!searchQuery && !appFilter) {
    if (clips.size) renderClips(Array.from(clips.values()), false);
    return;
  }
  clipList.setAttribute('aria-busy', 'true');
  const dispatch = () => send('search', { request: searchSeq, query: searchQuery, app: appFilter });
  if (immediate) dispatch();
  else searchTimer = setTimeout(dispatch, 90);
}

function openFirstResult() {
  (clipList.querySelector('.match') || clipList.querySelector('.item'))?.click();
}

clipSearch.oninput = () => runSearch(false);
clearSearch.onclick = () => {
  clipSearch.value = '';
  runSearch(true);
  clipSearch.focus();
};
clipSearch.onkeydown = e => {
  if (e.isComposing) return;
  if (e.key === 'Escape') {
    e.preventDefault();
    if (clipSearch.value) {
      clipSearch.value = '';
      runSearch(true);
    } else if (appFilter) {
      appFilter = null;
      updateAppFilters();
      runSearch(true);
    } else clipSearch.blur();
  } else if (e.key === 'Enter') {
    e.preventDefault();
    if (clipList.hasAttribute('aria-busy')) openOnReply = true;
    else openFirstResult();
  } else if (e.key === 'ArrowDown') {
    const first = clipList.querySelector('.item, .match');
    if (first) { e.preventDefault(); first.focus(); }
  }
};

const saveTriggers = new Map([
  ['voice', { icon: 'voice', label: 'Voice', detail: 'Voice trigger' }],
  ['shortcut', { icon: 'keys', label: 'Shortcut', detail: 'Keyboard shortcut' }],
  ['manual', { icon: 'pointer', label: 'Manual', detail: 'Manual save' }],
  ['cli', { icon: 'terminal', label: 'CLI', detail: 'Command line' }],
]);

function renderClips(items, filtered) {
  const scroll = filtered ? 0 : clipList.scrollTop;
  thumbnails.disconnect();
  for (const clip of clips.values()) clip.row = null;
  clipList.replaceChildren();
  $('#count').textContent = filtered ? `${items.length} / ${clips.size}` : String(items.length);
  if (!items.length) {
    const empty = node('div', '', 'no-matches');
    empty.append(node('strong', 'No matching clips'), node('p', 'Try a different phrase or clear filters.'));
    const clear = node('button', 'Clear search');
    clear.type = 'button';
    clear.onclick = () => {
      clipSearch.value = '';
      appFilter = null;
      updateAppFilters();
      runSearch(true);
      clipSearch.focus();
    };
    empty.append(clear);
    clipList.append(empty);
    return;
  }
  const pattern = searchPattern();
  let heading;
  for (const entry of items) {
    const { id } = entry;
    let clip = clips.get(id);
    if (!clip) {
      clip = { id, bytes: entry.bytes, hasText: entry.hasText, trigger: entry.trigger, poster: null, requested: false, row: null };
      clips.set(id, clip);
    }
    const matchedCues = entry.cues || [];
    if (heading !== day(id)) {
      heading = day(id);
      clipList.append(node('h3', heading));
    }
    const row = clip.row = node('button', '', 'item');
    row.type = 'button';
    row.dataset.id = id;
    row.title = id + '.mp4';
    if (id === selected) row.setAttribute('aria-current', true);
    const thumb = node('span', '', 'thumb');
    thumb.append(icon('movie'));
    const info = node('span');
    const titleNode = node('strong');
    const source = appName(id);
    if (source) titleNode.append(...highlightNodes(source, pattern));
    else titleNode.textContent = time(id);
    const sub = node('small', busy(id) ? 'Transcribing…' : source ? time(id) : size(clip.bytes));
    if (clip.hasText && !busy(id)) sub.append(icon('text'));
    info.append(titleNode, sub);
    const trigger = saveTriggers.get(clip.trigger);
    if (trigger) {
      const indicator = node('span', '', 'save-trigger');
      indicator.dataset.trigger = clip.trigger;
      indicator.append(icon(trigger.icon), trigger.label);
      info.append(indicator);
    }
    row.append(thumb, info, icon('play'));
    row.onclick = () => selectClip(id, false, matchedCues.length && selected !== id ? matchedCues[0].start / 1000 : null);
    row.oncontextmenu = e => { e.preventDefault(); selectClip(id); contextMenu(e.clientX, e.clientY); };
    clipList.append(row);
    if (clip.poster) paintPoster(clip);
    else thumbnails.observe(row);

    if (matchedCues.length) {
      const box = node('div', '', 'matches');
      const renderMatch = cue => {
        const hit = node('button', '', 'match');
        hit.type = 'button';
        hit.dataset.start = String(cue.start);
        hit.title = `${clock(cue.start / 1000)} — ${cue.text}`;
        const snippet = node('span');
        snippet.append(...snippetNodes(cue.text, pattern));
        hit.append(node('time', clock(cue.start / 1000)), snippet);
        hit.onclick = () => selectClip(id, false, cue.start / 1000);
        return hit;
      };
      const limit = clip.expandedQuery === searchQuery ? matchedCues.length : 3;
      for (const cue of matchedCues.slice(0, limit)) box.append(renderMatch(cue));
      if (matchedCues.length > limit) {
        const extra = matchedCues.length - limit;
        const more = node('button', `+${extra} more ${extra === 1 ? 'match' : 'matches'}`, 'more-matches');
        more.type = 'button';
        more.onclick = () => {
          clip.expandedQuery = searchQuery;
          const rest = matchedCues.slice(limit).map(renderMatch);
          more.replaceWith(...rest);
          updateMatch();
          rest[0].focus();
        };
        box.append(more);
      }
      clipList.append(box);
    }
  }
  clipList.scrollTop = scroll;
  updateMatch();
}

function list(items) {
  const reload = refreshId && refreshId === selected;
  refreshId = null;
  const old = clips;
  clips = new Map();
  let bytes = 0;
  for (const item of items) {
    const prior = old.get(item.id);
    clips.set(item.id, {
      ...item, poster: prior?.bytes === item.bytes ? prior.poster : null,
      expandedQuery: prior?.expandedQuery, requested: false, row: null
    });
    bytes += item.bytes;
  }
  $('#total').textContent = items.length ? `${size(bytes)} on this device` : 'No clips saved yet';
  $('#empty').hidden = items.length > 0;
  $('#detail').hidden = !items.length;
  updateAppFilters();
  if (!items.length) {
    resetSearch();
    thumbnails.disconnect();
    clipList.replaceChildren();
    $('#count').textContent = '0';
    selected = null;
    clearPlayer();
    return;
  }
  if (selected && !clips.has(selected)) {
    selected = null;
    clearPlayer();
  }
  if (searchQuery || appFilter) runSearch(true);
  else renderClips(Array.from(clips.values()), false);
  if (!selected) selectClip(items[0].id);
  else if (reload) selectClip(selected, true, pendingSeek?.seconds ?? video.currentTime);
  else updateActions();
}

function clearPlayer() {
  pendingSeek = null;
  video.pause();
  video.removeAttribute('src');
  video.load();
  showTranscript({ cues: [] });
  $('#mediaError').hidden = true;
  updateTime();
}

function seekTo(seconds) {
  const max = Number.isFinite(video.duration) && video.duration > 0 ? video.duration : seconds;
  video.currentTime = Math.max(0, Math.min(seconds, max));
  updateTime();
  current.at(-1)?.row.scrollIntoView({ block: 'center' });
}

function selectClip(id, reload = false, seekSeconds = null) {
  if (editing) return;
  if (selected === id && !reload) {
    if (seekSeconds != null) {
      if (video.readyState >= 1) {
        pendingSeek = null;
        seekTo(seekSeconds);
      } else {
        pendingSeek = { id, seconds: seekSeconds };
        updateTime();
        current.at(-1)?.row.scrollIntoView({ block: 'center' });
      }
    }
    return;
  }
  clips.get(selected)?.row?.removeAttribute('aria-current');
  selected = id;
  const clip = clips.get(id);
  clip?.row?.setAttribute('aria-current', true);
  $('#title').textContent = appName(id) || recordedAt(id);
  $('#title').title = id + '.mp4';
  // Start from the saved choice for a new transcript, then show every speaker.
  skipped = new Set(clip?.hasText ? [] : state.settings.skipTracks);
  clearPlayer();
  if (seekSeconds != null) pendingSeek = { id, seconds: seekSeconds };
  if (busy(id)) {
    $('#mediaError').hidden = false;
    $('#mediaError').textContent = 'Finishing your clip…';
  } else send('select', { id });
  updateActions();
}

const shown = cue => picks != null || !skipped.has(cue.speaker);
function clipTracks() {
  const clip = clips.get(selected);
  if (busy(selected)) return [];
  if (clip.hasText) {
    const speakers = [...new Set(cues.map(cue => cue.speaker).filter(Boolean))];
    return speakers.length > 1 ? speakers : [];
  }
  const [mix, ...sources] = clip.poster?.tracks || [];
  return mix === 'Mix' ? [...new Set(sources)] : [];
}

function chooseTracks() {
  for (const cue of cues) cue.row.hidden = !shown(cue);
  if (range && !cues.slice(range[0], range[1] + 1).some(shown)) selectCues();
  highlightTranscript();
  updateActions();
  updateTime();
}

function updateActions() {
  const clip = clips.get(selected);
  if (!clip) return;
  const info = clip.poster;
  const tracks = info?.tracks?.length > 1 ? `${info.tracks.length} audio tracks` : info?.audio === false && 'No audio';
  const details = [appName(selected) && recordedAt(selected), saveTriggers.get(clip.trigger)?.detail, 'MP4', size(clip.bytes), info?.burned && 'Captioned', tracks];
  $('#details').textContent = details.filter(Boolean).join('  ·  ');
  $('#details').title = [$('#details').textContent, info?.tracks?.join(', ')].filter(Boolean).join(' — ');
  $('#generate').hidden = clip.hasText || busy(selected) || info?.audio === false;
  $('#copyText').hidden = !clip.hasText || busy(selected);
  const names = clipTracks();
  trackSwitches('#clipTracks', names, skipped, chooseTracks);
  $('#clipTracks').setAttribute('aria-label', clip.hasText ? 'Speakers in transcript and captions' : 'Tracks to transcribe');
  $('#generate').disabled = names.length > 0 && names.every(name => skipped.has(name));
  $('#subtitles').disabled = !cues.some(shown) || Boolean(info?.burned);
  $('#mute').disabled = $('#volume').disabled = info?.audio === false;
  $('#censor').hidden = busy(selected) || info?.audio === false || !cues.some(c => c.words.length);
  $('#censor').disabled = state.exporting;
  $('#export').disabled = state.exporting || busy(selected) || !!picks;
  $('#export').replaceChildren(icon('share'), state.exporting && !picks ? 'Exporting…' : 'Export');
  $('#editClip').disabled = $('#copy').disabled = busy(selected) || !!picks;
  $('#more').disabled = !!picks;
  if (picks) updateCensor();
  if (busy(selected)) $('#transcript').replaceChildren(node('p', 'Transcribing on this device…'));
  else if (info?.audio === false && !clip.hasText) $('#transcript').replaceChildren(node('p', 'This clip has no audio track.'));
}

function spoken(cue, text = cue.text) {
  const badge = cue.speaker && node('span', cue.speaker, cue.speaker === 'Microphone' ? 'speaker mic' : 'speaker');
  if (badge) badge.title = cue.speaker;
  return [badge, node('span', text)].filter(Boolean);
}

function loadClip(message) {
  if (message.id !== selected || editing) return;
  video.src = message.url;
  showTranscript(message);
  if (!cues.length) $('#transcript').append(node('p', message.text || 'No transcript yet. Transcribe this clip in English on your device.'));
  updateActions();
  if (pendingSeek?.id === selected && video.readyState >= 1) {
    const target = pendingSeek.seconds;
    pendingSeek = null;
    seekTo(target);
  } else {
    updateTime();
    if (pendingSeek?.id === selected) current.at(-1)?.row.scrollIntoView({ block: 'center' });
  }
}

// Pressing the mouse elsewhere saves the open line. Replacing rows before the
// button comes up would lose that click, so wait for it.
let pressed = false, heldTranscript = null;
window.addEventListener('pointerdown', () => { pressed = true; }, true);
for (const type of ['pointerup', 'pointercancel']) window.addEventListener(type, () => setTimeout(() => {
  pressed = false;
  if (heldTranscript) updateTranscript(heldTranscript);
}), true);

// The host sends the saved file back after each edit. Keep the player running.
function updateTranscript(message) {
  heldTranscript = pressed ? message : null;
  if (pressed) return;
  if (searchQuery) runSearch(true); // The edit may add or remove a match.
  if (message.id !== selected || editing) return;
  if (message.censor && !video.hasAttribute('src')) return selectClip(selected, true);
  if (message.censor && message.cues.length) return censorMode(true, message);
  const list = $('#transcript'), scroll = list.scrollTop;
  const focused = cues.findIndex(({ row }) => row.contains(document.activeElement));
  const old = cues[focused], unsaved = rewording?.input.value;
  const from = anchor, lines = range, count = cues.length;
  rewording?.close(false);
  current = [];
  showTranscript(message);
  if (cues.length === count) {
    anchor = from;
    if (lines) selectCues(...lines);
  }
  if (!cues.length) list.append(node('p', message.text));
  // Don't leave lines hidden once their track button is gone.
  if (!clipTracks().length) skipped.clear();
  chooseTracks();
  list.scrollTop = scroll;
  // Saving one line must not interrupt the next, or lose the keyboard's place.
  const same = old && cues.find(c => c.start === old.start && c.end === old.end && c.text === old.text && c.speaker === old.speaker);
  if (same && unsaved != null) editCue(same, unsaved);
  else if (old) (same || cues.slice(focused).find(shown) || cues.findLast(shown))?.row.querySelector('.line').focus({ preventScroll: true });
}

function showTranscript(message, censor = false) {
  rewording?.close(true);
  revision = message.revision;
  cues = message.cues;
  current = [];
  picks = censor ? new Set() : null;
  $('#transcriptTitle').hidden = $('#openEditor').disabled = censor;
  $('#censorTools').hidden = !censor;
  $('#transcript').inert = false;
  anchor = dragging = null;
  $('#transcript').replaceChildren(...cues.map(cueRow));
  range = null;
  if (!picks) selectCues();
  highlightTranscript();
  previewMute();
}

function cueRow(cue, index) {
  const at = clock(cue.start / 1000);
  const row = cue.row = node('div', '', 'cue');
  const parts = spoken(cue);
  cue.span = parts.at(-1);
  if (picks) {
    const line = node('div', '', 'line words'), jump = node('button', at, 'jump');
    jump.title = `Jump to ${at}`;
    jump.onclick = () => seekTo(cue.start / 1000);
    cue.span.replaceChildren();
    let last = 0;
    for (const word of cue.words) {
      word.line = index;
      word.text = cue.text.slice(word.offset, word.offset + word.length);
      const button = word.button = node('button', word.text, 'word');
      button.setAttribute('aria-pressed', 'false');
      button.setAttribute('aria-label', word.text);
      button.title = 'Mask and mute this word';
      button.onclick = () => {
        maskWord(word, !picks.has(word));
        updateCensor();
      };
      cue.span.append(cue.text.slice(last, word.offset), button);
      last = word.offset + word.length;
    }
    cue.span.append(cue.text.slice(last));
    line.append(jump, ...parts);
    row.append(line);
    return row;
  }
  const line = node('button', '', 'line');
  line.title = 'Shift-click or drag to select several lines';
  line.append(node('time', at), ...parts);
  line.onclick = e => {
    if (e.shiftKey) return selectCues(anchor ?? index, index);
    anchor = index;
    selectCues();
    pendingSeek = null;
    video.currentTime = cue.start / 1000;
    updateTime();
  };
  line.ondblclick = () => editCue(cue);
  const edit = node('button', '', 'plain'), remove = node('button', '', 'plain');
  const burned = clips.get(selected)?.poster?.burned ? ' (captions already in the video won’t change)' : '';
  playerButton(edit, 'edit', `Edit line at ${at}${burned}`);
  playerButton(remove, 'trash', `Delete line at ${at}${burned}`);
  edit.onclick = () => editCue(cue);
  remove.onpointerdown = e => e.preventDefault(); // Don't save a half-edited line first.
  remove.onclick = () => {
    if (rewording?.cue === cue) rewording.close(false);
    saveCue(selected, cue, null);
  };
  row.append(line, edit, remove);
  return row;
}

function censorMode(active, message = { cues, revision }) {
  video.pause();
  const scroll = $('#transcript').scrollTop;
  showTranscript(message, active);
  chooseTracks();
  $('#transcript').scrollTop = scroll;
  $(active ? '#cancelCensor' : '#censor').focus({ preventScroll: true });
}
$('#censor').onclick = () => {
  if (!cues.some(c => c.needsTiming)) return censorMode(true);
  video.pause();
  send('time-words', { id: selected });
};
$('#cancelCensor').onclick = () => censorMode(false);

function maskWord(word, mask) {
  if (mask) picks.add(word);
  else picks.delete(word);
  word.button.setAttribute('aria-pressed', mask);
  word.button.textContent = mask ? '*'.repeat(word.length) : word.text;
  word.button.title = mask ? `Restore “${word.text}”` : 'Mask and mute this word';
}

function updateCensor() {
  const swears = cues.flatMap(c => c.words.filter(w => w.swear));
  const all = swears.every(w => picks.has(w));
  $('#selectSwears').hidden = !swears.length;
  $('#selectSwears').textContent = all ? 'Clear swears' : 'Select swears';
  $('#selectSwears').onclick = () => {
    for (const word of swears) maskWord(word, !all);
    updateCensor();
  };
  $('#censorCount').textContent = picks.size ? `${picks.size} selected` : '';
  $('#saveCensored').disabled = !picks.size || state.exporting;
  $('#saveCensored').textContent = state.exporting ? 'Saving…' : 'Save copy';
  $('#cancelCensor').disabled = $('#selectSwears').disabled = $('#transcript').inert = state.exporting;
  $('#censorHint').textContent = [
    picks.size ? 'Play to preview. Click a masked word to restore it.' : 'Click a word to mask it and mute that moment on all tracks.',
    [...picks].some(w => w.estimated) && 'Timing is estimated.',
    clips.get(selected)?.poster?.burned && 'Captions already in the picture won’t change.',
  ].filter(Boolean).join(' ');
  previewMute();
  updateTime();
}

$('#saveCensored').onclick = () => {
  video.pause();
  send('censor', { id: selected, revision, words: [...picks].map(({ line, offset }) => ({ line, offset })) });
};

// timeupdate alone can skip an entire short word. Keep the player's own
// mute choice separate so leaving a word or cancelling never undoes it.
function previewMute() {
  cancelAnimationFrame(previewFrame);
  const ms = video.currentTime * 1000;
  let mute = userMuted;
  if (picks?.size) {
    for (const word of picks) if (word.start <= ms && ms < word.end) { mute = true; break; }
    if (!video.paused) previewFrame = requestAnimationFrame(previewMute);
  }
  if (video.muted !== mute) video.muted = mute;
}

function saveCue(id, { start, end, text, speaker }, replacement) {
  send('edit-cue', { id, cue: { start, end, text, speaker }, text: replacement });
}

function editCue(cue, value = cue.text) {
  if (rewording?.cue === cue) return;
  const id = selected, line = cue.row.querySelector('.line'), input = node('input');
  const field = node('div', '', 'line');
  input.value = value;
  input.maxLength = 500;
  input.setAttribute('aria-label', `Transcript line at ${clock(cue.start / 1000)}`);
  field.append(node('time', clock(cue.start / 1000)), ...spoken(cue).slice(0, -1), input);
  function close(save) {
    if (rewording?.input !== input) return;
    rewording = null;
    const text = input.value.trim();
    if (save && text && text !== cue.text) {
      cue.span.replaceChildren(...highlightNodes(text, (!appFilter || appName(id) === appFilter) && searchPattern()));
      // The click that saves this line may also open Censor. Don't reuse its old words.
      cue.needsTiming = true;
      saveCue(id, cue, text);
    }
    field.replaceWith(line);
  }
  input.onblur = () => close(true);
  input.onkeydown = e => {
    if (e.isComposing || !['Enter', 'Escape'].includes(e.key)) return;
    e.preventDefault();
    e.stopPropagation();
    close(e.key === 'Enter');
    line.focus({ preventScroll: true });
  };
  selectCues();
  line.replaceWith(field);
  input.focus(); // Saves any other open line first.
  rewording = { cue, input, close };
}

function selectCues(from, to) {
  range = from == null ? null : [Math.min(from, to), Math.max(from, to)];
  cues.forEach(({ row }, i) => {
    const inside = Boolean(range) && i >= range[0] && i <= range[1];
    row.classList.toggle('selected', inside);
    row.querySelector('.line').setAttribute('aria-pressed', inside);
  });
  $('#clipCues').hidden = !range;
}
const cueAt = target => cues.findIndex(({ row }) => row.contains(target));
$('#transcript').onpointerdown = e => {
  dragging = e.button === 0 && !e.shiftKey && e.target.closest('button.line') ? cueAt(e.target) : null;
};
$('#transcript').onpointerover = e => {
  if (dragging == null || !(e.buttons & 1)) return;
  const index = cueAt(e.target);
  if (index < 0 || (index === dragging && !range)) return;
  anchor = dragging;
  selectCues(dragging, index);
};
window.addEventListener('pointerup', () => { dragging = null; });
$('#clipCues').onclick = () => {
  const lines = cues.slice(range[0], range[1] + 1).filter(shown);
  editClip(selected, { start: Math.min(...lines.map(c => c.start)) / 1000, end: Math.max(...lines.map(c => c.end)) / 1000 });
};

function updateTime() {
  const waiting = pendingSeek?.id === selected;
  const seconds = waiting ? pendingSeek.seconds : video.currentTime, end = video.duration || 0;
  $('#seek').max = end || 1;
  $('#seek').value = end ? Math.min(seconds, end) : 0;
  $('#seek').style.setProperty('--progress', (end ? Math.min(seconds, end) * 100 / end : 0) + '%');
  $('#position').textContent = clock(seconds);
  $('#duration').textContent = clock(Math.round(end));
  for (const control of ['#seek', '#play', '#fullscreen']) $(control).disabled = !end;
  const ms = Math.round(seconds * 1000);
  // Two tracks can speak at once.
  const active = cues.filter(c => shown(c) && ms >= c.start && ms < c.end);
  for (const cue of current) if (!active.includes(cue)) cue.row.removeAttribute('aria-current');
  for (const cue of active) {
    if (current.includes(cue)) continue;
    cue.row.setAttribute('aria-current', true);
    if (!video.paused && !rewording) cue.row.scrollIntoView({ block: 'nearest' });
  }
  const matchChanged = active.length !== current.length || active.some(cue => !current.includes(cue));
  current = active;
  if (matchChanged) updateMatch();
  $('#caption').hidden = !active.length || $('#subtitles').disabled || $('#subtitles').getAttribute('aria-pressed') !== 'true';
  $('#caption').replaceChildren(...active.map(cue => {
    const line = node('div');
    line.append(...spoken(cue, picks ? cue.span.textContent : cue.text));
    return line;
  }));
}

function playerButton(target, symbol, title) {
  const button = target instanceof Element ? target : $(target);
  button.replaceChildren(icon(symbol));
  button.title = title;
  button.setAttribute('aria-label', title);
}
video.onloadedmetadata = () => {
  if (pendingSeek?.id === selected) {
    const target = pendingSeek.seconds;
    pendingSeek = null;
    seekTo(target);
  } else updateTime();
};
video.ontimeupdate = updateTime;
video.ondurationchange = () => { drawMatchTicks(); updateTime(); };
video.onseeking = previewMute;
video.onplay = () => { previewMute(); playerButton('#play', 'pause', 'Pause'); };
video.onpause = () => playerButton('#play', 'play', 'Play');
video.onerror = () => {
  if (!video.hasAttribute('src')) return;
  pendingSeek = null;
  $('#mediaError').textContent = 'Cannot play this clip. Open it from your save folder.';
  $('#mediaError').hidden = false;
};
$('#play').onclick = $('#screen').onclick = () => {
  if (!video.duration) return;
  if (video.paused) video.play().catch(e => { if (e.name !== 'AbortError') notice('Could not start playback.'); });
  else video.pause();
};
$('#seek').oninput = e => { pendingSeek = null; video.currentTime = +e.target.value; updateTime(); };
function setVolume(percent) {
  // Keep the last audible level on the video so unmute restores it.
  if (percent > 0) video.volume = percent / 100;
  userMuted = percent === 0;
  previewMute();
  const volume = $('#volume');
  volume.value = percent;
  volume.style.setProperty('--progress', `${percent}%`);
  volume.title = `Volume: ${percent}%`;
  playerButton('#mute', userMuted ? 'mute' : 'sound', userMuted ? 'Unmute' : 'Mute');
}
$('#volume').oninput = e => setVolume(e.target.valueAsNumber);
$('#mute').onclick = () => setVolume(userMuted ? Math.round(video.volume * 100) : 0);
$('#subtitles').onclick = e => {
  const enabled = e.currentTarget.getAttribute('aria-pressed') !== 'true';
  e.currentTarget.setAttribute('aria-pressed', enabled);
  playerButton('#subtitles', 'cc', enabled ? 'Hide captions' : 'Show captions');
  updateTime();
};
$('#fullscreen').onclick = () => document.fullscreenElement ? document.exitFullscreen() : $('#player').requestFullscreen();

// The editor takes over the library workspace, never the tray or capture.
const host = $('#editor'), switcher = $('#openEditor');
const root = host.attachShadow({ mode: 'open' });
const stylesheet = node('link'), mount = node('div');
stylesheet.rel = 'stylesheet';
stylesheet.href = 'editor.css';
mount.style.height = '100%';
root.append(stylesheet, mount);
const editorTitle = switcher.title;
let editing = false;

function replays() {
  return Array.from(clips.values(), ({ id, poster }) => ({
    id, name: appName(id) || time(id), date: appName(id) ? `${day(id)} · ${time(id)}` : day(id),
    poster: poster?.image && 'data:image/jpeg;base64,' + poster.image, busy: busy(id),
  }));
}

async function editClip(anchor, spoken = null) {
  if (editing) return;
  const position = pendingSeek?.id === anchor ? pendingSeek.seconds : video.currentTime;
  clearPlayer();
  editing = true;
  $('#library').classList.add('editing');
  host.hidden = false;
  switcher.title = 'Back to clips';
  switcher.replaceChildren(icon('arrow'), 'Clips');
  try {
    await ReelbackEditor.start(mount, { anchor, position, spoken, clips: replays(), mac: state.mac, settings: state.settings, send, showClip: closeEditor });
  } catch (error) {
    closeEditor();
    notice(String(error));
  }
}

function closeEditor(id = selected) {
  editing = false;
  window.ReelbackEditor?.stop();
  $('#library').classList.remove('editing');
  host.hidden = true;
  switcher.title = editorTitle;
  switcher.replaceChildren(icon('cut'), 'Editor');
  if (clips.has(id)) selectClip(id, true);
  else send('refresh');
}
$('#editClip').onclick = () => editClip(selected);
switcher.onclick = () => editing ? closeEditor() : editClip(null);
window.addEventListener('dragover', e => e.preventDefault());
window.addEventListener('drop', e => {
  e.preventDefault();
  if (!editing || !e.dataTransfer.files.length) return;
  // WebView2 hands real File objects to the host, never paths from script.
  // On Mac, LibraryView reads the URLs from the native drag pasteboard.
  channel.postMessageWithAdditionalObjects?.({ x: e.clientX, y: e.clientY }, [...e.dataTransfer.files]);
});

// Actions always address an ID in the current folder. The native host owns paths.
$('#copy').onclick = () => send('copy', { id: selected });
$('#copyText').onclick = () => send('copy-text', { id: selected });
$('#generate').onclick = () => send('transcribe', { id: selected, skip: [...skipped] });
$('#more').onclick = e => {
  const rect = e.currentTarget.getBoundingClientRect();
  contextMenu(rect.right - 199, rect.bottom + 4);
};
$('#player').oncontextmenu = e => { e.preventDefault(); contextMenu(e.clientX, e.clientY); };
function contextMenu(x, y) {
  if (picks) return;
  menu.replaceChildren();
  function action(name, symbol, callback, disabled) {
    const item = node('button');
    item.setAttribute('role', 'menuitem');
    item.append(icon(symbol), name);
    item.disabled = disabled;
    item.onclick = () => { menu.hidden = true; callback(); };
    menu.append(item);
  }
  action('Edit clip', 'cut', $('#editClip').onclick, busy(selected));
  action('Copy video', 'copy', $('#copy').onclick, busy(selected));
  if (!$('#copyText').hidden) action('Copy transcript', 'text', $('#copyText').onclick);
  if (!$('#generate').hidden) action('Transcribe', 'text', $('#generate').onclick, $('#generate').disabled);
  action('Export as…', 'share', openExport, busy(selected) || state.exporting);
  menu.append(node('hr'));
  action(state.mac ? 'Show in Finder' : 'Show in Explorer', 'folder', () => send('reveal', { id: selected }));
  menu.hidden = false;
  menu.style.left = Math.max(6, Math.min(x, innerWidth - menu.offsetWidth - 6)) + 'px';
  menu.style.top = Math.max(6, Math.min(y, innerHeight - menu.offsetHeight - 6)) + 'px';
  menu.querySelector('button:enabled').focus({ preventScroll: true });
}
document.addEventListener('pointerdown', e => { if (!menu.contains(e.target)) menu.hidden = true; });
document.addEventListener('focusin', e => { if (!menu.contains(e.target)) menu.hidden = true; });
window.onblur = () => { menu.hidden = true; };
document.onkeydown = e => {
  if (editing || dialog.open || picker.open) return;
  if (!draft && !$('#library').hidden && clips.size && (e.metaKey || e.ctrlKey) && !e.altKey && !e.shiftKey && e.key.toLowerCase() === 'f') {
    e.preventDefault();
    menu.hidden = true;
    clipSearch.focus();
    clipSearch.select();
    return;
  }
  if (!menu.hidden) {
    const buttons = [...menu.querySelectorAll('button:enabled')];
    if (e.key === 'Escape') { menu.hidden = true; clips.get(selected)?.row?.focus(); }
    if (['ArrowUp', 'ArrowDown'].includes(e.key)) {
      e.preventDefault();
      buttons[(buttons.indexOf(document.activeElement) + (e.key === 'ArrowUp' ? -1 : 1) + buttons.length) % buttons.length].focus();
    }
  } else if (draft && e.key === 'Escape' && draft.enabled != null) library();
  else if (!draft && picks && !e.defaultPrevented && e.key === 'Escape') $('#cancelCensor').click();
  else if (!draft && range && e.key === 'Escape') selectCues();
  else if (!draft && selected && e.code === 'Space' && e.target === document.body) $('#play').click();
};

function openExport() {
  video.pause();
  const clip = clips.get(selected);
  $('#exportInfo').textContent = [appName(selected), recordedAt(selected), size(clip.bytes)].filter(Boolean).join(' · ');
  $('#options').replaceChildren();
  $('#captionExport').checked = false;
  function chooseCaptions() {
    const burn = !$('#captionExport').disabled && $('#captionExport').checked;
    trackSwitches('#captionTracks', burn ? clipTracks() : [], skipped, () => { chooseTracks(); chooseCaptions(); });
    $('#convert').disabled = burn && !cues.some(shown);
  }
  $('#captionExport').onchange = chooseCaptions;
  function setFormat(format) {
    for (const b of $('#options').children) b.setAttribute('aria-pressed', format === b.dataset.format);
    const burned = clip.poster?.burned;
    $('#exportCensor').hidden = !state.settings.censorSwearing || clip.poster?.audio === false;
    $('#exportCensor').textContent = 'Censor swearing is on.' + (burned && format !== 'm4a' ? ' Captions already in the picture won’t change.' : '');
    $('#captionExport').disabled = format === 'm4a' || !cues.length || Boolean(burned);
    $('#burnLabel').textContent = burned ? 'Captions already in video' : cues.length ? 'Burn in captions' : 'No captions available';
    $('#captionExport').closest('label').hidden = format === 'm4a';
    $('#convert').onclick = () => {
      const burn = !$('#captionExport').disabled && $('#captionExport').checked;
      send('export', { id: clip.id, format, burn, skip: [...skipped] });
      dialog.close();
    };
    chooseCaptions();
  }
  for (const [format, name, description] of formats) {
    const button = node('button');
    button.dataset.format = format;
    button.disabled = format === 'm4a' && clip.poster?.audio === false;
    button.append(node('strong', name), node('span', description), icon('check'));
    button.onclick = () => setFormat(format);
    $('#options').append(button);
  }
  const preferred = state.settings.exportFormat;
  setFormat(preferred === 'm4a' && clip.poster?.audio === false ? 'mp4' : preferred);
  dialog.showModal();
  $('#options [aria-pressed=true]').focus();
}
$('#export').onclick = openExport;
$('#closeExport').onclick = () => dialog.close();

window.receive = message => {
  switch (message.type) {
    case 'editReply': case 'editBatch': case 'editDrop': case 'editProgress':
      if (editing) ReelbackEditor.receive(message);
      break;
    case 'state': updateState(message); break;
    case 'applications': if (picker.open) { runningApps = message.names; showApps(); } break;
    case 'clip-saver': showSaver(message.sources); break;
    case 'library':
      list(message.clips);
      if (editing) ReelbackEditor.updateLibrary(replays());
      break;
    case 'search':
      if (message.request !== searchSeq) break;
      clipList.removeAttribute('aria-busy');
      renderClips(message.clips, true);
      if (openOnReply && document.activeElement === clipSearch) openFirstResult();
      openOnReply = false;
      break;
    case 'folder': draft.folder = message.folder; updateFields(); break;
    case 'applied': library(); break;
    case 'invalid': $('#apply').disabled = $('#resumeApps').disabled = false; hint(message.message); break;
    case 'poster': poster(message); break;
    case 'clip': loadClip(message); break;
    case 'transcript': updateTranscript(message); break;
    case 'censored':
      if (message.id === selected && picks && clips.has(message.copy)) {
        if (searchQuery || appFilter) { resetSearch(); updateAppFilters(); runSearch(true); }
        selectClip(message.copy);
        clips.get(message.copy).row?.scrollIntoView({ block: 'nearest' });
      }
      break;
    case 'updated': if (message.id === selected && clips.has(selected)) selectClip(selected, true); break;
    case 'notice': notice(message.message); break;
  }
};

window.chrome?.webview?.addEventListener('message', e => window.receive(e.data));
if (channel) send('ready');
else notice('Open Rewind Cat from the desktop app.');
