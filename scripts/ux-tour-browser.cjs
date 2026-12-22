'use strict';
// 画面の通し操作（探索用）。SEM_FOCUSED_UX_TOUR=1 で product-authentication-browser.cjs から呼ぶ。合成DB・仮想認証器のみ。
// 参加者/管理者 × スマホ幅/PC幅で主な画面を開き、画像と機械検査（はみ出し・名前なし・小さい操作対象・コンソールエラー・キーボード）を出力する。
const crypto = require('node:crypto'), fs = require('node:fs');
const OUT = process.env.UX_OUT || '/tmp/tour';
const ME = 'synthetic-user';
async function body({ page, context, base, database }) {
 fs.mkdirSync(OUT, { recursive: true });
 page.setDefaultTimeout(15000);
 const { DatabaseSync } = require('node:sqlite'); const sql = new DatabaseSync(database); sql.exec('PRAGMA busy_timeout=5000');
 const run = (q, ...a) => sql.prepare(q).run(...a);
 const sleep = ms => new Promise(r => setTimeout(r, ms));
 const asAdmin = () => run('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?', ME), asNormal = () => run('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?', ME);
 let tokenText = null;
 const csrf = async () => { tokenText = await (await context.request.get(base + '/api/auth/csrf')).text(); return JSON.parse(tokenText).token; };
 const apiPost = async (p, data) => context.request.post(base + p, { headers: { Origin: base, 'X-CSRF-TOKEN': await csrf() }, data });
 const apiGet = async p => (await context.request.get(base + p)).json();
 const day = new Date(Date.now() + 9 * 3600000).toISOString().slice(0, 10);
 await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person');
 asAdmin();
 const editor = await apiGet('/api/ui/event-creation/editor');
 const created = await apiPost('/api/ui/events', { operationId: crypto.randomUUID(), title: '合成ツアーイベント', scheduledDate: day + 'T19:00:00+09:00', opensAt: day + 'T18:00:00+09:00', location: '合成スタジオ', presetVersion: editor.version, presetIds: [], addedParts: [{ name: 'Vo', category: 'Sing' }, { name: 'Gt', category: 'Play' }] });
 const E = (await created.json()).id;
 const tt = await apiGet('/api/ui/events/' + E + '/timetable/editor'), D = Object.fromEntries(tt.definitions.map(d => [d.name, d.id]));
 const song = (key, t, prep) => ({ key, kind: 'Song', title: t, artist: '合成アーティスト', performanceSeconds: 240, prepSeconds: prep, icon: null, parts: [D['Vo'], D['Gt']] });
 await apiPost('/api/ui/events/' + E + '/timetable', { operationId: crypto.randomUUID(), expectedVersion: tt.timetableVersion, settings: tt.settings, rows: [song('k0', '合成の曲A', 60), { key: 'k1', kind: 'Transition', title: 'MC', durationSeconds: 120 }, song('k2', '合成の曲B', 0)], deleted: [] });
 const ed = await apiGet('/api/ui/events/' + E + '/phases/editor');
 await apiPost('/api/ui/events/' + E + '/phases', { operationId: crypto.randomUUID(), expectedVersion: ed.phaseVersion, mode: 'manual', activePhaseId: null, activePhaseKey: 'p0', custom: [{ key: 'p0', name: '受付', maxPicks: 2, activateAt: null, deactivateAt: null }], deleted: [] });
 asNormal();

 const report = [];
 const logs = [];
 page.on('console', m => { if (['error', 'warning'].includes(m.type())) logs.push(m.type() + ': ' + m.text().slice(0, 200)); });
 page.on('pageerror', e => logs.push('pageerror: ' + String(e).slice(0, 200)));
 const audit = () => page.evaluate(() => {
  const vw = document.documentElement.clientWidth, out = { vw, scrollW: document.documentElement.scrollWidth, over: [], noName: [], small: [], noAlt: 0, dupIds: [], h1: document.querySelectorAll('h1').length, lang: document.documentElement.lang, title: document.title };
  const vis = e => { const r = e.getBoundingClientRect(), s = getComputedStyle(e); return r.width > 0 && r.height > 0 && s.visibility !== 'hidden' && s.display !== 'none'; };
  const name = e => (e.getAttribute('aria-label') || e.getAttribute('aria-labelledby') && [...e.getAttribute('aria-labelledby').split(' ')].map(i => document.getElementById(i)?.textContent || '').join(' ') || e.innerText || e.getAttribute('title') || e.getAttribute('alt') || (e.id && document.querySelector('label[for="' + e.id + '"]')?.textContent) || (e.closest('label')?.textContent) || e.getAttribute('placeholder') || '').trim();
  const desc = e => e.tagName.toLowerCase() + (e.id ? '#' + e.id : '') + (e.className && typeof e.className === 'string' ? '.' + e.className.trim().split(/\s+/).slice(0, 2).join('.') : '');
  for (const e of document.querySelectorAll('body *')) { if (!vis(e)) continue; const r = e.getBoundingClientRect(); if (r.right > vw + 1 && !e.closest('[style*="overflow"]') && out.over.length < 8) { let p = e.parentElement, clipped = false; while (p) { const o = getComputedStyle(p).overflowX; if (o === 'auto' || o === 'scroll' || o === 'hidden') { clipped = true; break; } p = p.parentElement; } if (!clipped) out.over.push(desc(e) + ' right=' + Math.round(r.right)); } }
  for (const e of document.querySelectorAll('button,a[href],input:not([type=hidden]),select,textarea,[role=button],[role=tab],[tabindex="0"]')) { if (!vis(e)) continue; if (!name(e) && out.noName.length < 10) out.noName.push(desc(e)); const r = e.getBoundingClientRect(); if ((r.width < 24 || r.height < 24) && !(e.tagName === 'A' && getComputedStyle(e).display === 'inline') && out.small.length < 10) out.small.push(desc(e) + ' ' + Math.round(r.width) + 'x' + Math.round(r.height)); }
  for (const i of document.querySelectorAll('img')) if (vis(i) && !i.hasAttribute('alt')) out.noAlt++;
  const seen = new Set(); for (const e of document.querySelectorAll('[id]')) { if (seen.has(e.id)) out.dupIds.push(e.id); seen.add(e.id); }
  return out;
 });
 const kbd = async () => { // キーボード: Tab を最大25回。フォーカスが動き、見える枠があるか
  await page.evaluate(() => document.activeElement && document.activeElement.blur()); let n = 0, noRing = [], seen = new Set(), trap = false;
  for (let i = 0; i < 25; i++) { await page.keyboard.press('Tab'); const r = await page.evaluate(() => { const e = document.activeElement; if (!e || e === document.body) return null; const s = getComputedStyle(e); const ring = (s.outlineStyle !== 'none' && parseFloat(s.outlineWidth) > 0) || (s.boxShadow && s.boxShadow !== 'none'); return { k: e.tagName + '#' + e.id + '.' + String(e.className).slice(0, 30) + '|' + (e.innerText || e.getAttribute('aria-label') || '').slice(0, 20), ring }; }); if (!r) continue; n++; if (!r.ring && noRing.length < 5 && !noRing.includes(r.k)) noRing.push(r.k); seen.add(r.k); }
  return { stops: n, distinct: seen.size, noRing };
 };
 const shot = async (label, vp, role, kb) => { const f = OUT + '/' + vp + '-' + role + '-' + label.replace(/[^\w]+/g, '_') + '.png'; await page.screenshot({ path: f, fullPage: true }); const a = await audit(); const k = kb ? await kbd() : null; report.push({ label, vp, role, a, k, logs: logs.splice(0) }); };
 const VPS = { m: { width: 390, height: 844 }, d: { width: 1280, height: 900 } };
 const routes = ['#/', '#/events/' + E, '#/profile', '#/account', '#/account/passkeys', '#/account/email', '#/account/notifications', '#/notifications/manage', '#/messages', '#/invitations/manage', '#/admin/users', '#/admin/accounts', '#/admin/mail', '#/admin/mail-templates', '#/admin/audit', '#/checkin'];
 for (const role of (process.env.UX_ROLES || 'normal,admin').split(',')) {
  role === 'admin' ? asAdmin() : asNormal();
  for (const vp of ['m', 'd']) {
   await page.setViewportSize(VPS[vp]);
   for (const r of routes.filter(x => !process.env.UX_ONLY || new RegExp(process.env.UX_ONLY).test(x))) {
    try { await page.goto('about:blank'); await page.goto(base + '/' + r); await page.waitForSelector('#signed-in-person,main,.panel', {}); await sleep(2500); await shot(r.replace('#/', '') || 'top', vp, role, true); } catch (e) { report.push({ label: r, vp, role, error: String(e).slice(0, 160) }); }
    if (r === '#/events/' + E) {
     await page.waitForSelector('.event-tabs', { timeout: 15000 }).catch(() => {}); await sleep(1500);
     const tabs = await page.evaluate(() => [...document.querySelectorAll('.event-tabs [role=tab]')].map(b => b.dataset.eventTab ? 'event:' + b.dataset.eventTab : 'ops:' + b.dataset.opsTab));
     for (const t of tabs.filter(x => !process.env.UX_TABS || new RegExp(process.env.UX_TABS).test(x))) { try { const [k, v] = t.split(':'); await page.locator(k === 'event' ? '[data-event-tab="' + v + '"]' : '[data-ops-tab="' + v + '"]').first().click(); await sleep(2500); await shot('tab_' + v, vp, role, true); } catch (e) { report.push({ label: 'tab ' + t, vp, role, error: String(e).slice(0, 160) }); } }
    }
   }
  }
 }
 fs.writeFileSync(OUT + '/report.json', JSON.stringify(report, null, 1));
 console.log('tour done', report.length);
}
module.exports = body;
