import assert from 'node:assert/strict';
import test from 'node:test';
import { buildRules, normalizeDomains, parseStatus, permitsRequests, targetedUrl } from '../policy.mjs';

test('normalizes an explicit hostname list and rejects ambiguous inputs', () => {
  assert.deepEqual(normalizeDomains('ChatGPT.COM\nclaude.ai, chatgpt.com'), ['chatgpt.com', 'claude.ai']);
  for (const bad of ['*', '*.example.com', 'https://example.com', 'example.com/path',
    'example.com:443', 'user@example.com', 'example..com', '-a.example', 'a-.example',
    '127.0.0.1', '0x7f.0.0.1', 'localhost', '1.2.3.4.', '']) {
    assert.throws(() => normalizeDomains(bad), bad);
  }
});

test('scopes block and override to the same destinations and request types', () => {
  const block = buildRules(['example.com'], 'block')[0];
  const allow = buildRules(['example.com'], 'allow')[0];
  assert.deepEqual(block.condition.requestDomains, ['example.com']);
  assert.deepEqual(allow.condition, block.condition);
  assert.ok(allow.priority > block.priority);
  assert.equal(allow.action.type, 'allow');
  assert.equal(block.action.type, 'block');
  for (const type of ['main_frame', 'xmlhttprequest', 'websocket', 'webtransport', 'other']) {
    assert.ok(block.condition.resourceTypes.includes(type));
  }
  assert.deepEqual(buildRules([], 'block'), []);
  assert.throws(() => buildRules(['*'], 'allow'));
});

test('only fresh allowed and paused responses permit requests', () => {
  for (const state of ['allowed', 'paused', 'blocked', 'unavailable']) {
    const verdict = parseStatus({ state, country: 'NL' }, 1000);
    assert.deepEqual(verdict, { state, country: 'NL', expiresAt: 8000 });
    assert.equal(permitsRequests(verdict, 7999), ['allowed', 'paused'].includes(state));
    assert.equal(permitsRequests(verdict, 8000), false);
  }
  for (const value of [null, [], { state: 'yes' }, { state: 'allowed' },
    { state: 'allowed', country: 'Netherlands' }]) {
    assert.equal(parseStatus(value, 1000), null);
  }
  assert.equal(permitsRequests(null, 1000), false);
});

test('parkable URLs require a safe browser navigation and matching destination', () => {
  const domains = ['example.com'];
  for (const url of ['https://example.com/a?q=1#heading', 'http://sub.example.com:8080/a',
    'https://EXAMPLE.com./']) {
    assert.equal(targetedUrl(url, domains), new URL(url).href);
  }
  for (const url of ['https://other.example/?example.com', 'https://example.com.evil.test',
    'https://notexample.com', 'http://user:pass@example.com', 'blob:https://example.com/id',
    'https://example.com@evil.test', 'chrome://example.com', undefined]) {
    assert.equal(targetedUrl(url, domains), null);
  }
});

test('uses only valid host-provided UTC offsets for the reported country', () => {
  const message = { state: 'allowed', country: 'NL' };
  const offsets = zoneOffsets => parseStatus({ ...message, zoneOffsets }, 1000).zoneOffsets;
  assert.deepEqual(offsets([120, 60, 120]), [60, 120]);
  for (const invalid of [undefined, [], [60, '120'], [Infinity], [841]]) {
    assert.equal(offsets(invalid), undefined);
  }
  assert.equal(parseStatus({ ...message, country: null, zoneOffsets: [60] }, 1000).zoneOffsets, undefined);
});
