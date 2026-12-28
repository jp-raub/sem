'use strict';
// 本人の依頼・発行記録と、本人の依頼送信（WP23 PR⑤）・有効なリンクの表示／コピー。管理者の判断・直接発行・失効・台帳リンクは invitation-administration-view.js（WP23 PR⑥）が受け持つ。
window.SemInvitationView=(()=>{
 const keys=(v,s)=>v&&Object.keys(v).sort().join(',')===s;
 const date=v=>v===null||typeof v==='string'&&Number.isFinite(Date.parse(v));
 const id=v=>typeof v==='string'&&v.length>0&&v.length<=128;
 const valid=v=>keys(v,'actorId,displayName,isAdmin,links,moreLinks,moreRequests,page,requests,siteName')&&id(v.actorId)&&typeof v.displayName==='string'&&v.displayName.length<=2000&&typeof v.siteName==='string'&&typeof v.isAdmin==='boolean'&&Number.isInteger(v.page)&&v.page>=0&&typeof v.moreLinks==='boolean'&&typeof v.moreRequests==='boolean'&&Array.isArray(v.requests)&&v.requests.length<=100&&Array.isArray(v.links)&&v.links.length<=100&&new Set(v.requests.map(r=>r?.id)).size===v.requests.length&&new Set(v.links.map(r=>r?.id)).size===v.links.length&&v.requests.every(r=>keys(r,'count,createdAt,days,decidedAt,deciderName,decisionComment,id,reason,status')&&id(r.id)&&typeof r.reason==='string'&&r.reason.length<=500&&Number.isInteger(r.count)&&r.count>=1&&r.count<=5&&Number.isInteger(r.days)&&r.days>=1&&r.days<=7&&['Pending','Approved','Rejected','LegacyApproved','Unknown'].includes(r.status)&&date(r.createdAt)&&date(r.decidedAt)&&(r.decisionComment===null||typeof r.decisionComment==='string'&&r.decisionComment.length<=500)&&(r.deciderName===null||typeof r.deciderName==='string'&&r.deciderName.length<=2000))&&v.links.every(r=>keys(r,'createdAt,expiresAt,id,limit,state,uses')&&id(r.id)&&(r.limit===null||Number.isSafeInteger(r.limit)&&r.limit>0)&&Number.isSafeInteger(r.uses)&&r.uses>=0&&date(r.createdAt)&&date(r.expiresAt)&&['Disabled','Expired','Full','Unknown','Active'].includes(r.state));
 function render(v,{app,esc,dateText,open,load,unauthorized}){if(shown&&(shown.actor!==v.actorId||!v.links.some(r=>r.id===shown.id&&r.state==='Active')))shown=null;const note=flash;flash='';const stamp=n=>n?esc(dateText(n)):'日時不明';app.innerHTML=`<div class="heading"><div><h1>招待管理</h1><p>友人を招待するにはリンクの発行を管理者に依頼してください。</p></div></div><section class="panel invitation-requests"><h2>管理者への招待リンク発行リクエスト</h2><button id="request-invitation" class="primary">発行をリクエスト</button><p class="tiny muted">本人の保存済み記録です。送信したリクエストは管理者の確認待ちになります。管理者へ通知します（受信箱のほか、各管理者の通知設定に応じてPush・メールでも届きます。既読・到達は確認しません）。</p>${note?`<p role="status" id="invitation-sent">${esc(note)}</p>`:''}${v.requests.map(r=>`<article data-invitation-request="${esc(r.id)}"><strong>${esc(v.displayName)}</strong><span class="badge">${({Pending:'確認待ち',Approved:'許可',Rejected:'拒否',LegacyApproved:'旧方式で発行済み',Unknown:'旧記録（状態不明）'})[r.status]}</span><p>${esc(r.reason)}</p><p>${r.count}名 ／ ${r.days}日 ／ ${stamp(r.createdAt)}</p>${r.decisionComment?`<p>管理者コメント：${esc(r.decisionComment)}</p>`:''}${r.status!=='Pending'?`<small>判断：${esc(r.deciderName||'旧記録（不明）')} ／ ${stamp(r.decidedAt)}</small>`:''}</article>`).join('')||'<p>リクエストはありません。</p>'}</section><section class="panel issued-invitation-links"><h2>発行された招待リンク</h2><p class="tiny muted">有効なリンクは「リンクを表示」を押したときだけ取得します（一覧にはリンクの秘密を含めません）。</p>${v.links.map(r=>`<article data-invitation-record="${esc(r.id)}"><span class="badge">${({Disabled:'無効',Expired:'期限切れ',Full:'人数上限到達',Unknown:'旧記録（条件不明）',Active:'有効'})[r.state]}</span><p>依頼者：${esc(v.displayName)} ／ 登録済み ${r.uses} / ${r.limit===null?'上限不明':r.limit+'名'}</p><p>有効期限：${stamp(r.expiresAt)}</p><small>発行：${stamp(r.createdAt)}</small>${['Disabled','Expired','Full'].includes(r.state)?'<p class="muted">失効したリンクです。新規登録には利用できません。</p>':r.state==='Active'?`<button data-invitation-show="${esc(r.id)}">リンクを表示</button>`:'<p class="muted">条件が不明な旧記録のためリンクは表示できません。</p>'}</article>`).join('')||'<p>まだ発行されたリンクはありません。</p>'}</section>${v.isAdmin?'<section class="panel" id="invitation-admin-scope"><h2>全体管理者の招待操作</h2><p>この画面では本人の記録だけを表示しています。他の依頼の判断・直接発行・全体台帳・緊急失効は、全体管理者向けの画面（invitation-administration-view.js）で行います。</p></section>':''}<div class="actions"><button id="invitations-prev" ${v.page===0?'disabled':''}>前の100件</button><button id="invitations-next" ${!v.moreLinks&&!v.moreRequests?'disabled':''}>次の100件</button></div><p class="tiny muted" role="status">${v.page+1}ページ目・依頼${v.requests.length}件／発行記録${v.links.length}件（各100件まで）</p>`;app.querySelector('#request-invitation').onclick=open;app.querySelector('#invitations-prev').onclick=()=>load(v.page-1);app.querySelector('#invitations-next').onclick=()=>load(v.page+1);app.querySelectorAll('[data-invitation-show]').forEach(b=>{b.onclick=()=>showLink(b,v.actorId,{load:()=>load(v.page),unauthorized});});if(shown)draw(app.querySelector(`[data-invitation-record="${CSS.escape(shown.id)}"]`));if(lnote){linkNote(app.querySelector(`[data-invitation-record="${CSS.escape(lnote.id)}"]`),lnote.text);lnote=null;}}
 function editor(v){sub={busy:false,unknown:false,body:null,blocked:!!v?.requests?.some(r=>r.status==='Pending')};const label=(text,field)=>`<label data-field-extra="" data-explicit-required="false"><span class="compact-caption">${text}<span class="field-status required">必須</span></span>${field}</label>`;return label('リクエスト理由','<textarea name="InviteReason" required maxlength="500"></textarea>')+'<div class="overview-pair">'+label('招待人数','<input name="InviteCount" type="number" min="1" max="5" step="1" value="1" required>')+label('有効期間','<span class="field-help" data-extra-text="日"><button type="button" class="help-button" aria-label="入力説明を表示">?</button><span class="help-text" role="tooltip"></span></span><input name="InviteDays" type="number" min="1" max="7" step="1" value="1" required>')+'</div><p class="tiny muted">最大5名・7日。期間は管理者が許可してリンクを発行した時点から計算します。同じリンクで人数と期限を管理します。</p><p class="tiny muted">送信すると管理者の確認待ちになります。入力はこの画面のメモリ内だけで、キャンセル・閉じる・Escape・背景操作で破棄されます。送信すると管理者へ通知します（受信箱のほか、各管理者の通知設定に応じてPush・メールでも届きます。既読・到達は確認しません）。</p>'+(sub.blocked?'<p role="alert" id="invitation-pending-note">確認待ちのリクエストがあります。判断されるまで新しいリクエストは送れません。</p>':'');}

 // ---- 依頼の送信（WP23 PR⑤）。送信先は POST /api/ui/invitations/requests だけ。状態はメモリだけ（端末保存・console・模擬認証を使わない）。 ----
 let sub=null,shown=null,flash='',lnote=null,linkBusy=false;
 const uuid=()=>crypto.randomUUID?crypto.randomUUID():'xxxxxxxx-xxxx-4xxx-yxxx-xxxxxxxxxxxx'.replace(/[xy]/g,c=>{const r=crypto.getRandomValues(new Uint8Array(1))[0]&15;return (c==='x'?r:(r&3|8)).toString(16);});
 const LONE=/[\ud800-\udbff](?![\udc00-\udfff])|(?<![\ud800-\udbff])[\udc00-\udfff]/;
 const reasonOf=raw=>{const t=String(raw).replace(/\r\n/g,'\n').trim();return t.length>=1&&t.length<=500&&!LONE.test(t)&&!/[\p{Cc}\p{Cf}]/u.test(t.replace(/\n/g,''))?t:null;};
 const intOf=(raw,min,max)=>/^\d{1,2}$/.test(String(raw).trim())&&Number(raw)>=min&&Number(raw)<=max?Number(raw):null;
 const SEND={
  reason:'リクエスト理由を入力してください（500文字以内。改行以外の制御文字は使えません）。',
  count:'招待人数は1〜5の整数で入力してください。',
  days:'有効期間は1〜7の整数で入力してください。',
  body:'入力内容を確認してください。',operationId:'入力内容を確認してください。'
 };
 const UNKNOWN='送信できたかどうかを確認できませんでした。送信済みの可能性があります。「送信結果を確認する」を押すと同じ内容で再送して確認します（送信済みなら二重には作成されません）。';
 async function postRequest(body){
  const c=await fetch('/api/auth/csrf',{cache:'no-store',credentials:'same-origin'});
  if(c.status===401)return {status:401};
  if(!c.ok)return {status:0};
  const token=(await c.json()).token;if(typeof token!=='string')return {status:0};
  const r=await fetch('/api/ui/invitations/requests',{method:'POST',cache:'no-store',credentials:'same-origin',headers:{'Content-Type':'application/json','X-CSRF-TOKEN':token},body});
  let json=null;try{const t=await r.text();if(t.length<=65536)json=JSON.parse(t);}catch{json=null;}
  return {status:r.status,json};
 }
 const okShape=(j,b)=>keys(j,'count,createdAt,days,id,status')&&id(j.id)&&j.status==='Pending'&&j.count===b.count&&j.days===b.days&&typeof j.createdAt==='string'&&Number.isFinite(Date.parse(j.createdAt));
 async function submit(env){
  const cur=sub,root=document.querySelector('#dialog-body'),err=document.querySelector('#modal-error'),button=document.querySelector('#modal-submit');
  if(!cur||cur.busy||cur.blocked||!root||!button)return;
  const say=t=>{if(err)err.textContent=t;};
  let text=cur.body;
  if(!cur.unknown){
   const reason=reasonOf(root.querySelector('[name=InviteReason]')?.value??''),count=intOf(root.querySelector('[name=InviteCount]')?.value??'',1,5),days=intOf(root.querySelector('[name=InviteDays]')?.value??'',1,7);
   const bad=reason===null?'reason':count===null?'count':days===null?'days':null;
   if(bad){say(SEND[bad]);root.querySelector(`[name=${({reason:'InviteReason',count:'InviteCount',days:'InviteDays'})[bad]}]`)?.focus();return;}
   cur.operationId=uuid();cur.sent={count,days};text=JSON.stringify({operationId:cur.operationId,reason,count,days});
  }
  cur.busy=true;button.disabled=true;say('');
  const fields=[...root.querySelectorAll('textarea,input')];fields.forEach(f=>{f.readOnly=true;});
  let r;try{r=await postRequest(text);}catch{r={status:0};}
  if(sub!==cur){if(r.status===200&&okShape(r.json,cur.sent))env.saved();return;} // 送信中に閉じた。結果は一覧の再取得だけで示す。
  cur.busy=false;
  if(r.status===401){env.unauthorized();return;}
  if(r.status===200&&okShape(r.json,cur.sent)){flash='リクエストを送信しました。管理者の確認をお待ちください。';env.close();env.saved();return;}
  const fail=(t,keep)=>{cur.unknown=false;cur.body=null;say(t);fields.forEach(f=>{f.readOnly=false;});button.textContent='リクエストを送信';button.disabled=!!keep;};
  if(r.status===400)return fail(SEND[r.json?.code]||SEND.body);
  if(r.status===403)return fail('この操作はこのログイン状態では使用できません。');
  if(r.status===409){
   if(r.json?.code==='pendingExists'){cur.blocked=true;return fail('確認待ちのリクエストがあります。判断されるまで新しいリクエストは送れません。',true);}
   return fail('この操作番号は別の内容で使用済みです。内容を確認して、もう一度送信してください。');
  }
  if(r.status===429)return fail('操作が多すぎます。しばらく待ってからもう一度お試しください。');
  // 通信失敗・5xx・不正な成功応答＝結果不明。送信済みの可能性があるため成功と断定せず、同じoperationId・同じ内容で確認する。
  cur.unknown=true;cur.body=text;button.textContent='送信結果を確認する';button.disabled=false;
  say((r.status>=500?'サーバーで問題が発生しました。':r.status===0?'通信できませんでした。':'応答を確認できませんでした。')+UNKNOWN);
 }

 // ---- 有効なリンクの表示・コピー（WP23 PR⑤）。クリックしたときだけ GET /api/ui/invitations/{id}/link を呼ぶ。トークンはメモリ（shown）と入力欄の value プロパティだけ。 ----
 const TOKEN=/^[A-Za-z0-9_-]{16,128}$/;
 const LINKERR={409:'このリンクは使えません（失効・期限切れ・人数上限のいずれかです）。一覧を更新します。',404:'このリンクは見つかりません。一覧を更新します。',422:'このリンクは取り出せないため表示できません。管理者へ確認してください。',429:'操作が多すぎます。しばらく待ってからもう一度お試しください。',403:'この操作はこのログイン状態では使用できません。'};
 function closeLink(){shown=null;document.querySelector('.invitation-link-panel')?.remove();document.querySelectorAll('.invitation-link-error').forEach(e=>e.remove());}
 function linkNote(card,text){if(!card)return;card.querySelectorAll('.invitation-link-error').forEach(e=>e.remove());if(!text)return;const p=document.createElement('p');p.className='invitation-link-error';p.setAttribute('role','alert');p.textContent=text;card.append(p);}
 async function showLink(button,actor,env){
  const card=button.closest('[data-invitation-record]'),linkId=button.dataset.invitationShow;
  if(linkBusy||!card)return;
  linkBusy=true;button.disabled=true;linkNote(card,'');
  let status=0,token=null;
  try{const r=await fetch('/api/ui/invitations/'+encodeURIComponent(linkId)+'/link',{cache:'no-store',credentials:'same-origin'});status=r.status;if(r.ok){const t=await r.text();const j=t.length<=1024?JSON.parse(t):null;token=keys(j,'token')&&TOKEN.test(j.token)?j.token:null;}}catch{status=0;token=null;}
  linkBusy=false;
  if(!card.isConnected)return; // 取得中に画面が描き直された（遅れた応答は表示しない）
  button.disabled=false;
  if(status===401){env.unauthorized();return;}
  if(status===200&&token){closeLink();shown={id:linkId,actor,url:location.origin+'/#/register?invite='+encodeURIComponent(token)};draw(card);return;}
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
  hide.onclick=()=>{const b=card.querySelector('[data-invitation-show]');closeLink();b?.focus();};
  panel.append(label,warn,copy,hide,note);card.append(panel);copy.focus();
 }
 window.addEventListener('hashchange',()=>{if(location.hash!=='#/invitations/manage')closeLink();});window.addEventListener('pagehide',closeLink);
 let tip=null,epoch=0;
 function hideTip(){document.querySelector('#dialog-body .help-button')?.removeAttribute('aria-describedby');tip?.remove();tip=null;}
 async function bindEditor(root){const reason=root.querySelector('[name=InviteReason],[name=DirectReason],[name=RevocationReason]');if(reason)reason.oninput=()=>reason.setCustomValidity(reason.value.trim()?'':'理由・目的を入力してください。');const version=++epoch;const button=root.querySelector('.help-button');if(!button)return;let text='説明文を読み込めませんでした。';const show=()=>{hideTip();tip=document.createElement('div');tip.id='invitation-days-help';tip.className='help-float compact-field-tip';tip.setAttribute('role','tooltip');tip.textContent=text;document.querySelector('#dialog').append(tip);if(tip.showPopover){tip.popover='manual';tip.showPopover();}const r=button.getBoundingClientRect(),t=tip.getBoundingClientRect();tip.style.left=Math.max(8,Math.min(r.left,innerWidth-t.width-8))+'px';tip.style.top=(r.bottom+8+t.height>innerHeight?Math.max(8,r.top-t.height-8):r.bottom+8)+'px';button.setAttribute('aria-describedby',tip.id);};button.onclick=e=>{e.preventDefault();e.stopPropagation();show();};button.onfocus=show;button.onmouseenter=show;button.onmouseleave=hideTip;button.onblur=hideTip;
 try{const r=await fetch('/assets/invitation-help.ja.json',{cache:'no-store',credentials:'same-origin'});if(!r.ok)throw Error('help');const c=await r.json();if(typeof c?.['invitation.days']==='string'&&c['invitation.days'].length<=2000)text=c['invitation.days'];}catch{}if(version!==epoch||!button.isConnected)return;root.querySelector('.help-text').textContent=text;}
 document.addEventListener('click',e=>{if(!e.target.closest('.field-help,.help-float'))hideTip();});window.addEventListener('scroll',hideTip,true);
 function closeEditor(){epoch++;hideTip();sub=null;if(document.querySelector('#dialog')?.dataset.invitationEditor!=='true')return;document.querySelector('#modal-submit').disabled=false;document.querySelector('#cancel').onclick=null;const origin=document.querySelector('#dialog').dataset.administrativeOrigin;delete document.querySelector('#dialog').dataset.administrativeOrigin;if(origin)document.getElementById(origin)?.focus();else document.querySelector('#request-invitation')?.focus();}
 document.querySelector('#dialog').addEventListener('keydown',e=>{const d=e.currentTarget;if(e.key!=='Tab'||!d.open||d.dataset.invitationEditor!=='true')return;const c=[...d.querySelectorAll('button,input,select,textarea,a[href],[tabindex]')].filter(x=>!x.disabled&&x.tabIndex>=0&&x.getClientRects().length),i=c.indexOf(document.activeElement);if(!c.length)return;if(i<0||!e.shiftKey&&i===c.length-1||e.shiftKey&&i===0){e.preventDefault();c[e.shiftKey?c.length-1:0].focus();}});
 return Object.freeze({valid,render,editor,bindEditor,closeEditor,submit,sendable:()=>!!sub&&!sub.blocked&&!sub.busy,closeLink});
})();
