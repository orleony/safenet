export const DEFAULT_DOMAINS = ['chatgpt.com', 'claude.ai', 'gemini.google.com', 'perplexity.ai'];
export const BLOCK_ID = 1;
export const ALLOW_ID = 2;

const RESOURCE_TYPES = [
  'main_frame', 'sub_frame', 'stylesheet', 'script', 'image', 'font', 'object',
  'xmlhttprequest', 'ping', 'csp_report', 'media', 'websocket', 'webtransport', 'webbundle', 'other',
];
const LABEL = '[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?';
const HOST = new RegExp(`^(?:${LABEL}\\.)+${LABEL}$`);

function parseURL(value) {
  try {
    return new URL(value);
  } catch {
    return null;
  }
}

export function normalizeDomains(input) {
  const values = Array.isArray(input) ? input : input.split(/[\s,]+/).filter(Boolean);
  if (!values.length || values.length > 64) throw new Error('Укажите от 1 до 64 доменов.');
  const result = values.map(value => {
    const host = typeof value === 'string' ? value.trim().toLowerCase() : '';
    if (host.length > 253 || !HOST.test(host) || !/[a-z]/.test(host.split('.').at(-1)) ||
        parseURL(`https://${host}/`)?.hostname !== host) {
      throw new Error('Укажите домены в формате example.com. Для IDN используйте Punycode.');
    }
    return host;
  });
  return [...new Set(result)];
}

export function buildRules(domains, type) {
  if (!domains.length) return [];
  return [{
    id: type === 'block' ? BLOCK_ID : ALLOW_ID,
    priority: type === 'block' ? 1 : 2,
    action: { type },
    condition: { requestDomains: normalizeDomains(domains), resourceTypes: [...RESOURCE_TYPES] },
  }];
}

export function parseStatus(message, now) {
  if (!message || !['allowed', 'blocked', 'paused', 'unavailable'].includes(message.state) ||
      !(message.country === null || (typeof message.country === 'string' && /^[A-Z]{2}$/.test(message.country)))) {
    return null;
  }
  const reply = { state: message.state, country: message.country, expiresAt: now + 7000 };
  const offsets = message.zoneOffsets;
  if (message.country && Array.isArray(offsets) && offsets.length > 0 && offsets.length <= 1681 &&
      offsets.every(offset => Number.isInteger(offset) && Math.abs(offset) <= 840)) {
    reply.zoneOffsets = [...new Set(offsets)].sort((a, b) => a - b);
  }
  return reply;
}

export function permitsRequests(verdict, now) {
  return !!verdict && now < verdict.expiresAt && ['allowed', 'paused'].includes(verdict.state);
}

export function targetedUrl(value, domains) {
  if (typeof value !== 'string' || !/^https?:\/\//i.test(value)) return null;
  const url = parseURL(value);
  if (!url || url.username || url.password) return null;
  const host = url.hostname.replace(/\.+$/, '');
  return domains.some(domain => host === domain || host.endsWith(`.${domain}`)) ? url.href : null;
}
