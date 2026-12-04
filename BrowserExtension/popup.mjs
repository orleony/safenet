import { normalizeDomains } from './policy.mjs';

const element = id => document.getElementById(id);
const form = element('protection-form');
const fields = element('protection-fields');
const domainField = element('domains');
const enabledField = element('enabled');
const result = element('save-result');
let editing = false;

const labels = {
  allowed: ['Запросы разрешены', 'SafeNet разрешает запросы к выбранным сайтам.'],
  blocked: ['Запросы заблокированы', 'Проверьте VPN и состояние защиты в SafeNet.'],
  paused: ['SafeNet на паузе', 'Запросы разрешены на время общей паузы SafeNet.'],
  unavailable: ['SafeNet недоступен', 'Выбранные сайты заблокированы. Откройте SafeNet и проверьте подключение расширения.'],
};

function utcLabel(offset) {
  const minutes = Math.abs(offset);
  return `UTC${offset < 0 ? '−' : '+'}${String(Math.floor(minutes / 60)).padStart(2, '0')}:${String(minutes % 60).padStart(2, '0')}`;
}

function render(status) {
  let [title, detail] = status.armed ? labels[status.state] : [
    'Защита выключена', 'Включите защиту, чтобы SafeNet мог приостанавливать эти сайты.',
  ];
  if (status.ruleError) {
    title = 'Ошибка правил Chrome';
    detail = 'Chrome не подтвердил состояние сетевых правил. Откройте страницу расширений и перезагрузите SafeNet.';
  }
  element('status').textContent = title;
  element('protection-detail').textContent = detail;
  if (!editing) {
    enabledField.checked = status.armed;
    domainField.value = status.domains.join('\n');
  }
  element('country').textContent = status.country || 'Неизвестна';
  const offset = -new Date().getTimezoneOffset();
  const zone = Intl.DateTimeFormat().resolvedOptions().timeZone;
  element('zone').textContent = [zone, utcLabel(offset)].filter(Boolean).join(' · ');
  const hint = element('offset-hint');
  const offsets = status.zoneOffsets;
  const mismatch = !!offsets && !offsets.includes(offset);
  hint.hidden = !!offsets && !mismatch;
  hint.classList.toggle('notice', mismatch);
  hint.textContent = mismatch
    ? `Смещение браузера отличается от смещений страны выхода (${offsets.map(utcLabel).join(', ')}). Проверьте часовой пояс системы.`
    : 'Сравнение недоступно: SafeNet пока не передал смещения страны выхода.';
}

function showSave(message, error = false) {
  result.hidden = !message;
  result.textContent = message;
  result.classList.toggle('notice', error);
}

function showUnavailable() {
  element('status').textContent = 'Состояние недоступно';
  element('protection-detail').textContent = 'Проверьте SafeNet на странице расширений Chrome.';
}

async function send(message) {
  const response = await chrome.runtime.sendMessage(message);
  if (!response?.status) throw new Error('Состояние расширения недоступно');
  return response.status;
}

async function load() {
  // Closing the popup releases the connection. When disarmed, only an open
  // popup needs the native host for country and time-zone diagnostics.
  const port = chrome.runtime.connect({ name: 'status-view' });
  port.onDisconnect.addListener(() => {
    void chrome.runtime.lastError;
  });
  const status = await send({ type: 'status' });
  render(status);
  fields.disabled = false;
}

chrome.storage.onChanged.addListener((changes, area) => {
  if (area === 'session' && changes.protectionStatus?.newValue) render(changes.protectionStatus.newValue);
});

form.addEventListener('input', () => {
  editing = true;
  showSave('');
});
form.addEventListener('submit', async event => {
  event.preventDefault();
  let domains;
  try {
    domains = normalizeDomains(domainField.value).join('\n');
  } catch (error) {
    showSave(error.message, true);
    return;
  }
  const enabled = enabledField.checked;
  fields.disabled = true;
  showSave('');
  try {
    const status = await send({ type: 'configure', domains, enabled });
    editing = false;
    render(status);
    showSave('Настройки сохранены.');
  } catch {
    showSave('Не удалось применить настройки. Проверьте состояние расширения и повторите.', true);
  } finally {
    fields.disabled = false;
  }
});

