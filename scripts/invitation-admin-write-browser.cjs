'use strict';
const PO=Number(process.env.SEM_BROWSER_PORT_OFFSET||0); // 同じジョブで検査を並列に流すときのport移動量（既定0）
// 管理者の招待管理画面（#/invitations/manage・#/admin/users の台帳）の書込み・リンク表示UIの実ブラウザー検査（WP23 PR⑥）。SEM_FOCUSED_INVITATION_ADMIN_WRITE=1 で product-authentication-browser.cjs から呼ぶ。
// 実製品ホストを合成DB・仮想認証器のログイン（実暗号）で操作する。実DB・実鍵・実メール・実機は使わない。合成利用者を検査の間だけ全体管理者にし、終了時に戻す（検査専用の状態操作は合成DBへ node:sqlite だけで行う）。
// 対象API：POST /api/ui/administration/invitations/{direct,requests/{id}/decision,{id}/revoke}・GET /api/ui/administration/invitations/{id}/link（PR②③④）。
// 本人側（依頼送信・本人のリンク表示）は invitation-write-browser.cjs（PR⑤）が検査する。本スクリプトは時間と読取予算（IP 180回/分・ユーザー別の書込み流量）を分けるため別ファイルにした。
const crypto = require('node:crypto');
const ME = 'synthetic-user';
const UUID = /^[0-9a-f-]{36}$/;
const ADMIN_POST = /\/api\/ui\/administration\/invitations\/(direct|requests\/[^/]+\/decision|[^/]+\/revoke)$/;
const LINK = /\/api\/ui\/administration\/invitations\/[^/]+\/link$/;
const LIST = /^\/api\/ui\/administration\/invitations$/;
const LINK_URL = new RegExp('^https://localhost:'+(19876+PO)+'/#/register\\?invite=[A-Za-z0-9_-]{43}$');
const MANAGE = '#/admin/accounts?f=invitations', LEDGER = '#/admin/accounts?f=invitations';

