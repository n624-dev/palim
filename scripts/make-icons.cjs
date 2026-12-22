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
// Their shapes are Material Symbols Rounded, weight 700 (Apache License 2.0, Google).
const material = (fit, d) => `<path transform="${fit}" fill="#fff" d="${d}"/>`;
const marks = {
  ok: ['#16a34a', material('scale(0.01684) translate(-480 481.5)', 'm378-358 350-349q14-14 34-14t34 14q14 14 14 34t-14 34L412-256q-14 14-34 14t-34-14L164-436q-14-14-14-34t14-34q14-14 34-14t34 14l146 146Z')],
  copy: ['#2563eb', material('scale(0.01639) translate(-480 480)', 'M236-477q0 59 22 102t60 75l24 15v-70q0-15 10-25t25.5-10q15.5 0 25.5 10t10 25v163q0 20-13.5 33.5T366-145H204q-15 0-25-10.5T169-181q0-15 10-25t26-10h69l-5-5q-65-56-96.5-117.5T141-477q0-102 56-185.5T345-787q16-7 30 3t19 28q5 18-3.5 35T366-695q-60 32-95 90.5T236-477Zm488-6q0-44-22.5-90T645-655l-23-20v70q0 15-10.5 25T586-570q-15 0-25.5-10.5T550-606v-162q0-20 13.5-33.5T598-815h161q15 0 25.5 10t10.5 25q0 15-10.5 25.5T759-744h-71l6 7q62 58 93.5 125T819-483q0 101-54 183.5T620-174q-16 8-31.5-1.5T568-204q-6-18 2.5-35t25.5-26q59-31 93.5-90T724-483Z')],
  pause: ['#eab308', material('scale(0.01704) translate(-480 480)', 'M637.65-154q-39.05 0-66.85-27.91Q543-209.81 543-249v-462q0-39.19 27.82-67.09Q598.63-806 637.69-806h55q39.06 0 66.69 27.91Q787-750.19 787-711v462q0 39.19-27.64 67.09Q731.71-154 692.65-154h-55Zm-370 0q-39.05 0-66.85-27.91Q173-209.81 173-249v-462q0-39.19 27.82-67.09Q228.63-806 267.69-806h55q39.06 0 66.69 27.91Q417-750.19 417-711v462q0 39.19-27.64 67.09Q361.71-154 322.65-154h-55Z')],
  warn: ['#ea580c', material('scale(0.01398) translate(-480 477.5)', 'M480.26-80Q442-80 414.5-107.45q-27.5-27.45-27.5-66T414.74-239q27.74-27 65.99-27 38.26 0 65.27 27.45 27 27.45 27 66T545.76-107q-27.25 27-65.5 27Zm.15-286q-34.41 0-57.91-23.47T399-447v-346q0-33.83 23.09-57.91Q445.18-875 479.59-875t57.91 24.09Q561-826.83 561-793v346q0 34.06-23.09 57.53T480.41-366Z')],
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