const policy = chrome.privacy.network.webRTCIPHandlingPolicy;
const restriction = 'disable_non_proxied_udp';
const restrict = element('restrict');
const rtcPolicy = element('rtc-policy');
let settingBusy = false;

async function showPolicy() {
  const { value, levelOfControl } = await policy.get({});
  const ours = levelOfControl === 'controlled_by_this_extension';
  const editable = ours || levelOfControl === 'controllable_by_this_extension';
  restrict.checked = ours && value === restriction;
  restrict.disabled = settingBusy || !editable;
  if (!editable) {
    rtcPolicy.textContent = value === restriction
      ? 'Ограничение включено другой настройкой Chrome.'
      : 'Этой настройкой управляет Chrome или другое расширение.';
  } else if (value === restriction && !ours) {
    rtcPolicy.textContent = 'Ограничение уже действует в Chrome.';
  } else {
    rtcPolicy.textContent = 'Настройка действует на весь профиль Chrome и может повлиять на звонки.';
  }
}

function policyUnavailable() {
  restrict.disabled = true;
  rtcPolicy.textContent = 'Настройка WebRTC недоступна.';
}

restrict.addEventListener('change', async () => {
  settingBusy = true;
  restrict.disabled = true;
  let failed = false;
  try {
    if (restrict.checked) await policy.set({ value: restriction, scope: 'regular' });
    else await policy.clear({ scope: 'regular' });
  } catch {
    failed = true;
  } finally {
    settingBusy = false;
    try {
      await showPolicy();
      if (failed) rtcPolicy.textContent = 'Не удалось изменить настройку WebRTC. Проверьте настройки Chrome.';
    } catch {
      policyUnavailable();
    }
  }
});
policy.onChange.addListener(() => void showPolicy().catch(policyUnavailable));

async function collectCandidates() {
  const connection = new RTCPeerConnection({ iceServers: [{ urls: 'stun:stun.l.google.com:19302' }] });
  const candidates = new Map();
  let timer;
  let stunError = false;
  try {
    const done = new Promise(resolve => {
      timer = setTimeout(() => resolve(false), 8000);
      connection.onicecandidate = ({ candidate }) => {
        if (!candidate) resolve(true);
        else if (candidate.address) candidates.set(
          `${candidate.type}|${candidate.address}|${candidate.protocol}`,
          { type: candidate.type, address: candidate.address, protocol: candidate.protocol },
        );
      };
      connection.onicecandidateerror = () => { stunError = true; };
    });
    const offer = (async () => {
      connection.createDataChannel('diagnostic');
      await connection.setLocalDescription(await connection.createOffer());
      return done;
    })();
    const complete = await Promise.race([offer, done]);
    return { complete, stunError, candidates: [...candidates.values()] };
  } finally {
    clearTimeout(timer);
    connection.close();
  }
}

const rtcCheck = element('rtc-check');
const rtcResult = element('rtc-result');
rtcCheck.addEventListener('click', async () => {
  rtcCheck.disabled = true;
  rtcResult.hidden = false;
  rtcResult.textContent = 'Собираем кандидаты WebRTC…';
  try {
    const { candidates, complete, stunError } = await collectCandidates();
    const summary = document.createElement('p');
    summary.textContent = candidates.some(candidate => candidate.type === 'srflx')
      ? 'STUN вернул внешний адрес. Сравните его с IP выхода VPN.'
      : 'Кандидат с внешним адресом от STUN не получен.';
    rtcResult.replaceChildren(summary);
    if (!complete || stunError) {
      const note = document.createElement('p');
      note.className = 'muted';
      note.textContent = !complete ? 'Время проверки истекло. Результаты могут быть неполными.'
        : 'Часть STUN-запросов завершилась ошибкой.';
      rtcResult.append(note);
    }
    if (candidates.length) {
      const list = document.createElement('ul');
      for (const { type, address, protocol } of candidates) {
        const item = document.createElement('li');
        item.textContent = `${type} · ${address} · ${protocol}`;
        list.append(item);
      }
      rtcResult.append(list);
    }
  } catch {
    rtcResult.textContent = 'Проверка WebRTC недоступна в этом браузере.';
  } finally {
    rtcCheck.disabled = false;
  }
});

void load().catch(showUnavailable);
void showPolicy().catch(policyUnavailable);
