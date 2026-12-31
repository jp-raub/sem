'use strict';
// Push許可UI・service worker・ログイン／ログアウト連携（WP24 PR④）の実ブラウザー検査。SEM_FOCUSED_PUSH=1 で product-authentication-browser.cjs から呼ぶ。
// 実製品ホスト（合成DB）を合成認証ホストで登録した仮想認証器のログイン（実暗号）で操作する。実DB・実鍵・実メール・実機・実Pushサービスは使わない。
// ヘッドレスChromiumはPushサービス（FCM等）へ届かないため、ブラウザーのPush API（Notification.requestPermission／ServiceWorkerContainer.register・getRegistration／
// PushManager.subscribe・getSubscription／PushSubscription.unsubscribe）はプロトタイプを差し替えて呼出しを数え、許可の選択・購読を合成する（検査側の合成値だけ）。
// 購読の合成：p256dh は crypto.subtle で毎回生成した P-256 公開点（65バイト）、auth は16バイトの乱数、endpoint は https://fcm.googleapis.com/fcm/send/sem-synthetic-<乱数>。
// VAPID公開鍵は実行ごとに検査側で合成した鍵（product-authentication-browser.cjs が環境変数 SEM_PUSH_VAPID_PUBLIC_KEY で製品ホストへ渡す。固定鍵はリポジトリに無い）。
// 「別のユーザー」：この環境の仮想認証器の鍵は合成利用者1人分だけなので、別ユーザーのログインそのものは作れない。代わりに合成DB（node:sqlite）で端末行の所有者を別の合成利用者へ付け替え、
// release が「所有者に関係なく、両鍵を持つ購読だけ」を切り離すこと・endpointだけ一致する別ユーザーの登録が409になることを実サーバーで確認する（サーバー側の網羅は tests/Sem.Push.Checks）。
// 確認できないこと：実Pushサービスへの購読・通知の到達・実機の許可UI・iOSホーム画面。実のService Workerは登録・有効化・scopeまでをヘッドレスで確認する（通知表示は未確認）。
const clickLogout = require('./logout-helper.cjs');
const crypto = require('node:crypto');
const { DatabaseSync } = require('node:sqlite');
const ME = 'synthetic-user';
const OTHER = 'synthetic-member';
const FCM = 'https://fcm.googleapis.com/fcm/send/sem-synthetic-';
const BINDING = 'この通知先は登録できません。ブラウザーの通知設定を確認してから、もう一度お試しください。';

// ページ内：ブラウザーのPush APIを差し替える。状態は検査側（__sim）が持ち、許可の状態だけ window.name（storageではない）で再読込をまたぐ。
function init() {
 const flags = (() => { try { return JSON.parse(window.name || '{}') || {}; } catch { return {}; } })();
 if (typeof PushManager === 'undefined' || typeof ServiceWorkerContainer === 'undefined' || !('serviceWorker' in navigator)) return;
 if (flags.unsupported) { delete window.PushManager; return; }
 const PM = PushManager, PS = PushSubscription, SWR = ServiceWorkerRegistration;
 const b64 = buf => btoa(String.fromCharCode(...new Uint8Array(buf))).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
 const u8 = t => Uint8Array.from(atob(t.replace(/-/g, '+').replace(/_/g, '/') + '='.repeat((4 - t.length % 4) % 4)), c => c.charCodeAt(0));
 let perm = flags.perm || 'default';
 Object.defineProperty(Notification, 'permission', { configurable: true, get: () => perm });
 Notification.requestPermission = async () => { const r = await window.__sim('requestPermission'); perm = r; window.name = JSON.stringify({ perm }); return r; };
 const subFrom = d => {
  const s = Object.create(PS.prototype);
  Object.defineProperty(s, 'endpoint', { value: d.endpoint });
  Object.defineProperty(s, 'options', { value: { userVisibleOnly: true, applicationServerKey: u8(d.key).buffer } });
  s.getKey = n => n === 'p256dh' ? u8(d.p256dh).buffer : n === 'auth' ? u8(d.auth).buffer : null;
  return s;
 };
 const pm = Object.create(PM.prototype);
 const reg = Object.create(SWR.prototype);
 Object.defineProperties(reg, { scope: { value: location.origin + '/sem-push/' }, active: { value: { state: 'activated' } }, installing: { value: null }, waiting: { value: null }, pushManager: { value: pm }, update: { value: async () => { await window.__sim('update'); } } });
 PM.prototype.subscribe = async function (o) { const d = await window.__sim('subscribe', { key: b64(o.applicationServerKey), userVisibleOnly: o.userVisibleOnly === true }); if (d.error) throw new DOMException(d.message || 'x', d.error); return subFrom(d); };
 PM.prototype.getSubscription = async function () { const d = await window.__sim('getSubscription'); return d ? subFrom(d) : null; };
 PS.prototype.unsubscribe = async function () { return await window.__sim('unsubscribe', this.endpoint); };
 ServiceWorkerContainer.prototype.register = async function (url, o) { await window.__sim('register', { url: String(url), scope: o && o.scope }); return reg; };
 ServiceWorkerContainer.prototype.getRegistration = async function (s) { return (await window.__sim('getRegistration', { scope: String(s) })) ? reg : undefined; };
}

