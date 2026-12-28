'use strict';
const PO=Number(process.env.SEM_BROWSER_PORT_OFFSET||0); // 同じジョブで検査を並列に流すときのport移動量（既定0）
// 本人の招待画面（#/invitations/manage）の書込み・リンク表示UIの実ブラウザー検査（WP23 PR⑤）。SEM_FOCUSED_INVITATION_WRITE=1 で product-authentication-browser.cjs から呼ぶ。
// 実製品ホストを合成DB・仮想認証器のログイン（実暗号）で操作する。実DB・実鍵・実メール・実機は使わない。
// 対象API：POST /api/ui/invitations/requests・GET /api/ui/invitations/{id}/link（PR①④）。管理者の許可・失効は、合成の管理者（検査用の同じ合成利用者）が製品APIを呼んで作る
// （管理者UIは invitation-admin-write-browser.cjs＝PR⑥が検査する。ここでは「許可済み・失効済みの記録」を実APIで用意するだけで、管理者UIの検査ではない）。検査専用の状態操作は合成DBへ node:sqlite だけで行う。
const crypto = require('node:crypto');
const ME = 'synthetic-user';
const UUID = /^[0-9a-f-]{36}$/;
const REQUESTS = /\/api\/ui\/invitations\/requests$/;
const LINK = /\/api\/ui\/invitations\/[^/]+\/link$/;
const LINK_URL = new RegExp('^https://localhost:'+(19876+PO)+'/#/register\\?invite=[A-Za-z0-9_-]{43}$');

