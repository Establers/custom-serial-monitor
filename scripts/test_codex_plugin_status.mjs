import assert from 'node:assert/strict';
import test from 'node:test';
import { setImmediate } from 'node:timers/promises';
import { waitForPluginServer } from './codex_plugin_status.mjs';

const pluginId = 'serial-monitor@serial-monitor-tools';
const server = runtimeStatus => ({ name: 'serial-monitor', pluginId, runtimeStatus });

function fakeClock(t) {
  let now = 0;
  t.mock.method(performance, 'now', () => now);
  t.mock.timers.enable({ apis: ['setTimeout'] });
  return async ms => {
    await setImmediate();
    now += ms;
    t.mock.timers.tick(ms);
  };
}

test('waits for registration and startup of the matching plugin only', async t => {
  const advance = fakeClock(t);
  const connected = server('connected');
  const replies = [
    [],
    [{ ...connected, pluginId: 'other' }, { ...connected, name: 'other' }],
    [server('starting')],
    [connected],
  ];
  const result = waitForPluginServer(async () => ({ data: replies.shift() }), pluginId);
  for (let poll = 0; poll < 3; poll++) await advance(250);
  assert.equal(await result, connected);
  assert.equal(replies.length, 0);
});

test('terminal status and RPC errors fail on the first response', async () => {
  let calls = 0;
  await assert.rejects(waitForPluginServer(async () => {
    calls++;
    return { data: [{ ...server('failed'), toolsError: 'handshake failed' }] };
  }, pluginId), /failed.*handshake failed/);
  assert.equal(calls, 1);
  await assert.rejects(waitForPluginServer(async () => {
    calls++;
    throw new Error('host closed');
  }, pluginId), /host closed/);
  assert.equal(calls, 2);
});

test('reports the last pending state when the startup budget runs out', async t => {
  const advance = fakeClock(t);
  const missing = assert.rejects(waitForPluginServer(async () => ({ data: [] }), pluginId),
    /timed out.*not registered\)$/);
  const starting = assert.rejects(waitForPluginServer(async () => ({ data: [server('starting')] }), pluginId),
    /timed out.*starting\)$/);
  await advance(30_000);
  await Promise.all([missing, starting]);
});

test('a stalled list request consumes the same budget without overlapping polls', async t => {
  const advance = fakeClock(t);
  let calls = 0;
  const stalled = assert.rejects(waitForPluginServer(() => {
    calls++;
    if (calls === 1) return { data: [server('starting')] };
    return new Promise(() => {});
  }, pluginId), /timed out.*starting, waiting for mcpServerStatus\/list response/);
  await advance(250);
  await advance(29_750);
  await stalled;
  assert.equal(calls, 2);
});
