import { ALLOW_ID, BLOCK_ID, DEFAULT_DOMAINS, buildRules, normalizeDomains, permitsRequests, targetedUrl } from './policy.mjs';
import { createNativeClient } from './native.mjs';

const dnr = chrome.declarativeNetRequest;
const session = chrome.storage.session;
const local = chrome.storage.local;
const pausePage = chrome.runtime.getURL('pause.html');
const alarm = 'safenet-reconcile';
const popup = chrome.runtime.getURL('popup.html');

let armed = false;
let domains = DEFAULT_DOMAINS;
let verdict = null;
let appliedAllow = null;
let ready = false;
let configuring = false;
let ruleError = false;
let guarded = false;
let published = '';
let observers = 0;
let policyQueue = Promise.resolve();
let reconcileQueued = false;

function runPolicy(operation) {
  const result = policyQueue.then(operation);
  policyQueue = result.catch(() => {});
  return result;
}

const native = createNativeClient(value => {
  verdict = value;
  requestReconcile();
});

function requestReconcile() {
  if (reconcileQueued) return;
  reconcileQueued = true;
  void runPolicy(async () => {
    reconcileQueued = false;
    await ensureReady();
    await reconcile();
  }).catch(() => {});
}

async function ensureReady() {
  if (ready) return;
  // Session rules can outlive a worker instance within the same browser session.
  await replaceAllows([]).catch(() => {});
  const persisted = (await dnr.getDynamicRules()).find(rule => rule.id === BLOCK_ID);
  armed = !!persisted;
  guarded = persisted?.priority === 3;
  domains = persisted ? normalizeDomains(persisted.condition.requestDomains) : await savedDomains();
  if (appliedAllow === null) await protectAgainstStaleAllow();
  ready = true;
  native.setActive(armed || observers > 0);
}

async function savedDomains() {
  const { domainDraft } = await local.get('domainDraft');
  try {
    return normalizeDomains(domainDraft ?? DEFAULT_DOMAINS);
  } catch {
    return DEFAULT_DOMAINS;
  }
}

async function replaceAllows(next) {
  const key = next.join(',');
  if (key === appliedAllow) return;
  try {
    await dnr.updateSessionRules({ removeRuleIds: [ALLOW_ID], addRules: buildRules(next, 'allow') });
    appliedAllow = key;
  } catch (error) {
    appliedAllow = null;
    throw error;
  }
}

async function writeBlockRules(hosts, guard = false) {
  const rules = buildRules(hosts, 'block');
  if (guard) rules[0].priority = 3;
  await dnr.updateDynamicRules({ removeRuleIds: [BLOCK_ID], addRules: rules });
  guarded = guard;
}

async function protectAgainstStaleAllow() {
  ruleError = true;
  try {
    await replaceAllows([]);
  } catch {
    if (armed && !guarded) {
      // If Chrome refuses to revoke a session allow, try overriding it with
      // the persistent block. Keep retrying even if both API calls fail.
      await writeBlockRules(domains, true).catch(() => {});
    }
  }
}

function desiredAllows() {
  return armed && !guarded && permitsRequests(verdict, Date.now()) ? domains : [];
}

function canRestore(url) {
  return !configuring && (!armed || !targetedUrl(url, domains) ||
    (!ruleError && appliedAllow === domains.join(',') && permitsRequests(verdict, Date.now())));
}

async function reconcile() {
  try {
    if (guarded || appliedAllow === null) {
      await replaceAllows([]);
      if (guarded) await writeBlockRules(domains);
    }
    // Recheck after Chrome applies an asynchronous rule update. A disconnect
    // or a newer response may have arrived while the operation was pending.
    let next = desiredAllows();
    while (appliedAllow !== next.join(',')) {
      await replaceAllows(next);
      next = desiredAllows();
    }
    ruleError = false;
  } catch {
    await protectAgainstStaleAllow();
  }
  return publish();
}

async function publish() {
  const fresh = verdict && Date.now() < verdict.expiresAt ? verdict : null;
  const state = {
    armed, domains, ruleError,
    state: fresh?.state ?? 'unavailable',
    country: fresh?.country ?? null,
    zoneOffsets: fresh?.zoneOffsets ?? null,
  };
  const key = JSON.stringify(state);
  if (key !== published) {
    await session.set({ protectionStatus: state });
    published = key;
    requestTabSweep();
  }
  return state;
}

async function configure(input, enabled) {
  const next = normalizeDomains(input);
  if (armed === enabled && domains.join(',') === next.join(',')) return reconcile();
  configuring = true;
  try {
    await replaceAllows([]);
    await local.set({ domainDraft: next });
    // The persistent rule is the committed opt-in and armed domain list.
    await writeBlockRules(enabled ? next : []);
    armed = enabled;
    domains = next;
    native.setActive(armed || observers > 0);
  } finally {
    configuring = false;
    await reconcile();
    requestTabSweep();
  }
  return publish();
}

