'use strict';
// 「許可資格情報（allowCredentials）に仮想認証器の鍵が1つも無い」get() を、決定的にNotAllowedErrorで終わらせる検査用の補助。
// メール指定のlogin-optionsは、未登録・無効・鍵なしの宛先にも擬似の許可資格情報を返す（#322。アカウントの有無を推測させない）。
// 実ブラウザーはこのとき「一致するパスキーがありません」の案内を出し、利用者が閉じるか options の timeout（標準60秒）まで get() が保留される。
// 仮想認証器はその間応答しないため、検査が「画面が失敗表示に変わる」のを待つと環境の速さ次第で10秒を超えて不安定になる。
// そこで検査では、一致する鍵が無い get() を利用者が閉じた場合と同じNotAllowedErrorで即座に終わらせる（製品の挙動・時限は変えない）。
// 一致する鍵がある・許可資格情報が空（discoverable）の get() は、そのまま本物の仮想認証器へ渡す。呼び出し側は goto の後（JSが作り直された後）で呼ぶ。
module.exports = async function rejectUnmatched(d) {
 const ids = (await d.cdp.send('WebAuthn.getCredentials', { authenticatorId: d.authenticator })).credentials.map(c => c.credentialId);
 await d.page.evaluate(ids => {
  const norm = s => String(s).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
  window.__semOwnCredentialIds = new Set(ids.map(norm));
  if (window.__semNoMatchInstalled) return;
  window.__semNoMatchInstalled = true;
  const original = navigator.credentials.get.bind(navigator.credentials);
  navigator.credentials.get = function (options) {
   const allow = (options && options.publicKey && options.publicKey.allowCredentials) || [];
   const matches = allow.some(a => window.__semOwnCredentialIds.has(norm(btoa(String.fromCharCode(...new Uint8Array(a.id))))));
   if (allow.length > 0 && !matches) return Promise.reject(new DOMException('synthetic: no matching credential', 'NotAllowedError'));
   return original(options);
  };
 }, ids);
};
