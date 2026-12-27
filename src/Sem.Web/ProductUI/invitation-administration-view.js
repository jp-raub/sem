'use strict';
// 全体管理者の招待管理（参照＋WP23 PR⑥の書込み）。判断・直接発行・緊急失効は各APIの200（形式検査済み）だけを成功とし、結果不明は同じ操作番号で再送する。
// 台帳／発行済み一覧の「リンクを表示」は押したときだけ取得する。状態はメモリだけ（端末保存・console・模擬認証を使わない）。
window.SemInvitationAdministration=(()=>{
 const keys=(v,s)=>v&&Object.keys(v).sort().join(',')===s,id=v=>typeof v==='string'&&v.length>0&&v.length<=128,text=(v,n)=>v===null||typeof v==='string'&&v.length<=n,date=v=>v===null||typeof v==='string'&&Number.isFinite(Date.parse(v));
 function valid(v){if(!keys(v,'actorId,links,moreLinks,moreRequests,page,requests,siteName')||!id(v.actorId)||typeof v.siteName!=='string'||!Number.isInteger(v.page)||v.page<0||typeof v.moreRequests!=='boolean'||typeof v.moreLinks!=='boolean'||!Array.isArray(v.requests)||v.requests.length>100||!Array.isArray(v.links)||v.links.length>100)return false;
  if(!v.requests.every(x=>keys(x,'record,requesterName')&&text(x.requesterName,2000))||!v.links.every(x=>keys(x,'issuerName,purpose,record,requesterName,revocationReason,revokedAt,revokerName,source')&&['Direct','Request','Unknown'].includes(x.source)&&text(x.requesterName,2000)&&text(x.issuerName,2000)&&text(x.purpose,500)&&text(x.revokerName,2000)&&text(x.revocationReason,500)&&date(x.revokedAt)))return false;
  return window.SemInvitationView.valid({actorId:v.actorId,displayName:'',siteName:v.siteName,isAdmin:true,page:v.page,moreRequests:v.moreRequests,moreLinks:v.moreLinks,requests:v.requests.map(x=>x.record),links:v.links.map(x=>x.record)});
 }
 const states={Pending:'確認待ち',Approved:'許可',Rejected:'拒否',LegacyApproved:'旧方式で発行済み',Unknown:'旧記録（不明）',Disabled:'無効',Expired:'期限切れ',Full:'人数上限到達',Active:'有効'};
 // ---- 書込み（WP23 PR⑥）。送信先は 判断・直接発行・失効 のPOST3本だけ。 ----
 let sub=null,flash='',shown=null,lnote=null,linkBusy=false;
 const uuid=()=>crypto.randomUUID?crypto.randomUUID():'xxxxxxxx-xxxx-4xxx-yxxx-xxxxxxxxxxxx'.replace(/[xy]/g,c=>{const r=crypto.getRandomValues(new Uint8Array(1))[0]&15;return (c==='x'?r:(r&3|8)).toString(16);});
 const LONE=/[\ud800-\udbff](?![\udc00-\udfff])|(?<![\ud800-\udbff])[\udc00-\udfff]/;
 const textOf=(raw,empty)=>{const t=String(raw).replace(/\r\n/g,'\n').trim();return (empty||t.length>=1)&&t.length<=500&&!LONE.test(t)&&!/[\p{Cc}\p{Cf}]/u.test(t.replace(/\n/g,''))?t:null;};
 const intOf=(raw,min,max)=>/^\d{1,2}$/.test(String(raw).trim())&&Number(raw)>=min&&Number(raw)<=max?Number(raw):null;
 const MSG={
  purpose:'発行目的を入力してください（500文字以内。改行以外の制御文字は使えません）。',
  reason:'失効理由を入力してください（500文字以内。改行以外の制御文字は使えません）。',
  comment:'依頼者へのコメントは500文字以内で、改行以外の制御文字は使えません。',
  count:'招待人数は1〜5の整数で入力してください。',
  days:'有効期間は1〜7の整数で入力してください。',
  decision:'許可または拒否を選択してください。',
  id:'対象を確認できません。閉じて画面を読み込み直してください。',
  body:'入力内容を確認してください。',operationId:'入力内容を確認してください。'
 };
 const UNKNOWN='処理できたかどうかを確認できませんでした。処理済みの可能性があります。「結果を確認する」を押すと同じ内容で再送して確認します（処理済みなら二重には発行・変更されません）。';
 const API='/api/ui/administration/invitations';
 const field=(root,name)=>root.querySelector(`[name=${name}]`);
 function collect(cur,root){
  if(cur.kind==='direct'){
   const purpose=textOf(field(root,'DirectReason')?.value??'',false),count=intOf(field(root,'DirectCount')?.value??'',1,5),days=intOf(field(root,'DirectDays')?.value??'',1,7);
   const bad=purpose===null?['purpose','DirectReason']:count===null?['count','DirectCount']:days===null?['days','DirectDays']:null;
   return bad?{bad}:{fields:{purpose,count,days},url:API+'/direct',expect:{count}};
  }
  if(cur.kind==='decision'){
   const decision=field(root,'InviteDecision')?.value,comment=textOf(field(root,'InviteDecisionNote')?.value??'',true);
   const bad=decision!=='Approved'&&decision!=='Rejected'?['decision','InviteDecision']:comment===null?['comment','InviteDecisionNote']:null;
   return bad?{bad}:{fields:{decision,comment},url:API+'/requests/'+encodeURIComponent(cur.id)+'/decision',expect:{decision,count:cur.count}};
  }
  const reason=textOf(field(root,'RevocationReason')?.value??'',false);
  return reason===null?{bad:['reason','RevocationReason']}:{fields:{reason},url:API+'/'+encodeURIComponent(cur.id)+'/revoke',expect:{}};
 }
 async function post(url,body){
  const c=await fetch('/api/auth/csrf',{cache:'no-store',credentials:'same-origin'});
  if(c.status===401)return {status:401};
  if(!c.ok)return {status:0};
  const token=(await c.json()).token;if(typeof token!=='string')return {status:0};
  const r=await fetch(url,{method:'POST',cache:'no-store',credentials:'same-origin',headers:{'Content-Type':'application/json','X-CSRF-TOKEN':token},body});
  let json=null;try{const t=await r.text();if(t.length<=65536)json=JSON.parse(t);}catch{json=null;}
  return {status:r.status,json};
 }
 const stamp=v=>typeof v==='string'&&Number.isFinite(Date.parse(v));
 function okShape(cur,j){
  if(cur.kind==='direct'){const i=j?.invitation;return keys(j,'invitation')&&keys(i,'createdAt,expiresAt,id,limit,uses')&&id(i.id)&&i.limit===cur.expect.count&&i.uses===0&&stamp(i.createdAt)&&stamp(i.expiresAt);}
  if(cur.kind==='decision'){
   const q=j?.request,i=j?.invitation;
   if(!keys(j,'invitation,request')||!keys(q,'decidedAt,id,status')||q.id!==cur.id||q.status!==cur.expect.decision||!stamp(q.decidedAt))return false;
   return cur.expect.decision==='Rejected'?i===null:keys(i,'expiresAt,id,limit')&&id(i.id)&&i.limit===cur.expect.count&&stamp(i.expiresAt);
  }
  return keys(j,'id,revokedAt,state')&&j.id===cur.id&&j.state==='Disabled'&&stamp(j.revokedAt);
 }
 const DONE={
  direct:()=>'招待リンクを発行しました。「発行された招待リンク」から表示できます。直接発行では通知を作成しません（Push・メールも送りません）。',
  decisionApproved:()=>'依頼を許可し、招待リンクを発行しました。「発行された招待リンク」から表示できます。依頼者の受信箱へ結果を通知します（Push・メールは送らず、既読・到達は確認しません）。',
  decisionRejected:()=>'依頼を拒否しました。依頼者の受信箱へ結果を通知します（Push・メールは送らず、既読・到達は確認しません）。',
  revoke:()=>'招待リンクを緊急失効しました。新規登録だけを停止し、登録済みのユーザーには影響しません。'
 };
 async function submit(env){
  const cur=sub,root=document.querySelector('#dialog-body'),err=document.querySelector('#modal-error'),button=document.querySelector('#modal-submit');
  if(!cur||cur.busy||!root||!button)return;
  const say=t=>{if(err)err.textContent=t;};
  let text=cur.body;
  if(!cur.unknown){
   const c=collect(cur,root);
   if(c.bad){say(MSG[c.bad[0]]);field(root,c.bad[1])?.focus();return;}
   cur.operationId=uuid();cur.url=c.url;cur.expect=c.expect;text=JSON.stringify({operationId:cur.operationId,...c.fields});
  }
  cur.busy=true;button.disabled=true;say('');
  const fields=[...root.querySelectorAll('textarea,input,select')];fields.forEach(f=>{if(f.tagName==='SELECT')f.disabled=true;else f.readOnly=true;});
  let r;try{r=await post(cur.url,text);}catch{r={status:0};}
  const good=r.status===200&&okShape(cur,r.json);
  if(sub!==cur){if(good)env.saved(cur.kind);return;} // 送信中に閉じた。結果は一覧の再取得だけで示す。
  cur.busy=false;
  if(r.status===401){closeLink();env.unauthorized();return;}
  if(good){flash=cur.kind==='decision'?DONE['decision'+cur.expect.decision]():DONE[cur.kind]();env.close();env.saved(cur.kind);return;}
  const fail=t=>{cur.unknown=false;cur.body=null;say(t);fields.forEach(f=>{if(f.tagName==='SELECT')f.disabled=false;else f.readOnly=false;});button.textContent=cur.label;button.disabled=false;};
  const refreshWith=t=>{flash=t;env.close();env.saved('refresh');};
  if(r.status===400)return fail(MSG[r.json?.code]||MSG.body);
  if(r.status===403)return fail('全体管理者の権限を確認できないため、この操作はできません。');
  if(r.status===404)return refreshWith('対象が見つかりませんでした。最新の状態を表示しています。');
  if(r.status===409){
   const code=r.json?.code;
   if(code==='requestDecided')return refreshWith('この依頼は、ほかの管理者が先に判断しました。最新の状態を表示しています。');
   if(code==='alreadyRevoked')return refreshWith('このリンクはすでに失効しています。最新の状態を表示しています。');
   if(code==='requestInvalid')return fail('この依頼は内容に不備があるため許可できません。拒否はできます。');
   if(code==='requesterInactive')return fail('依頼者が現在利用できない状態のため許可できません。拒否はできます。');
   return fail('この操作番号は別の内容で使用済みです。内容を確認して、もう一度送信してください。');
  }
  if(r.status===429)return fail('操作が多すぎます。しばらく待ってからもう一度お試しください。');
  // 通信失敗・5xx・不正な成功応答＝結果不明。処理済みの可能性があるため成功と断定せず、同じ操作番号・同じ内容で確認する。
  cur.unknown=true;cur.body=text;button.textContent='結果を確認する';button.disabled=false;
  say((r.status>=500?'サーバーで問題が発生しました。':r.status===0?'通信できませんでした。':'応答を確認できませんでした。')+UNKNOWN);
 }
 function closeEditor(){sub=null;}

 // ---- 有効なリンクの表示（WP23 PR⑥）。押したときだけ GET /api/ui/administration/invitations/{id}/link。トークンはメモリ（shown）と入力欄の value プロパティだけ。 ----
 const TOKEN=/^[A-Za-z0-9_-]{16,128}$/;
 const LINKERR={409:'このリンクは使えません（失効・期限切れ・人数上限のいずれかです）。一覧を更新します。',404:'このリンクは見つかりません。一覧を更新します。',422:'このリンクは取り出せないため表示できません。',429:'操作が多すぎます。しばらく待ってからもう一度お試しください。',403:'この操作はこのログイン状態では使用できません。'};
 const tableOf=card=>card.tagName==='TR'?card.closest('.invitation-admin-ledger')?.querySelector('.table-wrap'):null; // 台帳の行ではtableの上へ置く（行の中には置かない）
 const place=(card,node)=>{const table=tableOf(card);if(table)table.before(node);else card.append(node);};
 function closeLink(){shown=null;document.querySelector('.invitation-link-panel')?.remove();document.querySelectorAll('.invitation-link-error').forEach(e=>e.remove());}
 function linkNote(card,text){
  document.querySelectorAll('.invitation-link-error').forEach(e=>e.remove());
  if(!card||!text)return;
  const p=document.createElement('p');p.className='invitation-link-error';p.setAttribute('role','alert');p.textContent=text;place(card,p);
 }
 async function showLink(button,actor,env){
  const card=button.closest('[data-ledger-id],[data-invitation-admin-record]'),linkId=button.dataset.invitationShow;
  if(linkBusy||!card)return;
  linkBusy=true;button.disabled=true;linkNote(card,'');
  let status=0,token=null;
  try{const r=await fetch(API+'/'+encodeURIComponent(linkId)+'/link',{cache:'no-store',credentials:'same-origin'});status=r.status;if(r.ok){const t=await r.text();const j=t.length<=1024?JSON.parse(t):null;token=keys(j,'token')&&TOKEN.test(j.token)?j.token:null;}}catch{status=0;token=null;}
  linkBusy=false;
  if(!card.isConnected)return; // 取得中に画面が描き直された（遅れた応答は表示しない）
  button.disabled=false;
  if(status===401){closeLink();env.unauthorized();return;}
  if(status===200&&token){closeLink();shown={id:linkId,actor,route:location.hash,url:location.origin+'/#/register?invite='+encodeURIComponent(token)};draw(card);return;}
  linkNote(card,LINKERR[status]||'リンクを表示できませんでした。時間をおいてもう一度お試しください。');
  if(status===409||status===404){lnote={id:linkId,text:LINKERR[status]};env.load();}
 }
 function draw(card){
  if(!card||!shown)return;
  document.querySelector('.invitation-link-panel')?.remove();
  const panel=document.createElement('div'),label=document.createElement('label'),cap=document.createElement('span'),input=document.createElement('input'),note=document.createElement('p'),copy=document.createElement('button'),hide=document.createElement('button'),warn=document.createElement('p');
  panel.className='invitation-link-panel';panel.setAttribute('role','group');panel.setAttribute('aria-label','招待リンク');
  cap.className='compact-caption';cap.textContent='招待リンク';
  input.readOnly=true;input.type='text';input.id='invitation-link';input.autocomplete='off';input.spellcheck=false;input.value=shown.url; // value プロパティだけ（DOM属性へ残さない）
  label.append(cap,input);
  warn.className='tiny muted';warn.textContent='このリンクを知っている人は、人数の上限まで登録できます。招待したい人にだけ共有してください。';
  copy.type='button';copy.textContent='コピー';hide.type='button';hide.textContent='閉じる';
  note.className='tiny';note.setAttribute('role','status');note.id='invitation-link-status';
  const manual=()=>{input.focus();input.select();note.textContent='自動でコピーできませんでした。選択したリンクを手動でコピーしてください。';};
  copy.onclick=async()=>{
   note.textContent='';
   try{if(navigator.clipboard?.writeText){await navigator.clipboard.writeText(input.value);note.textContent='コピーしました。';return;}}catch{}
   input.focus();input.select();let ok=false;try{ok=document.execCommand('copy');}catch{ok=false;}
   if(ok)note.textContent='コピーしました。';else manual();
  };
  const back=shown.id;
  hide.onclick=()=>{closeLink();document.querySelector(`[data-invitation-show="${CSS.escape(back)}"]`)?.focus();};
  panel.append(label,warn,copy,hide,note);place(card,panel);copy.focus();
 }
 window.addEventListener('hashchange',()=>{if(!shown||location.hash!==shown.route)closeLink();});window.addEventListener('pagehide',closeLink);
 function render(v,{app,esc,dateText,ledger,bare,open,load,unauthorized}){if(shown&&(shown.actor!==v.actorId||shown.route!==location.hash||!v.links.some(x=>x.record.id===shown.id&&x.record.state==='Active'&&x.source!=='Unknown')))closeLink();const note=flash;flash='';const noteHtml=note?`<p role="status" id="invitation-admin-note">${esc(note)}</p>`:'';const stamp=n=>n?esc(dateText(n)):'不明',name=n=>esc(n??'旧記録（不明）');
  const htmlB=()=>`<div class="heading"><div><h1>招待管理</h1><p>全体管理者は直接発行、またはユーザーからのリクエストを確認して許可／拒否できます。</p></div></div><section class="panel direct-invitation-panel"><h2>全体管理者による直接発行</h2><p>リクエスト不要で人数・期限付きリンクを発行できます。</p><button id="direct-invitation" class="primary">招待リンクを直接発行</button><p class="tiny muted">発行したリンクは「発行された招待リンク」から表示できます。直接発行では通知を作成しません（Push・メールも送りません）。</p>${noteHtml}</section><section class="panel invitation-requests"><h2>招待リンク発行リクエストの確認・許可／拒否</h2>${v.requests.map(x=>{const r=x.record;return `<article data-invitation-request="${esc(r.id)}"><strong>${name(x.requesterName)}</strong><span class="badge">${states[r.status]}</span><p>${esc(r.reason)}</p><p>${r.count}名 ／ ${r.days}日 ／ ${stamp(r.createdAt)}</p>${r.decisionComment?`<p>管理者コメント：${esc(r.decisionComment)}</p>`:''}${r.status!=='Pending'?`<small>判断：${name(r.deciderName)} ／ ${stamp(r.decidedAt)}</small>`:`<button id="review-${esc(r.id)}" data-invitation-review="${esc(r.id)}">詳細を確認・許可／拒否</button>`}</article>`;}).join('')||'<p>リクエストはありません。</p>'}</section><section class="panel issued-invitation-links"><h2>発行された招待リンク</h2><p class="tiny muted">有効なリンクは「リンクを表示」を押したときだけ取得します（一覧には秘密を含めません）。旧方式を含む台帳は<a href="#/admin/users">サービス管理の招待リンク一覧</a>で確認できます。</p>${v.links.filter(x=>x.source!=='Unknown').map(x=>{const r=x.record;return `<article data-invitation-admin-record="${esc(r.id)}"><span class="badge">${states[r.state]}</span><p>依頼者：${x.source==='Direct'?'不要（直接発行）':name(x.requesterName)} ／ 登録済み ${r.uses} / ${r.limit===null?'上限不明':r.limit+'名'}</p><p>有効期限：${stamp(r.expiresAt)}</p>${['Disabled','Expired','Full'].includes(r.state)?'<p class="muted">失効したリンクです。新規登録には利用できません。</p>':r.state==='Active'?`<button data-invitation-show="${esc(r.id)}">リンクを表示</button>`:'<p class="muted">条件が不明な旧記録のためリンクは表示できません。</p>'}</article>`;}).join('')||'<p>発行方式を確認できる記録はありません。</p>'}</section>`;
  if(ledger&&bare){const t=document.createElement('template');t.innerHTML=htmlB();app.replaceChildren();for(const sel of ['.direct-invitation-panel','.invitation-requests']){const n=t.content.querySelector(sel);if(n)app.append(n);}}
  else app.innerHTML=ledger?'<div class="heading"><div><h1>サービス管理</h1></div></div><section class="panel" id="unconnected-scope"><p>アカウント表の閲覧・管理者による認証の復旧の開始・全体管理者の権限の変更はメニューの「ユーザー一覧」で行います。サイト名・説明の変更、テーマ定義とサイトの既定テーマの変更、演奏パートのプリセットとプロフィールの追加設問の管理は接続済みです。他の人のプロフィールの編集は提供しません（本人だけが自分のプロフィールを編集できます）。この画面ではアカウントの削除は提供しません。招待の判断・直接発行・緊急失効と招待リンクの表示は接続済みです（依頼の受信と判断結果は受信箱へ通知します。Push・メールは未対応で、既読・到達は確認しません）。</p>'+noteHtml+'<a href="#/invitations/manage">招待リクエストの確認へ</a></section>':htmlB();

  if(ledger)app.insertAdjacentHTML('beforeend',`<section class="panel invitation-admin-ledger"><h2>招待リンク一覧</h2><p class="tiny muted">依頼者と承認／発行者を確認できます。リンクは「リンクを表示」を押したときだけ取得します。緊急失効は理由を記録して新規登録だけを停止します（登録済みのユーザーには影響しません）。</p><div class="table-wrap"><table><thead><tr>${['リンク','発行方式','リクエスト元','承認／発行者','登録人数','発行日時','有効期限','状態','緊急失効'].map(s=>'<th>'+s+'</th>').join('')}</tr></thead><tbody>${v.links.map(x=>{const r=x.record;return `<tr data-ledger-id="${esc(r.id)}"><td>${r.state==='Active'&&x.source!=='Unknown'?`<button class="compact" data-invitation-show="${esc(r.id)}">リンクを表示</button>`:'表示できません'}</td><td>${x.source==='Direct'?'管理者の直接発行':x.source==='Request'?'リクエスト承認':'旧記録'}</td><td>${x.source==='Direct'?'不要（直接発行）':x.source==='Request'?name(x.requesterName):'旧記録（不明）'}</td><td>${name(x.issuerName)}</td><td>${r.uses} / ${r.limit??'上限不明'}</td><td>${stamp(r.createdAt)}</td><td>${stamp(r.expiresAt)}</td><td>${states[r.state]}${x.revokedAt||x.revocationReason?`<small>失効：${stamp(x.revokedAt)}<br>${name(x.revokerName)}<br>${esc(x.revocationReason??'旧記録（理由不明）')}</small>`:''}</td><td><button class="danger compact" id="revoke-${esc(r.id)}" data-emergency-revoke="${esc(r.id)}" ${r.state==='Disabled'?'disabled':''}>緊急失効</button></td></tr>`;}).join('')}</tbody></table></div>${v.links.length===0?'<p>発行記録はありません。</p>':''}</section>`);
  app.insertAdjacentHTML('beforeend',`<div class="actions"><button id="admin-invitations-prev" ${v.page===0?'disabled':''}>前の100件</button><button id="admin-invitations-next" ${!(ledger?v.moreLinks:v.moreRequests)?'disabled':''}>次の100件</button></div><p class="tiny muted" role="status">${v.page+1}ページ目・各100件まで。</p>`);
  app.querySelector('#direct-invitation')?.addEventListener('click',()=>open('direct',null,'direct-invitation'));
  app.querySelectorAll('[data-invitation-review]').forEach(b=>b.onclick=()=>open('decision',b.dataset.invitationReview,b.id));app.querySelectorAll('[data-emergency-revoke]').forEach(b=>b.onclick=()=>open('revoke',b.dataset.emergencyRevoke,b.id));
  app.querySelector('#admin-invitations-prev').onclick=()=>load(v.page-1);app.querySelector('#admin-invitations-next').onclick=()=>load(v.page+1);
  const find=i=>app.querySelector(`[data-ledger-id="${CSS.escape(i)}"],[data-invitation-admin-record="${CSS.escape(i)}"]`);
  app.querySelectorAll('[data-invitation-show]').forEach(b=>{b.onclick=()=>showLink(b,v.actorId,{load:()=>load(v.page),unauthorized});});
  if(shown)draw(find(shown.id));if(lnote){linkNote(find(lnote.id),lnote.text);lnote=null;}
 }
 function editor(kind,v,id,esc,dateText){sub=null;const label=(name,required,html)=>`<label data-field-extra="" data-explicit-required="false"><span class="compact-caption">${name}<span class="field-status ${required?'required':'optional'}">${required?'必須':'任意'}</span></span>${html}</label>`;let body,title,submit;
  if(kind==='direct'){title='招待リンクを直接発行';submit='直接発行';sub={kind,id:null};body='<p>全体管理者はリクエスト・承認を経由せずに発行できます。</p>'+label('発行目的',true,'<textarea name="DirectReason" required maxlength="500"></textarea>')+'<div class="overview-pair">'+label('招待人数',true,'<input name="DirectCount" type="number" value="1" min="1" max="5" step="1" required>')+label('有効期間',true,'<span class="field-help" data-extra-text="日"><button type="button" class="help-button" aria-label="入力説明を表示">?</button><span class="help-text" role="tooltip"></span></span><input name="DirectDays" type="number" value="1" min="1" max="7" step="1" required>')+'</div>';}
  else if(kind==='decision'){const x=v.requests.find(x=>x.record.id===id);if(!x||x.record.status!=='Pending')throw Error('changed');const r=x.record;title='招待リクエストを確認';submit='判断を確定';sub={kind,id,count:r.count};body=`<p><strong>${esc(x.requesterName??'旧記録（不明）')}</strong> ／ ${esc(r.createdAt?dateText(r.createdAt):'不明')}</p><p>${esc(r.reason).replace(/\n/g,'<br>')}</p><p>人数：${r.count}名 ／ 有効期間：${r.days}日（発行から）</p>`+label('判断',false,'<select name="InviteDecision"><option value="Approved">許可してリンクを発行</option><option value="Rejected">拒否</option></select>')+label('依頼者へのコメント',false,'<textarea name="InviteDecisionNote" maxlength="500"></textarea>');}
  else{const x=v.links.find(x=>x.record.id===id);if(!x||x.record.state==='Disabled')throw Error('changed');title='招待リンクを緊急失効';submit='確認して即時失効';sub={kind,id};body='<p><strong>選択した招待リンクの発行記録</strong></p><p>流出したリンクなどの新規登録を直ちに停止します。登録済みのユーザーには影響しません。通常編集の保存・取消とは独立して反映します。</p>'+label('失効理由',true,'<textarea name="RevocationReason" required maxlength="500"></textarea>');}
  Object.assign(sub,{busy:false,unknown:false,body:null,label:submit});return {title,submit,body:body+'<p class="tiny muted" role="status">'+(kind==='revoke'?'':kind==='direct'?'直接発行では通知を作成しません。':'判断結果は依頼者の受信箱へ通知します（Push・メールは送りません）。')+'入力はこの画面のメモリ内だけで、キャンセル・閉じる・Escape・背景操作で破棄します。</p>'};
 }
 return Object.freeze({valid,render,editor,submit,closeEditor,sendable:()=>!!sub&&!sub.busy,closeLink});
})();
