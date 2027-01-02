'use strict';
// メール送信設定の管理画面（#/admin/mail。全体管理者のみ。設計：docs/runtime/MAIL-SETTINGS-REWORK-DESIGN.ja.md 2.8・4章・12章。接続契約 docs/runtime/MAIL-SETTINGS-API.ja.md）。
// 固定mockに該当画面は無いため、mockの既存DOM（breadcrumb・panel・notice・form-grid・compact-caption・field-status・actions・badge・primary）だけで構成する（setup-view.js と同じ方針）。
// 流れ（T61）：保存（submit）→ サーバーが SMTP接続確認（メールは送らない）→ 成功したら本人へ変更承認の確認メール → 承認画面（pending の要約）→ 理由を書いて承認（approve）→ 有効。
// 呼ぶAPIは /api/admin/mail-settings/{state, pending, reauth-options, submit, resend, approve} だけ（旧操作 draft／test-send／verify／activate／rollback は呼ばない）。実認証モードだけに配り、demoには出さない。
// 守ること：
// - パスワードは入力欄から送るだけ。画面・URL・console・保存領域へ出さず、応答にも無い。ユーザー名は応答が伏せ字なので入力欄へ戻さない（入れ直してもらう）。
// - 現在有効な設定の値（ホスト・差出人・ユーザー名・履歴・epoch）は表示しない（T60）。状態は「設定あり／なし」と最終確認日時だけ。入力欄にだけ、秘密でない値（ホスト・ポート・方式・差出人）を初期値として入れる（Q47=C）。
// - パスワード空欄の引き継ぎは、ホスト・ポート・暗号化方式・ユーザー名のすべてが現在と同じときだけ。違えばサーバーが 400 password を返す（12.1）。説明文とエラー表示はこの規則に合わせる。
// - 承認リンク（#/admin/mail?revision=…&approve=…）のトークンは受け取った時点でURLから消し、このクロージャのメモリだけで扱う。リンクを開いただけでは承認せず、ボタン操作で approve を呼ぶ。
// - 保存・承認はパスキー再認証（UV。用途 submit／approve）。reauth-options → assertion → 本体の順で、assertionは使い捨てて保持しない。再送（resend）は再認証なし。
// - operationId は操作ごとにGUID。結果不明（通信断）の再送は同じ operationId・同じ本文で行い、再認証を重ねない。承認は読み込み時点の epoch を expectedEpoch に付け、409なら最新を取り直す。
// - 承認の理由は必須（1〜500字。制御文字・書式文字などは不可）。承認画面には、保存した本人にだけ pending の要約（ホスト・ポート・方式・差出人。パスワード・ユーザー名なし）を出す。
// - エラーは固定の結果コード・HTTP状態から画面側の日本語に写す。サーバーの本文・入力値は表示しない。形式が違う応答は成功にしない。未接続・失敗を成功表示しない。
// - localStorage／sessionStorage・mockの模擬動作は使わない。
// 初期設定の段階（10章⑤・QMAIL1 案A）：setup-view.js が、運用者の端末へ表示したリンクから始めた初期設定（#/account/setup）の中で ctx.setup=true として呼ぶ。
// 同じAPIを初期設定用の限定セッションで使い、許されるのは初回設定（状態・承認待ち・保存・再送・承認）だけ。特権アカウントはまだパスキーを持たないため再認証はせず
// （本文に credential を入れない）、承認の理由も求めない（サーバーが固定語「初期設定」で記録する。本文に reason を入れない）。承認リンクは #/account/setup?revision=…&approve=… で届き、setup-view.js が受け取ってここへ渡す。
(() => {
 const ROUTE = /^#\/admin\/(?:mail|notifications)(?:\?|$)/;
 const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i, TOKEN = /^[A-Za-z0-9_-]{43}$/;
 const API = '/api/admin/mail-settings/';
 const PORTS = [587, 465, 2525];
 const REASON_MAX = 500;
 const REASON_SEMI = s => s.normalize('NFKC').includes(';'); // 監査の区切り「；」を作れる文字（；・﹔・; など）。区切り語の偽装を防ぐ
 const REASON_BAD = /[\p{Cc}\p{Cf}\p{Zl}\p{Zp}\p{Co}\p{Cn}\p{Cs}\p{Me}\u034F\uFE00-\uFE0F\u{E0100}-\u{E01EF}]/u; // サーバー（MailSettingsRules.Reason）が受け付けない文字（見えない結合文字を含む）。「；」とNFKCで「;」になる文字は下の REASON_SEMI で拒否
 const FAIL = '通信できませんでした。接続を確認して、もう一度お試しください。';
 const THROTTLED = '操作が多すぎます。しばらく待ってからお試しください。';
 const FORBIDDEN = 'メール送信設定を表示できません。全体管理者の権限が必要です。';
 const SHAPE = '応答の形式を確認できませんでした。成功としては扱いません。開き直してください。';
 const APPROVED = '変更を承認しました。以後のメールはこの設定で送られます。';
 const BAD_AUTHENTICATOR = 'この認証器では本人確認できませんでした。別の認証器でお試しください。';
 const UNSUPPORTED = 'この環境ではパスキーによる再認証ができません。対応するブラウザー・端末で、HTTPS接続の画面を開いてください。';
 const PASSWORD_RULE = 'パスワードを入力してください。ホスト名・ポート・暗号化方式・ユーザー名のどれかが現在の設定と違うとき、または現在の設定が無いときは、空欄のパスワードを引き継げません。';

 let generation = 0, controller = null, busy = false, shown = false;
 let S = null, loadFailed = false; // 最後に確認できた状態（検証済みの形式だけ）
 let P = null, pendingFailed = false; // 承認待ち（pending API。検証済みの形式だけ。null＝承認待ちなし）
 let last = null; // 直近の submit／resend の結果 {revisionId, stage, result, recipient, expiresAt}（画面を開き直すと消える）
 let approveLink = null; // {revision, token}：承認リンクから受け取った値（メモリだけ）
 let approveRejected = false; // 承認リンクが使えないとサーバーが答えた
 let approved = false; // この画面で承認できた
 let uncertain = null; // 結果不明の操作 {kind, action, body}：同じ本文で再送する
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
  S = null; loadFailed = false; P = null; pendingFailed = false; last = null; approveLink = null; approveRejected = false; approved = false; uncertain = null; notice = null; root = null; ctxRef = null; setupMode = false;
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
 // state API の形（PR-3 で previous・candidate・changedBy は返らなくなった。画面は status・epoch・changedAt・operatorAddress と active（入力欄の初期値）だけを使う）。
 const isRevision = r => keys(r, 'id,state,host,port,security,username,passwordSet,fromAddress,fromDisplayName,createdAt,verifiedAt') && typeof r.id === 'string' && GUID.test(r.id) &&
  ['draft', 'verified', 'superseded'].includes(r.state) && typeof r.host === 'string' && r.host.length <= 253 && PORTS.includes(r.port) && ['starttls', 'ssl'].includes(r.security) &&
  (r.username === null || (typeof r.username === 'string' && r.username.length <= 256)) && typeof r.passwordSet === 'boolean' &&
  typeof r.fromAddress === 'string' && r.fromAddress.length <= 254 && typeof r.fromDisplayName === 'string' && r.fromDisplayName.length <= 64 && typeof r.createdAt === 'string' && isDate(r.createdAt) && isDate(r.verifiedAt);
 const isState = v => keys(v, 'status,epoch,active,changedAt,operatorAddress') && ['active', 'unset'].includes(v.status) &&
  Number.isSafeInteger(v.epoch) && v.epoch >= 0 && (v.active === null || isRevision(v.active)) &&
  isDate(v.changedAt) && typeof v.operatorAddress === 'string' && v.operatorAddress.length <= 320;
 const isSummary = s => keys(s, 'host,port,security,fromAddress,fromDisplayName') && typeof s.host === 'string' && s.host.length <= 253 && PORTS.includes(s.port) && ['starttls', 'ssl'].includes(s.security) &&
  typeof s.fromAddress === 'string' && s.fromAddress.length <= 254 && typeof s.fromDisplayName === 'string' && s.fromDisplayName.length <= 64;
 // pending API の形：{pending: null | {state, revisionId, expiresAt, summary}}。other は値もIDも持たない。
 const isPending = v => keys(v, 'pending') && (v.pending === null || (keys(v.pending, 'state,revisionId,expiresAt,summary') && ['awaiting', 'expired', 'other'].includes(v.pending.state) &&
  (v.pending.revisionId === null || (typeof v.pending.revisionId === 'string' && GUID.test(v.pending.revisionId))) && isDate(v.pending.expiresAt) && (v.pending.summary === null || isSummary(v.pending.summary)) &&
  (v.pending.state !== 'awaiting' || (v.pending.revisionId !== null && v.pending.expiresAt !== null))));
 // submit／resend の応答：{revisionId, stage: check|send, result, recipient, expiresAt}
 const isSubmitted = v => keys(v, 'revisionId,stage,result,recipient,expiresAt') && typeof v.revisionId === 'string' && GUID.test(v.revisionId) && ['check', 'send'].includes(v.stage) &&
  typeof v.result === 'string' && /^[a-z-]{1,24}$/.test(v.result) && typeof v.recipient === 'string' && v.recipient.length <= 320 && isDate(v.expiresAt);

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
  username: 'ユーザー名を確認してください（256字以内）。', password: PASSWORD_RULE + '（1024字以内）',
  fromAddress: '差出人のアドレスを確認してください（表示名を含まないアドレス）。', fromDisplayName: '差出人名を確認してください（1〜64字。改行・制御文字・書式文字は使えません）。',
  reason: '理由を確認してください（1〜' + REASON_MAX + '字。絵文字や一部の漢字は2字と数えます。改行・制御文字・書式文字、セミコロン（；と ;）は使えません）。',
  body: '入力内容を確認してください。', operationId: '操作番号を確認できませんでした。開き直してください。', credential: '本人確認（パスキー）を確認できませんでした。もう一度お試しください。',
  revisionId: '対象の候補を確認できませんでした。最新の状態を確認してください。', token: '承認リンクが正しくありません。保存または再送をやり直してください。', expectedEpoch: '設定の版を確認できませんでした。最新の状態を確認してください。',
  purpose: '本人確認の用途を確認できませんでした。'
 };
 const CONFLICT = {
  expectedEpoch: '設定は他の操作で更新されています。最新の状態を表示しました。確認のうえ、もう一度操作してください。',
  operationId: 'この操作番号は別の内容で使用済みです。最新の状態を表示しました。もう一度操作してください。',
  'not-candidate': 'この変更は承認待ちの候補ではありません（別の保存で置き換わったか、保存した本人の操作ではありません）。最新の状態を表示しました。'
 };
 // 接続確認（メールは送らない）の失敗と、確認メール送信の失敗。どちらも有効な設定は変わらない。
 const CHECK = {
  'address-rejected': '接続先として許可されないアドレス（社内・ループバック等の内部ネットワークなど）か、名前を解決できませんでした。ホスト名と、公開のSMTPサーバーであることを確認してください。',
  'connect-failed': 'SMTPサーバーへ接続できませんでした。ホスト・ポート・ネットワークを確認してください。', 'tls-failed': '暗号化接続（TLS）を確立できませんでした。接続方式・ポート・サーバー証明書を確認してください。',
  'auth-failed': 'SMTPサーバーの認証に失敗しました。ユーザー名とパスワードを確認してください。', timeout: '時間内に完了しませんでした。ホスト・ポートを確認してください。',
  checking: '接続確認の結果を確認できませんでした。「接続確認と確認メールをやり直す」を押してください。'
 };
 const SEND = {
  'address-rejected': '送信先（あなたのアドレス）がSMTPサーバーに拒否されたか、接続先として許可されないアドレスです。', 'connect-failed': '確認メールの送信でSMTPサーバーへ接続できませんでした。',
  'tls-failed': '確認メールの送信で暗号化接続（TLS）を確立できませんでした。', 'auth-failed': '確認メールの送信でSMTPサーバーの認証に失敗しました。', rejected: 'SMTPサーバーに送信を拒否されました。差出人のアドレス等を確認してください。',
  timeout: '時間内に完了しませんでした。メールが届いていても、そのリンクは使えないことがあります。やり直してください。', sending: '送信の結果を確認できませんでした。メールが届いていても、そのリンクは使えないことがあります。やり直してください。'
 };
 function explain(r, what) {
  const code = codeOf(r);
  if (r.status === 429) return what === 'submit' || what === 'resend' ? '接続確認・確認メールの上限（1時間に5回）に達しました。しばらく待ってからお試しください。' : THROTTLED;
  if (r.status === 403) return setupMode ? '初期設定の手続きでは、この操作はできません（メール送信設定が既にある、または手続きの期限が過ぎました）。' : 'この操作は通常のログインで行ってください。';
  if (r.status === 404) return FORBIDDEN;
  if (r.status === 409) return CONFLICT[code] ?? 'この変更は承認できる状態ではありません。最新の状態を表示しました。保存からやり直してください。';
  if (r.status === 400) {
   if (code === 'approval') return '承認リンクが無効・期限切れ・使用済みか、確認メールを受け取った本人の操作ではありません。保存または「接続確認と確認メールをやり直す」から新しいメールを受け取ってください。';
   if (code === 'reauthentication') return '本人確認（パスキー）を完了できませんでした。もう一度お試しください。';
   if (code && FIELD[code]) return FIELD[code];
   return '操作を完了できませんでした。本人確認（パスキー）をやり直してください。';
  }
  return '操作を完了できませんでした。時間をおいてお試しください。';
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
  if (uncertain) retry.append(el('button', { id: 'mail-retry', type: 'button', class: 'compact', text: '同じ操作をもう一度送る', onclick: retryUncertain }));
  root.dataset.busy = busy ? 'true' : 'false';
  for (const b of root.querySelectorAll('button[data-act]')) b.disabled = busy || b.dataset.off === 'true';
  const r = root.querySelector('#mail-retry'); if (r) r.disabled = busy;
  paintVisibility();
 }
 const SECURITY = { starttls: 'STARTTLS', ssl: '暗黙のTLS' };
 // 承認する変更の要約。パスワード・ユーザー名は出さない（pending の summary に無い）。
 const summaryList = s => el('ul', { class: 'tiny', id: 'mail-approve-summary' },
  el('li', { text: 'ホスト：' + s.host }), el('li', { text: 'ポート・接続方式：' + s.port + '／' + SECURITY[s.security] }),
  el('li', { text: '差出人：' + s.fromDisplayName + ' <' + s.fromAddress + '>' }));

 // 状態：「設定されている／いない」と最終確認日時だけ（T60）。値・履歴・epoch・操作者は出さない。
 function paintSummary() {
  const box = root.querySelector('#mail-summary');
  box.replaceChildren();
  if (!S) {
   box.dataset.state = loadFailed ? 'error' : 'loading';
   box.append(loadFailed ? el('p', { role: 'alert', class: 'error', text: '現在の状態を確認できませんでした。何も設定されていないという意味ではありません。「最新の状態に更新」を押してください。' }) : el('p', { role: 'status', text: '現在の状態を確認しています。' }));
   return;
  }
  box.dataset.state = S.status;
  if (S.status === 'unset') box.append(el('p', { text: 'メール送信設定がありません。この状態では確認メールなどを送れません。下の「設定の変更」から設定してください。' }));
  else {
   box.append(el('p', {}, el('span', { class: 'badge', text: '設定されています' })));
   box.append(el('p', { class: 'tiny muted', id: 'mail-confirmed-at', text: '最終確認（承認）：' + (S.changedAt ? when(S.changedAt) : '—') }));
  }
 }

 // 承認待ち。接続確認・確認メールの失敗は直近の応答（last）からだけ表示できる（再読込後は「承認待ちなし」。2.2）。
 function pendingKind() {
  if (pendingFailed && !P) return 'error';
  if (P) return P.state;
  if (last && last.stage === 'check') return 'check-failed';
  if (last && last.stage === 'send' && last.result !== 'accepted') return 'send-failed';
  return 'none';
 }
 const resendTarget = () => (P && P.state !== 'other' && P.summary !== null ? P.revisionId : null) ?? ((!P && last && last.stage && !(last.stage === 'send' && last.result === 'accepted')) ? last.revisionId : null);
 function paintPending() {
  const box = root.querySelector('#mail-pending');
  box.replaceChildren();
  if (!S) { box.dataset.state = 'loading'; return; }
  const kind = pendingKind();
  box.dataset.state = kind;
  const resend = () => {
   const id = resendTarget();
   return id ? el('p', {}, el('button', { id: 'mail-resend', type: 'button', class: 'compact', text: '接続確認と確認メールをやり直す', 'data-act': '1', 'data-off': 'false', onclick: () => resendMail(id) })) : null;
  };
  if (kind === 'error') box.append(el('p', { class: 'error', role: 'alert', text: '承認待ちの状態を確認できませんでした。承認待ちが無いという意味ではありません。「最新の状態に更新」を押してください。' }));
  else if (kind === 'awaiting') {
   box.append(el('p', {}, el('span', { class: 'badge', text: '承認待ち' })),
    el('p', { class: 'tiny', text: '確認メールを送りました（宛先：' + (S.operatorAddress ? S.operatorAddress : 'あなた自身のアドレス') + '）。メールのリンクを開き、理由を書いて承認してください。承認するまでは今の設定のままです。' }));
   if (P.expiresAt) box.append(el('p', { class: 'tiny', id: 'mail-pending-expires', text: 'リンクの期限：' + when(P.expiresAt) }));
   box.append(resend());
   if (!setupMode && P.revisionId) box.append(el('p', {}, el('button', { id: 'mail-cancel', type: 'button', class: 'compact', text: 'この変更を取りやめて元に戻す', 'data-act': '1', 'data-off': 'false', onclick: () => cancelPending(P.revisionId) }), el('span', { class: 'tiny muted', text: ' 今の設定のまま変わらず、確認メールのリンクは使えなくなります。' })));
  } else if (kind === 'expired') box.append(el('p', {}, el('span', { class: 'badge', text: '期限切れ' })), el('p', { class: 'error', role: 'alert', text: '承認リンクの期限（30分）が過ぎました。今の設定のままです。「接続確認と確認メールをやり直す」で新しいメールを受け取ってください。' }), resend());
  else if (kind === 'other') box.append(el('p', {}, el('span', { class: 'badge', text: '別の管理者が変更中' })), el('p', { class: 'tiny', text: '別の管理者が変更を進めています。内容は表示されず、承認できるのは保存した本人だけです。あなたが保存すると、その変更は置き換わります。' }));
  else if (kind === 'check-failed') box.append(el('p', {}, el('span', { class: 'badge', text: '接続確認に失敗' })),
   el('p', { id: 'mail-pending-result', class: 'error', role: 'alert', text: (CHECK[last.result] ?? '接続確認に失敗しました。') + ' 確認メールは送っていません。今の設定のままです。' }), resend());
  else if (kind === 'send-failed') box.append(el('p', {}, el('span', { class: 'badge', text: '確認メールを送れませんでした' })),
   el('p', { id: 'mail-pending-result', class: 'error', role: 'alert', text: (SEND[last.result] ?? '確認メールを送れませんでした。') + ' 承認できる状態ではありません。今の設定のままです。' }), resend());
  else box.append(el('p', { class: 'tiny muted', text: '承認待ちの変更はありません。確認メールが届いていない場合は、もう一度保存してください。' }));
 }

 // 変更の承認（承認リンクから開いたときだけ表示）。リンクを開いただけでは承認しない。
 function approveKind() {
  if (approved) return 'done';
  if (!S) return 'loading';
  if (approveRejected || !approveLink) return 'rejected';
  if (pendingFailed && !P) return 'rejected';
  if (!P || P.state !== 'awaiting' || P.revisionId !== approveLink.revision || P.summary === null) return 'rejected';
  return 'ready';
 }
 function paintApprove() {
  const panel = root.querySelector('#mail-approve-panel'), box = root.querySelector('#mail-approve');
  box.replaceChildren();
  if (!approveLink && !approved && !approveRejected) { panel.hidden = true; box.dataset.state = 'none'; return; }
  panel.hidden = false;
  const kind = approveKind();
  box.dataset.state = kind;
  if (kind === 'loading') { box.append(el('p', { role: 'status', text: '承認する変更を確認しています。' })); return; }
  if (kind === 'done') { box.append(el('p', { id: 'mail-approve-done', role: 'status', text: APPROVED })); return; }
  if (kind === 'rejected') {
   box.append(el('p', { id: 'mail-approve-rejected', class: 'error', role: 'alert', text: '承認できません。リンクが無効・期限切れ・使用済みか、確認メールを受け取った本人（保存した管理者）がログインしていません。保存または「接続確認と確認メールをやり直す」から新しいメールのリンクを開いてください。' }));
   return;
  }
  const reason = el('input', { id: 'mail-approve-reason', name: 'Reason', type: 'text', maxlength: REASON_MAX, autocomplete: 'off', spellcheck: 'false', 'aria-describedby': 'mail-approve-reason-help', oninput: syncApprove });
  box.append(el('div', { class: 'notice', id: 'mail-approve-intro' }, el('p', { text: setupMode ? '確認メールのリンクから開きました。次の内容に切り替えます。初期設定を進めているこのブラウザーで下のボタンを押すと、この設定を有効にします（理由は「初期設定」として記録されます）。リンクを開いただけでは承認されません。' : '確認メールのリンクから開きました。次の内容に切り替えます。理由を書き、保存した本人であることをパスキーで確認すると、この設定を有効にします。リンクを開いただけでは承認されません。' })),
   P.summary ? summaryList(P.summary) : null, el('p', { class: 'tiny muted', text: 'パスワードとユーザー名は表示しません。' }));
  if (!setupMode) box.append(el('label', {}, el('span', { class: 'compact-caption' }, '承認の理由', el('span', { class: 'field-status required', text: '必須' })), reason),
   el('p', { class: 'tiny muted', id: 'mail-approve-reason-help', text: '理由は監査記録に残り、全体管理者が閲覧できます。パスワードなどの秘密は書かないでください（1〜' + REASON_MAX + '字）。' }));
  box.append(el('p', {}, el('button', { id: 'mail-approve-run', type: 'button', class: 'primary', text: setupMode ? '変更を承認して有効にする' : '変更を承認して有効にする（パスキーで確認）', 'data-act': '1', 'data-off': canSubmit() ? 'false' : 'true', disabled: !canSubmit(), onclick: approve })));
  if (!canSubmit()) box.append(el('p', { class: 'error', role: 'alert', text: UNSUPPORTED }));
 }
 const syncApprove = () => { /* 理由の入力は送信時に読む（保持しない） */ };
 // サービス管理の画面では「状態」と「承認待ち」の区画を常設しない（2026-12-30 指示）。読み込み失敗・接続確認／確認メールの失敗・承認待ち・期限切れなど、利用者が対処に要る場面だけ区画を出す。
 function paintVisibility() {
  const sp = root.querySelector('#mail-summary-panel'), pp = root.querySelector('#mail-pending-panel');
  if (sp) sp.hidden = !(root.querySelector('#mail-summary').dataset.state === 'error' || root.querySelector('#mail-pending').dataset.state === 'error' || notice?.kind === 'error');
  if (pp) pp.hidden = !['awaiting', 'error', 'check-failed', 'send-failed'].includes(root.querySelector('#mail-pending').dataset.state); // 承認待ち（確認メールのリンクをまだ開いていない）と、保存した直後の失敗の表示のときだけ出す（QUI3）
 }
 function paintAll() { paintSummary(); paintPending(); paintApprove(); paintNotice(); paintVisibility(); }

 // ---- 設定の変更フォーム（入力欄は一度だけ作り、状態の再取得では上書きしない） ----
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
  const edit = () => { form.dirty = true; form.host = host.value; form.port = port.value; form.security = security.value; form.username = username.value; form.fromAddress = from.value; form.fromDisplayName = name.value; if (uncertain?.kind === 'submit') { uncertain = null; paintNotice(); } };
  for (const e of [host, port, security, username, password, from, name]) e.addEventListener('input', edit);
  const f = el('form', { id: 'mail-form', novalidate: true, autocomplete: 'off', onsubmit: e => { e.preventDefault(); saveAndSubmit(); } },
   el('div', { class: 'form-grid' },
    field('ホスト名', 'mail-host', host, 'wide'), field('ポート', 'mail-port', port), field('接続方式', 'mail-security', security),
    field('ユーザー名', 'mail-username', username, null, false), field('パスワード', 'mail-password', password, null, false),
    field('差出人のアドレス', 'mail-from-address', from), field('差出人名', 'mail-from-name', name)),
   el('p', { class: 'tiny muted', id: 'mail-form-help', text: setupMode
    ? 'ユーザー名が空なら認証なしで送ります。パスワードは入力するだけで、表示も保存済みの値の確認もできません。IPアドレスは使えません。'
    : 'ホスト・ポート・接続方式・差出人は、現在の設定を初期値として入れています（パスワードは入っていません）。ユーザー名が空なら認証なしで送ります。保存済みのユーザー名は表示できないため、認証を使うときは入れ直してください。ホスト名・ポート・暗号化方式・ユーザー名のどれかを変えるときは、パスワードも必ず入力してください（空欄のままでは現在のパスワードは引き継がれず、保存できません）。この4つがすべて現在の設定と同じで、パスワードを空欄にしたときだけ、現在のパスワードを引き継ぎます。IPアドレスは使えません。' }),
   el('p', {}, el('button', { id: 'mail-save', type: 'submit', class: 'primary', text: setupMode ? '保存して接続を確認する' : '保存して接続を確認する（パスキーで確認）', 'data-act': '1', 'data-off': canSubmit() ? 'false' : 'true', disabled: !canSubmit() })),
   el('p', { class: 'tiny muted', text: '保存するとまずSMTPサーバーへの接続を確認します（この段階ではメールを送りません）。成功したら、あなた自身のアドレスへ変更承認の確認メールを送ります。失敗したときは、今の設定のままです。' }));
  if (!canSubmit()) f.append(el('p', { class: 'error', role: 'alert', text: UNSUPPORTED }));
  return f;
 }
 // 入力欄の初期値：秘密でない現在値（ホスト・ポート・接続方式・差出人。Q47=C）。ユーザー名は応答が伏せ字なので入れない。パスワードは入れない。
 function prefill() {
  if (form.dirty || !S?.active) return;
  const r = S.active;
  form.host = r.host; form.port = String(r.port); form.security = r.security; form.fromAddress = r.fromAddress; form.fromDisplayName = r.fromDisplayName; form.username = '';
  const set = (id, v) => { const e = root.querySelector(id); if (e) e.value = v; };
  set('#mail-host', form.host); set('#mail-port', form.port); set('#mail-security', form.security); set('#mail-username', ''); set('#mail-from-address', form.fromAddress); set('#mail-from-name', form.fromDisplayName);
 }

 const approveSection = () => el('section', { class: 'panel', id: 'mail-approve-panel', hidden: true }, el('h2', { text: '変更の承認' }), el('div', { id: 'mail-approve', 'data-state': 'none' }));
 function frame(app) {
  root = el('div', { class: 'preview-page', id: 'mail-settings', 'data-busy': 'false' },
   ctxRef.frame ? null : el('div', { class: 'breadcrumb' }, el('a', { href: '#/', text: 'イベント一覧' }), ' / ', el('a', { href: '#/admin/service', text: 'サービス管理' }), ' / メールSMTP設定'),
   approveSection(),
   el('section', { class: 'panel', id: 'mail-summary-panel', hidden: true }, el('h2', { text: '状態' }), el('div', { id: 'mail-summary', 'data-state': 'loading' }),
    el('p', {}, el('button', { id: 'mail-reload', type: 'button', class: 'compact', text: '最新の状態に更新', 'data-act': '1', 'data-off': 'false', onclick: () => loadAll(true) }))),
   el('section', { class: 'panel', id: 'mail-settings-frame' },
    el(ctxRef.frame ? 'h2' : 'h1', { text: 'メールSMTP設定' }),
    el('p', { id: 'mail-status', class: 'tiny muted', role: 'status', 'aria-live': 'polite', hidden: true }), el('div', { id: 'mail-retry-area' }), buildForm()),
   el('section', { class: 'panel', id: 'mail-pending-panel', hidden: true }, el('div', { id: 'mail-pending', 'data-state': 'loading' })));
  app.replaceChildren(root);
 }
 // 初期設定の段階：setup-view.js の見出しの下へ区画だけを並べる。
 function frameSetup(container) {
  root = el('div', { id: 'mail-settings', 'data-busy': 'false', 'data-mode': 'setup' },
   el('section', { class: 'panel' },
    el('h2', { text: 'メール送信設定' }),
    el('div', { class: 'notice' }, el('p', { text: '確認メールなどを送るSMTPサーバーを設定します。この設定が有効になるまで、最初の管理者を有効にできません。保存するとSMTP接続を確認し（メールは送りません）、成功したら初期設定中のアカウントのアドレスへ確認メールを送ります。メールのリンクをこのブラウザーで開き、ボタンで承認すると、設定が切り替わります。パスワードは保存後に表示できません。' })),
    el('p', { id: 'mail-status', class: 'tiny muted', role: 'status', 'aria-live': 'polite', hidden: true }), el('div', { id: 'mail-retry-area' })),
   approveSection(),
   el('section', { class: 'panel' }, el('h2', { text: '状態' }), el('div', { id: 'mail-summary', 'data-state': 'loading' }),
    el('p', {}, el('button', { id: 'mail-reload', type: 'button', class: 'compact', text: '最新の状態に更新', 'data-act': '1', 'data-off': 'false', onclick: () => loadAll(true) }))),
   el('section', { class: 'panel' }, el('h2', { text: '設定の変更' }), buildForm()),
   el('section', { class: 'panel' }, el('h2', { text: '承認待ち' }), el('div', { id: 'mail-pending', 'data-state': 'loading' })));
  container.replaceChildren(root);
 }

 // ---- 状態の読み込み ----
 // runSignal：run の途中で読み直すとき（続けて次の操作を送る）は run の signal を使い、controller を差し替えない。
 // state と pending を続けて読む。state が読めなければ pending は読まない。pending の失敗は承認待ちの区画にだけ出し、「承認待ちなし」とは見せない。
 async function loadAll(manual, runSignal) {
  const g = generation, c = runSignal ? null : new AbortController();
  if (c) { controller?.abort(); controller = c; }
  const signal = runSignal ?? c.signal;
  if (manual) setNotice('info', '最新の状態を確認しています。');
  try {
   const r = await call('state', undefined, signal);
   if (g !== generation) return false;
   if (r.status === 401 || (setupMode && r.status === 403)) { ctxRef.unauthorized(); return false; } // 初期設定の例外が外れた（設定済み・期限切れ）ら初期設定の状態を読み直す
   if (r.status === 404) { loadFailed = !S; paintAll(); setNotice('error', FORBIDDEN); return false; }
   if (r.status !== 200 || !isState(r.json)) { loadFailed = !S; paintAll(); setNotice('error', r.status === 200 ? SHAPE : explain(r, 'state')); return false; }
   S = r.json; loadFailed = false;
   const q = await call('pending', undefined, signal);
   if (g !== generation) return false;
   if (q.status === 401 || (setupMode && q.status === 403)) { ctxRef.unauthorized(); return false; }
   if (q.status === 200 && isPending(q.json)) { P = q.json.pending; pendingFailed = false; if (P && P.state === 'awaiting') last = last && last.revisionId === P.revisionId ? last : null; }
   else { pendingFailed = true; P = null; }
   if (pendingFailed) { prefill(); paintAll(); setNotice('error', q.status === 200 ? SHAPE : '承認待ちの状態を読み込めませんでした。' + (q.status === 200 ? '' : explain(q, 'pending'))); return false; }
   prefill(); paintAll();
   if (manual) setNotice('ok', '最新の状態を表示しました。');
   return true;
  } catch (e) {
   if (g === generation && e.name !== 'AbortError') { loadFailed = !S; if (S) pendingFailed = true; paintAll(); setNotice('error', '現在の状態を読み込めませんでした。' + FAIL); }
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
  // 5xx：保存のあとの後続の処理（接続確認の記録など）で失敗した可能性があり、反映済みかもしれない。通信切れと同じく、同じ操作番号で送り直す。
  if (r.status >= 500) {
   uncertain = { kind, action, body };
   throw fail('結果を確認できませんでした。反映済みかもしれません。「同じ操作をもう一度送る」を押すと、同じ操作番号で送り直します（二重には反映されません）。');
  }
  uncertain = null;
  if (r.status === 401 || (setupMode && r.status === 403)) { ctxRef.unauthorized(); throw fail(''); }
  return r;
 }
 async function afterConflict(r, g) {
  if (r.status === 409 || r.status === 404) await loadAll(false); // 最新を見てからやり直してもらう
  return g === generation;
 }
 const newOperation = () => crypto.randomUUID();
 const withCredential = (credential, body) => credential === null ? body : { operationId: body.operationId, credential, ...body };

 // ---- 各操作 ----
 // 保存（submit）：再認証は1回。サーバーが接続確認→確認メール送信まで続けて行い、段階と結果コードを返す。
 function saveAndSubmit() {
  if (busy) return;
  const host = root.querySelector('#mail-host').value.trim(), username = root.querySelector('#mail-username').value, password = root.querySelector('#mail-password').value;
  const from = root.querySelector('#mail-from-address').value.trim(), name = root.querySelector('#mail-from-name').value.trim();
  if (!host || !from || !name) { setNotice('error', 'ホスト名・差出人のアドレス・差出人名を入力してください。'); return; }
  if (!username.trim() && password) { setNotice('error', 'パスワードを使うときはユーザー名も入力してください。'); return; }
  const payload = { host, port: Number(root.querySelector('#mail-port').value), security: root.querySelector('#mail-security').value, username: username.trim(), password, fromAddress: from, fromDisplayName: name };
  return run('保存の本人確認をしています。', async (g, signal) => {
   const credential = await reauthenticate('submit', signal);
   if (g !== generation) return;
   setNotice('info', '保存して、SMTPサーバーへの接続を確認しています。');
   const body = withCredential(credential, { operationId: newOperation(), ...payload });
   await finishSubmit(await send('submit', 'submit', body, g, signal), g, signal, 'submit');
  });
 }
 // 接続確認と確認メール送信の結果。stage=check の失敗では確認メールは送られず、有効な設定は変わらない。
 async function finishSubmit(r, g, signal, what) {
  if (r.status !== 200) { if (await afterConflict(r, g)) throw fail(explain(r, what)); return; }
  if (!isSubmitted(r.json)) throw fail(SHAPE);
  root.querySelector('#mail-password').value = '';
  form.dirty = false; approveRejected = false;
  last = { revisionId: r.json.revisionId, stage: r.json.stage, result: r.json.result, recipient: r.json.recipient, expiresAt: r.json.expiresAt };
  await loadAll(false, signal);
  if (g !== generation) return;
  if (last.stage === 'send' && last.result === 'accepted') setNotice('ok', '接続を確認し、確認メールを送りました。受信したメールのリンクを開き、理由を書いて承認してください。承認するまでは今の設定のままです。');
  else if (last.stage === 'check') setNotice('error', '接続確認に失敗しました。確認メールは送っていません。今の設定のままです。');
  else setNotice('error', '接続は確認できましたが、確認メールを送れませんでした。今の設定のままです。「接続確認と確認メールをやり直す」で再試行できます。');
 }

 // やり直し（resend）：同じ候補で接続確認から。再認証は求めない（保存時に確認済み。宛先は本人だけ）。
 function resendMail(revisionId) {
  if (busy || !revisionId) return;
  return run('接続を確認しています。', async (g, signal) => {
   await finishSubmit(await send('resend', 'resend', { operationId: newOperation(), revisionId }, g, signal), g, signal, 'resend');
  });
 }

 // 承認待ちの変更を取りやめる（保存した本人だけ）。今の有効な設定は変えず、確認メールのリンクを無効にする。
 function cancelPending(revisionId) {
  if (busy || !revisionId) return;
  return run('変更を取りやめています。', async (g, signal) => {
   const r = await send('cancel', 'cancel', { operationId: newOperation(), revisionId }, g, signal);
   if (r.status !== 200) { if (await afterConflict(r, g)) throw fail(explain(r, 'cancel')); return; }
   if (!isState(r.json)) throw fail(SHAPE);
   last = null; approveRejected = false;
   await loadAll(false, signal);
   if (g !== generation) return;
   setNotice('ok', '変更を取りやめました。メール送信設定は元のままです。');
  });
 }

 // 承認：理由（必須。初期設定は固定語なので送らない）とパスキー再認証のうえ approve。トークンはメモリのものだけを送る。
 function approve() {
  if (busy || !approveLink || approveKind() !== 'ready') return;
  const sent = approveLink, epoch = S.epoch;
  let reason = '';
  if (!setupMode) {
   reason = (root.querySelector('#mail-approve-reason')?.value ?? '').trim();
   if (!reason) { setNotice('error', '承認の理由を入力してください。'); return; }
   if (reason.length > REASON_MAX || REASON_BAD.test(reason) || REASON_SEMI(reason)) { setNotice('error', FIELD.reason); return; }
  }
  return run('承認の本人確認をしています。', async (g, signal) => {
   const credential = await reauthenticate('approve', signal);
   if (g !== generation) return;
   setNotice('info', '承認しています。');
   const base = { operationId: newOperation(), revisionId: sent.revision, token: sent.token, expectedEpoch: epoch };
   const body = credential === null ? base : { operationId: base.operationId, credential, revisionId: base.revisionId, token: base.token, reason, expectedEpoch: epoch };
   await finishApprove(await send('approve', 'approve', body, g, signal), g, signal);
  });
 }
 async function finishApprove(r, g, signal) {
  if (r.status !== 200) {
   // 承認の拒否（期限・使用済み・他人）はリンクが使えない。409・再認証の失敗は承認のトランザクションごと巻き戻る（トークンは消費されない）ので、リンクは残して再操作できる。
   if (r.status === 400 && codeOf(r) === 'approval') { approveRejected = true; approveLink = null; await loadAll(false, signal); }
   else if (await afterConflict(r, g) === false) return;
   throw fail(explain(r, 'approve'));
  }
  if (!isState(r.json)) throw fail(SHAPE);
  S = r.json; approveLink = null; approveRejected = false; approved = true; last = null; form.dirty = false;
  const reasonBox = root.querySelector('#mail-approve-reason'); if (reasonBox) reasonBox.value = '';
  await loadAll(false, signal);
  if (g !== generation) return;
  prefill(); paintAll(); setNotice('ok', APPROVED);
  if (setupMode && S.status === 'active') ctxRef.activated?.(); // 初期設定：有効になったら次の段階（最初のキー登録）へ
 }

 // 結果不明の再送：同じ operationId・同じ本文。応答は元の操作と同じ処理で扱う。
 function retryUncertain() {
  if (busy || !uncertain) return;
  const op = uncertain;
  return run('同じ操作を送り直しています。', async (g, signal) => {
   const r = await send(op.kind, op.action, op.body, g, signal);
   if (op.kind === 'approve') await finishApprove(r, g, signal);
   else if (op.kind === 'cancel') { if (r.status !== 200 || !isState(r.json)) throw fail(explain(r, 'cancel')); last = null; await loadAll(false, signal); setNotice('ok', '変更を取りやめました。メール送信設定は元のままです。'); }
   else await finishSubmit(r, g, signal, op.kind);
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
   const hasLink = supplied.has('revision') || supplied.has('approve') || supplied.has('verify');
   setupMode = ctx.setup === true;
   if (hasLink) {
    // 受け取ったらすぐURLから消す（履歴・共有・Referer・再読込への残存を避ける）。ここでは承認しない。
    try { history.replaceState(history.state, '', location.pathname + location.search + (setupMode ? '#/account/setup' : ctx.frame ? '#/admin/notifications' : '#/admin/mail')); } catch { /* 消せない環境でもトークンは表示しない */ }
    const revision = supplied.get('revision'), token = supplied.get('approve');
    approveLink = revision && token && GUID.test(revision) && TOKEN.test(token) ? { revision: revision.toLowerCase(), token } : null;
    approveRejected = !approveLink; approved = false; last = null;
    if (!approveLink) notice = { kind: 'error', text: supplied.has('verify') && !supplied.has('approve') ? 'この確認リンクは古い形式のため使えません。保存からやり直して、新しい承認メールのリンクを開いてください。' : '承認リンクが正しくありません。保存または「接続確認と確認メールをやり直す」から、新しいメールのリンクを開いてください。' };
   }
   generation++; controller?.abort(); controller = null; busy = false; ctxRef = ctx; shown = true;
   if (setupMode) { frameSetup(app); paintAll(); loadAll(false); return; }
   if (!ctx.isAdmin) {
    reset(); shown = false;
    app.replaceChildren(el('section', { class: 'panel', id: 'mail-forbidden' }, el('h1', { text: 'メール送信設定を表示できません' }), el('p', { role: 'alert', text: FORBIDDEN }), el('a', { href: '#/', text: 'イベント一覧へ戻る' })));
    return;
   }
   frame(app);
   paintAll();
   loadAll(false);
  }
 };
})();
