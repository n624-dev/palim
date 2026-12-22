// Redraws src/Palim.App/*.ico. Run `node scripts/make-icons.cjs [preview.png]` with Playwright installed.
// Two sheets: the older one shows from behind the newer one (the name comes from "palimpsest").
const { chromium } = require('playwright');
const fs = require('fs'), path = require('path');
const line = (d, c, w) => `<path d="${d}" fill="none" stroke="${c}" stroke-width="${w}" stroke-linecap="round"/>`;
const slate = { hi: '#9aadc4', lo: '#566a83', ink: '#1f2937', faint: '#cbd5e1' };

// Sizes up to 28 px are drawn on whole pixels (two solid lines, no shadow) so they do not blur.
function pixelArt(size) {
  const at = v => Math.round(v * size / 64), thick = Math.max(2, at(6));
  const bar = (y, to) => `<rect x="${at(27)}" y="${y}" width="${at(to) - at(27)}" height="${thick}" fill="${slate.ink}"/>`;
  const top = at(17.5) + Math.max(2, at(9));
  return `<svg x="0" y="0" width="64" height="64" viewBox="0 0 ${size} ${size}">
    <rect x="${at(4)}" y="${at(4)}" width="${at(46) - at(4)}" height="${at(52) - at(4)}" rx="${at(8)}" fill="#7f93ad"/>
    <rect x="${at(21.5) + .5}" y="${at(17.5) + .5}" width="${at(60.5) - at(21.5) - 1}" height="${at(60.5) - at(17.5) - 1}" rx="${at(7)}" fill="#fff" stroke="${slate.lo}" stroke-width="1"/>
    ${bar(top, 55)}${bar(top + thick + Math.max(1, at(5)), 46)}</svg>`;
}

function art(size) {
  if (size <= 28) return pixelArt(size);
  return `<defs><linearGradient id="g" x1="0" y1="0" x2="0.6" y2="1"><stop offset="0" stop-color="${slate.hi}"/><stop offset="1" stop-color="${slate.lo}"/></linearGradient>
    <linearGradient id="p" x1="0" y1="0" x2="0.4" y2="1"><stop offset="0" stop-color="#fff"/><stop offset="1" stop-color="#eef1f8"/></linearGradient>
    <filter id="s" x="-30%" y="-30%" width="160%" height="160%"><feDropShadow dx="-0.6" dy="1" stdDeviation="1.4" flood-color="#0b1030" flood-opacity=".22"/></filter></defs>
    <rect x="4" y="4" width="42" height="48" rx="8" fill="url(#g)"/>`
    + line('M12 13h24M12 22h7', '#fff', 3.5)
    + `<rect x="21.5" y="17.5" width="39" height="43" rx="7" fill="url(#p)" stroke="url(#g)" stroke-width="2" filter="url(#s)"/>`
    + line('M29 28h23M29 44h17', slate.faint, 3.5) + line('M29 36h23M29 52h13', slate.ink, 4);
}

// State marks, bottom right. Glyphs are drawn around 0,0 inside a circle of radius 10.
const white = (d, w) => `<path d="${d}" fill="none" stroke="#fff" stroke-width="${w}" stroke-linecap="round" stroke-linejoin="round"/>`;
const marks = {
  ok: ['#16a34a', white('M-5 0l3.5 3.5 6.5-7', 3.4)],
  copy: ['#2563eb', white('M-5.2-1.5A5.4 5.4 0 0 1 4-3.8M4.4-7v3.6H.8M5.2 1.5A5.4 5.4 0 0 1-4 3.8M-4.4 7v-3.6h3.6', 2.3)],
  pause: ['#eab308', white('M-3-4.5v9M3-4.5v9', 3.2)],
  warn: ['#ea580c', white('M0-5.5v5.5M0 5v.1', 3.6)],
};
function mark(name, size) {
  if (!name) return '';
  const [colour, full] = marks[name];
  // Two circling arrows turn to mush when tiny; one upward arrow stays readable.
  const glyph = name === 'copy' && size <= 28 ? white('M0 5.5V-5M-5-.5L0-5.5 5-.5', 3.2) : full;
  const r = size <= 32 ? 15 : 12, at = size <= 32 ? 46 : 48.5;
  return `<circle cx="${at}" cy="${at}" r="${r}" fill="${colour}" stroke="#fff" stroke-width="3"/><g transform="translate(${at} ${at}) scale(${r / 10})">${glyph}</g>`;
}
const svg = (name, size, shown = size) =>
  `<svg xmlns="http://www.w3.org/2000/svg" width="${shown}" height="${shown}" viewBox="0 0 64 64">${art(size)}${mark(name, size)}</svg>`;

// Small and large icon sizes for 100% to 300% display scaling, so Windows never has to resize one.
const sizes = [16, 20, 24, 28, 32, 36, 40, 48, 56, 64, 72, 80, 96, 128, 256];

// An .ico holding one PNG per size.
function ico(images) {
  const head = Buffer.alloc(6 + 16 * images.length);
  head.writeUInt16LE(1, 2);
  head.writeUInt16LE(images.length, 4);
  let offset = head.length;
  images.forEach(([size, png], i) => {
    const at = 6 + 16 * i;
    head.writeUInt8(size % 256, at);
    head.writeUInt8(size % 256, at + 1);
    head.writeUInt16LE(1, at + 4);
    head.writeUInt16LE(32, at + 6);
    head.writeUInt32LE(png.length, at + 8);
    head.writeUInt32LE(offset, at + 12);
    offset += png.length;
  });
  return Buffer.concat([head, ...images.map(([, png]) => png)]);
}

(async () => {
  const out = path.join(__dirname, '..', 'src', 'Palim.App');
  const browser = await chromium.launch();
  const page = await browser.newPage();
  const shots = [];
  for (const [file, name] of [['app', ''], ['tray-ok', 'ok'], ['tray-copy', 'copy'], ['tray-pause', 'pause'], ['tray-warn', 'warn']]) {
    const images = [];
    for (const size of sizes) {
      await page.setViewportSize({ width: size, height: size });
      await page.setContent(`<body style="margin:0">${svg(name, size)}</body>`);
      images.push([size, await page.screenshot({ omitBackground: true })]);
    }
    fs.writeFileSync(path.join(out, `${file}.ico`), ico(images));
    shots.push([file, images]);
  }
  if (process.argv[2]) {
    // The written PNGs themselves, at real size, on a light and a dark taskbar.
    const img = png => `<img src="data:image/png;base64,${png.toString('base64')}">`;
    const row = (bg, images) => `<span style="background:${bg};display:inline-flex;gap:10px;align-items:center;padding:6px 10px">${images.filter(([s]) => s <= 64).map(([, p]) => img(p)).join('')}</span>`;
    await page.setViewportSize({ width: 640, height: 100 });
    await page.setContent(`<body style="margin:0;font:12px sans-serif;background:#e5e7eb">${shots.map(([f, i]) =>
      `<div style="padding:3px;white-space:nowrap">${row('#eef2f7', i)} ${row('#1c1c1c', i)} ${f}</div>`).join('')}</body>`);
    await page.screenshot({ path: process.argv[2], fullPage: true });
  }
  await browser.close();
})();
