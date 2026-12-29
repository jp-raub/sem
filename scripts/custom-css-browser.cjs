'use strict';
// 画面CSSの上書き（個人）。実API・実保存を通し、適用・永続・拒否・重要な表示の保護・URLでの無効化を実ブラウザーで確認する（サイトの層はAPI検査で確認）。
module.exports=async function({page,context,base,check}){
 console.log('カスタムCSS集中: 個人の保存・適用・保護');
 // 読取の制限（180/分）の窓の先頭から始める：直前の検査が使い切って終わるため、いったん制限に当てて、窓が明けるのを待つ（製品の制限値は変えない）。
 const fresh=async()=>{const get=()=>context.request.get(base+'/api/ui/appearance/editor').then(r=>r.status());for(let i=0;i<400;i++)if(await get()===429)break;for(let i=0;i<130;i++){if(await get()===200)return;await page.waitForTimeout(500);}};
 const quiet=async()=>{for(let i=0;i<80;i++){if((await context.request.get(base+'/api/ui/appearance/editor')).status()===200)return;await page.waitForTimeout(1000);}};
 const openEditor=async()=>{await page.locator('#menu').click();const tg=page.locator('[data-menu-toggle="表示設定"]');if(await tg.count()&&await tg.getAttribute('aria-expanded')==='false')await tg.click();await page.locator('#appearance').click();await page.waitForSelector('#dialog-body select[name=color]');await page.evaluate(()=>{document.documentElement.dataset.showUnlisted='';});/* 個人のカスタムCSSは修正事項にないため既定では非表示。機能の検査のためだけに表示する */};
 const closeEditor=async()=>{await page.evaluate(()=>{delete document.documentElement.dataset.showUnlisted;});await page.locator('#cancel').click();try{await page.waitForFunction(()=>!document.querySelector('#dialog').open&&!document.querySelector('.custom-css-dialog'),null,{timeout:5000});}catch(e){console.log('  CSS閉じる失敗',JSON.stringify(await page.evaluate(()=>({dlg:document.querySelector('#dialog').open,css:!!document.querySelector('.custom-css-dialog'),cancelHidden:document.querySelector('#cancel')?.hidden,ed:document.querySelector('#dialog').dataset.appearanceEditor}))));throw e;}};
 const spacing=()=>page.evaluate(()=>getComputedStyle(document.documentElement).letterSpacing);
 const sheet=id=>page.evaluate(id=>document.getElementById(id)?.textContent??null,id);
 const edit=async(css,enabled)=>{await page.locator('[data-custom-css=personal]').click();await page.waitForSelector('.custom-css-dialog textarea');await page.locator('.custom-css-dialog textarea').fill(css);const box=page.locator('.custom-css-dialog [name=enabled]');if(await box.isChecked()!==enabled)await box.setChecked(enabled);};
 const save=()=>page.locator('#custom-css-save').click();

 // 直前の検査が読取の制限（180/分）を使い切って終わるため、制限の窓が明けるまで待つ（製品の制限値は変えない）。
 await fresh();
 const before=await context.request.get(base+'/api/ui/custom-css'),body=await before.json();
 check(before.ok()&&before.headers()['cache-control'].includes('no-store')&&Object.keys(body).sort().join(',')==='personal,site'&&Number.isSafeInteger(body.personal.version)&&body.personal.css===''&&!body.personal.enabled,'画面CSSの読取は no-store・個人とサイトの層・未保存は本文なし・無効');
 check((await context.request.get(base+'/api/ui/custom-css?user=other')).status()===400&&(await context.request.post(base+'/api/ui/custom-css/personal',{data:{expectedVersion:0,css:'a{}',enabled:true}})).status()>=400,'読取のクエリ指定・CSRFなしの保存は拒否');

 await openEditor();
 await page.evaluate(()=>{delete document.documentElement.dataset.showUnlisted;});check(await page.locator('[data-custom-css=personal]').isHidden(),'個人のカスタムCSSは修正事項にないため、既定では非表示（コードは残す）');await page.evaluate(()=>{document.documentElement.dataset.showUnlisted='';});
 check(await page.locator('[data-custom-css=personal]').count()===1,'表示設定にカスタムCSSの入口がある');
 await edit('html{letter-spacing:3px}',true);await save();
 await page.waitForFunction(()=>!document.querySelector('.custom-css-dialog'));
 check(await spacing()==='3px'&&(await sheet('sem-custom-css-personal')).includes('letter-spacing'),'保存したCSSが自分の画面へ適用される');
 check((await sheet('sem-custom-css-site'))==='','サイトの層は空のまま（個人のCSSはサイトへ影響しない）');
 await closeEditor();
 await quiet();await page.reload();await page.waitForSelector('#menu');await page.waitForFunction(()=>document.getElementById('sem-custom-css-personal')?.textContent.includes('letter-spacing'));
 check(await spacing()==='3px','再読み込みしても保存したCSSが適用される');

 await openEditor();
 await edit('a{background:url(https://example.invalid/x.png)}',true);await save();
 await page.waitForFunction(()=>document.querySelector('#custom-css-error')?.textContent.length>0);
 check((await page.locator('#custom-css-error').textContent()).includes('外部の読み込み')&&await page.locator('.custom-css-dialog').count()===1&&await spacing()==='3px','危険な記法は理由つきで拒否され、前の保存内容が残る');
 await page.locator('#custom-css-cancel').click();
 // 重要な表示（開いているダイアログの確認ボタン）を隠すCSSは保存できても、適用すると自動で止まる。
 await edit('#modal-submit{display:none}',true);await save();
 await page.waitForFunction(()=>!document.querySelector('.custom-css-dialog'));
 await page.waitForSelector('#custom-css-disabled',{timeout:5000});
 check(await spacing()==='normal'&&(await page.locator('#modal-submit').isVisible()),'確認ボタンを隠すCSSは自動で無効になり、ボタンは見える');
 check((await page.locator('#custom-css-disabled').textContent()).includes('重要な表示'),'無効にした理由を画面に表示する');
 await closeEditor();

 // 逃げ道：?sem-css=off でCSSを適用せずに開き、直す。
 await quiet();await page.goto(base+'/?sem-css=off#/');await page.waitForSelector('#menu');
 await page.waitForTimeout(500);
 check(await page.evaluate(()=>!document.getElementById('sem-custom-css-personal')||document.getElementById('sem-custom-css-personal').textContent===''),'?sem-css=off ではCSSを適用しない');
 await openEditor();await edit('',false);await save();await page.waitForFunction(()=>!document.querySelector('.custom-css-dialog'));await closeEditor();
 const after=await (await context.request.get(base+'/api/ui/custom-css')).json();
 check(after.personal.css===''&&!after.personal.enabled&&after.personal.version===body.personal.version+3,'CSSを空にして保存でき、版は保存ごとに増える');
 await quiet();await page.goto(base+'/#/');await page.waitForSelector('#menu');
};
