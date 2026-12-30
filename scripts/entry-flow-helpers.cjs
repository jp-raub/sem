'use strict';
// 申込みは「表の下のボタン → モーダル → 確定」。旧検査が前提にしていた「1つの送信ボタン」を模す補助。
// 使い方：const { submit, subLoc, dismiss, go, applyOn } = require('./entry-flow-helpers.cjs')(page);
module.exports = page => {
 const subLoc = page.locator('#entry-dialog #submit-entry');
 const applyKinds = ['parts', 'spectator', 'answers'];
 const applyOn = async () => { for (const f of applyKinds) { const b = page.locator('#apply-' + f); if (await b.count() && await b.isEnabled()) return f; } return null; };
 const dismiss = async () => { if (await page.locator('#dialog[open]').count()) return; /* お知らせが上に出ている間は、そのお知らせを閉じる操作が先 */ if (await page.locator('#entry-dialog[open]').count()) { await page.locator('#entry-cancel').click({ timeout: 3000 }); await page.waitForSelector('#entry-dialog', { state: 'detached' }); } };
 const go = async () => { if (await page.locator('#entry-dialog[open]').count()) return true; const f = await applyOn(); if (!f) throw new Error('押せる申込みボタンがありません'); await page.locator('#apply-' + f).click(); /* パート参加は押した時点で仮申し込み（ロック）を取る。取れなければモーダルは開かず、パネルにエラーが出る */ await page.waitForFunction(() => document.querySelector('#entry-dialog[open] #submit-entry') || document.querySelector('#entry-panel #entry-error') || document.querySelector('#dialog[open]')); return (await page.locator('#entry-dialog[open]').count()) > 0; };
 const submit = {
  click: async o => { if (await go()) await subLoc.click(o); }, dblclick: async o => { if (await go()) await subLoc.dblclick(o); },
  isEnabled: async () => (await applyOn()) !== null, isDisabled: async () => (await applyOn()) === null,
  getAttribute: async n => n === 'data-entry-mode' ? await applyOn() : null,
 };
 // 申込みのモーダルが開いたままでも旧検査の操作が通るよう、locator を包む。
 //  ・申込み欄の外の要素のクリックは、先にモーダルを閉じる（入力値は画面の状態に残る）。
 //  ・設問・コメント欄の操作は、閉じていれば先に押せる申込みボタンでモーダルを開く。
 const orig = page.locator.bind(page);
 const wrap = (l, sel) => {
  if (!/entry-dialog|submit-entry|entry-cancel/.test(sel)) { const c = l.click.bind(l); l.click = async x => { await dismiss(); return c(x); }; }
  if (/#comment-input|data-answer|^#questionnaire/.test(sel) && !/entry-dialog|entry-panel/.test(sel)) {
   for (const m of ['fill', 'selectOption', 'inputValue', 'isEnabled', 'isDisabled', 'evaluateAll', 'textContent', ...(/^#questionnaire/.test(sel) ? ['count'] : [])]) {
    const f = l[m].bind(l);
    l[m] = async (...a) => { if (!(await page.locator('#entry-dialog[open]').count())) { const k = await applyOn(); if (k) { await page.locator('#apply-' + k).click(); await subLoc.waitFor(); } } return f(...a); };
   }
  }
  for (const m of ['first', 'last', 'nth', 'filter']) { const f = l[m].bind(l); l[m] = (...a) => wrap(f(...a), sel); }
  return l;
 };
 page.locator = (sel, o) => { const l = orig(sel, o); return typeof sel === 'string' ? wrap(l, sel) : l; };
 return { subLoc, applyOn, dismiss, go, submit };
};