let tabQueue = Promise.resolve();
let fullSweep = false;
const pendingTabs = new Set();
let tabSweepRunning = false;

function tabWork(operation) {
  tabQueue = tabQueue.then(operation).catch(() => {});
}

function requestTabSweep(id) {
  if (Number.isInteger(id) && id >= 0) pendingTabs.add(id);
  else fullSweep = true;
  if (tabSweepRunning) return;
  tabSweepRunning = true;
  tabWork(async () => {
    try {
      while (ready && !configuring && (fullSweep || pendingTabs.size)) {
        const all = fullSweep;
        const ids = [...pendingTabs];
        fullSweep = false;
        pendingTabs.clear();
        const tabs = all ? await chrome.tabs.query({}) : await Promise.all(ids.map(getTab));
        for (const tab of tabs) {
          if (!tab || tab.incognito || tab.id < 0) continue;
          try {
            await reconcileTab(tab);
          } catch {
            // A tab can close or Chrome can refuse a navigation while it is dragged.
            // A later tab event or the watchdog will retry.
          }
        }
      }
    } finally {
      tabSweepRunning = false;
    }
  });
}

function getTab(id) {
  return chrome.tabs.get(id).catch(() => null);
}

function tabKey(id) {
  return `paused-tab:${id}`;
}

function visibleDestination(tab) {
  return tab.pendingUrl || tab.url;
}

async function reconcileTab(tab) {
  if (configuring) return;
  const destination = visibleDestination(tab);
  if (destination?.startsWith(`${pausePage}#`)) {
    const key = tabKey(tab.id);
    const record = (await session.get(key))[key];
    if (typeof record?.domain !== 'string' || !/^[\da-f-]{36}$/.test(record.token) ||
        destination !== `${pausePage}#${record.token}`) return;
    if (normalizeDomains([record.domain])[0] !== record.domain) return;
    const url = targetedUrl(record.url, [record.domain]);
    if (!url || !canRestore(url)) return;
    const current = await getTab(tab.id);
    if (current?.url === destination && visibleDestination(current) === destination && canRestore(url)) {
      await chrome.tabs.update(tab.id, { url });
    }
    return;
  }

  if (!armed) return;
  const url = targetedUrl(destination, domains);
  if (!url || canRestore(url)) return;
  const domain = domains.find(host => targetedUrl(url, [host]));
  const key = tabKey(tab.id);
  const token = crypto.randomUUID();
  await session.set({ [key]: { token, url, domain } });
  // Re-read the tab just before navigation to avoid overriding a move to an
  // unrelated site while Chrome was writing the session record.
  const current = await getTab(tab.id);
  if (!current || visibleDestination(current) !== destination || configuring || canRestore(url)) {
    await session.remove(key);
    return;
  }
  try {
    await chrome.tabs.update(tab.id, { url: `${pausePage}#${token}` });
  } catch (error) {
    await session.remove(key);
    throw error;
  }
}

async function ensureAlarm() {
  if (!(await chrome.alarms.get(alarm))) await chrome.alarms.create(alarm, { periodInMinutes: 0.5 });
}

function bootstrap() {
  void ensureAlarm().catch(() => {});
  requestReconcile();
}

chrome.runtime.onStartup.addListener(bootstrap);
chrome.runtime.onInstalled.addListener(bootstrap);
chrome.alarms.onAlarm.addListener(event => {
  if (event.name === alarm) {
    requestReconcile();
    requestTabSweep();
  }
});
chrome.tabs.onUpdated.addListener((id, change) => {
  if (change.url !== undefined || change.status !== undefined) requestTabSweep(id);
});
chrome.tabs.onRemoved.addListener(id => tabWork(() => session.remove(tabKey(id))));

chrome.runtime.onConnect.addListener(port => {
  if (port.name !== 'status-view' || port.sender?.url !== popup) return;
  observers += 1;
  port.onDisconnect.addListener(() => {
    observers -= 1;
    if (ready) native.setActive(armed || observers > 0);
  });
  if (ready) native.setActive(true);
});

async function isParkedTab(sender) {
  if (!Number.isInteger(sender.tab?.id)) return false;
  const key = tabKey(sender.tab.id);
  const record = (await session.get(key))[key];
  return typeof record?.token === 'string' && sender.url === `${pausePage}#${record.token}`;
}

chrome.runtime.onMessage.addListener((message, sender, respond) => {
  const popupSender = sender.url === popup;
  const pauseSender = sender.url?.split('#')[0] === pausePage;
  if (!(popupSender || pauseSender) || !['status', 'configure'].includes(message?.type)) return;
  if (message.type === 'configure' &&
      (!popupSender || typeof message.enabled !== 'boolean' || typeof message.domains !== 'string')) return;
  void runPolicy(async () => {
    await ensureReady();
    return message.type === 'configure' ? configure(message.domains, message.enabled) : reconcile();
  }).then(
    async status => respond({ status, resumable: pauseSender && await isParkedTab(sender) }),
  ).catch(() => respond({ error: true }));
  return true;
});

bootstrap();