module.exports = async function ({ page, context, base, check, database, errors, readLimits, appearanceReady }) {
 const startedAt = Date.now(), lap = label => console.log('  （' + label + ' ' + Math.round((Date.now() - startedAt) / 1000) + '秒）');
 console.log('管理者の招待管理UI: 判断（許可／拒否・コメント・409・429・結果不明の再送）・直接発行・緊急失効（既存ユーザーは継続）・台帳／一覧のリンク表示・秘密の非残存（実製品ホスト・合成DB・仮想認証器）');
 page.setDefaultTimeout(15000);
 await page.setViewportSize({ width: 1440, height: 900 });
 await appearanceReady(page, 'light');
 const { DatabaseSync } = require('node:sqlite');
 const sql = new DatabaseSync(database);
 sql.exec('PRAGMA busy_timeout=5000');
 const run = (q, ...a) => sql.prepare(q).run(...a);
 const one = (q, ...a) => sql.prepare(q).get(...a);
 const all = (q, ...a) => sql.prepare(q).all(...a);
 const sleep = ms => new Promise(r => setTimeout(r, ms));

 // ---- 記録 ----
 const posts = [], linkGets = [], listGets = [], logs = [];
 page.on('console', m => logs.push(m.text()));
 context.on('request', r => {
  const u = new URL(r.url()); if (u.origin !== base) return;
  if (r.method() === 'POST' && ADMIN_POST.test(u.pathname)) posts.push({ path: u.pathname, body: r.postData() });
  if (r.method() === 'GET' && LINK.test(u.pathname)) linkGets.push(u.pathname + u.search);
  if (r.method() === 'GET' && LIST.test(u.pathname)) listGets.push(Date.now());
 });
 let tokenText = null;
 await page.route('**/api/auth/csrf', async route => { if (tokenText) return route.fulfill({ status: 200, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: tokenText }); const r = await route.fetch(); tokenText = await r.text(); await route.fulfill({ response: r, body: tokenText }); });
 const respond = (route, act) => route.fulfill({ status: act.status, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: JSON.stringify(act.body ?? {}) });
 const plan = [], lplan = []; // 書込みPOST／リンクGETの注入（先頭から1回ずつ消費。空なら本物へ通す）
 await page.route(/\/api\/ui\/administration\/invitations\/.+/, async route => {
  const u = new URL(route.request().url()), m = route.request().method();
  if (m === 'POST' && ADMIN_POST.test(u.pathname)) {
   const act = plan.shift();
   if (!act || act === 'pass') return route.fallback();
   if (act === 'abort') return route.abort('failed');
   if (act === 'passThenAbort') { await route.fetch(); return route.abort('failed'); } // サーバーは処理したが応答が届かない
   return respond(route, act);
  }
  if (m === 'GET' && LINK.test(u.pathname)) { const act = lplan.shift(); if (!act || act === 'pass') return route.fallback(); return respond(route, act); }
  return route.fallback();
 });
 let injected = 0; // 注入した429（検査の最後に件数分だけ読取429の記録から外す。本物の429は残して失敗にする）
 // 自動再取得（7.5秒ごと）の回数を数えたい区間だけ止める。止めない区間では本来の間隔のまま動かす。
 await context.addInitScript(() => {
  window.__noAuto = true; window.__csp = []; document.addEventListener('securitypolicyviolation', e => window.__csp.push(e.violatedDirective + ' ' + e.blockedURI));
  const si = window.setInterval; window.setInterval = (f, t, ...a) => t === 7500 ? si(() => { if (!window.__noAuto) f(); }, t) : si(f, t, ...a);
 });

 // ---- 合成利用者を全体管理者にする（終了時に戻す） ----
 const wasAdmin = one('SELECT IsAdmin FROM AspNetUsers WHERE Id = ?', ME).IsAdmin;
 run('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?', ME);
 try { await body(); } finally { run('UPDATE AspNetUsers SET IsAdmin = ? WHERE Id = ?', wasAdmin, ME); }

 async function body() {
  // 合成の依頼のIDは本物と同じGUID形式にする（サーバーは判断の対象IDをGUIDとして検査する）。検査専用の状態操作。
  const rid = {};
  for (const n of ['099', '098', '097', '096']) { rid[n] = crypto.randomUUID(); run('UPDATE InvitationRequests SET Id = ? WHERE Id = ?', rid[n], 'req-' + n); }
  const rawPost = (path, b) => page.evaluate(async ([p, x]) => { const t = (await (await fetch('/api/auth/csrf')).json()).token; const r = await fetch(p, { method: 'POST', headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': t }, body: JSON.stringify(x) }); let j = null; try { j = await r.json(); } catch { j = null; } return { status: r.status, json: j }; }, [path, b]);
  const rawGet = path => page.evaluate(async p => { const r = await fetch(p, { cache: 'no-store' }); let j = null; try { j = await r.json(); } catch { j = null; } return { status: r.status, json: j }; }, path);
  const modalError = () => page.locator('#modal-error').textContent();
  const closed = () => page.waitForFunction(() => !document.querySelector('#dialog').open && document.querySelector('#dialog-body').children.length === 0);
  const submitEvent = () => page.locator('#modal-form').evaluate(f => f.dispatchEvent(new Event('submit', { bubbles: true, cancelable: true })));
  const noteText = async needle => { await page.waitForFunction(t => document.querySelector('#invitation-admin-note')?.textContent.includes(t), needle); return page.locator('#invitation-admin-note').textContent(); }; // 前の案内が残っていても、今回の案内が出るまで待つ
  const visit = async (route, selector) => { await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person'); await page.goto(base + '/' + route); await page.reload(); await page.waitForSelector(selector); };
  const card = id => page.locator(`[data-ledger-id="${id}"]`);
  const row = id => page.locator(`[data-ledger-id="${id}"]`);
  const auditCount = prefix => one('SELECT COUNT(*) AS n FROM Audits WHERE Id LIKE ?', prefix + '%').n;
  const posted = kind => posts.filter(p => kind === 'direct' ? p.path.endsWith('/direct') : kind === 'decision' ? p.path.endsWith('/decision') : p.path.endsWith('/revoke'));
  // 書込みは直接発行10回／分・判断30回／分・失効30回／分（ユーザー別）。本物へ届く直接発行だけを数え、足りなければ次の分まで待つ。
  const realDirect = [];
  const budgetDirect = async (n = 1) => { for (;;) { const now = Date.now(); while (realDirect.length && now - realDirect[0] > 61000) realDirect.shift(); if (realDirect.length + n <= 8) return; await sleep(1000); } };
  const sendOnce = async () => { await page.locator('#modal-submit').click(); await page.waitForFunction(() => !document.querySelector('#modal-submit').disabled && document.querySelector('#modal-error').textContent !== ''); };
  // 通知の予約・予定状態（NotificationReservations／NotificationScheduleStates）は、製品ホストの通知ワーカーが自分のタイマーで書く表で、失効の操作とは無関係に変わる
  // （CIの負荷で前後の取得の間にワーカーの周期が入り、原因の表としてこの2つだけが出た）。失効が触れないことの確認からは外す。
  const WORKER_OWNED = new Set(['DailyDigestRuns', 'DailyDigestMails', 'NotificationReservations', 'NotificationScheduleStates', 'EventPhaseNotices']); // 日次ダイジェストは JST 8時以降、ホスト起動後の最初の周期（約30秒）で自走して書く
  const fingerprint = () => { // 招待（Invitations）と監査（Audits）、および通知ワーカーが自走で書く表以外の全テーブルの内容
   const h = crypto.createHash('sha256');
   for (const t of all("SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name").map(x => x.name).filter(n => n !== 'Invitations' && n !== 'Audits' && !WORKER_OWNED.has(n))) h.update(t + JSON.stringify(all(`SELECT * FROM "${t}" ORDER BY rowid`)));
   return h.digest('hex');
  };
  // 差が出たときにどの表かが分かるよう、表ごとの要約も取る（失敗時の診断にだけ使う）。
  const perTable = () => Object.fromEntries(all("SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name").map(x => x.name).filter(n => n !== 'Invitations' && n !== 'Audits' && !WORKER_OWNED.has(n)).map(t => [t, crypto.createHash('sha256').update(JSON.stringify(all(`SELECT * FROM "${t}" ORDER BY rowid`))).digest('hex').slice(0, 8)]));
  const changedTables = (a, b) => Object.keys(b).filter(t => a[t] !== b[t]).join(',');
  const leak = token => page.evaluate(t => ({ dom: document.documentElement.outerHTML.includes(t) || document.body.innerText.includes(t), rest: location.href.includes(t) || JSON.stringify(Object.entries(localStorage)).includes(t) || JSON.stringify(Object.entries(sessionStorage)).includes(t) || document.cookie.includes(t) || window.name.includes(t) || performance.getEntriesByType('resource').some(e => e.name.includes(t)), ls: Object.keys(localStorage).filter(k => k !== 'sem.passkey-hint').length, ss: sessionStorage.length }), token);

  // ================= 入口・文言 =================
  await visit(MANAGE, '#direct-invitation');
  check(await page.locator('#direct-invitation').isEnabled() && await page.locator('#request-invitation').count() === 0, '管理者には直接発行の入口があり、本人の依頼ボタンは無い');
  const manageText = await page.locator('#app').textContent();
  check(!/入力の確認のみ|発行・保存・通知は未接続|リンク未接続|登録用リンクの表示は未接続|記録の参照と未送信入力だけ/.test(manageText) && !manageText.includes('未接続') && manageText.includes('通知は作らず、Push・メールも送りません'), '管理者側の古い「未接続」案内を出さない（通知は受信箱だけの注記へ更新済み＝WP25 PR②）');
  check(await page.locator('[data-invitation-review], .invitation-requests').count() === 0, 'ユーザー管理には依頼の判断の入口を置かない（承認待ちボックスで行う）');
  lap('入口');

  // ================= 直接発行 =================
  await page.locator('#direct-invitation').click(); await page.waitForSelector('[name=DirectReason]');
  check(await page.locator('#modal-submit').isEnabled() && (await page.locator('#modal-submit').textContent()) === '直接発行' && !(await page.locator('#dialog-body').textContent()).includes('確定・保存・通知は未接続'), '直接発行：確定ボタンは有効（未接続表示ではない）');
  const n0 = posts.length;
  await page.locator('[name=DirectReason]').fill('   '); await submitEvent();
  check((await modalError()).includes('発行目的を入力してください') && posts.length === n0, '空白だけの目的は送信しない（固定文言）');
  await page.locator('[name=DirectReason]').fill('合成の目的\u0000'); await submitEvent();
  check((await modalError()).includes('発行目的') && posts.length === n0, '制御文字を含む目的は送信しない');
  await page.locator('[name=DirectReason]').fill('合成の目的');
  for (const [v, f, needle, label] of [['0', 'DirectCount', '招待人数は1〜5', '人数0'], ['6', 'DirectCount', '招待人数は1〜5', '人数6'], ['1.5', 'DirectCount', '招待人数は1〜5', '小数の人数']]) {
   await page.locator(`[name=${f}]`).fill(v); await submitEvent(); check((await modalError()).includes(needle) && posts.length === n0, label + 'は送信しない');
  }
  await page.locator('[name=DirectCount]').fill('2');
  for (const [v, label] of [['0', '日数0'], ['8', '日数8'], ['2.5', '小数の日数']]) { await page.locator('[name=DirectDays]').fill(v); await submitEvent(); check((await modalError()).includes('有効期間は1〜7') && posts.length === n0, label + 'は送信しない'); }
  // 境界（1と5・1と7）は送る。サーバーへ届かないよう応答を注入する。
  plan.push({ status: 400, body: { code: 'zzz' } }, { status: 400, body: { code: 'zzz' } });
  await page.locator('[name=DirectCount]').fill('5'); await page.locator('[name=DirectDays]').fill('7'); await sendOnce();
  await page.locator('[name=DirectCount]').fill('1'); await page.locator('[name=DirectDays]').fill('1'); await sendOnce();
  const edge = posted('direct').slice(-2).map(p => JSON.parse(p.body));
  check(edge[0].count === 5 && edge[0].days === 7 && edge[1].count === 1 && edge[1].days === 1, '人数1・5／日数1・7の境界は送信できる');
  await page.locator('[name=DirectCount]').fill('2'); await page.locator('[name=DirectDays]').fill('3');
  plan.push({ status: 400, body: { code: 'purpose' } }, { status: 400, body: { code: 'count' } }, { status: 400, body: { code: 'days' } }, { status: 400, body: { code: 'zzz' } }, { status: 429, body: { error: 'rate' } }, { status: 403, body: { error: 'forbidden' } }, { status: 409, body: { code: 'operationId' } });
  const dFirst = posts.length, invitesBefore = one('SELECT COUNT(*) AS n FROM Invitations').n, iviBefore = auditCount('ivi:');
  for (const [needle, label] of [['発行目的を入力してください', '400 purpose'], ['招待人数は1〜5', '400 count'], ['有効期間は1〜7', '400 days'], ['入力内容を確認してください', '400 未知コード'], ['操作が多すぎます', '429'], ['全体管理者の権限を確認できない', '403'], ['別の内容で使用済み', '409 operationId']]) {
   await sendOnce(); if (label === '429') injected++;
   check((await modalError()).includes(needle) && (await page.locator('[name=DirectReason]').inputValue()) === '合成の目的' && await page.locator('#dialog').evaluate(d => d.open) && await page.locator('[name=DirectReason]').evaluate(e => !e.readOnly), label + '：固定文言・入力は保持・再送できる');
  }
  const dBodies = posts.slice(dFirst).map(p => JSON.parse(p.body));
  check(dBodies.length === 7 && dBodies.every(b => Object.keys(b).join() === 'operationId,purpose,count,days' && UUID.test(b.operationId)) && new Set(dBodies.map(b => b.operationId)).size === 7, '送信本文は固定の4項目・操作番号はGUID（拒否された送信ごとに新しく作る）');
  check(one('SELECT COUNT(*) AS n FROM Invitations').n === invitesBefore && auditCount('ivi:') === iviBefore, '拒否された送信では招待も監査も作られない');
  plan.push({ status: 200, body: { invitation: { id: 'x' } } }); // 形式違いの200は成功にしない（結果不明）
  await page.locator('#modal-submit').click(); await page.waitForFunction(() => document.querySelector('#modal-submit').textContent === '結果を確認する');
  check((await modalError()).includes('応答を確認できませんでした') && one('SELECT COUNT(*) AS n FROM Invitations').n === invitesBefore && await page.locator('#dialog').evaluate(d => d.open), '形式違いの200は成功と表示せず、結果不明として入力を固定する');
  plan.push({ status: 500, body: { error: 'x' } }, 'passThenAbort', 'pass');
  await page.locator('#modal-submit').click(); await page.waitForFunction(() => document.querySelector('#modal-error').textContent.includes('サーバーで問題が発生しました'));
  check((await modalError()).includes('サーバーで問題が発生しました') && (await modalError()).includes('二重には発行・変更されません') && await page.locator('[name=DirectReason]').evaluate(e => e.readOnly) && await page.locator('[name=DirectCount]').evaluate(e => e.readOnly) && await page.locator('#modal-submit').isEnabled(), '500は結果不明：入力を固定して「結果を確認する」へ');
  await budgetDirect(2);
  realDirect.push(Date.now()); await page.locator('#modal-submit').click(); await page.waitForFunction(() => document.querySelector('#modal-error').textContent.includes('通信できませんでした'));
  check(one('SELECT COUNT(*) AS n FROM Invitations').n === invitesBefore + 1 && auditCount('ivi:') === iviBefore + 1, '通信断でもサーバーには1件だけ発行されている（結果不明）');
  const g0 = listGets.length;
  realDirect.push(Date.now()); await page.locator('#modal-submit').click(); const sentNote = await noteText('招待リンクを発行しました'); await closed(); await sleep(400);
  const resend = posted('direct').slice(-3);
  check(resend.length === 3 && resend[0].body === resend[1].body && resend[1].body === resend[2].body && JSON.parse(resend[2].body).operationId === JSON.parse(resend[0].body).operationId, '結果不明の再送は同じ操作番号・同じ内容');
  check(one('SELECT COUNT(*) AS n FROM Invitations').n === invitesBefore + 1 && auditCount('ivi:') === iviBefore + 1, '再送しても二重に発行されない（同じ操作番号は既存を返す）');
  check(listGets.length - g0 === 1, '成功後に一覧を1回だけ再取得する');
  const direct = one('SELECT * FROM Invitations WHERE Purpose = ? ORDER BY Created DESC', '合成の目的');
  check(direct && direct.IssuanceSource === 'Direct' && direct.Limit === 2 && direct.Uses === 0 && direct.Disabled === 0 && direct.IssuerId === ME && direct.OwnerId === ME && direct.Expires - direct.Created === 3 * 86400 && direct.ProtectedToken.length > 0 && direct.TokenHash.length > 0, '発行された招待は入力どおり（目的・人数・日数）で直接発行として保存される');
  check(sentNote.includes('招待リンクを発行しました') && !sentNote.includes('未接続') && sentNote.includes('直接発行では通知を作成しません'), '成功の案内（直接発行は通知しない旨の注記つき）');
  const directId = direct.Id;
  check(await card(directId).count() === 1 && (await card(directId).textContent()).includes('有効') && await card(directId).locator('[data-invitation-show]').count() === 1 && await card(directId).locator('a').count() === 0, '発行された有効リンクが一覧に出る（「リンクを表示」はあるがアンカー・秘密は無い）');
  lap('直接発行');

  // ================= リンクの表示（発行された招待リンク） =================
  check(linkGets.length === 0 && await page.locator('.invitation-link-panel').count() === 0, '画面を開いただけではリンクを取得しない（クリック時のみ）');
  await card(directId).locator('[data-invitation-show]').click(); await page.waitForSelector('#invitation-link');
  const url = await page.locator('#invitation-link').inputValue(), token = url.split('invite=')[1];
  check(LINK_URL.test(url) && linkGets.length === 1 && linkGets[0] === '/api/ui/administration/invitations/' + directId + '/link', 'クリック時に1回だけ管理者APIで取得し、リンクは origin + /#/register?invite= + トークンで組み立てる（クエリなしのGET）');
  check(await page.locator('#invitation-link').evaluate(e => e.readOnly && e.getAttribute('value') === null) && await page.locator('.issued-invitation-links article a').count() === 0, 'リンクは読取専用の入力欄のvalueプロパティだけ（DOM属性・アンカーへ出さない）');
  let lk = await leak(token);
  check(!lk.dom && !lk.rest && lk.ls === 0 && lk.ss === 0, '表示中もトークンはDOM属性・本文・URL・localStorage・sessionStorage・Cookieに無い');
  check(logs.every(l => !l.includes(token) && !l.includes(url)), 'トークンとリンクをconsoleへ出さない');
  await context.grantPermissions(['clipboard-read', 'clipboard-write'], { origin: base });
  await page.locator('.invitation-link-panel button', { hasText: 'コピー' }).click(); await page.waitForFunction(() => document.querySelector('#invitation-link-status').textContent !== '');
  check((await page.locator('#invitation-link-status').textContent()) === 'コピーしました。' && await page.evaluate(() => navigator.clipboard.readText()) === url, 'コピーで同じリンクがクリップボードへ入る');
  await page.evaluate(() => navigator.clipboard.writeText(''));
  await page.evaluate(() => { Object.defineProperty(navigator, 'clipboard', { value: undefined, configurable: true }); document.execCommand = () => false; });
  await page.locator('.invitation-link-panel button', { hasText: 'コピー' }).click(); await page.waitForFunction(() => document.querySelector('#invitation-link-status').textContent !== '');
  check((await page.locator('#invitation-link-status').textContent()).includes('手動でコピー'), 'コピーできない環境では手動コピーを案内する（コピーしたと表示しない）');
  await page.reload(); await page.waitForSelector('#direct-invitation');
  check(await page.locator('#invitation-link').count() === 0 && linkGets.length === 1, '再読込でリンクの表示は消え、自動では取得し直さない');
  await card(directId).locator('[data-invitation-show]').click(); await page.waitForSelector('#invitation-link');
  await page.locator('.invitation-link-panel button', { hasText: '閉じる' }).click(); lk = await leak(token);
  check(await page.locator('.invitation-link-panel').count() === 0 && !lk.dom && !lk.rest && await page.evaluate(() => document.activeElement?.hasAttribute('data-invitation-show')), '閉じるとDOMから消え、フォーカスは「リンクを表示」へ戻る');
  await card(directId).locator('[data-invitation-show]').click(); await page.waitForSelector('#invitation-link');
  await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person'); await page.goto(base + '/' + MANAGE); await page.waitForSelector('#direct-invitation');
  check(await page.locator('.invitation-link-panel').count() === 0 && !(await leak(token)).dom, '他の画面へ移ると表示は破棄され、戻っても現れない');
  // 表示中は自動再取得（フォーカスが入力欄にある間）でパネルが消えず、取得の回数も増えない（自動再取得を本来の間隔で動かす区間）
  await page.evaluate(() => { window.__noAuto = false; });
  await card(directId).locator('[data-invitation-show]').click(); await page.waitForSelector('#invitation-link');
  const g1 = listGets.length; await page.waitForTimeout(9000);
  check(await page.locator('#invitation-link').count() === 1 && listGets.length - g1 === 0, '表示中は一覧の自動再取得を増やさず、操作中のパネルを消さない');
  await page.locator('.invitation-link-panel button', { hasText: '閉じる' }).click();
  await page.evaluate(() => { window.__noAuto = true; });
  // 使えないリンク・失敗の固定文言
  const showError = async (act, needle, label) => {
   lplan.push(act);
   await card(directId).locator('[data-invitation-show]').click(); await page.waitForSelector('.invitation-link-error');
   if (act.status === 429) injected++;
   check((await page.locator('.invitation-link-error').first().textContent()).includes(needle) && await page.locator('#invitation-link').count() === 0 && !(await leak(token)).dom, label);
   await page.waitForSelector('[data-invitation-show]');
  };
  await showError({ status: 409, body: { code: 'invitationNotUsable' } }, 'このリンクは使えません', '409：「このリンクは使えません」・リンクは出さない'); await visit(MANAGE, '#direct-invitation');
  await showError({ status: 404, body: { code: 'notFound' } }, 'このリンクは見つかりません', '404：固定文言'); await visit(MANAGE, '#direct-invitation');
  await showError({ status: 422, body: { code: 'undecryptable' } }, '取り出せないため表示できません', '422：固定文言');
  await showError({ status: 429, body: { error: 'rate' } }, '操作が多すぎます', '429：固定文言');
  await showError({ status: 500, body: { error: 'x' } }, 'リンクを表示できませんでした', '500：固定文言');
  await showError({ status: 200, body: { token: '<img src=x onerror=alert(1)>' } }, 'リンクを表示できませんでした', '形式違いの200は表示しない');
  await showError({ status: 200, body: { token: 'AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA', extra: 1 } }, 'リンクを表示できませんでした', '余分な項目のある200は表示しない');
  lap('リンク表示');

  // ================= 判断（許可／拒否）：承認待ちボックス（#/admin/approvals）で行う（ユーザー管理には依頼の判断を置かない） =================
  await visit('#/admin/approvals', '#approval-list');
  // 承認待ちボックスはメールボックス型：一覧の行を押すとモーダル（#approval-dialog）が開き、判断はその中で行う。
  const listItem = id => page.locator(`#approval-list [data-kind=invitation][data-id="${id}"]`);
  const reqItem = id => page.locator(`#approval-dialog [data-kind=invitation][data-id="${id}"]`);
  const openReq = async id => { if (await reqItem(id).count() === 0) { await page.locator(`#approval-list .approval-open[data-id="${id}"]`).click(); await reqItem(id).waitFor(); } };
  const decide = async id => { await openReq(id); await reqItem(id).locator('[data-invitation-decide]').click(); };
  const waitMsg = (id, needle) => page.waitForFunction(([i, n]) => (document.querySelector(`#approval-dialog [data-id="${i}"] .approval-message`)?.textContent || '').includes(n), [id, needle]);
  const approvalNote = async needle => { await page.waitForFunction(n => (document.querySelector('#approval-notice')?.textContent || '').includes(n), needle); return page.locator('#approval-notice').textContent(); };
  check(await page.locator('#approval-list [data-kind=invitation]').count() > 3, '承認待ちボックスに、確認待ちの依頼の判断の入口がある');
  const dn0 = posts.length;
  await openReq(rid['099']);
  const note099 = reqItem(rid['099']).locator('[name=ApprovalComment]');
  await note099.evaluate(e => { e.value = 'x'.repeat(501); }); await decide(rid['099']); // maxlength属性はプログラムからの代入を止めないので、クライアント検査そのものを確かめる
  check((await reqItem(rid['099']).locator('.approval-message').textContent()).includes('500文字以内') && posts.length === dn0, '501文字のコメントは送信しない');
  await note099.fill('コメント\u0007'); await decide(rid['099']);
  check((await reqItem(rid['099']).locator('.approval-message').textContent()).includes('制御文字') && posts.length === dn0, '制御文字を含むコメントは送信しない');
  plan.push({ status: 400, body: { code: 'zzz' } });
  await note099.fill('あ'.repeat(500)); await decide(rid['099']); await waitMsg(rid['099'], '判断できませんでした');
  check(JSON.parse(posts.at(-1).body).comment.length === 500, '500文字のコメントは送信できる');
  await note099.fill('合成の拒否コメント');
  plan.push({ status: 409, body: { code: 'requestInvalid' } }, { status: 409, body: { code: 'requesterInactive' } }, { status: 429, body: { error: 'rate' } }, { status: 403, body: { error: 'f' } });
  for (const [needle, label] of [['内容に不備があるため許可できません。拒否はできます', '409 requestInvalid'], ['現在利用できない状態', '409 requesterInactive'], ['操作が多すぎます', '429'], ['全体管理者の権限を確認できない', '403']]) {
   await decide(rid['099']); await waitMsg(rid['099'], needle); if (label === '429') injected++;
   check(await note099.inputValue() === '合成の拒否コメント' && await reqItem(rid['099']).locator('[name=ApprovalDecision]').isEnabled() && await reqItem(rid['099']).locator('[data-invitation-decide]').isEnabled(), label + '：固定文言・入力は保持・（許可できなくても）拒否へ切り替えられる');
  }
  check(one('SELECT Status FROM InvitationRequests WHERE Id = ?', rid['099']).Status === 'Pending' && auditCount('ivd:') === 0, '拒否された送信では依頼の状態も監査も変わらない');
  // 拒否（本物）：連続クリックでも1回だけ送る
  await reqItem(rid['099']).locator('[name=ApprovalDecision]').selectOption('Rejected');
  const d0 = posted('decision').length;
  await reqItem(rid['099']).locator('[data-invitation-decide]').evaluate(b => { b.click(); b.click(); });
  const rejNote = await approvalNote('依頼を拒否しました');
  check(posted('decision').length === d0 + 1, '送信中の再入を防ぐ（続けて2回押しても送信は1回）');
  const rej = one('SELECT * FROM InvitationRequests WHERE Id = ?', rid['099']);
  check(rej.Status === 'Rejected' && rej.DecidedBy === ME && rej.DecisionComment === '合成の拒否コメント' && one('SELECT COUNT(*) AS n FROM Invitations WHERE RequestId = ?', rid['099']).n === 0 && auditCount('ivd:') === 1, '拒否：依頼は拒否・コメント保存・招待は作られない・監査1件');
  check(rejNote.includes('依頼を拒否しました') && rejNote.includes('依頼者の受信箱へ結果を通知します') && !rejNote.includes('未接続') && await listItem(rid['099']).count() === 0, '拒否後は承認待ちから消え、結果を案内する');
  // 許可（本物）＋結果不明の再送（二重発行されない）
  await openReq(rid['098']);
  await reqItem(rid['098']).locator('[name=ApprovalComment]').fill('合成の許可コメント');
  const ivBefore = one('SELECT COUNT(*) AS n FROM Invitations').n;
  plan.push({ status: 502, body: { error: 'x' } }, 'passThenAbort', 'pass');
  const sendAndSettle = async id => { const n = posted('decision').length; await decide(id); for (let k = 0; k < 100 && posted('decision').length === n; k++) await page.waitForTimeout(50); await page.waitForFunction(i => { const b = document.querySelector(`#approval-dialog [data-id="${i}"] [data-invitation-decide]`); return !b || !b.disabled; }, id); };
  await sendAndSettle(rid['098']); await waitMsg(rid['098'], '処理できたかどうか');
  await sendAndSettle(rid['098']); await waitMsg(rid['098'], '処理できたかどうか');
  check(one('SELECT COUNT(*) AS n FROM Invitations').n === ivBefore + 1 && one('SELECT COUNT(*) AS n FROM Invitations WHERE RequestId = ?', rid['098']).n === 1, '通信断でも招待は1件だけ発行されている');
  await decide(rid['098']); const okNote = await approvalNote('依頼を許可し');
  const dec = posted('decision').slice(-3);
  check(dec.length === 3 && dec[0].body === dec[1].body && dec[1].body === dec[2].body && one('SELECT COUNT(*) AS n FROM Invitations WHERE RequestId = ?', rid['098']).n === 1 && one('SELECT COUNT(*) AS n FROM Invitations').n === ivBefore + 1, '再送は同じ操作番号・同じ内容で、二重に発行されない');
  const appr = one('SELECT * FROM Invitations WHERE RequestId = ?', rid['098']), apprReq = one('SELECT * FROM InvitationRequests WHERE Id = ?', rid['098']);
  check(apprReq.Status === 'Approved' && apprReq.DecisionComment === '合成の許可コメント' && appr.Limit === 1 && appr.Expires - appr.Created === 7 * 86400 && appr.IssuanceSource === 'Request' && appr.IssuerId === ME && appr.OwnerId === ME, '許可：依頼は許可・コメント保存・招待は依頼どおり（人数1・7日）');
  check(okNote.includes('依頼を許可し、招待リンクを発行しました') && okNote.includes('依頼者の受信箱へ結果を通知します') && !okNote.includes('未接続') && await listItem(rid['098']).count() === 0, '許可後は承認待ちから消える（発行されたリンクはユーザー管理の招待リンク一覧に出る）');
  // 他の管理者が先に判断した（実際の409 requestDecided）
  const racer = await rawPost('/api/ui/administration/invitations/requests/' + rid['097'] + '/decision', { operationId: crypto.randomUUID(), decision: 'Rejected', comment: '先の判断' });
  check(racer.status === 200, '（検査の用意）別の管理者の判断として先に拒否する');
  const requestGone = id => page.waitForFunction(i => !document.querySelector(`#approval-list [data-id="${i}"]`), id);
  await decide(rid['097']); await requestGone(rid['097']);
  const decidedNote = await approvalNote('ほかの管理者が先に判断したか');
  check(one('SELECT COUNT(*) AS n FROM Invitations WHERE RequestId = ?', rid['097']).n === 0 && one('SELECT Status FROM InvitationRequests WHERE Id = ?', rid['097']).Status === 'Rejected' && await listItem(rid['097']).count() === 0, '409 requestDecided：先の判断を守り、最新を再取得して案内する');
  // 404（対象が消えた）
  plan.push({ status: 404, body: { error: 'nf' } }); await sendAndSettle(rid['096']);
  check((await approvalNote('見つかりませんでした')).includes('見つかりませんでした'), '404：最新を再取得して案内する');
  lap('判断');

  // ================= 台帳（#/admin/users）のリンク表示と緊急失効 =================
  await visit(LEDGER, '.invitation-admin-ledger');
  { // 招待管理：既定は「有効なリンクのみ」。フィルターを外すと無効・期限切れも出る。新規作成ボタンは台帳の枠内。
    const box = page.locator('#invitation-only-active');
    const shown = () => page.evaluate(() => [...document.querySelectorAll('.invitation-admin-ledger tr[data-ledger-id]')].filter(r => !r.hidden).map(r => r.dataset.linkState));
    const total = await page.locator('.invitation-admin-ledger tr[data-ledger-id]').count();
    check(await box.isChecked() && (await shown()).every(x => x === 'Active') && await page.locator('.invitation-admin-ledger #direct-invitation').count() === 1, '招待管理の既定は有効なリンクのみ表示で、新規作成ボタンは一覧の枠内にある');
    await box.uncheck(); const all = await shown();
    check(all.length === total && (total === 0 || all.length >= 1), 'フィルターを外すと全件（無効・期限切れを含む）が出る');
    await box.check();
  }
  check(await row(directId).locator('[data-invitation-show]').count() === 1 && await row(appr.Id).locator('[data-invitation-show]').count() === 1 && !(await page.locator('.invitation-admin-ledger').textContent()).includes('リンク未接続') && await page.locator('.invitation-admin-ledger a').count() === 0, '台帳：有効なリンクに「リンクを表示」（未接続の表示・アンカーは無い）');
  check(!(await page.locator('.invitation-admin-ledger').textContent()).includes('確定保存は未接続'), '台帳に「確定保存は未接続」の古い案内を出さない');
  const lg0 = linkGets.length;
  await row(directId).locator('[data-invitation-show]').click(); await page.waitForSelector('#invitation-link');
  const lurl = await page.locator('#invitation-link').inputValue();
  check(LINK_URL.test(lurl) && lurl === url && linkGets.length === lg0 + 1 && await page.locator('.invitation-admin-ledger .invitation-link-panel').count() === 1 && await page.locator('.invitation-admin-ledger tbody .invitation-link-panel').count() === 0, '台帳：クリック時に1回だけ取得し、パネルは表の上に表示する（同じリンク）');
  lk = await leak(token); check(!lk.dom && !lk.rest && lk.ls === 0 && lk.ss === 0, '台帳でもトークンはDOM属性・URL・端末保存に無い');
  await page.goBack(); await page.waitForTimeout(300);
  check(await page.locator('.invitation-link-panel').count() === 0 && !(await leak(token)).dom, '画面を離れると台帳のリンク表示も破棄される');
  await visit(LEDGER, '.invitation-admin-ledger');
  // 緊急失効
  await row(directId).locator('[data-emergency-revoke]').click(); await page.waitForSelector('[name=RevocationReason]');
  const rvText = await page.locator('#dialog-body').textContent();
  check((await page.locator('#dialog-title').textContent()) === '招待リンクを緊急失効' && rvText.includes('登録済みのユーザーには影響しません') && await page.locator('#modal-submit').isEnabled() && (await page.locator('#modal-submit').textContent()) === '確認して即時失効', '緊急失効：新規登録だけを止め、登録済みのユーザーには影響しないと明記・確定ボタンは有効');
  const rn0 = posts.length;
  await page.locator('[name=RevocationReason]').fill('  '); await submitEvent();
  check((await modalError()).includes('失効理由を入力してください') && posts.length === rn0, '空白だけの理由は送信しない');
  plan.push({ status: 400, body: { code: 'reason' } }, { status: 429, body: { error: 'rate' } }, { status: 403, body: { error: 'f' } }, { status: 409, body: { code: 'operationId' } });
  await page.locator('[name=RevocationReason]').fill('合成の失効理由');
  for (const [needle, label] of [['失効理由を入力してください', '400 reason'], ['操作が多すぎます', '429'], ['全体管理者の権限を確認できない', '403'], ['別の内容で使用済み', '409 operationId']]) {
   await sendOnce(); if (label === '429') injected++;
   check((await modalError()).includes(needle) && (await page.locator('[name=RevocationReason]').inputValue()) === '合成の失効理由' && await page.locator('#dialog').evaluate(d => d.open), label + '：固定文言・入力は保持・再送できる');
  }
  check(one('SELECT Disabled FROM Invitations WHERE Id = ?', directId).Disabled === 0 && auditCount('ivr:') === 0, '拒否された送信では失効されない');
  const before = { fp: fingerprint(), tables: perTable(), hash: one('SELECT TokenHash FROM Invitations WHERE Id = ?', directId).TokenHash, users: all('SELECT Id, SecurityStamp, IsAdmin FROM AspNetUsers ORDER BY Id') };
  plan.push({ status: 500, body: { error: 'x' } }, 'passThenAbort', 'pass');
  await page.locator('#modal-submit').click(); await page.waitForFunction(() => document.querySelector('#modal-submit').textContent === '結果を確認する');
  await page.locator('#modal-submit').click(); await page.waitForFunction(() => document.querySelector('#modal-error').textContent.includes('通信できませんでした'));
  check(auditCount('ivr:') === 1 && one('SELECT Disabled FROM Invitations WHERE Id = ?', directId).Disabled === 1, '通信断でも失効は1回だけ記録されている（結果不明）');
  await page.locator('#modal-submit').click(); const revNote = await noteText('新規登録だけを停止'); await closed();
  const rev = posted('revoke').slice(-3);
  check(rev.length === 3 && rev[0].body === rev[1].body && rev[1].body === rev[2].body && auditCount('ivr:') === 1, '再送は同じ操作番号・同じ内容で、二重に記録されない');
  const inv = one('SELECT * FROM Invitations WHERE Id = ?', directId);
  check(inv.Disabled === 1 && inv.RevokedBy === ME && inv.RevocationReason === '合成の失効理由' && inv.RevokedAt > 0 && inv.ProtectedToken === '' && inv.TokenHash === before.hash, '失効：理由・操作者・日時を記録し、暗号化トークンは消し、ハッシュは残す');
  check(revNote.includes('新規登録だけを停止し、登録済みのユーザーには影響しません') && await row(directId).locator('[data-emergency-revoke]').isDisabled() && (await row(directId).textContent()).includes('無効') && (await row(directId).textContent()).includes('合成の失効理由'), '台帳に失効（無効・理由）が反映され、再失効の操作はできない');
  const afterFp = fingerprint(); if (afterFp !== before.fp) console.error('診断: 緊急失効の前後で変わった表 = ' + changedTables(before.tables, perTable()));
  check(afterFp === before.fp && JSON.stringify(all('SELECT Id, SecurityStamp, IsAdmin FROM AspNetUsers ORDER BY Id')) === JSON.stringify(before.users), '緊急失効で変わるのは招待と監査だけ（利用者・SecurityStamp・失効済みセッション・認証情報など他のテーブルは不変）');
  const sess = await rawGet('/api/auth/session');
  await page.reload(); await page.waitForSelector('.invitation-admin-ledger');
  check(sess.status === 200 && sess.json?.id === ME && sess.json?.isAdmin === true && await page.locator('.invitation-admin-ledger').count() === 1 && await page.locator('#login-form').count() === 0, '失効後も既存ユーザーのセッションは有効（ログイン状態のまま画面を使える）');
  const gone = await rawGet('/api/ui/administration/invitations/' + directId + '/link');
  check(gone.status === 409 && !JSON.stringify(gone.json).includes(token), '失効したリンクは表示できない（409。本物のサーバー応答）');
  check(await row(directId).locator('[data-invitation-show]').count() === 0, '失効したリンクに「リンクを表示」は出ない');
  // 既に失効（実際の409 alreadyRevoked）：開いている間に別の管理者が失効した
  await row(appr.Id).locator('[data-emergency-revoke]').click(); await page.waitForSelector('[name=RevocationReason]');
  const pre = await rawPost('/api/ui/administration/invitations/' + appr.Id + '/revoke', { operationId: crypto.randomUUID(), reason: '先の失効' });
  check(pre.status === 200, '（検査の用意）別の管理者の失効として先に失効する');
  await page.locator('[name=RevocationReason]').fill('後からの失効'); const arAudit = auditCount('ivr:'); await page.locator('#modal-submit').click();
  const arNote = await noteText('すでに失効しています'); await closed();
  check(arNote.includes('すでに失効しています') && one('SELECT RevocationReason FROM Invitations WHERE Id = ?', appr.Id).RevocationReason === '先の失効' && auditCount('ivr:') === arAudit, '409 alreadyRevoked：先の失効（理由）を守り、最新を再取得して案内する');
  // 実際の422：復号できない記録（検査用の状態操作）
  await budgetDirect(1); realDirect.push(Date.now());
  const d2 = await rawPost('/api/ui/administration/invitations/direct', { operationId: crypto.randomUUID(), purpose: '復号不能の検査', count: 1, days: 1 });
  check(d2.status === 200, '（検査の用意）復号できない記録にする直接発行');
  run("UPDATE Invitations SET ProtectedToken = 'garbage' WHERE Id = ?", d2.json.invitation.id);
  await page.reload(); await page.waitForSelector('.invitation-admin-ledger');
  await row(d2.json.invitation.id).locator('[data-invitation-show]').click(); await page.waitForSelector('.invitation-link-error');
  check((await page.locator('.invitation-link-error').first().textContent()).includes('取り出せないため表示できません') && await page.locator('#invitation-link').count() === 0, '本物の422：固定文言でリンクは出さない');
  // 旧記録は表示の入口が無い
  check(await row('active').locator('[data-invitation-show]').count() === 0, '旧記録（発行方式が不明）には「リンクを表示」を出さない');
  lap('台帳・失効');

  // ================= 秘密・操作番号・入力値の非残存 =================
  const ops = posts.map(p => JSON.parse(p.body).operationId);
  const rest = await page.evaluate(([o, t]) => { const a = document.documentElement.outerHTML + location.href + JSON.stringify(Object.entries(localStorage)) + JSON.stringify(Object.entries(sessionStorage)) + window.name; return { hit: o.some(x => a.includes(x)) || a.includes(t), ls: Object.keys(localStorage).filter(k => k !== 'sem.passkey-hint').length, ss: sessionStorage.length }; }, [ops, token]);
  check(!rest.hit && rest.ls === 0 && rest.ss === 0, '操作番号・トークンはDOM・URL・端末保存・window.nameに残らない（台帳に表示する保存済みの失効理由は除く）');
  check(logs.every(l => !ops.some(o => l.includes(o)) && !l.includes(token) && !/合成の目的|合成の失効理由|合成の拒否コメント|operationId/.test(l)), '操作番号・理由・トークンをconsoleへ出さない');
  const seen = (await page.evaluate(() => performance.getEntriesByType('resource').map(e => e.name))).join('\n');
  check(!seen.includes(token) && !seen.includes('合成の') && !ops.some(o => seen.includes(o)), '通信先のURLへ理由・操作番号・トークンを出さない（POST本文とパスのIDだけ）');
  check(await page.evaluate(() => (window.__csp || []).length === 0), '内容セキュリティポリシー違反なし');
  for (let n = 0; n < injected; n++) { const i = readLimits.findIndex(p => ADMIN_POST.test(p) || LINK.test(p)); if (i >= 0) readLimits.splice(i, 1); }
  console.log(`  （管理者の招待管理 書込みPOST ${posts.length}回（うち注入応答を含む）・リンクGET ${linkGets.length}回・一覧GET ${listGets.length}回・本物の直接発行 ${realDirect.length}回／直近1分）`);
 }
};
