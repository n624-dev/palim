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
  // Arrow Sync 12 Filled from Fluent UI System Icons (MIT, Copyright (c) 2020 Microsoft Corporation).
  copy: ['#2563eb', `<path transform="scale(1.33) translate(-6 -6)" fill="#fff" d="M7.42271 2.92465C7.65702 2.69034 7.65702 2.31044 7.42271 2.07613L6.17271 0.826127C5.93839 0.591812 5.55849 0.591812 5.32418 0.826126C5.08987 1.06044 5.08987 1.44034 5.32418 1.67465L5.57186 1.92234C3.50795 2.1357 1.89844 3.88009 1.89844 6.00042C1.89844 6.98308 2.2449 7.88644 2.82177 8.59265C3.0314 8.84928 3.40938 8.88738 3.66602 8.67775C3.92265 8.46812 3.96075 8.09013 3.75112 7.8335C3.34286 7.33371 3.09844 6.69641 3.09844 6.00042C3.09844 4.5657 4.1403 3.37432 5.50872 3.14159L5.32418 3.32613C5.08987 3.56044 5.08987 3.94034 5.32418 4.17465C5.55849 4.40897 5.93839 4.40897 6.17271 4.17465L7.42271 2.92465ZM8.12404 3.15592C7.88372 3.38407 7.87386 3.76384 8.10201 4.00416C8.59615 4.52466 8.89844 5.22659 8.89844 6.00042C8.89844 7.43524 7.85643 8.62668 6.48786 8.85929L6.6725 8.67465C6.90681 8.44034 6.90681 8.06044 6.6725 7.82613C6.43818 7.59181 6.05829 7.59181 5.82397 7.82613L4.57397 9.07613C4.33966 9.31044 4.33966 9.69034 4.57397 9.92465L5.82397 11.1747C6.05829 11.409 6.43818 11.409 6.6725 11.1747C6.90681 10.9403 6.90681 10.5604 6.6725 10.3261L6.42488 10.0785C8.48885 9.86521 10.0984 8.12078 10.0984 6.00042C10.0984 4.90704 9.66966 3.91253 8.97229 3.17796C8.74414 2.93763 8.36437 2.92777 8.12404 3.15592Z"/>`],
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
