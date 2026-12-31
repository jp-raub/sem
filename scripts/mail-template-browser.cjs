'use strict';
// メール文面の編集画面（#/admin/mail-templates。T30 第4段）の実ブラウザー検査。SEM_FOCUSED_MAIL_TEMPLATES=1 で product-authentication-browser.cjs から呼ぶ。
// 実製品ホストを合成DB・仮想認証器のログイン（実暗号）で操作する。実DB・実鍵・実SMTP・実メール・実機は使わない（メールは1通も送らない）。検査専用の状態の確認は、合成DBへ node:sqlite だけで行う。
// 対象API：GET /api/ui/admin/mail-templates（一覧）・GET …/{kindId}・POST …/{kindId}（保存）・POST …/{kindId}/reset・POST …/common・POST …/common/reset（T30 ③-3）。プレビューAPIは無い（設計3.5は別PR）ので画面にも無い。
// 待ち条件の方針（過去にCIで落ちた2つの誤りを避ける）：
//  - 画面の再描画で入力が消える競合：画面を開いた直後は、一覧と編集欄が「読み込み済み」の印（#mt-list-user[data-state=ready]・#mt-editor[data-state=ready][data-kind=…]）になってから入力する。入力したら、入力欄の値が保たれていることを待ってから押す（fillHold）。
//  - 自分が送った操作のリクエスト数：全体の累計ではなく、操作の直前に取った基準値（mark）からの差で数える。画面の操作の前に補助の取得（CSRF・GET）が入っても数えない。
// 確認できること／できないことは docs/ui/IMPLEMENTATION-MAP.ja.md に記す（CI・実機・公開環境・人の受入は未確認）。
const ME = 'synthetic-user';
const LIST_PATH = '/api/ui/admin/mail-templates';
const ROUTE = /\/api\/ui\/admin\/mail-templates(?:\/.*)?$/;
const KIND = 'event.opening', KIND2 = 'event.start';
const UUID = /^[0-9a-f-]{36}$/;
// 合成の文面（検査のためだけの値）。DB・URL・console・端末保存に不要に残ってはならない。
const SUBJECT_1 = '【{{service_name}}】合成の開催通知：{{event_title}}';
const BODY_1 = '合成の本文です。\n{{event_title}}\n{{at_label}}{{at_when}}\n';
const SENTINEL = '合成メモ-MTSENTINEL';