module.exports = async function ({ page, context, browser, base, check, appearanceReady, database, readLimits, errors, external, vapidKey, synthVapid, restart }) {
 const startedAt = Date.now(), lap = label => console.log('  （' + label + ' ' + Math.round((Date.now() - startedAt) / 1000) + '秒）');
 console.log('Push許可UI: 押すまで何も呼ばない・有効化／解除／ログアウト／再ログイン（release）・409・結果不明・拒否／未選択／非対応／設定なし・実Service Workerの配信（実製品ホスト・合成DB・仮想認証器）');
 page.setDefaultTimeout(15000);
 await page.setViewportSize({ width: 1440, height: 900 });
 await appearanceReady(page, 'light');
 const sql = new DatabaseSync(database);
 sql.exec('PRAGMA busy_timeout=5000');
 const sleep = ms => new Promise(r => setTimeout(r, ms));
 const rows = () => sql.prepare('SELECT Id, UserId, Endpoint, P256dh, Auth, SessionHash FROM PushDevices ORDER BY Endpoint').all();
 const until = async (fn, label, ms = 8000) => { const t = Date.now(); while (Date.now() - t < ms) { if (await fn()) return; await sleep(100); } throw new Error('待ち上限: ' + label); };

 // ---- 検査側の合成（Push API の裏側） ----
 const sim = { choice: 'granted', reg: false, sub: null, fixedEndpoint: null, failUnsub: false, hangUnsub: 0, log: [] };
 const seen = new Set(); // 画面・storage・consoleへ出てはならない値（endpoint・p256dh・auth・SessionHash）
 const subscribeNew = async key => {
  const pair = await crypto.webcrypto.subtle.generateKey({ name: 'ECDH', namedCurve: 'P-256' }, true, ['deriveBits']);
  const raw = Buffer.from(await crypto.webcrypto.subtle.exportKey('raw', pair.publicKey));
  const d = { endpoint: sim.fixedEndpoint || FCM + crypto.randomBytes(12).toString('hex'), p256dh: raw.toString('base64url'), auth: crypto.randomBytes(16).toString('base64url'), key };
  check(raw.length === 65 && raw[0] === 4, '（前提）合成購読のp256dhはP-256の公開点（65バイト・先頭0x04）');
  seen.add(d.endpoint); seen.add(d.p256dh); seen.add(d.auth);
  return d;
 };
 await context.exposeFunction('__sim', async (name, arg) => {
  sim.log.push(name);
  if (name === 'requestPermission') return sim.choice;
  if (name === 'register') { check(arg.url === '/push-worker' && arg.scope === '/sem-push/', 'Service Workerは /push-worker を scope /sem-push/ で登録する'); sim.reg = true; return true; }
  if (name === 'getRegistration') { check(arg.scope === '/sem-push/', 'getRegistration は scope /sem-push/ だけを見る'); return sim.reg; }
  if (name === 'getSubscription') return sim.sub;
  if (name === 'update') return true; // Service Worker の更新確認（T40 PR-4：テスト送信の前に1回だけ）
  if (name === 'subscribe') {
   check(arg.userVisibleOnly === true, 'subscribe は userVisibleOnly:true');
   if (sim.sub && sim.sub.key !== arg.key) return { error: 'InvalidStateError', message: '鍵が違います' };
   return sim.sub || (sim.sub = await subscribeNew(arg.key));
  }
  if (name === 'unsubscribe') {
   if (sim.hangUnsub) { await sleep(sim.hangUnsub); return false; }
   if (sim.failUnsub) return false;
   if (sim.sub && sim.sub.endpoint === arg) sim.sub = null;
   return true;
  }
  throw new Error('不明な呼出し ' + name);
 });
 await context.addInitScript(init);
 // 修正事項にない操作（テスト通知・他端末の解除）は既定で非表示。機能の検査のためだけに表示する
 const showUnlisted = () => { const f = () => { if (document.documentElement) document.documentElement.dataset.showUnlisted = ''; }; f(); document.addEventListener('DOMContentLoaded', f); };
 await context.addInitScript(showUnlisted); await page.addInitScript(showUnlisted); await page.evaluate(() => { document.documentElement.dataset.showUnlisted = ''; });

 // ---- 通信の記録（順序つき）。外部通信は0でなければならない ----
 const net = [], statuses = [], ext = [], devNet = [];
 context.on('request', r => {
  const u = new URL(r.url());
  if (u.hostname !== 'localhost') { ext.push(u.hostname); return; }
  const e = r.method() + ' ' + u.pathname;
  if (u.pathname.startsWith('/api/ui/push/devices')) { devNet.push({ e, body: r.postData() }); return; } // 端末の一覧・解除・テスト（T40 PR-4）は別に数える（既存の「Push系通信が0」等の判定を変えない）
  if (u.pathname.startsWith('/api/ui/push/') || u.pathname === '/api/auth/logout' || u.pathname === '/api/auth/login') { net.push({ e, body: r.postData() }); sim.log.push(e); }
 });
 context.on('response', r => { const u = new URL(r.url()); if (u.pathname.startsWith('/api/ui/push/')) statuses.push({ e: r.request().method() + ' ' + u.pathname, status: r.status() }); });
 const logs = []; page.on('console', m => logs.push(m.text()));
 let notifyReads = 0, profileReads = 0; page.on('request', r => { const path = new URL(r.url()).pathname; if (path === '/api/ui/events/public/notifications') notifyReads++; if (path === '/api/ui/account') profileReads++; });
 const since = m => sim.log.slice(m);
 const count = (a, name) => a.filter(x => x === name).length;
 const inOrder = (a, ...names) => { let at = -1; for (const n of names) { const i = a.indexOf(n, at + 1); if (i < 0) return false; at = i; } return true; };
 const bodies = (name, from = 0) => net.filter(x => x.e === name).slice(from).map(x => JSON.parse(x.body));
 const setFlags = async f => { await page.evaluate(v => { window.name = JSON.stringify(v); }, f); };
 const SECRET = ['requestPermission', 'register', 'subscribe'];

 // ---- 画面の操作 ----
 const entered = () => page.waitForFunction(() => document.querySelector('#push-binding') && document.querySelector('#push-binding').textContent !== '確認しています');
 const limited = []; page.on('request', r => { if (/\/api\/ui\/push\/(config|current\/status)$/.test(new URL(r.url()).pathname)) limited.push(Date.now()); }); const enterScreen = async () => { /* Push状態の読取は本人あたり1分に30回まで。直近1分の読取が多い間は待つ */ for (;;) { const now = Date.now(); while (limited.length && now - limited[0] > 61000) limited.shift(); if (limited.length < 16) break; await page.waitForTimeout(1000); } await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person'); await page.goto(base + '/#/account'); await page.waitForSelector('#push-device #enable-push'); await entered(); };
 const bindingText = () => page.locator('#push-binding').textContent();
 const messageText = async () => (await page.locator('#push-message').isHidden()) ? '' : await page.locator('#push-message').textContent();
 const waitBinding = text => page.waitForFunction(t => document.querySelector('#push-binding')?.textContent === t, text);
 const waitMessage = text => page.waitForFunction(t => (document.querySelector('#push-message')?.textContent || '').includes(t), text);
 const login = async () => { await page.locator('input[name=email]').fill('synthetic@example.invalid'); await page.locator('#login-form button.primary').click(); await page.waitForSelector('#login-form', { state: 'detached' }); await page.goto(base + '/#/'); /* 再ログイン後は開いていた画面へ戻る。この検査は一覧から続ける */ await page.waitForSelector('#signed-in-person'); };
 const logout = async () => { await clickLogout(page); await page.waitForSelector('#login-form'); };
 const residual = async label => {
  const dump = await page.evaluate(() => document.documentElement.outerHTML + '\n' + location.href + '\n' + JSON.stringify({ ...localStorage }) + JSON.stringify({ ...sessionStorage }) + document.cookie);
  for (const r of rows()) if (r.SessionHash) seen.add(r.SessionHash);
  const hit = [...seen].find(s => dump.includes(s));
  check(!hit && !dump.includes('sem-synthetic') && !dump.includes('fcm.googleapis'), label + '：endpoint・鍵・SessionHashがDOM・storage・Cookie・URLに残らない');
 };

 // ================= 1. 押すまで何も呼ばない =================
 await page.goto(base + '/#/'); await page.reload(); await page.waitForSelector('#signed-in-person');
 let m = sim.log.length;
 await page.waitForTimeout(300);
 check(since(m).length === 0 && notifyReads === 0, 'ホーム（ログイン後・再読込後）ではPush API・Push系通信が0');
 await enterScreen();
 let s = since(m);
 check(JSON.stringify(s) === JSON.stringify(['GET /api/ui/push/config', 'getRegistration']) && SECRET.every(n => count(s, n) === 0), '画面に入った時だけ設定取得1回と購読の読取（getRegistration）。許可要求・SW登録・購読の生成・POSTは0。購読が無いので状態確認も送らない');
 check(await bindingText() === '未登録' && !(await page.locator('#enable-push').isDisabled()) && await page.locator('#disable-push').isDisabled() && await messageText() === '', '購読なし：未登録・有効化は押せる・解除は押せない');
 check(await page.locator('#test-push,#deny-push,#mock-push-state').count() === 0 && await page.locator('[data-push-test]').count() === 0, 'mockのテストボタン・模擬の拒否ボタン・模擬状態がない。購読のない端末には、端末別テストの操作も出ない（T40 PR-4：本物のテスト送信は登録済みの端末の行だけ）');
 m = sim.log.length;
 const reads0 = profileReads;
 await page.waitForTimeout(8600); // 7.5秒の自動再取得を1回以上またぐ
 check(profileReads === reads0 && since(m).length === 0, '7.5秒たっても（マイアカウントは自動で再取得しない）、アカウントの読取も、端末の通知の区画の描き直しも、Push API・Push系GET/POSTも増えない');
 await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person'); m = sim.log.length;
 await page.goto(base + '/#/account'); await page.waitForSelector('#push-device #enable-push'); await entered();
 check(JSON.stringify(since(m)) === JSON.stringify(['GET /api/ui/push/config', 'getRegistration']), '画面から出て再び入ると読取し直す（画面に入った時だけ）');
 lap('押すまで何も呼ばない');

 // ================= 2. 有効化（許可→SW登録→購読→登録API） =================
 m = sim.log.length; let net0 = net.length;
 await page.click('#enable-push'); await waitBinding('登録済み'); await waitMessage('有効にしました');
 s = since(m);
 check(SECRET.every(n => count(s, n) === 1) && count(s, 'POST /api/ui/push/current') === 1 && inOrder(s, 'requestPermission', 'register', 'subscribe', 'POST /api/ui/push/current'), '押した後は 許可要求→SW登録→購読の生成→登録API が各1回・この順');
 { const dv = await page.evaluate(async () => (await fetch('/api/ui/devices', { credentials: 'same-origin' })).json()); check(dv.devices.some(d => d.current && d.push === 'on'), '登録後、端末の一覧のこの端末はプッシュ通知「有効」（登録を端末へ紐付ける）'); }
 check(inOrder(s, 'POST /api/ui/push/current', 'getRegistration', 'getSubscription', 'POST /api/ui/push/current/status') && count(s, 'POST /api/ui/push/current/status') === 1, '操作直後に1回だけ購読の読取と状態確認（status）');
 const sent = bodies('POST /api/ui/push/current')[0], first = sim.sub;
 check(Object.keys(sent).sort().join() === 'auth,endpoint,p256dh' && sent.endpoint === first.endpoint && sent.endpoint.startsWith(FCM) && Buffer.from(sent.p256dh, 'base64url').length === 65 && Buffer.from(sent.auth, 'base64url').length === 16, '登録APIへ送る本文は endpoint・p256dh（65バイト）・auth（16バイト）だけ');
 let db = rows();
 check(db.length === 1 && db[0].UserId === ME && db[0].Endpoint === first.endpoint && !!db[0].SessionHash && db[0].P256dh !== first.p256dh && db[0].Auth !== first.auth && !db[0].P256dh.includes(first.p256dh), 'DBに本人の端末行が1件（鍵は暗号化されて保存）');
 check(statuses.filter(x => x.e === 'POST /api/ui/push/current').every(x => x.status === 200) && !(await page.locator('#disable-push').isDisabled()), '登録は200・解除ボタンが押せる');
 await residual('有効化後');
 lap('有効化');

 // ================= 3. 再読込：状態の読取だけ（許可・登録・購読は呼ばない） =================
 m = sim.log.length; await page.reload(); await page.waitForSelector('#push-device #enable-push'); await waitBinding('登録済み'); s = since(m);
 check(JSON.stringify(s) === JSON.stringify(['GET /api/ui/push/config', 'getRegistration', 'getSubscription', 'POST /api/ui/push/current/status']) && SECRET.every(n => count(s, n) === 0), '再読込の読取は 設定→getRegistration→getSubscription→status だけ（許可要求・SW登録・購読の生成は0）');

 // ================= 4. 解除（unregister→unsubscribe） =================
 m = sim.log.length; await page.click('#disable-push'); await waitBinding('未登録'); await waitMessage('解除しました'); s = since(m);
 check(inOrder(s, 'getRegistration', 'getSubscription', 'POST /api/ui/push/current/unregister', 'unsubscribe') && count(s, 'POST /api/ui/push/current/unregister') === 1 && count(s, 'unsubscribe') === 1 && SECRET.every(n => count(s, n) === 0), '解除は サーバーの解除API→購読のunsubscribe を各1回・この順（許可・登録・購読の生成は0）');
 check(JSON.stringify(Object.keys(bodies('POST /api/ui/push/current/unregister').pop())) === '["endpoint"]' && rows().length === 0 && sim.sub === null, '解除の本文はendpointだけ・DBの端末行は0・ブラウザーの購読も無い');
 await residual('解除後');
 lap('解除');

 // ================= 5. VAPID鍵が変わっていた場合：古い購読を切り離して再購読 =================
 await page.click('#enable-push'); await waitBinding('登録済み');
 const old = sim.sub; check(old.key === vapidKey && rows().length === 1, '（前提）現在の鍵で購読・登録済み');
 const k2 = synthVapid();
 await restart({ SEM_PUSH_VAPID_PUBLIC_KEY: k2 }); await page.reload(); await page.waitForSelector('#push-device #enable-push'); await waitBinding('登録済み');
 m = sim.log.length; await page.click('#enable-push'); await waitMessage('有効にしました'); await waitBinding('登録済み'); s = since(m);
 check(inOrder(s, 'requestPermission', 'register', 'getSubscription', 'POST /api/ui/push/current/release', 'unsubscribe', 'subscribe', 'POST /api/ui/push/current') && count(s, 'subscribe') === 1, 'applicationServerKeyが既存購読と違うときは 古い購読のrelease→unsubscribe→新しい鍵でsubscribe→登録');
 db = rows();
 check(sim.sub.key === k2 && sim.sub.endpoint !== old.endpoint && db.length === 1 && db[0].Endpoint === sim.sub.endpoint, '新しい鍵の購読だけが残り、古い端末行は切り離されている');
 lap('鍵の更新');

 // ================= 6. 許可の状態：拒否・未選択・クリックでの拒否 =================
 await setFlags({ perm: 'denied' }); m = sim.log.length; await page.reload(); await page.waitForSelector('#push-device #enable-push'); await entered();
 check(await page.locator('#browser-notification-permission').textContent() === '拒否' && await page.locator('#enable-push').isDisabled() && !(await page.locator('#push-denied').isHidden()) && (await page.locator('#push-denied').textContent()).includes('ブラウザー／OSの設定') && count(since(m), 'requestPermission') === 0, '許可が拒否：有効化は押せず、ブラウザー設定での解除案内を表示（許可要求は0）');
 await setFlags({ perm: 'default' }); sim.choice = 'default'; await page.reload(); await page.waitForSelector('#push-device #enable-push'); await entered();
 check(await page.locator('#browser-notification-permission').textContent() === '未確認（未選択）' && !(await page.locator('#enable-push').isDisabled()), '未選択：押せる');
 m = sim.log.length; await page.click('#enable-push'); await waitMessage('許可が選ばれませんでした'); s = since(m);
 check(count(s, 'requestPermission') === 1 && count(s, 'register') === 0 && count(s, 'subscribe') === 0 && count(s, 'POST /api/ui/push/current') === 0, '許可が選ばれなかったとき（ダイアログを閉じた）はSW登録・購読・登録APIへ進まない');
 sim.choice = 'denied'; m = sim.log.length; await page.click('#enable-push'); await page.waitForFunction(() => document.querySelector('#browser-notification-permission')?.textContent === '拒否'); await entered(); s = since(m);
 check(count(s, 'requestPermission') === 1 && count(s, 'register') === 0 && count(s, 'subscribe') === 0 && await page.locator('#enable-push').isDisabled() && !(await page.locator('#push-denied').isHidden()), '押して拒否されたときも以降へ進まず、拒否の案内へ切り替わる');
 sim.choice = 'granted'; await setFlags({ perm: 'granted' });
 lap('許可の状態');

 // ================= 7. 非対応・設定なし =================
 await setFlags({ unsupported: true }); m = sim.log.length; await page.reload(); await page.waitForSelector('#push-device #enable-push'); await entered();
 check(await bindingText() === '非対応' && await page.locator('#enable-push').isDisabled() && await page.locator('#disable-push').isDisabled() && (await messageText()).includes('対応していません') && since(m).length === 0, 'Push非対応：両方押せず案内を表示。Push API・Push系通信は0');
 await setFlags({}); await page.reload(); await page.waitForSelector('#push-device #enable-push'); await entered();
 await page.route('**/api/ui/push/config', route => route.fulfill({ status: 503, body: '' }));
 await page.reload(); await page.waitForSelector('#push-device #enable-push'); await entered(); m = sim.log.length;
 await page.click('#enable-push'); await waitMessage('結果を確認できませんでした'); await page.waitForFunction(() => !document.querySelector('#enable-push').disabled); s = since(m);
 check(count(s, 'requestPermission') === 0 && count(s, 'register') === 0 && count(s, 'subscribe') === 0 && !(await page.locator('#enable-push').isDisabled()), '設定の取得に失敗（503）：許可要求へ進まず、固定語で案内して再実行できる');
 await page.unroute('**/api/ui/push/config');
 lap('非対応・設定取得失敗');

 // ================= 8. 結果不明（通信断・503）：購読を残して再実行でき、二重にならない =================
 await page.reload(); await page.waitForSelector('#push-device #enable-push'); await entered();
 await page.click('#disable-push'); await waitBinding('未登録'); check(rows().length === 0 && sim.sub === null, '（前提）解除して購読なし');
 await page.route('**/api/ui/push/current', route => route.request().method() === 'POST' ? route.abort() : route.continue());
 await page.click('#enable-push'); await waitMessage('結果を確認できませんでした'); await waitBinding('未登録（このブラウザーに購読が残っています）');
 const kept = sim.sub;
 check(rows().length === 0 && !!kept && !(await page.locator('#enable-push').isDisabled()) && !(await page.locator('#disable-push').isDisabled()), '登録APIが通信断：結果不明の固定語・DBは0・ブラウザーの購読は残して再実行できる');
 await page.unroute('**/api/ui/push/current');
 await page.route('**/api/ui/push/current', route => route.request().method() === 'POST' ? route.fulfill({ status: 503, body: '' }) : route.continue());
 await page.click('#enable-push'); await waitMessage('結果を確認できませんでした'); await page.waitForFunction(() => !document.querySelector('#enable-push').disabled);
 await page.unroute('**/api/ui/push/current');
 await page.click('#enable-push'); await waitBinding('登録済み'); await waitMessage('有効にしました');
 db = rows(); check(db.length === 1 && db[0].Endpoint === kept.endpoint && sim.sub.endpoint === kept.endpoint, '再実行で同じ購読が登録され、端末行は二重にならない');
 lap('結果不明（通信断・503）');

 // ================= 9. endpointだけ一致する別ユーザーの登録は409（固定語）。購読は残さない =================
 sql.prepare('UPDATE PushDevices SET UserId = ?').run(OTHER); // 同じendpoint（kept）の行は別の合成利用者のもの
 const ownerRow = rows()[0];
 sim.sub = null; sim.fixedEndpoint = kept.endpoint; // 同じendpointで鍵だけ違う購読
 await page.reload(); await page.waitForSelector('#push-device #enable-push'); await entered();
 m = sim.log.length; const st0 = statuses.length; await page.click('#enable-push'); await waitMessage(BINDING); s = since(m);
 check(statuses.slice(st0).some(x => x.e === 'POST /api/ui/push/current' && x.status === 409) && (await messageText()) === BINDING, 'endpointだけが一致する登録は409で、画面は固定語（endpoint・鍵を表示しない）');
 db = rows(); check(db.length === 1 && db[0].UserId === OTHER && db[0].Endpoint === ownerRow.Endpoint && db[0].P256dh === ownerRow.P256dh && db[0].Auth === ownerRow.Auth && sim.sub === null, '他人の行は不変（移管されない）・拒否された購読はブラウザーから外す');
 await residual('409後');
 lap('409');

 // ================= 10. ログアウト：unsubscribeを先に（失敗しても続行）。再ログインでreleaseして古い購読を切り離す =================
 sim.fixedEndpoint = null; sim.sub = kept; sim.reg = true; sim.failUnsub = true; // ブラウザーには古い購読が残り、行は別ユーザー（OTHER）の所有
 m = sim.log.length; await logout(); s = since(m);
 check(inOrder(s, 'getRegistration', 'getSubscription', 'unsubscribe', 'POST /api/auth/logout') && sim.sub !== null && rows().length === 1, 'ログアウトはサーバーのログアウトの前にunsubscribeを呼ぶ。失敗してもログアウトは完了する（購読は残る）');
 sim.failUnsub = false; m = sim.log.length; await login(); await until(() => rows().length === 0, '切り離し'); s = since(m);
 check(inOrder(s, 'POST /api/auth/login', 'getRegistration', 'getSubscription', 'POST /api/ui/push/current/release', 'unsubscribe') && SECRET.every(n => count(s, n) === 0) && sim.sub === null, 'ログイン成功後は許可を求めず、残った購読をrelease→unsubscribeで切り離す（別ユーザーの行も両鍵一致で消える）');
 db = rows(); check(db.length === 0 && Object.keys(bodies('POST /api/ui/push/current/release').pop()).sort().join() === 'auth,endpoint,p256dh', 'releaseの本文は endpoint・p256dh・auth だけ・DBの端末行は0');
 lap('release');

 // ================= 11. 通常のログアウト：購読が消え、再ログインで自動再購読しない =================
 await enterScreen(); await page.click('#enable-push'); await waitBinding('登録済み'); check(rows().length === 1 && rows()[0].UserId === ME, '（前提）本人の端末行が1件');
 m = sim.log.length; await logout(); s = since(m);
 check(inOrder(s, 'getRegistration', 'getSubscription', 'unsubscribe', 'POST /api/auth/logout') && sim.sub === null && rows().length === 0, 'ログアウトでブラウザーの購読が外れ、サーバーの端末行も消える');
 m = sim.log.length; await login(); await page.waitForTimeout(500); s = since(m);
 check(count(s, 'POST /api/ui/push/current/release') === 0 && SECRET.every(n => count(s, n) === 0) && count(s, 'POST /api/ui/push/current') === 0 && sim.sub === null && rows().length === 0, '購読が無ければreleaseは送らず、再ログインで自動的に再購読しない（毎回、明示操作で有効化する）');
 lap('ログアウト');
 
 // ================= 11b. ログアウト後に遅れて401が届いても、出ているログイン画面を作り直さない（入力中のメールが消える） =================
 {
  let release; const gate = new Promise(r => { release = r; }); let held = 0;
  const hold = async route => { held++; await gate; await route.continue().catch(() => {}); };
  await page.route('**/api/ui/account/recovery', hold);
  await enterScreen();
  for (let i = 0; i < 50 && held === 0; i++) await page.waitForTimeout(100);
  check(held > 0, '（前提）マイアカウントはアカウント復旧の状態を読みに行く（応答を保留した）');
  await logout();
  await page.locator('input[name=email]').fill('synthetic@example.invalid');
  const form = await page.locator('#login-form').elementHandle();
  release(); await page.waitForTimeout(1500);
  check(await page.evaluate(f => f.isConnected && document.querySelector('#login-form') === f, form) && await page.locator('input[name=email]').inputValue() === 'synthetic@example.invalid', 'ログアウト後に遅れて401が届いても、ログイン画面は作り直されず入力中のメールが残る');
  await page.unroute('**/api/ui/account/recovery', hold);
  await login();
  lap('遅れた401');
 }

 // ================= 11c. ログアウト→再ログインのあとに、前のセッションの遅れた401が届いても、ログイン後の画面を作り直さない =================
 {
  let release; const gate = new Promise(r => { release = r; }); let held = 0;
  const hold = async route => { if (held++ === 0) { await gate; await route.fulfill({ status: 401, body: '' }).catch(() => {}); } else await route.continue().catch(() => {}); };
  await page.route('**/api/ui/account/recovery', hold);
  await enterScreen();
  for (let i = 0; i < 50 && held === 0; i++) await page.waitForTimeout(100);
  check(held > 0, '（前提）マイアカウントはアカウント復旧の状態を読みに行く（最初の応答だけ保留した）');
  await logout(); await login(); await page.waitForSelector('#signed-in-person', { state: 'visible' });
  release(); await page.waitForTimeout(1500);
  check(await page.locator('#login-form').count() === 0 && await page.locator('#signed-in-person').isVisible(), '再ログインのあとに前のセッションの遅れた401が届いても、ログイン後の画面のまま（ログイン画面へ戻さない）');
  await page.unroute('**/api/ui/account/recovery', hold);
  lap('再ログイン後の遅れた401');
 }

 // ================= 12. unsubscribeが固まる：2秒で打ち切ってログアウトを続行 =================
 await enterScreen(); await page.click('#enable-push'); await waitBinding('登録済み');
 sim.hangUnsub = 8000;
 // 所要は「#logout を実際に押した時刻」から数える（押せずに待ち直した時間を含めない。clickLogout は押せないとき最大5秒待って再試行する）
 await page.evaluate(() => { window.__logoutClickAt = 0; document.addEventListener('click', e => { if (e.target.closest && e.target.closest('#logout')) window.__logoutClickAt = Date.now(); }, true); });
 await logout(); const took = Date.now() - await page.evaluate(() => window.__logoutClickAt);
 check(took >= 1800 && took < 6000 && sim.sub !== null, 'unsubscribeが固まっても2秒で打ち切ってログアウトする（' + took + 'ms）');
 sim.hangUnsub = 0; await login(); await until(() => rows().length === 0 && sim.sub === null, '固まった購読の切り離し');
 check(true, '次のログインで残った購読を切り離す');
 lap('unsubscribe打切り');

 // ================= 13. 401（セッション失効）：ブラウザー側の購読を残さずログインへ =================
 await enterScreen(); m = sim.log.length;
 await page.route('**/api/ui/push/current', route => route.request().method() === 'POST' ? route.fulfill({ status: 401, body: '' }) : route.continue());
 await page.click('#enable-push'); await page.waitForSelector('#login-form'); await until(() => sim.sub === null, '失効時の購読解除');
 check(count(since(m), 'unsubscribe') >= 1 && (await page.locator('#auth-status').textContent()).includes('セッションが終了') && await page.locator('#enable-push').count() === 0, '401：ログイン画面へ戻り、ブラウザー側の購読を残さない');
 await page.unroute('**/api/ui/push/current'); await login();
 lap('401');

 // ================= 13b. 通知を受け取る端末（T40 PR-4）：一覧・個別解除・一括解除・端末別テスト =================
 // 一覧・解除は実サーバー（合成DB）。「別の端末」は合成DBへ本人の行を足して作る（鍵は暗号文の複製で、一覧・解除では復号しない）。テスト送信APIだけは page.route で合成応答を返す
 // （実のPushサービスへ送らないため。サーバー側の網羅は tests/Sem.Push.Checks）。画面の判定（押すたび新しい operationId・通信断と sending は同じ operationId・429／409／gone の固定語）を確かめる。
 {
  let dialogs = 0; const onDialog = d => { dialogs++; d.dismiss(); }; page.on('dialog', onDialog);
  devNet.length = 0;
  // 明示の窓待ち（429を避けるための意図した待ち）。画面に入るたびに約10件のAPIを呼ぶ。IP単位の上限は1分に60件なので、直近61秒の件数が余裕を超えるなら待つ。
  const apiTimes = []; page.on('request', r => { try { if (new URL(r.url()).pathname.startsWith('/api/')) apiTimes.push(Date.now()); } catch { /* 無視 */ } });
  const apiBudget = async (n = 20) => { for (;;) { const now = Date.now(), recent = apiTimes.filter(t => now - t < 61000); if (recent.length + n <= 45) return; await page.goto('about:blank'); await sleep(Math.max(500, 61000 - (now - Math.min(...recent)) + 200)); } };
  const enterScreen13 = async () => { await apiBudget(); await enterScreen(); };
  await sleep(61500); // 13b より前の検査が使った上限の窓を空ける（ここから先の件数だけを数えるため）
  const listCalls = () => devNet.filter(x => x.e === 'GET /api/ui/push/devices').length;
  const devPosts = name => devNet.filter(x => x.e === 'POST /api/ui/push/devices/' + name);
  const items = () => page.locator('[data-push-device]');
  const waitItems = async n => { try { await page.waitForFunction(k => document.querySelectorAll('[data-push-device]').length === k, n); } catch (e) { console.log('診断(13b) 一覧の件数待ちが時間切れ 期待=' + n + ' 実際=' + await page.locator('[data-push-device]').count() + ' DB行=' + rows().length + ' 表示=' + String(await page.locator('#push-devices-message').textContent().catch(() => '(なし)')).replace(/\s+/g, ' ').slice(0, 120) + ' 一覧GET累計=' + devNet.filter(x => x.e === 'GET /api/ui/push/devices').length); throw e; } };
  const other = stamp => { const b = sql.prepare('SELECT * FROM PushDevices WHERE SessionHash NOT LIKE \'synthetic-%\' ORDER BY rowid LIMIT 1').get(); const id = crypto.randomUUID(); const ep = FCM + 'other-' + crypto.randomBytes(8).toString('hex'); seen.add(ep); sql.prepare('INSERT INTO PushDevices (Id, UserId, Endpoint, P256dh, Auth, SessionHash, SecurityStamp) VALUES (?,?,?,?,?,?,?)').run(id, ME, ep, b.P256dh, b.Auth, 'synthetic-other-' + crypto.randomBytes(6).toString('hex'), stamp === undefined ? b.SecurityStamp : stamp); return id; };
  const activeOther = () => items().filter({ hasNotText: 'このブラウザー' }).filter({ has: page.locator('.badge', { hasText: '通知を受け取れる状態' }) }).first();
  const inactiveRow = () => items().filter({ has: page.locator('.badge', { hasText: 'このログインは終了しています' }) }).first();
  const currentRow = () => items().filter({ hasText: 'このブラウザー' }).first();
  const rowMsg = r => r.locator('[data-push-test-message]');
  const waitRowMsg = (r, t) => r.locator('[data-push-test-message]', { hasText: t }).waitFor();
  const devMsg = () => page.locator('#push-devices-message');
  const waitDevMsg = t => page.waitForFunction(x => (document.querySelector('#push-devices-message')?.textContent || '').includes(x), t);
  const idLeak = async label => { const html = await page.evaluate(() => document.documentElement.outerHTML + location.href + JSON.stringify({ ...localStorage }) + JSON.stringify({ ...sessionStorage })); const hit = rows().map(r => r.Id).find(i => html.includes(i)); check(!hit, label + '：端末Idがdom・属性・URL・storageに出ない'); };
  const replies = []; const sent = []; let delay = 0, onGone = null, gate = null; // gate：応答を検査側が解放するまで保留する（時間待ちではなく順序で「送信中」を固定し、負荷で窓が閉じるflakyを避ける）
  await page.route('**/api/ui/push/devices/test', async route => {
   const b = JSON.parse(route.request().postData()); sent.push(b); sim.log.push('POST test');
   if (delay) await sleep(delay);
   if (gate) await gate.promise;
   const r = replies.shift();
   if (r === 'abort') return route.abort();
   if (r.deleteId) { try { const d = sql.prepare('DELETE FROM PushDevices WHERE Id = ?').run(r.deleteId); console.log('診断(13b) gone：検査側の削除 changes=' + d.changes); } catch (e) { console.log('診断(13b) gone：検査側の削除が失敗 ' + String(e && e.code) + ' ' + String(e && e.message).slice(0, 120)); throw e; } }
   return route.fulfill({ status: r.status, contentType: 'application/json', body: JSON.stringify(r.body) });
  });

  // ---- 準備：このブラウザーを有効化し、別の端末を足す（有効・ログイン終了）----
  await enterScreen13(); await page.click('#enable-push'); await waitBinding('登録済み');
  // 「登録済み」の表示は、有効化の直後の端末一覧の読み込み（GET）より先に出る。その読み込みが終わる（自分の1件が一覧に出る）まで待たないと、次の「1回だけ読む」の数え始めに食い込んで2回と数える（CIで過去2回失敗）。
  await waitItems(1);
  const curId = rows()[0].Id, o1 = other(), o2 = other('synthetic-stale-stamp');
  let g = listCalls(); m = sim.log.length; await enterScreen13(); await waitItems(3);
  check(listCalls() - g === 1, '画面に入った時に端末一覧を1回だけ読む（GET /api/ui/push/devices）');
  check(await currentRow().count() === 1 && await items().first().getAttribute('data-current') === 'true' && (await items().first().textContent()).includes('このブラウザー'), '「このブラウザー」の印が1件だけ付き、先頭に並ぶ');
  check((await currentRow().textContent()).includes('Chrome・Edge・Android など') && /\d{4}\/\d{2}\/\d{2}/.test(await currentRow().textContent()) && (await activeOther().textContent()).includes('登録：不明') && (await inactiveRow().textContent()).includes('通知は届きません'), 'ブラウザーの種類の固定語・登録日時（記録が無ければ「不明」）・ログイン終了の行は通知が届かない旨');
  check(!(await currentRow().locator('[data-push-test]').isDisabled()) && !(await activeOther().locator('[data-push-test]').isDisabled()) && await inactiveRow().locator('[data-push-test]').isDisabled(), 'テストボタンは有効な端末の行だけ押せる（ログイン終了の行は押せない）');
  await residual('一覧表示後'); await idLeak('一覧表示後');
  // マイアカウントの自動再取得は、アカウント（/api/ui/account）を読み直す。端末の通知の区画は描き直さない。
  let authedReads = 0; const onReq = r => { try { if (new URL(r.url()).pathname === '/api/ui/account') authedReads++; } catch { /* 無視 */ } }; page.on('request', onReq);
  g = listCalls(); await page.waitForTimeout(8600); page.off('request', onReq);
  check(authedReads === 0 && listCalls() === g, '7.5秒たっても（マイアカウントは自動で再取得しない）端末一覧を読み直さない');
  check(count(since(m), 'update') === 0 && count(since(m), 'unsubscribe') === 0 && devPosts('test').length === 0 && sent.length === 0, '一覧を見ただけでは Service Worker の更新確認・テスト送信・購読の解除をしない');
  lap('端末一覧');

  // ---- テスト送信（個別）----
  const press = async (row, label) => { await row.locator('[data-push-test]', { hasText: label || 'テスト通知を送る' }).click(); };
  m = sim.log.length; replies.push({ status: 200, body: { result: 'accepted' } });
  await press(activeOther()); await waitRowMsg(activeOther(), '送信を受け付けました'); s = since(m);
  check(count(s, 'update') === 1 && inOrder(s, 'update', 'POST test') && sent.length === 1 && Object.keys(sent[0]).sort().join() === 'id,operationId' && /^[0-9a-f]{32}$/.test(sent[0].operationId) && sent[0].id === o1, '押すと Service Worker の更新確認（update）を1回してから、{operationId（32桁16進）, id} を1回送る');
  const accepted = await rowMsg(activeOther()).textContent();
  check(accepted.includes('テスト通知です') && accepted.includes('表示・到達は保証されません') && !/必ず|届きました|成功しました/.test(accepted), 'accepted は到達を保証しない固定語（出ない場合の案内つき）');
  check(listCalls() === g + 1 && count(s, 'POST /api/ui/push/current/status') === 0, '結果の直後に一覧を1回だけ読み直す');
  m = sim.log.length; replies.push({ status: 200, body: { result: 'accepted' } }); await press(activeOther()); await until(() => sent.length === 2, '2回目の送信');
  check(sent[1].operationId !== sent[0].operationId && count(since(m), 'update') === 1, '押し直すたびに新しい operationId・更新確認も押すたびに1回');
  // 通信断：同じ operationId で「結果を確認」
  await waitRowMsg(activeOther(), '送信を受け付けました'); m = sim.log.length;
  replies.push('abort'); await press(activeOther()); await waitRowMsg(activeOther(), '通信できず');
  const abortedOp = sent[2].operationId; g = listCalls();
  check(await activeOther().locator('[data-push-test]').textContent() === '結果を確認' && !(await activeOther().locator('[data-push-test]').isDisabled()), '通信断：結果不明の固定語・成功にしない・ボタンは「結果を確認」');
  m = sim.log.length; replies.push({ status: 200, body: { result: 'accepted' } }); await press(activeOther(), '結果を確認'); await waitRowMsg(activeOther(), '送信を受け付けました');
  check(sent[3].operationId === abortedOp && count(since(m), 'update') === 0 && await activeOther().locator('[data-push-test]').textContent() === 'テスト通知を送る', '「結果を確認」は同じ operationId で送り、更新確認は繰り返さない。確認できたらボタンは元に戻る');
  // sending：自動で送り直さない・同じ operationId
  replies.push({ status: 200, body: { result: 'sending' } }); await press(activeOther()); await waitRowMsg(activeOther(), '前回の送信の結果を確認できませんでした');
  const sendOp = sent[4].operationId; g = listCalls(); await page.waitForTimeout(500);
  check(sent.length === 5 && listCalls() === g && await activeOther().locator('[data-push-test]').textContent() === '結果を確認', 'sending：自動で送り直さず、ボタンは「結果を確認」');
  replies.push({ status: 200, body: { result: 'accepted' } }); await press(activeOther(), '結果を確認'); await waitRowMsg(activeOther(), '送信を受け付けました');
  check(sent[5].operationId === sendOp, 'sending の確認も同じ operationId');
  // retry は新しい送信（次に押すと新しい operationId）
  replies.push({ status: 200, body: { result: 'retry' } }); await press(activeOther()); await waitRowMsg(activeOther(), '一時的に受け付けませんでした');
  check(await activeOther().locator('[data-push-test]').textContent() === 'テスト通知を送る', 'retry：時間をおいて押し直す案内・ボタンは「テスト通知を送る」のまま');
  replies.push({ status: 200, body: { result: 'accepted' } }); await press(activeOther()); await waitRowMsg(activeOther(), '送信を受け付けました');
  check(sent[7].operationId !== sent[6].operationId, 'retry の後に押すと新しい operationId');
  // 固定語の表
  const table = [
   [{ status: 200, body: { result: 'failed' } }, '一度解除し、もう一度有効にしてください'],
   [{ status: 200, body: { result: 'not-configured' } }, 'Push送信設定がありません'],
   [{ status: 429, body: { error: 'x', code: 'cooldown' } }, '1分ほど待ってから'],
   [{ status: 429, body: { error: 'x', code: 'throttled' } }, '回数が上限'],
   [{ status: 409, body: { error: 'x', code: 'operationId' } }, 'もう一度「テスト通知を送る」を押してください'],
   [{ status: 400, body: { error: 'x', code: 'id' } }, '画面を開き直して']
  ];
  for (const [reply, text] of table) { replies.push(reply); await press(activeOther()); await waitRowMsg(activeOther(), text); check(await activeOther().locator('[data-push-test]').textContent() === 'テスト通知を送る', '固定語：' + text); }
  // 409 inactive / device：一覧を読み直す
  g = listCalls(); replies.push({ status: 409, body: { error: 'x', code: 'inactive' } }); await press(activeOther()); await waitRowMsg(activeOther(), 'ログインは終了しているため');
  await until(() => listCalls() > g, '409後の一覧');
  check(await activeOther().locator('[data-push-test]').isEnabled(), '409 inactive の固定語を出し、一覧を読み直す（この行の状態は一覧の値に従う）');
  // 押している間は無効・連打しても1回だけ
  const n0 = sent.length; replies.push({ status: 200, body: { result: 'accepted' } });
  let release; gate = { promise: new Promise(r => { release = r; }) };
  // 直前の一覧の読み直しで行が描き直されると最初のクリックが空振りすることがある（CI負荷時）。送信が始まる（ボタンが無効になる）まで押し直し、その後に連打する。
  for (let attempt = 0; attempt < 10; attempt++) {
    await activeOther().locator('[data-push-test]').click({ force: true, timeout: 2000 }).catch(() => {});
    if (await activeOther().locator('[data-push-test]').isDisabled().catch(() => false)) break;
    await sleep(200);
  }
  await activeOther().locator('[data-push-test]').dblclick({ force: true, timeout: 2000 }).catch(() => {});
  try { check(await activeOther().locator('[data-push-test]').isDisabled(), '送信中はボタンが無効'); } finally { gate = null; release(); }
  await waitRowMsg(activeOther(), '送信を受け付けました');
  check(sent.length === n0 + 1, '連打しても同じ行へは1回だけ送る');
  // gone：一覧から消える
  replies.push({ status: 200, body: { result: 'gone' }, deleteId: o1 }); await press(activeOther()); await waitItems(2);
  check(!rows().some(r => r.Id === o1) && (await items().count()) === 2, 'gone：一覧から削除した端末の行が消える');
  lap('端末別テスト');
  // このブラウザー自身が gone：状態表示も読み直す
  replies.push({ status: 200, body: { result: 'gone' }, deleteId: curId }); await press(currentRow()); await waitBinding('未登録（このブラウザーに購読が残っています）');
  check((await items().count()) === 1 && await page.locator('#enable-push').isEnabled(), 'このブラウザー自身が gone：一覧と「この端末の通知」の状態表示も読み直す');
  await page.click('#enable-push'); await waitBinding('登録済み'); await waitItems(2);
  await page.unroute('**/api/ui/push/devices/test');
  await sleep(300); const mine = readLimits.filter(x => x === '/api/ui/push/devices/test'); for (let i = readLimits.length - 1; i >= 0; i--) if (readLimits[i] === '/api/ui/push/devices/test') readLimits.splice(i, 1);
  check(mine.length === 2, '読取429として数えられたのは、検査側が合成した429（cooldown・throttled）の2件だけ（実サーバーの429ではない）');
  lap('gone');

  // ---- 解除（個別・確認つき）----
  other();
  await page.reload(); await page.waitForSelector('#push-device #enable-push'); await waitItems(3);
  check(await page.locator('[data-push-remove-confirm]').count() === 0 && devPosts('remove').length === 0, '（前提）解除は押すだけでは実行されない');
  await activeOther().locator('[data-push-remove]').click();
  check(await page.locator('[data-push-remove-confirm]').count() === 1 && (await activeOther().textContent()).includes('よろしいですか') && devPosts('remove').length === 0 && dialogs === 0, '「解除」は同じ行に確認（解除する／やめる）を出すだけ。通信なし・ブラウザー標準のダイアログなし');
  await page.locator('[data-push-remove-cancel]').click();
  check(await page.locator('[data-push-remove-confirm]').count() === 0 && devPosts('remove').length === 0 && rows().length === 3, '「やめる」では何も送らず行も残る');
  await page.route('**/api/ui/push/devices/remove', route => route.abort());
  await activeOther().locator('[data-push-remove]').click(); await page.locator('[data-push-remove-confirm]').click(); await waitDevMsg('確認できませんでした');
  check(rows().length === 3 && (await items().count()) === 3 && !(await devMsg().textContent()).includes('解除しました'), '解除が通信断：成功にせず、一覧を読み直しても行は残る');
  await page.unroute('**/api/ui/push/devices/remove');
  m = sim.log.length; await activeOther().locator('[data-push-remove]').click(); await page.locator('[data-push-remove-confirm]').click(); await waitItems(2); await waitDevMsg('端末の通知を解除しました');
  const rem1 = devPosts('remove').length;
  check(JSON.stringify(Object.keys(JSON.parse(devPosts('remove').pop().body))) === '["id"]' && rows().length === 2 && count(since(m), 'unsubscribe') === 0, '別の端末の解除：{id} だけを送り、DBから消える。このブラウザーの購読は外さない');
  // 一括（ほかの端末）
  other(); other();
  await page.reload(); await page.waitForSelector('#push-device #enable-push'); await waitItems(4);
  await page.click('#push-remove-others');
  check((await page.locator('#push-others-confirm').textContent()).includes('3件の端末') && devPosts('remove-others').length === 0, '「ほかの端末をすべて解除」は件数つきの確認を出すだけ');
  await page.locator('[data-push-remove-others-cancel]').click(); check(devPosts('remove-others').length === 0 && rows().length === 4, '「やめる」では何も送らない');
  m = sim.log.length; await page.click('#push-remove-others'); await page.locator('[data-push-remove-others-confirm]').click(); await waitItems(1); await waitDevMsg('3件の端末の通知を解除しました');
  check(devPosts('remove-others').length === 1 && devPosts('remove-others')[0].body === '{}' && rows().length === 1 && rows()[0].SessionHash && count(since(m), 'unsubscribe') === 0 && sim.sub !== null && await page.locator('#push-remove-others').isDisabled(), '一括解除：本文は {}・このブラウザーの行と購読は残る・残りが無ければボタンは押せない');
  // このブラウザーの行の解除：既存の解除（unregister→unsubscribe）へ
  m = sim.log.length; await currentRow().locator('[data-push-remove]').click(); await page.locator('[data-push-remove-confirm]').click(); await waitBinding('未登録'); await waitItems(0);
  s = since(m);
  check(inOrder(s, 'POST /api/ui/push/current/unregister', 'unsubscribe') && devPosts('remove').length === rem1 && rows().length === 0 && sim.sub === null && (await page.locator('#push-devices-status').textContent()).includes('端末はありません'), 'このブラウザーの行の解除は既存の解除（unregister→unsubscribe）と同じ処理。0件は固定語');
  lap('解除');

  // ---- 読取の失敗・401 は区画の中だけ ----
  await page.route('**/api/ui/push/devices', route => route.request().method() === 'GET' ? route.fulfill({ status: 500, body: '' }) : route.continue());
  await enterScreen13();
  check((await page.locator('#push-devices-status').textContent()).includes('読み込めませんでした') && await page.locator('#enable-push').isEnabled() && await bindingText() === '未登録' && await items().count() === 0, '一覧の読取失敗：区画の中だけで固定語。「この端末の通知」は壊れない');
  await page.unroute('**/api/ui/push/devices');
  await page.route('**/api/ui/push/devices', route => route.request().method() === 'GET' ? route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ limit: 20, devices: [{ id: 'x', current: false, service: 'fcm', registeredAt: null, active: true }] }) }) : route.continue());
  await enterScreen13();
  check((await page.locator('#push-devices-status').textContent()).includes('読み込めませんでした') && await items().count() === 0, '一覧の形が不正（id が不正）：表示せず固定語');
  await page.unroute('**/api/ui/push/devices');
  await page.route('**/api/ui/push/devices', route => route.request().method() === 'GET' ? route.fulfill({ status: 401, body: '' }) : route.continue());
  await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person'); await page.goto(base + '/#/account'); await page.waitForSelector('#login-form');
  check((await page.locator('#auth-status').textContent()).includes('セッションが終了') && await page.locator('#push-devices').count() === 0, '一覧の読取が401：ログイン画面へ戻る');
  await page.unroute('**/api/ui/push/devices'); await login();
  await residual('端末管理後'); await idLeak('端末管理後');
  check(dialogs === 0 && !logs.some(l => [...seen].some(x => l.includes(x))), '全体：ブラウザー標準のダイアログ・consoleへの秘密値の出力なし');
  page.off('dialog', onDialog);
  lap('端末管理（T40 PR-4）');
 }

 // ================= 13c. Push推奨の案内（1日1回・日本時間。V11の手順3〜5を合成で確かめる） =================
 // 検査の既定は「今日は案内済み」と読ませて案内を出さない（読取制限の余裕のため）。この区画だけ、保存された日付を実際に読ませる（getItem を通らないプロパティ参照で、保存された値を読む）。
 // 実機に残るのは、ブラウザーが実際に「ブロック」「未選択」を返すことと、案内の見た目（V11の手順1・2は確認済み）。
 {
  sql.exec('DELETE FROM PushDevices'); sim.reg = false; sim.sub = null; sim.choice = 'granted';
  await context.addInitScript(() => {
   const prev = Storage.prototype.getItem;
   Storage.prototype.getItem = function (k) {
    if (k !== 'sem.push-nudge-day') return prev.call(this, k);
    const v = this[k]; // 名前つきプロパティの読み取りは getItem を通らない（検査の既定の差し替えを避けて、保存された値を読む）
    return v === undefined ? null : v;
   };
  });
  const KEY = 'sem.push-nudge-day';
  const today = new Date(Date.now() + 9 * 3600000).toISOString().slice(0, 10);
  const stored = () => page.evaluate(k => localStorage[k] ?? null, KEY);
  const clearDay = () => page.evaluate(k => { localStorage.removeItem(k); }, KEY);
  const load = async () => { await page.goto(base + '/#/'); await page.reload(); await page.waitForSelector('#signed-in-person', { timeout: 70000 }); await page.waitForTimeout(100); };
  const nudge = () => page.locator('#push-nudge').count();
  // 読取の間隔を保つ検査側の待ちがあるため、出る場合は出るまで待ち、出ない場合は読取が済む十分な時間（3秒）待ってから数える
  const shown = async () => { await page.waitForSelector('#push-nudge', { timeout: 25000 }).catch(() => {}); return nudge(); };
  const hidden = async () => { await page.waitForTimeout(3000); return nudge(); };
  const nudgeText = async () => (await nudge()) ? await page.locator('#push-nudge').textContent() : '';

  // 手順1：未選択の端末。案内が出て、今日の日付を記録する（個人情報なし）
  await setFlags({ perm: 'default' }); await clearDay(); await load();
  check(await shown() === 1 && (await nudgeText()).includes('Push通知') && (await nudgeText()).includes('有効にしませんか') && await stored() === today, 'Push案内：通知が未選択の端末でログインすると案内が出て、今日（日本時間）の日付だけを記録する');
  check((await page.locator('#push-nudge').getAttribute('role')) === 'region' && await page.locator('#push-nudge-open').isVisible() && await page.locator('#push-nudge-later').isVisible(), 'Push案内：領域（region）で、「通知の設定を開く」「あとで」の2つのボタン');
  // 手順2：設定を開く
  await page.locator('#push-nudge-open').click();
  check(await hidden() === 0 && (await page.evaluate(() => location.hash)) === '#/account', 'Push案内：「通知の設定を開く」でマイアカウントへ移り、案内は消える');
  // 手順3：同じ日の再読み込みでは出ない
  await load();
  check(await hidden() === 0 && await stored() === today, 'Push案内：同じ日にもう一度読み込んでも出ない（1日1回）');
  // 「あとで」：消えるだけで、その日はもう出ない
  await clearDay(); await load();
  check(await shown() === 1, 'Push案内：日付を消すと、また出る');
  await page.locator('#push-nudge-later').click();
  check(await hidden() === 0 && await stored() === today, 'Push案内：「あとで」で消え、その日の記録は残る');
  await load();
  check(await hidden() === 0, 'Push案内：「あとで」のあと、同じ日の再読み込みでは出ない');
  // 翌日：前の日の記録なら、また出て、今日の日付に更新する
  await page.evaluate(k => { localStorage.setItem(k, '2000-01-01'); }, KEY); await load();
  check(await shown() === 1 && await stored() === today, 'Push案内：前の日の記録なら出て、今日の日付に更新する');
  // 画面：通知管理・マイアカウントでは出さない
  await clearDay(); await page.goto(base + '/#/account'); await page.reload(); await page.waitForSelector('#push-device #enable-push'); await page.waitForTimeout(700);
  check(await hidden() === 0, 'Push案内：マイアカウントの画面では出さない');

  // 手順4：ブラウザーでブロックされた端末。ブロックされている案内（設定で許可してから）
  await setFlags({ perm: 'denied' }); await clearDay(); await load();
  const t4 = await nudgeText();
  check(await shown() === 1 && t4.includes('ブロックされています') && t4.includes('ブラウザーの設定で通知を許可してから') && !t4.includes('有効にしませんか'), 'Push案内：ブラウザーでブロックされた端末には、ブロックの文言（設定で許可してから）を出す');

  // 手順5：有効にした端末（許可・購読・サーバー登録）では出ない
  await setFlags({ perm: 'default' }); await page.reload(); await page.goto(base + '/#/account'); await page.waitForSelector('#push-device #enable-push'); await entered();
  await page.click('#enable-push'); await waitBinding('登録済み'); await waitMessage('有効にしました');
  await clearDay(); await load();
  check(await hidden() === 0 && await stored() === null, 'Push案内：許可・購読・サーバー登録が済んだ端末では出ない（日付も記録しない）');
  // サーバー側の登録だけが無い（許可・購読は端末にある）なら、また出る
  sql.exec('DELETE FROM PushDevices'); await clearDay(); await load();
  check(await shown() === 1 && (await nudgeText()).includes('有効にしませんか'), 'Push案内：端末の購読はあるがサーバーの登録が無いときは出る');
  // 出さない条件：非対応・サイトで未設定・確認できない
  await page.locator('#push-nudge-later').click();
  await setFlags({ unsupported: true }); await clearDay(); await load();
  check(await hidden() === 0 && await stored() === null, 'Push案内：ブラウザーがPushに対応していない端末では出ない');
  await setFlags({ perm: 'default' });
  await page.route('**/api/ui/push/config', route => route.fulfill({ status: 503, body: '' })); await clearDay(); await load();
  check(await hidden() === 0 && await stored() === null, 'Push案内：サイトでPushが使えない（設定を読めない）ときは出さない');
  await page.unroute('**/api/ui/push/config');
  // 後片付け：サーバーの登録・端末の購読を元に戻す
  sql.exec('DELETE FROM PushDevices'); sim.reg = false; sim.sub = null; await clearDay();
  lap('Push案内（1日1回）');
 }

 // ================= 14. 設定が無い・不正な環境：有効にできない（許可要求へ進まない） =================
 for (const [label, value] of [['VAPID公開鍵が未設定', ''], ['VAPID公開鍵が不正（P-256の点ではない）', 'AAAA']]) {
  await restart({ SEM_PUSH_VAPID_PUBLIC_KEY: value }); await page.reload(); await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person'); await page.waitForTimeout(400); m = sim.log.length; await page.goto(base + '/#/account'); await page.waitForSelector('#push-device #enable-push'); await entered();
  check(await page.locator('#enable-push').isDisabled() && (await messageText()).includes('設定が完了していない') && count(since(m), 'requestPermission') === 0 && count(since(m), 'subscribe') === 0, label + '：有効化は押せず、固定語で案内（許可要求は0）');
 }
 check(!(await page.locator('#app').textContent()).includes(vapidKey) && !logs.some(l => [...seen].some(x => l.includes(x))), '設定が無くても鍵・購読値を画面・consoleへ出さない');

 // ================= 15. 全体：外部通信0・console／画面／storageに秘密なし・SWの実配信 =================
 await residual('最終');
 check(ext.length === 0 && external.length === 0, '外部通信（fcm.googleapis.com等）は0（Push APIは差し替え、サーバーも外へ接続しない）');
 check(!logs.some(l => [...seen].some(x => l.includes(x))), 'consoleにendpoint・鍵・SessionHashを出さない');

 // Service Worker のスクリプト取得は、自己署名の合成証明書だとコンテキストの ignoreHTTPSErrors だけでは拒否される。この確認だけ、localhost向けの合成プロキシ専用に証明書エラーを無視する別のChromiumで行う（合成ホスト以外へは接続しない）。
 const { chromium } = require('playwright');
 const lenient = await chromium.launch({ executablePath: process.env.CHROMIUM_PATH || undefined, args: ['--no-sandbox', '--ignore-certificate-errors'] });
 const raw = await lenient.newContext({ ignoreHTTPSErrors: true });
 try {
  const rp = await raw.newPage(); await rp.goto(base + '/#/login'); await rp.waitForSelector('#login-form');
  const real = await rp.evaluate(async () => {
   const reg = await navigator.serviceWorker.register('/push-worker', { scope: '/sem-push/' });
   for (let i = 0; i < 80 && !reg.active; i++) await new Promise(r => setTimeout(r, 100));
   const out = { scope: new URL(reg.scope).pathname, active: !!reg.active, script: reg.active ? new URL(reg.active.scriptURL).pathname : null };
   await reg.unregister();
   return out;
  });
  check(real.scope === '/sem-push/' && real.active && real.script === '/push-worker', '実のService Workerが /push-worker を scope /sem-push/ で登録・有効化できる（通知の表示・Pushの受信は未確認）');
 } finally { await raw.close(); await lenient.close(); }
 lap('完了');
};
