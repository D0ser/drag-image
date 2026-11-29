'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const { spawn } = require('node:child_process');
const fs = require('node:fs');
const path = require('node:path');

const EXE_PATH =
  process.env.DRAGIMAGE_HELPER_EXE ||
  path.join(__dirname, '..', 'native-host', 'DragImageHelper.exe');

function encodeNativeMessage(obj) {
  const jsonBuf = Buffer.from(JSON.stringify(obj), 'utf8');
  const lenBuf = Buffer.alloc(4);
  lenBuf.writeInt32LE(jsonBuf.length, 0);
  return Buffer.concat([lenBuf, jsonBuf]);
}

function createResponseReader(proc) {
  let buffer = Buffer.alloc(0);
  const waiters = [];

  proc.stdout.on('data', (chunk) => {
    buffer = Buffer.concat([buffer, chunk]);
    while (buffer.length >= 4) {
      const msgLen = buffer.readInt32LE(0);
      if (buffer.length < 4 + msgLen) break;
      const body = buffer.subarray(4, 4 + msgLen).toString('utf8');
      buffer = buffer.subarray(4 + msgLen);
      const parsed = JSON.parse(body);
      const waiter = waiters.shift();
      if (waiter) waiter.resolve(parsed);
    }
  });

  proc.on('error', (err) => {
    while (waiters.length) waiters.shift().reject(err);
  });

  return function nextMessage(timeoutMs = 5000) {
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => {
        reject(new Error('Timeout waiting for native helper stdout response'));
      }, timeoutMs);
      waiters.push({
        resolve: (val) => {
          clearTimeout(timer);
          resolve(val);
        },
        reject: (err) => {
          clearTimeout(timer);
          reject(err);
        }
      });
    });
  };
}

test('DragImageHelper.exe responds to PING, STAGE_FILE, CLEAR_SHELF and HIDE_SHELF over stdio', async () => {
  assert.ok(fs.existsSync(EXE_PATH), 'DragImageHelper.exe must exist');

  const proc = spawn(EXE_PATH, [], { stdio: ['pipe', 'pipe', 'pipe'] });
  const nextMessage = createResponseReader(proc);
  let stagedPath = null;

  try {
    proc.stdin.write(encodeNativeMessage({ id: 't1', type: 'PING' }));
    const pong = await nextMessage();
    assert.equal(pong.ok, true);
    assert.equal(pong.type, 'PONG');
    assert.equal(pong.version, '2.0.0');
    assert.equal(pong.id, 't1');
    assert.equal(pong.bgMode, 'original');
    assert.equal(typeof pong.bgAvailable, 'boolean');

    // Valid 1x1 PNG so ShelfForm LoadThumbnail decodes cleanly too
    const png1x1 = Buffer.from(
      'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=',
      'base64'
    );
    proc.stdin.write(
      encodeNativeMessage({
        id: 't2',
        type: 'STAGE_FILE',
        filename: 'test:bad<name>.png',
        base64: png1x1.toString('base64'),
        addToShelf: true,
        showShelf: false
      })
    );
    const staged = await nextMessage();
    assert.equal(staged.ok, true);
    assert.equal(staged.type, 'STAGED');
    assert.equal(staged.id, 't2');
    assert.equal(staged.bgMode, 'original');
    assert.equal(staged.processing, false);
    assert.ok(staged.path);
    stagedPath = staged.path;

    assert.ok(fs.existsSync(stagedPath), 'Staged file should exist on disk');
    assert.ok(path.basename(stagedPath).endsWith('.png'));
    const diskBytes = fs.readFileSync(stagedPath);
    assert.deepEqual(diskBytes, png1x1);

    proc.stdin.write(encodeNativeMessage({ id: 't3', type: 'CLEAR_SHELF' }));
    const cleared = await nextMessage();
    assert.equal(cleared.ok, true);
    assert.equal(cleared.type, 'SHELF_CLEARED');

    proc.stdin.write(encodeNativeMessage({ id: 't4', type: 'HIDE_SHELF' }));
    const hidden = await nextMessage();
    assert.equal(hidden.ok, true);
    assert.equal(hidden.type, 'SHELF_HIDDEN');
  } finally {
    proc.stdin.end();
    await new Promise((resolve) => {
      proc.once('exit', resolve);
      setTimeout(() => {
        proc.kill();
        resolve();
      }, 2000);
    });
    if (stagedPath && fs.existsSync(stagedPath)) {
      fs.rmSync(path.dirname(stagedPath), { recursive: true, force: true });
    }
  }
});

test('DragImageHelper.exe handles SET_BG_MODE and reflects bgMode in PING', async () => {
  assert.ok(fs.existsSync(EXE_PATH), 'DragImageHelper.exe must exist');

  const proc = spawn(EXE_PATH, [], { stdio: ['pipe', 'pipe', 'pipe'] });
  const nextMessage = createResponseReader(proc);

  try {
    proc.stdin.write(encodeNativeMessage({ id: 'm1', type: 'SET_BG_MODE', bgMode: 'white' }));
    const setWhite = await nextMessage();
    assert.equal(setWhite.ok, true);
    assert.equal(setWhite.type, 'BG_MODE_SET');
    assert.equal(setWhite.bgMode, 'white');

    proc.stdin.write(encodeNativeMessage({ id: 'm2', type: 'PING' }));
    const pongWhite = await nextMessage();
    assert.equal(pongWhite.ok, true);
    assert.equal(pongWhite.bgMode, 'white');

    proc.stdin.write(encodeNativeMessage({ id: 'm3', type: 'SET_BG_MODE', bgMode: 'transparent' }));
    const setTrans = await nextMessage();
    assert.equal(setTrans.ok, true);
    assert.equal(setTrans.bgMode, 'transparent');

    proc.stdin.write(encodeNativeMessage({ id: 'm4', type: 'SET_BG_MODE', bgMode: 'invalid-mode' }));
    const setFallback = await nextMessage();
    assert.equal(setFallback.ok, true);
    assert.equal(setFallback.bgMode, 'original');

    proc.stdin.write(encodeNativeMessage({ id: 'e1', type: 'SET_ENHANCE_MODE', enhanceMode: '4x' }));
    const set4x = await nextMessage();
    assert.equal(set4x.ok, true);
    assert.equal(set4x.type, 'ENHANCE_MODE_SET');
    assert.equal(set4x.enhanceMode, '4x');

    proc.stdin.write(encodeNativeMessage({ id: 'e2', type: 'PING' }));
    const pong4x = await nextMessage();
    assert.equal(pong4x.ok, true);
    assert.equal(pong4x.enhanceMode, '4x');

    proc.stdin.write(encodeNativeMessage({ id: 'e3', type: 'SET_ENHANCE_MODE', enhanceMode: '2x' }));
    const set2x = await nextMessage();
    assert.equal(set2x.ok, true);
    assert.equal(set2x.enhanceMode, '2x');

    proc.stdin.write(encodeNativeMessage({ id: 'e4', type: 'SET_ENHANCE_MODE', enhanceMode: '8x-invalid' }));
    const setOff = await nextMessage();
    assert.equal(setOff.ok, true);
    assert.equal(setOff.enhanceMode, 'off');
  } finally {
    proc.stdin.end();
    await new Promise((resolve) => {
      proc.once('exit', resolve);
      setTimeout(() => {
        proc.kill();
        resolve();
      }, 2000);
    });
  }
});
