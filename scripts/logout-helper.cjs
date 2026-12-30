'use strict';
// ログアウトを押す。メニュー（#menu）は画面の再描画で閉じ直されることがあり、開いた直後に #logout が差し替わると押せないまま待ち続ける。
// 検査は外さず、「開く→押す」を数回やり直して待ちだけ頑丈にする（再描画のたびにヘッダーが作り直されるため）。
module.exports = async function clickLogout(page, attempts = 4) {
  for (let i = 1; ; i++) {
    if (!(await page.locator('#logout').isVisible())) await page.locator('#menu').click({ timeout: 5000 }).catch(() => {});
    try { await page.locator('#logout').click({ timeout: 5000 }); return; }
    catch (e) { if (i >= attempts) throw e; console.log(`  [再試行] #logout を押せない（${i}回目）。メニューを開き直して押す`); }
  }
};
