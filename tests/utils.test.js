'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const {
  extractBackgroundImageUrls,
  detectImageTypeFromBytes,
  mimeToExt,
  extToMime,
  isWebpOrAvif,
  buildSafeFilename,
  uint8ArrayToBase64,
  base64ToUint8Array
} = require('../src/utils.js');

test('extractBackgroundImageUrls parses url() entries and ignores gradients/none', () => {
  assert.deepEqual(extractBackgroundImageUrls('none'), []);
  assert.deepEqual(extractBackgroundImageUrls('linear-gradient(to right, #000, #fff)'), []);
  assert.deepEqual(
    extractBackgroundImageUrls('url("https://cdn.example.com/photo.jpg")'),
    ['https://cdn.example.com/photo.jpg']
  );
  assert.deepEqual(
    extractBackgroundImageUrls("linear-gradient(#000, #111), url('https://a.com/1.png'), url(https://b.com/2.webp)"),
    ['https://a.com/1.png', 'https://b.com/2.webp']
  );
});

test('detectImageTypeFromBytes identifies PNG, JPEG, GIF, WebP, AVIF, BMP and SVG', () => {
  assert.equal(
    detectImageTypeFromBytes(new Uint8Array([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a])),
    'image/png'
  );
  assert.equal(
    detectImageTypeFromBytes(new Uint8Array([0xff, 0xd8, 0xff, 0xe0, 0x00, 0x10])),
    'image/jpeg'
  );
  assert.equal(
    detectImageTypeFromBytes(new Uint8Array([0x47, 0x49, 0x46, 0x38, 0x39, 0x61])),
    'image/gif'
  );
  assert.equal(
    detectImageTypeFromBytes(new Uint8Array([0x42, 0x4d, 0x00, 0x00])),
    'image/bmp'
  );
  // RIFF....WEBP
  assert.equal(
    detectImageTypeFromBytes(
      new Uint8Array([0x52, 0x49, 0x46, 0x46, 0x24, 0x00, 0x00, 0x00, 0x57, 0x45, 0x42, 0x50])
    ),
    'image/webp'
  );
  // ....ftypavif
  assert.equal(
    detectImageTypeFromBytes(
      new Uint8Array([0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70, 0x61, 0x76, 0x69, 0x66])
    ),
    'image/avif'
  );
  // SVG
  const svgBytes = new TextEncoder().encode('<svg xmlns="http://www.w3.org/2000/svg" width="10" height="10"></svg>');
  assert.equal(detectImageTypeFromBytes(svgBytes), 'image/svg+xml');
  // Unknown
  assert.equal(detectImageTypeFromBytes(new Uint8Array([0x00, 0x01, 0x02, 0x03])), null);
});

test('mimeToExt and extToMime map common formats', () => {
  assert.equal(mimeToExt('image/png'), 'png');
  assert.equal(mimeToExt('image/jpeg; charset=utf-8'), 'jpg');
  assert.equal(mimeToExt('image/svg+xml'), 'svg');
  assert.equal(extToMime('https://example.com/path/img.webp?w=800'), 'image/webp');
  assert.equal(extToMime('avif'), 'image/avif');
});

test('isWebpOrAvif detects MIME types and CDN URL hints', () => {
  assert.equal(isWebpOrAvif('image/webp', 'https://example.com/a'), true);
  assert.equal(isWebpOrAvif('image/avif', 'https://example.com/a'), true);
  assert.equal(isWebpOrAvif('image/png', 'https://example.com/photo.png'), false);
  assert.equal(isWebpOrAvif('', 'https://cdn.example.com/pic.webp?quality=80'), true);
  assert.equal(isWebpOrAvif('', 'https://images.example.com/photo?fm=avif&w=1200'), true);
  assert.equal(isWebpOrAvif('', 'https://images.example.com/photo?format=webp'), true);
});

test('buildSafeFilename sanitizes Windows characters and replaces converted extensions', () => {
  assert.equal(
    buildSafeFilename('https://example.com/assets/hero.webp?v=2', 'image/png'),
    'hero.png'
  );
  assert.equal(
    buildSafeFilename('https://example.com/dir/foto%3C1%3E:2*3.jpg?w=800', 'image/jpeg'),
    'foto_1__2_3.jpg'
  );
  assert.equal(
    buildSafeFilename('data:image/png;base64,AAAA', 'image/png'),
    'imagen.png'
  );
  const longUrl = 'https://example.com/' + 'a'.repeat(120) + '.png';
  const built = buildSafeFilename(longUrl, 'image/png');
  assert.ok(built.length <= 80);
  assert.ok(built.endsWith('.png'));
});

test('uint8ArrayToBase64 and base64ToUint8Array roundtrip large buffers', () => {
  const size = 100000; // > 65KB to verify chunking avoids stack overflow
  const input = new Uint8Array(size);
  for (let i = 0; i < size; i++) {
    input[i] = i % 256;
  }
  const b64 = uint8ArrayToBase64(input);
  const output = base64ToUint8Array(b64);
  assert.equal(output.length, input.length);
  assert.deepEqual(output, input);
});
