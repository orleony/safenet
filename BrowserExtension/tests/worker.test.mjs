import assert from 'node:assert/strict';
import { createHash, randomUUID } from 'node:crypto';
import { readFile } from 'node:fs/promises';
import { setImmediate } from 'node:timers/promises';
import test from 'node:test';
import { buildRules } from '../policy.mjs';

const origin = 'chrome-extension://cmgooibagepnodhololmoiihmhnfjkme/';
const target = 'https://example.com/conversation#part';
const unrelated = 'https://unrelated.test/';

test('manifest key yields the native host allowlist ID', async () => {
  const manifest = JSON.parse(await readFile(new URL('../manifest.json', import.meta.url), 'utf8'));
  const hash = createHash('sha256').update(Buffer.from(manifest.key, 'base64')).digest('hex');
  const id = [...hash.slice(0, 32)].map(digit => String.fromCharCode(97 + parseInt(digit, 16))).join('');
  assert.equal(id, new URL(origin).hostname);
});

function event() {
  const listeners = [];
  return {
    addListener(listener) { listeners.push(listener); },
    emit(...args) { for (const listener of listeners) listener(...args); },
  };
}

function storage() {
  const data = {};
  return {
    data,
    async get(key) { return { [key]: data[key] }; },
    async set(values) { Object.assign(data, values); },
    async remove(key) { delete data[key]; },
  };
}

test('restarts blocked, restores only parked tabs, and falls back on a failed revocation', async t => {
  const messages = event();
  const updates = event();
  const local = storage();
  const session = storage();
  const commands = [];
  const navigations = [];
  const tabs = new Map([
    [1, { id: 1, url: target }],
    [2, { id: 2, url: unrelated }],
    [3, { id: 3, url: 'https://example.com/' }],
  ]);
  let dynamic = buildRules(['example.com'], 'block');
  let sessionRules = buildRules(['example.com'], 'allow');
  let rejectSessionWrites = false;
  const nativePort = {
    onMessage: event(),
    onDisconnect: event(),
    postMessage: message => commands.push(message),
    disconnect() {},
  };
  const setSession = session.set;
  session.set = async values => {
    await setSession(values);
    // The person leaves the selected site while its pause record is written.
    if (values['paused-tab:3']) tabs.get(3).url = unrelated;
  };
  globalThis.crypto ??= { randomUUID };
  globalThis.chrome = {
    runtime: {
      getURL: path => origin + path,
      onMessage: messages,
      onConnect: event(),
      onStartup: event(),
      onInstalled: event(),
      connectNative: name => {
        assert.equal(name, 'local.safenet.browser');
        return nativePort;
      },
    },
    alarms: { onAlarm: event(), get: async () => null, create: async () => {} },
    storage: { local, session },
    declarativeNetRequest: {
      getDynamicRules: async () => dynamic,
      updateDynamicRules: async ({ addRules }) => { dynamic = addRules; },
      updateSessionRules: async ({ addRules }) => {
        if (rejectSessionWrites) throw new Error('DNR write rejected');
        sessionRules = addRules;
      },
    },
    tabs: {
      onUpdated: updates,
      onRemoved: event(),
      query: async () => [...tabs.values()].map(tab => ({ ...tab })),
      get: async id => ({ ...tabs.get(id) }),
      update: async (id, { url }) => {
        navigations.push([id, url]);
        tabs.get(id).url = url;
        updates.emit(id, { url });
      },
    },
  };
  function message(value) {
    return new Promise(resolve => messages.emit(value, { url: origin + 'popup.html' }, resolve));
  }

  await import('../worker.mjs');
  t.after(async () => {
    rejectSessionWrites = false;
    const result = await message({ type: 'configure', domains: 'example.com', enabled: false });
    assert.equal(result.status.armed, false);
    assert.deepEqual(dynamic, []);
    delete globalThis.chrome;
  });

  const boot = await message({ type: 'status' });
  assert.equal(boot.status.armed, true);
  assert.equal(boot.status.state, 'unavailable');
  assert.deepEqual(sessionRules, []);
  assert.deepEqual(commands, [{ command: 'status' }]);
  await setImmediate();
  assert.match(tabs.get(1).url, /\/pause\.html#[\da-f-]+$/);
  assert.equal(tabs.get(2).url, unrelated);
  assert.equal(tabs.get(3).url, unrelated);
  assert.equal(session.data['paused-tab:3'], undefined);

  nativePort.onMessage.emit({ state: 'allowed', country: 'NL', zoneOffsets: [60, 120] });
  const allowed = await message({ type: 'status' });
  assert.deepEqual(allowed.status.zoneOffsets, [60, 120]);
  assert.equal(sessionRules[0].action.type, 'allow');
  await setImmediate();
  assert.equal(tabs.get(1).url, target);

  rejectSessionWrites = true;
  nativePort.onDisconnect.emit();
  const failed = await message({ type: 'status' });
  assert.equal(failed.status.ruleError, true);
  assert.equal(failed.status.state, 'unavailable');
  assert.ok(dynamic[0].priority > sessionRules[0].priority);
  await setImmediate();
  assert.match(tabs.get(1).url, /\/pause\.html#/);
  assert.ok(navigations.every(([id]) => id === 1));

  rejectSessionWrites = false;
  const recovered = await message({ type: 'status' });
  assert.equal(recovered.status.ruleError, false);
  assert.equal(dynamic[0].priority, 1);
  assert.deepEqual(sessionRules, []);
});

test('native client rejects a late response even if its timeout callback has not run', async t => {
  const { createNativeClient } = await import('../native.mjs');
  const nativePort = {
    onMessage: event(),
    onDisconnect: event(),
    postMessage() {},
    disconnect() {},
  };
  globalThis.chrome = { runtime: { connectNative: () => nativePort } };
  const clock = t.mock.method(Date, 'now', () => 1000);
  const verdicts = [];
  const client = createNativeClient(verdict => verdicts.push(verdict));
  t.after(() => {
    client.setActive(false);
    delete globalThis.chrome;
  });
  client.setActive(true);
  clock.mock.mockImplementation(() => 3501);
  nativePort.onMessage.emit({ state: 'allowed', country: 'NL' });
  assert.deepEqual(verdicts, [null]);
});
