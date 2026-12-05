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
 Object.defineProperties(reg, { scope: { value: location.origin + '/sem-push/' }, active: { value: { state: 'activated' } }, installing: { value: null }, waiting: { value: null }, pushManager: { value: pm } });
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

 // ---- 通信の記録（順序つき）。外部通信は0でなければならない ----
 const net = [], statuses = [], ext = [];
 context.on('request', r => {
  const u = new URL(r.url());
  if (u.hostname !== 'localhost') { ext.push(u.hostname); return; }
  const e = r.method() + ' ' + u.pathname;
  if (u.pathname.startsWith('/api/ui/push/') || u.pathname === '/api/auth/logout' || u.pathname === '/api/auth/login') { net.push({ e, body: r.postData() }); sim.log.push(e); }
 });
 context.on('response', r => { const u = new URL(r.url()); if (u.pathname.startsWith('/api/ui/push/')) statuses.push({ e: r.request().method() + ' ' + u.pathname, status: r.status() }); });
 const logs = []; page.on('console', m => logs.push(m.text()));
 let notifyReads = 0; page.on('request', r => { if (new URL(r.url()).pathname === '/api/ui/events/public/notifications') notifyReads++; });
 const since = m => sim.log.slice(m);
 const count = (a, name) => a.filter(x => x === name).length;
 const inOrder = (a, ...names) => { let at = -1; for (const n of names) { const i = a.indexOf(n, at + 1); if (i < 0) return false; at = i; } return true; };
 const bodies = (name, from = 0) => net.filter(x => x.e === name).slice(from).map(x => JSON.parse(x.body));
 const setFlags = async f => { await page.evaluate(v => { window.name = JSON.stringify(v); }, f); };
 const SECRET = ['requestPermission', 'register', 'subscribe'];

 // ---- 画面の操作 ----
 const entered = () => page.waitForFunction(() => document.querySelector('#push-binding') && document.querySelector('#push-binding').textContent !== '確認しています');
 const enterScreen = async () => { await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person'); await page.goto(base + '/#/notifications/manage'); await page.waitForSelector('#notification-event'); await entered(); };
 const bindingText = () => page.locator('#push-binding').textContent();
 const messageText = async () => (await page.locator('#push-message').isHidden()) ? '' : await page.locator('#push-message').textContent();
 const waitBinding = text => page.waitForFunction(t => document.querySelector('#push-binding')?.textContent === t, text);
 const waitMessage = text => page.waitForFunction(t => (document.querySelector('#push-message')?.textContent || '').includes(t), text);
 const login = async () => { await page.locator('input[name=email]').fill('synthetic@example.invalid'); await page.locator('#login-form button.primary').click(); await page.waitForSelector('#signed-in-person'); };
 const logout = async () => { await page.locator('#menu').click(); await page.locator('#logout').click(); await page.waitForSelector('#login-form'); };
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
 check(await page.locator('#test-push,#deny-push,#mock-push-state').count() === 0 && !(await page.locator('#app').textContent()).includes('テスト通知'), 'テストボタン・模擬の拒否ボタン・模擬状態がない');
 m = sim.log.length;
 await page.locator('#notification-event').selectOption('public'); await page.waitForSelector('[data-notification-part]');
 const reads0 = notifyReads;
 await page.waitForTimeout(8600); // 7.5秒の自動再取得を1回以上またぐ
 check(notifyReads > reads0 && since(m).length === 0, 'イベント選択と7.5秒の自動再取得（通知の読取は増える）ではPush API・Push系GET/POSTが増えない');
 await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person'); m = sim.log.length;
 await page.goto(base + '/#/notifications/manage'); await page.waitForSelector('#notification-event'); await entered();
 check(JSON.stringify(since(m)) === JSON.stringify(['GET /api/ui/push/config', 'getRegistration']), '画面から出て再び入ると読取し直す（画面に入った時だけ）');
 lap('押すまで何も呼ばない');

 // ================= 2. 有効化（許可→SW登録→購読→登録API） =================
 m = sim.log.length; let net0 = net.length;
 await page.click('#enable-push'); await waitBinding('登録済み'); await waitMessage('有効にしました');
 s = since(m);
 check(SECRET.every(n => count(s, n) === 1) && count(s, 'POST /api/ui/push/current') === 1 && inOrder(s, 'requestPermission', 'register', 'subscribe', 'POST /api/ui/push/current'), '押した後は 許可要求→SW登録→購読の生成→登録API が各1回・この順');
 check(inOrder(s, 'POST /api/ui/push/current', 'getRegistration', 'getSubscription', 'POST /api/ui/push/current/status') && count(s, 'POST /api/ui/push/current/status') === 1, '操作直後に1回だけ購読の読取と状態確認（status）');
 const sent = bodies('POST /api/ui/push/current')[0], first = sim.sub;
 check(Object.keys(sent).sort().join() === 'auth,endpoint,p256dh' && sent.endpoint === first.endpoint && sent.endpoint.startsWith(FCM) && Buffer.from(sent.p256dh, 'base64url').length === 65 && Buffer.from(sent.auth, 'base64url').length === 16, '登録APIへ送る本文は endpoint・p256dh（65バイト）・auth（16バイト）だけ');
 let db = rows();
 check(db.length === 1 && db[0].UserId === ME && db[0].Endpoint === first.endpoint && !!db[0].SessionHash && db[0].P256dh !== first.p256dh && db[0].Auth !== first.auth && !db[0].P256dh.includes(first.p256dh), 'DBに本人の端末行が1件（鍵は暗号化されて保存）');
 check(statuses.filter(x => x.e === 'POST /api/ui/push/current').every(x => x.status === 200) && !(await page.locator('#disable-push').isDisabled()), '登録は200・解除ボタンが押せる');
 await residual('有効化後');
 lap('有効化');

 // ================= 3. 再読込：状態の読取だけ（許可・登録・購読は呼ばない） =================
 m = sim.log.length; await page.reload(); await page.waitForSelector('#notification-event'); await waitBinding('登録済み'); s = since(m);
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
 await restart({ SEM_PUSH_VAPID_PUBLIC_KEY: k2 }); await page.reload(); await page.waitForSelector('#notification-event'); await waitBinding('登録済み');
 m = sim.log.length; await page.click('#enable-push'); await waitMessage('有効にしました'); await waitBinding('登録済み'); s = since(m);
 check(inOrder(s, 'requestPermission', 'register', 'getSubscription', 'POST /api/ui/push/current/release', 'unsubscribe', 'subscribe', 'POST /api/ui/push/current') && count(s, 'subscribe') === 1, 'applicationServerKeyが既存購読と違うときは 古い購読のrelease→unsubscribe→新しい鍵でsubscribe→登録');
 db = rows();
 check(sim.sub.key === k2 && sim.sub.endpoint !== old.endpoint && db.length === 1 && db[0].Endpoint === sim.sub.endpoint, '新しい鍵の購読だけが残り、古い端末行は切り離されている');
 lap('鍵の更新');

 // ================= 6. 許可の状態：拒否・未選択・クリックでの拒否 =================
 await setFlags({ perm: 'denied' }); m = sim.log.length; await page.reload(); await page.waitForSelector('#notification-event'); await entered();
 check(await page.locator('#browser-notification-permission').textContent() === '拒否' && await page.locator('#enable-push').isDisabled() && !(await page.locator('#push-denied').isHidden()) && (await page.locator('#push-denied').textContent()).includes('ブラウザー／OSの設定') && count(since(m), 'requestPermission') === 0, '許可が拒否：有効化は押せず、ブラウザー設定での解除案内を表示（許可要求は0）');
 await setFlags({ perm: 'default' }); sim.choice = 'default'; await page.reload(); await page.waitForSelector('#notification-event'); await entered();
 check(await page.locator('#browser-notification-permission').textContent() === '未確認（未選択）' && !(await page.locator('#enable-push').isDisabled()), '未選択：押せる');
 m = sim.log.length; await page.click('#enable-push'); await waitMessage('許可が選ばれませんでした'); s = since(m);
 check(count(s, 'requestPermission') === 1 && count(s, 'register') === 0 && count(s, 'subscribe') === 0 && count(s, 'POST /api/ui/push/current') === 0, '許可が選ばれなかったとき（ダイアログを閉じた）はSW登録・購読・登録APIへ進まない');
 sim.choice = 'denied'; m = sim.log.length; await page.click('#enable-push'); await page.waitForFunction(() => document.querySelector('#browser-notification-permission')?.textContent === '拒否'); await entered(); s = since(m);
 check(count(s, 'requestPermission') === 1 && count(s, 'register') === 0 && count(s, 'subscribe') === 0 && await page.locator('#enable-push').isDisabled() && !(await page.locator('#push-denied').isHidden()), '押して拒否されたときも以降へ進まず、拒否の案内へ切り替わる');
 sim.choice = 'granted'; await setFlags({ perm: 'granted' });
 lap('許可の状態');

 // ================= 7. 非対応・設定なし =================
 await setFlags({ unsupported: true }); m = sim.log.length; await page.reload(); await page.waitForSelector('#notification-event'); await entered();
 check(await bindingText() === '非対応' && await page.locator('#enable-push').isDisabled() && await page.locator('#disable-push').isDisabled() && (await messageText()).includes('対応していません') && since(m).length === 0, 'Push非対応：両方押せず案内を表示。Push API・Push系通信は0');
 await setFlags({}); await page.reload(); await page.waitForSelector('#notification-event'); await entered();
 await page.route('**/api/ui/push/config', route => route.fulfill({ status: 503, body: '' }));
 await page.reload(); await page.waitForSelector('#notification-event'); await entered(); m = sim.log.length;
 await page.click('#enable-push'); await waitMessage('結果を確認できませんでした'); await page.waitForFunction(() => !document.querySelector('#enable-push').disabled); s = since(m);
 check(count(s, 'requestPermission') === 0 && count(s, 'register') === 0 && count(s, 'subscribe') === 0 && !(await page.locator('#enable-push').isDisabled()), '設定の取得に失敗（503）：許可要求へ進まず、固定語で案内して再実行できる');
 await page.unroute('**/api/ui/push/config');
 lap('非対応・設定取得失敗');

 // ================= 8. 結果不明（通信断・503）：購読を残して再実行でき、二重にならない =================
 await page.reload(); await page.waitForSelector('#notification-event'); await entered();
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
 await page.reload(); await page.waitForSelector('#notification-event'); await entered();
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

 // ================= 12. unsubscribeが固まる：2秒で打ち切ってログアウトを続行 =================
 await enterScreen(); await page.click('#enable-push'); await waitBinding('登録済み');
 sim.hangUnsub = 8000; const t0 = Date.now(); await logout(); const took = Date.now() - t0;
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

 // ================= 14. 設定が無い・不正な環境：有効にできない（許可要求へ進まない） =================
 for (const [label, value] of [['VAPID公開鍵が未設定', ''], ['VAPID公開鍵が不正（P-256の点ではない）', 'AAAA']]) {
  await restart({ SEM_PUSH_VAPID_PUBLIC_KEY: value }); await page.reload(); await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person'); await page.waitForTimeout(400); m = sim.log.length; await page.goto(base + '/#/notifications/manage'); await page.waitForSelector('#notification-event'); await entered();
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
