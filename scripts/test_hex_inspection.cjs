const assert = require('node:assert/strict');
const { test } = require('node:test');
const { inspectHex } = require('../SerialMonitor.WinUI/Assets/xterm/hex-inspection.js');

const inspect = hex => inspectHex(Uint8Array.from(hex.split(' '), value => parseInt(value, 16)));

test('rejects empty and oversized selections without taking a prefix', () => {
  assert.equal(inspectHex(new Uint8Array(0)), null);
  assert.equal(inspectHex(new Uint8Array(9)), null);
});

test('a single byte has no byte order', () => {
  assert.deepEqual(inspect('FF'), {
    hex: 'FF', ascii: '·', binary: '11111111',
    values: [{ order: '', unsigned: '255', signed: '-1', float: null }]
  });
});

test('the same selected bytes have distinct signed and unsigned interpretations by order', () => {
  assert.deepEqual(inspect('FF 00'), {
    hex: 'FF 00', ascii: '··', binary: '11111111 00000000',
    values: [
      { order: 'LE', unsigned: '255', signed: '255', float: null },
      { order: 'BE', unsigned: '65280', signed: '-256', float: null }
    ]
  });
  assert.equal(inspect('00 00 80').values[0].signed, '-8388608');
  assert.equal(inspect('00 00 80').values[1].unsigned, '128');
});

test('ASCII distinguishes a space, printables and nonprinting bytes', () => {
  const result = inspect('20 41 7E 7F 00');
  assert.equal(result.ascii, '␠A~··');
  assert.equal(result.binary, null);
  assert.equal(result.values[0].float, null);
  assert.equal(result.values[1].float, null);
});

test('wide integers keep every bit, including nonstandard signed widths', () => {
  const all = inspect('FF FF FF FF FF FF').values[0];
  assert.equal(all.unsigned, '281474976710655');
  assert.equal(all.signed, '-1');
  assert.equal(inspect('00 00 00 00 00 00 80').values[0].signed, '-36028797018963968');
  const max = inspect('FF FF FF FF FF FF FF FF').values[1];
  assert.equal(max.unsigned, '18446744073709551615');
  assert.equal(max.signed, '-1');
  assert.equal(max.float, 'NaN');
});

test('floats respect the exact byte window and preserve signed zero and infinities', () => {
  const slice = new Uint8Array([0xAB, 0, 0, 0x80, 0x3F, 0xAB]).subarray(1, 5);
  assert.equal(inspectHex(slice).values[0].float, '1');
  assert.equal(inspect('7F 80 00 00').values[1].float, 'Infinity');
  assert.equal(inspect('FF 80 00 00').values[1].float, '-Infinity');
  assert.equal(inspect('00 00 00 00 00 00 00 80').values[0].float, '-0');
});
