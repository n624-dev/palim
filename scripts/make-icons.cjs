// Redraws src/Palim.App/*.ico. Run `node scripts/make-icons.cjs [preview.png]` with Playwright installed.
// Two sheets: the older one shows from behind the newer one (the name comes from "palimpsest").
const { chromium } = require('playwright');
const fs = require('fs'), path = require('path');
const line = (d, c, w) => `<path d="${d}" fill="none" stroke="${c}" stroke-width="${w}" stroke-linecap="round"/>`;
const slate = { hi: '#9aadc4', lo: '#566a83', ink: '#1f2937', faint: '#cbd5e1' };

// One drawing for every size; each PNG is rendered from it, never resized from another.
function art() {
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
// Like the Windows Security tray icon: a large round mark, with a see-through gap cut out of the drawing around it.
function mark(name) {
  if (!name) return '';
  const [colour, glyph] = marks[name];
  return `<circle cx="46" cy="46" r="18" fill="${colour}"/><g transform="translate(46 46) scale(1.8)">${glyph}</g>`;
}
function drawing(name) {
  if (!name) return art();
  return `<mask id="cut" maskUnits="userSpaceOnUse" x="0" y="0" width="64" height="64"><rect width="64" height="64" fill="#fff"/><circle cx="46" cy="46" r="22" fill="#000"/></mask><g mask="url(#cut)">${art()}</g>${mark(name)}`;
}
const svg = (name, size, shown = size) =>
  `<svg xmlns="http://www.w3.org/2000/svg" width="${shown}" height="${shown}" viewBox="0 0 64 64">${drawing(name)}</svg>`;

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
