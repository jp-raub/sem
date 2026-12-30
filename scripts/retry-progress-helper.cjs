'use strict';
// 進行パネルの「再読み込み」を押す。パネルは更新のたびに作り直されるため、押す直前に差し替わると
// 「安定するまで待つ」を使い切ってしまうことがある。検査は外さず、押し直しを数回だけ許す（押し直した回数はログに残す）。
module.exports = async function clickRetryProgress(page, attempts = 4) {
  for (let i = 1; ; i++) {
    try { await page.locator('#retry-progress').click({ timeout: 5000 }); return; }
    catch (e) { if (i >= attempts) throw e; console.log(`  [再試行] #retry-progress を押せない（${i}回目）。押し直す`); }
  }
};
