'use strict';
// 一時検査（マージしない）: first-setup-trial.sh で立てた sem-trial を実ブラウザーで操作し、メール設定の手前まで進める。
const { chromium } = require('playwright');
const { execFileSync } = require('node:child_process');
const assert = require('node:assert/strict');
(async () => {
  const out = execFileSync('bash', ['scripts/ops/first-setup-trial.sh', 'code'], { encoding: 'utf8' });
  const code = (out.match(/[0-9A-Z]{4}(?:-[0-9A-Z]{4}){3}/) || [])[0];
  assert(code, 'コードを取れない');
  const b = await chromium.launch(); const ctx = await b.newContext({ ignoreHTTPSErrors: true }); const p = await ctx.newPage();
  await p.goto('https://localhost:18443/', { waitUntil: 'domcontentloaded' });
  await p.waitForSelector('main[data-state]', { timeout: 30000 });
  console.log('state0', await p.getAttribute('main[data-state]', 'data-state'));
  await p.getByLabel('初期設定コード').fill(code);
  await p.getByRole('button', { name: '確認する' }).click();
  await p.waitForSelector('main[data-state="storage"]', { timeout: 30000 });
  console.log('state1 storage');
  await p.getByRole('button', { name: '作成する' }).click();
  await p.waitForSelector('main[data-state="mail"]', { timeout: 90000 });
  console.log('state2 mail', (await p.locator('h2').first().innerText()));
  await p.screenshot({ path: '/tmp/mail.png' });
  await b.close();
})().catch(e => { console.error('NG', e); process.exit(1); });