module.exports = async function ({ page, context, base, check, database, errors, readLimits, appearanceReady }) {
 const startedAt = Date.now(), lap = label => console.log('  （' + label + ' ' + Math.round((Date.now() - startedAt) / 1000) + '秒）');
 console.log('招待の依頼送信・リンク表示UI: 検証・各エラー・結果不明の再送・二重作成なし・確認待ちの重複防止・リンクの表示／コピー／閉じる・秘密の非残存・無効リンクの固定文言（実製品ホスト・合成DB・仮想認証器）');
 page.setDefaultTimeout(15000);
 await page.setViewportSize({ width: 1440, height: 900 });
 await appearanceReady(page, 'light');
 const { DatabaseSync } = require('node:sqlite');
 const sql = new DatabaseSync(database);
 sql.exec('PRAGMA busy_timeout=5000');
 const run = (q, ...a) => sql.prepare(q).run(...a);
 const one = (q, ...a) => sql.prepare(q).get(...a);
 const sleep = ms => new Promise(r => setTimeout(r, ms));

 // ---- 記録（POSTの本文・リンク取得・一覧取得・画面のログ・読取の時刻） ----
 const posts = [], linkGets = [], listGets = [], logs = [], gets = [];
 page.on('console', m => logs.push(m.text()));
 context.on('request', r => {
  const u = new URL(r.url()); if (u.origin !== base) return;
  if (r.method() === 'POST' && REQUESTS.test(u.pathname)) posts.push(r.postData());
  if (r.method() === 'GET' && LINK.test(u.pathname)) linkGets.push(u.pathname + u.search);
  if (r.method() === 'GET' && u.pathname === '/api/ui/invitations') listGets.push(Date.now());
  if (r.method() === 'GET' && u.pathname.startsWith('/api/ui/')) gets.push(Date.now());
 });
 let tokenText = null;
 await page.route('**/api/auth/csrf', async route => { if (tokenText) return route.fulfill({ status: 200, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: tokenText }); const r = await route.fetch(); tokenText = await r.text(); await route.fulfill({ response: r, body: tokenText }); });
 const respond = (route, act) => route.fulfill({ status: act.status, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: JSON.stringify(act.body ?? {}) });
 const plan = [], lplan = []; // 依頼POST／リンクGETの注入（先頭から1回ずつ消費。空なら本物へ通す）
 await page.route('**/api/ui/invitations/requests', async route => {
  const act = plan.shift();
  if (!act || act === 'pass') return route.fallback();
  if (act === 'abort') return route.abort('failed');
  if (act === 'passThenAbort') { await route.fetch(); return route.abort('failed'); } // サーバーは作成したが応答が届かない
  return respond(route, act);
 });
 await page.route('**/api/ui/invitations/*/link', async route => { const act = lplan.shift(); if (!act || act === 'pass') return route.fallback(); return respond(route, act); });
 // 注入した429（依頼POST・リンクGET各1回）は、検査の最後に件数分だけ読取429の記録から外す（本物の429は残して失敗にする）。
 let injected = 0; const dropInjected429 = () => { injected++; };

 // ---- 合成データ（検査専用の状態操作。製品コードへ検査用経路を足さない） ----
 run("UPDATE InvitationRequests SET Status = 'Rejected' WHERE UserId = ? AND Status = 'Pending'", ME); // 合成の確認待ちを片付け、送信できる状態から始める

 run('UPDATE InvitationRequests SET Created = Created - 400000000 WHERE UserId = ? AND Created > ?', ME, Math.floor(Date.now() / 1000) - 3600); // 合成の依頼の日時が未来でも、これから送る依頼が一覧の先頭に出る
 const requestRows = () => one('SELECT COUNT(*) AS n FROM InvitationRequests WHERE UserId = ?', ME).n;
 const audits = () => one("SELECT COUNT(*) AS n FROM Audits WHERE Id LIKE 'ivq:%'").n;
 // 管理者の許可・失効は、合成利用者を一時的に全体管理者にして製品APIを呼ぶだけ（画面の本人表示は元の権限のまま。管理者UIの検査ではない）。
 const wasAdmin = one('SELECT IsAdmin FROM AspNetUsers WHERE Id = ?', ME).IsAdmin;
 const apiPost = async (path, body) => { run('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?', ME); try { return await rawPost(path, body); } finally { run('UPDATE AspNetUsers SET IsAdmin = ? WHERE Id = ?', wasAdmin, ME); } };
 const rawPost = (path, body) => page.evaluate(async ([p, b]) => { const t = (await (await fetch('/api/auth/csrf')).json()).token; const r = await fetch(p, { method: 'POST', headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': t }, body: JSON.stringify(b) }); let j = null; try { j = await r.json(); } catch { j = null; } return { status: r.status, json: j }; }, [path, body]);
 const waitSent = async () => { await page.waitForSelector('#invitation-sent'); };
 const modalError = () => page.locator('#modal-error').textContent();
 const closed = () => page.waitForFunction(() => !document.querySelector('#dialog').open && document.querySelector('#dialog-body').children.length === 0);
 const visit = async () => { await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person'); await page.goto(base + '/#/invitations/manage'); await page.reload(); await page.waitForSelector('#request-invitation'); };
 const openForm = async () => { await page.locator('#request-invitation').click(); await page.waitForSelector('[name=InviteReason]'); };
 const submitEvent = () => page.locator('#modal-form').evaluate(f => f.dispatchEvent(new Event('submit', { bubbles: true, cancelable: true })));
 // 送信は5回/分（ユーザー別）。本物へ届く送信だけを数え、足りなければ次の分まで待つ。
 const realPosts = [];
 const budget = async (n = 1) => { for (;;) { const now = Date.now(); while (realPosts.length && now - realPosts[0] > 61000) realPosts.shift(); if (realPosts.length + n <= 4) return; await sleep(1000); } };
 const real = (n = 1) => { for (let i = 0; i < n; i++) realPosts.push(Date.now()); };

 await context.addInitScript(() => { window.__csp = []; document.addEventListener('securitypolicyviolation', e => window.__csp.push(e.violatedDirective + ' ' + e.blockedURI)); });
 await visit();
 const before = { rows: requestRows(), audits: audits() };

 // ---- 入力の検査（送信しない） ----
 await openForm();
 check(await page.locator('#modal-submit').isEnabled() && (await page.locator('#modal-submit').textContent()) === 'リクエストを送信', '確認待ちが無ければ「リクエストを送信」を押せる（未接続表示ではない）');
 { const body = await page.locator('#dialog-body').textContent(); check(!body.includes('未接続') && body.includes('管理者へ通知します（受信箱のほか、各管理者の通知設定に応じてPush・メールでも届きます。既読・到達は確認しません）'), '古い「未接続」案内を出さず、通知は受信箱と管理者の通知設定（Push・メール）で届くと案内する'); }
 await page.locator('[name=InviteReason]').fill('   ');
 await submitEvent(); check((await modalError()).includes('リクエスト理由を入力してください') && posts.length === 0, '空白だけの理由は送信しない（固定文言）');
 await page.locator('[name=InviteReason]').fill('合成の理由\u0000');
 await submitEvent(); check((await modalError()).includes('リクエスト理由') && posts.length === 0, '制御文字を含む理由は送信しない');
 await page.locator('[name=InviteReason]').fill('合成の理由');
 await page.locator('[name=InviteCount]').fill('6'); await submitEvent(); check((await modalError()).includes('招待人数は1〜5') && posts.length === 0, '人数6は送信しない');
 await page.locator('[name=InviteCount]').fill('0'); await submitEvent(); check((await modalError()).includes('招待人数は1〜5') && posts.length === 0, '人数0は送信しない');
 await page.locator('[name=InviteCount]').fill('2');
 await page.locator('[name=InviteDays]').fill('8'); await submitEvent(); check((await modalError()).includes('有効期間は1〜7') && posts.length === 0, '日数8は送信しない');
 await page.locator('[name=InviteDays]').fill('1.5'); await submitEvent(); check((await modalError()).includes('有効期間は1〜7') && posts.length === 0, '小数の日数は送信しない');
 await page.locator('[name=InviteDays]').fill('3');
 lap('入力検査');

 // ---- サーバーの各エラー（固定文言・入力は保持・再送可）→ 結果不明の再送 → 二重作成なし ----
 plan.push({ status: 400, body: { code: 'reason' } }, { status: 400, body: { code: 'count' } }, { status: 400, body: { code: 'days' } }, { status: 400, body: { code: 'zzz' } }, { status: 429, body: { error: 'rate' } }, { status: 403, body: { error: 'forbidden' } }, { status: 409, body: { code: 'operationId' } });
 const sendOnce = async () => { await page.locator('#modal-submit').click(); await page.waitForFunction(() => !document.querySelector('#modal-submit').disabled && document.querySelector('#modal-error').textContent !== ''); };
 for (const [needle, label] of [['リクエスト理由を入力してください', '400 reason'], ['招待人数は1〜5', '400 count'], ['有効期間は1〜7', '400 days'], ['入力内容を確認してください', '400 未知コード'], ['操作が多すぎます', '429'], ['このログイン状態では使用できません', '403'], ['別の内容で使用済み', '409 operationId']]) {
  await sendOnce();
  if (label === '429') dropInjected429();
  check((await modalError()).includes(needle) && (await page.locator('[name=InviteReason]').inputValue()) === '合成の理由' && await page.locator('#dialog').evaluate(d => d.open) && await page.locator('[name=InviteReason]').evaluate(e => !e.readOnly), label + '：固定文言・入力は保持・再送できる');
 }
 const ids = posts.map(b => JSON.parse(b).operationId);
 check(posts.length === 7 && posts.every(b => Object.keys(JSON.parse(b)).join() === 'operationId,reason,count,days' && UUID.test(JSON.parse(b).operationId)) && new Set(ids).size === 7, '送信本文は固定の4項目・操作番号はGUID（拒否された送信ごとに新しく作る）');
 check(requestRows() === before.rows && audits() === before.audits, '拒否された送信では依頼も監査も作られない');
 plan.push({ status: 500, body: { error: 'x' } }, 'passThenAbort', 'pass');
 await page.locator('#modal-submit').click(); await page.waitForFunction(() => document.querySelector('#modal-submit').textContent === '送信結果を確認する');
 check((await modalError()).includes('サーバーで問題が発生しました') && (await modalError()).includes('二重には作成されません') && await page.locator('[name=InviteReason]').evaluate(e => e.readOnly) && await page.locator('[name=InviteCount]').evaluate(e => e.readOnly) && await page.locator('#modal-submit').isEnabled(), '500は結果不明：入力を固定して「送信結果を確認する」へ');
 await budget(2);
 real(); await page.locator('#modal-submit').click(); await page.waitForFunction(() => document.querySelector('#modal-error').textContent.includes('通信できませんでした'));
 check(requestRows() === before.rows + 1 && audits() === before.audits + 1, '通信断でもサーバーには1件だけ作成されている（結果不明）');
 check(posts.length === 9 && posts[7] === posts[8] && JSON.parse(posts[8]).operationId === JSON.parse(posts[7]).operationId, '結果不明の再送は同じ操作番号・同じ内容');
 real(); await page.locator('#modal-submit').click(); await waitSent(); await closed();
 check(posts.length === 10 && posts[9] === posts[8] && requestRows() === before.rows + 1 && audits() === before.audits + 1, '再送しても二重に作成されない（同じ操作番号は既存を返す）');
 const row = one('SELECT * FROM InvitationRequests WHERE UserId = ? AND Status = ? ORDER BY Created DESC', ME, 'Pending');
 check(row && row.Reason === '合成の理由' && row.Count === 2 && row.Days === 3, '保存された依頼は入力どおり（理由・人数・日数）');
 check((await page.locator('#invitation-sent').textContent()).includes('管理者の確認をお待ちください') && await page.locator(`[data-invitation-request="${row.Id}"]`).count() === 1 && (await page.locator(`[data-invitation-request="${row.Id}"]`).textContent()).includes('確認待ち'), '成功後に一覧を再取得して確認待ちとして表示する');
 lap('送信・再送');

 // ---- 確認待ちの重複防止（クライアント）と、サーバーの pendingExists ----
 await openForm();
 check(await page.locator('#modal-submit').isDisabled() && await page.locator('#invitation-pending-note').count() === 1, '確認待ちがあれば送信を無効にして理由を示す');
 const n0 = posts.length; await submitEvent(); check(posts.length === n0, '確認待ちの間はsubmitを発火しても送信しない');
 await page.keyboard.press('Escape'); await closed();
 // 一覧の応答だけ「確認待ちなし」に差し替え、本物のサーバーの409 pendingExists を画面で確認する。
 await page.route('**/api/ui/invitations', async route => { const r = await route.fetch(); const j = await r.json(); j.requests.forEach(x => { if (x.status === 'Pending') x.status = 'Rejected'; }); await route.fulfill({ response: r, json: j }); }, { times: 1 });
 await openForm(); check(await page.locator('#modal-submit').isEnabled(), '（一覧の応答を差し替えたとき）送信は有効');
 await page.locator('[name=InviteReason]').fill('二重の依頼');
 await budget(); real(); await page.locator('#modal-submit').click(); await page.waitForFunction(() => document.querySelector('#modal-error').textContent.includes('確認待ちのリクエストがあります'));
 check(await page.locator('#modal-submit').isDisabled() && requestRows() === before.rows + 1 && await page.locator('#dialog').evaluate(d => d.open), '409 pendingExists：固定文言・再送不可・依頼は増えない');
 await page.keyboard.press('Escape'); await closed();
 lap('重複防止');

 // ---- 許可済みリンクの表示（管理者の許可は合成の管理者として製品APIで作る。管理者UIはPR⑥） ----
 const approve = async id => { const r = await apiPost('/api/ui/administration/invitations/requests/' + id + '/decision', { operationId: crypto.randomUUID(), decision: 'Approved', comment: '' }); check(r.status === 200 && r.json?.invitation?.id, '（検査の用意）合成の管理者が依頼を許可して招待を作る'); return r.json.invitation.id; };
 const inviteId = await approve(row.Id);
 await visit();
 const card = () => page.locator(`[data-invitation-record="${inviteId}"]`);
 check(await card().count() === 1 && await card().locator('[data-invitation-show]').count() === 1 && !(await card().textContent()).includes('未接続'), '有効なリンクに「リンクを表示」があり、未接続とは表示しない');
 check(linkGets.length === 0 && await page.locator('.invitation-link-panel').count() === 0, '画面を開いただけではリンクを取得しない（クリック時のみ）');
 const tail = linkGets.length;
 await card().locator('[data-invitation-show]').click(); await page.waitForSelector('#invitation-link');
 const url = await page.locator('#invitation-link').inputValue();
 const token = url.split('invite=')[1];
 check(LINK_URL.test(url) && linkGets.length === tail + 1 && linkGets[tail] === '/api/ui/invitations/' + inviteId + '/link', 'クリック時に1回だけ取得し、リンクは origin + /#/register?invite= + トークンで組み立てる（クエリなしのGET）');
 check(await page.locator('#invitation-link').evaluate(e => e.readOnly && e.getAttribute('value') === null) && await page.locator('.issued-invitation-links a').count() === 0, 'リンクは読取専用の入力欄のvalueプロパティだけ（DOM属性・アンカーへ出さない）');
 const leak = async () => page.evaluate(t => ({ dom: document.documentElement.outerHTML.includes(t) || document.body.innerText.includes(t), rest: location.href.includes(t) || JSON.stringify(Object.entries(localStorage)).includes(t) || JSON.stringify(Object.entries(sessionStorage)).includes(t) || document.cookie.includes(t) || window.name.includes(t) || performance.getEntriesByType('resource').some(e => e.name.includes(t)), ls: Object.keys(localStorage).filter(k => k !== 'sem.passkey-hint').length, ss: sessionStorage.length }), token);
 let lk = await leak();
 check(!lk.dom && !lk.rest && lk.ls === 0 && lk.ss === 0, '表示中もトークンはDOM属性・本文・URL・localStorage・sessionStorage・Cookieに無い');
 check(logs.every(l => !l.includes(token) && !l.includes(url)), 'トークンとリンクをconsoleへ出さない');
 // コピー
 await context.grantPermissions(['clipboard-read', 'clipboard-write'], { origin: base });
 await page.locator('.invitation-link-panel button', { hasText: 'コピー' }).click(); await page.waitForFunction(() => document.querySelector('#invitation-link-status').textContent !== '');
 check((await page.locator('#invitation-link-status').textContent()) === 'コピーしました。' && await page.evaluate(() => navigator.clipboard.readText()) === url, 'コピーで同じリンクがクリップボードへ入る（成功表示は実際にコピーできたときだけ）');
 await page.evaluate(() => navigator.clipboard.writeText(''));
 // クリップボードAPIが無い環境：選択して手動コピーを案内する（成功と偽らない）。
 await page.evaluate(() => { Object.defineProperty(navigator, 'clipboard', { value: undefined, configurable: true }); document.execCommand = () => false; });
 await page.locator('.invitation-link-panel button', { hasText: 'コピー' }).click(); await page.waitForFunction(() => document.querySelector('#invitation-link-status').textContent !== '');
 check((await page.locator('#invitation-link-status').textContent()).includes('手動でコピー') && await page.locator('#invitation-link').evaluate(e => e.selectionStart === 0 && e.selectionEnd === e.value.length), 'コピーできない環境では選択して手動コピーを案内する（コピーしたと表示しない）');
 await page.reload(); await page.waitForSelector('#request-invitation');
 check(await page.locator('#invitation-link').count() === 0 && linkGets.length === tail + 1, '再読込でリンクの表示は消え、自動では取得し直さない');
 // 閉じると消える・画面を離れると消える
 await card().locator('[data-invitation-show]').click(); await page.waitForSelector('#invitation-link');
 check(linkGets.length === tail + 2, '表示のたびに取得（クリックごとに1回）');
 await page.locator('.invitation-link-panel button', { hasText: '閉じる' }).click();
 lk = await leak();
 check(await page.locator('.invitation-link-panel').count() === 0 && !lk.dom && !lk.rest && await page.evaluate(() => document.activeElement?.hasAttribute('data-invitation-show')), '閉じるとDOMから消え、フォーカスは「リンクを表示」へ戻る');
 await card().locator('[data-invitation-show]').click(); await page.waitForSelector('#invitation-link');
 await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person'); await page.goto(base + '/#/invitations/manage'); await page.waitForSelector('#request-invitation');
 check(await page.locator('.invitation-link-panel').count() === 0 && !(await leak()).dom, '他の画面へ移ると表示は破棄され、戻っても現れない');
 // 表示中は自動再取得（フォーカスが入力欄にある間）でパネルが消えない
 await card().locator('[data-invitation-show]').click(); await page.waitForSelector('#invitation-link');
 const gets0 = listGets.length; await page.waitForTimeout(9000);
 check(await page.locator('#invitation-link').count() === 1 && listGets.length - gets0 === 0, '表示中は一覧の自動再取得の回数を増やさず、操作中のパネルを消さない');
 await page.locator('.invitation-link-panel button', { hasText: '閉じる' }).click();
 lap('リンク表示・コピー');

 // ---- 使えないリンク・失敗の固定文言（トークンは表示しない） ----
 const showError = async (act, needle, label) => {
  lplan.push(act);
  await card().locator('[data-invitation-show]').click(); await page.waitForSelector('.invitation-link-error');
  if (act.status === 429) dropInjected429();
  check((await page.locator('.invitation-link-error').first().textContent()).includes(needle) && await page.locator('#invitation-link').count() === 0 && !(await leak()).dom, label);
  await page.waitForSelector('[data-invitation-show]');
 };
 await showError({ status: 409, body: { code: 'invitationNotUsable' } }, 'このリンクは使えません', '409：「このリンクは使えません」・リンクは出さない');
 await visit();
 await showError({ status: 404, body: { code: 'notFound' } }, 'このリンクは見つかりません', '404：固定文言');
 await visit();
 await showError({ status: 422, body: { code: 'undecryptable' } }, '取り出せないため表示できません', '422：固定文言');
 await visit();
 await showError({ status: 429, body: { error: 'rate' } }, '操作が多すぎます', '429：固定文言');
 await visit();
 await showError({ status: 500, body: { error: 'x' } }, 'リンクを表示できませんでした', '500：固定文言');
 await visit();
 await showError({ status: 200, body: { token: '<img src=x onerror=alert(1)>' } }, 'リンクを表示できませんでした', '形式違いの200（トークンの形式でない）は表示しない');
 await showError({ status: 200, body: { token: 'AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA', extra: 1 } }, 'リンクを表示できませんでした', '余分な項目のある200は表示しない');
 // 本物の失効：管理者の緊急失効（製品API）の後に、古い画面から「リンクを表示」を押す。
 const rv = await apiPost('/api/ui/administration/invitations/' + inviteId + '/revoke', { operationId: crypto.randomUUID(), reason: '合成の失効' });
 check(rv.status === 200, '（検査の用意）合成の管理者が招待を緊急失効する');
 await card().locator('[data-invitation-show]').click(); await page.waitForSelector('.invitation-link-error');
 check((await page.locator('.invitation-link-error').first().textContent()).includes('このリンクは使えません') && await page.locator('#invitation-link').count() === 0, '失効後の本物の409：固定文言でリンクは出さない');
 await page.waitForFunction(id => !document.querySelector(`[data-invitation-record="${id}"] [data-invitation-show]`), inviteId);
 check((await card().textContent()).includes('失効したリンクです') && await card().locator('[data-invitation-show]').count() === 0, '一覧を取り直し、失効したリンクとして表示する');
 lap('無効リンク');

 // ---- 秘密・操作番号・入力値の非残存 ----
 const ops = posts.map(b => JSON.parse(b).operationId);
 const rest = await page.evaluate(([o, t]) => { const all = document.documentElement.outerHTML + location.href + JSON.stringify(Object.entries(localStorage)) + JSON.stringify(Object.entries(sessionStorage)) + window.name; return { hit: o.some(x => all.includes(x)) || all.includes(t) || all.includes('二重の依頼'), ls: Object.keys(localStorage).filter(k => k !== 'sem.passkey-hint').length, ss: sessionStorage.length }; }, [ops, token]);
 check(!rest.hit && rest.ls === 0 && rest.ss === 0, '操作番号・入力した理由・トークンはDOM・URL・端末保存・window.nameに残らない');
 check(logs.every(l => !ops.some(o => l.includes(o)) && !l.includes(token) && !/合成の理由|二重の依頼|operationId/.test(l)), '操作番号・理由・トークンをconsoleへ出さない');
 const seen = (await page.evaluate(() => performance.getEntriesByType('resource').map(e => e.name))).join('\n');
 check(!seen.includes(token) && !seen.includes('合成の理由') && !ops.some(o => seen.includes(o)), '通信先のURLへ理由・操作番号・トークンを出さない（POST本文とパスのIDだけ）');
 check(await page.evaluate(() => (window.__csp || []).length === 0), '内容セキュリティポリシー違反なし');
 for (let n = 0; n < injected; n++) { const i = readLimits.findIndex(p => REQUESTS.test(p) || LINK.test(p)); if (i >= 0) readLimits.splice(i, 1); }
 console.log(`  （招待の依頼送信・リンク表示 一覧GET ${listGets.length}回・リンクGET ${linkGets.length}回・本物の送信POST ${realPosts.length}回／直近1分）`);
};