async function body(args) {
 const { page, context, base, check: report, database, errors, readLimits, demoBase, appearanceReady } = args;
 // 修正事項にない画面部品（管理者向け通知の受け取り設定）は既定で非表示。機能の検査のためだけに表示する
 await context.addInitScript(() => { const f = () => { if (document.documentElement) document.documentElement.dataset.showUnlisted = ''; }; f(); document.addEventListener('DOMContentLoaded', f); });
 const verbose = process.env.SEM_MAIL_TEMPLATES_VERBOSE === '1';
 let last = Date.now();
 const check = (value, label) => { if (verbose) { const now = Date.now(); console.log('  ' + (value ? 'ok' : 'NG') + ' +' + Math.round((now - last) / 100) / 10 + 's: ' + label); last = now; } report(value, label); };
 const startedAt = Date.now(), lap = label => console.log('  （' + label + ' ' + Math.round((Date.now() - startedAt) / 1000) + '秒）');
 console.log('メール文面の編集画面: 入口・一覧・編集（件名・本文・プレースホルダ）・URL拒否の案内・確認つきの保存／既定へ戻す・版の競合（上書きしない）・結果不明の再送・形式違いの200・共通項目・非管理者・幅390／1440×明暗');
 page.setDefaultTimeout(15000);
 await page.setViewportSize({ width: 1440, height: 900 });
 const { DatabaseSync } = require('node:sqlite');
 const sql = new DatabaseSync(database);
 sql.exec('PRAGMA busy_timeout=5000');
 const run = (q, ...a) => sql.prepare(q).run(...a);
 const one = (q, ...a) => sql.prepare(q).get(...a);
 const all = (q, ...a) => sql.prepare(q).all(...a);
 const sleep = ms => new Promise(r => setTimeout(r, ms));
 const asAdmin = () => run('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?', ME);
 const asNormal = () => run('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?', ME);

 // ---- 記録（読取の時刻・書込みの本文・画面のログ） ----
 const logs = [], gets = [], posts = [], served = [], listGets = [];
 page.on('console', m => logs.push(m.text()));
 context.on('request', r => {
  const u = new URL(r.url()); if (u.origin !== base) return;
  if (r.method() === 'GET' && u.pathname.startsWith('/api/ui/')) gets.push(Date.now());
  if (r.method() === 'GET' && u.pathname.startsWith(LIST_PATH)) listGets.push(u.pathname);
  if (r.method() === 'POST' && u.pathname.startsWith(LIST_PATH)) posts.push({ path: u.pathname, body: r.postData() });
 });
 await context.addInitScript(() => { window.__csp = []; document.addEventListener('securitypolicyviolation', e => window.__csp.push(e.violatedDirective + ' ' + e.blockedURI)); });
 // 共通の流量制限（CSRF取得もIP別に数える）を避けるため、取得済みのCSRFトークン（同じCookie・同じ利用者で有効）を再利用する。
 let tokenText = null;
 await page.route('**/api/auth/csrf', async route => { if (tokenText) return route.fulfill({ status: 200, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: tokenText }); const r = await route.fetch(); tokenText = await r.text(); await route.fulfill({ response: r, body: tokenText }); });
 // 書込みPOSTの注入（先頭から1回ずつ消費。空なら本物へ通す）。served＝実サーバーへ届いたPOSTの時刻（利用者別10回／分の計算用）。
 const plan = [];
 await page.route(ROUTE, async route => {
  if (route.request().method() !== 'POST') return route.fallback();
  const act = plan.shift();
  if (!act || act === 'pass') { served.push(Date.now()); return route.fallback(); }
  if (act === 'abort') return route.abort('failed');
  if (act === 'passThenAbort') { served.push(Date.now()); await route.fetch(); return route.abort('failed'); } // サーバーは保存したが応答が届かない
  return route.fulfill({ status: act.status, contentType: typeof act.body === 'string' ? 'text/plain' : 'application/json', headers: { 'cache-control': 'no-store' }, body: typeof act.body === 'string' ? act.body : JSON.stringify(act.body ?? { error: 'x' }) });
 });
 // 明示の窓待ち（429を避けるための意図した待ち）。書込み：利用者別10回／分。
 const budget = async (n = 1) => { for (;;) { const now = Date.now(), recent = served.filter(t => now - t < 61000); if (recent.length + n <= 8) return; await sleep(Math.max(500, 61000 - (now - Math.min(...recent)) + 200)); } };
 const readBudget = async (n = 20) => { for (;;) { const now = Date.now(), recent = gets.filter(t => now - t < 61000); if (recent.length + n <= 150) return; await sleep(Math.max(500, 61000 - (now - Math.min(...recent)) + 200)); } };

 // ---- 補助 ----
 const mark = () => posts.length; // 基準値。自分の操作で増えた分は mark からの差で数える
 const since = m => posts.slice(m);
 const sent = m => since(m).map(p => ({ path: p.path, body: JSON.parse(p.body) }));
 const row = id => one('SELECT KindId, SubjectTemplate, BodyTemplate, Version FROM MailTemplates WHERE KindId = ?', id) ?? null;
 const common = () => one('SELECT ServiceName, Signature, Version FROM MailTemplateSettings WHERE Id = 1') ?? null;
 const audits = () => all("SELECT Action FROM Audits WHERE Id LIKE 'mtp:%' ORDER BY rowid").map(a => a.Action);
 const text = sel => page.locator(sel).innerText();
 const content = sel => page.locator(sel).textContent();
 // 画面を開く。一覧が読み込み済みになるまで待つ（開いた直後の再描画で入力が消えないように）。
 const visit = async () => {
  await readBudget(20);
  await page.goto(base + '/#/admin/mail-templates');
  await page.reload();
  await page.waitForSelector('#mail-templates');
  await page.waitForSelector('#mt-list-user[data-state=ready]');
  await page.waitForFunction(() => document.querySelector('#mail-templates')?.dataset.busy === 'false');
 };
 const openKind = async id => {
  await page.locator(`.mt-list button[data-kind="${id}"]`).click();
  await page.waitForFunction(k => { const e = document.querySelector('#mt-editor'); return e?.dataset.state === 'ready' && e.dataset.kind === k && !!document.querySelector('#mt-subject') && document.querySelector('#mail-templates').dataset.busy === 'false'; }, id);
 };
 // 入力して、値が保たれていることを待つ（再描画で消える競合を避ける）。
 const fillHold = async (sel, value) => {
  await page.locator(sel).fill(value);
  await page.waitForFunction(([s, v]) => document.querySelector(s)?.value === v, [sel, value]);
 };
 const waitStatus = (kind, fragment) => page.waitForFunction(([k, f]) => { const p = document.querySelector('#mt-status'); return !!p && !p.hidden && p.dataset.state === k && p.textContent.includes(f) && document.querySelector('#mail-templates').dataset.busy === 'false'; }, [kind, fragment]);
 const statusNow = () => page.locator('#mt-status').evaluate(p => p.hidden ? '' : p.textContent).catch(() => '');
 const askOpen = async button => { await page.locator(button).click(); await page.waitForSelector('#mt-confirm:not([hidden])'); };
 const confirmOk = () => page.locator('#mt-confirm-ok').click();
 const confirmCancel = async () => { await page.locator('#mt-confirm-cancel').click(); await page.waitForSelector('#mt-confirm', { state: 'hidden' }); };
 const apiGet = path => page.evaluate(async p => { const r = await fetch(p, { credentials: 'same-origin' }); return { status: r.status, json: await r.json().catch(() => null) }; }, path);
 const apiPost = (path, data) => page.evaluate(async ([p, b]) => { const t = (await (await fetch('/api/auth/csrf')).json()).token; const r = await fetch(p, { method: 'POST', credentials: 'same-origin', headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': t }, body: JSON.stringify(b) }); return { status: r.status, json: await r.json().catch(() => null) }; }, [path, data]);
 const fits = () => page.evaluate(() => { const b = document.querySelector('#mt-body'), s = document.querySelector('#mt-subject'), r = b?.getBoundingClientRect(), q = s?.getBoundingClientRect(); return { page: document.documentElement.scrollWidth <= innerWidth + 1, body: !r || (r.left >= 0 && r.right <= innerWidth + 1), subject: !q || (q.left >= 0 && q.right <= innerWidth + 1), table: (() => { const w = document.querySelector('.mt-list .table-wrap'); return !w || w.getBoundingClientRect().right <= innerWidth + 1; })() }; });
 const opIds = ms => ms.map(m => m.body.operationId);

 // ---- demo：製品APIも新JSも持たない ----
 {
  const demo = await context.request.get(demoBase + '/assets/mail-template-view.js');
  const api = await context.request.get(demoBase + LIST_PATH);
  check(demo.status() === 404 && [404, 405].includes(api.status()), 'demo配置では新JSを配らず、メール文面のAPIも存在しない');
  lap('demo');
 }

 // ---- 1 非管理者：入口もフォームも出ず、APIは403 ----
 asNormal();
 {
  await readBudget(20);
  await page.goto(base + '/#/'); await page.reload(); await page.waitForSelector('#signed-in-person');
  check(await page.locator('#header-drawer a[href="#/admin/mail-templates"]').count() === 0, '非管理者のメニューにメール文面の項を出さない');
  const g0 = listGets.length;
  await page.goto(base + '/#/admin/mail-templates'); await page.reload();
  await page.waitForSelector('#app [role=alert]');
  check((await text('#app [role=alert]')).includes('全体管理者の権限が必要です') && await page.locator('.mt-list,#mt-editor,#mt-subject,#mt-common-name').count() === 0, '非管理者には権限の案内だけで、一覧・フォームを出さない');
  check(listGets.length === g0, '非管理者の画面はメール文面のAPIを呼ばない');
  check((await apiGet(LIST_PATH)).status === 403 && (await apiGet(LIST_PATH + '/' + KIND)).status === 403, '非管理者がAPIを直接呼んでも403');
 }
 asAdmin();
 lap('非管理者');

 // ---- 2 入口と一覧（管理者） ----
 await readBudget(20);
 await page.goto(base + '/#/'); await page.reload(); await page.waitForSelector('#signed-in-person');
 {
  await page.goto(base + '/#/admin/notifications'); await page.waitForSelector('#header-drawer a.menu-l3', { state: 'attached' });
  const labels = await page.locator('#header-drawer a.menu-l3').allTextContents();
  check(labels.indexOf('ユーザー向け通知内容') === labels.indexOf('メールの送信サーバー') + 1 && labels.filter(t => t === 'ユーザー向け通知内容').length === 1, '通知設定のページを開くと、メニューの「メールの送信サーバー」の直後へ「ユーザー向け通知内容」が1つ出る');
  if (await page.locator('#header-drawer').isHidden()) await page.locator('#menu').click(); await page.locator('#header-drawer a.menu-l3', { hasText: 'ユーザー向け通知内容' }).click();
  await page.waitForSelector('#mt-list-user[data-state=ready]');
  check(await page.evaluate(() => location.hash === '#/admin/notifications?f=user-messages' && document.querySelector('#header-drawer').hidden), '項のクリックでメール文面の枠へ移りメニューが閉じる');
  const vis = () => page.evaluate(() => ['#mt-section-user', '#mt-section-admin', '#mt-common-panel', '#admin-notifications'].map(s => { const e = document.querySelector(s); return e && !e.hidden && getComputedStyle(e).display !== 'none' ? 1 : 0; }).join(''));
  check(await vis() === '1000', 'ユーザー向け通知内容のページには、ユーザー向けの表だけを出す');
  for (const [f, want] of [['admin-messages', '0101'], ['signature', '0010']]) {
   await page.goto(base + '/#/admin/notifications?f=' + f); await page.waitForFunction(w => document.querySelector('#mail-templates') && [...document.querySelectorAll('#mt-section-user,#mt-section-admin,#mt-common-panel,#admin-notifications')].length >= 3, want);
   await page.waitForFunction(f => location.hash.endsWith('?f=' + f) && document.querySelector('#mt-list-user[data-state=ready]'), f);
   check(await vis() === want, '?f=' + f + ' では、その区画だけを出す');
  }
  await page.goto(base + '/#/admin/notifications?f=user-messages'); await page.waitForSelector('#mt-list-user[data-state=ready]');
 }
 await visit();
 {
  const api = await apiGet(LIST_PATH);
  check(api.status === 200 && api.json.items.length === 31, '合成DBの一覧APIは31種を返す');
  const rows = await page.locator('.mt-list tbody tr').count();
  check(rows === 31 && (await page.locator('.mt-list tbody tr').evaluateAll(trs => trs.every(r => r.dataset.customized === 'false'))), '一覧は31種で、未編集の種類はすべて未編集として扱う');
  const labels = await page.locator('.mt-list tbody th').allTextContents();
  check(JSON.stringify([...labels].sort()) === JSON.stringify(api.json.items.map(i => i.label).sort()) && labels.includes('開催通知') && labels.includes('演奏登録の受付'), '種類名はAPIの日本語名どおり');
  const heads = await page.locator('.mt-list thead').evaluateAll(hs => hs.map(h => [...h.querySelectorAll('th')].map(t => t.textContent).join('/')));
  check(heads.length === 2 && heads.every(h => h === '種類名/送信されるタイミング') && await page.locator('#mt-section-user h2').textContent() === 'ユーザー向け通知内容' && await page.locator('#mt-section-admin h2').textContent() === '管理者向け通知内容', '表は「種類名」「送信されるタイミング」だけで、ユーザー向け・管理者向けに分かれる');
  const adminKinds = api.json.items.filter(i => i.audience === 'admin').map(i => i.label);
  check(adminKinds.length >= 3 && JSON.stringify(await page.locator('#mt-list-admin tbody th').allTextContents()) === JSON.stringify(adminKinds) && (await page.locator('.mt-list tbody td').allTextContents()).every(t => t.length > 0), '管理者向けの表は管理者向けの種類だけで、送信されるタイミングが全行にある');
  check(await page.locator('#mt-common-name').inputValue() === 'SEM' && await page.locator('#mt-common-signature').inputValue() === '', '共通項目の初期値はサービス名「SEM」・署名なし');
  const intro = await text('#mail-templates .preview-notice');
  check(intro.includes('プレビューは未対応') && intro.includes('確認のあとに反映') && !/テスト送信|プレビューを表示/.test(await content('#mail-templates')), '説明にプレビュー未対応と確認のあとに反映を示し、プレビュー・テスト送信の入口を出さない');
  check(await page.locator('#mt-editor').getAttribute('data-state') === 'none' && await page.locator('#mt-save,#mt-reset').count() === 0, '種類を選ぶまで編集欄は出ない');
  check(await page.evaluate(() => ['#mt-common-name', '#mt-common-signature'].every(s => document.querySelector(s).labels.length === 1)), '共通項目の入力欄にラベルが結び付いている');
  lap('入口・一覧');
 }

 // ---- 3 種類を開く：件名・本文・プレースホルダ・固定の一文・URLの案内 ----
 {
  const g0 = listGets.length;
  await openKind(KIND);
  const kindGets = listGets.length - g0; // 画面が送ったGETだけ（この後の apiGet は数えない）
  const api = (await apiGet(LIST_PATH + '/' + KIND)).json;
  check(await content('#mt-editor-heading') === '「開催通知」の文面' && await page.locator('#mt-kind-state').textContent() === '既定の文面', '開催通知を開くと見出しと「既定の文面」を示す');
  check(await page.locator('#mt-subject').evaluate(e => e.value) === api.defaultSubject && await page.locator('#mt-body').evaluate(e => e.value) === api.defaultBody, '未編集の種類は、入力欄に既定の件名・本文が入る');
  check(await content('#mt-trailer') === api.fixedTrailer && api.fixedTrailer.length > 0, '末尾に自動で付く安全の文は、編集欄ではなく表示だけ（APIの固定文と同じ）');
  const names = await page.locator('#mt-placeholders li').evaluateAll(lis => lis.map(l => l.dataset.placeholder));
  check(JSON.stringify(names) === JSON.stringify(api.items.map(i => i.name)) && (await text('#mt-placeholders [data-placeholder="at_when"]')).includes('必須') && (await text('#mt-placeholders [data-placeholder="event_title"]')).includes('件名・本文で使えます'), 'プレースホルダの一覧に、名前・日本語の説明・必須／任意・件名で使えるかを示す');
  check((await page.locator('#mt-placeholders [data-placeholder="at_when"] button').getAttribute('data-token')) === '{{at_when}}' && !(await text('#mt-placeholders')).includes('{{'), '差し込める項目は、{{名前}}ではなく意味（項目名）で示す');
  const note = await text('#mt-url-note');
  check(note.includes('URL') && note.includes('乗っ取られた') && note.includes('書けません'), '入力欄の近くに、URLが書けない旨とその理由を常に示す');
  check(await page.evaluate(() => ['#mt-subject', '#mt-body'].every(s => { const e = document.querySelector(s); return e.getAttribute('aria-labelledby') && document.getElementById(e.getAttribute('aria-labelledby')) && e.getAttribute('aria-describedby').includes('mt-url-note') && e.getAttribute('aria-describedby').includes('mt-field-error'); })), '件名・本文にラベルがあり、URLの案内とエラー欄が aria-describedby で結び付いている');
  check((await text('#mt-subject-count')).includes('/ ' + api.limits.subject + '字') && (await text('#mt-body-count')).includes('/ ' + api.limits.body + '字'), '残り文字数の目安（上限）を示す');
  check(await page.locator('#mt-reset').isDisabled() && (await text('#mt-dirty')) === '変更はありません', '未編集のときは「既定に戻す」を押せず、変更なしと示す');
  check(kindGets === 1, '種類を開くGETは1回だけ');
  // クリックでカーソル位置へ差し込み、意味の表示が出る
  await page.locator('#mt-body').fill('A');
  await page.locator('#mt-body').focus(); await page.keyboard.press('End');
  await page.locator('#mt-placeholders [data-placeholder="at_when"] button').click();
  await page.waitForFunction(() => document.querySelector('#mt-body').value === 'A{{at_when}}' && document.querySelector('#mt-body .mt-tok[data-name=at_when]')?.textContent.length > 0);
  check(true, '項目をクリックすると本文のカーソル位置へ差し込み、入力欄の中でも意味（項目名）のチップで表示する（保存される値は {{名前}}）');
  await page.locator('#mt-body').fill(api.defaultBody);
  lap('種類を開く');
 }

 // ---- 4 URLを含む文面：保存は拒否され、理由が入力欄の近くに出る（何も保存しない） ----
 {
  await fillHold('#mt-subject', SUBJECT_1);
  await fillHold('#mt-body', BODY_1 + 'https://example.invalid/synthetic\n');
  check((await text('#mt-dirty')) === '未保存の変更があります', '入力すると「未保存の変更があります」を示す');
  const m = mark();
  await budget(1);
  await askOpen('#mt-save');
  check(since(m).length === 0 && (await text('#mt-confirm-text')).includes('「開催通知」') && await page.evaluate(() => document.activeElement?.id === 'mt-confirm-cancel'), '保存を押すと確認が出て、確認の前はPOSTしない（フォーカスは「やめる」）');
  await confirmOk();
  await page.waitForFunction(() => { const e = document.querySelector('#mt-field-error'); return e && !e.hidden && e.textContent.includes('URL') && document.querySelector('#mail-templates').dataset.busy === 'false'; });
  check(since(m).length === 1 && JSON.parse(since(m)[0].body).expectedVersion === 0, 'URLを含む文面の保存は1回だけ送られ、版は0');
  const err = await text('#mt-field-error');
  check(err.includes('乗っ取られたときに') && err.includes('http://') && await page.locator('#mt-body').getAttribute('aria-invalid') === 'true' && await page.locator('#mt-subject').getAttribute('aria-invalid') === 'true', 'url-not-allowedの理由を入力欄の近くへ示し、入力欄を無効（aria-invalid）にする');
  check((await statusNow()).includes('URL') && await page.locator('#mt-status').getAttribute('role') === 'alert', '状態欄にもエラー（alert）を出し、成功とは表示しない');
  check(row(KIND) === null && audits().length === 0, 'URLを含む文面は保存されず、監査にも残らない');
  check((await page.locator('#mt-body').evaluate(e => e.value)).includes('https://example.invalid/synthetic') && await page.evaluate(() => document.activeElement?.id === 'mt-body'), '入力は残り、フォーカスは本文へ移る');
  await page.locator('#mt-body').press('End'); await page.keyboard.type('x');
  await page.waitForFunction(() => document.querySelector('#mt-field-error').hidden);
  check(await page.locator('#mt-body').getAttribute('aria-invalid') === null, '入力を直し始めるとエラー表示を消す');
  lap('URL拒否');
 }

 // ---- 5 確認を挟んだ保存（やめる→保存）。成功は形式検査済みの200だけ ----
 {
  await fillHold('#mt-body', BODY_1 + SENTINEL + '\n');
  const m = mark();
  await budget(1);
  await askOpen('#mt-save');
  await confirmCancel();
  check(since(m).length === 0 && await page.evaluate(() => document.activeElement?.id === 'mt-save') && (await page.locator('#mt-body').evaluate(e => e.value)).includes(SENTINEL), '「やめる」ではPOSTせず、入力を残し、フォーカスを保存ボタンへ戻す');
  await askOpen('#mt-save'); await confirmOk();
  await waitStatus('ok', '保存しました');
  const s = sent(m);
  check(s.length === 1 && s[0].path === LIST_PATH + '/' + KIND && Object.keys(s[0].body).join() === 'operationId,expectedVersion,subject,body' && UUID.test(s[0].body.operationId) && s[0].body.expectedVersion === 0 && s[0].body.subject === SUBJECT_1 && s[0].body.body.includes(SENTINEL), '保存は固定の4項目だけを、版0・操作番号つきで1回送る');
  const r = row(KIND);
  check(r && r.Version === 1 && r.SubjectTemplate === SUBJECT_1 && r.BodyTemplate.includes(SENTINEL) && audits().join() === 'MailTemplateUpdated', 'DBに版1で保存され、監査は1件（MailTemplateUpdated）');
  check(await page.locator('#mt-status').getAttribute('role') === 'status' && (await statusNow()).includes('以後に送るメールから'), '成功は status で示し、反映の範囲（送信済みは変わらない）を説明する');
  await page.waitForFunction(() => !document.querySelector('#mt-editor-dialog').open && document.querySelector('#mt-editor').dataset.state === 'none');
  check(await page.locator(`[data-kind-row="${KIND}"]`).getAttribute('data-customized') === 'true', '保存できたらモーダルが閉じ、一覧の行が編集済みになる');
  await openKind(KIND);
  check(await page.locator('#mt-kind-state').textContent() === '編集済み' && await page.locator('#mt-reset').isEnabled() && (await text('#mt-dirty')) === '変更はありません', '開き直すと「編集済み」で、既定へ戻せて、変更なしと示す');
  check((await page.locator('#mt-body').evaluate(e => e.value)).includes(SENTINEL) && (await text('#mt-kind-updated')).includes('最終更新'), '編集欄はサーバーの保存結果で表示し、最終更新日時を示す');
  lap('保存');
 }

 // ---- 6 編集のモーダルを閉じる：未保存の編集は確認してから破棄（種類の切替はモーダルを閉じて選び直す） ----
 {
  await fillHold('#mt-subject', SUBJECT_1 + '（未保存）');
  const m = mark();
  await page.locator('#mt-close').click();
  await page.waitForSelector('#mt-confirm:not([hidden])');
  check((await text('#mt-confirm-text')).includes('破棄') && (await page.locator('#mt-editor').getAttribute('data-kind')) === KIND && since(m).length === 0 && await page.locator('#mt-editor-dialog').evaluate(d => d.open), '未保存の編集があるまま閉じると、破棄の確認が出て、モーダルはまだ閉じない');
  await confirmCancel();
  check((await page.locator('#mt-subject').evaluate(e => e.value)).endsWith('（未保存）') && await page.evaluate(() => document.activeElement?.id === 'mt-close'), '「やめる」で入力を保ち、フォーカスは閉じるボタンへ戻る');
  await page.locator('#mt-close').click();
  await page.waitForSelector('#mt-confirm:not([hidden])');
  await confirmOk();
  await page.waitForFunction(() => !document.querySelector('#mt-editor-dialog').open && document.querySelector('#mt-editor').dataset.state === 'none');
  await openKind(KIND2);
  check(await content('#mt-editor-heading') === '「開始通知」の文面' && await page.locator('#mt-kind-state').textContent() === '既定の文面', '破棄して閉じたあと、別の種類（開始通知）の文面を開ける');
  await page.locator('#mt-close').click();
  await page.waitForFunction(() => !document.querySelector('#mt-editor-dialog').open);
  await openKind(KIND);
  check(await page.locator('#mt-subject').evaluate(e => e.value) === SUBJECT_1, '未保存の編集を破棄したので、開催通知は保存済みの件名に戻る');
  lap('種類の切替');
 }

 // ---- 7 既定に戻す（確認つき） ----
 {
  const m = mark();
  await budget(1);
  await askOpen('#mt-reset');
  check((await text('#mt-confirm-text')).includes('既定の文面へ戻します') && since(m).length === 0, '「既定に戻す」も確認が出て、確認の前はPOSTしない');
  await confirmCancel();
  check(since(m).length === 0 && row(KIND).Version === 1, '「やめる」では何も変わらない');
  await askOpen('#mt-reset'); await confirmOk();
  await waitStatus('ok', '既定の文面へ戻しました');
  const s = sent(m);
  check(s.length === 1 && s[0].path === LIST_PATH + '/' + KIND + '/reset' && Object.keys(s[0].body).join() === 'operationId,expectedVersion' && s[0].body.expectedVersion === 1, '既定へ戻すは固定の2項目だけを、現在の版つきで1回送る');
  const r = row(KIND);
  check(r && r.Version === 2 && r.SubjectTemplate === null && r.BodyTemplate === null && audits().join() === 'MailTemplateUpdated,MailTemplateReset', 'DBは件名・本文がNULL・版2、監査にリセットが残る');
  const api = (await apiGet(LIST_PATH + '/' + KIND)).json;
  check(await page.locator('#mt-kind-state').textContent() === '既定の文面' && await page.locator('#mt-subject').evaluate(e => e.value) === api.defaultSubject && await page.locator('#mt-reset').isDisabled() && await page.locator(`[data-kind-row="${KIND}"]`).getAttribute('data-customized') === 'false', '画面は既定の文面・一覧は未編集に戻り、もう一度戻す操作は押せない');
  lap('既定に戻す');
 }

 // ---- 8 版の競合：上書きしない・入力を残す・最新を読み直す導線 ----
 {
  await fillHold('#mt-subject', SUBJECT_1 + '（自分の編集）');
  await budget(2);
  const other = await apiPost(LIST_PATH + '/' + KIND, { operationId: require('node:crypto').randomUUID(), expectedVersion: 2, subject: '【{{service_name}}】他の管理者の件名：{{event_title}}', body: BODY_1 });
  check(other.status === 200 && other.json.version === 3, '準備：別の操作（他の管理者を想定）が先に版3へ保存した');
  const m = mark();
  await askOpen('#mt-save'); await confirmOk();
  await page.waitForSelector('#mt-conflict');
  await waitStatus('error', '上書きはしていません');
  check(since(m).length === 1 && JSON.parse(since(m)[0].body).expectedVersion === 2, '古い版（2）で保存を送り、サーバーが409を返した');
  const r = row(KIND);
  check(r.Version === 3 && r.SubjectTemplate.includes('他の管理者の件名') && !r.SubjectTemplate.includes('自分の編集'), '他の更新を上書きしていない（DBは版3のまま）');
  check((await page.locator('#mt-subject').evaluate(e => e.value)).endsWith('（自分の編集）') && await page.locator('#mt-save').isDisabled() && await page.locator('#mt-reset').isDisabled(), '入力中の内容は残り、保存・既定へ戻すは止まる');
  check((await text('#mt-conflict')).includes('版が古くなっています') && (await text('#mt-reload-latest')).includes('入力中の内容は破棄') && await page.evaluate(() => document.activeElement?.id === 'mt-reload-latest'), '最新を読み直す導線（入力中の内容は破棄と明記）を出し、フォーカスを置く');
  await page.locator('#mt-reload-latest').click();
  await page.waitForFunction(() => !document.querySelector('#mt-conflict') && document.querySelector('#mt-editor').dataset.state === 'ready' && document.querySelector('#mt-subject').value.includes('他の管理者の件名'));
  check(await page.locator('#mt-save').isEnabled() && (await text('#mt-dirty')) === '変更はありません' && await page.locator('#mt-kind-state').textContent() === '編集済み', '読み直すと最新（版3）の文面になり、保存できる状態へ戻る');
  lap('版の競合');
 }

 // ---- 9 結果不明（通信断）：入力を固定し、同じ操作番号・同じ本文で再送。二重には保存しない ----
 {
  await fillHold('#mt-subject', '【{{service_name}}】再送の件名：{{event_title}}');
  await budget(2);
  const m = mark();
  plan.push('passThenAbort');
  await askOpen('#mt-save'); await confirmOk();
  await page.waitForSelector('#mt-retry');
  await waitStatus('error', '結果を確認できませんでした');
  check(await page.locator('#mt-subject').evaluate(e => e.readOnly) && await page.locator('#mt-body').evaluate(e => e.readOnly) && await page.locator('#mt-save').isDisabled() && row(KIND).Version === 4, '結果不明のときは入力を固定し（読み取り専用）、保存は止まる。サーバー側は保存済み（版4）');
  await page.locator('#mt-retry').click();
  await waitStatus('ok', '前回と同じ操作の結果');
  const s = sent(m);
  check(s.length === 2 && opIds(s)[0] === opIds(s)[1] && JSON.stringify(s[0].body) === JSON.stringify(s[1].body), '再送は同じ操作番号・同じ本文');
  check(row(KIND).Version === 4 && audits().filter(a => a === 'MailTemplateUpdated').length === 3 && await page.locator('#mt-retry').count() === 0 && !(await page.locator('#mt-editor-dialog').evaluate(d => d.open)), '二重には保存されず（版4・監査は増えない）、固定が解け、再送ボタンも消える');
  lap('結果不明の再送');
 }

 // ---- 10 形式違いの200・各エラー：成功と表示せず、入力を残す ----
 {
  await openKind(KIND);
  await fillHold('#mt-subject', '【{{service_name}}】失敗の確認：{{event_title}}');
  const m = mark();
  plan.push({ status: 200, body: { ok: true } });
  await askOpen('#mt-save'); await confirmOk();
  await waitStatus('error', '成功としては扱いません');
  check(since(m).length === 1 && (await page.locator('#mt-subject').evaluate(e => e.value)).includes('失敗の確認') && await page.locator('#mt-kind-state').textContent() === '編集済み' && row(KIND).Version === 4 && await page.locator('#mt-retry').count() === 0, '形式が違う200は成功にしない（入力は残り、再送ボタンも出さない。実サーバーへは送っていない）');
  const injected429 = readLimits.length; // 下で意図して注入する429（エラー案内の確認）は、流量制限の記録から除く
  for (const [status, fragment] of [[429, '操作が多すぎます'], [403, '権限が必要'], [500, '完了できませんでした']]) {
   plan.push({ status, body: { error: 'x' } });
   await askOpen('#mt-save'); await confirmOk();
   await waitStatus('error', fragment);
   check((await page.locator('#mt-subject').evaluate(e => e.value)).includes('失敗の確認') && await page.locator('#mt-save').isEnabled(), `HTTP ${status} は日本語で案内し、入力を残して再操作できる`);
  }
  readLimits.length = injected429;
  plan.push({ status: 400, body: { error: 'x', code: 'template', errors: ['missing-required'] } });
  await askOpen('#mt-save'); await confirmOk();
  await page.waitForFunction(() => { const e = document.querySelector('#mt-field-error'); return !e.hidden && e.textContent.includes('必須のプレースホルダ') && document.querySelector('#mail-templates').dataset.busy === 'false'; });
  check(await page.locator('#mt-subject').getAttribute('aria-invalid') === 'true', 'テンプレートの検査エラー（必須の欠落）は固定語を日本語にして入力欄の近くへ示す');
  lap('エラー');
 }

 // ---- 11 共通項目（サービス名・署名）：確認つきの保存・URL拒否・初期値へ戻す ----
 {
  await page.locator('#mt-close').click();
  if (await page.locator('#mt-confirm:not([hidden])').count()) await confirmOk();
  await page.waitForFunction(() => !document.querySelector('#mt-editor-dialog').open);
  check((await text('#mt-common-current-name')) === 'SEM' && (await text('#mt-common-current-signature')).includes('なし'), '署名の枠に現在の値（サービス名「SEM」・署名なし）を表示する');
  await page.locator('#mt-common-edit').click();
  await page.waitForFunction(() => document.querySelector('#mt-common-dialog').open);
  await fillHold('#mt-common-name', '合成サービス名');
  await fillHold('#mt-common-signature', '合成署名1行目\n署名2行目');
  check((await text('#mt-common-dirty')) === '未保存の変更があります', '共通項目も未保存の変更を示す');
  const m = mark();
  await budget(3);
  await askOpen('#mt-common-save');
  check(since(m).length === 0 && (await text('#mt-confirm-text')).includes('共通項目'), '共通項目の保存も確認が出て、確認の前はPOSTしない');
  await confirmCancel();
  check(since(m).length === 0 && await page.evaluate(() => document.activeElement?.id === 'mt-common-save'), '「やめる」でPOSTせず、フォーカスを保存ボタンへ戻す');
  await fillHold('#mt-common-signature', '合成署名 https://example.invalid/x');
  await askOpen('#mt-common-save'); await confirmOk();
  await page.waitForFunction(() => { const e = document.querySelector('#mt-common-error'); return !e.hidden && e.textContent.includes('署名を確認してください') && document.querySelector('#mail-templates').dataset.busy === 'false'; });
  check(since(m).length === 1 && common() === null && await page.locator('#mt-common-signature').getAttribute('aria-invalid') === 'true', '署名にURLを含めると保存は拒否され（400）、何も保存されず、入力欄の近くに案内を出す');
  await fillHold('#mt-common-signature', '合成署名1行目\n署名2行目');
  await askOpen('#mt-common-save'); await confirmOk();
  await waitStatus('ok', '署名・サービス名を保存しました');
  await page.waitForFunction(() => !document.querySelector('#mt-common-dialog').open);
  check((await text('#mt-common-current-name')) === '合成サービス名' && (await text('#mt-common-current-signature')).includes('署名2行目'), '保存できたらモーダルが閉じ、署名の枠にサーバーの結果を表示する');
  const s = sent(m);
  check(s.length === 2 && s[1].path === LIST_PATH + '/common' && Object.keys(s[1].body).join() === 'operationId,expectedVersion,serviceName,signature' && s[1].body.expectedVersion === 0 && s[1].body.serviceName === '合成サービス名', '共通項目の保存は固定の4項目だけを送る');
  const c = common();
  check(c && c.ServiceName === '合成サービス名' && c.Signature === '合成署名1行目\n署名2行目' && c.Version === 1 && await page.locator('#mt-common-name').inputValue() === '合成サービス名' && await page.locator('#mt-common-reset').isEnabled(), 'DBに版1で保存され、画面はサーバーの結果を表示し、初期値へ戻せる');
  await page.locator('#mt-common-edit').click();
  await page.waitForFunction(() => document.querySelector('#mt-common-dialog').open);
  await askOpen('#mt-common-reset'); await confirmOk();
  await waitStatus('ok', '初期値へ戻しました');
  const r = sent(m).at(-1);
  check(r.path === LIST_PATH + '/common/reset' && Object.keys(r.body).join() === 'operationId,expectedVersion' && r.body.expectedVersion === 1 && common().ServiceName === 'SEM' && common().Signature === '' && await page.locator('#mt-common-name').inputValue() === 'SEM' && await page.locator('#mt-common-reset').isDisabled(), '初期値へ戻す：確認のあと版1で送り、サービス名「SEM」・署名なしへ戻る');
  lap('共通項目');
 }

 // ---- 11b リンクつき認証メール：パスキーの再認証つきで保存・再認証なしで戻す ----
 {
  const LK = 'join.verify';
  await visit();
  await openKind(LK);
  const api = (await apiGet(LIST_PATH + '/' + LK)).json;
  check(api.requiresReauth === true && (await text('#mt-reauth-note')).includes('パスキー'), 'リンクつきの種類は再認証が要ると示す（APIと画面の注記）');
  const body = api.defaultBody + '\n合成の追記行';
  await fillHold('#mt-body', body);
  const m = mark();
  await budget(4);
  await askOpen('#mt-save');
  check(since(m).length === 0 && (await text('#mt-confirm-text')).includes('本人確認'), '確認の文面にパスキーでの本人確認を含み、確認の前はPOSTしない');
  await confirmOk();
  await waitStatus('ok', '保存しました');
  const s = sent(m);
  check(s.length === 2 && s[0].path === LIST_PATH + '/' + LK + '/reauth-options' && Object.keys(s[0].body).join() === 'operationId,expectedVersion,contentHash' && /^[0-9a-f]{64}$/.test(s[0].body.contentHash), '再認証の開始：固定の3項目（内容のハッシュを含む）を送る');
  check(s[1].path === LIST_PATH + '/' + LK && Object.keys(s[1].body).join() === 'operationId,expectedVersion,subject,body,credential' && s[1].body.operationId === s[0].body.operationId && typeof s[1].body.credential === 'string' && s[1].body.credential.length > 0, '保存：固定の5項目（再認証の結果を含む）を送る');
  const r = row(LK);
  check(r && r.Version === 1 && r.BodyTemplate === body.replace(/\r\n?/g, '\n') && audits().includes('MailTemplateUpdated'), 'DBに版1で保存され、監査にも残る');
  check(!(await page.content()).includes(s[1].body.credential.slice(0, 40)), '再認証の結果（credential）は画面に残らない');
  await openKind(LK);
  const m2 = mark(); await budget(2);
  await askOpen('#mt-reset'); await confirmOk();
  await waitStatus('ok', '既定の文面へ戻しました');
  const t = sent(m2);
  check(t.length === 1 && t[0].path === LIST_PATH + '/' + LK + '/reset' && Object.keys(t[0].body).join() === 'operationId,expectedVersion' && row(LK)?.Version === 2 && row(LK).BodyTemplate === null, '既定に戻すのは再認証なしで（固定の2項目・POST1回）、文面はNULL・版2になる');
  await visit(); await openKind(KIND);
  lap('リンクつき・再認証');
 }

 // ---- 12 幅390／1440×明暗：崩れない。操作系はキーボードで届く ----
 {
  await page.waitForFunction(k => document.querySelector('#mt-editor')?.dataset.kind === k && document.querySelector('#mt-editor').dataset.state === 'ready' && !!document.querySelector('#mt-subject'), KIND);
  for (const width of [390, 1440]) for (const scheme of ['light', 'dark']) {
   await page.setViewportSize({ width, height: 900 }); await appearanceReady(page, scheme);
   const f = await fits();
   check(f.page && f.body && f.subject && f.table, `横にはみ出さず、入力欄・一覧が画面内に収まる ${width}px ${scheme}` + ((f.page && f.body && f.subject && f.table) ? '' : ' 診断:' + JSON.stringify({ f, sw: await page.evaluate(() => [document.documentElement.scrollWidth, innerWidth, ...[...document.querySelectorAll('body *')].filter(e => !e.closest('.table-wrap') && (e.getBoundingClientRect().right > innerWidth + 1 || (e.scrollWidth > e.clientWidth + 1 && getComputedStyle(e).overflowX === 'visible' && e.clientWidth > 0))).slice(0, 8).map(e => (e.id ? '#' + e.id : e.tagName.toLowerCase() + (e.className ? '.' + String(e.className).split(' ')[0] : '')) + ' 右端' + Math.round(e.getBoundingClientRect().right) + ' 内容幅' + e.scrollWidth + '/枠' + e.clientWidth)]) })));
  }
  await page.setViewportSize({ width: 390, height: 900 }); await appearanceReady(page, 'dark');
  await fillHold('#mt-subject', SUBJECT_1);
  await page.locator('#mt-save').focus();
  await page.keyboard.press('Enter');
  await page.waitForSelector('#mt-confirm:not([hidden])');
  const geometry = await page.evaluate(() => { const r = document.querySelector('#mt-confirm').getBoundingClientRect(), b = document.querySelector('#mt-confirm-ok').getBoundingClientRect(); return { modal: document.querySelector('#mt-confirm').matches(':modal'), inside: r.left >= 0 && r.right <= innerWidth + 1 && b.right <= innerWidth + 1, scroll: document.documentElement.scrollWidth <= innerWidth, focus: document.activeElement?.id }; });
  check(geometry.modal && geometry.inside && geometry.scroll && geometry.focus === 'mt-confirm-cancel', '確認がモーダルのポップアップで開き、狭幅でも画面内に収まり、キーボード（Enter）で開いてフォーカスが確認欄へ移る');
  await page.keyboard.press('Enter'); // 「やめる」
  await page.waitForSelector('#mt-confirm', { state: 'hidden' });
  check(await page.evaluate(() => document.activeElement?.id === 'mt-save'), 'キーボードで「やめる」を押すと保存ボタンへ戻る');
  await page.setViewportSize({ width: 1440, height: 900 }); await appearanceReady(page, 'light');
  lap('幅・明暗');
 }

 // ---- 13 端末保存・秘密・送信先 ----
 {
  const ops = posts.map(p => JSON.parse(p.body).operationId).filter(Boolean);
  const leak = await page.evaluate(([ids, word]) => { const rest = location.href + '\n' + JSON.stringify(Object.entries(localStorage)) + JSON.stringify(Object.entries(sessionStorage)) + '\n' + window.name; return { rest: ids.some(i => rest.includes(i)) || rest.includes(word), ls: Object.keys(localStorage).filter(k => k !== 'sem.passkey-hint').length, ss: Object.keys(sessionStorage).filter(k => k !== 'sem-event-tabs-v1').length }; }, [ops, SENTINEL]);
  check(ops.length > 0 && !leak.rest && leak.ls === 0 && leak.ss === 0, '操作番号・入力した文面は、URL・端末保存・window.nameに残らず、localStorageを使わない');
  check(logs.every(l => !l.includes(SENTINEL) && !l.includes('合成署名') && !ops.some(o => l.includes(o)) && !/operationId|expectedVersion/.test(l)), '文面・署名・操作番号をconsoleへ出さない');
  const urlsSeen = (await page.evaluate(() => performance.getEntriesByType('resource').map(e => e.name))).join('\n');
  check(!urlsSeen.includes(SENTINEL) && !urlsSeen.includes(encodeURIComponent(SENTINEL)) && !ops.some(o => urlsSeen.includes(o)), '通信先のURLへ文面・操作番号を出さない（POST本文だけ）');
  check(posts.every(p => /^\/api\/ui\/admin\/mail-templates(\/event\.opening|\/event\.start|\/join\.verify|\/common)?(\/reset|\/reauth-options)?$/.test(p.path)) && listGets.every(p => p.startsWith(LIST_PATH)), '送信先はメール文面のAPIだけ（プレビュー・テスト送信・旧メール設定のAPIを呼ばない）');
  check(readLimits.length === 0, '読取・書込みの流量制限（429）は意図した注入以外で出ていない');
  check(errors.length === 0 && (await page.evaluate(() => window.__csp.length)) === 0, 'ページ例外・CSP違反なし');
  console.log('  （メール文面のPOST ' + posts.length + '（うち実サーバー ' + served.length + '）・読取GET ' + gets.length + '・合成データだけ・メール送信なし）');
 }
}

// 失敗時は画面の状態（固定語だけ。合成データ）を出す。
module.exports = async args => {
 try { await body(args); } catch (e) {
  const { page } = args; const pick = async sel => String(await page.locator(sel).first().evaluate(el => el.textContent).catch(() => '(なし)')).replace(/\s+/g, ' ').slice(0, 300);
  console.log('診断(メール文面) 状態=' + await pick('#mt-status') + ' / 確認=' + await pick('#mt-confirm') + ' / エディタ=' + await page.locator('#mt-editor').evaluate(el => el.dataset.state + ':' + el.dataset.kind).catch(() => '(なし)') + ' / 欄エラー=' + await pick('#mt-field-error') + ' / 共通エラー=' + await pick('#mt-common-error') + ' / URL=' + page.url());
  console.log(String(e.stack).split('\n').slice(0, 6).join('\n'));
  throw e;
 } finally {
  // 合成ユーザーを管理者のまま残さない（途中で失敗しても元の状態に戻す）。
  try { const { DatabaseSync } = require('node:sqlite'); const d = new DatabaseSync(args.database); d.exec('PRAGMA busy_timeout=5000'); d.prepare('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?').run(ME); d.close(); } catch { /* 復元の失敗で元の失敗を隠さない */ }
 }
};
