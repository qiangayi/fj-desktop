// fetch-images.js
// 补齐 fj.need.run 的静态图片资源（stream-assets / buff-preview / assets/images / icon/item）
// 以及从已镜像的 JS/CSS 中解析出的图片引用。用 Node https 直连，绕过 PowerShell 的 429 限制。
const https = require('https');
const fs = require('fs');
const path = require('path');

const SiteRoot = 'https://fj.need.run';
const WwwRoot = path.resolve(__dirname, '..', 'MapleLog.Desktop', 'wwwroot');

const UA = 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0 Safari/537.36';
const Referer = 'https://fj.need.run/';

function get(url) {
  return new Promise((resolve, reject) => {
    const req = https.get(url, { headers: { 'User-Agent': UA, 'Referer': Referer, 'Accept': '*/*' } }, res => {
      if (res.statusCode !== 200) { res.resume(); return reject(new Error('HTTP ' + res.statusCode)); }
      const chunks = [];
      res.on('data', d => chunks.push(d));
      res.on('end', () => resolve(Buffer.concat(chunks)));
    });
    req.on('error', reject);
    req.setTimeout(120000, () => req.destroy(new Error('timeout')));
  });
}

function save(rel, buf) {
  const out = path.join(WwwRoot, rel.replace(/^\/+/, ''));
  fs.mkdirSync(path.dirname(out), { recursive: true });
  fs.writeFileSync(out, buf);
}

async function fetchOne(rel, tries = 6) {
  for (let i = 1; i <= tries; i++) {
    try {
      const url = SiteRoot + (rel.startsWith('/') ? rel : '/' + rel);
      const buf = await get(url);
      save(rel, buf);
      console.log('OK ' + rel + ' (' + buf.length + ')');
      return true;
    } catch (e) {
      const wait = Math.min(30000, 2000 * Math.pow(2, i));
      console.log('retry ' + rel + ' (' + i + ') ' + e.message + ' wait ' + wait + 'ms');
      await new Promise(r => setTimeout(r, wait));
    }
  }
  console.log('GAVEUP ' + rel);
  return false;
}

// 已知固定图片（从 JS 中确认的路径）
const KnownImages = [
  '/stream-assets/exp.png', '/stream-assets/mesos.png', '/stream-assets/hp.png',
  '/stream-assets/mp.png', '/stream-assets/mushroom.png', '/stream-assets/maple-leaf.png',
  '/stream-assets/fairy-blessing.png',
  '/buff-preview/bless.png', '/buff-preview/sharp-eyes.png', '/buff-preview/maple-warrior.png',
  '/assets/images/brand/logo_lit.png'
];

// 从已镜像的 JS/CSS 中扫描图片引用
function scanRefs() {
  const found = new Set();
  const dir = path.join(WwwRoot, 'assets');
  const walk = (d) => {
    for (const e of fs.readdirSync(d, { withFileTypes: true })) {
      const p = path.join(d, e.name);
      if (e.isDirectory()) walk(p);
      else if (/\.(js|css)$/.test(e.name)) {
        const txt = fs.readFileSync(p, 'utf8');
        const re = /(?:url\(["']?)?(\/(?:stream-assets|buff-preview|assets\/images|icon\/item)\/[A-Za-z0-9_.\/-]+\.(?:png|svg|jpg|jpeg|webp|gif|ico))/g;
        let m;
        while ((m = re.exec(txt))) {
          const raw = m[1];
          if (raw.includes('${') || raw.includes('`')) continue; // 纯模板路径跳过
          found.add(raw);
        }
      }
    }
  };
  if (fs.existsSync(dir)) walk(dir);
  return [...found];
}

(async () => {
  const list = [...new Set([...KnownImages, ...scanRefs()])];
  console.log('Total image refs to fetch: ' + list.length);
  for (const rel of list) {
    const out = path.join(WwwRoot, rel.replace(/^\/+/, ''));
    if (fs.existsSync(out) && fs.statSync(out).size > 0) continue; // 已有则跳过
    await fetchOne(rel);
  }
  console.log('Done.');
})();
