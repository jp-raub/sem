'use strict';
// メール送信設定の管理画面（#/admin/mail。全体管理者のみ。docs/runtime/MAIL-SETTINGS-WEB-DESIGN.ja.md 10章④・接続契約 docs/runtime/MAIL-SETTINGS-API.ja.md）。
// 固定mockに該当画面は無いため、mockの既存DOM（breadcrumb・panel・notice・form-grid・compact-caption・field-status・actions・badge・primary）だけで構成する（setup-view.js と同じ方針）。
// 呼ぶAPIは /api/admin/mail-settings/{state, reauth-options, draft, test-send, verify, activate, rollback} だけ。実認証モードだけに配り、demoには出さない。
// 守ること：
// - パスワードは入力欄から送るだけ。画面・URL・console・保存領域へ出さず、応答にも無い（有無だけ）。ユーザー名は応答の伏せ字をそのまま出し、入力欄へ戻さない。
// - 検証リンク（#/admin/mail?revision=…&verify=…）のトークンは受け取った時点でURLから消し、このクロージャのメモリだけで扱う。リンクを開いただけでは消費せず、ボタン操作で verify を呼ぶ。
// - 保存・切替・巻き戻しはパスキー再認証（UV）。reauth-options → assertion → 本体の順で、assertionは使い捨てて保持しない。
// - 「保存」は draft に続けて test-send（確認メールを即送る）、「受信を確認して有効にする」は verify に続けて state を読み直し activate まで進む（FIRST-SETUP-MAIL-FIRST-DESIGN 3章）。サーバーのAPIは変えていない。
// - operationId は操作ごとにGUID。結果不明（通信断）の再送は同じ operationId・同じ本文で行い、再認証を重ねない。切替・巻き戻しは読み込み時点の epoch を expectedEpoch に付け、409なら最新を取り直す。
// - エラーは固定の結果コード・HTTP状態から画面側の日本語に写す。サーバーの本文・入力値は表示しない。形式が違う応答は成功にしない。
// - localStorage／sessionStorage・mockの模擬動作は使わない。
// 初期設定の段階（10章⑤・QMAIL1 案A）：setup-view.js が、運用者の端末へ表示したリンクから始めた初期設定（#/account/setup）の中で ctx.setup=true として呼ぶ。
// 同じAPIを初期設定用の限定セッションで使い、許されるのは初回設定（状態・候補保存・テスト送信・確認・切替）だけ。特権アカウントはまだパスキーを持たないため再認証はせず
// （本文に credential を入れない）、巻き戻しの区画は出さない。確認リンクは #/account/setup?revision=…&verify=… で届き、setup-view.js が受け取ってここへ渡す。
(() => {
 const ROUTE = /^#\/admin\/mail(?:\?|$)/;
 const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i, TOKEN = /^[A-Za-z0-9_-]{43}$/;
 const API = '/api/admin/mail-settings/';
 const PORTS = [587, 465, 2525];
 const FAIL = '通信できませんでした。接続を確認して、もう一度お試しください。';
 const THROTTLED = '操作が多すぎます。しばらく待ってからお試しください。';
 const FORBIDDEN = 'メール送信設定を表示できません。全体管理者の権限が必要です。';
 const SHAPE = '応答の形式を確認できませんでした。成功としては扱いません。開き直してください。';
 const SWITCHED = '設定を切り替えました。以後のメールはこの設定で送られます。';
 const CONFIRMED = '受信は確認済みです。「この候補を有効にする」から確認後30分以内に有効にできます。';
 const BAD_AUTHENTICATOR = 'この認証器では本人確認できませんでした。別の認証器でお試しください。';
 const UNSUPPORTED = 'この環境ではパスキーによる再認証ができません。対応するブラウザー・端末で、HTTPS接続の画面を開いてください。';

 let generation = 0, controller = null, busy = false, shown = false;
 let S = null, loadFailed = false; // 最後に確認できた状態（検証済みの形式だけ）
 let pendingVerify = null; // {revision, token}：検証リンクから受け取った値（メモリだけ）
 let uncertain = null; // 結果不明の操作 {kind, action, body}：同じ本文で再送する
 let confirmRollback = false;
 let testResult = null; // {code, at}：直近のテスト送信の固定結果コード
 let notice = null; // {kind: info|ok|error, text}
 const form = { dirty: false, host: '', port: '587', security: 'starttls', username: '', fromAddress: '', fromDisplayName: '' };
 let ctxRef = null, root = null, setupMode = false;

 const route = hash => ROUTE.test(hash);
 const supported = () => isSecureContext && !!window.PublicKeyCredential && typeof PublicKeyCredential.parseRequestOptionsFromJSON === 'function';
 // 初期設定の段階では再認証を使わない（パスキーの対応は最初のキー登録の段階で確かめる）。
 const canSubmit = () => setupMode || supported();
 const query = hash => new URLSearchParams(hash.includes('?') ? hash.slice(hash.indexOf('?') + 1) : '');

 function reset() {
  generation++; controller?.abort(); controller = null; busy = false; shown = false;
  S = null; loadFailed = false; pendingVerify = null; uncertain = null; confirmRollback = false; testResult = null; notice = null; root = null; ctxRef = null; setupMode = false;
  Object.assign(form, { dirty: false, host: '', port: '587', security: 'starttls', username: '', fromAddress: '', fromDisplayName: '' });
 }

 // ---- DOM補助（動的な文字列は textContent だけで入れる） ----
 const el = (tag, attrs = {}, ...kids) => {
  const e = document.createElement(tag);
  for (const [k, v] of Object.entries(attrs)) {
   if (v === false || v === null || v === undefined) continue;
   if (k === 'text') e.textContent = v; else if (k === 'class') e.className = v; else if (k.startsWith('on')) e[k] = v; else e.setAttribute(k, v === true ? '' : String(v));
  }
  for (const c of kids.flat()) if (c !== null && c !== undefined && c !== false) e.append(c);
  return e;
 };
 const when = text => { const t = Date.parse(text); return Number.isFinite(t) ? ctxRef.dateText(t) : '—'; };

 // ---- 形式の検査（違えば成功にしない） ----
 const keys = (o, k) => !!o && typeof o === 'object' && !Array.isArray(o) && Object.keys(o).sort().join(',') === k.split(',').sort().join(',');
 const isDate = v => v === null || (typeof v === 'string' && Number.isFinite(Date.parse(v)));
 const isRevision = r => keys(r, 'id,state,host,port,security,username,passwordSet,fromAddress,fromDisplayName,createdAt,verifiedAt') && typeof r.id === 'string' && GUID.test(r.id) &&
  ['draft', 'verified', 'superseded'].includes(r.state) && typeof r.host === 'string' && r.host.length <= 253 && PORTS.includes(r.port) && ['starttls', 'ssl'].includes(r.security) &&
  (r.username === null || (typeof r.username === 'string' && r.username.length <= 256)) && typeof r.passwordSet === 'boolean' &&
  typeof r.fromAddress === 'string' && r.fromAddress.length <= 254 && typeof r.fromDisplayName === 'string' && r.fromDisplayName.length <= 64 && typeof r.createdAt === 'string' && isDate(r.createdAt) && isDate(r.verifiedAt);
 const isCandidate = c => keys(c, 'revision,verificationPending,verificationExpiresAt,activatableUntil') && isRevision(c.revision) && typeof c.verificationPending === 'boolean' && isDate(c.verificationExpiresAt) && isDate(c.activatableUntil);
 const isState = v => keys(v, 'status,epoch,environmentConfigured,active,previous,candidate,changedAt,changedBy,operatorAddress') && ['active', 'env', 'unset'].includes(v.status) &&
  Number.isSafeInteger(v.epoch) && v.epoch >= 0 && typeof v.environmentConfigured === 'boolean' && (v.active === null || isRevision(v.active)) && (v.previous === null || isRevision(v.previous)) &&
  (v.candidate === null || isCandidate(v.candidate)) && isDate(v.changedAt) && (v.changedBy === null || (typeof v.changedBy === 'string' && v.changedBy.length <= 200)) && typeof v.operatorAddress === 'string' && v.operatorAddress.length <= 320;

 // ---- 通信 ----
 async function csrf(signal) {
  const response = await fetch('/api/auth/csrf', { cache: 'no-store', credentials: 'same-origin', signal });
  if (!response.ok) throw Error('csrf');
  const value = await response.json();
  if (typeof value.token !== 'string') throw Error('csrf');
  return value.token;
 }
 // 本文があればPOST。返すのは {status, json}（形式が読めなければ json は null）。通信そのものの失敗は例外。
 async function call(action, body, signal) {
  const init = { cache: 'no-store', credentials: 'same-origin', signal };
  let response;
  if (body === undefined) response = await fetch(API + action, init);
  else {
   const token = await csrf(signal);
   response = await fetch(API + action, { ...init, method: 'POST', headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': token }, body: JSON.stringify(body) });
  }
  const text = await response.text();
  let json = null;
  if (text.length <= 262144) { try { json = JSON.parse(text); } catch { json = null; } }
  return { status: response.status, json };
 }
 const codeOf = r => (r.json && typeof r.json.code === 'string' && /^[A-Za-z-]{1,40}$/.test(r.json.code)) ? r.json.code : null;

 // 固定の結果コード・HTTP状態を日本語にする（サーバーの本文は使わない）。
 const FIELD = {
  host: 'ホスト名を確認してください（ASCIIのDNS名。IPアドレスは使えません）。', port: 'ポートは 587・465・2525 から選んでください。', security: '接続方式を選んでください。',
  username: 'ユーザー名を確認してください（256字以内）。', password: 'パスワードを確認してください（認証ありの場合は、現在有効な設定が無いときは入力が必要です。1024字以内）。',
  fromAddress: '差出人のアドレスを確認してください（表示名を含まないアドレス）。', fromDisplayName: '差出人名を確認してください（1〜64字。改行・制御文字は使えません）。',
  body: '入力内容を確認してください。', operationId: '操作番号を確認できませんでした。開き直してください。', credential: '本人確認（パスキー）を確認できませんでした。もう一度お試しください。',
  revisionId: '対象の候補を確認できませんでした。最新の状態を確認してください。', token: '確認リンクが正しくありません。テスト送信をやり直してください。', expectedEpoch: '設定の版を確認できませんでした。最新の状態を確認してください。',
  purpose: '本人確認の用途を確認できませんでした。'
 };
 const CONFLICT = {
  expectedEpoch: '設定は他の操作で更新されています。最新の状態を表示しました。確認のうえ、もう一度操作してください。',
  operationId: 'この操作番号は別の内容で使用済みです。最新の状態を表示しました。もう一度操作してください。',
  'not-verified': 'この候補はまだ確認されていません。テスト送信とメールのリンクの確認を済ませてください。',
  'verification-expired': '確認から30分が過ぎたため切り替えできません。テスト送信と確認をやり直してください。',
  'no-previous': '戻せる直前の設定がありません。', 'not-candidate': 'この候補はテスト送信できる状態ではありません。保存からやり直してください。'
 };
 const TEST = {
  accepted: '', 'address-rejected': '送信先（あなたのアドレス）がSMTPサーバーに拒否されたか、接続先として許可されないアドレス（社内・ループバック等の内部ネットワークなど）です。ホスト名と、公開のSMTPサーバーであることを確認してください。', 'connect-failed': 'SMTPサーバーへ接続できませんでした。ホスト・ポート・ネットワークを確認してください。',
  'tls-failed': '暗号化接続（TLS）を確立できませんでした。接続方式・ポート・サーバー証明書を確認してください。', 'auth-failed': 'SMTPサーバーの認証に失敗しました。ユーザー名とパスワードを確認してください。',
  rejected: 'SMTPサーバーに送信を拒否されました。差出人のアドレス等を確認してください。', timeout: '時間内に完了しませんでした。ホスト・ポートを確認してください。', sending: '送信の結果を確認できませんでした。もう一度テスト送信してください。'
 };
 function explain(r, what) {
  const code = codeOf(r);
  if (r.status === 429) return what === 'test-send' ? 'テスト送信の上限（1時間に5回）に達しました。しばらく待ってから「確認メールを再送」を押してください。' : THROTTLED;
  if (r.status === 403) return setupMode ? '初期設定の手続きでは、この操作はできません（メール送信設定が既にある、または手続きの期限が過ぎました）。' : 'この操作は通常のログインで行ってください。';
  if (r.status === 404) return FORBIDDEN;
  if (r.status === 409) return CONFLICT[code] ?? 'この候補は切り替えできる状態ではありません。テスト送信と確認をやり直してください。';
  if (r.status === 400) return (code && FIELD[code]) || (what === 'verify' ? '確認リンクが無効・期限切れ・使用済みか、テスト送信した本人の操作ではありません。テスト送信からやり直してください。' : '操作を完了できませんでした。本人確認（パスキー）をやり直してください。');
  return what === 'verify' ? '確認できませんでした。時間をおいてお試しください。' : '操作を完了できませんでした。時間をおいてお試しください。';
 }

 // ---- 表示 ----
 function setNotice(kind, text) { notice = text ? { kind, text } : null; paintNotice(); }
 function paintNotice() {
  const p = root?.querySelector('#mail-status');
  if (!p) return;
  p.hidden = !notice; p.textContent = notice?.text ?? '';
  p.dataset.state = notice?.kind ?? 'idle';
  p.className = notice?.kind === 'error' ? 'error' : 'tiny muted';
  p.setAttribute('role', notice?.kind === 'error' ? 'alert' : 'status');
  const retry = root.querySelector('#mail-retry-area');
  retry.replaceChildren();
  if (uncertain) retry.append(el('button', { id: 'mail-retry', type: 'button', class: 'compact', text: '同じ操作をもう一度送る', onclick: resend }));
  root.dataset.busy = busy ? 'true' : 'false';
  for (const b of root.querySelectorAll('button[data-act]')) b.disabled = busy || b.dataset.off === 'true';
  const r = root.querySelector('#mail-retry'); if (r) r.disabled = busy;
 }
 const SECURITY = { starttls: 'STARTTLS', ssl: '暗黙のTLS' };
 const summary = r => el('ul', { class: 'tiny' },
  el('li', { text: 'ホスト：' + r.host }), el('li', { text: 'ポート・接続方式：' + r.port + '／' + SECURITY[r.security] }),
  el('li', { text: 'ユーザー名：' + (r.username ?? '（認証なし）') }), el('li', { text: 'パスワード：' + (r.passwordSet ? '設定済み（表示しません）' : '（なし）') }),
  el('li', { text: '差出人：' + r.fromDisplayName + ' <' + r.fromAddress + '>' }), el('li', { text: '保存：' + when(r.createdAt) + (r.verifiedAt ? '／確認：' + when(r.verifiedAt) : '') }));

 function paintCurrent() {
  const box = root.querySelector('#mail-current');
  box.replaceChildren();
  if (!S) {
   box.dataset.state = loadFailed ? 'error' : 'loading';
   box.append(loadFailed ? el('p', { role: 'alert', class: 'error', text: '現在の設定を確認できませんでした。何も設定されていないという意味ではありません。「最新の状態に更新」を押してください。' }) : el('p', { role: 'status', text: '現在の設定を確認しています。' }));
   return;
  }
  box.dataset.state = S.status;
  if (S.status === 'unset') box.append(el('p', { text: 'メール送信設定がありません。この状態では確認メールなどを送れません。下の「候補の編集」から設定してください。' }));
  else if (S.status === 'env') box.append(el('p', { text: '環境変数（SEM_MAIL_*）の設定で動作中です。値はここには表示しません。下で設定を有効にすると、以後はその設定が優先されます。' }),
   el('div', { class: 'notice', id: 'mail-env-warning', role: 'status', 'data-state': 'in-use' }, el('p', { text: '環境変数の設定が使われています。この画面のDB設定に置き換えられます。置き換えたあとは、配置から SEM_MAIL_* とパスワードファイルを削除してください。' })));
  else {
   box.append(el('p', {}, el('span', { class: 'badge', text: '有効' })), S.active ? summary(S.active) : null);
   box.append(el('p', { class: 'tiny muted', text: '最終切替：' + (S.changedAt ? when(S.changedAt) : '—') + (S.changedBy ? '／操作者：' + S.changedBy : '') }));
   if (S.environmentConfigured) box.append(el('div', { class: 'notice', id: 'mail-env-warning', role: 'status', 'data-state': 'ignored' }, el('p', { text: '環境変数（SEM_MAIL_*）の設定が残っていますが、使われていません（上のDB設定が優先されます）。配置から SEM_MAIL_* とパスワードファイルを削除してください。' })));
  }
  box.append(el('p', { class: 'tiny muted', text: '設定の版（epoch）：' + S.epoch }));
  if (S.previous) box.append(el('h3', { text: '直前の設定（履歴）' }), summary(S.previous));
  else box.append(el('p', { class: 'tiny muted', text: '直前の設定（履歴）はありません。' }));
 }

 const activatable = c => c.revision.state === 'verified' && c.activatableUntil !== null && Date.parse(c.activatableUntil) > Date.now();
 function paintCandidate() {
  const box = root.querySelector('#mail-candidate');
  box.replaceChildren();
  const needs = (id, text, off, handler, danger) => el('button', { id, type: 'button', class: 'primary' + (danger ? ' danger' : ''), text, 'data-act': '1', 'data-off': off ? 'true' : 'false', disabled: off, onclick: handler });
  if (pendingVerify) {
   box.append(el('div', { class: 'notice', id: 'mail-verify-box' }, el('p', { text: setupMode ? '確認メールのリンクから開きました。初期設定を進めているこのブラウザーで下のボタンを押すと、メールの到達を確認して、この設定を有効にします。リンクを開いただけでは確認されません。' : '確認メールのリンクから開きました。テスト送信を操作した管理者本人がログインした状態で、下のボタンを押すと、メールの到達を確認して、この設定を有効にします。リンクを開いただけでは確認されません。' })),
    el('p', {}, needs('mail-verify', setupMode ? '受信を確認して有効にする' : '受信を確認して有効にする（パスキーで確認）', false, () => confirmAndActivate())));
  }
  const c = S?.candidate ?? null;
  if (!S) { box.dataset.state = 'loading'; return; }
  if (!c) {
   box.dataset.state = 'none';
   box.append(el('p', { class: 'tiny muted', text: '候補はありません。「候補の編集」で保存すると、ここに表示されます。' }));
   return;
  }
  const state = c.revision.state === 'verified' ? (activatable(c) ? 'verified' : 'expired') : (c.verificationPending ? 'sent' : 'draft');
  box.dataset.state = state;
  box.append(el('p', {}, el('span', { class: 'badge', text: { verified: '確認済み', expired: '確認の期限切れ', sent: '確認待ち', draft: '未確認' }[state] })), summary(c.revision));
  const sendOff = c.revision.state !== 'draft' || !S.operatorAddress;
  box.append(el('p', {}, needs('mail-test-send', '確認メールを再送（' + (S.operatorAddress || '本人') + ' 宛）', sendOff, testSend)));
  box.append(el('p', { class: 'tiny muted', text: setupMode ? '保存すると確認メールを送ります。宛先は初期設定中のアカウント（運用者が指定したアドレス）だけです（変えられません）。届いたメールのリンクをこのブラウザーで開いて、画面のボタンで確認してください。' : '保存すると確認メールを送ります。宛先は、いまログインしているあなた自身のアドレスだけです（変えられません）。届いたメールのリンクを開いて、画面のボタンで確認してください。' }));
  if (c.verificationPending && c.verificationExpiresAt) box.append(el('p', { class: 'tiny', text: '確認リンクの期限：' + when(c.verificationExpiresAt) }));
  if (state === 'verified') box.append(el('p', { class: 'tiny', text: '切り替えの期限：' + when(c.activatableUntil) }));
  if (state === 'expired') box.append(el('p', { class: 'error', role: 'alert', text: '確認から30分が過ぎました。切り替えるには、テスト送信と確認をやり直してください。' }));
  if (testResult) {
   const ok = testResult.code === 'accepted';
   box.append(el('p', { id: 'mail-test-result', class: ok ? 'tiny' : 'error', role: ok ? 'status' : 'alert', 'data-state': ok ? 'sent' : 'error',
    text: ok ? 'テストメールを送信しました。受信したメールのリンクを開き、画面のボタンで確認してください。' : (TEST[testResult.code] ?? '送信できませんでした。') + ' 確認メールは送られていないため、この候補はまだ確認できません。' }));
  }
 }

 function paintSwitch() {
  const box = root.querySelector('#mail-switch');
  box.replaceChildren();
  const c = S?.candidate ?? null;
  const can = !!c && activatable(c);
  box.dataset.state = !S ? 'loading' : can ? 'ready' : 'blocked';
  box.append(el('p', { class: 'tiny muted', text: setupMode ? '確認済みの候補だけを、確認から30分以内に有効にできます。有効にすると、次の段階（最初のパスキー登録）へ進みます。' : '確認済みの候補だけを、確認から30分以内に有効にできます。切り替えにはパスキーでの本人確認が必要です。送信側は再起動なしで新しい設定へ切り替わります。' }));
  box.append(el('p', {}, el('button', { id: 'mail-activate', type: 'button', class: 'primary', text: setupMode ? 'この候補を有効にする' : 'この候補を有効にする（パスキーで確認）', 'data-act': '1', 'data-off': can && canSubmit() ? 'false' : 'true', disabled: !(can && canSubmit()), onclick: activate })));
  if (!can && S) box.append(el('p', { class: 'tiny muted', id: 'mail-switch-why', text: c ? '確認済み（30分以内）の候補になるまで、有効にできません。' : '切り替える候補がありません。' }));
  if (!canSubmit()) box.append(el('p', { class: 'error', role: 'alert', text: UNSUPPORTED }));
 }

 function paintRollback() {
  const box = root.querySelector('#mail-rollback');
  if (!box) return; // 初期設定の段階には巻き戻しの区画が無い
  box.replaceChildren();
  const p = S?.previous ?? null;
  box.dataset.state = !S ? 'loading' : p ? (confirmRollback ? 'confirm' : 'ready') : 'none';
  if (!S) return;
  if (!p) { box.append(el('p', { class: 'tiny muted', id: 'mail-rollback-none', text: '戻せる直前の設定がありません。' })); return; }
  box.append(el('p', { class: 'tiny muted', text: '現在の設定と直前の設定を入れ替えます。再度のテスト送信・確認は要りませんが、パスキーでの本人確認が必要です。' }));
  if (!confirmRollback) { box.append(el('p', {}, el('button', { id: 'mail-rollback-open', type: 'button', text: '直前の設定へ戻す…', 'data-act': '1', 'data-off': 'false', onclick: () => { confirmRollback = true; paintRollback(); paintNotice(); } }))); return; }
  box.append(el('div', { class: 'notice', id: 'mail-rollback-confirm' }, el('p', { text: '次の設定を有効に戻します。戻した後に送るメールは、この設定のSMTPサーバーから送られます。' })), summary(p),
   el('p', { class: 'actions' },
    el('button', { id: 'mail-rollback-run', type: 'button', class: 'primary danger', text: '戻す（パスキーで確認）', 'data-act': '1', 'data-off': supported() ? 'false' : 'true', disabled: !supported(), onclick: rollback }),
    el('button', { id: 'mail-rollback-cancel', type: 'button', text: 'やめる', 'data-act': '1', 'data-off': 'false', onclick: () => { confirmRollback = false; paintRollback(); paintNotice(); } })));
  if (!supported()) box.append(el('p', { class: 'error', role: 'alert', text: UNSUPPORTED }));
 }
 function paintAll() { paintCurrent(); paintCandidate(); paintSwitch(); paintRollback(); paintNotice(); }

 // ---- 候補の編集フォーム（入力欄は一度だけ作り、状態の再取得では上書きしない） ----
 function buildForm() {
  const field = (label, id, input, extra, required = true) => el('label', { class: extra ?? null },
   el('span', { class: 'compact-caption' }, label, el('span', { class: 'field-status' + (required ? ' required' : ''), text: required ? '必須' : '任意' })), input);
  const input = (id, name, attrs = {}) => el('input', { id, name, autocomplete: 'off', spellcheck: 'false', ...attrs });
  const host = input('mail-host', 'Host', { type: 'text', maxlength: 253, inputmode: 'url', placeholder: 'smtp.example.com' });
  const port = el('select', { id: 'mail-port', name: 'Port' }, PORTS.map(p => el('option', { value: p, text: String(p) })));
  const security = el('select', { id: 'mail-security', name: 'Security' }, el('option', { value: 'starttls', text: 'STARTTLS（587・2525向け）' }), el('option', { value: 'ssl', text: '暗黙のTLS（465向け）' }));
  const username = input('mail-username', 'Username', { type: 'text', maxlength: 256 });
  const password = input('mail-password', 'Password', { type: 'password', maxlength: 1024, autocomplete: 'new-password' });
  const from = input('mail-from-address', 'FromAddress', { type: 'text', maxlength: 254, inputmode: 'email' });
  const name = input('mail-from-name', 'FromDisplayName', { type: 'text', maxlength: 64 });
  host.value = form.host; port.value = form.port; security.value = form.security; username.value = form.username; from.value = form.fromAddress; name.value = form.fromDisplayName;
  const edit = () => { form.dirty = true; form.host = host.value; form.port = port.value; form.security = security.value; form.username = username.value; form.fromAddress = from.value; form.fromDisplayName = name.value; if (uncertain?.kind === 'draft') { uncertain = null; paintNotice(); } };
  for (const e of [host, port, security, username, password, from, name]) e.addEventListener('input', edit);
  const f = el('form', { id: 'mail-form', novalidate: true, autocomplete: 'off', onsubmit: e => { e.preventDefault(); saveAndSend(); } },
   el('div', { class: 'form-grid' },
    field('ホスト名', 'mail-host', host, 'wide'), field('ポート', 'mail-port', port), field('接続方式', 'mail-security', security),
    field('ユーザー名', 'mail-username', username, null, false), field('パスワード', 'mail-password', password, null, false),
    field('差出人のアドレス', 'mail-from-address', from), field('差出人名', 'mail-from-name', name)),
   el('p', { class: 'tiny muted', text: setupMode ? 'ユーザー名が空なら認証なしで送ります。パスワードは入力するだけで、表示も保存済みの値の確認もできません。IPアドレスは使えません。' : 'ユーザー名が空なら認証なしで送ります。パスワードは入力するだけで、表示も保存済みの値の確認もできません。ユーザー名を入れてパスワードを空にすると、現在有効な設定のパスワードを引き継ぎます。保存済みのユーザー名は伏せて表示されるため、必要なら入れ直してください。IPアドレスは使えません。' }),
   el('p', {}, el('button', { id: 'mail-save', type: 'submit', class: 'primary', text: setupMode ? '保存して確認メールを送る' : '保存して確認メールを送る（パスキーで確認）', 'data-act': '1', 'data-off': canSubmit() ? 'false' : 'true', disabled: !canSubmit() })));
  if (!canSubmit()) f.append(el('p', { class: 'error', role: 'alert', text: UNSUPPORTED }));
  return f;
 }
 function prefill() {
  if (form.dirty || !S) return;
  const r = S.candidate?.revision ?? S.active;
  if (!r) return;
  form.host = r.host; form.port = String(r.port); form.security = r.security; form.fromAddress = r.fromAddress; form.fromDisplayName = r.fromDisplayName; form.username = '';
  const set = (id, v) => { const e = root.querySelector(id); if (e) e.value = v; };
  set('#mail-host', form.host); set('#mail-port', form.port); set('#mail-security', form.security); set('#mail-from-address', form.fromAddress); set('#mail-from-name', form.fromDisplayName);
 }

 function frame(app) {
  root = el('div', { class: 'preview-page', id: 'mail-settings', 'data-busy': 'false' },
   el('div', { class: 'breadcrumb' }, el('a', { href: '#/', text: 'イベント一覧' }), ' / ', el('a', { href: '#/admin/users', text: 'サービス管理' }), ' / メール送信設定'),
   el('section', { class: 'panel' },
    el('h1', { text: 'メール送信設定' }),
    el('div', { class: 'notice preview-notice' }, el('p', { text: 'サービスがメールを送るSMTPサーバーの設定です。候補を保存すると、あなた自身のアドレスへ確認メールを送ります。メールのリンク先のボタンで受信を確認すると、パスキーで本人確認のうえ切り替わります。いつでも直前の設定へ戻せます。パスワードは保存後に表示できません。' })),
    el('p', { id: 'mail-status', class: 'tiny muted', role: 'status', 'aria-live': 'polite', hidden: true }), el('div', { id: 'mail-retry-area' })),
   el('section', { class: 'panel' }, el('h2', { text: '現在の設定と履歴' }), el('div', { id: 'mail-current', 'data-state': 'loading' }),
    el('p', {}, el('button', { id: 'mail-reload', type: 'button', class: 'compact', text: '最新の状態に更新', 'data-act': '1', 'data-off': 'false', onclick: () => loadState(true) }))),
   el('section', { class: 'panel' }, el('h2', { text: '候補の編集' }), buildForm()),
   el('section', { class: 'panel' }, el('h2', { text: 'テスト送信と確認' }), el('div', { id: 'mail-candidate', 'data-state': 'loading' })),
   el('section', { class: 'panel' }, el('h2', { text: '切り替え' }), el('div', { id: 'mail-switch', 'data-state': 'loading' })),
   el('section', { class: 'panel' }, el('h2', { text: '直前の設定へ戻す' }), el('div', { id: 'mail-rollback', 'data-state': 'loading' })));
  app.replaceChildren(root);
 }
 // 初期設定の段階：setup-view.js の見出しの下へ区画だけを並べる（巻き戻しの区画は出さない）。
 function frameSetup(container) {
  root = el('div', { id: 'mail-settings', 'data-busy': 'false', 'data-mode': 'setup' },
   el('section', { class: 'panel' },
    el('h2', { text: 'メール送信設定' }),
    el('div', { class: 'notice' }, el('p', { text: '確認メールなどを送るSMTPサーバーを設定します。この設定が有効になるまで、最初の管理者を有効にできません。候補を保存すると、初期設定中のアカウントのアドレスへ確認メールを送ります。メールのリンクをこのブラウザーで開き、ボタンで受信を確認すると、設定が切り替わります。パスワードは保存後に表示できません。' })),
    el('p', { id: 'mail-status', class: 'tiny muted', role: 'status', 'aria-live': 'polite', hidden: true }), el('div', { id: 'mail-retry-area' })),
   el('section', { class: 'panel' }, el('h2', { text: '現在の設定' }), el('div', { id: 'mail-current', 'data-state': 'loading' }),
    el('p', {}, el('button', { id: 'mail-reload', type: 'button', class: 'compact', text: '最新の状態に更新', 'data-act': '1', 'data-off': 'false', onclick: () => loadState(true) }))),
   el('section', { class: 'panel' }, el('h2', { text: '候補の編集' }), buildForm()),
   el('section', { class: 'panel' }, el('h2', { text: 'テスト送信と確認' }), el('div', { id: 'mail-candidate', 'data-state': 'loading' })),
   el('section', { class: 'panel' }, el('h2', { text: '有効にする' }), el('div', { id: 'mail-switch', 'data-state': 'loading' })));
  container.replaceChildren(root);
 }

 // ---- 状態の読み込み ----
 // runSignal：run の途中で読み直すとき（続けて次の操作を送る）は run の signal を使い、controller を差し替えない。
 async function loadState(manual, runSignal) {
  const g = generation, c = runSignal ? null : new AbortController();
  if (c) { controller?.abort(); controller = c; }
  if (manual) setNotice('info', '最新の状態を確認しています。');
  try {
   const r = await call('state', undefined, runSignal ?? c.signal);
   if (g !== generation) return false;
   if (r.status === 401 || (setupMode && r.status === 403)) { ctxRef.unauthorized(); return false; } // 初期設定の例外が外れた（設定済み・期限切れ）ら初期設定の状態を読み直す
   if (r.status === 404) { loadFailed = !S; paintAll(); setNotice('error', FORBIDDEN); return false; }
   if (r.status !== 200 || !isState(r.json)) { loadFailed = !S; paintAll(); setNotice('error', r.status === 200 ? SHAPE : explain(r, 'state')); return false; }
   S = r.json; loadFailed = false;
   if (!S.candidate || !['draft', 'verified'].includes(S.candidate.revision.state)) testResult = null;
   prefill(); paintAll();
   if (manual) setNotice('ok', '最新の状態を表示しました。');
   return true;
  } catch (e) {
   if (g === generation && e.name !== 'AbortError') { loadFailed = !S; paintAll(); setNotice('error', '現在の設定を読み込めませんでした。' + FAIL); }
   return false;
  } finally { if (c && controller === c) controller = null; }
 }

 // ---- 操作の共通処理 ----
 // run: busy にして fn を実行する。fn は {ok, ...} を返す。二重クリックは busy で止める（POSTは1回だけ）。
 async function run(info, fn) {
  if (busy) return;
  const g = generation, c = new AbortController();
  controller?.abort(); controller = c; busy = true; setNotice('info', info);
  try { await fn(g, c.signal); }
  catch (e) {
   if (g !== generation) return;
   if (e && e.fail) setNotice('error', e.fail);
   else if (e && (e.name === 'NotAllowedError' || e.name === 'AbortError')) setNotice('error', '本人確認を中断しました。もう一度お試しください。');
   else if (e && e.name === 'InvalidStateError') setNotice('error', BAD_AUTHENTICATOR);
   else setNotice('error', FAIL);
  } finally {
   if (g === generation) { busy = false; if (controller === c) controller = null; if (root) paintAll(); }
  }
 }
 const fail = text => Object.assign(Error('fail'), { fail: text });

 // 再認証：reauth-options → assertion。assertionは呼び出し側が本体へ入れて送り、保持しない。
 async function reauthenticate(purpose, signal) {
  if (setupMode) return null; // 初期設定の限定セッション：再認証なし（本文に credential を入れない）
  if (!supported()) throw fail(UNSUPPORTED);
  const o = await call('reauth-options', { purpose }, signal);
  if (o.status === 401) { ctxRef.unauthorized(); throw fail(''); }
  if (o.status !== 200) throw fail(explain(o, 'reauth'));
  if (!keys(o.json, 'options,expiresAt') || !o.json.options || typeof o.json.options !== 'object' || !isDate(o.json.expiresAt)) throw fail(SHAPE);
  setNotice('info', '端末でパスキーによる本人確認を行ってください。');
  const credential = await navigator.credentials.get({ publicKey: PublicKeyCredential.parseRequestOptionsFromJSON(o.json.options), signal });
  if (!credential) throw fail('本人確認を完了できませんでした。もう一度お試しください。');
  return JSON.stringify(credential.toJSON());
 }

 // 本体の送信。通信そのものの失敗（結果不明）は同じ本文を保持して再送できるようにする。
 async function send(kind, action, body, g, signal) {
  let r;
  try { r = await call(action, body, signal); }
  catch (e) {
   if (g !== generation) throw e;
   if (e.name === 'AbortError') throw e;
   uncertain = { kind, action, body };
   throw fail('結果を確認できませんでした。反映済みかもしれません。「同じ操作をもう一度送る」を押すと、同じ操作番号で送り直します（二重には反映されません）。');
  }
  if (g !== generation) throw Object.assign(Error('stale'), { name: 'AbortError' });
  uncertain = null;
  if (r.status === 401 || (setupMode && r.status === 403)) { ctxRef.unauthorized(); throw fail(''); }
  return r;
 }
 async function afterConflict(r, g) {
  if (r.status === 409 || r.status === 404) { confirmRollback = false; await loadState(false); } // 古い画面の確認表示は閉じ、最新を見てからやり直してもらう
  return g === generation;
 }
 const newOperation = () => crypto.randomUUID();

 // ---- 各操作 ----
 // 保存に続けて確認メールを送る（再認証は保存の1回だけ。test-send は再認証なし）。保存が成功しなければ送らない。
 function saveAndSend() {
  if (busy) return;
  const host = root.querySelector('#mail-host').value.trim(), username = root.querySelector('#mail-username').value, password = root.querySelector('#mail-password').value;
  const from = root.querySelector('#mail-from-address').value.trim(), name = root.querySelector('#mail-from-name').value.trim();
  if (!host || !from || !name) { setNotice('error', 'ホスト名・差出人のアドレス・差出人名を入力してください。'); return; }
  if (!username.trim() && password) { setNotice('error', 'パスワードを使うときはユーザー名も入力してください。'); return; }
  const payload = { host, port: Number(root.querySelector('#mail-port').value), security: root.querySelector('#mail-security').value, username: username.trim(), password, fromAddress: from, fromDisplayName: name };
  return run('保存の本人確認をしています。', async (g, signal) => {
   const credential = await reauthenticate('draft', signal);
   if (g !== generation) return;
   setNotice('info', '候補を保存しています。');
   const body = credential === null ? { operationId: newOperation(), ...payload } : { operationId: newOperation(), credential, ...payload };
   const saved = await finishDraft(await send('draft', 'draft', body, g, signal), g, signal);
   if (saved) await finishTest(await send('test-send', 'test-send', testBody(saved), g, signal), g, true);
  });
 }
 // 保存できた候補の改訂ID。できていなければ例外（画面が古くなった場合は null）。
 async function finishDraft(r, g, signal) {
  if (r.status !== 200) { if (await afterConflict(r, g)) throw fail(explain(r, 'draft')); return null; }
  if (!keys(r.json, 'candidate') || !isRevision(r.json.candidate)) throw fail(SHAPE);
  root.querySelector('#mail-password').value = '';
  testResult = null; form.dirty = false; pendingVerify = pendingVerify && pendingVerify.revision === r.json.candidate.id ? pendingVerify : null;
  if (!await loadState(false, signal)) throw fail('候補は保存しましたが、最新の状態を読み込めませんでした。「最新の状態に更新」を押してください。');
  setNotice('info', '候補を保存しました。確認メールを送っています。');
  return r.json.candidate.id;
 }
 const testBody = revisionId => ({ operationId: newOperation(), revisionId });

 function testSend() {
  const c = S?.candidate;
  if (busy || !c || c.revision.state !== 'draft') return;
  return run('確認メールを送っています。', async (g, signal) => {
   await finishTest(await send('test-send', 'test-send', testBody(c.revision.id), g, signal), g, false);
  });
 }
 // saved：保存に続けて送った場合は、失敗しても候補が残っていることと再送の方法を添える。
 async function finishTest(r, g, saved) {
  if (r.status !== 200) { if (await afterConflict(r, g)) throw fail(explain(r, 'test-send')); return; }
  if (!keys(r.json, 'result,recipient,expiresAt') || typeof r.json.result !== 'string' || !/^[a-z-]{1,24}$/.test(r.json.result) || typeof r.json.recipient !== 'string' || !isDate(r.json.expiresAt)) throw fail(SHAPE);
  testResult = { code: r.json.result };
  await loadState(false);
  if (g !== generation) return;
  if (r.json.result === 'accepted') setNotice('ok', '確認メールを送りました。受信したメールのリンクを開き、「受信を確認して有効にする」を押してください。');
  else setNotice('error', saved ? (TEST[r.json.result] ?? '送信できませんでした。') + ' 候補は保存しました。「確認メールを再送」で送り直せます。' : 'テスト送信は成功しませんでした。');
 }

 // 受信の確認に続けて有効化する。verify の応答に expectedEpoch は無いので、状態を読み直してから activate を送る。
 function confirmAndActivate() {
  if (busy || !pendingVerify) return;
  const sent = pendingVerify;
  return run('確認しています。', async (g, signal) => {
   const r = await send('verify', 'verify', { revisionId: sent.revision, token: sent.token }, g, signal);
   if (r.status !== 200) {
    // リンクは無効・期限切れ・使用済み・別の操作者のどれでも同じ扱い。429以外は再利用できない。
    if (r.status !== 429) pendingVerify = null;
    if (r.status === 400) {
     // 応答が失われた後の再送などで、実は確認済みのことがある（トークンは一回限り）。読み直して確かめる。自動では有効にしない。
     await loadState(false, signal);
     const done = S?.candidate;
     if (done?.revision.id === sent.revision && activatable(done)) { testResult = null; throw fail(CONFIRMED); }
    } else await afterConflict(r, g);
    throw fail(explain(r, 'verify'));
   }
   if (!keys(r.json, 'candidate') || !isRevision(r.json.candidate)) throw fail(SHAPE);
   pendingVerify = null; testResult = null;
   if (!await loadState(false, signal)) throw fail('受信は確認済みですが、最新の状態を読み込めませんでした。「最新の状態に更新」を押してから、「この候補を有効にする」で有効にできます（確認後30分以内）。');
   const c = S.candidate;
   if (c?.revision.id !== sent.revision || !activatable(c)) throw fail('確認しましたが、有効にできる候補が見つからないため、切り替えていません。現在の設定と候補を確認してください。');
   const epoch = S.epoch;
   let credential;
   try { credential = await reauthenticate('activate', signal); }
   catch (e) {
    if (g !== generation || e?.fail === '') throw e; // 画面の離脱・ログアウト
    // 取消・失敗のどちらでも確認は済んでいる。取消以外は理由も添える。
    const why = e?.name === 'NotAllowedError' ? '' : e?.name === 'InvalidStateError' ? BAD_AUTHENTICATOR : e?.fail ?? FAIL;
    throw fail(why ? CONFIRMED + '（' + why + '）' : CONFIRMED);
   }
   if (g !== generation) return;
   setNotice('info', '切り替えています。');
   const body = credential === null ? { operationId: newOperation(), revisionId: sent.revision, expectedEpoch: epoch } : { operationId: newOperation(), credential, revisionId: sent.revision, expectedEpoch: epoch };
   await finishSwitch(await send('activate', 'activate', body, g, signal), g, SWITCHED);
  });
 }

 function activate() {
  const c = S?.candidate;
  if (busy || !c || !activatable(c)) return;
  const epoch = S.epoch, revisionId = c.revision.id;
  return run('切り替えの本人確認をしています。', async (g, signal) => {
   const credential = await reauthenticate('activate', signal);
   if (g !== generation) return;
   setNotice('info', '切り替えています。');
   const body = credential === null ? { operationId: newOperation(), revisionId, expectedEpoch: epoch } : { operationId: newOperation(), credential, revisionId, expectedEpoch: epoch };
   await finishSwitch(await send('activate', 'activate', body, g, signal), g, SWITCHED);
  });
 }
 function rollback() {
  if (busy || !S?.previous || !confirmRollback) return;
  const epoch = S.epoch;
  return run('巻き戻しの本人確認をしています。', async (g, signal) => {
   const credential = await reauthenticate('rollback', signal);
   if (g !== generation) return;
   setNotice('info', '直前の設定へ戻しています。');
   await finishSwitch(await send('rollback', 'rollback', { operationId: newOperation(), credential, expectedEpoch: epoch }, g, signal), g, '直前の設定へ戻しました。以後のメールはその設定で送られます。');
  });
 }
 async function finishSwitch(r, g, message) {
  if (r.status !== 200) { if (await afterConflict(r, g)) throw fail(explain(r, 'switch')); return; }
  if (!isState(r.json)) throw fail(SHAPE);
  S = r.json; confirmRollback = false; testResult = null; form.dirty = false;
  paintAll(); setNotice('ok', message);
  if (setupMode && S.status === 'active') ctxRef.activated?.(); // 初期設定：有効になったら次の段階（最初のキー登録）へ
 }

 // 結果不明の再送：同じ operationId・同じ本文。応答は元の操作と同じ処理で扱い、保存は確認メールの送信へ、確認は有効化へ続ける。
 function resend() {
  if (busy || !uncertain) return;
  const op = uncertain;
  // 確認の本文は改訂IDとトークンだけ（operationId なし）。同じ値で確認から有効化までをやり直す。
  if (op.kind === 'verify') { pendingVerify = { revision: op.body.revisionId, token: op.body.token }; return confirmAndActivate(); }
  return run('同じ操作を送り直しています。', async (g, signal) => {
   const r = await send(op.kind, op.action, op.body, g, signal);
   if (op.kind === 'draft') {
    const saved = await finishDraft(r, g, signal);
    if (saved) await finishTest(await send('test-send', 'test-send', testBody(saved), g, signal), g, true);
   }
   else if (op.kind === 'test-send') await finishTest(r, g, false);
   else if (op.kind === 'activate') await finishSwitch(r, g, SWITCHED);
   else if (op.kind === 'rollback') await finishSwitch(r, g, '直前の設定へ戻しました。以後のメールはその設定で送られます。');
  });
 }

 window.SemMailSettingsView = {
  route,
  // 表示中は、フォーカス復帰などの自動の再読込で入力中の内容を消さない（authentication.js が参照）。
  active: () => shown,
  busy: () => busy,
  reset,
  // ctx: { dateText, isAdmin, unauthorized(), setup?, activated?() }。setup=true は初期設定の段階（app は setup-view.js が用意した入れ物）。
  render(app, hash, ctx) {
   const supplied = query(hash);
   const hasLink = supplied.has('revision') || supplied.has('verify');
   setupMode = ctx.setup === true;
   if (hasLink) {
    // 受け取ったらすぐURLから消す（履歴・共有・Referer・再読込への残存を避ける）。ここでは消費しない。
    try { history.replaceState(history.state, '', location.pathname + location.search + (setupMode ? '#/account/setup' : '#/admin/mail')); } catch { /* 消せない環境でもトークンは表示しない */ }
    const revision = supplied.get('revision'), token = supplied.get('verify');
    pendingVerify = revision && token && GUID.test(revision) && TOKEN.test(token) ? { revision: revision.toLowerCase(), token } : null;
    if (!pendingVerify) notice = { kind: 'error', text: '確認リンクが正しくありません。テスト送信をやり直して、新しいメールのリンクを開いてください。' };
   }
   generation++; controller?.abort(); controller = null; busy = false; ctxRef = ctx; shown = true;
   if (setupMode) { frameSetup(app); paintAll(); loadState(false); return; }
   if (!ctx.isAdmin) {
    reset(); shown = false;
    app.replaceChildren(el('section', { class: 'panel', id: 'mail-forbidden' }, el('h1', { text: 'メール送信設定を表示できません' }), el('p', { role: 'alert', text: FORBIDDEN }), el('a', { href: '#/', text: 'イベント一覧へ戻る' })));
    return;
   }
   frame(app);
   paintAll();
   loadState(false);
  }
 };
})();
