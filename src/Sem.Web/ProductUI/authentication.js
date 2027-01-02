'use strict';
// 固定mockのlogin section／header／dialogのDOM・CSSを採用。demo scriptやlocalStorageは実認証に使わない（例外：下の「過去ログインの目印」＝固定の真偽1つだけのヒント。認証・権限・セッションの根拠にしない）。
(()=>{
 const $=s=>document.querySelector(s), app=$('#app'), dialog=$('#dialog');
 // 読み上げ・配色（製品側だけ。固定mockは変えない）：ダイアログに名前（見出し）を付ける。淡色モードの補助文字色（#6a7b77 は #f5f7f3 上で4.1:1）を4.5:1以上にし、淡色のフォーカスの輪郭（#a1cba4 は淡い地で1.7:1）を濃い緑＋白の縁にする。
 dialog.setAttribute('aria-labelledby','dialog-title');document.head.append(Object.assign(document.createElement('style'),{id:'sem-product-a11y',textContent:':root:not([data-mode=dark]){--muted:#5a6b67}:root[data-mode=dark] th{background:var(--soft)}/* 右下に浮かせる保存ボタン（編集できる設定のページ。常に表示し、変更があるときだけ押せる） */.inline-time{display:flex;align-items:center;gap:8px;flex-wrap:nowrap}.inline-time select{flex:0 0 auto;width:auto;min-width:5.5em}.audit-scroll.bk-scroll{height:auto;max-height:min(70vh,720px)}.preset-save{position:sticky;bottom:16px;z-index:5;display:flex;justify-content:flex-end;align-items:center;gap:8px;width:fit-content;margin:12px 0 0 auto;padding:10px 12px;border:1px solid var(--line);border-radius:12px;box-shadow:0 6px 24px rgba(0,0,0,.2);background:var(--surface,var(--paper))}.sch-float{position:fixed;right:20px;bottom:20px;z-index:30;max-width:min(420px,calc(100vw - 40px));display:flex;flex-direction:column;gap:8px;padding:12px 14px;border:1px solid var(--line);border-radius:12px;box-shadow:0 6px 24px rgba(0,0,0,.25);background:var(--surface,var(--paper))}.edit-bar.float-save{position:fixed;top:auto;right:20px;bottom:20px;left:auto;z-index:30;max-width:min(420px,calc(100vw - 40px));flex-direction:column;align-items:stretch;gap:8px;padding:12px 14px;box-shadow:0 6px 24px rgba(0,0,0,.25);background:var(--surface,var(--paper))}/* 表の行の高さ（全部の表で共通。html[data-density]。standard は何も足さない） */html[data-density=compact] table th,html[data-density=compact] table td{padding-top:3px;padding-bottom:3px;line-height:1.3}html[data-density=compact] table tr,html[data-density=compact] .audit-table th,html[data-density=compact] .audit-table td{height:auto}html[data-density=compact] table button.compact{min-height:24px;padding-top:2px;padding-bottom:2px}html[data-density=comfortable] table th,html[data-density=comfortable] table td{padding-top:16px;padding-bottom:16px}:root:not([data-mode=dark]) :focus-visible:not([role=tab]):not(input){outline:3px solid #1e6557;box-shadow:0 0 0 3px #fff}.skip-link{position:absolute;left:8px;top:-64px;z-index:1000;padding:10px 16px;border-radius:8px;background:var(--ink);color:var(--paper);font-weight:700;text-decoration:none}.skip-link:focus{top:8px}/* 操作対象の最小24px（WCAG 2.2 2.5.8）。見た目を変えず、並べ替え・ヘルプは押せる範囲だけ疑似要素で広げ、チェック・ラジオは枠を21→24pxにする。 */.sort,.help-button{position:relative}.sort::after{content:"";position:absolute;inset:-4px -2px}.help-button::after{content:"";position:absolute;inset:-1px}input[type=checkbox],input[type=radio]{min-width:24px;min-height:24px}/* メニュー配置と階層メニュー（採用mockは変えず製品側だけ） */header #header-drawer{justify-content:flex-start;flex-wrap:nowrap}#menu-tree{display:flex;flex-direction:column;flex:0 0 auto}header #header-drawer .menu-group>a{display:block;margin:0;padding:8px 12px;min-height:40px;white-space:normal;text-decoration:none}.menu-group{display:flex;flex-direction:column;gap:2px;margin:6px 0}.menu-l1{margin:8px 0 2px;padding:0 12px;font-size:12px;font-weight:700;letter-spacing:.04em;color:var(--muted)}.menu-appearance{margin-top:8px;border-top:1px solid var(--line);padding-top:10px}.auto-refresh-bar{display:flex;justify-content:flex-end;margin:0 0 8px;order:-1;grid-column:1/-1}.auto-refresh-switch{display:inline-flex;align-items:center;gap:8px;min-height:28px;padding:2px 4px;border:0;background:none;color:inherit;font:inherit;cursor:pointer}.auto-refresh-track{position:relative;flex:none;width:42px;height:24px;border-radius:12px;background:#7f8f8b;border:1px solid #5d6e6a;box-sizing:border-box;transition:background .15s}.auto-refresh-track::after{content:"";position:absolute;top:2px;left:2px;width:18px;height:18px;border-radius:50%;background:#fff;transition:transform .15s}.auto-refresh-switch[aria-checked=true] .auto-refresh-track{background:var(--accent,#1f7a5c);border-color:var(--accent,#1f7a5c)}.auto-refresh-switch[aria-checked=true] .auto-refresh-track::after{transform:translateX(18px)}/* 画面ごとの横幅の統一：製品の画面は、描画できる範囲いっぱいに広げる（ログイン・メール変更・パスキー追加など単独の手順カードは除く。固定mockは変えない） */main#app .preview-page.my-account,main#app #mail-settings.preview-page,main#app #mail-templates.preview-page,main#app .preview-page:has(#admin-accounts-slot){max-width:none}main#app #mail-settings .form-grid{grid-template-columns:minmax(0,1fr)}main#app nav.panel{display:block;width:auto}main#app .admin-search-area .actions input{flex:1 1 12rem;width:auto;min-width:0}.auto-refresh-bar label{display:inline-flex;align-items:center;gap:6px;margin:0}.menu-l1-row{display:flex;align-items:center;justify-content:space-between;gap:4px;margin:6px 0 2px}span.menu-l1-plain{flex:1;display:block;margin:0;padding:8px 12px;font-size:14px;letter-spacing:0;color:inherit;font-weight:700}a.menu-l1{flex:1;display:block;margin:0;padding:8px 12px;font-size:14px;letter-spacing:0;color:inherit;text-decoration:none}a.menu-l1[aria-current=page]{color:var(--accent,inherit)}.menu-toggle{min-width:32px;min-height:32px;padding:0 8px}header #header-drawer a.menu-l2,header #header-drawer .menu-utilities .menu-l2{font-weight:600}header #header-drawer a.menu-l3{padding-left:28px;min-height:36px;font-size:13px}header #header-drawer a[aria-current=page]{background:var(--accent-soft)}#layout-toggle{flex:0 0 auto;margin-left:10px;min-height:44px}@media(min-width:720px){body.sem-pc header #header-drawer{position:fixed;left:0;right:auto;top:var(--sem-header-h,64px);bottom:0;width:260px;max-width:none;max-height:none;border-radius:0;border-width:0 1px 0 0;box-shadow:none;z-index:40}body.sem-pc:not(.sem-side-collapsed) main#app,body.sem-pc:not(.sem-side-collapsed) .sem-runtime-footer{margin-left:260px}}@media(max-width:719px){#layout-toggle{display:none}}.tab-toc{display:flex;flex-wrap:wrap;gap:6px 14px;align-items:center;margin-top:18px;padding-top:12px;border-top:1px solid var(--line)}.tab-toc p{margin:0}.tab-toc a{min-height:24px;display:inline-flex;align-items:center}#admin-presets,#admin-site-settings,#admin-profile-questions,#admin-site-theme{position:relative}html:not([data-show-unlisted]) [data-unlisted]{display:none!important}main#app #admin-presets tbody td{padding-top:.15rem;padding-bottom:.15rem}main#app #admin-presets tbody button.compact{min-height:24px;padding-top:0;padding-bottom:0}.begin-section{position:absolute;top:10px;right:12px;min-height:32px;padding:4px 10px}'}));
 // 「本文へ移動」：Tabで最初に選ばれたときだけ見える。ハッシュ（画面遷移）は変えず、本文へフォーカスだけ移す。
 {const skip=document.createElement('a');skip.id='skip-link';skip.className='skip-link';skip.href='#app';skip.textContent='本文へ移動';skip.onclick=e=>{e.preventDefault();app.tabIndex=-1;app.focus();};document.body.prepend(skip);}
 // 入力欄の名前：<label>見出し ?ボタン <input></label> は、ラベルの対象が最初の操作（入力説明ボタン）になり入力欄とは結び付かない。見出しの文字を名前として付ける。
 {const nameFields=()=>{for(const label of document.querySelectorAll('label')){const help=label.querySelector('.help-button');if(!help)continue;const ctl=label.querySelector('input:not([type=hidden]),select,textarea');if(!ctl||ctl.hasAttribute('aria-label')||ctl.hasAttribute('aria-labelledby'))continue;const clone=label.cloneNode(true);clone.querySelectorAll('.field-help,.field-status,input,select,textarea,button').forEach(e=>e.remove());const text=clone.textContent.replace(/\s+/g,' ').trim();if(!text)continue;ctl.setAttribute('aria-label',text);if(help.getAttribute('aria-label')==='入力説明を表示')help.setAttribute('aria-label',text+'の入力説明を表示');}};let pending=0;new MutationObserver(()=>{if(!pending)pending=requestAnimationFrame(()=>{pending=0;nameFields();});}).observe(document.body,{childList:true,subtree:true});nameFields();}

 let administrationPage=0,adminUsersPage=0,invitationPage=0,notificationEvent=null,notificationActor=null,loginNotice='';
 let generation=0, authEpoch=0, pending=null, person=null, profileGeneration=0, profilePending=null,messagePage=0,messageController=null,messageGeneration=0;
 const fail='ログインできませんでした。ページを再読み込みしてお試しください。';
 const supported=()=>isSecureContext && !!window.PublicKeyCredential && typeof PublicKeyCredential.parseRequestOptionsFromJSON==='function';
 function cancel(){stopConditional();window.SemEventView.closeCreate();window.SemEventView.closeOverview();window.SemEventView.closePhase();window.SemEventView.closeTimetable();window.SemEventView.closeQuestion();window.SemEventView.closeRelease();window.SemAccountView.closeEditor();window.SemInvitationView.closeEditor();window.SemInvitationAdministration.closeEditor();window.SemEventView.closeComment();window.SemEventView.closeCommentDelete();window.SemEventView.closeSelfRelease();window.SemEventView.closeCheckinQr(true);window.SemEventView.closeReceptionScan(true);window.SemEventView.closeReceptionManual(true);window.SemEventView.closeReceptionCancel(true);window.SemEventView.closeProxy(true);window.SemEventView.closeManualNotify(true);window.SemProfileView.closeEditor();messageGeneration++;messageController?.abort();messageController=null;window.SemAppearanceView.closeEditor();window.SemEventView?.clearTransient();generation++;pending?.abort();pending=null;profileGeneration++;profilePending?.abort();profilePending=null;}
 function status(text){const p=$('#auth-status');if(p){p.textContent=text;p.hidden=!text;}}

 // セッション切れ（401）：本人・開いていた画面・入力途中の文面を、このタブのメモリにだけ控える（保存・送信はしない）。
 // 同じ本人が再ログインしたときだけ、開いていた画面へ戻し、空になっている同じ欄へ文面を戻す。別の人・再読み込み・ログアウトでは捨てる。
 let resume=null;
 function remember(){
  if(!person||!/^#\/(events|profile|account|notifications|invitations|messages|admin|checkin)/.test(location.hash)){return;}
  const drafts=[...document.querySelectorAll('#app textarea,#app input[type=text],#app input:not([type]),#entry-dialog #comment-input')].filter(e=>e.id&&e.value&&!e.readOnly&&!e.disabled&&!/pass|token|secret|credential|otp|code/i.test(e.id+' '+e.name)&&e.value.length<=20000).slice(0,20).map(e=>[e.id,e.value]);
  resume={id:person.id,hash:location.hash,drafts};
 }
 function restoreDrafts(back){
  let n=0;for(const[id,v] of back.drafts){if(id==='comment-input'&&(!document.getElementById(id)||document.querySelector('#entry-dialog')?.contains(document.getElementById(id)))){if(window.SemEventView?.restoreEntryComment?.(v))n++;continue;}const e=document.getElementById(id);if(e&&app.contains(e)&&!e.value&&(e.tagName==='TEXTAREA'||e.type==='text')){e.value=v;e.dispatchEvent(new Event('input',{bubbles:true}));n++;}}
  if(n){const p=document.createElement('p');p.className='notice';p.setAttribute('role','status');p.textContent='入力途中の文面を戻しました。内容を確かめて、もう一度送信してください。';app.prepend(p);}
 }
 async function json(response){if(!response.ok)throw Error(response.status===429?'操作が多すぎます。しばらく待ってからお試しください。':fail);const text=await response.text();if(text.length>65536)throw Error(fail);return JSON.parse(text);}
 async function session(signal){const response=await fetch('/api/auth/session',{cache:'no-store',credentials:'same-origin',signal});if(response.status===401){densityUser(null);return null;}const p=await json(response);if(!p||typeof p.id!=='string'||typeof p.displayName!=='string'||typeof p.isAdmin!=='boolean'||typeof p.managesEvents!=='boolean'||Object.keys(p).sort().join(',')!=='displayName,id,isAdmin,managesEvents')throw Error(fail);densityUser(p.id);return p;}
 async function post(action,value,signal){const csrf=await json(await fetch('/api/auth/csrf',{cache:'no-store',credentials:'same-origin',signal}));if(typeof csrf.token!=='string')throw Error(fail);return fetch('/api/auth/'+action,{method:'POST',cache:'no-store',credentials:'same-origin',signal,headers:{'Content-Type':'application/json','X-CSRF-TOKEN':csrf.token},body:JSON.stringify(value)});}
 function header(){
  const nav=$('#nav');const oldBadge=$('#unread-count'),keep=oldBadge&&person?{text:oldBadge.textContent,label:oldBadge.getAttribute('aria-label')}:null;nav.replaceChildren();
  if(person){const messages=document.createElement('a');messages.href='#/messages';messages.innerHTML='通知 <span class="badge" id="unread-count" aria-label="未読数未確認">—</span>';nav.append(messages);/* 画面の途中でヘッダーを描き直しても、すでに読めた未読件数を「—」へ戻さない（マイアカウントは、引き継ぎの確認の後にヘッダーを描き直す） */if(keep&&keep.text!=='—'){const b=messages.querySelector('#unread-count');b.textContent=keep.text;if(keep.label)b.setAttribute('aria-label',keep.label);}}
  $('#header-drawer')?.remove();const drawer=document.createElement('nav');drawer.id='header-drawer';drawer.className='header-drawer';drawer.hidden=true;drawer.setAttribute('aria-label','サイトメニュー');
  if(person){const tree=document.createElement('div');tree.id='menu-tree';drawer.append(tree);}
  else{const link=document.createElement('a');link.href='#/login';link.textContent='ログイン';drawer.append(link);}
  if(person){
   const button=document.createElement('button');button.id='logout';button.className='compact';button.dataset.managementMenu='true';button.textContent='ログアウト';button.onclick=logout;drawer.append(button);
   const appearance=document.createElement('button');appearance.id='appearance';appearance.disabled=!!pending;appearance.className='compact menu-l2';appearance.textContent='◐ 表示設定を編集';appearance.onclick=()=>{closeMenu();openAppearance();};appearanceButton=appearance;
  }
  drawer.addEventListener('click',e=>{if(e.target.closest('[data-menu-toggle]'))return;const link=e.target.closest('a[data-target]');if(link)jumpTo(link.dataset.target);const top=e.target.closest('a.menu-l1');if(top){const up=()=>{window.scrollTo(0,0);const m=document.querySelector('main,#app');if(m)m.scrollTop=0;};up();setTimeout(up,150);setTimeout(up,600);}if(e.target.closest('a,button'))closeMenu();});document.querySelector('header').append(drawer);const menu=$('#menu');document.querySelector('header').append(menu);menu.setAttribute('aria-controls',drawer.id);menu.setAttribute('aria-expanded','false');menu.onclick=()=>{if(pcLayout()){sideCollapsed=!sideCollapsed;applyLayout();return;}drawer.hidden=!drawer.hidden;menu.setAttribute('aria-expanded',String(!drawer.hidden));if(!drawer.hidden)drawer.querySelector('a,button')?.focus();};
  $('#layout-toggle')?.remove();if(person){const toggle=document.createElement('button');toggle.id='layout-toggle';toggle.type='button';toggle.className='compact';toggle.onclick=()=>{layoutSet(layoutMode()==='pc'?'mobile':'pc');applyLayout();};document.querySelector('header').insertBefore(toggle,menu);}
  renderMenuTree();applyLayout();
 }
 // 画面幅に応じたメニュー配置（PC＝左サイドメニュー・折りたたみ可／モバイル＝ハンバーガー）。利用者が切替ボタンで上書きできる。上書きは表示形式の好み1つだけを端末に残す（認証・権限の根拠にしない）。
 const layoutKey='sem.layout-mode',wideQuery=window.matchMedia('(min-width:1024px)');let sideCollapsed=false,knownEvents=[],appearanceButton=null,handoverVisible=false;
 function layoutGet(){try{const v=localStorage.getItem(layoutKey);return v==='pc'||v==='mobile'?v:null;}catch{return null;}}
 function layoutSet(v){try{localStorage.setItem(layoutKey,v);}catch{/* 保存できなければ今回だけ */}layoutPreference=v;}
 let layoutPreference=layoutGet();
 // 表の行の高さ（コンパクト／標準／ゆったり）。端末ごとの好みとして1つだけ残し、html[data-density] で全部の表へ効かせる。他の画面は window.SemTableDensity を使う（get／set／options／panel）。
 const DENSITY=[['compact','コンパクト','行の高さを小さくして、一度に多くの行を見られます。'],['standard','標準','既定の高さです。'],['comfortable','ゆったり','行の高さを大きくして、見やすくします。']];
 // アカウントに保存する（どの端末でも同じ。GET/POST /api/ui/table-density）。ログイン前・読み込み前は標準。端末のlocalStorageは使わない。
 const densityState={user:null,value:'standard',version:0,busy:false,note:''};
 function densityGet(){return densityState.value;}
 function densityApply(v){if(v==='standard')delete document.documentElement.dataset.density;else document.documentElement.dataset.density=v;}
 const densityOk=p=>!!p&&Object.keys(p).sort().join()==='density,version'&&DENSITY.some(d=>d[0]===p.density)&&Number.isSafeInteger(p.version)&&p.version>=0;
 const densityNote=t=>{densityState.note=t;const e=document.getElementById('appearance-density-status');if(e)e.textContent=t;};
 async function densityLoad(){
  try{const r=await fetch('/api/ui/table-density',{cache:'no-store',credentials:'same-origin'});if(!r.ok)return false;const p=await r.json();if(!densityOk(p))return false;Object.assign(densityState,{value:p.density,version:p.version});densityApply(p.density);const c=document.querySelector(`input[name=table-density][value="${p.density}"]`);if(c)c.checked=true;return true;}catch{return false;}
 }
 async function densitySet(v,retry=true){
  if(!DENSITY.some(d=>d[0]===v)||densityState.busy)return false;
  densityState.busy=true;densityNote('保存しています。');
  try{
   const t=await json(await fetch('/api/auth/csrf',{cache:'no-store',credentials:'same-origin'}));if(typeof t.token!=='string')throw Error('csrf');
   const r=await fetch('/api/ui/table-density',{method:'POST',cache:'no-store',credentials:'same-origin',headers:{'Content-Type':'application/json','X-CSRF-TOKEN':t.token},body:JSON.stringify({expectedVersion:densityState.version,density:v})});
   if(r.status===200){const p=await r.json();if(!densityOk(p)||p.density!==v)throw Error('shape');Object.assign(densityState,{value:p.density,version:p.version});densityApply(p.density);densityNote('保存しました。どの端末でも同じ高さになります。');return true;}
   if(r.status===409&&retry){densityState.busy=false;if(await densityLoad())return densitySet(v,false);}
   densityNote('保存できませんでした。時間をおいて、もう一度選んでください。');
  }catch{densityNote('保存できませんでした。時間をおいて、もう一度選んでください。');}
  finally{densityState.busy=false;const c=document.querySelector(`input[name=table-density][value="${densityState.value}"]`);if(c)c.checked=true;}
  return false;
 }
 function densityUser(id){if(id===densityState.user)return;densityState.user=id;Object.assign(densityState,{value:'standard',version:0,note:''});densityApply('standard');if(id!==null)densityLoad();}
 densityApply('standard');
 window.SemTableDensity=Object.freeze({get:densityGet,set:densitySet,options:()=>DENSITY.map(d=>({value:d[0],label:d[1]}))});
 function layoutMode(){if(innerWidth<720)return 'mobile';return layoutPreference||(wideQuery.matches?'pc':'mobile');}
 function pcLayout(){return document.body.classList.contains('sem-pc');}
 function applyLayout(){
  const drawer=$('#header-drawer'),menu=$('#menu'),toggle=$('#layout-toggle'),pc=!!person&&layoutMode()==='pc';
  document.body.classList.toggle('sem-pc',pc);document.body.classList.toggle('sem-side-collapsed',pc&&sideCollapsed);
  if(drawer)drawer.hidden=pc?sideCollapsed:true;
  if(menu){menu.setAttribute('aria-expanded',String(!!drawer&&!drawer.hidden));menu.setAttribute('aria-label',pc?(sideCollapsed?'サイドメニューを開く':'サイドメニューを折りたたむ'):'メニューを開く');}
  if(toggle){toggle.textContent=pc?'モバイル表示へ':'PC表示へ';toggle.setAttribute('aria-label',pc?'表示形式を切り替える（現在はPC表示）':'表示形式を切り替える（現在はモバイル表示）');}
  const header=document.querySelector('header');if(header)header.style.setProperty('--sem-header-h',Math.ceil(header.getBoundingClientRect().height)+'px');
 }
 wideQuery.addEventListener('change',()=>{if(!layoutPreference)applyLayout();});window.addEventListener('resize',()=>{if(person)applyLayout();});
 // 表示設定の編集画面（モーダル）を開く。#/events/<id> ではそのイベントの設定、それ以外では本人の設定。
 function openAppearance(){if(!person||pending)return;let eventId=null;const route=location.hash.match(/^#\/events\/([^/?#]+)$/);if(route){try{eventId=decodeURIComponent(route[1]);}catch{return;}}window.SemAppearanceView.openEditor({actorId:person.id,eventId,onUnauthorized:()=>{if($('#login-form'))return;cancel();remember();person=null;authEpoch++;brand();login();status('セッションが終了しました。もう一度ログインしてください。');}});}
 // 表示設定のページ（第1階層）。「ダークモード」「テーマ設定」の2つの枠から、同じ編集画面を開く。
 function renderAppearancePage(){
  const mode={system:'端末の設定に従う',light:'ライト',dark:'ダーク'}[document.documentElement.dataset.mode]||'端末の設定に従う',palette={green:'グリーン',blue:'ブルー',purple:'パープル',amber:'アンバー'}[document.documentElement.dataset.palette]||document.documentElement.dataset.palette||'既定';
  app.innerHTML='<div class="heading"><div><h1>表示設定</h1><p class="muted">あなたのアカウントの表示設定です。保存すると、次回以降のログインでも使われます。</p></div></div>'
   +'<section class="panel" id="appearance-style"><h2>デザイン設定</h2><p>現在のデザイン：<strong id="appearance-style-value"></strong></p><button type="button" class="compact" id="appearance-style-open">デザインを変更</button></section>'
   +'<section class="panel" id="appearance-mode"><h2>ライトモード・ダークモード設定</h2><p>現在の明るさ：<strong id="appearance-mode-value"></strong></p><button type="button" class="compact" id="appearance-mode-open">明るさを変更</button></section>'
   +'<section class="panel" id="appearance-density"><h2>表の行の高さ</h2><p class="tiny muted">一覧の表の行の高さを選びます。アカウントに保存され、どの端末でも同じ高さになります。すべての表に使われます。</p><div role="radiogroup" aria-label="表の行の高さ">'+DENSITY.map(d=>`<label class="inline"><input type="radio" name="table-density" value="${d[0]}"${d[0]===densityGet()?' checked':''}> ${d[1]}<span class="tiny muted">（${d[2]}）</span></label>`).join(' ')+'</div><p class="tiny muted" id="appearance-density-status" role="status">'+densityState.note+'</p></section>'
   +'<section class="panel" id="appearance-theme"><h2>配色設定</h2><p>現在の配色：<strong id="appearance-theme-value"></strong></p><button type="button" class="compact" id="appearance-theme-open">配色を変更</button></section>'
   +'<section class="panel" id="appearance-custom-css"><h2>個人用カスタムCSS</h2><p class="tiny muted">あなたのアカウントだけに使う見た目の指定です（CSS）。保存すると、次回以降のログインでも使われます。</p><button type="button" class="compact" data-custom-css="personal">個人用カスタムCSSを編集…</button></section>';
  const fill=()=>{const m=document.documentElement.dataset.mode,pl=document.documentElement.dataset.palette;$('#appearance-style-value').textContent=({soft:'やわらか',clean:'クリーン',tonal:'トーナル',sharp:'シャープ'})[document.documentElement.dataset.style]||document.documentElement.dataset.style||'やわらか';$('#appearance-mode-value').textContent={system:'端末の設定に従う',light:'ライト',dark:'ダーク'}[m]||mode;$('#appearance-theme-value').textContent={green:'グリーン',blue:'ブルー',purple:'パープル',amber:'アンバー'}[pl]||pl||palette;};fill();
  for(const r of app.querySelectorAll('input[name=table-density]'))r.onchange=()=>{if(r.checked)densitySet(r.value);};
  for(const id of['#appearance-style-open','#appearance-mode-open','#appearance-theme-open'])$(id).onclick=()=>{openAppearance();dialog.addEventListener('close',()=>{if(location.hash==='#/appearance'&&$('#appearance-mode-value'))fill();},{once:true});};
 }

 // 階層メニュー：第1階層＝ページ（リンクなし）／第2階層＝ページ内の項目の枠（リンク）／第3階層＝該当ページを開いている間だけ出す項目（リンク）。
 function menuModel(){
  const h=location.hash,is=re=>re.test(h);
  /* 最初に見えるのは第1階層だけ。下の階層は、そのページを開いているときか、開閉ボタンを押したときだけ出す。 */
  const groups=[
   {t:'イベント一覧',href:'#/',open:is(/^(#\/?)?$|^#\/events\//),items:knownEvents.map(e=>({t:e.title,href:'#/events/'+encodeURIComponent(e.id),l:2}))},
   {t:'プロフィール',href:'#/profile',open:is(/^#\/profile/),items:[]},
   {t:'マイアカウント',href:'#/account',open:is(/^#\/(account|notifications|invitations)(\/|$)/),items:[
    {t:'メールアドレス',href:'#/account',target:'#my-email-frame',l:2},
    {t:'パスキー',href:'#/account',target:'#my-passkey-frame',l:2},
    {t:'あなたへの通知',href:'#/account',target:'#my-notify-frame',l:2},
    ...(person.isAdmin?[]:[{t:'他のユーザーへの招待',href:'#/account',target:'#my-invitation-frame',l:2}]),
    ...(handoverVisible?[{t:'削除済みアカウントの情報の引き継ぎ',href:'#/account',target:'#my-handover-frame',l:2}]:[]),
    {t:'アカウント削除',href:'#/account',target:'#my-deletion-frame',l:2},
    ]},
   'APPEARANCE'];
  /* サービス管理は第0階層：ページもリンクも持たない（項目名だけ）。下の項目（■）は、そのページを開いているか開閉ボタンを押したときに出す。 */
  const svc=(base,t,children)=>{const on=new RegExp('^'+base.replace(/\//g,'\\/')+'(\\?|$)');const first=children[0];return [{t,href:base+'?f='+first[0],l:2,cur:on},...children.map(([f,name])=>({t:name,href:base+'?f='+f,l:3,on,f}))];};
  if(person.isAdmin)groups.push({t:'サービス管理',href:null,open:is(/^#\/admin\/(common|presets|notifications|accounts|history|backups)(\?|$)/),items:[
   ...svc('#/admin/common','共通設定',[['site','サイトの設定'],['profile-questions','プロフィールの設問の設定'],['ui','UIの設定']]),
   ...svc('#/admin/presets','イベントのプリセット設定',[['parts','演奏パート'],['phases','フェーズ'],['timetable','タイムテーブル'],['questions','イベント設問'],['checkin','チェックイン項目']]),
   ...svc('#/admin/notifications','通知設定',[['push','プッシュ通知'],['mail-server','メールの送信サーバー'],['user-messages','ユーザー向け通知内容'],['admin-messages','管理者向け通知内容'],['signature','メール通知の署名']]),
   ...svc('#/admin/accounts','ユーザー管理',[['users','ユーザー一覧'],['invitations','招待管理']]),
   ...svc('#/admin/history','履歴',[['operations','操作履歴'],['audit','監査履歴'],['delivery','通知メール送信履歴']]),
   ...svc('#/admin/backups','バックアップ管理',[['settings','バックアップ設定'],['list','バックアップ一覧']])]});
  if(person.isAdmin||person.managesEvents)groups.push({t:'承認待ちボックス',open:is(/^#\/admin\/approvals/),href:'#/admin/approvals',count:true,items:[]});
  return groups;
 }
 // 承認待ちボックスの件数（メニューの名前の横）。取得できないときは件数を出さない（0件とは見せない）。60秒以内は取り直さない。
 let approvalCount=null,approvalAt=0;
 function paintApprovalCount(b){b=b||document.getElementById('approval-count');if(!b)return;if(approvalCount===null){b.hidden=true;b.textContent='';b.removeAttribute('aria-label');}else{b.hidden=false;b.textContent=String(approvalCount);b.setAttribute('aria-label','承認待ち '+approvalCount+'件');}}
 function setApprovalCount(n){approvalCount=Number.isInteger(n)?n:null;approvalAt=Date.now();paintApprovalCount();}
 async function refreshApprovalCount(){approvalAt=Date.now();const actor=person?.id;const n=await window.SemApprovalsView.count();if(person?.id!==actor||!(person?.isAdmin||person?.managesEvents))return;setApprovalCount(n);}
 const menuExpanded=new Set(),menuCollapsed=new Set();
 function menuFlip(g){const on=menuExpanded.has(g.t)||g.open&&!menuCollapsed.has(g.t);if(on){menuExpanded.delete(g.t);menuCollapsed.add(g.t);}else{menuCollapsed.delete(g.t);menuExpanded.add(g.t);}renderMenuTree();}
 function renderMenuTree(){
  const tree=$('#menu-tree');if(!tree||!person)return;tree.replaceChildren();
  const h=location.hash||'#/';
  const shown=(g)=>menuExpanded.has(g.t)||g.open&&!menuCollapsed.has(g.t);
  const head=(g,items)=>{const grp=document.createElement('section');grp.className='menu-group';const row=document.createElement('div');row.className='menu-l1-row';const title=document.createElement(g.href?'a':'span');title.className='menu-l1'+(g.href?'':' menu-l1-plain');if(g.href)title.href=g.href;title.textContent=g.t;title.dataset.managementMenu='true';if(!g.href&&items.length){title.setAttribute('role','button');title.tabIndex=0;title.setAttribute('aria-expanded',String(shown(g)));title.style.cursor='pointer';const flip=()=>menuFlip(g);title.onclick=e=>{e.stopPropagation();flip();};title.onkeydown=e=>{if(e.key==='Enter'||e.key===' '){e.preventDefault();flip();}};}if(g.open&&g.href)title.setAttribute('aria-current','page');if(g.count){const b=document.createElement('span');b.className='badge approval-count';b.id='approval-count';b.setAttribute('role','status');paintApprovalCount(b);title.append(document.createTextNode(' '),b);if(person.isAdmin&&Date.now()-approvalAt>60000)refreshApprovalCount();}row.append(title);
   if(items.length){const tg=document.createElement('button');tg.type='button';tg.className='menu-toggle compact';tg.dataset.menuToggle=g.t;tg.setAttribute('aria-expanded',String(shown(g)));tg.setAttribute('aria-label',g.t+'の下の項目を'+(shown(g)?'閉じる':'開く'));tg.textContent=shown(g)?'▾':'▸';tg.onclick=e=>{e.stopPropagation();menuFlip(g);};row.append(tg);}
   grp.append(row);return grp;};
  for(const g of menuModel()){
   if(g==='APPEARANCE'){const ag={t:'表示設定',href:'#/appearance',open:h==='#/appearance'};const items=[['デザイン設定','#appearance-style'],['ライトモード・ダークモード設定','#appearance-mode'],['配色設定','#appearance-theme'],['表の行の高さ','#appearance-density'],['個人用カスタムCSS','#appearance-custom-css']];/* 表示設定に含む設定項目は、サブメニューとして出す（2026-12-30 指示）。押すとその枠へ移る */const grp=head(ag,[...items,'btn']);grp.classList.add('menu-appearance');
    if(shown(ag)){for(const [label,target] of items){const a=document.createElement('a');a.href='#/appearance';a.textContent=label;a.className='menu-l2';a.dataset.managementMenu='true';a.dataset.target=target;grp.append(a);}if(appearanceButton&&h!=='#/appearance'){const ev=/^#\/events\/[^/?#]+$/.test(h);appearanceButton.textContent=ev?'◐ このイベントの表示設定':'◐ 表示設定を編集';appearanceButton.disabled=!!pending;grp.append(appearanceButton);}}
    tree.append(grp);continue;}
   const grp=head(g,g.items);
   if(shown(g))for(const it of g.items){if(it.l===3&&(!g.open||it.on&&!it.on.test(h)))continue;const a=document.createElement('a');a.href=it.href;a.textContent=it.t;a.className='menu-l'+it.l;a.dataset.managementMenu='true';if(it.target)a.dataset.target=it.target;if(!it.target&&it.l===2&&(it.cur?it.cur.test(h):it.href===h))a.setAttribute('aria-current','page');if(it.f&&h===it.href)a.setAttribute('aria-current','page');grp.append(a);}
   tree.append(grp);
  }
 }
 // イベントページの各タブの末尾に、そのタブ内の枠（見出し付きの区画）への目次を出す。枠が2つ以上あるタブだけ。
 let tocQueued=false;
 function renderTabToc(){tocQueued=false;for(const panel of app.querySelectorAll('[role=tabpanel]')){const frames=[...panel.children].filter(e=>e.matches('section,.panel')&&e.querySelector(':scope > h2, :scope > .heading h2, :scope > .toolbar h2'));const titles=frames.map(f=>f.querySelector('h2').textContent.trim());const sig=titles.join('\u0001'),old=panel.querySelector(':scope > nav.tab-toc');if(frames.length<2){old?.remove();continue;}if(old&&old.dataset.sig===sig)continue;old?.remove();const nav=document.createElement('nav');nav.className='tab-toc';nav.dataset.sig=sig;nav.setAttribute('aria-label','このタブの機能');const label=document.createElement('p');label.className='tiny muted';label.textContent='このタブの機能';nav.append(label);frames.forEach((f,i)=>{if(!f.id)f.id=(panel.id||'tab')+'-frame-'+i;const a=document.createElement('a');a.href='#'+f.id;a.textContent=titles[i];a.addEventListener('click',e=>{e.preventDefault();f.scrollIntoView({block:'start'});});nav.append(a);});panel.append(nav);}}
 new MutationObserver(()=>{if(!tocQueued){tocQueued=true;requestAnimationFrame(renderTabToc);}}).observe(app,{childList:true,subtree:true});
 function jumpTo(selector,n=0){const el=document.querySelector('#app '+selector);if(el)el.scrollIntoView({block:'start'});else if(n<40)setTimeout(()=>jumpTo(selector,n+1),100);}
 function closeMenu(restore=false){if(pcLayout())return;const drawer=$('#header-drawer'),open=drawer&&!drawer.hidden;if(drawer)drawer.hidden=true;$('#menu').setAttribute('aria-expanded','false');if(open&&restore)$('#menu').focus();}
 document.addEventListener('click',e=>{if(!e.target.closest('#header-drawer,#menu'))closeMenu();});
 document.addEventListener('keydown',e=>{if(e.key==='Escape')closeMenu(true);});
 function help(){closeMenu();$('#dialog-title').textContent='パスキーを利用できない場合';$('#dialog-body').innerHTML='<p>別の登録済みパスキーが使える場合は、その端末でログインしてください。すべて紛失した場合はサービス管理者へ復旧を依頼してください。</p><p>メールだけではログインできません。新規登録は招待リンク（メール確認後にパスキー登録）から行えます。パスキーの追加・削除はログイン後のアカウント管理から行えます（メール送信が使える配置のみ）。メールアドレスの変更も同じ画面から行えます（メール送信が使える配置のみ）。復旧は、サービス管理者またはサーバーの運用者が始めた場合に、保存済みメールへ届くリンクから本人が完了できます（メール送信が使える配置のみ）。管理者が復旧を始める操作は、全体管理者がサービス管理から行います。</p><p>サービスの最初の管理者アカウント（初期設定）は、サーバーの運用者がサーバー上のコマンドで始めた場合にだけ、保存先のメールへ届くリンクから本人が完了できます（この画面から初期設定を始めることはできません）。</p>';$('#modal-submit').textContent='閉じる';$('#cancel').hidden=true;$('#modal-error').textContent='';dialog.showModal();}
 $('#modal-form').onsubmit=e=>{e.preventDefault();if(dialog.dataset.commentEditor==='true'){window.SemEventView.commentSubmit({close:()=>dialog.close(),unauthorized:guardedExpiry(),saved:()=>refresh(true)});return;}if(dialog.dataset.commentDelete==='true'){window.SemEventView.commentDeleteSubmit({close:()=>dialog.close(),unauthorized:guardedExpiry(),saved:()=>refresh(true)});return;}if(dialog.dataset.selfRelease==='true'){window.SemEventView.selfReleaseSubmit({close:()=>dialog.close(),unauthorized:guardedExpiry(),saved:()=>refresh(true)});return;}if(dialog.dataset.checkinQr==='confirm'){window.SemEventView.checkinQrSubmit();return;}if(dialog.dataset.receptionScan){window.SemEventView.receptionScanSubmit();return;}if(dialog.dataset.receptionManual){window.SemEventView.receptionManualSubmit();return;}if(dialog.dataset.receptionCancel){window.SemEventView.receptionCancelSubmit();return;}if(dialog.dataset.proxyEdit){window.SemEventView.proxySubmit();return;}if(dialog.dataset.manualNotify){window.SemEventView.manualNotifySubmit();return;}if(dialog.dataset.progressEstimate){window.SemEventView.progressEstimateSubmit();return;}if(dialog.dataset.accountEditor==='true'){window.SemAccountView.submit({close:()=>dialog.close(),expired:guardedExpiry()});return;}if(dialog.dataset.adminUsersEditor==='true'){window.SemAdminUsers.submit();return;}if(dialog.dataset.invitationEditor==='true'&&dialog.dataset.administrativeOrigin){window.SemInvitationAdministration.submit({close:()=>dialog.close(),unauthorized:guardedExpiry(),saved:kind=>{if(kind==='direct')administrationPage=0;refresh(true);}});return;}if(dialog.dataset.invitationEditor==='true'&&!dialog.dataset.administrativeOrigin){window.SemInvitationView.submit({close:()=>dialog.close(),unauthorized:guardedExpiry(),saved:()=>{invitationPage=0;refresh(true);}});return;}if(dialog.dataset.overviewEditor==='true'){window.SemEventView.overviewApply({close:()=>dialog.close()});return;}if(dialog.dataset.phaseEditor==='true'){window.SemEventView.phaseApply({close:()=>dialog.close()});return;}if(dialog.dataset.timetableImport==='true'){window.SemEventView.timetableImportSubmit();return;}if(dialog.dataset.timetableEditor==='true'){window.SemEventView.timetableApply({close:()=>dialog.close()});return;}if(dialog.dataset.questionEditor==='true'){window.SemEventView.questionApply({close:()=>dialog.close()});return;}if(dialog.dataset.releaseEditor==='true'){window.SemEventView.releaseApply({close:()=>dialog.close()});return;}if(dialog.dataset.eventCreate==='true'){window.SemEventView.createSubmit({unauthorized:guardedExpiry(),done:id=>{location.hash='#/events/'+encodeURIComponent(id);}});return;}if(dialog.dataset.appearanceEditor==='true'){window.SemAppearanceView.submit();return;}if(dialog.dataset.profileEditor==='true'){window.SemProfileView.submit();return;}if(dialog.dataset.profileQr==='confirm'){window.SemProfileView.qrSubmit();return;}if(dialog.dataset.appearanceEditor!=='true'&&dialog.dataset.profileEditor!=='true'&&dialog.dataset.commentEditor!=='true'&&dialog.dataset.invitationEditor!=='true'&&dialog.dataset.accountEditor!=='true'&&dialog.dataset.overviewEditor!=='true'&&dialog.dataset.phaseEditor!=='true'&&dialog.dataset.timetableEditor!=='true'&&dialog.dataset.questionEditor!=='true'&&dialog.dataset.releaseEditor!=='true')dialog.close();};$('#dialog-close').onclick=()=>{if(!window.SemEventView.createBusy())dialog.close();};dialog.addEventListener('cancel',e=>{if(window.SemEventView.createBusy())e.preventDefault();});dialog.addEventListener('close',()=>{window.SemEventView.closeCreate();delete dialog.dataset.eventCreate;window.SemAdminUsers.closeEditor();delete dialog.dataset.adminUsersEditor;window.SemAccountView.closeEditor();messageGeneration++;messageController?.abort();messageController=null;profileGeneration++;profilePending?.abort();profilePending=null;window.SemInvitationView.closeEditor();window.SemInvitationAdministration.closeEditor();delete dialog.dataset.invitationEditor;delete dialog.dataset.profileId;delete dialog.dataset.messageId;window.SemProfileView.closeEditor();window.SemEventView.closeComment();window.SemEventView.closeCommentDelete();window.SemEventView.closeSelfRelease();delete dialog.dataset.selfRelease;window.SemEventView.closeCheckinQr();delete dialog.dataset.checkinQr;window.SemEventView.closeReceptionScan();delete dialog.dataset.receptionScan;window.SemEventView.closeReceptionManual();delete dialog.dataset.receptionManual;window.SemEventView.closeReceptionCancel();delete dialog.dataset.receptionCancel;window.SemEventView.closeProxy();delete dialog.dataset.proxyEdit;window.SemEventView.closeManualNotify();delete dialog.dataset.manualNotify;window.SemEventView.closeProgressEstimate();delete dialog.dataset.progressEstimate;delete dialog.dataset.profileEditor;delete dialog.dataset.commentEditor;delete dialog.dataset.commentDelete;window.SemEventView.closeOverview();delete dialog.dataset.overviewEditor;window.SemEventView.closePhase();delete dialog.dataset.phaseEditor;window.SemEventView.closeTimetable();delete dialog.dataset.timetableEditor;delete dialog.dataset.timetableImport;window.SemEventView.closeQuestion();delete dialog.dataset.questionEditor;window.SemEventView.closeRelease();delete dialog.dataset.releaseEditor;$('#dialog-title').textContent='';$('#dialog-body').replaceChildren();});dialog.onclick=e=>{if(e.target===dialog&&dialog.dataset.commentEditor!=='true'&&!window.SemEventView.createBusy())dialog.close();};
 let tip=null,tipGeneration=0;
 const helpText=fetch('/field-help.ja.json',{cache:'no-store',credentials:'same-origin'}).then(json).then(c=>typeof c['account.email']==='string'?c['account.email']:'説明文を読み込めませんでした。').catch(()=> '説明文を読み込めませんでした。');
 function hideTip(){tipGeneration++;tip?.remove();tip=null;}
 async function fieldHelp(button){hideTip();const request=tipGeneration;const text=await helpText;if(request!==tipGeneration||!button.isConnected)return;tip=document.createElement('div');tip.id='account-email-help';tip.className='help-float';tip.setAttribute('role','tooltip');tip.textContent=text;document.body.append(tip);button.setAttribute('aria-describedby',tip.id);if(tip.showPopover){tip.popover='manual';tip.showPopover();}const r=button.getBoundingClientRect(),t=tip.getBoundingClientRect();tip.style.left=Math.max(8,Math.min(r.left,innerWidth-t.width-8))+'px';tip.style.top=(r.bottom+8+t.height>innerHeight?Math.max(8,r.top-t.height-8):r.bottom+8)+'px';}
 document.addEventListener('click',e=>{if(!e.target.closest('.field-help,.help-float'))hideTip();});document.addEventListener('keydown',e=>{if(e.key==='Escape')hideTip();});
 function login(){window.SemNotificationView.sessionLost();siteInfo=null;sitePreview=null;approvalCount=null;approvalAt=0;knownEvents=[];handoverVisible=false;window.SemProfileView.reset();window.SemEventView.resetOverview();window.SemAccountView.reset();notificationActor=null;notificationEvent=null;administrationPage=0;adminUsersPage=0;window.SemAdminUsers.reset();window.SemEventPresetView.reset();window.SemCheckinItemView.reset();window.SemMailSettingsView.reset();window.SemMailTemplateView.reset();window.SemAdminNotificationView.reset();invitationPage=0;window.SemEventView.commentActor(null);messagePage=0;window.SemAppearanceView.reset();header();app.innerHTML=`<section class="auth panel"><p class="eyebrow">PASSKEY SIGN IN</p><h1>また、一緒に音楽を。</h1><div class="notice preview-notice">既存アカウントのパスキーでログインできます。イベント一覧・詳細・プロフィールを参照できます。</div><form id="login-form"><label><span class="compact-caption">メールアドレス<span class="field-status required">必須</span></span><span class="field-help" data-help-key="account.email"><button type="button" class="help-button" aria-label="入力説明を表示">?</button><span class="help-text" role="tooltip"></span></span><input name="email" type="email" required maxlength="254" autocomplete="username webauthn"></label><button class="primary">パスキーでログイン</button></form><p id="auth-status" class="error" role="alert" aria-live="polite" hidden></p><p><button id="passkey-unavailable" class="compact">パスキーを利用できない場合</button></p><p class="tiny muted">生体認証または端末PINで確認します。パスワード入力・メール確認だけのログインはありません。</p></section>`;
 const hint=$('.help-button');hint.onclick=e=>{e.preventDefault();fieldHelp(hint);};hint.onfocus=()=>fieldHelp(hint);hint.onmouseenter=()=>fieldHelp(hint);hint.onmouseleave=hideTip;hint.onblur=hideTip;
 $('#passkey-unavailable').onclick=help;$('#login-form').onsubmit=signin;
 if(loginNotice){const n=document.createElement('p');n.id='login-notice';n.className='notice';n.setAttribute('role','status');n.textContent=loginNotice;$('#login-form').before(n);loginNotice='';}
 if(!supported()){$('#login-form button.primary').disabled=true;status('この環境ではパスキーを利用できません。対応するブラウザー・端末で開いてください。');}else if($('#login-notice'))startConditional();else startLogin();
 }
// メールなしログイン（conditional UI）。ログイン画面の表示中だけ、メール欄（autocomplete="username webauthn"）のパスキー候補を待機する。
// 画面のDOM・文言は増やさない。対応しない環境・取得失敗（429・通信）・利用者の取消は静かに何もしない（成功表示も失敗表示もしない）。
// 選ばれた署名だけ既存の login へ送る（失敗は固定文言で、待機は取り直さない。もう一度は再読み込みか従来の経路）。待機は1画面1要求で、従来の「パスキーでログイン」・画面遷移・非表示・5分経過（試行の期限）で中断し、必要なら取り直す。端末保存の目印は下の「過去ログインの目印」だけ（固定の真偽1つ）。
 let conditional=null;
 const conditionalLife=270000;
 function stopConditional(){const c=conditional;conditional=null;if(c){clearTimeout(c.timer);c.controller.abort();}}
 async function startConditional(){
  stopConditional();
  if(!supported()||document.hidden||!$('#login-form')||typeof PublicKeyCredential.isConditionalMediationAvailable!=='function')return;
  const c={controller:new AbortController(),timer:0},token=generation;conditional=c;let credential;
  try{
   if(!await PublicKeyCredential.isConditionalMediationAvailable()||conditional!==c)return;
   const options=PublicKeyCredential.parseRequestOptionsFromJSON(await json(await post('passkey-options',{},c.controller.signal)));
   if(conditional!==c)return;
   c.timer=setTimeout(()=>{if(conditional===c)startConditional();},conditionalLife);
   credential=await navigator.credentials.get({mediation:'conditional',publicKey:options,signal:c.controller.signal});
  }catch{if(conditional===c){clearTimeout(c.timer);conditional=null;}return;}
  if(conditional!==c||!credential||token!==generation||pending)return;
  clearTimeout(c.timer);conditional=null;await conditionalSignin(credential,token);
 }
 async function conditionalSignin(credential,token){
  const form=$('#login-form');if(!form)return;const controller=new AbortController(),button=form.querySelector('button.primary');pending=controller;
  button.disabled=true;form.setAttribute('aria-busy','true');
  try{
   await finishLogin(credential,controller,token,form);
  }catch(error){if(token!==generation)return;status(error.message&&error.message.startsWith('操作が多すぎます')?error.message:fail);
  }finally{if(token===generation){pending=null;button.disabled=!supported();form.removeAttribute('aria-busy');}}
 }
 // 過去ログインの目印（ヒント）。このブラウザーでパスキーログインに成功したときだけ固定値 '1' を1つ置き、次回のログイン画面で本人確認（パスキー選択）を自動で1回開始する。
 // メール・ID・資格情報ID・時刻・セッション等は一切保存しない。認証・権限・セッションの根拠にはしない（消されても書き換えられても、署名の検証とセッションはサーバーが決める。目印があっても署名なしでは入れない）。
 // 保存は成功時、削除は明示ログアウト成功時と自動確認が成功しなかったとき（取消・失敗・拒否。通信・429は削除しない）。保存領域が使えなければ目印なしの従来動作。
 // Push通知のすすめ（1日1回・日本時間）。出すかどうかは SemNotificationView.deviceState()。ここでは表示と、最後に出した日付（個人情報なし）の記録だけを行う。
 const nudgeKey='sem.push-nudge-day';
 let nudgeProbed=false; // 状態確認のAPIは1ページ読込につき1回まで（画面遷移のたびに呼ばない）
 async function pushNudge(){
  try{
   if(nudgeProbed)return;
   if(document.querySelector('#push-nudge')||['#/notifications/manage','#/account/notifications','#/account'].includes(location.hash))return;
   const day=new Date(Date.now()+9*3600*1000).toISOString().slice(0,10);
   if(localStorage.getItem(nudgeKey)===day)return;
   nudgeProbed=true;const st=await window.SemNotificationView.deviceState();if(!st.show||document.querySelector('#push-nudge')||localStorage.getItem(nudgeKey)===day)return;
   localStorage.setItem(nudgeKey,day);
   const box=document.createElement('section');box.id='push-nudge';box.setAttribute('role','region');box.setAttribute('aria-label','Push通知のおすすめ');
   box.setAttribute('style','position:fixed;left:12px;right:12px;bottom:12px;z-index:50;max-width:480px;margin:0 auto;padding:14px 16px;background:#fff;color:#222;border:1px solid #999;border-radius:8px;box-shadow:0 4px 16px rgba(0,0,0,.25)');
   const p=document.createElement('p');p.style.margin='0 0 10px';
   p.textContent=st.denied?'この端末では通知がブラウザーでブロックされています。開催や曲の準備をお知らせするPush通知を使うには、ブラウザーの設定で通知を許可してから、通知の設定を開いてください。':'開催や曲の準備をお知らせするPush通知を、この端末で有効にしませんか。通知の設定から、いつでも切り替えられます。';
   const row=document.createElement('div');row.style.display='flex';row.style.gap='8px';row.style.justifyContent='flex-end';
   const open=document.createElement('button');open.type='button';open.id='push-nudge-open';open.className='primary';open.textContent='通知の設定を開く';open.onclick=()=>{box.remove();location.hash='#/account';};
   const later=document.createElement('button');later.type='button';later.id='push-nudge-later';later.textContent='あとで';later.onclick=()=>box.remove();
   row.append(later,open);box.append(p,row);document.body.append(box);
  }catch{/* 出せないときは何も出さない */}
 }
 const hintKey='sem.passkey-hint';let autoUsed=false;
 function hintGet(){try{return localStorage.getItem(hintKey)==='1';}catch{return false;}}
 function hintSet(){try{localStorage.setItem(hintKey,'1');}catch{/* 保存できなければ目印なし */}}
 function hintClear(){try{localStorage.removeItem(hintKey);}catch{/* 同上 */}}
 // ログイン画面の表示時：目印があれば自動確認（1ページ読込につき成功までに1回）、なければ従来どおりconditional UIの待機。
 function startLogin(){
  if(!$('#login-form')||document.hidden)return;
  if(!supported()||autoUsed||!hintGet()){startConditional();return;}
  const token=generation;
  setTimeout(()=>{if(token!==generation||!$('#login-form'))return;if(!pending&&!document.hidden&&!autoUsed)autoSignin(token);else if(!pending&&!conditional)startConditional();},0);
 }
 async function autoSignin(token){
  const form=$('#login-form');if(!form)return;autoUsed=true;
  const controller=new AbortController(),button=form.querySelector('button.primary');pending=controller;stopConditional();
  button.disabled=true;form.setAttribute('aria-busy','true');let stage='options',done=false;
  try{
   const options=PublicKeyCredential.parseRequestOptionsFromJSON(await json(await post('passkey-options',{},controller.signal)));
   stage='get';
   const credential=await navigator.credentials.get({publicKey:options,signal:controller.signal});if(!credential)throw Error(fail);
   stage='login';
   await finishLogin(credential,controller,token,form);done=true;
  }catch(error){
   if(token!==generation)return;
   const busy=!!error&&typeof error.message==='string'&&error.message.startsWith('操作が多すぎます');
   if(!busy&&stage!=='options')hintClear();
   if(busy)status(error.message);else if(stage==='login')status(fail);
   form.elements.email.focus();
  }finally{if(token===generation){pending=null;button.disabled=!supported();form.removeAttribute('aria-busy');if(!done)startConditional();}}
 }
 // 署名の送信（従来のボタンとconditional UIで共通）：既存の login へ送り、セッションを確認して、成功時は従来と同じ遷移。
 async function finishLogin(credential,controller,token,form){
  const response=await post('login',{credential:JSON.stringify(credential.toJSON())},controller.signal);if(!response.ok)await json(response);
  const current=await session(controller.signal);if(!current)throw Error(fail);
  hintSet();autoUsed=false;
  if(token!==generation)return;person=current;form.reset();window.SemNotificationView.afterLogin();const back=resume&&resume.id===current.id?resume:null;resume=null;const target=back?back.hash:'#/';if(location.hash!==target)location.hash=target;else{await refresh();if(back)restoreDrafts(back);}
 }
 async function signin(event){event.preventDefault();if(pending||!supported())return;const token=generation,controller=new AbortController();pending=controller;stopConditional();const form=event.currentTarget,button=form.querySelector('button.primary');button.disabled=true;form.setAttribute('aria-busy','true');status('端末で本人確認を行ってください。');try{
  const options=await json(await post('login-options',{email:form.elements.email.value.trim()},controller.signal));
  const credential=await navigator.credentials.get({publicKey:PublicKeyCredential.parseRequestOptionsFromJSON(options),signal:controller.signal});if(!credential)throw Error(fail);
  await finishLogin(credential,controller,token,form);
 }catch(error){if(token!==generation)return;status(error.name==='NotAllowedError'||error.name==='AbortError'?'本人確認を中断しました。もう一度お試しください。':error.message===fail||error.message.startsWith('操作が多すぎます')?error.message:fail);
 }finally{if(token===generation){pending=null;button.disabled=!supported();form.removeAttribute('aria-busy');startConditional();}}}
 async function logout(){resume=null;if(pending){pending.abort();pending=null;generation++;/* 読み込み中（自動更新など）でもログアウトを無視しない */}const controller=new AbortController(),token=generation;pending=controller;$('#logout').disabled=true;try{await window.SemNotificationView.signOut();const response=await post('logout',{},controller.signal);if(!response.ok)await json(response);if(token!==generation)return;hintClear();person=null;authEpoch++;cancel();location.hash='#/login';await refresh();}catch{if(token===generation){status('ログアウトを確認できませんでした。もう一度お試しください。');if($('#logout'))$('#logout').disabled=false;}}finally{if(token===generation)pending=null;}}
 let sortKey='ScheduledDate',ascending=false;
 const esc=value=>String(value).replace(/[&<>"']/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
 function notice(title,text){closeMenu();$('#dialog-title').textContent=title;$('#dialog-body').replaceChildren();const p=document.createElement('p');p.textContent=text;$('#dialog-body').append(p);$('#modal-submit').textContent='閉じる';$('#cancel').hidden=true;$('#modal-error').textContent='';dialog.showModal();}
 // ヘッダーのブランド。認証後は /api/ui/site（メモリだけの読取キャッシュ）の説明を出す。ログイン前・未確認は既定のまま。サイト設定の編集モードの下書きは previewSite が重ねる（保存・端末保存・送信はしない）。
 let siteInfo=null,sitePreview=null;
 let serviceName=$('.brand span')?.firstChild?.textContent||'SESSION ROOM';/* サーバーが / のHTMLへ入れたサービス名（ログイン前の画面の既定） */
 function brand(name){name?serviceName=name:name=serviceName;const shown=person&&sitePreview?sitePreview:{name,description:person&&siteInfo?siteInfo.description:'セッションイベント管理'};const span=$('.brand span');span.replaceChildren(document.createTextNode(shown.name));const small=document.createElement('small');small.textContent=shown.description;span.append(small);document.title=shown.name;}
 function previewSite(draft,confirmed){sitePreview=draft;if(confirmed)siteInfo={name:confirmed.name,description:confirmed.description};brand(siteInfo?siteInfo.name:undefined);}
 async function loadSite(signal,token){try{const r=await fetch('/api/ui/site',{cache:'no-store',credentials:'same-origin',signal});if(token!==generation)return true;if(r.status===401){remember();person=null;authEpoch++;window.SemAppearanceView.reset();brand();login();status('セッションが終了しました。もう一度ログインしてください。');return false;}if(!r.ok)return true;const t=await r.text();if(t.length>4096)return true;const v=JSON.parse(t);if(v!==null&&typeof v==='object'&&Object.keys(v).sort().join(',')==='description,name'&&typeof v.name==='string'&&v.name.length>0&&v.name.length<=200&&typeof v.description==='string'&&v.description.length<=400)siteInfo={name:v.name,description:v.description};}catch{/* 取得できなければ前回の値（なければ既定）のまま。画面の表示は止めない */}if(token===generation&&person&&siteInfo)brand(siteInfo.name);/* 読み取り投影のない画面（未接続・エラー）のヘッダーも保存済みの名前・説明にする */return true;}
 function validList(value){
  if(!value||typeof value.siteName!=='string'||!Array.isArray(value.events)||Object.keys(value).sort().join(',')!=='events,siteName')return false;
  const seen=new Set();return value.events.every(e=>{if(!e||Object.keys(e).sort().join(',')!=='announcementMessage,freeSlots,id,location,maxPicks,ownSlots,phaseKind,phaseName,scheduledDate,title,totalSlots')return false;
   if(!['id','title','location','phaseKind','phaseName','scheduledDate','announcementMessage'].every(k=>typeof e[k]==='string')||!e.id||seen.has(e.id)||!['Hidden','View','Custom'].includes(e.phaseKind)||!Number.isFinite(Date.parse(e.scheduledDate)))return false;
   seen.add(e.id);return ['freeSlots','totalSlots','ownSlots','maxPicks'].every(k=>Number.isSafeInteger(e[k]))&&e.maxPicks>=-1&&e.freeSlots>=0&&e.ownSlots>=0&&e.totalSlots>=e.freeSlots+e.ownSlots;
  });
 }
 const dateText=value=>{const parts=new Intl.DateTimeFormat('ja-JP',{timeZone:'Asia/Tokyo',year:'numeric',month:'2-digit',day:'2-digit',hour:'2-digit',minute:'2-digit',hourCycle:'h23'}).formatToParts(new Date(value));const v=k=>parts.find(p=>p.type===k).value;return `${v('year')}/${v('month')}/${v('day')} ${v('hour')}:${v('minute')}`;};
 function eventList(value){
  brand(value.siteName);knownEvents=value.events.map(e=>({id:e.id,title:e.title}));renderMenuTree();const events=[...value.events].sort((a,b)=>{const d=sortKey==='Title'?a.title.localeCompare(b.title,'ja'):Date.parse(a.scheduledDate)-Date.parse(b.scheduledDate);return (ascending?d:-d)||a.id.localeCompare(b.id,'en');});
  const arrow=key=>key===sortKey?(ascending?'▲':'▼'):'↕',aria=key=>key===sortKey?(ascending?'ascending':'descending'):'none';
  app.innerHTML=`<div class="heading"><div><p class="eyebrow">LET’S PLAY TOGETHER</p><h1>セッションイベント</h1><p class="subtitle">音楽でつながる。次のセッションを見つけよう。</p></div>${person.isAdmin?'<button class="primary" id="new-event">＋ 新規イベント作成</button>':''}</div><div class="stats"><div class="stat"><span>表示中のイベント</span><strong>${events.length}<span> 件</span></strong></div><div class="stat"><span>参加登録受付中</span><strong>${events.filter(e=>e.phaseKind==='Custom'&&e.maxPicks!==0).length}<span> 件</span></strong></div><div class="stat"><span>あなたの登録枠</span><strong>${events.reduce((n,e)=>n+e.ownSlots,0)}<span> 枠</span></strong></div></div><section class="panel"><div class="toolbar"><h2 style="margin:0">イベント一覧</h2><span class="muted tiny">列見出しで並び替え · 開催日降順が既定</span></div><p class="sort-current tiny">並び順：${sortKey==='Title'?'イベント名':'開催日時'} / ${ascending?'昇順 ▲':'降順 ▼'}</p><p class="mobile-hint">表は左右にスクロールできます →</p><div class="table-wrap"><table><thead><tr><th aria-sort="${aria('Title')}"><button class="sort" data-sort="Title">イベント名 ${arrow('Title')}</button></th><th aria-sort="${aria('ScheduledDate')}"><button class="sort" data-sort="ScheduledDate">開催日時 ${arrow('ScheduledDate')}</button></th><th>現在のフェーズ</th><th>枠状況</th><th>お知らせ</th></tr></thead><tbody>${events.map((e,i)=>`<tr><td><a class="event-link" href="#/events/${esc(encodeURIComponent(e.id))}" data-event="${i}">${esc(e.title)}</a>${e.location?`<small>${esc(e.location)}</small>`:''}</td><td>${dateText(e.scheduledDate)}</td><td><span class="badge ${e.phaseKind==='View'?'view':e.phaseKind==='Hidden'?'hidden':''}">${esc(e.phaseKind==='View'?'閲覧':e.phaseName)}</span></td><td class="slot-availability" title="空き枠数 / 全体枠数（進行パートは対象外）">${e.freeSlots} / ${e.totalSlots}</td><td>${esc(e.announcementMessage)}</td></tr>`).join('')}</tbody></table></div>${events.length?'':'<p role="status">表示できるイベントはありません。</p>'}</section><p id="signed-in-person" class="tiny muted"></p><p id="event-scope" class="tiny muted">一覧・イベント詳細の参照と、全体管理者のイベント作成を接続済みです。参加登録・曲の編集など、これら以外の保存は、まだ接続していません。</p><p id="auth-status" class="error" role="alert" aria-live="polite" hidden></p>`;
  $('#signed-in-person').textContent=person.displayName+' としてログイン中です。';
  if($('#new-event'))$('#new-event').onclick=openCreate;
  app.querySelectorAll('[data-sort]').forEach(button=>button.onclick=()=>{if(sortKey===button.dataset.sort)ascending=!ascending;else{sortKey=button.dataset.sort;ascending=sortKey==='Title';}eventList(value);app.querySelector(`[data-sort="${sortKey}"]`)?.focus();});

 }
 async function loadEvents(signal,token){
  app.innerHTML='<section class="panel"><h1>イベント一覧</h1><p role="status">イベントを読み込んでいます。</p></section>';
  try{const response=await fetch('/api/ui/events',{cache:'no-store',credentials:'same-origin',signal});if(token!==generation)return;
   if(response.status===401){remember();person=null;authEpoch++;brand();login();status('セッションが終了しました。もう一度ログインしてください。');return;}
   if(!response.ok)throw Error('event-list');const text=await response.text();if(text.length>1048576)throw Error('event-list');const value=JSON.parse(text);if(!validList(value))throw Error('event-list');if(token===generation)eventList(value);
  }catch{if(token!==generation)return;app.innerHTML='<section class="panel"><h1>イベント一覧</h1><p role="alert">イベントを読み込めませんでした。一覧が空とは限りません。</p><button id="retry-events">再読み込み</button><p id="auth-status" class="error" role="alert" hidden></p></section>';$('#retry-events').onclick=refresh;}
 }
 async function loadDetail(id,signal,token,soft,auto=false){if(!soft)window.SemEventView.pagingReset?.();if(!soft)app.innerHTML='<section class="panel"><p role="status">イベントを読み込んでいます。</p></section>';try{const response=await fetch('/api/ui/events/'+encodeURIComponent(id),{cache:'no-store',credentials:'same-origin',signal});if(token!==generation)return;if(response.status===401){remember();person=null;authEpoch++;brand();login();status('セッションが終了しました。もう一度ログインしてください。');return;}if(response.status===404){app.innerHTML='<section class="panel"><h1>イベントを表示できません</h1><p>イベントがないか、閲覧権限がありません。</p><a href="#/">イベント一覧へ戻る</a></section>';return;}if(!response.ok)throw Error('detail');const text=await response.text();if(text.length>1048576)throw Error('detail');const v=JSON.parse(text);if(!window.SemEventView.valid(v)||v.id!==id)throw Error('detail');if(token!==generation)return;const focused=soft?document.activeElement?.dataset.eventTab:null;brand(v.siteName);window.SemEventView.render(v,{app,esc,dateText,notice,openProfile,userId:person.id,isAdmin:person.isAdmin===true,openComment,openOverview,overviewSaved:()=>refresh(true),unauthorized:guardedExpiry()});if(focused)app.querySelector(`[data-event-tab="${focused}"]`)?.focus();}catch{if(token!==generation)return;if(soft&&auto){autoMiss=true;return;}app.innerHTML='<section class="panel"><h1>イベントを読み込めませんでした</h1><p role="alert">保存済みデータや通信状態を確認してください。空の予定表とは限りません。</p><button id="retry-detail">再読み込み</button><p><a href="#/">イベント一覧へ戻る</a></p></section>';$('#retry-detail').onclick=()=>refresh();}}
 async function openCreate(){if(!person||!person.isAdmin||dialog.open||profilePending||pending)return;const actor=person.id,token=generation,version=++profileGeneration,controller=new AbortController();profilePending=controller;notice('新規セッションイベント','現在の権限とパートのプリセットを確認しています。');dialog.dataset.eventCreate='true';$('#cancel').hidden=false;$('#cancel').onclick=()=>{if(!window.SemEventView.createBusy())dialog.close();};$('#modal-submit').textContent='作成する';$('#modal-submit').disabled=true;
  const live=()=>token===generation&&version===profileGeneration&&dialog.open&&dialog.dataset.eventCreate==='true'&&person?.id===actor;
  try{const response=await fetch('/api/ui/event-creation/editor',{cache:'no-store',credentials:'same-origin',signal:controller.signal});if(!live())return;if(response.status===401){const e=Error('unauthorized');e.unauthorized=true;throw e;}if(response.status===403){$('#dialog-body').innerHTML='<p role="alert">イベントを作成できるのは全体管理者だけです。権限が変更された可能性があります。</p>';return;}if(!response.ok)throw Error('create-editor');const text=await response.text();if(text.length>65536)throw Error('create-editor');const v=JSON.parse(text);if(!live())return;if(!window.SemEventView.createValid(v))throw Error('create-editor');$('#dialog-body').innerHTML=window.SemEventView.createContent();window.SemEventView.createBind($('#dialog-body'),v);}
  catch(error){if(token!==generation||version!==profileGeneration||profileFailure(error))return;if(dialog.open&&dialog.dataset.eventCreate==='true')$('#dialog-body').innerHTML='<p role="alert">作成画面を開けませんでした。権限・保存済みのパート設定・通信状態を確認して開き直してください。</p>';}
  finally{if(version===profileGeneration)profilePending=null;}}
 async function openOverview(id){if(!person||dialog.open||profilePending)return;const actor=person.id,token=generation,version=++profileGeneration,controller=new AbortController();profilePending=controller;notice('イベント概要の編集','現在の管理権限と保存済み概要を確認しています。');dialog.dataset.overviewEditor='true';$('#cancel').hidden=false;$('#cancel').onclick=()=>dialog.close();$('#modal-submit').textContent='下書きに反映';$('#modal-submit').disabled=true;
 try{const r=await fetch('/api/ui/events/'+encodeURIComponent(id)+'/overview/editor',{cache:'no-store',credentials:'same-origin',signal:controller.signal});if(token!==generation||version!==profileGeneration||!dialog.open||dialog.dataset.overviewEditor!=='true'||person?.id!==actor)return;if(r.status===401){const e=Error('unauthorized');e.unauthorized=true;profileFailure(e);return;}if(!r.ok)throw Error('overview');const text=await r.text();if(text.length>6291456)throw Error('overview');const v=JSON.parse(text);if(token!==generation||version!==profileGeneration||!dialog.open||person?.id!==actor)return;if(!window.SemEventView.overviewValid(v,actor,id))throw Error('overview');$('#dialog-body').innerHTML=window.SemEventView.overviewContent(v,esc);window.SemEventView.bindOverview($('#dialog-body'),v);}
 catch{if(token!==generation||version!==profileGeneration)return;window.SemEventView.resetOverview();$('#modal-submit').disabled=true;app.replaceChildren();$('#dialog-body').innerHTML='<p role="alert">概要入力を開けませんでした。管理権限・保存済みデータ・通信状態を確認して開き直してください。</p>';const retry=document.createElement('button');retry.textContent='再読み込み';retry.onclick=()=>{dialog.close();refresh();};app.append(retry);}
 finally{if(version===profileGeneration)profilePending=null;}}
 async function openComment(id){if(!person||dialog.open||profilePending)return;const actor=person.id,token=generation,version=++profileGeneration,controller=new AbortController();profilePending=controller;notice('コメントのみ投稿','現在の閲覧権限・受付状態を確認しています。');dialog.dataset.commentEditor='true';$('#cancel').hidden=false;$('#cancel').onclick=()=>dialog.close();$('#modal-submit').textContent='コメントを投稿';$('#modal-submit').disabled=true;
  try{const response=await fetch('/api/ui/events/'+encodeURIComponent(id),{cache:'no-store',credentials:'same-origin',signal:controller.signal});if(token!==generation||version!==profileGeneration||!dialog.open||dialog.dataset.commentEditor!=='true')return;if(response.status===401){const e=Error('unauthorized');e.unauthorized=true;profileFailure(e);return;}if(!response.ok)throw Error('comment');const text=await response.text();if(text.length>1048576)throw Error('comment');const value=JSON.parse(text);if(token!==generation||version!==profileGeneration||!dialog.open||dialog.dataset.commentEditor!=='true')return;if(!window.SemEventView.valid(value)||value.id!==id||person?.id!==actor)throw Error('comment');if(!value.canComment){$('#dialog-body').innerHTML='<p role="alert">コメント受付は終了しました。入力は開いていません。</p>';return;}$('#dialog-body').innerHTML=window.SemEventView.commentContent();window.SemEventView.bindComment($('#dialog-body'),actor,id);}
  catch{if(token!==generation||version!==profileGeneration)return;$('#dialog-body').innerHTML='<p role="alert">コメント入力を開けませんでした。対象・認証・閲覧権限・通信状態を確認して開き直してください。</p>';}
  finally{if(version===profileGeneration)profilePending=null;}}
 async function profileData(id,signal){const response=await fetch('/api/ui/profiles/'+encodeURIComponent(id),{cache:'no-store',credentials:'same-origin',signal});if(response.status===401){const e=Error('unauthorized');e.unauthorized=true;throw e;}if(response.status===410){const e=Error('deleted');e.deleted=true;throw e;}if(response.status===404)throw Error('missing');if(!response.ok)throw Error('profile');const text=await response.text();if(text.length>1048576)throw Error('profile');const value=JSON.parse(text);if(!window.SemProfileView.valid(value)||value.id!==id||value.own!==(person?.id===id))throw Error('profile');return value;}
 async function editorData(signal){const response=await fetch('/api/ui/profile/editor',{cache:'no-store',credentials:'same-origin',signal});if(response.status===401){const e=Error('unauthorized');e.unauthorized=true;throw e;}if(response.status===422)throw Error('unreadable');if(!response.ok)throw Error('profile');const text=await response.text();if(text.length>1048576)throw Error('profile');return JSON.parse(text);}
 // 画面の部品へ渡す「セッション切れ」の通知先。ログアウト／セッション切れのたびに authEpoch が進むので、
 // 渡したあとにログアウトして入り直した場合、前のセッションの遅れた401では、新しいログイン後の画面を作り直さない。
 function guardedExpiry(){const epoch=authEpoch;return()=>{if(epoch===authEpoch)profileFailure({unauthorized:true});};}
 function profileFailure(error,text){if(error.unauthorized){/* ログアウト後に遅れて届いた401で、すでに出ているログイン画面を作り直さない（入力中のメールアドレスが消える） */if($('#login-form'))return true;remember();cancel();person=null;authEpoch++;brand();if(dialog.open)dialog.close();header();login();status(text||'セッションが終了しました。もう一度ログインしてください。');return true;}return false;}
 async function accountData(signal){const [response,passkeys]=await Promise.all([fetch('/api/ui/account',{cache:'no-store',credentials:'same-origin',signal}),fetch('/api/account/passkeys/state',{cache:'no-store',credentials:'same-origin',signal})]);if(response.status===401||passkeys.status===401){const error=Error('unauthorized');error.unauthorized=true;throw error;}if(!response.ok||!passkeys.ok)throw Error('account');const [text,keys]=await Promise.all([response.text(),passkeys.text()]);if(text.length>262144||keys.length>262144)throw Error('account');const v=window.SemAccountView.combine(JSON.parse(text),JSON.parse(keys));if(!v||v.actorId!==person?.id)throw Error('account');return v;}
 function renderAccount(value){const mine=location.hash==='#/account';if(!mine&&window.SemAccountView.route(location.hash)==='#/account/passkeys'&&!window.SemAccountView.flowing()&&!window.SemAccountView.noticed()){/* 追加の手続きを取り消した後は、単独のパスキー管理ではなくマイアカウントへ戻す（完了のお知らせがあるときは、その画面で結果を見せる）。 */location.hash='#/account';return;}const html=window.SemAccountView.content(value,{esc,dateText,displayName:person?.displayName},mine?'#/account':window.SemAccountView.route(location.hash));/* マイアカウントでは、手続き（パスキー追加）の間だけ画面全体を手続きの画面に置き換え、それ以外は区画だけを差し替える。 */if(mine&&!window.SemAccountView.flowing()){const slot=$('#my-account-slot');if(!slot)return;slot.innerHTML=html;}else app.innerHTML=html;window.SemAccountView.bind(value,{open:openAccountAction,repaint:mine?()=>refresh(true):renderAccount,reload:()=>refresh(true),expired:guardedExpiry(),ended:text=>profileFailure({unauthorized:true},text),dateText});}
 async function loadAccount(signal,token,soft){window.SemAccountView.accept(location.hash,person?.id??null);const focus=soft?document.activeElement?.id:null,start=soft&&document.activeElement?.selectionStart,end=soft&&document.activeElement?.selectionEnd;if(!soft)app.innerHTML='<section class="panel"><p role="status">アカウント情報を読み込んでいます。</p></section>';try{const value=await accountData(signal);if(token!==generation)return;brand(value.siteName);renderAccount(value);const input=focus&&document.getElementById(focus);if(input){input.focus({preventScroll:true});if(input.id==='new-email'&&start!==null&&start!==false)try{input.setSelectionRange(start,end);}catch{}}}catch(e){if(token!==generation||profileFailure(e))return;window.SemAccountView.reset();app.innerHTML='<section class="panel"><h1>アカウント情報を表示できません</h1><p role="alert">保存済みデータ・通信状態を確認できませんでした。パスキーがないことを意味しません。</p><button id="retry-account">再読み込み</button><p><a href="#/">イベント一覧へ戻る</a></p></section>';$('#retry-account').onclick=()=>refresh();}}
 async function openAccountAction(kind,value){if(!person||dialog.open||profilePending)return;const actor=person.id,token=generation,version=++profileGeneration,controller=new AbortController();profilePending=controller;notice('アカウント操作','現在の認証と保存済み情報を確認しています。');dialog.dataset.accountEditor='true';dialog.dataset.accountOrigin=kind==='add'?'add-passkey':kind==='email'?'email-preview':'account-delete-'+value.index;$('#cancel').hidden=false;$('#cancel').onclick=()=>dialog.close();$('#modal-submit').disabled=true;
 try{const v=await accountData(controller.signal);if(token!==generation||version!==profileGeneration||person?.id!==actor||!dialog.open)return;if(kind==='add'){dialog.close();window.SemAccountView.startAddition();renderAccount(v);$('#cancel-account-flow').focus();return;}const form=window.SemAccountView.confirmation(kind,v,value,esc);$('#dialog-title').textContent=form.title;$('#dialog-body').innerHTML=form.body;$('#modal-submit').textContent=form.submit;$('#modal-submit').disabled=!form.enabled;$('#cancel').focus();}catch(e){if(token!==generation||version!==profileGeneration||profileFailure(e))return;window.SemAccountView.reset();app.innerHTML='<section class="panel"><h1>アカウント情報を表示できません</h1><p role="alert">現在の本人情報・対象を確認できません。</p><button id="retry-account">再読み込み</button></section>';$('#retry-account').onclick=()=>refresh();$('#dialog-body').innerHTML='<p role="alert">現在の本人情報・対象を確認できません。閉じて再読み込みしてください。</p>';}finally{if(version===profileGeneration)profilePending=null;}}
 // サービス管理（第0階層）と、その下の6ページ。共通設定・イベントプリセット設定・通知設定は、これまで1ページだった区画を分けて出す。
 const SVC_VIEWS={'#/admin/common':['common','共通設定'],'#/admin/presets':['presets','イベントプリセット設定'],'#/admin/notifications':['notifications','通知設定']};
 let lastSvcKey=null;
 const svcKey=()=>bh().split('?')[0],svcView=()=>SVC_VIEWS[svcKey()]?SVC_VIEWS[svcKey()][0]:null;
 const adminOnly=title=>{app.innerHTML='<section class="panel"><h1>'+title+'を表示できません</h1><p role="alert">全体管理者の権限が必要です。</p><a href="#/">イベント一覧へ戻る</a></section>';};
 function renderServiceHome(){
  if(!person.isAdmin){adminOnly('サービス管理');return;}
  const items=[['共通設定','#/admin/common','サイト設定・プロフィール設問・サイトのテーマ設定'],['イベントプリセット設定','#/admin/presets','新しいイベントに最初から用意する演奏パート・フェーズ・タイムテーブル・設問'],['通知設定','#/admin/notifications','通知のON/OFF・メールSMTP設定・通知内容の設定・管理者向け通知の設定'],['ユーザー管理','#/admin/accounts','ユーザー一覧・招待リンク一覧'],['バックアップ管理','#/admin/backups','手動バックアップ・サービス設定の自動バックアップ・復旧・ロールバック'],['履歴','#/admin/history','監査履歴・通知メール送信履歴']];
  app.innerHTML='<div class="heading"><div><h1>サービス管理</h1></div></div><nav class="panel" id="admin-service-links" aria-label="サービス管理の項目"><ul>'+items.map(([t,h,d])=>'<li><a href="'+h+'">'+esc(t)+'</a><span class="tiny muted"> '+esc(d)+'</span></li>').join('')+'</ul></nav>';
 }
 async function loadServiceView(signal,token,soft){
  const view=svcView(),title=SVC_VIEWS[svcKey()][1];
  if(!person.isAdmin){adminOnly('サービス管理');return;}
  if(!soft||!app.querySelector('#unconnected-scope'))app.innerHTML='<div class="heading"><div><h1>'+title+'</h1></div></div><section class="panel" id="unconnected-scope" hidden></section>'+(view==='notifications'?'<div id="notif-mail-settings"></div><div id="notif-mail-templates"></div><div id="notif-admin-notices"></div>':'');
  let siteSettings=null,siteSettingsFailed=false,pushService=null,pushServiceFailed=false,presets=null,presetsFailed=false,questions=null,questionsFailed=false;
  /* 編集モード中は読み直さず、下書きを保つ。読取の失敗は、その区画だけの失敗表示にする。 */
  const rd=async f=>{try{return [await f(signal),false];}catch(e){if(token!==generation||profileFailure(e))return null;return [null,true];}};
  if(!window.SemAdminUsers.editing()){
   if(view==='common'){const a=await rd(window.SemAdminUsers.readSiteSettings);if(!a||token!==generation)return;[siteSettings,siteSettingsFailed]=a;const q=await rd(window.SemAdminUsers.readQuestions);if(!q||token!==generation)return;[questions,questionsFailed]=q;}
   if(view==='notifications'){const a=await rd(window.SemAdminUsers.readPushService);if(!a||token!==generation)return;[pushService,pushServiceFailed]=a;}
   if(view==='presets'){const a=await rd(window.SemAdminUsers.readPresets);if(!a||token!==generation)return;[presets,presetsFailed]=a;}
  }
  const unauthorized=()=>profileFailure({unauthorized:true});
  window.SemAdminUsers.mount({app,v:null,failed:true,view,esc,dateText,actor:person.id,page:adminUsersPage,setPage:n=>{adminUsersPage=n;},reload:()=>refresh(true),unauthorized,preview:previewSite,siteSettings,siteSettingsFailed,pushService,pushServiceFailed,presets,presetsFailed,questions,questionsFailed});
  if(view==='presets')window.SemEventPresetView.mount({app,esc,reload:()=>refresh(true),unauthorized})
  if(view==='presets')window.SemCheckinItemView.mountPreset({app,esc,reload:()=>refresh(true),unauthorized});
  /* 通知設定の枠：メール送信設定・メール文面・管理者向け通知は、それぞれの画面部品を枠の中へ描く（再読込では描き直さない）。承認リンクの値は最初の描画で受け取る。 */
  if(view==='notifications'&&(!soft||!app.querySelector('#mail-settings'))){const fc={dateText,isAdmin:true,frame:true,unauthorized};window.SemMailSettingsView.render($('#notif-mail-settings'),location.hash,fc);window.SemMailTemplateView.render($('#notif-mail-templates'),location.hash,fc);window.SemAdminNotificationView.render($('#notif-admin-notices'),{isAdmin:true,frame:true,unauthorized});}
 }
 function renderHistory(){
  if(!person.isAdmin){adminOnly('サービス管理');return;}
  const unauthorized=()=>profileFailure({unauthorized:true});
  app.innerHTML='<div class="heading"><div><h1>履歴</h1></div></div><div id="history-audit"></div><div id="history-approval"></div><div id="history-delivery"></div>';
  window.SemGlobalAuditView.render($('#history-audit'),{dateText,isAdmin:true,bare:true,unauthorized});
  window.SemApprovalHistoryView.render($('#history-approval'),{dateText,isAdmin:true,bare:true,unauthorized});
  window.SemAdminUsers.mountDelivery($('#history-delivery'),{esc,unauthorized});
 }
 async function loadAdminAccounts(signal,token,soft){
  if(soft&&window.SemAdminUsers.accountsEditing())return; /* 権限の下書き中は自動再取得で描き直さない */
  if(!person.isAdmin){app.innerHTML='<section class="panel"><h1>ユーザー一覧を表示できません</h1><p role="alert">全体管理者の権限が必要です。</p><a href="#/">イベント一覧へ戻る</a></section>';return;}
  const scroll=soft?app.querySelector('#admin-accounts-slot .table-wrap')?.scrollLeft:0,focus=soft?document.activeElement?.id:null;
  if(!soft||!app.querySelector('#admin-accounts-slot'))app.innerHTML='<div class="preview-page"><div class="breadcrumb"><a href="#/">イベント一覧</a> / <a href="#/admin/service">サービス管理</a> / ユーザー管理</div><h1>ユーザー管理</h1><div id="admin-accounts-slot"><p role="status">管理者の現在権限とアカウント一覧を確認しています。</p></div><div id="admin-invitation-slot"></div></div>';
  let users=null,failed=false;try{users=await window.SemAdminUsers.read(adminUsersPage,signal,person.id);}catch(e){if(token!==generation||profileFailure(e))return;failed=true;}
  if(token!==generation)return;
  window.SemAdminUsers.mountAccounts({app,v:users,failed,esc,dateText,actor:person.id,page:adminUsersPage,setPage:n=>{adminUsersPage=n;},reload:()=>refresh(true),unauthorized:guardedExpiry()});
  {const slot=document.getElementById('admin-invitation-slot');if(slot){const ledgerScroll=soft?slot.querySelector('.table-wrap')?.scrollLeft:0;try{const v=await administrationData(signal);if(token!==generation)return;window.SemInvitationAdministration.render(v,{app:slot,esc,dateText,ledger:true,bare:true,open:openAdministrativeInvitation,load:n=>{administrationPage=n;refresh();},unauthorized:guardedExpiry()});const w=slot.querySelector('.table-wrap');if(w)w.scrollLeft=ledgerScroll||0;}catch(e){if(token!==generation||profileFailure(e))return;slot.innerHTML='<section class="panel"><h2>招待リンク一覧</h2><p role="alert">招待の記録を表示できません。全体管理者の現在権限・保存済み記録・通信を確認できません。0件や操作完了ではありません。</p><button type="button" id="retry-invitation-administration">再読み込み</button></section>';slot.querySelector('#retry-invitation-administration').onclick=()=>refresh();}}}
  if(soft){const wrap=app.querySelector('#admin-accounts-slot .table-wrap');if(wrap)wrap.scrollLeft=scroll||0;if(focus)document.getElementById(focus)?.focus({preventScroll:true});}
 }
 async function loadMyAccount(signal,token,soft){const actor=person.id;let shell=app.querySelector('.my-account');if(!soft||!shell||shell.dataset.actor!==actor){shell=null;window.SemAccountView.accept(location.hash,actor);}
 if(!shell){app.innerHTML='<div class="preview-page my-account" data-actor="'+esc(actor)+'"><div class="breadcrumb"><a href="#/">イベント一覧</a> / マイアカウント</div><h1>マイアカウント</h1><div id="my-account-frame"><div id="my-account-slot"><p role="status">アカウント情報を読み込んでいます。</p></div></div><section class="panel" id="my-notify-frame"><h2 id="my-device-heading">あなたへの通知：端末設定</h2><div id="my-device-slot"></div></section><section class="panel" id="my-access-frame"><h2>あなたへの通知：アクセスのあった端末</h2><div id="my-access-devices-slot"></div></section><section class="panel" id="my-content-frame"><h2 id="my-content-heading">あなたへの通知：通知する内容</h2><h3>サービスの通知</h3><div id="my-service-slot"></div><h3>イベントの通知（プリセット）</h3><div id="my-defaults-slot"></div></section><div id="my-notify-events"></div>'+(person.isAdmin?'':'<section class="panel" id="my-invitation-frame"><h2>他のユーザーへの招待</h2><div id="my-invitation-slot"></div></section>')+'<section class="panel" id="my-handover-frame" hidden><h2>削除済みアカウントの情報の引き継ぎ</h2><div id="my-handover-slot"></div></section><section class="panel" id="my-deletion-frame"><h2>アカウント削除</h2><div id="my-deletion-slot"></div></section></div>';}
 /* 区画ごとに読み、失敗は区画ごとに表示する（一方の失敗で他方を消さない）。401だけは全体をログインへ戻す。 */
 const fail=(id,text,retry)=>{const slot=document.getElementById(id);if(slot){slot.innerHTML='<p role="alert">'+text+'</p><button type="button" id="'+retry+'">再読み込み</button>';document.getElementById(retry).onclick=()=>refresh();}};
 const security=(async()=>{try{const v=await accountData(signal);if(token!==generation)return;const focus=soft?document.activeElement?.id:null,start=soft&&document.activeElement?.selectionStart,end=soft&&document.activeElement?.selectionEnd;brand(v.siteName);renderAccount(v);const input=focus&&document.getElementById(focus);if(input){input.focus({preventScroll:true});if(input.id==='new-email'&&start!==null&&start!==false)try{input.setSelectionRange(start,end);}catch{}}}catch(e){if(token!==generation||profileFailure(e))return;window.SemAccountView.reset();fail('my-account-slot','アカウント情報を表示できません。保存済みデータ・通信状態を確認できませんでした。パスキーがないことを意味しません。','retry-my-account');}})();
 await security;if(token!==generation||window.SemAccountView.flowing())return;
 /* この端末の通知は、画面に入ったときと操作の直後だけ状態を読む。自動再取得では描き直さない。 */
 const device=document.getElementById('my-device-slot');if(device&&!device.firstElementChild)window.SemNotificationView.renderDevice(device,{actorId:actor,dateText,unauthorized:guardedExpiry()});
 const accessDevices=document.getElementById('my-access-devices-slot');if(accessDevices&&!accessDevices.dataset.rendered){accessDevices.dataset.rendered='1';window.SemNotificationView.renderAccessDevices(accessDevices,{dateText,unauthorized:guardedExpiry()});}
 const serviceSlot=document.getElementById('my-service-slot');if(serviceSlot&&!serviceSlot.dataset.rendered){serviceSlot.dataset.rendered='1';window.SemNotificationView.renderServiceNotices(serviceSlot,{unauthorized:guardedExpiry()});}
 const defaults=document.getElementById('my-defaults-slot');if(defaults&&!defaults.dataset.rendered){defaults.dataset.rendered='1';window.SemNotificationView.renderDefaults(defaults,{unauthorized:guardedExpiry()});}
 const deletion=document.getElementById('my-deletion-slot');if(deletion&&!deletion.dataset.rendered){deletion.dataset.rendered='1';window.SemAccountDeletion.mount(deletion,{dateText,unauthorized:guardedExpiry()});}
 const events=document.getElementById('my-notify-events');if(events)await loadNotifications(signal,token,soft,events);
 const inv=document.getElementById('my-invitation-slot');if(inv&&!person.isAdmin)await loadInvitations(signal,token,inv);
 /* 引き継ぎ（復旧の申請）は、申請できる人・申請中の人にだけ枠を出す。使えない人には枠もメニューも出さない。 */
 const handover=document.getElementById('my-handover-slot');if(handover&&!handover.dataset.rendered){handover.dataset.rendered='1';const ok=await window.SemAccountRecovery.probe({unauthorized:guardedExpiry()});if(token!==generation)return;handoverVisible=ok;if(ok){$('#my-handover-frame').hidden=false;window.SemAccountRecovery.mount(handover,{dateText,unauthorized:guardedExpiry()});}header();}}
 async function loadProfile(id,signal,token,soft){if(!soft)app.innerHTML='<section class="panel"><p role="status">プロフィールを読み込んでいます。</p></section>';try{const value=await profileData(id,signal);if(token!==generation)return;brand(value.siteName);app.innerHTML=window.SemProfileView.content(value,{esc,dateText,ownPage:location.hash==='#/profile'});window.SemProfileView.bind(app,openProfileEditor);const saved=window.SemProfileView.takeNotice(person?.id);if(saved&&location.hash==='#/profile')status(saved);}catch(error){if(token!==generation||profileFailure(error))return;if(error.deleted){app.innerHTML='<section class="panel"><h1 id="profile-deleted">削除済みのユーザーです</h1><p>このユーザーのアカウントは削除されたため、プロフィールはありません。</p><p><a href="#/">イベント一覧へ戻る</a></p></section>';return;}app.innerHTML='<section class="panel"><h1>プロフィールを表示できません</h1><p role="alert">対象がないか、閲覧権限・保存済みデータ・通信状態を確認できませんでした。</p><button id="retry-profile">再読み込み</button><p><a href="#/">イベント一覧へ戻る</a></p></section>';$('#retry-profile').onclick=()=>refresh();}}
 async function openProfile(id,soft=false){if(!person||profilePending||!soft&&dialog.open)return;const token=generation,version=++profileGeneration,controller=new AbortController();profilePending=controller;if(!soft){notice('プロフィール','読み込んでいます。');dialog.dataset.profileId=id;}try{const value=await profileData(id,controller.signal);if(token!==generation||version!==profileGeneration||!dialog.open||dialog.dataset.profileId!==id)return;$('#dialog-body').innerHTML=window.SemProfileView.content(value,{esc,dateText},true);window.SemProfileView.bind($('#dialog-body'));$('#profile-detail').onclick=()=>{dialog.close();location.hash='#/profiles/'+encodeURIComponent(id);};}catch(error){if(token!==generation||version!==profileGeneration||profileFailure(error))return;if(error.deleted){$('#dialog-body').textContent='削除済みのユーザーです。このユーザーのアカウントは削除されたため、プロフィールはありません。';return;}$('#dialog-body').textContent='プロフィールを表示できません。対象・閲覧権限・通信状態を確認して開き直してください。';}finally{if(version===profileGeneration)profilePending=null;}}
 async function openProfileEditor(){if(!person||dialog.open||profilePending||window.SemProfileView.busy())return;const actor=person.id,token=generation,version=++profileGeneration,controller=new AbortController();profilePending=controller;notice('自分のプロフィールを編集','保存済みプロフィールを読み込んでいます。');dialog.dataset.profileEditor='true';$('#cancel').hidden=false;$('#cancel').onclick=()=>dialog.close();$('#modal-submit').textContent='プロフィールを保存';$('#modal-submit').disabled=true;
 try{const v=await editorData(controller.signal);if(token!==generation||version!==profileGeneration||!dialog.open||dialog.dataset.profileEditor!=='true')return;if(!window.SemProfileView.editorValid(v,actor))throw Error('editor');$('#dialog-body').innerHTML=window.SemProfileView.editorContent(v,esc);window.SemProfileView.bindEditor($('#dialog-body'),v);}
 catch(error){if(token!==generation||version!==profileGeneration||profileFailure(error))return;$('#dialog-body').innerHTML=error.message==='editor'||error.message==='unreadable'?'<p role="alert">保存済みのプロフィールが編集できる上限を超えているか、読み取れないため、編集を開けません。管理者へ確認してください。</p>':'<p role="alert">プロフィールを読み込めませんでした。対象・認証・保存済みデータ・通信状態を確認して開き直してください。</p>';}
 finally{if(version===profileGeneration)profilePending=null;}}
 async function messageJson(r){if(!r.ok)throw Error('message');const text=await r.text();if(text.length>1048576)throw Error('message');return JSON.parse(text);}
 async function unread(signal,token){try{const r=await fetch('/api/ui/messages/unread',{cache:'no-store',credentials:'same-origin',signal});if(token!==generation)return;if(r.status===401){person=null;authEpoch++;window.SemAppearanceView.reset();brand();login();return;}const v=await messageJson(r);if(token!==generation)return;if(Object.keys(v).sort().join(',')!=='actorId,count'||v.actorId!==person.id||!Number.isInteger(v.count)||v.count<0)throw Error('count');const badge=$('#unread-count');if(badge){badge.textContent=v.count;badge.setAttribute('aria-label','未読'+v.count+'件');}}catch{if(token===generation&&$('#unread-count')){$('#unread-count').textContent='—';$('#unread-count').setAttribute('aria-label','未読数を確認できません');}}}
 async function messageList(signal,token,page=messagePage){try{const r=await fetch(page===0?'/api/ui/messages':'/api/ui/messages/page/'+page,{cache:'no-store',credentials:'same-origin',signal});if(token!==generation)return;if(r.status===401){person=null;authEpoch++;window.SemAppearanceView.reset();brand();login();return;}const v=await messageJson(r);if(token!==generation)return;if(!window.SemMessageView.valid(v)||v.actorId!==person.id||v.page!==page)throw Error('messages');messagePage=page;brand(v.siteName);window.SemMessageView.render(v,{app,esc,dateText,open:openMessage,load:n=>{messagePage=n;refresh();}});}catch{if(token!==generation)return;app.innerHTML='<section class="panel message-box"><h1>メッセージを読み込めませんでした</h1><p role="alert">対象・認証・通信状態を確認してください。メッセージがないとは限りません。</p><button id="retry-messages">再読み込み</button></section>';$('#retry-messages').onclick=()=>refresh();}}
 // 本文を表示できた後だけ、本人の既読を保存する（開く＝利用者の明示操作）。失敗しても本文の閲覧は妨げず、未読表示は変えない。
 // 未読数・一覧の既読表示は、サーバーが保存を確認して返した値だけで更新する（クライアントで減算しない）。
 async function markMessageRead(id,token,version,signal){
  const live=()=>token===generation&&version===messageGeneration&&dialog.open&&dialog.dataset.messageId===id;
  const say=t=>{if(live()){const p=$('#message-read-status');if(p)p.textContent=t;}};
  try{
   const c=await fetch('/api/auth/csrf',{cache:'no-store',credentials:'same-origin',signal});
   if(token!==generation)return;
   if(c.status===401)return messageExpired();
   if(!c.ok)throw Error('csrf');
   const csrf=(await c.json())?.token;if(typeof csrf!=='string')throw Error('csrf');
   const r=await fetch('/api/ui/messages/'+encodeURIComponent(id)+'/read',{method:'POST',cache:'no-store',credentials:'same-origin',signal,headers:{'Content-Type':'application/json','X-CSRF-TOKEN':csrf},body:'{}'});
   if(token!==generation)return;
   if(r.status===401)return messageExpired();
   if(!r.ok)throw Error('read');
   const text=await r.text();if(text.length>256)throw Error('read');const v=JSON.parse(text);
   if(token!==generation)return;
   if(Object.keys(v).sort().join(',')!=='read,unread'||v.read!==true||!Number.isInteger(v.unread)||v.unread<0)throw Error('read');
   const badge=$('#unread-count');if(badge){badge.textContent=v.unread;badge.setAttribute('aria-label','未読'+v.unread+'件');}
   const open=[...app.querySelectorAll('[data-message-open]')].find(b=>b.dataset.messageOpen===id);const mark=open?.closest('.inbox-message')?.querySelector('.badge');if(mark)mark.textContent='既読';
   say('既読として保存しました。');
  }catch{if(token===generation&&!signal.aborted)say('既読を保存できませんでした。未読のまま残っています。時間をおいて開き直してください。');}
 }
 // 設問つきの要確認通知：回答の入力欄。回答は送信後も直せる（最後の回答が有効）。
 function questionForm(v){
  const rows=v.questions.map((q,i)=>{const cur=v.answers[q.id]||'';const label='<label for="nq-'+i+'">'+esc(q.text)+(q.required?'（必須）':'')+'</label>';
   const input=q.type==='YesNo'?'<select id="nq-'+i+'" data-qid="'+esc(q.id)+'"><option value="">選んでください</option><option value="YES"'+(cur==='YES'?' selected':'')+'>はい</option><option value="NO"'+(cur==='NO'?' selected':'')+'>いいえ</option></select>':'<textarea id="nq-'+i+'" data-qid="'+esc(q.id)+'" maxlength="2000" rows="3">'+esc(cur)+'</textarea>';
   return '<div class="field">'+label+input+'</div>';}).join('');
  return '<div id="message-answers" role="group" aria-label="設問への回答"><p class="tiny">'+(v.confirmedAt?'回答済みです（'+esc(dateText(v.confirmedAt))+'）。送信後も回答を直せます。':'この通知は、設問への回答を求めています。')+'</p>'+rows+'<div class="actions"><button type="button" id="message-answers-submit">'+(v.confirmedAt?'回答を更新':'回答を送信')+'</button></div><p class="tiny muted" id="message-answers-status" role="status"></p></div>';
 }
 function bindMessageAnswers(id,token,version){
  const form=$('#message-answers');if(!form)return;
  const live=()=>token===generation&&version===messageGeneration&&dialog.open&&dialog.dataset.messageId===id;
  const say=t=>{if(live()){const p=$('#message-answers-status');if(p)p.textContent=t;}};
  // ダイアログの本文は外側の<form id=modal-form>の中にある。入れ子の<form>はHTMLの構文解析で捨てられ、送信ボタンが外側のフォームを送信して画面が閉じるため、
  // ここは<form>を使わず、ボタンの押下で送る（Enterでの送信は使わない）。
  const button=$('#message-answers-submit');if(!button)return;
  button.onclick=async()=>{
   button.disabled=true;
   try{
    const c=await fetch('/api/auth/csrf',{cache:'no-store',credentials:'same-origin'});
    if(c.status===401)return messageExpired();
    if(!c.ok)throw Error('csrf');
    const csrf=(await c.json())?.token;if(typeof csrf!=='string')throw Error('csrf');
    const answers=[...form.querySelectorAll('[data-qid]')].map(el=>({questionId:el.dataset.qid,value:el.value}));
    const r=await fetch('/api/ui/messages/'+encodeURIComponent(id)+'/answers',{method:'POST',cache:'no-store',credentials:'same-origin',headers:{'Content-Type':'application/json','X-CSRF-TOKEN':csrf},body:JSON.stringify({answers})});
    if(r.status===401)return messageExpired();
    if(r.status===400){const b=await r.json().catch(()=>null);say(b?.code==='required'?'必須の設問に回答してください（入力した分は保存しました）。':'回答を保存できませんでした。入力を確認してください。');return;}
    if(!r.ok)throw Error('answers');
    const v=JSON.parse(await r.text());
    if(Object.keys(v).sort().join(',')!=='confirmedAt,read,unread'||v.read!==true||!Number.isInteger(v.unread)||typeof v.confirmedAt!=='string')throw Error('answers');
    say('回答を保存しました。確認済みです。送信後も直せます。');
   }catch{say('回答を保存できませんでした。時間をおいて、もう一度送信してください。');}
   finally{button.disabled=false;}
  };
 }
 // 要確認通知の「確認した」ボタン。確認済みの表示は、サーバーが保存を確認して返したときだけ出す。
 function bindMessageConfirm(id,token,version){
  const button=$('#message-confirm');if(!button)return;
  const live=()=>token===generation&&version===messageGeneration&&dialog.open&&dialog.dataset.messageId===id;
  const say=t=>{if(live()){const p=$('#message-confirm-status');if(p)p.textContent=t;}};
  button.onclick=async()=>{
   button.disabled=true;
   try{
    const c=await fetch('/api/auth/csrf',{cache:'no-store',credentials:'same-origin'});
    if(c.status===401)return messageExpired();
    if(!c.ok)throw Error('csrf');
    const csrf=(await c.json())?.token;if(typeof csrf!=='string')throw Error('csrf');
    const r=await fetch('/api/ui/messages/'+encodeURIComponent(id)+'/confirm',{method:'POST',cache:'no-store',credentials:'same-origin',headers:{'Content-Type':'application/json','X-CSRF-TOKEN':csrf},body:'{}'});
    if(r.status===401)return messageExpired();
    if(!r.ok)throw Error('confirm');
    const v=JSON.parse(await r.text());
    if(Object.keys(v).sort().join(',')!=='read,unread'||v.read!==true||!Number.isInteger(v.unread)||v.unread<0)throw Error('confirm');
    if(!live())return;
    button.hidden=true;say('確認済みとして保存しました。');
    const badge=$('#unread-count');if(badge){badge.textContent=v.unread;badge.setAttribute('aria-label','未読'+v.unread+'件');}
   }catch{button.disabled=false;say('確認を保存できませんでした。未確認のままです。時間をおいて、もう一度押してください。');}
  };
 }
 // 本人が受信箱の通知を削除する（本人が削除しない限り通知は無期限に残る）。押すと確認に変わり、もう一度押したときだけ削除する。削除後の一覧・未読数は、サーバーが保存を確認して返した値だけで更新する。
 function bindMessageDelete(id,token,version){
  const button=$('#message-delete');if(!button)return;
  const live=()=>token===generation&&version===messageGeneration&&dialog.open&&dialog.dataset.messageId===id;
  const say=t=>{if(live()){const p=$('#message-delete-status');if(p)p.textContent=t;}};
  let armed=false;
  button.onclick=async()=>{
   if(!armed){armed=true;button.textContent='本当に削除する';say('削除すると元に戻せません。削除する場合は、もう一度押してください。');return;}
   button.disabled=true;
   try{
    const c=await fetch('/api/auth/csrf',{cache:'no-store',credentials:'same-origin'});
    if(!live())return;
    if(c.status===401)return messageExpired();
    if(!c.ok)throw Error('csrf');
    const csrf=(await c.json())?.token;if(typeof csrf!=='string')throw Error('csrf');
    const r=await fetch('/api/ui/messages/'+encodeURIComponent(id)+'/delete',{method:'POST',cache:'no-store',credentials:'same-origin',headers:{'Content-Type':'application/json','X-CSRF-TOKEN':csrf},body:'{}'});
    if(token!==generation)return;
    if(r.status===401)return messageExpired();
    if(r.status===409){button.disabled=false;armed=false;button.textContent='この通知を削除';say('通知を配信している途中のため、まだ削除できません。しばらくしてからお試しください。');return;}
    if(!r.ok)throw Error('delete');
    const text=await r.text();if(text.length>256)throw Error('delete');const v=JSON.parse(text);
    if(Object.keys(v).sort().join(',')!=='deleted,unread'||v.deleted!==true||!Number.isInteger(v.unread)||v.unread<0)throw Error('delete');
    const badge=$('#unread-count');if(badge){badge.textContent=v.unread;badge.setAttribute('aria-label','未読'+v.unread+'件');}
    if(dialog.dataset.messageId===id)dialog.close();
    refresh();
   }catch{if(token===generation){button.disabled=false;armed=false;button.textContent='この通知を削除';say('削除できませんでした。通知はそのまま残っています。時間をおいて再度お試しください。');}}
  };
 }
 function messageExpired(){if($('#login-form'))return;cancel();person=null;authEpoch++;window.SemAppearanceView.reset();dialog.close();$('#dialog-title').textContent='';$('#dialog-body').replaceChildren();brand();login();}
 async function openMessage(id){if(!person||dialog.open)return;const token=generation,version=++messageGeneration,controller=new AbortController();messageController=controller;notice('メッセージ','読み込んでいます。');dialog.dataset.messageId=id;try{const r=await fetch('/api/ui/messages/'+encodeURIComponent(id),{cache:'no-store',credentials:'same-origin',signal:controller.signal});if(token!==generation||version!==messageGeneration||!dialog.open)return;if(r.status===401){cancel();person=null;authEpoch++;window.SemAppearanceView.reset();dialog.close();brand();login();return;}const v=await messageJson(r);if(token!==generation||version!==messageGeneration||!dialog.open||dialog.dataset.messageId!==id)return;if(!window.SemMessageView.validBody(v)||v.actorId!==person.id||v.id!==id)throw Error('message');$('#dialog-body').innerHTML='<h3>'+esc(v.title)+'</h3><p>'+esc(v.body).replace(/\n/g,'<br>')+'</p><p class="tiny muted" id="message-read-status" role="status"></p>'+(v.confirm==='question'?questionForm(v):v.confirm==='button'?(v.confirmedAt?'<p class="tiny" id="message-confirm-done">確認済みです（'+esc(dateText(v.confirmedAt))+'）。</p>':'<p class="tiny">この通知は、内容を確認したことの記録を求めています。</p><div class="actions"><button type="button" id="message-confirm">通知を確認した</button></div><p class="tiny muted" id="message-confirm-status" role="status"></p>'):v.confirm==='view'?'<p class="tiny muted">この通知は、受信箱で表示されたことで確認済みになります。</p>':'')+'<div class="actions"><button type="button" id="message-delete">この通知を削除</button></div><p class="tiny muted" id="message-delete-status" role="status"></p>';bindMessageDelete(id,token,version);bindMessageConfirm(id,token,version);bindMessageAnswers(id,token,version);if(!v.isRead)await markMessageRead(id,token,version,controller.signal);}catch{if(token!==generation||version!==messageGeneration||!dialog.open)return;$('#dialog-body').textContent='メッセージを表示できません。対象・閲覧権限・通信状態を確認して開き直してください。';}finally{if(version===messageGeneration)messageController=null;}}
 /* 枠の中へ描いた画面部品の見出し（h1）を、ページの見出しと重ならないよう h2 にする。 */
 function demote(host){if(host===app)return;for(const h of host.querySelectorAll('h1')){const n=document.createElement('h2');for(const a of h.attributes)n.setAttribute(a.name,a.value);n.append(...h.childNodes);h.replaceWith(n);}}
 async function loadNotifications(signal,token,soft,host=app){const focused=soft&&document.activeElement?.id==='notification-event';if(!soft||host.querySelector('.notification-definitions')?.dataset.actor!==person?.id)host.innerHTML='<section class="panel"><h2>通知管理</h2><p role="status">本人の通知設定を読み込んでいます。</p></section>';const selected=notificationEvent;try{const path=selected===null?'/api/ui/notifications':'/api/ui/events/'+encodeURIComponent(selected)+'/notifications';const r=await fetch(path,{cache:'no-store',credentials:'same-origin',signal});if(token!==generation)return;if(r.status===401){const e=Error('unauthorized');e.unauthorized=true;profileFailure(e);return;}if(r.status===404){notificationEvent=null;throw Error('not-found');}if(!r.ok)throw Error('notifications');const text=await r.text();if(text.length>1048576)throw Error('notifications');const v=JSON.parse(text);if(!window.SemNotificationView.valid(v)||v.actorId!==person?.id||(v.selected?.id??null)!==selected)throw Error('notifications');if(token!==generation)return;brand(v.siteName);window.SemNotificationView.render(v,{app:host,frame:host!==app,esc,dateText,select:id=>{notificationEvent=id;refresh(host!==app);},reload:()=>refresh(true),unauthorized:guardedExpiry()});demote(host);if(focused)$('#notification-event').focus();}catch(e){if(token!==generation||profileFailure(e))return;host.innerHTML='<section class="panel"><h2>通知設定を読み込めませんでした</h2><p role="alert">保存済みデータ・閲覧権限・通信状態を確認できません。設定がOFFや0件とは限りません。</p><button id="retry-notifications">再読み込み</button></section>';$('#retry-notifications').onclick=()=>refresh();}}
 async function invitationData(signal,page=invitationPage){const r=await fetch(page===0?'/api/ui/invitations':'/api/ui/invitations/page/'+page,{cache:'no-store',credentials:'same-origin',signal});if(r.status===401){const e=Error('unauthorized');e.unauthorized=true;throw e;}if(!r.ok)throw Error('invitation');const text=await r.text();if(text.length>1048576)throw Error('invitation');const v=JSON.parse(text);if(!window.SemInvitationView.valid(v)||v.actorId!==person?.id||v.isAdmin!==person.isAdmin||v.page!==page)throw Error('invitation');return v;}
 async function loadInvitations(signal,token,host=app){host.innerHTML='<section class="panel"><h2>招待管理</h2><p role="status">本人の招待情報を読み込んでいます。</p></section>';try{const v=await invitationData(signal);if(token!==generation)return;brand(v.siteName);window.SemInvitationView.render(v,{app:host,esc,dateText,open:openInvitation,load:n=>{invitationPage=n;refresh(host!==app);},unauthorized:guardedExpiry()});demote(host);}catch(e){if(token!==generation||profileFailure(e))return;host.innerHTML='<section class="panel"><h2>招待情報を読み込めませんでした</h2><p role="alert">保存済みデータ・認証・通信状態を確認できません。依頼や発行記録がないとは限りません。</p><button id="retry-invitations">再読み込み</button></section>';$('#retry-invitations').onclick=()=>refresh();}}
 async function openInvitation(){if(!person||dialog.open||profilePending)return;const actor=person.id,token=generation,version=++profileGeneration,controller=new AbortController();profilePending=controller;notice('招待リンク発行リクエスト','現在の認証と本人の記録を確認しています。');dialog.dataset.invitationEditor='true';$('#cancel').hidden=false;$('#cancel').onclick=()=>dialog.close();$('#modal-submit').textContent='リクエストを送信';$('#modal-submit').disabled=true;
 try{const data=await invitationData(controller.signal);if(token!==generation||version!==profileGeneration||person?.id!==actor||!dialog.open||dialog.dataset.invitationEditor!=='true')return;$('#dialog-body').innerHTML=window.SemInvitationView.editor(data);window.SemInvitationView.bindEditor($('#dialog-body'));$('#modal-submit').disabled=!window.SemInvitationView.sendable();$('#dialog-body [name=InviteReason]').focus();}
 catch(e){if(token!==generation||version!==profileGeneration||profileFailure(e))return;$('#dialog-body').innerHTML='<p role="alert">入力を開けませんでした。認証・保存済み記録・通信状態を確認して開き直してください。</p>';}
 finally{if(version===profileGeneration)profilePending=null;}}
 async function administrationData(signal,page=administrationPage){const r=await fetch('/api/ui/administration/invitations'+(page?'/page/'+page:''),{cache:'no-store',credentials:'same-origin',signal});if(r.status===401){const e=Error('unauthorized');e.unauthorized=true;throw e;}if(!r.ok)throw Error('administration');const text=await r.text();if(text.length>1048576)throw Error('administration');const v=JSON.parse(text);if(!window.SemInvitationAdministration.valid(v)||v.actorId!==person?.id||!person.isAdmin||v.page!==page)throw Error('administration');return v;}
 async function openAdministrativeInvitation(kind,id,origin){if(!person?.isAdmin||dialog.open||profilePending)return;const actor=person.id,token=generation,version=++profileGeneration,controller=new AbortController();profilePending=controller;notice('招待管理','全体管理者の現在権限と対象を確認しています。');dialog.dataset.invitationEditor='true';dialog.dataset.administrativeOrigin=origin;$('#cancel').hidden=false;$('#cancel').onclick=()=>dialog.close();$('#modal-submit').disabled=true;
 try{const v=await administrationData(controller.signal);if(token!==generation||version!==profileGeneration||person?.id!==actor||!dialog.open)return;const form=window.SemInvitationAdministration.editor(kind,v,id,esc,dateText);$('#dialog-title').textContent=form.title;$('#modal-submit').textContent=form.submit;$('#dialog-body').innerHTML=form.body;window.SemInvitationView.bindEditor($('#dialog-body'));$('#modal-submit').disabled=!window.SemInvitationAdministration.sendable();$('#dialog-body textarea, #dialog-body select')?.focus();}catch(e){if(token!==generation||version!==profileGeneration||profileFailure(e))return;$('#dialog-body').innerHTML='<p role="alert">現在権限・対象の状態を確認できません。閉じて再読み込みしてください。</p>';}finally{if(version===profileGeneration)profilePending=null;}}
 async function loadAppearance(eventId,signal,token,auto=false){try{const response=await fetch(eventId===null?'/api/ui/appearance':'/api/ui/events/'+encodeURIComponent(eventId)+'/appearance',{cache:'no-store',credentials:'same-origin',signal});if(token!==generation)return false;if(response.status===401){window.SemAppearanceView.reset();remember();person=null;authEpoch++;brand();login();status('セッションが終了しました。もう一度ログインしてください。');return false;}if(response.status===404&&eventId!==null){window.SemAppearanceView.reset();brand();app.innerHTML='<section class="panel"><h1>イベントを表示できません</h1><p>イベントがないか、閲覧権限がありません。</p><a href="#/">イベント一覧へ戻る</a></section>';return false;}const value=await json(response);if(token!==generation)return false;window.SemAppearanceView.apply(value,person.id,eventId);return true;}catch{if(token!==generation)return false;if(auto&&person){autoMiss=true;return false;}window.SemAppearanceView.reset();brand();app.innerHTML='<section class="panel"><h1>表示設定を読み込めませんでした</h1><p role="alert">保存済み配色や通信状態を確認できません。以前の個人・イベント設定は表示していません。</p><button id="retry-appearance">再読み込み</button><p><a href="#/">イベント一覧へ戻る</a></p></section>';$('#retry-appearance').onclick=()=>refresh();return false;}}
 // 未接続の名前付き経路や不明URLを、保存済み一覧が表示できたかのように扱わない。
 function unconnected(route){
  const known={};
  const value=known[route];
  app.innerHTML=`<div class="heading"><div><h1>${value?value[0]:'ページを表示できません'}</h1></div></div><section class="panel" id="unconnected-scope"><p role="${value?'status':'alert'}">${value?value[1]:'指定されたページがないか、この段階版では接続していません。'}</p>${value?'<p class="tiny muted">この表示は未接続の案内です。データが0件、設定が無効、操作が成功したことを意味しません。</p>':''}<a href="#/">イベント一覧へ戻る</a></section>`;
 }

 // サービス管理の各ページ（第3階層）。URLは「基の画面?f=項目」。基の画面は従来どおり1画面に区画を持ち、f があるときは、その項目の区画だけを出す（ほかの区画は隠す）。
 // 区画がまだない項目（placeholder）は、未接続の案内だけを出す（成功には見せない）。
 const SCOPES={
  '#/admin/common':{site:['サイトの設定',['#admin-site-settings']],'profile-questions':['プロフィールの設問の設定',['#admin-profile-questions']],ui:['UIの設定',['#admin-site-theme']]},
  '#/admin/presets':{parts:['演奏パート',['#admin-presets']],phases:['フェーズ',['#admin-event-phase-presets']],timetable:['タイムテーブル',['#admin-event-timetable-presets']],questions:['イベント設問',['#admin-event-question-presets']],checkin:['チェックイン項目',['#admin-checkin-presets']]},
  '#/admin/notifications':{push:['プッシュ通知',['#admin-push-service']],'mail-server':['メールの送信サーバー',['#mail-settings']],'user-messages':['ユーザー向け通知内容',['#mt-heading-panel','#mt-section-user']],'admin-messages':['管理者向け通知内容',['#mt-heading-panel','#mt-section-admin','#admin-notifications']],signature:['メール通知の署名',['#mt-heading-panel','#mt-common-panel']]},
  '#/admin/accounts':{users:['ユーザー一覧',['#admin-accounts-slot']],invitations:['招待管理',['#admin-invitation-slot']]},
  '#/admin/history':{operations:['操作履歴',['#history-audit']],audit:['監査履歴',['#history-approval']],delivery:['通知メール送信履歴',['#history-delivery']]},
  '#/admin/backups':{settings:['バックアップ設定',['#backup-schedule','#backup-manual-info','#service-settings-backup']],list:['バックアップ一覧',['#service-restore']]}
 };
 const SCOPE_PARENT={'#/admin/common':'共通設定','#/admin/presets':'イベントのプリセット設定','#/admin/notifications':'通知設定','#/admin/accounts':'ユーザー管理','#/admin/history':'履歴','#/admin/backups':'バックアップ管理'};
 const scopeOf=()=>{const m=location.hash.match(/^(#\/admin\/[a-z]+)\?f=([a-z-]+)$/);return m&&SCOPES[m[1]]&&SCOPES[m[1]][m[2]]?{base:m[1],key:m[2],title:SCOPES[m[1]][m[2]][0],frames:SCOPES[m[1]][m[2]][1],note:SCOPES[m[1]][m[2]][2]||null}:null;};
 const bh=()=>{const sc=scopeOf();return sc?sc.base:location.hash;};
 function applyScope(){
  const sc=scopeOf();if(!sc||!person?.isAdmin)return;
  const all=[...new Set(Object.values(SCOPES[sc.base]).flatMap(v=>v[1]))];
  for(const id of all){const e=app.querySelector(id);if(!e)continue;const keep=sc.frames.includes(id);if(e.hidden===keep){e.hidden=!keep;e.style.display=keep?'':'none';}}
  const h1=app.querySelector('h1');if(h1&&h1.textContent!==sc.title)h1.textContent=sc.title;
  if(h1&&!app.querySelector('#scope-crumb,.breadcrumb')){const c=document.createElement('p');c.id='scope-crumb';c.className='breadcrumb';c.textContent='サービス管理 / '+SCOPE_PARENT[sc.base];h1.before(c);}
  const note=app.querySelector('#scope-note');
  if(sc.note){if(!note&&h1){const n=document.createElement('section');n.className='panel';n.id='scope-note';n.innerHTML='<h2>'+esc(sc.title)+'</h2><p role="status">'+esc(sc.note)+'</p>';(h1.closest('.heading')||h1).after(n);}}else note?.remove();
 }
 async function refresh(soft=false,auto=false){soft=soft===true;auto=soft&&auto===true;autoMiss=false;/* サービス管理の再編（旧URLは新しい場所へ。履歴は置き換える） */{const h0=bh(),q0=h0.indexOf('?')<0?'':h0.slice(h0.indexOf('?')),moved={'#/admin/users':'#/admin/common?f=site','#/admin/service':'#/admin/common?f=site','#/admin/audit':'#/admin/history?f=operations'}[h0]||(/^#\/admin\/(?:mail|mail-templates|admin-notifications)(?:\?|$)/.test(h0)?'#/admin/notifications'+q0:null);if(moved)try{history.replaceState(history.state,'',location.pathname+location.search+moved);}catch{location.hash=moved;}}/* 古い入口（単独のプロフィール・アカウント管理・パスキー管理・端末の通知設定）はマイアカウントへ置き換える（T62 PR-4）。手続きの経路（トークン付きの #/account/passkeys?addition=・#/account/email）は変えない。 */if(['#/account/manage','#/account/passkeys','#/account/notifications','#/notifications/manage'].includes(bh())&&!(bh()==='#/account/passkeys'&&(window.SemAccountView.flowing()||window.SemAccountView.noticed())))try{history.replaceState(history.state,'',location.pathname+location.search+'#/account');}catch{location.hash='#/account';}if(!soft)autoMisses=0;hideTip();cancel();{const k=svcView()?svcKey():null;if(k!==lastSvcKey){window.SemAdminUsers.discard();window.SemEventPresetView.reset();window.SemCheckinItemView.reset();}lastSvcKey=k;}if(!window.SemMailSettingsView.route(bh()))window.SemMailSettingsView.reset();if(!window.SemMailTemplateView.route(bh()))window.SemMailTemplateView.reset();if(!window.SemGlobalAuditView.route(bh()))window.SemGlobalAuditView.reset();if(!window.SemAdminNotificationView.route(bh()))window.SemAdminNotificationView.reset();if(!window.SemServiceRestoreView.route(bh()))window.SemServiceRestoreView.reset();if(!window.SemApprovalsView.route(bh()))window.SemApprovalsView.reset();if(!['#/notifications/manage','#/account/notifications','#/account'].includes(bh()))window.SemNotificationView.leave();const token=generation,controller=new AbortController();pending=controller;if($('#appearance'))$('#appearance').disabled=true;if(!soft){person=null;authEpoch++;brand();header();app.innerHTML='<section class="auth panel"><p role="status">セッションを確認しています。</p></section>';if(dialog.open)dialog.close();$('#dialog-title').textContent='';$('#dialog-body').replaceChildren();}if(window.SemEventView.checkinLinkRoute(bh())){/* 受付QRの直接リンクは自動で読み取らない。tokenはセッション確認の前にURLから消し、「受付担当者に提示してください」だけを表示する。 */person=null;authEpoch++;window.SemEventView.commentActor(null);window.SemAppearanceView.reset();window.SemProfileView.reset();brand();header();pending=null;window.SemEventView.checkinLinkRender(app);return;}if(window.SemProfileView.guestRoute(bh())){/* QRからの閲覧は未ログインでも開く。tokenはセッション確認の前にURLから消し、通常画面には入れない。 */person=null;authEpoch++;window.SemEventView.commentActor(null);window.SemAppearanceView.reset();window.SemProfileView.reset();brand();header();pending=null;window.SemRegistrationView.reset();window.SemRecoveryView.reset();window.SemSetupView.reset();window.SemProfileView.guestRender(app,bh(),{dateText});return;}window.SemProfileView.guestReset();const registration=window.SemRegistrationView.route(bh());if(registration){/* 登録途中のCookieだけでは通常画面に入れない。セッション確認の前に登録画面へ振り分ける。 */person=null;authEpoch++;window.SemEventView.commentActor(null);window.SemAppearanceView.reset();brand();header();pending=null;window.SemRecoveryView.reset();window.SemSetupView.reset();window.SemRegistrationView.render(app,bh(),{dateText,done:()=>{if(bh()!=='#/')location.hash='#/';else refresh();}});return;}window.SemRegistrationView.reset();const recovering=window.SemRecoveryView.route(bh());if(recovering){/* 復旧用の限定Cookieは通常セッションと別。セッション確認の前に復旧画面へ振り分け、通常画面には入れない。 */person=null;authEpoch++;window.SemEventView.commentActor(null);window.SemAppearanceView.reset();brand();header();pending=null;window.SemSetupView.reset();window.SemRecoveryView.render(app,bh(),{dateText,done:message=>{loginNotice=message;if(bh()!=='#/login')location.hash='#/login';else refresh();}});return;}window.SemRecoveryView.reset();const settingUp=window.SemSetupView.route(bh());if(settingUp){/* 初期設定用の限定Cookieも通常セッションと別。セッション確認の前に確認リンクの画面へ振り分け、通常画面には入れない。初期設定の開始は運用者コマンドだけ。 */person=null;authEpoch++;window.SemEventView.commentActor(null);window.SemAppearanceView.reset();brand();header();pending=null;window.SemSetupView.render(app,bh(),{dateText,done:message=>{loginNotice=message;if(bh()!=='#/login')location.hash='#/login';else refresh();}});return;}window.SemSetupView.reset();try{const current=await session(controller.signal);if(token!==generation)return;if(notificationActor!==current?.id){notificationEvent=null;notificationActor=current?.id??null;}person=current;window.SemEventView.commentActor(person?.id??null);if(person&&!soft)pushNudge();if(!person){/* 定期読取などで失効を先に検知した場合も、開いたままの入力dialog（保存の401は本人不在で処理されない）を残さず、再ログインを案内する。 */if(dialog.open)dialog.close();brand();login();if(soft)status('セッションが終了しました。もう一度ログインしてください。');return;}if(!soft)header();let route=bh().match(/^#\/events\/([^/?#]+)$/);let appearanceEvent=null;if(route){try{appearanceEvent=decodeURIComponent(route[1]);}catch{throw Error('route');}}if(!await loadAppearance(appearanceEvent,controller.signal,token,auto))return;if((!siteInfo||svcView())&&!await loadSite(controller.signal,token))return;/* サイト名・説明はログインごとに1回、およびサービス管理画面（他の管理者の変更の反映）だけ読む。他の画面の表示・自動再取得では読取枠を使わない。保存後は previewSite の確定値で更新する */if(token!==generation||!person)return;await unread(controller.signal,token);if(token!==generation||!person)return;if(['#/notifications/manage','#/account/notifications'].includes(bh()))await loadNotifications(controller.signal,token,soft);else if(bh()==='#/invitations/manage'&&person.isAdmin){try{history.replaceState(history.state,'',location.pathname+location.search+'#/admin/accounts');}catch{location.hash='#/admin/accounts';}await loadAdminAccounts(controller.signal,token,soft);}else if(svcView())await loadServiceView(controller.signal,token,soft);else if(bh()==='#/admin/service')renderServiceHome();else if(window.SemApprovalsView.route(bh()))window.SemApprovalsView.render(app,{isAdmin:person.isAdmin===true||person.managesEvents===true,dateText,unauthorized:guardedExpiry(),counted:setApprovalCount});else if(window.SemServiceRestoreView.route(bh()))window.SemServiceRestoreView.render(app,{dateText,isAdmin:person.isAdmin===true,unauthorized:guardedExpiry()});else if(window.SemGlobalAuditView.route(bh()))renderHistory();else if(bh()==='#/invitations/manage')await loadInvitations(controller.signal,token);else if(bh()==='#/messages')await messageList(controller.signal,token);else if(bh()==='#/admin/accounts')await loadAdminAccounts(controller.signal,token,soft);else if(bh()==='#/account')await loadMyAccount(controller.signal,token,soft);else if(window.SemAccountView.route(bh()))await loadAccount(controller.signal,token,soft);else if(route){let id;try{id=decodeURIComponent(route[1]);}catch{throw Error('route');}await loadDetail(id,controller.signal,token,soft,auto);}else if(bh()==='#/profile')await loadProfile(person.id,controller.signal,token,soft);else if((route=bh().match(/^#\/profiles\/([^/?#]+)$/)))await loadProfile(decodeURIComponent(route[1]),controller.signal,token,soft);else if(bh()==='#/appearance')renderAppearancePage();else if(['','#','#/','#/login'].includes(bh()))await loadEvents(controller.signal,token);else unconnected(bh());}catch(error){if(token!==generation)return;if(auto&&person){autoMiss=true;return;}person=null;authEpoch++;brand();login();status('セッションを確認できませんでした。ページを再読み込みしてください。');}finally{if(token===generation){pending=null;if($('#appearance'))$('#appearance').disabled=false;if(auto)autoSettle();}}}
 // イベント詳細などの自動再取得（WP18）。7.5秒ごと（最短でも5秒あけ、5〜10秒の範囲）。非表示の間は止め、表示へ戻ったら即時に1回取得して再開する。
 // 入力中・編集中（editing）・ダイアログ表示中・認証消失では取得しない。失敗（通信断・429・5xx）は黙って次回へ回し、連続3回で画面を壊さない案内だけを足す（認証消失は従来どおりログイン画面）。
 // 自動更新のオン・オフ（ユーザーごと・この端末のブラウザーに保存。既定はオン）。申し込み・参加者・当日進行の画面の上に、スイッチと「今すぐ更新」を置く。オフのときも「今すぐ更新」で最新にできる。
 const AUTO_KEY='sem-auto-refresh-v1';
 function autoOn(){try{const m=JSON.parse(localStorage.getItem(AUTO_KEY)||'{}');return !(person&&m&&m[person.id]===false);}catch{return true;}}
 function autoSet(on){try{const m=JSON.parse(localStorage.getItem(AUTO_KEY)||'{}')||{};if(on)delete m[person.id];else m[person.id]=false;if(Object.keys(m).length)localStorage.setItem(AUTO_KEY,JSON.stringify(m));else localStorage.removeItem(AUTO_KEY);}catch{/* 保存できなくても、この画面の間は切り替える */autoMem=on;}}
 let autoMem=null;
 function paintAutoBar(){
  /* 自動更新のスイッチ（1つ）は、申し込み・参加者・当日進行のうち開いているタブの、主要な表の右上（表の直前）に置く。設定は3つで共通。ほかのタブ・画面には置かない。
     オン・オフはスイッチの見た目で示し、読み上げには role=switch と aria-checked で伝える。タブの並びと同じ親（#app 直下）には差し込まない（タブの切替の処理が子の増減に反応する） */
  const on=autoMem!==null?autoMem:autoOn(),old=$('#auto-refresh-bar');
  let target=null;
  if(person&&eventRoute())for(const panel of app.querySelectorAll('[role=tabpanel]')){
   if(panel.hidden)continue;
   const tab=document.getElementById(panel.getAttribute('aria-labelledby')||''),key=tab&&(tab.dataset.eventTab||tab.dataset.opsTab);
   if(['main','roster','checkin','progress','progress-admin'].includes(key)){target=panel;break;}
  }
  if(!target){old?.remove();return;}
  const tables=[...target.querySelectorAll('.table-wrap')].filter(e=>!e.closest('aside')),anchor=tables.find(e=>/^タイムテーブル/.test(e.closest('section')?.querySelector('h2')?.textContent||''))||tables.find(e=>!e.closest('#event-phase-section,[id*=phase]'))||tables[0]||null;
  if(old&&(anchor?old.nextElementSibling===anchor:old.parentElement===target)){old.firstElementChild.setAttribute('aria-checked',String(on));return;}
  const had=old&&old.contains(document.activeElement);
  const bar=old||document.createElement('div');
  if(!old){
   bar.id='auto-refresh-bar';bar.className='auto-refresh-bar tiny';
   const b=document.createElement('button');b.type='button';b.id='auto-refresh-switch';b.className='auto-refresh-switch';b.setAttribute('role','switch');
   b.title='オンの間、他の人の変更を数秒ごとに取り込みます。オフにすると、画面を開き直すまで更新しません。';
   b.innerHTML='<span class="auto-refresh-label">自動更新</span><span class="auto-refresh-track" aria-hidden="true"></span>';
   b.onclick=()=>{const next=b.getAttribute('aria-checked')!=='true';autoMem=null;autoSet(next);paintAutoBar();if(next)autoTick(true);};
   bar.append(b);
  }
  bar.firstElementChild.setAttribute('aria-checked',String(on));
  /* 表がなければ内容の上部。2列配置（.event-layout）の中では末尾へ置いて CSS の order で上へ出す（先頭へ差し込むと演奏登録後のキーボード位置が失われた） */
  if(anchor)anchor.before(bar);else if(getComputedStyle(target).display==='grid')target.append(bar);else target.prepend(bar);
  if(had)bar.firstElementChild.focus();
 }
 new MutationObserver(()=>{if(!paintAutoBar.queued){paintAutoBar.queued=true;requestAnimationFrame(()=>{paintAutoBar.queued=false;paintAutoBar();applyScope();});}}).observe(app,{childList:true,subtree:true,attributes:true,attributeFilter:['aria-selected']});
 let autoAt=0,autoMiss=false,autoMisses=0;
 function autoSettle(){if(autoMiss)autoMisses++;else autoMisses=0;autoMiss=false;const old=$('#refresh-stale');if(autoMisses<3){old?.remove();return;}if(old||!person)return;const p=document.createElement('p');p.id='refresh-stale';p.className='notice';p.setAttribute('role','status');p.textContent='最新の情報を取得できていません。通信状態を確認してください。表示は最後に取得できた内容で、入力中の内容は残しています。';app.prepend(p);}
 // 画面の自動再描画（一定間隔・表示へ戻ったとき・ウィンドウのフォーカス）は、イベント詳細（申し込み・タイムテーブルの最新化に必要）だけで行う。ほかの画面は、入力中の内容や開いた枠を壊さないよう、操作したときだけ更新する（2026-12-28 実機検証V22の指摘）。
 // イベント詳細のうち、他の人の操作がすぐ見えないと困る面だけ：イベント（申し込み・タイムテーブル）、参加者（受付）、当日進行。通知・監査・バックアップなどのタブでは更新しない。
 function eventRoute(){if(!/^#\/events\/[^/?]+/.test(location.hash))return false;const t=document.querySelector('[data-event-tab][aria-selected="true"],[data-ops-tab][aria-selected="true"]');return !t||['main','roster','checkin','progress','progress-admin'].includes(t.dataset.eventTab||t.dataset.opsTab);}
 let pointerAt=0,pointerOn=false;for(const [t,on] of [['pointerdown',true],['pointerup',false],['pointercancel',false]])document.addEventListener(t,()=>{pointerOn=on;pointerAt=Date.now();},true);
 function autoTick(resumed){if(!person||pending||document.hidden||!autoOn()||autoMem===false||pointerOn||window.SemApprovalsView.route(location.hash)||window.SemAccountView.active()||window.SemAdminUsers.holding()||window.SemEventPresetView.editing()||window.SemCheckinItemView.editing()||window.SemEventView.editing())return;if(!resumed&&Date.now()-autoAt<5000)return;if(dialog.open){if(dialog.dataset.profileId)openProfile(dialog.dataset.profileId,true);return;}if(eventRoute()&&!document.activeElement?.closest('.roster-table button,.profile-qr,.invitation-link-panel')){autoAt=Date.now();refresh(true,true);}}
 setInterval(()=>autoTick(false),7500);document.addEventListener('visibilitychange',()=>{if(!document.hidden)autoTick(true);});
 // メールなしログインの待機：非表示で中断・表示へ戻ったら取り直す（ログイン画面の表示中だけ）。
 document.addEventListener('visibilitychange',()=>{if(document.hidden)stopConditional();else if(!conditional&&!pending)startLogin();});
 window.addEventListener('pagehide',()=>{window.SemProfileView.reset();window.SemProfileView.guestReset();window.SemAdminUsers.reset();window.SemEventPresetView.reset();window.SemCheckinItemView.reset();window.SemMailSettingsView.reset();window.SemMailTemplateView.reset();window.SemAdminNotificationView.reset();window.SemServiceRestoreView.reset();window.SemAppearanceView.reset();cancel();person=null;authEpoch++;window.SemEventView.commentActor(null);brand();header();app.replaceChildren();if(dialog.open)dialog.close();$('#dialog-title').textContent='';$('#dialog-body').replaceChildren();});
 window.SemProfileView.attach({actor:()=>person?.id??null,expired:()=>profileFailure({unauthorized:true}),reload:()=>refresh(true),dialogNotice:notice,renamed:name=>{if(person&&typeof name==='string')person.displayName=name;}});
 // ウィンドウの再フォーカスはセッションの取り直し（refresh）を起こすが、ログイン画面でメールを入力中・入力済みのときは画面を作り直さない（入力が消え、直後のログイン操作が空欄で止まるため）。
 function loginTyping(){const f=$('#login-form');return !!f&&f.elements.email.value!=='';}
 window.addEventListener('hashchange',()=>{menuCollapsed.clear();renderMenuTree();});window.addEventListener('hashchange',refresh);window.addEventListener('pageshow',e=>{if(e.persisted)refresh();});window.addEventListener('focus',()=>{if(person){if(eventRoute())setTimeout(()=>autoTick(true),500);/* イベント詳細だけ、戻って0.5秒後に最新へ（戻った直後のクリックを空振りさせない。押している間・編集中は更新しない） */return;}/* ログイン後はフォーカスで画面を作り直さない（復帰直後のクリックが空振りするため。イベント詳細は定期更新が最新化する） */if(!pending&&!dialog.open&&!loginTyping()&&!window.SemAdminUsers.editing()&&!window.SemEventPresetView.editing()&&!window.SemCheckinItemView.editing()&&!window.SemAdminNotificationView.editing()&&!window.SemEventView.editing()&&!window.SemRegistrationView.busy()&&!window.SemRecoveryView.busy()&&!window.SemSetupView.busy()&&!window.SemMailSettingsView.active()&&!window.SemMailTemplateView.active()&&!window.SemAccountView.active())refresh();});
 refresh();
})();
