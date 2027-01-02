'use strict';
// 固定mockの最終event／roster DOMを採用。書込操作は接続の有無を明示する。
window.SemEventView=(()=>{
 let answerPopup=null,answerAnchor=null,suppressAnswerFocus=false,answerHideTimer=null;
 function clearTransient(){clearTimeout(answerHideTimer);answerHideTimer=null;answerPopup?.remove();answerPopup=null;if(answerAnchor){answerAnchor.setAttribute('aria-expanded','false');answerAnchor.removeAttribute('aria-controls');}answerAnchor=null;}
 function answersValid(qs){return Array.isArray(qs)&&qs.every(q=>q&&['id','text','type'].every(k=>typeof q[k]==='string')&&['YesNo','Text'].includes(q.type)&&typeof q.publicText==='boolean'&&Number.isSafeInteger(q.answeredCount)&&q.answeredCount>=0&&Array.isArray(q.groups)&&q.groups.every(g=>g&&(g.value===null||typeof g.value==='string')&&Number.isSafeInteger(g.count)&&g.count>=0&&Array.isArray(g.respondents)&&(g.respondents.length===0||g.count===g.respondents.length)&&g.respondents.every(p=>p&&typeof p.id==='string'&&typeof p.displayName==='string'))&&q.groups.reduce((n,g)=>n+g.count,0)===q.answeredCount&&(q.type==='YesNo'?q.groups.length===2&&q.groups[0].value==='YES'&&q.groups[1].value==='NO'&&!q.publicText:q.publicText?q.groups.every(g=>g.value!==null):q.groups.length===1&&q.groups[0].value===null));}
 // 管理者の代理操作を本人へ示す注意書き（派生表示。本人は消せない・既読管理なし）。理由・回答値は届かない。名前・日時は文字として挿入する。
 function proxyHTML(list,esc,dateText){if(!Array.isArray(list))return '';
  // 何が起きたかがそのまま分かる文にする。代理の登録・回答は操作した管理者の名前を出す（代理操作の設計）。解除は名前を出さない（QRL1）。
  const text={register:c=>`管理者（${c.byName}）が、あなたの代わりに演奏パートを登録しました`,answers:c=>`管理者（${c.byName}）が、あなたの代わりに設問の回答を更新しました`,release:()=>'管理者が、あなたの演奏パートの登録を解除しました',removeSpectator:()=>'管理者が、あなたの観覧のみの申込みを解除しました',selfRelease:()=>'あなたの取り消しの申請が承認され、登録を取り消しました'};
  const named=k=>k==='register'||k==='answers';
  const items=list.filter(c=>c&&text[c.kind]&&typeof c.at==='string'&&Number.isFinite(Date.parse(c.at))&&(named(c.kind)?typeof c.byName==='string':c.byName===null)).slice(0,3);if(!items.length)return '';return `<div class="notice proxy-changes" id="proxy-changes" role="status">${items.map(c=>`<p class="tiny">${esc(text[c.kind](c))}（${esc(dateText(c.at))}）</p>`).join('')}</div>`;}
 const ANSWER_PAGE=20,ANSWER_ROWS=50,COMMENT_PAGE=50,paging={id:null,comments:COMMENT_PAGE,ans:{q:[],t:ANSWER_ROWS,open:false}}; // 「さらに表示」の件数は、定期の再取得で描画し直しても保つ（メモリだけ）
 function answersHTML(qs,esc,lim={q:[],t:ANSWER_ROWS,open:false}){if(!qs.length)return '';const rows=qs.flatMap(q=>q.groups.map(g=>`<tr><th scope="row">${esc(q.text)}</th><td>${esc(g.value===null?'本文非公開':g.value)}</td><td>${g.count===0&&q.publicText?'—':g.count}</td><td>${g.respondents.map(p=>`<a href="#/profiles/${esc(encodeURIComponent(p.id))}">${esc(p.displayName)}</a>`).join(' / ')||'—'}</td></tr>`));return '<section class="panel public-question-results"><h2>追加設問の回答状況</h2><p class="tiny muted">グラフにカーソルを合わせるかタップすると回答者を表示します。キーボードでも開けます。</p>'+qs.map((q,i)=>{const button=(j,label,style='',span=true)=>`<button type="button" class="answer-segment" data-answer-group="${i}:${j}" aria-expanded="false" aria-haspopup="dialog" style="${style}">${span?'<span>':''}${esc(label)}${span?'</span>':''}</button>`;let body;if(q.type==='YesNo')body=q.answeredCount?`<div class="ratio-chart" aria-label="回答数 ${q.answeredCount} 人">${q.groups.map((g,j)=>g.count?button(j,`${g.value} ${Math.round(100*g.count/q.answeredCount)}%：${g.count}`,`flex:${g.count};--bar:${g.value==='YES'?'#21695b':'#996224'}`):'').join('')}</div>`:'<p class="muted">回答はまだありません。</p>';else if(!q.publicText)body='<p class="tiny muted">回答本文は非公開です。</p>'+button(0,`回答済み：${q.answeredCount}`);else{const max=Math.max(1,...q.groups.map(g=>g.count));body='<div class="text-chart">'+(q.groups.slice(0,lim.q[i]||ANSWER_PAGE).map((g,j)=>`<div class="text-chart-row"><span class="answer-label-text">${esc(g.value)}</span>${g.count===0?'':`<div class="bar-track">${button(j,g.count+' 人',`width:${100*g.count/max}%;--bar:#21695b`,false)}</div>`}</div>`).join('')||'<p class="muted">回答はまだありません。</p>')+'</div>'+(q.groups.length>(lim.q[i]||ANSWER_PAGE)?`<p class="tiny muted" role="status">回答の種類：全${q.groups.length}件のうち${lim.q[i]||ANSWER_PAGE}件を表示しています。</p><button type="button" data-answer-more="q${i}">さらに${ANSWER_PAGE}件を表示</button>`:'');}return `<article><h3>${esc(q.text)}</h3>${body}</article>`;}).join('')+`<div class="answer-summary-table"><h3>表で回答状況を確認</h3>`+'<div class="table-wrap"><table><thead><tr><th scope="col">設問</th><th scope="col">回答</th><th scope="col">人数</th><th scope="col">回答者</th></tr></thead><tbody>'+rows.slice(0,lim.t).join('')+'</tbody></table></div>'+(rows.length>lim.t?`<p class="tiny muted" role="status">表の行：全${rows.length}行のうち${lim.t}行を表示しています。</p><button type="button" data-answer-more="table">さらに${ANSWER_ROWS}行を表示</button>`:'')+'</div></section>';}
 function hideSoon(){clearTimeout(answerHideTimer);answerHideTimer=setTimeout(clearTransient,200);}
 function bindAnswers(root,qs,esc){for(const b of root.querySelectorAll('[data-answer-group]')){const [i,j]=b.dataset.answerGroup.split(':').map(Number),group=qs[i].groups[j];let pointer=false;
  function show(x,y){clearTransient();answerAnchor=b;answerPopup=document.createElement('div');answerPopup.id='public-answer-respondents';answerPopup.className='cursor-respondents';answerPopup.setAttribute('role','dialog');answerPopup.setAttribute('aria-label','回答者');answerPopup.style.pointerEvents='auto';answerPopup.innerHTML=group.respondents.map(p=>`<a href="#/profiles/${esc(encodeURIComponent(p.id))}">${esc(p.displayName)}</a>`).join('')||'<span>回答者なし</span>';document.body.append(answerPopup);b.setAttribute('aria-expanded','true');b.setAttribute('aria-controls',answerPopup.id);const box=answerPopup.getBoundingClientRect();answerPopup.style.left=Math.max(8,Math.min(x+12,innerWidth-box.width-8))+'px';answerPopup.style.top=Math.max(8,Math.min(y+12,innerHeight-box.height-8))+'px';answerPopup.onpointerenter=()=>clearTimeout(answerHideTimer);answerPopup.onpointerleave=e=>{if(!b.contains(e.relatedTarget)&&!answerPopup?.contains(document.activeElement))hideSoon();};}
  const fromButton=()=>{const r=b.getBoundingClientRect();show(r.left,r.bottom);};
  b.onpointerdown=()=>{pointer=true;};b.onpointercancel=()=>{pointer=false;};b.onfocus=()=>{if(suppressAnswerFocus){suppressAnswerFocus=false;return;}if(!pointer)fromButton();};
  b.onmouseenter=e=>{clearTimeout(answerHideTimer);if(matchMedia('(hover: hover)').matches)show(e.clientX,e.clientY);};b.onmousemove=e=>{if(matchMedia('(hover: hover)').matches)show(e.clientX,e.clientY);};b.onmouseleave=e=>{if(!answerPopup?.contains(e.relatedTarget)&&!b.contains(document.activeElement)&&!answerPopup?.contains(document.activeElement))hideSoon();};
  b.onclick=e=>{pointer=false;e.preventDefault();if(e.detail===0){fromButton();return;}if(matchMedia('(hover: hover)').matches){fromButton();}else if(answerAnchor===b)clearTransient();else fromButton();};
 }}
 document.addEventListener('pointerdown',e=>{if(answerPopup&&!answerPopup.contains(e.target)&&!answerAnchor?.contains(e.target))clearTransient();});
 document.addEventListener('focusin',e=>{if(answerPopup&&!answerPopup.contains(e.target)&&!answerAnchor?.contains(e.target))clearTransient();});
 window.addEventListener('keydown',e=>{if(e.key==='Escape'&&answerPopup){const b=answerAnchor,restore=answerPopup.contains(document.activeElement);clearTransient();if(restore){suppressAnswerFocus=true;b?.focus();}}});window.addEventListener('wheel',e=>{if(!answerPopup?.contains(e.target))clearTransient();},{passive:true});window.addEventListener('hashchange',clearTransient);

 const preferences='sem-event-tabs-v1';const rosterSort=new Map(),rosterOpen=new Map(),rosterAns=new Map();
 const valid=v=>v&&['id','siteName','title','icon','location','scheduledDate','descriptionHtml','announcementMessage','phaseKind','phaseName','clockFormat','durationFormat'].every(k=>typeof v[k]==='string')&&['Hidden','View','Custom'].includes(v.phaseKind)&&Number.isFinite(Date.parse(v.scheduledDate))&&['seconds','minutes'].includes(v.clockFormat)&&['units','colon'].includes(v.durationFormat)&&typeof v.canManage==='boolean'&&typeof v.canComment==='boolean'&&typeof v.hasHeader==='boolean'&&Number.isSafeInteger(v.maxPicks)&&Number.isSafeInteger(v.ownPhaseSongs)&&Number.isSafeInteger(v.defaultPrepSeconds)&&v.timetable&&Array.isArray(v.timetable.rows)&&v.timetable.rows.every(r=>['id','kind','title','artist','icon','start','end'].every(k=>typeof r[k]==='string')&&['Opening','Song','Transition'].includes(r.kind)&&Number.isFinite(Date.parse(r.start))&&Number.isFinite(Date.parse(r.end))&&Number.isSafeInteger(r.lengthSeconds))&&Array.isArray(v.definitions)&&v.definitions.every(d=>typeof d.id==='string'&&typeof d.name==='string')&&Array.isArray(v.slots)&&v.slots.every(s=>typeof s.id==='string'&&typeof s.songId==='string'&&typeof s.definitionId==='string'&&(s.displayName===null||typeof s.displayName==='string')&&typeof s.isOwn==='boolean'&&(s.userId===undefined||s.userId===null||typeof s.userId==='string')&&(s.locked===undefined||typeof s.locked==='boolean'))&&Array.isArray(v.participants)&&v.participants.every(p=>typeof p.id==='string'&&typeof p.displayName==='string'&&typeof p.spectator==='boolean'&&Array.isArray(p.songs)&&p.songs.every(s=>typeof s.title==='string'&&Array.isArray(s.parts)&&s.parts.every(x=>typeof x==='string')))&&answersValid(v.publicAnswers)&&(v.entryLock===undefined||v.entryLock===null||(typeof v.entryLock==='object'&&Array.isArray(v.entryLock.slotIds)&&v.entryLock.slotIds.every(x=>typeof x==='string')&&typeof v.entryLock.expiresAt==='string'&&typeof v.entryLock.serverNow==='string'))&&Array.isArray(v.comments)&&v.comments.every(c=>typeof c.id==='string'&&/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/.test(c.id)&&typeof c.displayName==='string'&&typeof c.body==='string'&&typeof c.isOwn==='boolean'&&(c.createdAt===null||Number.isFinite(Date.parse(c.createdAt))))&&(v.managedSpectators===undefined||v.managedSpectators===null||Array.isArray(v.managedSpectators)&&v.managedSpectators.every(m=>m&&typeof m.userId==='string'&&typeof m.registeredAt==='string'));
 function selected(user,id){try{const value=JSON.parse(sessionStorage.getItem(preferences)||'{}')[user+':'+id];return ['roster','checkin','manage'].includes(value)?value:'main';}catch{return 'main';}}
 // 運営タブ（data-ops-tab）の選択もイベント×本人×ブラウザータブ単位で記憶し、再読込みで復元する（T53）。保存するのは選択のキーだけ。
 let opsCtx=null;const opsSeen=new WeakSet(),opsRestored=new Set();
 function opsGet(user,id){try{const v=JSON.parse(sessionStorage.getItem(preferences)||'{}')[user+':'+id+':ops'];return typeof v==='string'&&/^[a-z][a-z-]{0,30}$/.test(v)?v:'';}catch{return '';}}
 function opsPut(user,id,value){try{const previous=JSON.parse(sessionStorage.getItem(preferences)||'{}');sessionStorage.setItem(preferences,JSON.stringify({...previous,[user+':'+id+':ops']:value}));}catch{}}
 // 管理者だけのタブ（参加者への通知・バックアップ・監査）には印を付けて、誰でも使うタブと見分けがつくようにする（T27）。mockのCSSは固定なので、製品側で1回だけ<style>を足す（CSPは style-src 'unsafe-inline' を許可済み）。
 // 修正事項（2026-12-29）のイベントページに書かれていない表示は、いったん非表示にするだけで、コードとデータは残す（りょうすけの確認後に削除）。
 // 戻すときはこの1か所の規則を消す。隠す対象：タイムテーブルの開始・終了・既定準備の要約、丸めの説明、凡例、参加者表の件数・並び順の説明。
 function unlistedStyle(){if(document.getElementById('product-unlisted-style'))return;const st=document.createElement('style');st.id='product-unlisted-style';st.textContent=':root[data-mode=dark] .tabs .active{color:var(--paper)}[data-ops-pane=backup]>#backup-manual,[data-ops-pane=backup]>#snapshot-section{border:1px solid var(--line);border-radius:12px;padding:12px;margin-top:16px;min-width:0}.event-layout:has(.entry-under){grid-template-columns:minmax(0,1fr)}.side.entry-under{position:static}.entry-actions{display:flex;gap:8px;flex-wrap:wrap;margin:12px 0}.entry-actions button{width:auto}@keyframes entry-toast-out{0%,90%{opacity:1}100%{opacity:0;visibility:hidden}}.cell.locked{display:inline-block;padding:2px 6px;border:1px dashed currentColor;border-radius:6px;font-size:.8em;opacity:.7;white-space:normal}#entry-lock-left{font-variant-numeric:tabular-nums;font-size:1.15em}.entry-toast{animation:entry-toast-out 6s forwards;position:fixed;right:24px;bottom:24px;max-width:420px;background:#183e35;color:#fff;padding:14px 20px;border-radius:10px;box-shadow:0 8px 30px #0002;z-index:60}#entry-dialog #entry-modal-parts{margin:0 0 12px;padding-left:20px}.roster-answers td{background:var(--soft)}.roster-answer-list{margin:6px 0}.roster-answer-list dt{font-weight:600}.roster-answer-list dd{margin:0 0 6px}#backup-manual{display:none!important}';document.head.append(st);}
 function opsStyle(){unlistedStyle();if(document.getElementById('product-ops-style'))return;const st=document.createElement('style');st.id='product-ops-style';const adm='[data-ops-tab=messages],[data-ops-tab=progress-admin],[data-event-tab=manage],[data-group-tab=other]';st.textContent='.event-tabs[role=tablist]>[role=tab]:is('+adm+'):not([aria-selected=true]){background:var(--soft)}.event-tabs[role=tablist]>[role=tab][data-ops-tab=messages]:after{content:"管理";margin-left:8px;padding:1px 7px;border:1px solid var(--line);border-radius:999px;font-size:11px;font-weight:600;color:var(--muted);vertical-align:2px}.roster-layout{display:grid;gap:16px;grid-template-columns:minmax(0,1fr)}.group-pane>.subtabs{margin-bottom:12px}';document.head.append(st);}
 function opsTrack(app){
  const ctx=opsCtx;if(!ctx)return;opsStyle();
  for(const b of app.querySelectorAll('[data-ops-tab]')){
   if(opsSeen.has(b))continue;opsSeen.add(b);const k=b.dataset.opsTab;
   b.addEventListener('click',()=>opsPut(ctx.user,ctx.id,k));
   const scope=ctx.user+'|'+ctx.id;
   if(!opsRestored.has(scope+'|'+k)&&opsGet(ctx.user,ctx.id)===k){opsRestored.add(scope+'|'+k);setTimeout(()=>{if(b.isConnected&&b.getAttribute('aria-selected')!=='true')b.click();},0);}}}
 function remember(user,id,value){try{const previous=JSON.parse(sessionStorage.getItem(preferences)||'{}');sessionStorage.setItem(preferences,JSON.stringify({...previous,[user+':'+id]:value,[user+':'+id+':ops']:''}));}catch{}}
 const duration=(n,style)=>{if(style==='colon')return n>=3600?`${Math.floor(n/3600)}:${String(Math.floor(n/60)%60).padStart(2,'0')}:${String(n%60).padStart(2,'0')}`:`${Math.floor(n/60)}:${String(n%60).padStart(2,'0')}`;const m=Math.floor(n/60),s=n%60;return s?`${m}分${String(s).padStart(2,'0')}秒`:m>=60?`${Math.floor(m/60)}時間${String(m%60).padStart(2,'0')}分`:`${m}分`;};
 function render(v,options){const {app,esc,dateText,notice,openProfile,userId,openComment,openOverview}=options;
  opsCtx={user:userId,id:v.id};
  const snap=enSnap(),cks=ckSnap()||pgSnap()||nxSnap()||bkSnap()||pxSnap();clearTransient();
  if(overviewScope!==userId+'|'+v.id||!v.canManage)overviewScope=null;if(!overviewScope&&(overviewDraft||hdDraft))overviewReset();
  const editingOverview=overviewScope===userId+'|'+v.id;if(!editingOverview){phaseReset();ttReset();qsReset();rlReset();adReset();}else rlSync(v,options);
  const entryOpen=enOpen(v,editingOverview);enSync(v,userId,entryOpen,editingOverview);
  const clock=value=>new Intl.DateTimeFormat('ja-JP',{timeZone:'Asia/Tokyo',hour:'2-digit',minute:'2-digit',...(v.clockFormat==='seconds'?{second:'2-digit'}:{}),hourCycle:'h23'}).format(new Date(value));
  const badge=`<span class="badge ${v.phaseKind==='Hidden'?'hidden':v.phaseKind==='View'?'view':''}">${esc(v.phaseName)}</span>`,encode=encodeURIComponent(v.id),prefix='event-'+encode;
  const playing=v.participants.filter(p=>!p.spectator).length,watching=v.participants.filter(p=>p.spectator).length;
  const rows=v.timetable.rows.map(row=>`<tr class="${row.kind==='Opening'?'opening-row':''}"><td><strong>${row.kind==='Opening'?'📄 開場・受付開始':`<span class="part-icon" aria-hidden="true">${esc(row.icon)}</span>${esc(row.title)}`}</strong>${row.artist?`<small class="artist-right">${esc(row.artist)}</small>`:''}</td><td class="time" title="${row.prepStart?esc(dateText(row.prepStart)):''}">${row.prepStart?clock(row.prepStart):'—'}</td><td class="time" title="${esc(dateText(row.start))}">${clock(row.start)}</td><td class="duration">${duration(row.lengthSeconds,v.durationFormat)}</td><td class="time" title="${esc(dateText(row.end))}">${clock(row.end)}</td>${v.definitions.map(d=>`<td>${row.kind!=='Song'?'':(()=>{const slots=v.slots.filter(s=>s.songId===row.songId&&s.definitionId===d.id);return slots.length?slots.map(s=>s.displayName===null?(s.locked===true?`<span class="cell locked" aria-label="${esc(row.title+' / '+d.name)}：他ユーザーが手続き中">他ユーザーが手続き中</span>`:enCell(s,row.title+' / '+d.name,esc)):editingOverview&&rl&&typeof s.userId==='string'?rlCell(s,row.title+' / '+d.name,esc):`<span class="assigned-profile"><button type="button" class="cell occupied${s.isOwn?' mine':''}" data-person="${esc(s.userId)}" aria-label="登録者のプロフィールを表示">${esc(s.displayName)}</button></span>`).join(''):'<div class="null-cell" aria-label="該当パートなし"></div>';})()}</td>`).join('')}</tr>`).join('');
  if(paging.id!==v.id){paging.id=v.id;paging.comments=COMMENT_PAGE;paging.ans={q:[],t:ANSWER_ROWS,open:false};}const FOCUSABLE='button,a[href],input,select,textarea,summary,[tabindex]',focusSig=e=>e.tagName+'|'+(e.id||'')+'|'+(e.textContent||'').trim().slice(0,30),focusIdx=[...app.querySelectorAll(FOCUSABLE)].filter(e=>!e.closest('#auto-refresh-bar')).indexOf(document.activeElement),focusWas=focusIdx>=0?focusSig(document.activeElement):''; // 定期の再取得で描画し直しても、キーボードの位置（同じ順番・同じ名前の操作）を保つ
  const moreKey=document.activeElement?.id==='comments-more'?'#comments-more':document.activeElement?.dataset?.answerMore?'[data-answer-more="'+document.activeElement.dataset.answerMore+'"]':null;const commentHTML=c=>`<article class="comment" tabindex="-1"><div class="meta"><strong>${esc(c.displayName)}</strong><span class="muted">${c.createdAt?dateText(c.createdAt):'日時不明'} ${v.canManage||(c.isOwn&&ownCommentDeletable(c.createdAt))?`<button type="button" class="danger" data-delete-comment="${esc(c.id)}">削除</button>`:''}</span></div><p>${esc(c.body).replace(/\n/g,'<br>')}</p></article>`;app.innerHTML=`<div class="breadcrumb"><a href="#/">イベント一覧</a> / ${esc(v.title)}</div><section class="hero">${v.hasHeader?`<img class="header-image" src="/api/ui/events/${esc(encode)}/header" alt="イベントヘッダー">`:''}<div class="toolbar"><p class="eyebrow" style="margin:0">SESSION EVENT</p>${badge}</div><h1>${v.icon?esc(v.icon)+' ':''}${esc(v.title)}</h1><p class="subtitle">${dateText(v.scheduledDate)}${v.location?` &nbsp; / &nbsp; ${esc(v.location)}`:''}</p><div class="rich-description"></div>${v.locationUrl?`<p><a class="location-link" href="${esc(v.locationUrl)}" target="_blank" rel="noopener noreferrer">↗ 場所・アクセスを開く</a></p>`:''}<p class="attendance-summary">参加人数 <strong>${v.participants.length} / ${v.capacity===null?'制限なし':v.capacity}</strong> 人 · 演奏参加 ${playing} 人 / 観覧のみ ${watching} 人</p><p class="tiny event-opening-times">${v.opensAt?'開場・受付開始：'+dateText(v.opensAt)+' ／ ':''}開始（先頭パートの準備開始）：${dateText(v.scheduledDate)}</p>${v.canManage?'<button type="button" id="edit-event" class="compact" style="margin-top:12px">✎ 編集モードへ</button>':''}</section>${v.announcementMessage?`<div class="notice">📣 ${esc(v.announcementMessage)}</div>`:''}<div class="tabs event-tabs" role="tablist" aria-label="イベント内のページ"><button type="button" role="tab" data-event-tab="main" id="${esc(prefix)}-main-tab" aria-controls="${esc(prefix)}-main-panel">タイムテーブル</button><button type="button" role="tab" data-event-tab="roster" id="${esc(prefix)}-roster-tab" aria-controls="${esc(prefix)}-roster-panel">参加者情報/コメント</button><button type="button" role="tab" data-event-tab="checkin" id="${esc(prefix)}-checkin-tab" aria-controls="${esc(prefix)}-checkin-panel">チェックイン</button>${v.canManage?`<button type="button" role="tab" data-event-tab="manage" id="${esc(prefix)}-manage-tab" aria-controls="${esc(prefix)}-manage-panel">イベント管理</button>`:''}</div><div class="event-layout" role="tabpanel" id="${esc(prefix)}-main-panel" aria-labelledby="${esc(prefix)}-main-tab"><div><section class="panel"><div class="toolbar"><h2 style="margin:0">タイムテーブル</h2></div>${v.timetable.overrunSeconds>0?`<p class="notice">終了予定を${duration(v.timetable.overrunSeconds,'units')}超えています。</p>`:''}<p class="mobile-hint">表は左右にスクロールできます →</p><div class="table-wrap"><table class="board"><thead><tr><th>曲 / アーティスト</th><th>準備開始時刻</th><th>（演奏）開始時刻</th><th>所要時間</th><th>演奏終了時刻</th>${v.definitions.map(d=>`<th>${esc(d.name)}</th>`).join('')}</tr></thead><tbody>${rows}</tbody></table></div>${rows?'':'<p role="status">タイムパートはまだありません。</p>'}</section><section class="panel side entry-under"><p class="eyebrow">YOUR ENTRY</p><h2>${v.phaseKind==='Custom'&&v.maxPicks!==0?'参加パートを登録':'参加登録は受付していません'}</h2><p class="muted tiny">${esc(v.phaseName)}での登録数（曲単位）</p><div class="quota"><strong>${v.ownPhaseSongs}<span class="muted" style="font-size:14px"> / ${v.maxPicks===-1?'制限なし':v.maxPicks}</span></strong>${badge}</div><div class="meter"><div style="width:${v.maxPicks>0?Math.min(100,100*v.ownPhaseSongs/v.maxPicks):0}%"></div></div>${v.maxPicks===-1?`<p class="tiny muted">空き枠 / 全枠：${v.slots.filter(s=>s.displayName===null).length} / ${v.slots.length}</p>`:''}${proxyHTML(v.proxyChanges,esc,dateText)}<div id="entry-panel">${enPanel(v,esc)}</div></section></div></div><div class="roster-layout" role="tabpanel" id="${esc(prefix)}-roster-panel" aria-labelledby="${esc(prefix)}-roster-tab"><section class="panel roster-panel"><h2>参加者</h2><div id="roster-content"></div></section>${answersHTML(v.publicAnswers,esc,paging.ans)}<section class="panel" id="event-comments"><div class="toolbar"><h2 style="margin:0">コメント</h2><span class="muted tiny">新しい順</span></div>${v.comments.slice(0,paging.comments).map(commentHTML).join('')||'<p>コメントはまだありません。</p>'}${v.comments.length>paging.comments?`<p class="tiny muted" id="comments-more-note" role="status">新しい${paging.comments}件を表示しています（全${v.comments.length}件）。</p><button type="button" id="comments-more">さらに${COMMENT_PAGE}件を表示</button>`:''}<div class="comment-post-form"><p id="comment-deadline" class="tiny muted" role="status">${!v.canComment?'コメント受付は終了しました（実施日の23:59:59まで・日本時間）。パート申込みの可否は現在のフェーズに従います。':v.canManage?'管理者は実施日の終了後もコメント投稿できます。':'コメント受付はイベント実施日の23:59:59までです（日本時間）。'}</p><button class="primary" id="comment-only" type="button" ${v.canComment?'':'disabled'}>コメントのみ投稿</button></div></section></div><section class="panel checkin-panel" role="tabpanel" id="${esc(prefix)}-checkin-panel" aria-labelledby="${esc(prefix)}-checkin-tab"><h2>チェックイン</h2><p class="tiny muted" id="checkin-idle">参加登録（演奏・観覧）をすると、ここに自分のチェックインQRを表示します。受付担当の管理者には受付の一覧を表示します。</p><div id="checkin-self"></div><div id="checkin-content"></div></section>${v.canManage?`<div class="manage-panel" role="tabpanel" id="${esc(prefix)}-manage-panel" aria-labelledby="${esc(prefix)}-manage-tab"><section class="panel" id="manage-edit-frame" aria-labelledby="manage-edit-title"><h2 id="manage-edit-title">編集モード</h2><p class="tiny muted">イベントの概要・フェーズ・タイムテーブル・設問・担当管理者は「編集モード」で編集し、まとめて保存します。フェーズ・設問・担当管理者はこのタブに、タイムテーブルの編集と演奏枠の解除・観覧の削除はタイムテーブルのタブに表示されます。</p><div class="actions">${editingOverview?'<p class="tiny" id="manage-editing" role="status">編集モード中です。画面上部の「変更を保存」または「キャンセル」で終わらせてください。</p> <button type="button" id="manage-overview" class="compact">概要を編集</button>':'<button type="button" id="manage-edit-event" class="compact">✎ 編集モードへ</button>'}</div></section>${editingOverview?'':'<section class="panel" id="manage-proxy-frame" aria-labelledby="manage-proxy-title"><h2 id="manage-proxy-title">代理で操作</h2><p class="tiny muted">代理で操作すると、タイムテーブルが代理操作モードになります。</p><div class="actions"><button type="button" id="manage-proxy" class="compact">代理で操作（タイムテーブル）</button></div></section>'}</div>`:''}<p class="tiny muted" id="detail-scope" hidden>概要・予定表・公開回答状況・名簿・コメントの参照を接続しています。管理者は概要・配色・フェーズ・タイムテーブル・設問・担当管理者の編集と保存、演奏枠の解除と観覧申込みの削除（理由つき）、登録者がいる曲の理由付き削除、イベント監査ログの閲覧まで接続済みです（設問の回答一覧〔管理者のみ。回答者の表示名と回答を表示し、閲覧を監査ログへ記録〕は接続済み。監査ログの変更内容の記録は一部のみ接続）。演奏登録（空き枠の選択・設問回答・コメントの同時投稿）と観覧のみの申込みは接続済みです。参加者の設問回答だけの更新（公開集計へ即時反映）とコメントのみの投稿も接続済みです。管理者によるコメント削除も接続済みです。本人によるコメントの削除も接続済みです（本人のコメントの編集は未接続）。管理者による代理登録も接続済みです（タイムテーブルの「代理で操作」から行います）。管理者の受付（チェックイン）・参加者への通知・当日進行は、それぞれのタブから接続済みです。本人のコメントの編集は、まだ接続していません。ヘッダー画像は概要の編集画面から設定・削除できます。参加者本人の「自分のチェックインQR」（発行・再表示・再発行と受付状態の表示）は接続済みです。</p><p id="auth-status" class="error" role="alert" hidden></p>`;
  // サーバー側の共通無害化境界を通ったHTMLだけを、この一箇所へ挿入する。
  app.querySelector('.rich-description').innerHTML=v.descriptionHtml;
  // 自分を担当管理者から外した保存の直後だけ、閲覧表示の先頭へ理由を示す（ナビゲーションで消える）。
  if(adLost&&adLost.id===v.id&&!v.canManage){const n=document.createElement('div');n.className='notice';n.id='admin-lost-notice';n.setAttribute('role','status');n.textContent=adLost.text;app.prepend(n);}
  if(v.canManage){const edit=app.querySelector('#edit-event');if(editingOverview){edit.remove();const bar=document.createElement('div');bar.className='edit-bar float-save';bar.innerHTML='<div><strong>✎ 編集モード</strong><span id="dirty-label"></span><small id="edit-status" role="status"></small></div><div class="actions"><button type="button" id="cancel-edit">キャンセル</button><button type="button" id="commit-edit" class="primary" disabled>変更を保存</button></div>';app.prepend(bar);const overview=document.createElement('button');overview.id='overview';overview.className='compact';overview.textContent='概要を編集';overview.onclick=()=>openOverview?.(v.id);app.querySelector('.hero').append(overview);app.querySelector('#cancel-edit').onclick=()=>{if(overviewSave.busy)return;overviewScope=null;overviewReset();render(v,options);app.querySelector('#edit-event')?.focus();};app.querySelector('#commit-edit').onclick=()=>overviewCommit(options);app.querySelector('#comment-only').disabled=true;phaseMount(v,options);ttMount(v,options);rlMount(v,options);qsMount(v,options);adMount(v,options);overviewPaint();manageMove(app);}else edit.onclick=()=>{app.querySelector('[data-event-tab="main"]').click();overviewScope=userId+'|'+v.id;overviewReset();render(v,options);app.querySelector('#overview')?.focus();};}
  bindAnswers(app,v.publicAnswers,esc);{const lim=paging.ans;const bindMore=()=>{for(const b of app.querySelectorAll('[data-answer-more]'))b.onclick=()=>{const key=b.dataset.answerMore;let before;if(key==='table'){before=lim.t;lim.t+=ANSWER_ROWS;}else{const i=Number(key.slice(1));before=lim.q[i]||ANSWER_PAGE;lim.q[i]=before+ANSWER_PAGE;}const sec=app.querySelector('.public-question-results');if(!sec)return;sec.outerHTML=answersHTML(v.publicAnswers,esc,lim);bindAnswers(app,v.publicAnswers,esc);bindMore();const again=app.querySelector('[data-answer-more="'+key+'"]');if(again)again.focus();else{const target=key==='table'?[...app.querySelectorAll('.answer-summary-table tbody tr')][before]:app.querySelectorAll('.public-question-results article')[Number(key.slice(1))]?.querySelectorAll('.text-chart-row')[before];if(target){target.tabIndex=-1;target.focus();}}};};bindMore();}
  if(focusIdx>=0||moreKey)queueMicrotask(()=>{/* 画面の残り（登録欄など）が描き終わってから、同じ操作へ戻す */const byId=focusWas.split('|')[1],g=(byId&&document.getElementById(byId))||[...app.querySelectorAll(FOCUSABLE)].filter(e=>!e.closest('#auto-refresh-bar'))[focusIdx];if(g&&app.contains(g)&&focusSig(g)===focusWas)g.focus({preventScroll:true});else if(moreKey)app.querySelector(moreKey)?.focus({preventScroll:true});});enBind(app.querySelector('#entry-panel'),v,options);enModalPaint(v,options);enBindCells(v,options);rqMount(v,options,editingOverview);
  app.querySelector('#comment-only').onclick=()=>openComment?.(v.id);
  const bindCommentDelete=()=>app.querySelectorAll('[data-delete-comment]').forEach(b=>{b.disabled=overviewSave.busy;b.onclick=()=>cdOpen(options,v.id,b.dataset.deleteComment,v.canManage?'comment-deletions':'my-comment-deletions');});bindCommentDelete();{const more=app.querySelector('#comments-more');if(more)more.onclick=()=>{const from=paging.comments,next=v.comments.slice(from,from+COMMENT_PAGE);paging.comments+=next.length;const note=app.querySelector('#comments-more-note');note.insertAdjacentHTML('beforebegin',next.map(commentHTML).join(''));bindCommentDelete();const first=note.previousElementSibling&&[...app.querySelectorAll('#event-comments article.comment')][from];const left=v.comments.length-paging.comments;if(left<=0){more.remove();note.remove();if(first){first.tabIndex=-1;first.focus();}}else note.textContent='新しい'+paging.comments+'件を表示しています（全'+v.comments.length+'件）。';};}
  app.querySelector('.header-image')?.addEventListener('error',e=>{e.target.removeAttribute('src');e.target.alt='ヘッダー画像を表示できません。再読み込みしてください。';});
  app.querySelectorAll('[data-person]').forEach(b=>b.onclick=()=>openProfile(b.dataset.person));
  const buttons=[...app.querySelectorAll('[data-event-tab]')];function activate(value,save){for(const b of buttons){const active=b.dataset.eventTab===value;b.classList.toggle('active',active);b.setAttribute('aria-selected',String(active));b.tabIndex=active?0:-1;const panel=document.getElementById(b.getAttribute('aria-controls'));panel.hidden=!active;panel.setAttribute('aria-hidden',String(!active));}if(save)remember(userId,v.id,value);}
  for(const b of buttons){b.onclick=()=>activate(b.dataset.eventTab,true);b.onkeydown=e=>{const i=buttons.indexOf(b),next=e.key==='ArrowRight'?(i+1)%buttons.length:e.key==='ArrowLeft'?(i+buttons.length-1)%buttons.length:e.key==='Home'?0:e.key==='End'?buttons.length-1:-1;if(next<0)return;e.preventDefault();buttons[next].click();buttons[next].focus();};}{const want=selected(userId,v.id);activate(buttons.some(b=>b.dataset.eventTab===want)?want:'main',false);}
  {const me=app.querySelector('#manage-edit-event'),mp=app.querySelector('#manage-proxy');const mo=app.querySelector('#manage-overview');if(mo)mo.onclick=()=>app.querySelector('#overview')?.click();if(me)me.onclick=()=>{app.querySelector('#edit-event')?.click();app.querySelector('[data-event-tab="manage"]')?.click();};if(mp)mp.onclick=()=>{app.querySelector('[data-event-tab="main"]')?.click();if(!pmOn())pmToggle();};}
  function roster(){const state=rosterSort.get(v.id)||{key:'name',ascending:true},key=state.key,adm=ckAdmin(v);const sorter=list=>[...list].sort((a,b)=>{const d=key==='name'?a.displayName.localeCompare(b.displayName,'ja'):Number(a.spectator)-Number(b.spectator);return (state.ascending?d:-d)||a.id.localeCompare(b.id);});const text=k=>key===k?(state.ascending?'▲':'▼'):'↕';
   // 参加者情報の表：表示名と参加パート（観覧のみは「観覧のみ」）。名前を押すと、公開されている設問への本人の回答を表の下に開く（公開集計と同じ範囲。私的回答は出さない）。
   // 管理者（全体管理者・担当管理者）だけ、名前を押すと非公開を含むイベント設問への回答を開く（サーバーも管理者以外へは回答を返さない）。
   const adminAns=!!v.canManage,ans=rosterAns.get(v.id)||{status:'idle',data:null};
   const answersOf=id=>{const out=[];for(const q of ans.data?.questions||[])for(const a of q.answers)if(a.userId===id)out.push({q:q.text+(q.disabled?'（停止中）':''),value:a.value});return out;};
   const open=rosterOpen.get(v.id)||new Set();rosterOpen.set(v.id,open);
   const answerRow=p=>{const a=answersOf(p.id);const body=ans.status==='ready'?(a.length?`<dl class="roster-answer-list">${a.map(x=>`<div><dt>${esc(x.q)}</dt><dd>${esc(x.value)}</dd></div>`).join('')}</dl>`:'<p class="tiny muted">イベントの設問への回答はありません。</p>'):ans.status==='error'?'<p role="alert" class="tiny">回答を読み込めませんでした。もう一度、名前を押してください。</p>':'<p class="tiny muted" role="status">読み込んでいます。</p>';return `<tr class="roster-answers" data-roster-answers="${esc(p.id)}"><td colspan="2"><strong>${esc(p.displayName)}さんのイベント設問への回答</strong>${body}<p><a href="#/profiles/${esc(encodeURIComponent(p.id))}" data-profile="${esc(p.id)}">プロフィールを開く</a></p></td></tr>`;};
   const plainTable=people=>`<p class="mobile-hint">表は左右にスクロールできます →</p><div class="table-wrap"><table class="roster-table"><thead><tr><th aria-sort="${key==='name'?(state.ascending?'ascending':'descending'):'none'}"><button class="sort" data-roster-sort="name" type="button">表示名 ${text('name')}</button></th><th aria-sort="${key==='type'?(state.ascending?'ascending':'descending'):'none'}"><button class="sort" data-roster-sort="type" type="button">参加パート ${text('type')}</button></th></tr></thead><tbody>${people.map(p=>`<tr><td>${adminAns?`<a href="#/profiles/${esc(encodeURIComponent(p.id))}" data-roster-person="${esc(p.id)}" aria-expanded="${open.has(p.id)}">${esc(p.displayName)}</a>`:`<a href="#/profiles/${esc(encodeURIComponent(p.id))}" data-profile="${esc(p.id)}">${esc(p.displayName)}</a>`}</td><td>${p.spectator?'観覧のみ':p.songs.length?p.songs.map(s=>`<div>${esc(s.title)} <span class="muted">${s.parts.map(esc).join(' / ')}</span></div>`).join(''):'<span class="muted">パート未定</span>'}</td></tr>${adminAns&&open.has(p.id)?answerRow(p):''}`).join('')}</tbody></table></div>${people.length?'':'<p role="status">現在の参加者はいません。</p>'}`;
   const table=(people,x)=>`<p class="mobile-hint">表は左右にスクロールできます →</p><div class="table-wrap"><table class="roster-table"><thead><tr>${['name','type'].map(k=>`<th aria-sort="${key===k?(state.ascending?'ascending':'descending'):'none'}"><button class="sort" data-roster-sort="${k}" type="button">${k==='name'?'表示名':'参加種類'} ${text(k)}</button></th>`).join('')}<th>参加する曲と演奏パート</th>${x?ckHead():''}</tr></thead><tbody>${people.map(p=>`<tr><td><a href="#/profiles/${esc(encodeURIComponent(p.id))}" data-profile="${esc(p.id)}">${esc(p.displayName)}</a>${x?ckReading(adm,p):''}</td><td>${p.spectator?'観覧のみ':'演奏パート参加あり'}</td><td>${p.songs.map(s=>`<div>${esc(s.title)} <span class="muted">${s.parts.map(esc).join(' / ')}</span></div>`).join('')}</td>${x?ckCells(adm,p):''}</tr>`).join('')}</tbody></table></div>${people.length?'':x&&adm.query?'<p role="status">一致する参加登録者がいません。</p>':'<p role="status">現在の参加者はいません。</p>'}`;
   app.querySelector('#roster-content').innerHTML=plainTable(sorter(v.participants));app.querySelectorAll('[data-roster-person]').forEach(a=>a.onclick=e=>{e.preventDefault();const id=a.dataset.rosterPerson;if(open.has(id))open.delete(id);else{open.add(id);if(ans.status!=='loading')rosterAnsFetch(v.id,roster);}roster();app.querySelector(`[data-roster-person="${CSS.escape(id)}"]`)?.focus();});const cc=app.querySelector('#checkin-content');if(cc)cc.innerHTML=adm?table(sorter(ckPeople(adm,v.participants)),true):'';app.querySelectorAll('[data-profile]').forEach(a=>a.onclick=e=>{e.preventDefault();openProfile(a.dataset.profile);});app.querySelectorAll('[data-roster-sort]').forEach(b=>b.onclick=()=>{const host=b.closest('#roster-content,#checkin-content')?.id;rosterSort.set(v.id,{key:b.dataset.rosterSort,ascending:key===b.dataset.rosterSort?!state.ascending:true});roster();app.querySelector(`#${host} [data-roster-sort="${b.dataset.rosterSort}"]`)?.focus();});}rxRoster=roster;roster();ckIdle();
  ckMount(v,options,editingOverview,cks);pgMount(v,options,editingOverview,cks);nxMount(v,options,editingOverview,cks);bkMount(v,options,editingOverview,cks);auMount(v,options);mnMount(v,options);pxMount(v,options,editingOverview,cks);pmMount(v,options,editingOverview,cks);tabsWatch(app);enRefocus(app,snap);enAnnounce(options,snap);ciMount(v,options,editingOverview);nrMount(v,options,editingOverview);

 }
 // ---- 兼務の例外の申請（F06・QRQ19）。同じ曲で通常の組み合わせを超えるパート1つを、本人が理由を書いて申請し、管理者が承認する。POST/GET /api/ui/events/{id}/part-exception-requests へ接続する。
 // 申請のボタンは、サーバーが兼務の制限で断ったあと、パートを1つだけ選んでいるときに出す（画面では兼務を判定しない）。名前・理由・曲名は textContent だけで表示し、端末ストレージへは保存しない。
 const xr={eventId:null,list:null,loading:false,busy:false,modal:null};
 function xrReset(){xr.eventId=null;xr.list=null;xr.busy=false;xr.modal=null;document.querySelector('#part-exception-dialog')?.remove();}
 const xrOffer=v=>!!en&&!en.editing&&!en.flow&&en.open&&en.xrSlot!==null&&en.xrSlot!==undefined&&en.selected.size===1&&en.selected.has(en.xrSlot)&&typeof v.phaseId==='string';
 function xrBlock(v){if(!en||en.editing)return '';
  return (xrOffer(v)?`<p class="notice tiny">通常の組み合わせを超えて兼ねたいときは、理由を書いて申請できます。</p><button type="button" id="part-exception-open"${en.busy?' disabled':''}>理由を書いて兼務を申請</button>`:'')+(v.canManage===true||v.selfState==='performer'?'<div id="part-exception-requests" aria-live="polite"></div>':'');}
 function xrBind(root,v,options){const b=root.querySelector('#part-exception-open');if(b)b.onclick=()=>xrOpen(v,options);xrRender(v,options);xrLoad(v,options);}
 function xrLoad(v,options){if(!en||xr.loading||xr.eventId===v.id||!options.app.querySelector('#part-exception-requests'))return;xr.loading=true;
  fetch('/api/ui/events/'+encodeURIComponent(v.id)+'/part-exception-requests',{cache:'no-store',credentials:'same-origin'}).then(async r=>r.status===200?r.json():null).catch(()=>null).then(b=>{xr.loading=false;if(!en)return;
   const ok=b&&Array.isArray(b.requests)&&b.requests.length<=500&&b.requests.every(x=>x&&typeof x.id==='string'&&typeof x.slotId==='string'&&typeof x.mine==='boolean');
   xr.eventId=v.id;xr.list=ok?b.requests:null;xrRender(v,options);});}
 function xrRender(v,options){const box=options.app.querySelector('#part-exception-requests');if(!box||xr.eventId!==v.id)return;
  const make=(tag,text,cls)=>{const e=document.createElement(tag);if(text!==undefined)e.textContent=text;if(cls)e.className=cls;return e;};
  if(!xr.list){box.replaceChildren(make('p','兼務の例外の申請を読み込めませんでした。画面を更新してください。','tiny error'));return;}
  if(!xr.list.length&&v.canManage!==true){box.replaceChildren();return;}
  box.replaceChildren(make('h4','兼務の例外の申請'));if(!xr.list.length){box.append(make('p','確認待ちの申請はありません。','tiny muted'));return;}
  const table=make('table'),head=make('thead'),hr=make('tr'),body=make('tbody');table.className='self-release-requests-table';
  for(const t of v.canManage===true?['申請者','追加するパート','理由','判断']:['追加するパート','状態']){const h=make('th',t);h.scope='col';hr.append(h);}head.append(hr);
  for(const x of xr.list){const tr=make('tr'),act=make('td'),part=(x.songTitle||'')+' / '+(x.partName||'');tr.dataset.partException=x.id;
   const button=(t,cls,kind,approve)=>{const b=make('button',t,cls);b.type='button';b.disabled=xr.busy;b.setAttribute('aria-label',part+'：'+t);b.onclick=()=>xrAct(v,options,x.id,kind,approve);return b;};
   if(v.canManage===true){const why=make('td','理由：'+(x.reason||''),'tiny');why.style.whiteSpace='pre-wrap';tr.append(make('td',(x.displayName||'（名前なし）')+' さん'),make('td',part),why);}else tr.append(make('td',part));
   if(x.mine)act.append(make('span',v.canManage===true?'自分の申請は、承認も却下もできません。ほかの管理者に判断を依頼してください。':'申請中（承認待ち）','tiny muted'),' ',button('申請を取り下げ','compact','cancel',null));
   else act.append(button('承認して登録','compact primary','decision',true),' ',button('却下','compact','decision',false));
   tr.append(act);body.append(tr);}
  table.append(head,body);box.append(table);}
 async function xrAct(v,options,id,kind,approve){if(xr.busy)return;xr.busy=true;xrRender(v,options);
  let r;try{r=await overviewSend(v.id,JSON.stringify(kind==='cancel'?{}:{approve}),'part-exception-requests/'+encodeURIComponent(id)+'/'+kind,{});}catch{r={status:0};}
  xr.busy=false;xr.eventId=null;
  if(r.status===401){options.unauthorized?.();return;}
  if(r.status===200&&r.body&&r.body.id===id)toast(kind==='cancel'?'兼務の申請を取り下げました':approve?'承認しました（パートを登録しました）':'却下しました');
  else toast(r.status>=400&&r.status<500&&typeof r.body?.error==='string'?r.body.error:'処理できたかどうかを確認できませんでした。画面を更新して確認してください');
  options.overviewSaved?.();}
 function xrOpen(v,options){if(!xrOffer(v)||xr.modal)return;const slot=en.xrSlot,label=enLabel(v,slot),d=document.createElement('dialog');d.id='part-exception-dialog';d.setAttribute('aria-labelledby','part-exception-title');
  d.innerHTML='<form method="dialog"><div class="dialog-heading"><h2 id="part-exception-title">兼務の申請</h2></div><p id="part-exception-target"></p><p class="tiny muted">申請しただけでは登録されず、パートも確保されません。先にほかの人が登録したときは承認されません。結果は受信箱へ届きます。</p><label>兼ねたい理由（3〜500字・必須）<textarea id="part-exception-reason" rows="4" maxlength="500" aria-required="true"></textarea></label><p class="error" id="part-exception-error" role="alert"></p><div class="dialog-footer"><button type="button" id="part-exception-cancel">キャンセル</button><button type="submit" class="primary" id="part-exception-submit">申請する</button></div></form>';
  d.querySelector('#part-exception-target').textContent='「'+label+'」を追加で兼ねることを申請します。';
  const m=xr.modal={actor:draftActor,op:null,sig:null,busy:false},ta=d.querySelector('#part-exception-reason'),err=d.querySelector('#part-exception-error'),go=d.querySelector('#part-exception-submit'),no=d.querySelector('#part-exception-cancel');
  const busy=on=>{m.busy=on;go.disabled=no.disabled=on;ta.readOnly=on;};
  d.addEventListener('cancel',e=>{if(m.busy)e.preventDefault();});d.addEventListener('close',()=>{d.remove();if(xr.modal===m)xr.modal=null;options.app.querySelector('#part-exception-open')?.focus();});no.onclick=()=>d.close();
  d.querySelector('form').onsubmit=async e=>{e.preventDefault();if(m.busy)return;err.textContent='';
   const reason=ta.value.trim();if(reason.length<3||reason.length>500){err.textContent='理由は3〜500字で入力してください。申請は送っていません。';ta.focus();return;}
   if(m.sig!==reason){m.op=createUuid();m.sig=reason;} // 結果不明のあと同じ内容で押すと、同じ操作として確認する
   busy(true);let r;try{r=await overviewSend(v.id,JSON.stringify({operationId:m.op,phaseId:v.phaseId,slotId:slot,reason}),'part-exception-requests',{});}catch{r={status:0};}
   if(xr.modal!==m||m.actor!==draftActor)return;busy(false);
   if(r.status===401){d.close();options.unauthorized?.();return;}
   if(r.status===200&&r.body&&typeof r.body.id==='string'&&r.body.status==='Pending'){xr.eventId=null;if(en){en.selected.clear();en.error=null;en.xrSlot=null;en.result=[{ok:true,text:label+'：兼務を申請しました（管理者の承認待ちです）'}];}d.close();toast('兼務を申請しました');options.overviewSaved?.();return;}
   if(r.status>=400&&r.status<500){m.sig=null;err.textContent=(typeof r.body?.error==='string'?r.body.error:'申請できませんでした。')+'申請は送られていません。';return;}
   err.textContent='申請が届いたかどうかを確認できません。もう一度「申請する」を押すと、同じ申請として確認します（二重には申請しません）。';};
  document.body.append(d);d.showModal();ta.focus();}

 // ---- 仮申し込みのロック（5分）。POST /api/ui/events/{id}/entry-locks（取得）・entry-lock-release（手放し）へ接続する。 ----
 // 「演奏パート参加を申し込み」で選んだ枠を、サーバーが5分だけ本人のために押さえる（他の人には「他ユーザーが手続き中」）。残り時間はサーバーの期限と時刻の差から数え、
 // 端末の時計のずれや画面の開き直しの影響を受けない（詳細の再取得のたびにサーバーの値で数え直す）。1秒ごとの更新はこの1本のタイマーだけで、モーダルが開いている間だけ動く。
 let lkTimer=0,lkCtx=null;
 function lkSet(l){const exp=Date.parse(l.expiresAt),now=Date.parse(l.serverNow);if(!Array.isArray(l.slotIds)||!Number.isFinite(exp)||!Number.isFinite(now))return null;return{slotIds:[...l.slotIds],expiresAt:l.expiresAt,endsAt:performance.now()+(exp-now),expired:exp<=now};}
 function lkLeft(l){return Math.max(0,Math.ceil((l.endsAt-performance.now())/1000));}
 function lkText(sec){return Math.floor(sec/60)+':'+String(sec%60).padStart(2,'0');}
 function lkStop(){if(lkTimer){clearInterval(lkTimer);lkTimer=0;}}
 function lkTick(){const s=en;if(!s||!s.lock||!s.flow||s.flow!=='parts'||s.lock.expired){lkStop();return;}
  const left=lkLeft(s.lock),el=document.querySelector('#entry-lock-left');if(el)el.textContent=lkText(left);
  if(left<=0){s.lock.expired=true;lkStop();if(!s.busy&&lkCtx)lkExpire(lkCtx.v,lkCtx.options);}}
 // 時間切れ：申し込みのモーダルを自動で閉じ、選択（確保）を解除して元の画面へ戻す。入力した設問回答・コメントは残し、期限切れはモーダルで案内する。
 function lkExpire(v,options){const s=en;if(!s)return;s.flow=null;s.error=null;lkDrop(v);s.selected.clear();enPaint(v,options);options.overviewSaved?.();options.notice?.('確保の期限が過ぎました','選んだパートの確保（5分）の期限が過ぎたため、確保を解除しました。入力した回答・コメントは残しています。もう一度パートを選んで申し込んでください。');}
 function lkStart(v,options){lkCtx={v,options};if(!lkTimer)lkTimer=setInterval(lkTick,1000);}
 // 手放す（閉じる・取り消し）。サーバーへの通知は結果を待たない（期限が来れば自然に切れるため）。
 function lkDrop(v){const s=en;if(!s||!s.lock)return;const l=s.lock;s.lock=null;s.skipLock=l.expiresAt;lkStop();if(!l.expired)overviewSend(v.id,'{}','entry-lock-release',{}).catch(()=>{});}
 // 仮申し込みを取る。成功したらモーダルを開く。失敗は本登録と同じ文言（曲数・兼務・人数・フェーズ）か、枠が取れなかった旨を示す。
 async function lkAcquire(v,options){const s=en;if(!s||s.busy)return;s.flow=null;s.error=null;s.result=null;s.note=null;s.busy=true;enPaint(v,options);
  let r;try{r=await overviewSend(v.id,JSON.stringify({phaseId:v.phaseId,slotIds:[...s.selected]}),'entry-locks',{});}catch{r={status:0};}
  if(en!==s)return;s.busy=false;
  const b=r.body;
  if(r.status===401){enPaint(v,options);options.unauthorized?.();return;}
  if(r.status===200&&b&&typeof b==='object'&&typeof b.expiresAt==='string'&&typeof b.serverNow==='string'&&Array.isArray(b.slotIds)){const l=lkSet(b);if(l&&!l.expired){s.lock=l;s.flow='parts';enPaint(v,options);return;}}
  if(r.status===409&&b&&b.code==='slotUnavailable'){s.error='選んだパートのうち、他の人が登録済み、または手続き中のものがあります。画面を更新しました。選び直してください。何も確保していません。';options.overviewSaved?.();enPaint(v,options);return;}
  if(r.status>=400&&r.status<500)enFail(v,options,r.status,b,'parts');
  else s.error=r.status===0?'通信に失敗しました。パートを確保できたか確認できません。画面を更新して確認してください。':'サーバーの応答を確認できませんでした。画面を更新して確認してください。';
  enPaint(v,options);}
 // ---- 本人の演奏登録（WP15 PR③b）。POST /api/ui/events/{id}/registration へ接続する。 ----
 // 状態は本人×イベントごとにメモリだけ（端末ストレージ・模擬認証・ダミー値は使わない）。入力中・送信中は定期再取得で消えないよう editing() が真になる。
 // 観覧のみの申込み（WP16 PR②）は POST /api/ui/events/{id}/spectator へ接続する（枠未選択・Custom・本人が未登録のとき）。設問回答だけの更新（WP17 PR②）は POST /api/ui/events/{id}/answers へ接続する（枠未選択・Custom・本人が演奏者または観覧者・使用中の設問あり。MaxPicksは問わない）。コメントのみの投稿（WP17 PR④）は POST /api/ui/events/{id}/comments へ接続する（主ボタンの comment モード＝枠未選択でコメント3文字以上・コメント受付中、および独立モーダル。フェーズ・参加の有無は問わない）。管理者による代理登録は未接続のまま（成功を偽らない）。
 let en=null;
 const enCount=s=>[...s].length;
 function enOpen(v,editing){return !editing&&v.phaseKind==='Custom'&&v.maxPicks!==0&&enValid(v);}
 // 設問・コメントの読取が妥当か（演奏登録・観覧のみの共通）。
 function enValid(v){return typeof v.phaseId==='string'&&v.phaseId!==''&&Array.isArray(v.entryQuestions)&&v.entryQuestions.every(q=>q&&typeof q.id==='string'&&typeof q.text==='string'&&['YesNo','Text'].includes(q.type)&&typeof q.required==='boolean')&&(v.ownAnswers===undefined||(v.ownAnswers&&typeof v.ownAnswers==='object'));}
 // 設問・コメント欄を使える状態：演奏登録の受付中、観覧のみを受け付けられる状態（Customで本人が未登録）、または設問回答だけの更新（Customで本人が演奏者・観覧者で使用中の設問がある）。後の2つはMaxPicksを問わない。
 function enAnswerable(v){return (v.selfState==='performer'||v.selfState==='spectator')&&Array.isArray(v.entryQuestions)&&v.entryQuestions.length>0;}
 function enForm(v,editing){return !editing&&v.phaseKind==='Custom'&&enValid(v)&&(v.maxPicks!==0||v.selfState==='none'||enAnswerable(v));}
 function enFull(v){return v.capacity!==null&&v.capacity!==undefined&&v.participants.length>=v.capacity;}
 // 定期再取得（WP18）：選択が外れた理由は en.lost に文として溜め、render の最後に enAnnounce が確認用のモーダルで1回だけ示す（外れた選択だけを解除し、他の選択・回答・コメントは残す）。
 function enLose(s,line){if(!s.busy&&!s.lost.includes(line))s.lost.push(line);}
 function enNames(s,ids){return ids.map(id=>s.labels.get(id)||'選択していた枠').join('、');}
 function enSync(v,userId,open,editing){const key=userId+'|'+v.id;if(!en||en.key!==key){document.querySelector('#entry-dialog')?.remove();}if(!en||en.key!==key)en={key,form:false,selected:new Set(),answers:{},seen:{},comment:'',result:null,error:null,note:null,busy:false,op:null,sig:null,phaseId:null,editing:false,lost:[],labels:new Map(),full:null,touched:0,composing:false,flow:null};
  const s=en;s.editing=editing;s.open=open;s.form=enForm(v,editing);
  for(const id of s.selected){const l=enLabel(v,id);if(l)s.labels.set(id,l);}
  if(!open){if(s.selected.size&&!editing)enLose(s,'参加登録の受付が終了したため、選択をすべて解除しました：'+enNames(s,[...s.selected])+'。');s.selected.clear();}
  if(!s.form)return;
  const qs=v.entryQuestions,own=v.ownAnswers||{};
  for(const q of qs){const ov=typeof own[q.id]==='string'?own[q.id]:'';
   if(!(q.id in s.answers)){s.answers[q.id]=ov;s.seen[q.id]=ov;}
   else if(s.seen[q.id]!==ov){if(s.answers[q.id]===s.seen[q.id])s.answers[q.id]=ov;s.seen[q.id]=ov;}} // 別画面（管理者の代理など）で直された設問は、自分が変えていなければ最新の値にする（保存は全設問を送るため、古い値で上書きしない）
  for(const k of Object.keys(s.answers))if(!qs.some(q=>q.id===k))delete s.answers[k];
  if(s.phaseId!==null&&s.phaseId!==v.phaseId&&s.selected.size){enLose(s,'フェーズが切り替わったため、選択をすべて解除しました：'+enNames(s,[...s.selected])+'。');s.selected.clear();}
  s.phaseId=v.phaseId;
  const full=enFull(v),wasFull=s.full;s.full=full;
  if(!open)return;
  // 参加人数の上限に新しく達した（画面を開いた後に埋まった）ときだけ、未登録の本人の選択を外す。最初から満員のときの最終判定は従来どおりサーバーの409。
  if(full&&wasFull===false&&v.selfState==='none'&&s.selected.size){enLose(s,'参加人数の上限に達したため、選択をすべて解除しました：'+enNames(s,[...s.selected])+'。');s.selected.clear();return;}
  const slotOf=id=>v.slots.find(x=>x.id===id),taken=[],held=[],mine=[],gone=[];
  for(const id of [...s.selected]){const x=slotOf(id);if(x&&x.displayName===null&&x.locked!==true)continue;s.selected.delete(id);(x?(x.isOwn?mine:x.displayName===null?held:taken):gone).push(id);}
  if(taken.length)enLose(s,'他の人が先に登録したため、選択から外しました：'+enNames(s,taken)+'。');
  if(held.length)enLose(s,'他のユーザーが手続き中のため、選択から外しました：'+enNames(s,held)+'。');
  if(mine.length)enLose(s,'すでにあなたが登録済みのため、選択から外しました：'+enNames(s,mine)+'。');
  if(gone.length)enLose(s,'枠の内容が変わったため、選択から外しました：'+enNames(s,gone)+'。');
  // 仮申し込み：画面を開き直した（または別の画面で取った）ときは、サーバーが持つ本人のロックから選択とモーダルを戻す。開いている間の再取得では、サーバーの期限と時刻で残り時間を数え直す。
  const el=v.entryLock;
  if(el&&typeof el==='object'){
   if(s.lock&&s.lock.expiresAt===el.expiresAt){const l=lkSet(el);if(l)s.lock.endsAt=l.endsAt;}
   else if(!s.lock&&!s.flow&&!s.busy&&s.skipLock!==el.expiresAt&&!pmOn()){const l=lkSet(el);const ids=l?l.slotIds.filter(id=>{const x=slotOf(id);return x&&x.displayName===null&&x.locked!==true;}):[];
    if(l&&!l.expired&&ids.length===l.slotIds.length&&ids.length>0){const before=[...s.selected];for(const id of before)s.selected.delete(id);for(const id of ids){s.selected.add(id);s.labels.set(id,enLabel(v,id));}
     if(enGate(v,'parts').disabled===false){s.lock=l;s.flow='parts';}else{for(const id of ids)s.selected.delete(id);for(const id of before)s.selected.add(id);}}}}}
 // 外れた選択があれば、確認用のモーダル（共通の notice）で1回だけ知らせる。別のダイアログが開いている間は溜めておき、次の描画で出す。
 function enAnnounce(options,snap){const s=en,d=document.querySelector('#dialog');if(!s||!s.lost.length||s.busy||!d||d.open||typeof options.notice!=='function')return;const text=s.lost.join(' ')+' 入力した設問の回答・コメントと、ほかの選択はそのまま残しています。';s.lost=[];options.notice('選択を解除しました',text);
  // 確認して閉じた後、フォーカスが入力欄へ戻るときにカーソル位置が先頭へ戻されるため、退避した位置を戻す。
  if(snap&&typeof snap.start==='number')d.addEventListener('close',()=>{const f=document.querySelector(snap.sel);if(!f||f.disabled||(document.activeElement!==f&&document.activeElement!==document.body))return;const t=en?en.touched:0;if(document.activeElement!==f)f.focus({preventScroll:true});try{f.setSelectionRange(snap.start,snap.end,snap.dir);}catch{}if(en)en.touched=t;},{once:true});}
 // 描画で入力欄が作り直されても、フォーカス・カーソル位置・欄内のスクロールを戻す（値は en が保持する）。
 function enSnap(){const a=document.activeElement;if(!en||!a||!a.closest||!a.closest('#entry-panel,#entry-dialog')||!a.matches('input,textarea,select'))return null;const sel=a.id==='comment-input'?'#comment-input':typeof a.dataset.answer==='string'?'[data-answer="'+CSS.escape(a.dataset.answer)+'"]':null;if(!sel)return null;let start=null,end=null,dir='none';try{start=a.selectionStart;end=a.selectionEnd;dir=a.selectionDirection||'none';}catch{}return{sel,start,end,dir,top:a.scrollTop};}
 function enRefocus(app,snap){if(!snap||!en)return;const f=document.querySelector(snap.sel);if(!f||f.disabled)return;const t=en.touched;f.focus({preventScroll:true});try{if(typeof snap.start==='number')f.setSelectionRange(snap.start,snap.end,snap.dir);}catch{}f.scrollTop=snap.top;en.touched=t;}
 function enReset(){en=null;lkStop();document.querySelector('#entry-dialog')?.remove();}
 const EN_IDLE=30000; // 入力欄にフォーカスがあっても、この時間（ミリ秒）操作がなく文字の変換中でもなければ再取得する（カーソル位置は戻す）。
 // 登録欄の操作時刻と文字の変換中（IME）を、文書で1回だけ記録する（入力欄は描画のたびに作り直されるため、欄ごとには付けない）。
 for(const type of ['focusin','keydown','compositionstart','compositionend'])document.addEventListener(type,e=>{if(!en||!e.target||!e.target.closest||!e.target.closest('#entry-panel,#entry-dialog'))return;if(type==='compositionstart')en.composing=true;else if(type==='compositionend')en.composing=false;en.touched=Date.now();},true);
 function enHold(){if(!en)return false;if(en.busy)return true;const a=document.activeElement;if(!(a&&a.closest&&a.closest('#entry-panel,#entry-dialog')&&a.matches('input,textarea,select')))return false;return en.composing||Date.now()-en.touched<EN_IDLE;}
 function enLabel(v,id){const x=v.slots.find(y=>y.id===id);if(!x)return '';const row=v.timetable.rows.find(r=>r.songId===x.songId),d=v.definitions.find(y=>y.id===x.definitionId);return (row?row.title:'')+' / '+(d?d.name:'');}
 function enCell(x,label,esc){const on=en.open&&!en.busy;return `<button type="button" class="cell empty${en.selected.has(x.id)?' selected':''}" data-slot="${esc(x.id)}" aria-pressed="${en.selected.has(x.id)}" aria-label="${esc(label)}"${on?'':' disabled'}>＋ 選択</button>`;}
 // 選択した曲のうち、本人の枠がまだない曲の数（確実な超過だけ警告する。兼務違反などの最終判定はサーバーの409）。
 function enOver(v){if(v.maxPicks<0)return false;const own=new Set(v.slots.filter(x=>x.isOwn).map(x=>x.songId)),add=new Set();for(const id of en.selected){const x=v.slots.find(y=>y.id===id);if(x&&!own.has(x.songId))add.add(x.songId);}return v.ownPhaseSongs+add.size>v.maxPicks;}
 // 申込みの3つの流れ（パート参加／観覧のみ／設問回答の更新）ごとに、押せるか・押せない理由・表示するかを返す。
 function enGate(v,flow){const s=en;
  if(pmOn())return{disabled:true,reason:'代理で操作中は自分の登録はできません',mode:flow};
  if(s.editing)return{disabled:true,reason:'編集を保存してから参加登録してください',mode:flow};
  if(flow==='spectator'){
   if(!(s.form&&v.phaseKind==='Custom'&&v.selfState==='none'))return{disabled:true,hide:true,mode:flow};
   const wl=v.waitlist;
   if(wl&&Number.isSafeInteger(wl.position))return{disabled:true,reason:'キャンセル待ち中です（'+wl.position+'番目）',mode:flow};
   if(enFull(v)){if(wl&&wl.enabled&&wl.open)return{disabled:s.busy,reason:'参加人数の上限に達しているため、申し込むとキャンセル待ちになります。',mode:flow,waitlist:true};
    return{disabled:true,reason:wl&&wl.enabled?'参加人数上限に達しており、キャンセル待ちの受付期限も過ぎています':'参加人数上限に達しています',mode:flow};}
   return{disabled:s.busy,mode:flow};}
  if(flow==='answers'){if(!(s.form&&enAnswerable(v)&&!s.selected.size))return{disabled:true,hide:true,mode:flow};return{disabled:s.busy,mode:flow};}
  if(!s.open)return{disabled:true,reason:'現在は演奏パートの参加登録を受け付けていません',mode:'parts'};
  if(!s.selected.size)return{disabled:true,reason:'表の空き枠を選んでから押してください',mode:'parts'};
  if(enOver(v))return{disabled:true,mode:'parts'};
  return{disabled:s.busy,mode:'parts'};}
 const EN_TITLES={parts:'演奏パート参加を申し込み',spectator:'観覧のみ参加を申し込み',answers:'設問回答を更新'},EN_CONFIRM={parts:'申し込みを確定',spectator:'申し込み',answers:'回答を更新'};
 // 非モーダルの通知（押さなくても数秒で消える）。
 function enToast(text){document.querySelector('#entry-toast')?.remove();const t=document.createElement('div');t.id='entry-toast';t.className='entry-toast';t.setAttribute('role','status');t.textContent=text;t.addEventListener('animationend',()=>t.remove());document.body.appendChild(t);}
 // 申し込みのモーダル：設問・コメント・確定ボタン。描画のたびに作り直すが、値は en が持つ。
 function enModalHtml(v,esc){const s=en,flow=s.flow,qs=Array.isArray(v.entryQuestions)?v.entryQuestions:[],g=enGate(v,flow),dis=s.busy?' disabled':'';
  const picks=flow==='parts'?`<ul id="entry-modal-parts">${[...s.selected].map(id=>`<li>${esc(enLabel(v,id))}</li>`).join('')}</ul>`:'';
  const lk=flow==='parts'&&s.lock?(s.lock.expired?'<p class="error" id="entry-lock-expired" role="alert">パートの確保の期限（5分）が過ぎたため、確保を解除しました。「閉じる」を押して、もう一度パートを選んで申し込んでください。</p>':`<p class="notice tiny" id="entry-lock-note">選んだパートを確保しています。<strong id="entry-lock-left" role="timer">${lkText(lkLeft(s.lock))}</strong> 以内に「申し込みを確定」を押してください（期限は5分。過ぎると確保が解除されます）。</p>`):'';
  const form=qs.length?`<div id="questionnaire"><h3>イベントの設問</h3>${qs.map(q=>`<label>${esc(q.text)}${q.required?' <span class="error">必須</span>':' <span class="tiny muted">任意</span>'}${q.type==='YesNo'?`<select data-answer="${esc(q.id)}" aria-label="${esc(q.text)}"${dis}><option value="">未回答</option><option value="YES">YES</option><option value="NO">NO</option></select>`:`<textarea data-answer="${esc(q.id)}" maxlength="2000" aria-label="${esc(q.text)}"${dis}></textarea>`}</label>`).join('')}</div>`:'<p class="tiny muted" id="no-questions">このイベントに設問はありません。</p>';
  return `<div class="dialog-heading"><h2 id="entry-modal-title">${esc(EN_TITLES[flow])}</h2></div>${lk}${picks}${g.waitlist?`<p class="notice tiny" id="waitlist-note">${esc(g.reason)}</p>`:''}${form}<label>コメント（任意・3文字以上）<textarea id="comment-input" maxlength="2000" placeholder="よろしくお願いします！"${v.canComment&&!dis?'':' disabled'}></textarea></label>${s.error?`<p class="error" id="entry-error" role="alert">${esc(s.error)}</p>`:''}<div class="dialog-footer"><button type="button" id="entry-cancel"${dis}>${flow==='parts'&&s.lock?.expired?'閉じる':'キャンセル'}</button><button id="submit-entry" class="primary" type="button" data-entry-mode="${g.mode}"${g.disabled||(flow==='parts'&&s.lock?.expired)?' disabled':''}>${esc(EN_CONFIRM[flow])}</button></div>`;}
 function enModalBind(d,v,options){const s=en;
  for(const f of d.querySelectorAll('[data-answer]')){f.value=s.answers[f.dataset.answer]||'';f.oninput=f.onchange=()=>{s.touched=Date.now();s.answers[f.dataset.answer]=f.value;if(s.error){s.error=null;d.querySelector('#entry-error')?.remove();}};}
  const c=d.querySelector('#comment-input');c.value=s.comment;c.oninput=()=>{s.touched=Date.now();s.comment=c.value;};
  d.querySelector('#entry-cancel').onclick=()=>enModalClose(v,options);
  d.querySelector('#submit-entry').onclick=()=>enSubmit(v,options);}
 function enModalClose(v,options){const s=en;if(!s||s.busy)return;const gone=s.lock?.expired;s.flow=null;s.error=null;lkDrop(v);if(gone){s.selected.clear();options.overviewSaved?.();}enPaint(v,options);}
 function enModalPaint(v,options){const s=en;let d=document.querySelector('#entry-dialog');
  enFlowCheck(v);
  if(!s||!s.flow){if(s&&s.lock)lkDrop(v);if(d){if(d.open)d.close();d.remove();}return;}
  if(s.flow==='parts'&&s.lock&&!s.lock.expired)lkStart(v,options);
  const snap=enSnap();
  if(!d){d=document.createElement('dialog');d.id='entry-dialog';d.setAttribute('aria-labelledby','entry-modal-title');d.addEventListener('cancel',e=>{e.preventDefault();if(en&&!en.busy)enModalClose(v,options);});document.body.appendChild(d);}
  d.innerHTML=enModalHtml(v,options.esc);enModalBind(d,v,options);if(!d.open)d.showModal();enRefocus(document,snap);}
 // 申込みの流れが押せなくなった（参加状態が変わった・編集に入った等）ら、モーダルを閉じる流れへ戻す。送信中は触らない。
 function enFlowCheck(v){const s=en;if(s&&s.flow&&!s.busy&&enGate(v,s.flow).disabled)s.flow=null;}
 function enPanel(v,esc){enFlowCheck(v);const s=en,gp=enGate(v,'parts'),gs=enGate(v,'spectator'),ga=enGate(v,'answers');
  const chips=[...s.selected].map(id=>`<div class="chip">${esc(enLabel(v,id))}<button type="button" data-remove="${esc(id)}" aria-label="選択解除"${s.busy||pmOn()?' disabled':''}>×</button></div>`).join('')||'<p class="muted tiny">空き枠を選択するとここに候補が表示されます。</p>';
  const result=s.result?`<div class="result" role="status" tabindex="-1"><strong>処理結果</strong><ul>${s.result.map(x=>`<li class="${x.ok?'':'error'}">${esc(x.text)}</li>`).join('')}</ul></div>`:'';
  const reasons=[gp,gs].filter(g=>g.reason&&!g.waitlist&&!g.hide).map(g=>g.reason);
  return `${pmOn()?'<p class="tiny error" id="proxy-own-note" role="status">代理で操作中は自分の登録はできません（代理モードを終了すると戻ります）。</p>':''}<div id="selection-list">${chips}</div>${s.note?`<p class="tiny muted" id="entry-note" role="status">${esc(s.note)}</p>`:''}${s.form&&!s.open&&!gs.disabled?'<p class="tiny muted" id="spectator-note" role="status">演奏パートの登録は受け付けていませんが、観覧のみの申込みはできます。</p>':''}${s.open&&enOver(v)?`<p class="tiny error" id="entry-warning" role="status">選択した曲数が登録できる上限（${v.maxPicks}曲）を超えています。選択を減らしてください。</p>`:''}<div class="entry-actions"><button id="apply-parts" class="primary" type="button"${gp.disabled?' disabled':''}>演奏パート参加を申し込み</button>${gs.hide?'':`<button id="apply-spectator" type="button"${gs.disabled?' disabled':''}>観覧のみ参加を申し込み</button>`}${ga.hide?'':`<button id="apply-answers" type="button"${ga.disabled?' disabled':''}>設問回答を更新</button>`}</div>${reasons.map(t=>`<p class="tiny muted entry-reason">${esc(t)}</p>`).join('')}${!s.flow&&s.error?`<p class="error" id="entry-error" role="alert">${esc(s.error)}</p>`:''}${result}${srBlock(v,esc)}${wlBlock(v,esc)}${rlPanel(v,esc)}${ssBlock(v,esc)}${xrBlock(v)}${wlAdminBlock(v,esc)}<p class="tiny muted" id="entry-scope">管理者による代理登録は接続済みです（管理者はタイムテーブルの「代理で操作」から行えます）。${v.selfReleaseAllowed===true?'自分の登録の取り消しは、受付中に「自分の登録」欄から理由を書いて申請できます（担当管理者の承認で取り消されます）':'登録後のキャンセルは運営へご相談ください'}（管理者は編集モードで理由つきの解除ができます）。</p>`;}
 function enPaint(v,options){const root=options.app.querySelector('#entry-panel');if(!root||!en)return;root.innerHTML=enPanel(v,options.esc);enBind(root,v,options);enModalPaint(v,options);
  for(const b of options.app.querySelectorAll('.cell.empty[data-slot]')){const on=en.selected.has(b.dataset.slot);b.classList.toggle('selected',on);b.setAttribute('aria-pressed',String(on));b.disabled=!(en.open&&!en.busy);}pmCells();}
 function enBind(root,v,options){const s=en;if(!s)return;
  for(const b of root.querySelectorAll('[data-remove]'))b.onclick=()=>{if(s.busy)return;s.selected.delete(b.dataset.remove);s.result=null;s.error=null;s.note=null;enPaint(v,options);options.app.querySelector(`[data-slot="${CSS.escape(b.dataset.remove)}"]`)?.focus();};
  for(const [id,flow] of [['#apply-parts','parts'],['#apply-spectator','spectator'],['#apply-answers','answers']]){const b=root.querySelector(id);if(b)b.onclick=()=>{if(s.busy||enGate(v,flow).disabled)return;if(flow==='parts'){lkAcquire(v,options);return;}s.flow=flow;s.error=null;s.result=null;enPaint(v,options);};}
  for(const b of root.querySelectorAll('[data-self-release]'))b.onclick=()=>srOpen(options,v,b.dataset.selfRelease==='slot'?{kind:'slot',id:b.dataset.selfSlot,label:enLabel(v,b.dataset.selfSlot)}:{kind:'spectator',id:'',label:'観覧のみの申込み'});
  wlBind(root,v,options);
  rlBind(root);srRender(options,v);srLoad(options,v);xrBind(root,v,options);}
 function enBindCells(v,options){rlBindCells(v,options);for(const b of options.app.querySelectorAll('.cell.empty[data-slot]'))b.onclick=()=>{if(!en||!en.open||en.busy)return;const id=b.dataset.slot;if(en.selected.has(id))en.selected.delete(id);else{en.selected.add(id);en.labels.set(id,enLabel(v,id));}en.result=null;en.error=null;en.note=null;enPaint(v,options);};}
 const enWords={registered:'登録完了',taken:'競合のため除外（他の人が先に登録しました）',already:'すでに登録済みです',unavailable:'この枠は登録できません',locked:'他のユーザーが手続き中のため除外'};
 function enFail(v,options,status,body,mode){const s=en,sp=mode==='spectator',am=mode==='answers',cm=mode==='comment',nothing=cm?'何も投稿していません。':am?'何も更新していません。':sp?'何も申し込んでいません。':'何も登録していません。',t=id=>{const r=v.timetable.rows.find(x=>x.songId===id);return r?r.title:'';},code=body&&typeof body.code==='string'?body.code:'';
  if(cm){s.error=cmFail(status,code);if(status===409&&code==='commentClosed')options.overviewSaved?.();return;}
  if(status===409&&code==='notParticipant'){s.error='演奏または観覧に参加していないため、設問回答だけを更新できません。画面を更新しました。'+nothing;options.overviewSaved?.();return;}
  if(code==='phaseChanged'){s.selected.clear();s.note=null;s.error=am?'フェーズが切り替わったため、何も更新していません。画面を更新しました。内容を確認してもう一度操作してください。':'フェーズが切り替わったため、何も登録していません。画面を更新しました。内容を確認してもう一度選択してください。';options.overviewSaved?.();return;}
  if(sp&&status===409&&code==='performer'){s.error='すでに演奏パートに参加登録しているため、観覧のみへの変更はできません。画面を更新しました。';options.overviewSaved?.();return;}
  if(sp&&status===409&&code==='already'){s.error='すでに観覧を申し込み済みです。画面を更新しました。';options.overviewSaved?.();return;}
  if(sp&&status===409&&code==='waiting'){s.error='すでにキャンセル待ちに並んでいます。画面を更新しました。';options.overviewSaved?.();return;}
  if(sp&&status===409&&code==='waitlistClosed'){s.error='参加人数の上限に達しており、キャンセル待ちの受付期限も過ぎているため申し込めません。画面を更新しました。';options.overviewSaved?.();return;}
  if(status===409&&code==='lockExpired'){s.error='パートの確保の期限（5分）が過ぎました。何も登録していません。もう一度パートを選んで申し込んでください。';if(s.lock)s.lock.expired=true;lkStop();options.overviewSaved?.();return;}
  if(status===409&&code==='pickLimit'){s.error=`登録できる曲数の上限を超えるため、どの枠も登録していません（上限${body.maxPicks}曲・登録済み${body.currentSongs}曲・今回の新しい曲${body.requestedSongs}曲）。選択を減らしてください。`;return;}
  if(status===409&&code==='compatibility'){const names=Array.isArray(body.songIds)?body.songIds.map(t).filter(Boolean).join('、'):'';s.xrSlot=s.selected.size===1?[...s.selected][0]:null;s.error='同じ曲の兼務は「楽器1つ＋VoまたはCho」までです。どの枠も登録していません。'+(names?'該当曲：'+names:'')+(s.xrSlot===null?'　これを超えて兼ねたいときは、通常の組み合わせで先に登録してから、追加するパートを1つだけ選ぶと、理由を書いて申請できます。':'');return;}
  if(status===409&&code==='capacity'){s.error=sp?'イベントの参加人数上限に達しているため、観覧を申し込めません。画面を更新しました。':'イベントの参加人数上限に達しているため、登録できません。';if(sp)options.overviewSaved?.();return;}
  if(status===409&&code==='phaseClosed'){s.error=am?'現在は設問回答を更新できません。画面を更新しました。':sp?'現在は観覧の申込みを受け付けていません。画面を更新しました。':'現在は参加登録を受け付けていません。画面を更新しました。';options.overviewSaved?.();return;}
  if(status===409&&code==='commentClosed'){s.error='コメントの受付期限を過ぎています。コメント欄を空にして、もう一度'+(am?'更新してください。':sp?'申し込んでください。':'登録してください。')+nothing;return;}
  if(status===409){s.error='この操作番号は別の内容で記録されています。画面を再読み込みして、もう一度操作してください。'+nothing;return;}
  if(status===400){s.error=code==='answers'?'設問への回答が受け付けられませんでした。内容を確認してください。'+nothing:code==='comment'?'コメントは3文字以上2000文字以内で入力してください。'+nothing:'入力内容を受け付けられませんでした。画面を再読み込みしてください。'+nothing;return;}
  if(status===403){s.error='この操作を行う権限がありません。ログインし直してください。';return;}
  if(status===404){s.error='イベントが見つからないか、閲覧権限がありません。';return;}
  if(status===422){s.error='保存されているイベントのデータを判定できないため、'+(am?'更新できません。':sp?'申し込めません。':'登録できません。')+'管理者へ連絡してください。';return;}
  if(status===429){s.error='操作が多すぎます。しばらく待ってからもう一度お試しください。';return;}
  s.error='サーバーでエラーが発生しました。'+(am?'何も更新していない場合と、更新済みの場合があります。':sp?'何も申し込んでいない場合と、申込み済みの場合があります。':'何も登録していない場合と、登録済みの場合があります。')+'画面を更新して確認してください。';}
 async function enSubmit(v,options){const had=!!document.activeElement?.closest('#entry-panel,#entry-dialog');await enSubmitCore(v,options);
  // 送信後は登録欄を描き直すためフォーカスが失われる。操作していたときだけ、処理結果（なければ入力のエラー、登録ボタン）へ移す。
  if(had&&!document.activeElement?.closest('#entry-panel,#entry-dialog')){const r=options.app.querySelector('#entry-panel .result')||document.querySelector('#entry-dialog #entry-error')||options.app.querySelector('#entry-panel #entry-error')||options.app.querySelector('#entry-panel #apply-parts:not([disabled])');if(r){if(!r.matches('button,a,input'))r.tabIndex=-1;r.focus({preventScroll:true});}}}
 async function enSubmitCore(v,options){const s=en;if(!s||s.busy||s.editing)return;if(!s.flow)return;const gate=enGate(v,s.flow);if(gate.disabled)return;const sp=gate.mode==='spectator',am=gate.mode==='answers',cm=gate.mode==='comment',qs=cm?[]:v.entryQuestions;
  s.error=null;s.note=null;
  for(const q of qs){const t=(s.answers[q.id]||'').trim();if(q.required&&!t){s.error='必須の設問に回答してください：'+q.text;enPaint(v,options);document.querySelector(`#entry-dialog [data-answer="${CSS.escape(q.id)}"]`)?.focus();return;}if(enCount(t)>2000){s.error='設問への回答は2000文字以内で入力してください：'+q.text;enPaint(v,options);return;}}
  const text=s.comment.trim(),n=enCount(text);
  if(n>2000){s.error='コメントは2000文字以内で入力してください。';enPaint(v,options);return;}
  if(n>=3&&!v.canComment){s.error='コメント受付は終了しています。コメントを消してから'+(am?'更新してください。':'登録してください。');enPaint(v,options);return;}
  const answers={};for(const q of qs)answers[q.id]=(s.answers[q.id]||'').trim();
  const body=cm?{}:sp||am?{phaseId:v.phaseId,answers}:{phaseId:v.phaseId,slotIds:[...s.selected],answers,requireLock:true};if(n>=3)body.comment=text;
  const sig=JSON.stringify({mode:gate.mode,...body});if(!s.op||s.sig!==sig){s.op=createUuid();s.sig=sig;}
  const op=s.op,labels=new Map((body.slotIds||[]).map(id=>[id,enLabel(v,id)]));
  s.busy=true;s.result=null;enPaint(v,options);
  let r;try{r=await overviewSend(v.id,JSON.stringify({operationId:op,...body}),cm?'comments':am?'answers':sp?'spectator':'registration',{});}catch{r={status:0};}
  if(en!==s)return;s.busy=false;
  const b=r.body,ok=cm?r.status===200&&b&&typeof b==='object'&&Object.keys(b).sort().join(',')==='operationId,status'&&b.operationId===op&&b.status==='posted':am?r.status===200&&b&&typeof b==='object'&&b.operationId===op&&b.status==='updated'&&Number.isSafeInteger(b.answersSaved)&&typeof b.commentPosted==='boolean':sp?r.status===200&&b&&typeof b==='object'&&b.operationId===op&&['registered','waitlisted'].includes(b.status)&&Number.isSafeInteger(b.answersSaved)&&typeof b.commentPosted==='boolean':r.status===200&&b&&typeof b==='object'&&b.operationId===op&&Array.isArray(b.results)&&b.results.length===body.slotIds.length&&b.results.every((x,i)=>x&&x.slotId===body.slotIds[i]&&enWords[x.status]!==undefined)&&Number.isSafeInteger(b.registered)&&Number.isSafeInteger(b.ownPhaseSongs)&&Number.isSafeInteger(b.maxPicks)&&typeof b.spectatorConverted==='boolean';
  if(r.status===401){s.op=null;s.sig=null;enPaint(v,options);options.unauthorized?.();return;}
  if(ok){s.op=null;s.sig=null;const lines=cm?[{ok:true,text:'コメントを投稿しました'}]:am?[{ok:true,text:'設問回答を更新しました（登録パートと登録数は変更していません）'}]:sp?(b.status==='waitlisted'?[]:[{ok:true,text:'観覧のみで申し込みました'}]):b.results.map(x=>({ok:x.status==='registered'||x.status==='already',text:(labels.get(x.slotId)||'')+'：'+enWords[x.status]}));
   if(!sp&&b.registered>0&&b.spectatorConverted)lines.push({ok:true,text:'観覧の申込みを演奏の登録へ変更しました'});
   if(!am&&b.answersSaved>0)lines.push({ok:true,text:'設問への回答を保存しました'});
   if(cm)s.comment='';else if(b.commentPosted===true){lines.push({ok:true,text:'コメントを投稿しました'});s.comment='';}
   if(s.lock){s.skipLock=s.lock.expiresAt;s.lock=null;lkStop();}
   s.result=lines.length?lines:null;s.selected.clear();s.flow=null;enPaint(v,options);options.overviewSaved?.();
   if(sp&&b.status==='waitlisted')options.notice?.('キャンセル待ちになりました','参加人数の上限に達しているため、キャンセル待ちに申し込みました。空きが出ると申込み順に繰り上がり、受信箱へお知らせします。');
   else if(!cm&&!am&&!sp&&lines.some(x=>!x.ok))enToast('一部の枠は登録できませんでした。結果を確認してください。');
   else enToast(am?'設問回答を更新しました。':sp?'観覧のみで申し込みました。':'演奏パート参加の申し込みを確定しました。');
   return;}
  // 何も記録されなかったと言える応答は、次の送信で新しい操作番号を使う。結果不明（通信失敗・5xx・不正な成功応答）は同じ内容なら同じ操作番号で再送して確認する。
  const definite=r.status>=400&&r.status<500;if(definite){s.op=null;s.sig=null;}
  const unknown=cm?'コメントが投稿されたかどうかを確認できません。もう一度押すと同じ操作として再送し、投稿済みか確認します。':am?'更新されたかどうかを確認できません。もう一度押すと同じ操作として再送し、更新済みか確認します。':sp?'申し込まれたかどうかを確認できません。もう一度押すと同じ操作として再送し、申込み済みか確認します。':'登録されたかどうかを確認できません。もう一度押すと同じ操作として再送し、登録済みか確認します。';
  if(!definite||r.status===0){s.error=r.status===0?'通信に失敗しました。'+unknown:null;}
  if(definite)enFail(v,options,r.status,b,gate.mode);else if(r.status!==0)s.error='サーバーの応答を確認できませんでした。'+unknown;
  enPaint(v,options);}
 // コメント下書きは同一文書の本人×イベントだけ。認証消失・pagehideで破棄し永続保存しない。
 let draftActor=null,commentEditor=null,commentTip=null;
 const commentDrafts=new Map(),commentOps=new Map();
 const commentHelp=()=>fetch('/field-help.ja.json',{cache:'no-store',credentials:'same-origin'}).then(r=>r.ok?r.json():null).catch(()=>null);
 function commentActor(actor){if(actor===draftActor)return;enReset();rqReset();ckReset();pgReset();nxReset();commentEditor=null;bkReset();pxReset();auReset();mnReset();commentDrafts.clear();commentOps.clear();commentDeleteOps.clear();cdReset();srReset();xrReset();draftActor=actor;hideCommentTip();}
 function hideCommentTip(){document.querySelector('#comment-help')?.removeAttribute('aria-describedby');commentTip?.remove();commentTip=null;}
 function closeComment(){hideCommentTip();const editor=commentEditor;commentEditor=null;if(editor&&editor.actor===draftActor){if(editor.discard){commentDrafts.delete(editor.id);commentOps.delete(editor.id);}else commentDrafts.set(editor.id,editor.field.value);}const d=document.querySelector('#dialog');if(d?.dataset.commentEditor==='true'){document.querySelector('#modal-submit').disabled=false;document.querySelector('#cancel').disabled=false;document.querySelector('#modal-form')?.removeAttribute('aria-busy');document.querySelector('#cancel').onclick=null;document.querySelector('#comment-only')?.focus();}}
 function commentContent(){return '<p class="tiny muted">選択中のパートや設問回答は登録しません。</p><label data-field-extra="" data-explicit-required="false"><span class="compact-caption">コメント<span class="field-status required">必須</span></span><span class="field-help" data-help-key="event.comment"><button type="button" id="comment-help" class="help-button" aria-label="入力説明を表示">?</button><span class="help-text" role="tooltip"></span></span><textarea name="Comment" required minlength="3" maxlength="2000" placeholder="よろしくお願いします！"></textarea></label><p class="tiny muted" role="status">「コメントを投稿」で投稿します（3文字以上）。未送信の入力はこのページのメモリ内だけです。×・Escapeでは保持し、キャンセルで破棄します。再読み込み・画面を閉じる・ログアウトでは失われます。</p>';}
 // コメントの失敗表示（主ボタン・モーダル共通）。何も記録されなかったと言える4xxの文言。結果不明（通信失敗・5xx・形式違いの200）は呼び出し側が「確認できません」を示す。
 function cmFail(status,code){const nothing='何も投稿していません。';
  if(status===409&&code==='commentClosed')return 'コメントの受付期限を過ぎています。'+nothing;
  if(status===409)return 'この操作番号は別の内容で記録されています。画面を再読み込みして、もう一度操作してください。'+nothing;
  if(status===400)return code==='comment'?'コメントは3文字以上2000文字以内で入力してください。'+nothing:'入力内容を受け付けられませんでした。画面を再読み込みしてください。'+nothing;
  if(status===403)return 'この操作を行う権限がありません。ログインし直してください。';
  if(status===404)return 'イベントが見つからないか、閲覧権限がありません。';
  if(status===422)return '保存されているイベントのデータを判定できないため、投稿できません。管理者へ連絡してください。';
  if(status===429)return '操作が多すぎます。しばらく待ってからもう一度お試しください。';
  return 'サーバーでエラーが発生しました。何も投稿していない場合と、投稿済みの場合があります。画面を更新して確認してください。';}
 let toastTimer=null;
 function toast(text){const t=document.querySelector('#toast');if(!t)return;t.textContent=text;t.style.display='block';clearTimeout(toastTimer);toastTimer=setTimeout(()=>{t.style.display='none';},3000);}
 function commentBusyNow(){return !!commentEditor?.busy;}
 function commentSetBusy(editor,on){editor.busy=on;editor.field.readOnly=on;const submit=document.querySelector('#modal-submit'),n=enCount(editor.field.value.trim());submit.disabled=on||editor.dead||n<3||n>2000;document.querySelector('#cancel').disabled=on;document.querySelector('#modal-form')?.setAttribute('aria-busy',String(on));}
 // 独立モーダルの「コメントを投稿」。本文は {operationId, comment} だけ。結果不明は同じ本文・同じ operationId で再送する（本文を変えたら新しい operationId）。
 async function commentSubmit({close,unauthorized,saved}){const editor=commentEditor,d=document.querySelector('#dialog');
  if(!editor||editor.busy||editor.dead||editor.actor!==draftActor||!d.open||d.dataset.commentEditor!=='true')return;
  const text=editor.field.value.trim(),n=enCount(text);if(n<3||n>2000)return;
  const error=document.querySelector('#modal-error');if(error)error.textContent='';
  const sig=JSON.stringify({comment:text}),prior=commentOps.get(editor.id),rec=prior&&prior.sig===sig?prior:{op:createUuid(),sig};commentOps.set(editor.id,rec);
  commentSetBusy(editor,true);
  let r;try{r=await overviewSend(editor.id,JSON.stringify({operationId:rec.op,comment:text}),'comments',{});}catch{r={status:0};}
  const live=commentEditor===editor,same=editor.actor===draftActor,b=r.body;if(live)commentSetBusy(editor,false);
  const ok=r.status===200&&b&&typeof b==='object'&&Object.keys(b).sort().join(',')==='operationId,status'&&b.operationId===rec.op&&b.status==='posted';
  if(ok){if(same){commentDrafts.delete(editor.id);commentOps.delete(editor.id);}if(live){editor.discard=true;close();toast('コメントを投稿しました');saved?.();}return;}
  if(r.status===401){if(same)commentOps.delete(editor.id);if(live)unauthorized?.();return;}
  const definite=r.status>=400&&r.status<500;if(definite&&same)commentOps.delete(editor.id);
  if(!live)return;
  if(definite){if(r.status===409&&b?.code==='commentClosed'){editor.dead=true;commentSetBusy(editor,false);}if(error)error.textContent=cmFail(r.status,typeof b?.code==='string'?b.code:'');return;}
  if(error)error.textContent=(r.status===0?'通信に失敗しました。':'サーバーの応答を確認できませんでした。')+'コメントが投稿されたかどうかを確認できません。もう一度「コメントを投稿」を押すと同じ操作として再送し、投稿済みか確認します（本文を変えると別の投稿として扱います）。キャンセルする場合は、先にコメント一覧を確認してください。';}
 function bindComment(root,actor,id){if(actor!==draftActor)throw Error('comment actor');const field=root.querySelector('[name=Comment]'),d=document.querySelector('#dialog'),help=root.querySelector('#comment-help');field.value=commentDrafts.get(id)||'';const editor={actor,id,field,discard:false,busy:false,dead:false};commentEditor=editor;document.querySelector('#cancel').onclick=()=>{editor.discard=true;d.close();};
  const submit=document.querySelector('#modal-submit'),validate=()=>{const n=enCount(field.value.trim());field.setCustomValidity(n<3?'コメントは3文字以上で入力してください':'');submit.disabled=editor.busy||editor.dead||n<3||n>2000;};field.oninput=()=>{if(!editor.busy){const e=document.querySelector('#modal-error');if(e)e.textContent='';editor.dead=false;}validate();};validate();
  commentHelp().then(c=>{if(commentEditor!==editor||!root.contains(help))return;root.querySelector('.help-text').textContent=typeof c?.['event.comment']==='string'?c['event.comment']:'説明文を読み込めませんでした。';});
  const show=()=>{hideCommentTip();const text=root.querySelector('.help-text').textContent;if(!text)return;commentTip=document.createElement('div');commentTip.id='comment-editor-field-help';commentTip.className='help-float';commentTip.setAttribute('role','tooltip');commentTip.textContent=text;d.append(commentTip);if(commentTip.showPopover){commentTip.popover='manual';commentTip.showPopover();}const r=help.getBoundingClientRect(),t=commentTip.getBoundingClientRect();commentTip.style.left=Math.max(8,Math.min(r.left,innerWidth-t.width-8))+'px';commentTip.style.top=(r.bottom+8+t.height>innerHeight?Math.max(8,r.top-t.height-8):r.bottom+8)+'px';help.setAttribute('aria-describedby',commentTip.id);};help.onclick=e=>{e.preventDefault();e.stopPropagation();show();};help.onfocus=show;help.onmouseenter=show;help.onmouseleave=hideCommentTip;help.onblur=hideCommentTip;field.focus();
 }
 document.addEventListener('click',e=>{if(!e.target.closest('.field-help,.help-float'))hideCommentTip();});window.addEventListener('scroll',hideCommentTip,true);
 document.querySelector('#dialog').addEventListener('keydown',e=>{const d=e.currentTarget;if(e.key!=='Tab'||!d.open||d.dataset.commentEditor!=='true')return;const controls=[...d.querySelectorAll('button,input,select,textarea,a[href],[tabindex]')].filter(x=>!x.disabled&&x.tabIndex>=0&&x.getClientRects().length>0),index=controls.indexOf(document.activeElement);if(!controls.length){e.preventDefault();return;}if(index<0||!e.shiftKey&&index===controls.length-1||e.shiftKey&&index===0){e.preventDefault();controls[e.shiftKey?controls.length-1:0].focus();}});
 // ---- 管理者によるコメント削除（WP17 PR⑥）と本人によるコメント削除（PR⑦）。POST /api/ui/events/{id}/comment-deletions（管理者）／my-comment-deletions（本人。canManage でないとき）へ接続する。確認モーダルの「削除する」で即時に1回だけ送る（下書きにしない）。
 // 本文は {operationId, commentId} だけ。結果不明（通信失敗・5xx・形式違いの200）は同じコメント・同じ operationId で再送する（別のコメントは新しい operationId）。メモリだけで、端末ストレージへは保存しない。
 const commentDeleteOps=new Map();let commentDelete=null;
 // 本人のコメント削除は、投稿から10分以内だけ（QRQ14。サーバーが正。ここは押せない行を出さないための目安）。管理者は期限なし。
 const OWN_COMMENT_DELETE_MS=10*60*1000;
 function ownCommentDeletable(createdAt){const t=Date.parse(createdAt);return Number.isFinite(t)&&Date.now()-t<=OWN_COMMENT_DELETE_MS;}
 function cdFail(status,body){const nothing='何も削除していません。';
  if(status===409&&body&&body.code==='commentDeleteExpired')return '投稿から10分を過ぎたため、ご自身では削除できません。削除が必要な場合は、イベントの管理者へ依頼してください。'+nothing;
  if(status===409)return 'この操作番号は別の内容で記録されています。画面を再読み込みして、もう一度操作してください。'+nothing;
  if(status===400)return '入力内容を受け付けられませんでした。画面を再読み込みして、もう一度操作してください。'+nothing;
  if(status===403)return 'この操作を行う権限がありません。ログインし直してください。'+nothing;
  if(status===404)return 'イベントが見つからないか、コメントを削除する権限がありません。閉じると画面を更新します。'+nothing;
  if(status===422)return '保存されているイベントのデータを判定できないため、削除できません。管理者へ連絡してください。'+nothing;
  if(status===429)return '操作が多すぎます。しばらく待ってからもう一度お試しください。'+nothing;
  return 'サーバーでエラーが発生しました。';}
 function cdReset(){commentDelete=null;}
 function cdSetBusy(m,on){m.busy=on;const submit=document.querySelector('#modal-submit');if(submit)submit.disabled=on||m.dead;const cancel=document.querySelector('#cancel');if(cancel)cancel.disabled=on;document.querySelector('#modal-form')?.setAttribute('aria-busy',String(on));}
 function cdOpen(options,eventId,commentId,path){const d=document.querySelector('#dialog');if(!d||d.open||overviewSave.busy||commentDelete)return;
  options.notice('コメントを削除','');d.dataset.commentDelete='true';commentDelete={actor:options.userId,eventId,id:commentId,path:path==='my-comment-deletions'?'my-comment-deletions':'comment-deletions',busy:false,dead:false};
  const submit=document.querySelector('#modal-submit'),cancel=document.querySelector('#cancel');submit.textContent='削除する';submit.disabled=false;cancel.hidden=false;cancel.disabled=false;cancel.onclick=()=>{const m=commentDelete;if(m?.busy)return;d.close();if(m?.dead)options.overviewSaved?.();}; // 権限を失っていた場合は、閉じた後に詳細を取り直して削除ボタンを消す
  document.querySelector('#dialog-body').innerHTML='<p>このコメントを削除しますか？</p>';submit.focus();}
 async function commentDeleteSubmit({close,unauthorized,saved}){const m=commentDelete,d=document.querySelector('#dialog');
  if(!m||m.busy||m.dead||m.actor!==draftActor||!d.open||d.dataset.commentDelete!=='true')return;
  const error=document.querySelector('#modal-error');if(error)error.textContent='';
  const rec=commentDeleteOps.get(m.id)||{op:createUuid()};commentDeleteOps.set(m.id,rec);
  cdSetBusy(m,true);
  let r;try{r=await overviewSend(m.eventId,JSON.stringify({operationId:rec.op,commentId:m.id}),m.path,{});}catch{r={status:0};}
  const live=commentDelete===m,same=m.actor===draftActor,b=r.body;
  const ok=r.status===200&&b&&typeof b==='object'&&Object.keys(b).sort().join(',')==='operationId,status'&&b.operationId===rec.op&&(b.status==='deleted'||b.status==='already');
  if(ok){if(same)commentDeleteOps.delete(m.id);if(live){cdSetBusy(m,false);close();toast(b.status==='deleted'?'コメントを削除しました':'既に削除されています');saved?.();}return;}
  if(r.status===401){if(same)commentDeleteOps.delete(m.id);if(live){cdSetBusy(m,false);unauthorized?.();}return;}
  const definite=r.status>=400&&r.status<500;if(definite&&same)commentDeleteOps.delete(m.id);
  if(!live)return;
  if(definite&&(r.status===403||r.status===404))m.dead=true;
  cdSetBusy(m,false);
  if(definite){if(error)error.textContent=cdFail(r.status,r.body);return;}
  if(error)error.textContent=(r.status===0?'通信に失敗しました。':'サーバーの応答を確認できませんでした。')+'コメントが削除されたかどうかを確認できません。もう一度「削除する」を押すと同じ操作として再送し、削除済みか確認します。キャンセルする場合は、先にコメント一覧を確認してください。';}
 function closeCommentDelete(){const m=commentDelete;commentDelete=null;const d=document.querySelector('#dialog');
  if(m&&d?.dataset.commentDelete==='true'){document.querySelector('#modal-submit').disabled=false;document.querySelector('#cancel').disabled=false;document.querySelector('#modal-form')?.removeAttribute('aria-busy');document.querySelector('#cancel').onclick=null;document.querySelector('#event-comments [data-delete-comment="'+CSS.escape(m.id)+'"]')?.focus();}}


 // ---- 本人による登録の取り消し。申請と承認：登録欄の「自分の登録」から、自分の演奏枠または観覧のみの申込みの取り消しを1件ずつ、理由を書いて POST /api/ui/events/{id}/my-releases で申請する（下書きにしない。モーダルの「申請する」で即時に1回だけ送る）。
 // 申請しただけでは登録は変わらない。担当管理者が下の「取り消しの申請」欄で承認したときに取り消される。申請中は本人が取り下げられる。
 // 本文は {operationId, phaseId, slotIds, spectator, reason} だけ（対象者は送らない）。結果不明（通信失敗・5xx・形式違いの200）は同じ対象・同じ operationId で再送する。メモリだけで、端末ストレージへは保存しない。
 const srOps=new Map();let selfRelease=null;
 function srBlock(v,esc){if(!en||en.editing||v.selfReleaseAllowed!==true||(v.selfState!=='performer'&&v.selfState!=='spectator')||typeof v.phaseId!=='string'||v.phaseId===''||!Array.isArray(v.slots))return '';
  const own=v.selfState==='performer'?v.slots.filter(x=>x&&x.isOwn===true&&typeof x.id==='string'):[],open=v.phaseKind==='Custom',lock=en.busy||overviewSave.busy?' disabled':'';
  if(v.selfState==='performer'&&!own.length)return '';
  const row=(label,attrs,aria,txt='取り消しを申請')=>`<tr><td>${esc(label)}</td><td>${open?`<button type="button" class="danger" ${attrs} aria-label="${esc(aria)}"${lock}>${txt}</button>`:''}</td></tr>`;
  const items=v.selfState==='spectator'?row('観覧のみの申込み','data-self-release="spectator"','観覧のみの申込みを取り消す','取り消す'):own.map(x=>row(enLabel(v,x.id),`data-self-release="slot" data-self-slot="${esc(x.id)}"`,enLabel(v,x.id)+'の取り消しを申請する')).join('');
  return `<div id="self-release"><h3>自分の登録</h3><table class="self-release-table"><thead><tr><th scope="col">登録</th><th scope="col">取り消し</th></tr></thead><tbody>${items}</tbody></table>${open?'':'<p class="tiny muted" id="self-release-note">受付期間外のため、登録の取り消しは申請できません。変更が必要なときは運営へご相談ください。</p>'}</div>`;}
 function srFail(status,code){const nothing='申請は送っていません。';
  if(status===409){
   if(code==='phaseChanged')return '受付中のフェーズが変わりました。閉じると最新の内容を読み込み直します。'+nothing;
   if(code==='phaseClosed')return '現在は登録の取り消しを受け付けていません。閉じると最新の内容を読み込み直します。'+nothing;
   if(code==='assignmentChanged')return '登録の状況が変わっています。閉じると最新の内容を読み込み直します。'+nothing;
   if(code==='selfReleaseDisabled')return 'このイベントでは、登録後のキャンセルは運営へご相談ください（本人による取り消しは許可されていません）。閉じると最新の内容を読み込み直します。'+nothing;
   if(code==='requestPending')return 'この登録は、すでに取り消しを申請しています。閉じると最新の内容を読み込み直します。'+nothing;
   return 'この操作番号は別の内容で記録されています。画面を再読み込みして、もう一度操作してください。'+nothing;}
  if(status===400)return (code==='reason'?'理由は3〜500字で入力してください。':'入力内容を受け付けられませんでした。画面を再読み込みして、もう一度操作してください。')+nothing;
  if(status===403)return 'この操作を行う権限がありません。ログインし直してください。'+nothing;
  if(status===404)return 'イベントが見つかりません。閉じると画面を更新します。'+nothing;
  if(status===422)return '保存されているイベントのデータを判定できないため、申請できません。管理者へ連絡してください。'+nothing;
  if(status===429)return '操作が多すぎます。しばらく待ってからもう一度お試しください。'+nothing;
  return 'サーバーでエラーが発生しました。'+nothing;}
 function srReset(){selfRelease=null;srOps.clear();}
 function srSetBusy(m,on){m.busy=on;const submit=document.querySelector('#modal-submit');if(submit)submit.disabled=on||m.dead;const cancel=document.querySelector('#cancel');if(cancel)cancel.disabled=on;document.querySelector('#modal-form')?.setAttribute('aria-busy',String(on));}
 function srOpen(options,v,target){const d=document.querySelector('#dialog');if(!d||d.open||overviewSave.busy||selfRelease||!en||en.busy||v.selfReleaseAllowed!==true||v.phaseKind!=='Custom'||typeof v.phaseId!=='string'||v.phaseId==='')return;
  options.notice('登録の取り消し','');d.dataset.selfRelease='true';selfRelease={actor:options.userId,eventId:v.id,phaseId:v.phaseId,target,busy:false,dead:false};
  const submit=document.querySelector('#modal-submit'),cancel=document.querySelector('#cancel');submit.textContent=target.kind==='slot'?'申請する':'取り消す';submit.disabled=false;cancel.hidden=false;cancel.disabled=false;cancel.onclick=()=>{const m=selfRelease;if(m?.busy)return;d.close();if(m?.dead)options.overviewSaved?.();};
  const body=document.querySelector('#dialog-body'),p=document.createElement('p'),q=document.createElement('p'),lab=document.createElement('label'),ta=document.createElement('textarea');
  p.textContent=target.kind==='slot'?'「'+target.label+'」の参加登録の取り消しを申請しますか？':'観覧のみの申込みを取り消しますか？';
  q.className='tiny muted';q.textContent=target.kind==='slot'?'申請しただけでは登録は変わりません。担当管理者が承認したときに取り消されます（結果は受信箱へ届きます）。':'観覧のみの申込みは承認なしで、すぐに取り消されます。';
  if(target.kind!=='slot'){body.replaceChildren(p,q);selfRelease.reasonEl=null;submit.focus();return;} // 観覧のみは承認する人がいない（即時）ので、理由は求めない
  ta.id='sr-reason';ta.maxLength=500;ta.rows=4;ta.setAttribute('aria-required','true');lab.append('取り消したい理由（3〜500字・必須）',ta);selfRelease.reasonEl=ta;
  body.replaceChildren(p,q,lab);ta.focus();}
 async function selfReleaseSubmit({close,unauthorized,saved}){const m=selfRelease,d=document.querySelector('#dialog');
  if(!m||m.busy||m.dead||m.actor!==draftActor||!d.open||d.dataset.selfRelease!=='true')return;
  const error=document.querySelector('#modal-error');if(error)error.textContent='';
  const slot=m.target.kind==='slot',key=m.eventId+'|'+(slot?m.target.id:'spectator'),rec=srOps.get(key)||{op:createUuid()};srOps.set(key,rec);
  const reason=(m.reasonEl?.value||'').trim();if(slot&&(reason.length<3||reason.length>500)){if(error)error.textContent='理由は3〜500字で入力してください。申請は送っていません。';m.reasonEl?.focus();return;}
  const payload={operationId:rec.op,phaseId:m.phaseId,slotIds:slot?[m.target.id]:[],spectator:!slot,reason};
  srSetBusy(m,true);
  let r;try{r=await overviewSend(m.eventId,JSON.stringify(payload),'my-releases',{});}catch{r={status:0};}
  const live=selfRelease===m,same=m.actor===draftActor,b=r.body,x=b&&Array.isArray(b.requests)&&b.requests.length===1?b.requests[0]:null;
  const ok=r.status===200&&b&&typeof b==='object'&&Object.keys(b).sort().join(',')==='operationId,requests'&&b.operationId===rec.op&&x&&typeof x==='object'&&Object.keys(x).sort().join(',')==='createdAt,id,status,target'&&typeof x.id==='string'&&x.status===(slot?'Pending':'Approved')&&x.target===(slot?m.target.id:'spectator');
  if(ok){if(same)srOps.delete(key);srState.eventId=null;if(live){srSetBusy(m,false);if(en&&same)en.result=[{ok:true,text:slot?m.target.label+'：取り消しを申請しました（担当管理者の承認待ちです）':'観覧のみの申込みを取り消しました'}];close();toast(slot?'取り消しを申請しました':'観覧のみの申込みを取り消しました');saved?.();}return;}
  if(r.status===401){if(same)srOps.delete(key);if(live){srSetBusy(m,false);unauthorized?.();}return;}
  const definite=r.status>=400&&r.status<500;if(definite&&same)srOps.delete(key);
  if(!live)return;
  const code=b&&typeof b.code==='string'?b.code:'';
  if(definite&&(r.status===403||r.status===404||r.status===422||r.status===409&&['phaseChanged','phaseClosed','assignmentChanged','selfReleaseDisabled','requestPending'].includes(code)))m.dead=true;
  srSetBusy(m,false);
  if(definite){if(error)error.textContent=srFail(r.status,code);return;}
  if(error)error.textContent=(r.status===0?'通信に失敗しました。':'サーバーの応答を確認できませんでした。')+'申請が届いたかどうかを確認できません。もう一度「申請する」を押すと同じ操作として再送し、申請済みか確認します。キャンセルする場合は、先に申請の状況を確認してください。';}
 function closeSelfRelease(){const m=selfRelease;selfRelease=null;const d=document.querySelector('#dialog');
  if(m&&d?.dataset.selfRelease==='true'){document.querySelector('#modal-submit').disabled=false;document.querySelector('#cancel').disabled=false;document.querySelector('#modal-form')?.removeAttribute('aria-busy');document.querySelector('#cancel').onclick=null;document.querySelector('#self-release [data-self-release]')?.focus();}}
 // ---- 本人による登録の取り消しの許可設定は、イベント概要の編集（「概要を編集」の「本人による登録の取り消し」）へ移した（保存は概要と同じ「変更を保存」）。
 // 登録欄には、担当管理者向けの「取り消しの申請」欄（#self-release-requests）の入れ物だけを置く。
 function ssBlock(v,esc){if(!en||en.editing||v.canManage!==true)return '';return '<div id="self-release-requests" aria-live="polite"></div>';}

 // 申請の一覧（メモリだけ）。参加者は自分の確認待ち、担当管理者・全体管理者はそのイベントの確認待ちすべて（理由・表示名・曲名・パート名つき）。再描画のたびに取り直さず、操作後（申請・取り下げ・判断）だけ取り直す。
 const srState={eventId:null,list:null,loading:false,busy:false};
 function srLoad(options,v){if(!en||srState.loading||srState.eventId===v.id||v.selfReleaseAllowed!==true&&v.canManage!==true)return;
  srState.loading=true;const id=v.id;
  fetch('/api/ui/events/'+encodeURIComponent(id)+'/my-release-requests',{cache:'no-store',credentials:'same-origin'}).then(async r=>({status:r.status,body:r.status===200?await r.json().catch(()=>null):null})).then(r=>{srState.loading=false;if(!en)return;const b=r.body,ok=r.status===200&&b&&Array.isArray(b.requests)&&b.requests.length<=500&&b.requests.every(x=>x&&typeof x.id==='string'&&typeof x.target==='string');
   srState.eventId=ok?id:null;srState.list=ok?b.requests:null;if(ok)srRender(options,v);}).catch(()=>{srState.loading=false;});}
 function srRender(options,v){if(!en||srState.eventId!==v.id||!srState.list)return;const app=options.app,list=srState.list;
  const mine=new Map(list.filter(x=>x.mine===true||!('reason' in x)).map(x=>[x.target,x]));
  for(const li of app.querySelectorAll('#self-release tbody tr')){const b=li.querySelector('[data-self-release]');if(!b)continue;const t=b.dataset.selfRelease==='slot'?b.dataset.selfSlot:'spectator',q=mine.get(t);if(!q)continue;
   const note=document.createElement('span');note.className='tiny muted';note.textContent='取り消しを申請中（承認待ち）';const c=document.createElement('button');c.type='button';c.className='compact';c.textContent='申請を取り下げ';c.setAttribute('aria-label',(b.getAttribute('aria-label')||'')+'（申請を取り下げ）');c.onclick=()=>srAct(options,v,q.id,'cancel',null);b.replaceWith(note,' ',c);}
  const box=app.querySelector('#self-release-requests');if(!box||v.canManage!==true)return;const rows=list.filter(x=>typeof x.reason==='string');
  const h=document.createElement('h4');h.textContent='取り消しの申請';box.replaceChildren(h);
  if(!rows.length){const p=document.createElement('p');p.className='tiny muted';p.textContent='確認待ちの申請はありません。';box.append(p);return;}
  const tbl=document.createElement('table'),tb=document.createElement('tbody');tbl.className='self-release-requests-table';const th=document.createElement('thead'),hr=document.createElement('tr');for(const t of['申請者','取り消す登録','理由','判断']){const c=document.createElement('th');c.scope='col';c.textContent=t;hr.append(c);}th.append(hr);tbl.append(th);
  for(const x of rows){const tr=document.createElement('tr'),c1=document.createElement('td'),c2=document.createElement('td'),c3=document.createElement('td'),c4=document.createElement('td');
   c1.textContent=(x.displayName||'（名前なし）')+' さん';c2.textContent=(x.target==='spectator'?'観覧のみの申込み':(x.songTitle||'')+' / '+(x.partName||'')+'の登録')+'の取り消しを申請';c3.className='tiny';c3.style.whiteSpace='pre-wrap';c3.textContent='理由：'+x.reason;
   const ok=document.createElement('button'),ng=document.createElement('button');ok.type=ng.type='button';ok.className='compact primary';ng.className='compact';ok.textContent='承認して取り消す';ng.textContent='却下';
   ok.onclick=()=>srAct(options,v,x.id,'decision',true);ng.onclick=()=>srAct(options,v,x.id,'decision',false);
    if(x.mine===true&&x.selfApprovable===true){const n=document.createElement('span');n.className='tiny muted';n.dataset.selfDecision='sole';n.textContent='ほかに承認できる管理者がいないため、自分で承認できます（履歴に「自己承認」と残ります）。却下はできません。';ok.textContent='自己承認して取り消す';c4.append(n,' ',ok);}else if(x.mine===true){const n=document.createElement('span');n.className='tiny muted';n.dataset.selfDecision='blocked';n.textContent='自分の申請は、承認も却下もできません。ほかの管理者に判断を依頼してください。';c4.append(n);}else c4.append(ok,' ',ng);tr.append(c1,c2,c3,c4);tb.append(tr);}
  tbl.append(tb);box.append(tbl);}
 async function srAct(options,v,id,kind,approve){if(srState.busy)return;srState.busy=true;
  let r;try{r=await overviewSend(v.id,kind==='cancel'?'{}':JSON.stringify({approve}),'my-release-requests/'+encodeURIComponent(id)+'/'+kind,{});}catch{r={status:0};}
  srState.busy=false;srState.eventId=null;
  if(r.status===200){toast(kind==='cancel'?'取り消しの申請を取り下げました':approve?'承認しました（登録を取り消しました）':'却下しました');options.overviewSaved?.();return;}
  if(r.status===409&&r.body&&r.body.code==='selfDecision'){toast('自分の申請は、承認も却下もできません。ほかの管理者に判断を依頼してください');options.overviewSaved?.();return;}
  if(r.status===409){toast('この申請は既に判断または取り下げられています。画面を更新します');options.overviewSaved?.();return;}
  toast(r.status===401?'ログインし直してください':r.status===429?'操作が多すぎます。しばらく待ってからもう一度お試しください':'操作できませんでした。時間をおいて再度お試しください');}

 // 管理者の概要入力。保存・画像処理・入力中のHTMLプレビューは未接続。
 let overviewScope=null,overviewTip=null,overviewEpoch=0;
 // 概要の下書き（メモリだけ。端末ストレージへは保存しない）。base＝最後に「下書きに反映」した時点の編集用DTO（版を含む）、edits＝DTOの項目名→変更後の値（未編集の項目は持たない）。
 let overviewDraft=null,overviewBase=null,overviewNote=null;const overviewSave={busy:false,unknown:false};
 // ヘッダー画像の下書き（メモリだけ）。{scope,eventId,kind:'put'|'delete',blob,url,hadHeader}。選ぶ・削除するは下書きにとどめ、サーバーへ送るのは「変更を保存」のときだけ。
 let hdDraft=null;const hdSave={unknown:false};
 const hdDirty=()=>!!hdDraft&&hdDraft.scope===overviewScope&&(hdDraft.kind==='put'||hdDraft.hadHeader);
 function hdReset(){hdDraft=null;hdSave.unknown=false;}
 // フェーズ設定の状態（WP10 PR②）。phase＝編集用取得の値（base）と下書き（work）。phaseSave＝保存の再送用（結果不明のとき同じoperationId・同じ内容で確認する）。
 let phase=null,phaseOptions=null,phaseModal=null,phaseEpoch=0;const phaseSave={unknown:false,op:null,sig:null};
 function overviewReset(){hdReset();overviewDraft=null;overviewBase=null;overviewNote=null;overviewSave.unknown=false;phaseReset();ttReset();qsReset();rlReset();adReset();if(au)au.at=0;}
 function resetOverview(){overviewScope=null;adLost=null;overviewReset();closeOverview();}
 function closeOverview(){overviewEpoch++;overviewBase=null;overviewTip?.remove();overviewTip=null;if(document.querySelector('#dialog')?.dataset.overviewEditor==='true'){document.querySelector('#modal-submit').disabled=false;document.querySelector('#overview')?.focus();}}
 window.addEventListener('hashchange',resetOverview);window.addEventListener('pagehide',resetOverview);

 // ---- 概要の下書きと保存（WP09 PR②）。採用mockの編集bar・概要モーダルのDOMだけを使い、保存は製品APIだけ（mockの端末内保存は使わない）。
 // 保存するのは概要と配色（イベント層）だけで、フェーズ・パート・タイムテーブル・設問・担当管理者・ヘッダー画像は別の区画で扱い、ここでは保存しない。
 const overviewLocal=value=>{if(value===null)return '';const n=new Date(Date.parse(value)+9*3600000);return n.toISOString().slice(0,16).replace('T',' ').replaceAll('-','/');};
 const overviewFixed={title:'イベント名は1〜200文字で入力してください（改行・制御文字は使えません）。',scheduledDate:'開始日時は yyyy/MM/dd HH:mm の形式で、2000〜2100年の存在する日時（Asia/Tokyo）を入力してください。',
  opensAt:'開場日時は、開始日時以前の存在する日時（yyyy/MM/dd HH:mm・Asia/Tokyo）を入力するか、空欄にしてください。',location:'場所は200文字以内で入力してください（制御文字は使えません）。',
  locationUrl:'場所URLは、空欄か、ユーザー情報・空白を含まない http(s) のURL（2048文字以内）を入力してください。',icon:'イベントアイコンは20文字以内で入力してください（制御文字は使えません）。',
  capacity:'参加人数上限は、現在の参加人数以上の整数（100万以下）を入力するか、空欄にしてください。',descriptionFormat:'入力形式を選択してください。',
  description:'概要は10万文字以内で入力してください（改行・タブ以外の制御文字は使えません）。',announcementMessage:'お知らせは2000文字以内で入力してください（改行・タブ以外の制御文字は使えません）。',
  themeId:'配色を選び直してください。',mode:'明るさを選び直してください。',waitlistDeadline:'キャンセル待ちの期限は、存在する日時（yyyy/MM/dd HH:mm・Asia/Tokyo）を入力するか、空欄（開催の7日前の終日まで）にしてください。',waitlistEnabled:'キャンセル待ちの受け入れを選び直してください。',body:'入力内容を確認してください。'};
 const overviewServerFixed={...overviewFixed,scheduledDate:overviewFixed.scheduledDate.replace('を入力してください。','を入力してください（予定終了時刻が設定されている場合は、それより後にはできません）。'),
  capacity:overviewFixed.capacity,scheduledDatePublished:'一度公開したイベントは、開催日時を変えて非表示に戻すことはできません。',capacityWaitlist:'キャンセル待ちの人がいる間は、参加人数の上限を減らせません。先に参加状況を更新してください。',waitlistExists:'キャンセル待ちの人がいる間は、受け入れを止められません。先に参加状況を更新してください。',themeId:'選択した配色は現在使用できません。「概要を編集」を開き直して選び直してください。',expectedVersion:'入力内容を確認してください。',expectedThemeVersion:'入力内容を確認してください。'};
 // 下書きの内容を重ねた編集用DTO（モーダルの表示用）。版などの保存用の値は常に base（最後に確認した最新）から取る。
 function overviewShown(v){return overviewDraft&&overviewDraft.scope===overviewScope?{...v,...overviewDraft.edits}:v;}
 // 「下書きに反映」：入力を検査して下書き（メモリ）へ。日時・原文は、利用者が触れていない欄は保存済みの値をそのまま送り返す（秒・ミリ秒・CRLFを失わない）。
 function overviewValues(base){
  const f=name=>document.querySelector('#dialog-body [name="'+name+'"]').value,control=/[\u0000-\u001f\u007f]/,text=(raw,min,max,code)=>{const t=raw.trim();if(t.length<min||t.length>max||control.test(t))throw Error(overviewFixed[code]);return t;};
  const instant=(name,original,code)=>{const t=f(name).trim();if(t===overviewLocal(original))return original;const r=t===''?null:createInstant(t);if(!r)throw Error(overviewFixed[code]);return r.iso;};
  const title=text(f('Title'),1,200,'title'),scheduledDate=instant('ScheduledDate',base.scheduledDate,'scheduledDate'),opensAt=f('OpensAt').trim()===''?null:instant('OpensAt',base.opensAt,'opensAt');
  if(f('ScheduledDate').trim()==='')throw Error(overviewFixed.scheduledDate);if(opensAt!==null&&Date.parse(opensAt)>Date.parse(scheduledDate))throw Error(overviewFixed.opensAt);
  const location=text(f('Location'),0,200,'location'),icon=text(f('EventIcon'),0,20,'icon');
  const url=f('LocationUrl').trim();let locationUrl='';
  if(url!==''){let u;try{u=new URL(url);}catch{throw Error(overviewFixed.locationUrl);}if(url.length>2048||/[\s\u0000-\u001f\u007f\\]/.test(url)||!['http:','https:'].includes(u.protocol)||!u.hostname||u.username||u.password)throw Error(overviewFixed.locationUrl);locationUrl=url;}
  const cap=f('Capacity').trim();let capacity=null;if(cap!==''){capacity=Number(cap);if(!/^\d{1,7}$/.test(cap)||capacity>1000000||capacity<base.participantCount)throw Error(overviewFixed.capacity);}
  const waitlistDeadline=f('WaitlistDeadline').trim()===''?null:instant('WaitlistDeadline',base.waitlistDeadline,'waitlistDeadline');
  const format=f('DescriptionFormat');if(!['text','markdown','html'].includes(format))throw Error(overviewFixed.descriptionFormat);
  const body=(name,original,max,code)=>{const raw=f(name);if(raw===original.replace(/\r\n?/g,'\n'))return original;if(raw.length>max||/[\u0000-\u0008\u000b\u000c\u000e-\u001f\u007f]/.test(raw))throw Error(overviewFixed[code]);return raw;};
  const description=body('Description',base.description,100000,'description'),announcementMessage=body('AnnouncementMessage',base.announcementMessage,2000,'announcementMessage');
  const color=f('EventColor')===''?null:f('EventColor'),mode=f('EventMode')===''?null:f('EventMode');
  if(color!==null&&!base.choices.some(c=>c.id===color))throw Error(overviewFixed.themeId);if(mode!==null&&!['system','light','dark'].includes(mode))throw Error(overviewFixed.mode);
  return{title,scheduledDate,opensAt,location,locationUrl,icon,capacity,descriptionFormat:format,description,announcementMessage,color,mode,selfReleaseAllowed:f('SelfReleaseAllowed')==='true',waitlistEnabled:f('WaitlistEnabled')==='true',waitlistDeadline};}
 function overviewApply({close}){
  if(!overviewBase||!overviewScope||overviewSave.busy)return;const error=document.querySelector('#modal-error');if(error)error.textContent='';
  let values;try{values=overviewValues(overviewBase);}catch(e){if(error)error.textContent=e.message;return;}
  // 最新の取得値と違う項目だけを下書きの差分にする。差分が無ければ下書きは持たない。
  const edits={};for(const k of Object.keys(values))if(values[k]!==overviewBase[k])edits[k]=values[k];
  overviewDraft=Object.keys(edits).length?{scope:overviewScope,base:overviewBase,edits}:null;overviewNote=null;overviewSave.unknown=false;close();overviewPaint();}
 const overviewIdle='「変更を保存」は概要・配色・フェーズ・タイムテーブル・設問・登録の解除・担当管理者を保存します（概要→フェーズ→タイムテーブル→設問→登録の解除→担当管理者の順に別の通信で送ります）。監査ログは「監査」タブで閲覧できます（変更内容の記録は一部のみ接続）。ヘッダー画像は概要の編集画面で選ぶ・削除すると下書きになり、「変更を保存」で確定します（概要の後、担当管理者の前に送ります）。';
 function overviewPaint(){
  const label=document.querySelector('#dirty-label'),commit=document.querySelector('#commit-edit'),cancel=document.querySelector('#cancel-edit'),status=document.querySelector('#edit-status'),entry=document.querySelector('#overview');
  if(!label||!commit)return;const ov=!!overviewDraft&&overviewDraft.scope===overviewScope,ph=phaseDirty(),tm=ttDirty(),qd=qsDirty(),rd=rlDirty(),ad2=adDirty(),hd=hdDirty(),busy=overviewSave.busy,unknown=overviewSave.unknown||hdSave.unknown||phaseSave.unknown||ttSave.unknown||qsSave.unknown||rlSave.unknown||adSave.unknown,names=[ov&&'概要',hd&&'ヘッダー画像',ph&&'フェーズ',tm&&'タイムテーブル',qd&&'設問',rd&&'登録の解除',ad2&&'担当管理者'].filter(Boolean);
  label.textContent=busy?'保存しています':names.length?(names.length===2?names.join('と'):names.join('・'))+'に未保存の変更があります':'変更はありません';
  commit.disabled=!names.length||busy;commit.textContent=unknown?'保存結果を確認する':'変更を保存';if(cancel)cancel.disabled=busy;if(entry)entry.disabled=busy;
  for(const c of document.querySelectorAll('#phase-settings button,#phase-settings input,[data-delete-comment]'))c.disabled=busy;
  if(busy)for(const c of document.querySelectorAll('#timetable-section button,#timetable-section input,#question-section button,#question-section input,#spectator-management button,#release-panel button,.cell.occupied[data-slot],#admin-section button,#admin-section input'))c.disabled=true;
  if(status){status.textContent=overviewNote?overviewNote.text:overviewIdle;status.setAttribute('role',overviewNote?.error?'alert':'status');}
  imSync();}
 function overviewBody(d){const b=d.base,pick=k=>k in d.edits?d.edits[k]:b[k];
  return JSON.stringify({expectedVersion:b.version,expectedThemeVersion:b.themeVersion,title:pick('title'),scheduledDate:pick('scheduledDate'),opensAt:pick('opensAt'),location:pick('location'),locationUrl:pick('locationUrl'),icon:pick('icon'),
   capacity:pick('capacity'),descriptionFormat:pick('descriptionFormat'),description:pick('description'),announcementMessage:pick('announcementMessage'),themeId:pick('color'),mode:pick('mode'),selfReleaseAllowed:pick('selfReleaseAllowed'),waitlistEnabled:pick('waitlistEnabled'),waitlistDeadline:pick('waitlistDeadline')});}
 async function overviewSend(id,body,path='overview',cache={}){let token=cache.token;if(!token){const r=await fetch('/api/auth/csrf',{cache:'no-store',credentials:'same-origin'});if(r.status===401)return{status:401};if(!r.ok)return{status:0};const j=await r.json();if(typeof j?.token!=='string')return{status:0};token=cache.token=j.token;}
  const response=await fetch('/api/ui/events/'+encodeURIComponent(id)+'/'+path,{method:'POST',cache:'no-store',credentials:'same-origin',headers:{'Content-Type':'application/json','X-CSRF-TOKEN':token},body});
  let parsed=null;try{const t=await response.text();parsed=t.length<=1048576?JSON.parse(t):null;}catch{parsed=null;}return{status:response.status,body:parsed};}
 const overviewSavedKeys='announcementMessage,capacity,description,descriptionFormat,icon,location,locationUrl,mode,opensAt,scheduledDate,selfReleaseAllowed,themeId,themeVersion,title,version,waitlistDeadline,waitlistEnabled';
 // 「変更を保存」：二重送信を防ぎ、送信中は閉じても中断しない。概要（変更があれば）を先に、次にフェーズ（変更があれば）を送る。
 // 片方だけ成功したときは「概要は保存済み／フェーズは未保存」のように明示する。結果不明のときは成功と断定せず、同じ内容（フェーズは同じoperationId）を再送して確認する。
 async function overviewStep(d,cache){let result;try{result=await overviewSend(d.base.eventId,overviewBody(d),'overview',cache);}catch{result={status:0};}
  if(overviewDraft!==d)return{aborted:true}; // 送信中に破棄された（失効・移動）。結果は表示しない。
  const {status,body}=result;
  if(status===200&&body&&Object.keys(body).sort().join(',')===overviewSavedKeys&&Number.isSafeInteger(body.version)&&Number.isSafeInteger(body.themeVersion)&&body.version>d.base.version&&typeof body.title==='string'){overviewDraft=null;overviewBase=null;if(tt&&tt.status==='ready')tt.startOv={scheduledDate:body.scheduledDate,opensAt:body.opensAt};return{ok:true};}
  if(status===401)return{unauthorized:true};
  if(status===400)return{text:(overviewServerFixed[body?.code]||overviewServerFixed.body)+' 下書きは保持しています。「概要を編集」から修正して「下書きに反映」してください。'};
  if(status===403)return{text:'この操作はこのログイン状態では使用できません。下書きは保持しています。'};
  if(status===404)return{text:'イベントがないか、概要を編集する権限がなくなりました。下書きは保持しています。イベント一覧で確認してください。'};
  if(status===409&&body?.code==='progressStarted')return{text:'当日進行が始まっているため、開始日時・開場日時は変更できません。この2つを元に戻すと、他の項目は保存できます。下書きは保持しています。'};
  if(status===409&&body&&typeof body.currentVersion==='number')return{text:'概要または配色が他の操作で更新されています。下書きは保持しています（自動では上書きしません）。「概要を編集」を開き直すと最新の内容に下書きを重ねて表示するので、確認して「下書きに反映」し、もう一度保存してください。'};
  if(status===422)return{text:'保存済みのイベントを確認できないため保存できません。管理者へ確認してください。下書きは保持しています。'};
  if(status===429)return{text:'操作が多すぎます。しばらく待ってからもう一度お試しください。下書きは保持しています。'};
  // 通信失敗・5xx・不正な成功応答＝結果不明。保存済みの可能性があるため成功と断定せず、同じ内容で確認する。
  return{unknown:true,text:'保存できたかどうかを確認できませんでした。保存済みの可能性があります。「保存結果を確認する」を押すと同じ内容で再送して確認します（保存済みなら二重には保存されません）。下書きは保持しています。'};}
 // ヘッダー画像の確定（PUT／DELETE）。どちらも同じ内容の再送で結果が変わらない（保存済みなら変更なし）。失敗しても画像の下書きは保持する。
 async function hdStep(h){let r;try{r=await headerRequest(h.eventId,h.kind==='put'?'PUT':'DELETE',h.kind==='put'?h.blob:undefined);}catch{r={status:0};}
  if(hdDraft!==h)return{aborted:true};
  if(r.status===200&&r.body&&r.body.hasHeader===(h.kind==='put')){hdDraft=null;return{ok:true};}
  if(r.status===401)return{unauthorized:true};
  if(r.status===0||r.status>=500||r.status===200)return{unknown:true,text:'ヘッダー画像を保存できたかどうかを確認できませんでした。「保存結果を確認する」を押すと同じ内容で再送して確認します（保存済みなら二重には保存されません）。画像の下書きは保持しています。'};
  return{text:headerFail(r)+' 画像の下書きは保持しています。'};}
 async function overviewCommit(options){
  if(overviewSave.busy)return;
  const d=overviewDraft&&overviewDraft.scope===overviewScope?overviewDraft:null,p=phaseDirty()?phase:null,t=ttDirty()?tt:null,q=qsDirty()?qs:null,r=rlDirty()?rl:null,a=adDirty()?ad:null,h=hdDirty()?hdDraft:null;if(!d&&!p&&!t&&!q&&!r&&!a&&!h)return;
  if(t){const problem=ttPreflight();if(problem){overviewNote={text:problem,error:true};overviewPaint();return;}
   // 終了予定を超えるときは警告して確認を取る（保存は止めない）。結果不明の確認（同じ内容の再送）では聞き直さない。
   const shown=ttShown(),over=shown?shown.overrunSeconds:0;
   if(over>0&&!ttSave.unknown&&!window.confirm('終了予定を'+duration(over,'colon')+'超過します。このまま保存しますか？')){overviewNote={text:'保存を中止しました（終了予定の超過を確認しませんでした）。下書きは保持しています。',error:false};overviewPaint();return;}}
  overviewSave.busy=true;overviewNote=null;overviewPaint();
  const repaint=()=>{if(phase?.status==='ready')phasePaint();if(tt?.status==='ready')ttPaint();if(qs?.status==='ready')qsPaint();rlPaint();if(ad?.status==='ready')adPaint();overviewPaint();};
  const end=(text,error)=>{overviewSave.busy=false;overviewNote={text,error};repaint();};
  // 送信の順序：概要（変更があれば）→フェーズ→タイムテーブル（自動判定から手動へ切り替えつつ開催日時も変えるときだけ、フェーズを先）。例外（開始を終了予定より後ろへ動かすとき）だけタイムテーブルを先に送る。CSRFトークンは1回の保存の中で使い回す。
  const all={'概要':d&&{run:c=>overviewStep(d,c),mark:r=>{overviewSave.unknown=!!r.unknown;}},'フェーズ':p&&{run:c=>phaseStep(p,c),mark:r=>{phaseSave.unknown=!!r.unknown;}},'タイムテーブル':t&&{run:c=>ttStep(t,c),mark:r=>{ttSave.unknown=!!r.unknown;}},'設問':q&&{run:c=>qsStep(q,c),mark:r=>{qsSave.unknown=!!r.unknown;}},'登録の解除':r&&{run:c=>rlStep(r,c),mark:x=>{rlSave.unknown=!!x.unknown;}},'ヘッダー画像':h&&{run:()=>hdStep(h),mark:r=>{hdSave.unknown=!!r.unknown;}},'担当管理者':a&&{run:c=>adStep(a,c),mark:r=>{adSave.unknown=!!r.unknown;}}};
  const order=[...(ttFirst(d,t)?(phaseFirst(d,p)?['タイムテーブル','フェーズ','概要']:['タイムテーブル','概要','フェーズ']):phaseFirst(d,p)?['フェーズ','概要','タイムテーブル']:['概要','フェーズ','タイムテーブル']),'設問','登録の解除','ヘッダー画像','担当管理者'].filter(n=>all[n]),saved=[],cache={};let lost=false; // 設問→登録の解除→担当管理者は常に最後（例外規則でタイムテーブルを先に送るときも。自己解除で権限を失う前に他を保存する）
  for(let i=0;i<order.length;i++){const name=order[i],r=await all[name].run(cache);
   if(r.aborted){overviewSave.busy=false;if(saved.length)options.overviewSaved?.();return;} // 送信中に破棄された（失効・移動）。結果は表示しない。
   if(r.unauthorized){overviewSave.busy=false;options.unauthorized?.();return;}
   all[name].mark(r);
   if(!r.ok){const rest=order.slice(i+1);end((saved.length?saved.join('・')+'は保存済みです。':'')+name+'は未保存です。'+(rest.length?rest.join('・')+'は送信していません（未保存です）。':'')+r.text,true);if(saved.length)options.overviewSaved?.();return;}
   saved.push(name);if(name==='担当管理者'&&r.canManage===false)lost=true;}
  if(lost){adLockout(options,saved);return;}
  end((all['概要']?'概要を保存しました（配色を含む）。':'')+(all['フェーズ']?'フェーズを保存しました。':'')+(all['タイムテーブル']?'タイムテーブルを保存しました。':'')+(all['設問']?'設問を保存しました。':'')+(all['登録の解除']?rlDone():'')+(all['ヘッダー画像']?(h.kind==='put'?'ヘッダー画像を保存しました。':'ヘッダー画像を削除しました。'):'')+(all['担当管理者']?'担当管理者を保存しました。':''),false);
  options.overviewSaved?.();
  if(p)phaseFetch(p,{keep:true,quiet:true}); // 保存後の最新を再取得（バッジ・一覧の表示は詳細の再取得で更新される）
  if(q)qsFetch(q,{keep:true,quiet:true});
  if(r&&tt&&tt.status==='ready')ttFetch(tt,{keep:true,quiet:true}); // 解除で登録済みの枠が空いた。編集用タイムテーブルの登録済み表示も取り直す
  if(a)adFetch(a,{keep:true,quiet:true});
  if(au&&au.status==='ready')auFetch(au,{keep:true}); // 監査ログは読取専用。保存で増えた行を取り直す（失敗しても表示中の行を残す）
 }
 // ---- フェーズ設定（WP10 PR②）。採用mockのフェーズ設定区画（有効ラジオ・カスタム作成／編集モーダル）の最終DOMだけを使い、保存は製品API（GET/POST .../phases）だけ。
 // 操作はすべてメモリ上の下書きで、確定は編集barの「変更を保存」（概要を先に、次にフェーズ）。mockの「日時で再評価」はデモ時計の機能なので、製品では「自動判定に戻す」（保存後にサーバー時刻で判定）へ置き換える。
 // 並べ替えはmockに無いので作らない。名前・フェーズ名は常に文字として表示する（HTMLとして実行しない）。端末ストレージは使わない。
 const phaseFixed={name:'フェーズ名は1〜100文字で入力してください（改行・制御文字は使えません）。',maxPicks:'最大登録数は -1（無制限）または0〜999の整数で入力してください。',
  activateAt:'有効化日時は yyyy/MM/dd HH:mm の形式で、2000〜2100年の存在する日時（Asia/Tokyo）を入力するか、空欄にしてください。',
  deactivateAt:'無効化日時は yyyy/MM/dd HH:mm の形式で、2000〜2100年の存在する日時（Asia/Tokyo）を入力するか、空欄にしてください。',
  period:'無効化日時は有効化日時より後にしてください。',count:'カスタムフェーズは合計50件までです。'};
 const phaseServerFixed={customName:phaseFixed.name,customMaxPicks:phaseFixed.maxPicks,customActivateAt:phaseFixed.activateAt,customDeactivateAt:phaseFixed.deactivateAt,customPeriod:phaseFixed.period,
  custom:'カスタムフェーズの一覧を確認してください（合計50件まで）。',customId:'カスタムフェーズの指定を確認してください。',customKey:'カスタムフェーズの指定を確認してください。',
  deleted:'削除するフェーズを確認してください（固定フェーズ・削除済みのフェーズは削除できません）。',activePhaseId:'有効にするフェーズを選び直してください。',activePhaseKey:'有効にするフェーズを選び直してください。',
  mode:'入力内容を確認してください。',operationId:'入力内容を確認してください。',expectedVersion:'入力内容を確認してください。',body:'入力内容を確認してください。'};
 const phaseRef=c=>c.id?'id:'+c.id:'key:'+c.key;
 const phaseKeys='activeId,canUnpublish,effectiveId,mode,phaseVersion,phases,viewAfterRecruitment',phaseItemKeys='activateAt,deactivateAt,id,kind,maxPicks,name,sortOrder';
 // 編集用取得（GET .../phases/editor）と保存の成功応答は同じ形。余分・不足・型違いは受けない。
 function phaseValid(v){if(!v||typeof v!=='object'||Object.keys(v).sort().join(',')!==phaseKeys||typeof v.canUnpublish!=='boolean'||typeof v.viewAfterRecruitment!=='boolean'||!Array.isArray(v.phases)||v.phases.length>200||!['auto','manual'].includes(v.mode)||typeof v.phaseVersion!=='string'||!/^[0-9a-f]{64}$/.test(v.phaseVersion))return false;
  const ids=new Set();for(const p of v.phases){if(!p||Object.keys(p).sort().join(',')!==phaseItemKeys||typeof p.id!=='string'||!p.id||p.id.length>128||ids.has(p.id)||!['Hidden','View','Custom'].includes(p.kind)||typeof p.name!=='string'||p.name.length>4096||!Number.isSafeInteger(p.maxPicks)||!Number.isSafeInteger(p.sortOrder)||![p.activateAt,p.deactivateAt].every(t=>t===null||typeof t==='string'&&Number.isFinite(Date.parse(t))))return false;ids.add(p.id);}
  return ids.has(v.effectiveId)&&(v.mode==='manual'?ids.has(v.activeId):v.activeId===null)&&v.phases.filter(p=>p.kind==='Hidden').length===1&&v.phases.filter(p=>p.kind==='View').length===1;}
 // 下書き（work）＝削除しない既存カスタム全件＋新規（key）の完全な一覧、削除する既存カスタムのID、手動／自動、手動なら有効にする行（id:既存／key:新規）。
 function phaseFromBase(b){return{mode:b.mode,active:b.mode==='manual'?{type:'id',value:b.activeId}:null,custom:b.phases.filter(p=>p.kind==='Custom').map(p=>({id:p.id,name:p.name,maxPicks:p.maxPicks,activateAt:p.activateAt,deactivateAt:p.deactivateAt})),deleted:[],view:b.viewAfterRecruitment};}
 const phaseNorm=w=>JSON.stringify({v:w.view,m:w.mode,a:w.active?w.active.type+':'+w.active.value:null,c:w.custom.map(c=>[c.id||null,c.key||null,c.name,c.maxPicks,c.activateAt,c.deactivateAt]),d:[...w.deleted].sort()});
 const phaseDirty=()=>!!phase&&phase.status==='ready'&&phaseNorm(phase.work)!==phaseNorm(phaseFromBase(phase.base));
 // 有効（ラジオ）の行。手動なら選んだ行。自動で下書きが無ければ現在の判定結果。自動の下書き中は「保存後にサーバー時刻で判定」でどれも選ばない。
 // 公開済み（保存済みの有効フェーズが非表示でない）か。公開済みは非表示へ戻せない（戻せるのは全体管理者の「公開を取り消す」だけ）。
 function phasePublished(s){const e=s.base.phases.find(p=>p.id===s.base.effectiveId);return !!e&&e.kind!=='Hidden';}
 function phaseActive(s){const w=s.work;if(w.mode==='manual'&&w.active)return w.active.type+':'+w.active.value;return w.mode==='auto'&&s.base.mode==='auto'&&phaseNorm(w)===phaseNorm(phaseFromBase(s.base))?'id:'+s.base.effectiveId:null;}
 function phaseReset(){if(phase)phase.controller?.abort();phase=null;phaseModal=null;phaseEpoch++;phaseSave.unknown=false;phaseSave.op=null;phaseSave.sig=null;
  const d=document.querySelector('#dialog');if(d?.open&&d.dataset.phaseEditor==='true')d.close();}
 // 取得し直した最新（nb）へ、旧下書きの変更だけを重ねる（編集した既存・新規・削除・手動／自動の選択）。存在しない対象は落とす。
 function phaseRebase(ob,ow,nb){const w=phaseFromBase(nb),o=phaseFromBase(ob),sig=c=>JSON.stringify([c.name,c.maxPicks,c.activateAt,c.deactivateAt]),ref=x=>x.mode+'|'+(x.active?x.active.type+':'+x.active.value:'');
  for(const c of ow.custom){if(!c.id){w.custom.push({...c});continue;}const before=o.custom.find(x=>x.id===c.id),target=w.custom.find(x=>x.id===c.id);
   if(!target&&before&&sig(before)!==sig(c))(w.lostEdits||(w.lostEdits=[])).push(c.name||before.name); // ほかの人が削除したフェーズへの編集は、削除を優先して反映しない（名前を知らせる）
   if(target&&before&&sig(before)!==sig(c))for(const k of ['name','maxPicks','activateAt','deactivateAt'])if(before[k]!==c[k])target[k]=c[k];} // 自分が変えた項目だけ重ねる
  for(const id of ow.deleted){const i=w.custom.findIndex(x=>x.id===id);if(i>=0){w.custom.splice(i,1);w.deleted.push(id);}}
  if(ref(o)!==ref(ow)){if(ow.mode==='auto'){w.mode='auto';w.active=null;}else{const a=ow.active,exists=a&&(a.type==='key'?w.custom.some(x=>x.key===a.value):nb.phases.some(p=>p.id===a.value)&&!w.deleted.includes(a.value));if(exists){w.mode='manual';w.active=a;}else(w.lostEdits||(w.lostEdits=[])).push('有効フェーズの選択');}}
  if(o.view!==ow.view)w.view=ow.view;
  return w;}
 // 参加者表の回答（管理者のみ）。名前を押したときだけ、管理者用の回答一覧API（閲覧は監査に残る。10分内の再取得は増えない）を1回呼ぶ。メモリだけに持つ。
 async function rosterAnsFetch(id,repaint){const st={status:'loading',data:null};rosterAns.set(id,st);
  try{const r=await fetch('/api/ui/events/'+encodeURIComponent(id)+'/questions/answers',{cache:'no-store',credentials:'same-origin'});if(!r.ok)throw Error('x');const t=await r.text();if(t.length>4194304)throw Error('x');const j=JSON.parse(t);if(!ansValid(j))throw Error('x');st.status='ready';st.data=j;}
  catch{st.status='error';}
  repaint();}
 // 編集モードの設定（フェーズ・設問・担当管理者）は、イベント管理のタブへ置く。タイムテーブルの編集は、タイムテーブルのタブに残す。
 function manageMove(app){const host=app.querySelector('.manage-panel');if(!host)return;for(const id of['phase-settings','question-section','admin-section']){const n=app.querySelector('#'+id);if(n)host.append(n);}}
 function phaseMount(v,options){phaseOptions=options;const left=document.querySelector('.event-layout > div');if(!left)return;
  const section=document.createElement('section');section.className='panel';section.id='phase-settings';left.prepend(section);
  if(!phase||phase.scope!==overviewScope){const s=phase={scope:overviewScope,eventId:v.id,status:'loading',base:null,work:null,error:'',controller:null,conflict:false};phaseFetch(s);}else phasePaint();}
 async function phaseFetch(s,{keep=false,quiet=false}={}){
  s.controller?.abort();const c=s.controller=new AbortController(),live=()=>phase===s&&s.controller===c;
  if(!keep){s.status='loading';phasePaint();}
  try{const r=await fetch('/api/ui/events/'+encodeURIComponent(s.eventId)+'/phases/editor',{cache:'no-store',credentials:'same-origin',signal:c.signal});if(!live())return;
   if(r.status===401){phaseOptions?.unauthorized?.();return;}
   if(!r.ok){if(!keep){s.status='error';s.error=r.status===403||r.status===404?'フェーズ設定を表示できません。イベントがないか、管理権限がなくなった可能性があります。':'フェーズ設定を読み込めませんでした。';phasePaint();}else if(!quiet){overviewNote={text:'最新のフェーズ設定を取得できませんでした。下書きは保持しています。',error:true};overviewPaint();}return;}
   const text=await r.text();if(text.length>1048576)throw Error('phase');const v=JSON.parse(text);if(!live())return;if(!phaseValid(v))throw Error('phase');
   if(keep&&s.work){s.work=phaseRebase(s.base,s.work,v);s.base=v;s.conflict=false;const lost=s.work.lostEdits||[];delete s.work.lostEdits;if(!quiet)overviewNote={text:'最新のフェーズ設定を取得し、下書きを重ねました。'+(lost.length?'ほかの人が削除した対象への編集は反映していません：'+lost.slice(0,5).map(x=>'「'+x+'」').join('')+(lost.length>5?'ほか'+(lost.length-5)+'件':'')+'。必要なら選び直してください。':'')+'内容を確認してから保存してください。',error:!!lost.length};}else{s.base=v;s.work=phaseFromBase(v);}
   s.status='ready';phasePaint();
  }catch{if(!live())return;if(!keep){s.status='error';s.error='フェーズ設定を読み込めませんでした。';phasePaint();}else if(!quiet){overviewNote={text:'最新のフェーズ設定を取得できませんでした。下書きは保持しています。',error:true};overviewPaint();}}}
 function phaseInner(){const s=phase,esc=phaseOptions.esc;
  if(s.status==='loading')return '<h2>フェーズ設定</h2><p role="status">フェーズ設定を読み込んでいます。</p>';
  if(s.status==='error')return `<h2>フェーズ設定</h2><p role="alert">${esc(s.error)}</p><button type="button" id="phase-retry" class="compact">再読み込み</button>`;
  const lock=overviewSave.busy?' disabled':'',active=phaseActive(s),w=s.work,local=overviewLocal,picks=n=>n<0?'無制限':String(n),period=p=>`${esc(local(p.activateAt)||'指定なし')} → ${esc(local(p.deactivateAt)||'指定なし')}`;
  const note=w.mode==='manual'?'手動で有効フェーズを選んでいます。「自動判定に戻す」で、開始日時と有効期間による自動判定へ戻せます。':s.base.mode==='auto'&&active?'自動判定中です（サーバー時刻で、有効期間内のカスタム、なければ開始後は閲覧・開始前は非公開と判定します）。':'保存後にサーバー時刻で判定します。';
  const rows=[...s.base.phases.filter(p=>p.kind!=='Custom').map(p=>({ref:'id:'+p.id,fixed:true,...p})),...w.custom.map(c=>({ref:phaseRef(c),fixed:false,...c}))].map(p=>`<tr><td><input type="radio" name="active-phase-radio" value="${esc(p.ref)}"${p.ref===active?' checked':''}${lock}${p.kind==='Hidden'&&phasePublished(s)&&!s.base.canUnpublish&&p.ref!==active?' disabled data-published-lock="1"':''} aria-label="${esc(p.name)}を有効にする"></td><td>${p.fixed?esc(p.name):`<span class="preset-name-edit" tabindex="0" role="button" data-phase-name="${esc(p.ref)}">${esc(p.name)}</span>`}</td><td>${picks(p.maxPicks)}</td><td class="tiny">${period(p)}</td><td>${p.fixed?'<span class="muted tiny">既定・変更不可</span>':p.ref===active?'有効中':'カスタム'}</td></tr>`).join('');
  return `<h2>フェーズ設定</h2><div class="toolbar"><button type="button" id="new-phase" class="compact"${lock}>＋ カスタムフェーズ</button></div><p class="tiny muted" id="phase-note">${esc(note)} 変更は最後の保存で確定します。${phasePublished(s)?(s.base.canUnpublish?' 公開済みのイベントです。「非表示」を選んで保存すると、公開を取り消します（全体管理者だけの操作で、監査に記録します）。':' 公開済みのイベントは、非表示に戻せません。誤って公開した場合は全体管理者に依頼してください。'):''}</p><fieldset id="after-recruitment"><legend>募集の期間が終わったあと（開催日時まで）</legend><label class="inline"><input type="radio" name="after-recruitment" value="keep"${w.view?'':' checked'}${lock}> 直前のフェーズを維持する（既定）</label> <label class="inline"><input type="radio" name="after-recruitment" value="view"${w.view?' checked':''}${lock}> 閲覧のみに切り替える</label><p class="tiny muted">自動判定のとき、カスタムフェーズの期間がすべて終わったあと、開催日時になるまでの表示です。開催日時になると閲覧のみになります。</p></fieldset><div class="actions"><button type="button" id="evaluate-phases" class="compact"${lock}>自動判定に戻す</button>${s.conflict?`<button type="button" id="phase-reload" class="compact"${lock}>最新のフェーズ設定を取得して下書きを重ねる</button>`:''}</div><div class="table-wrap" style="margin-top:15px"><table><thead><tr><th>有効</th><th>フェーズ</th><th>最大登録数</th><th>有効期間</th><th>操作</th></tr></thead><tbody>${rows}</tbody></table></div>`;}
 function phasePaint(focus){const root=document.querySelector('#phase-settings');if(!root||!phase||!phaseOptions)return;root.innerHTML=phaseInner();phaseBind(root);overviewPaint();if(focus)focus(root)?.focus();}
 function phaseTouched(focus){phaseSave.unknown=false;overviewNote=null;phasePaint(focus);}
 function phaseBind(root){const s=phase;if(s.status==='error'){root.querySelector('#phase-retry').onclick=()=>phaseFetch(s);return;}if(s.status!=='ready')return;
  root.querySelector('#new-phase').onclick=()=>phaseOpen(null);
  root.querySelector('#evaluate-phases').onclick=()=>{if(overviewSave.busy)return;s.work.mode='auto';s.work.active=null;phaseTouched(r=>r.querySelector('#evaluate-phases'));};
  for(const r of root.querySelectorAll('input[name=after-recruitment]'))r.onchange=()=>{if(overviewSave.busy)return;s.work.view=r.value==='view';phaseTouched(x=>x.querySelector('input[name=after-recruitment]:checked'));};
  const reload=root.querySelector('#phase-reload');if(reload)reload.onclick=()=>{if(!overviewSave.busy)phaseFetch(s,{keep:true});};
  for(const radio of root.querySelectorAll('input[name=active-phase-radio]'))radio.onclick=()=>{if(overviewSave.busy)return;const i=radio.value.indexOf(':');s.work.mode='manual';s.work.active={type:radio.value.slice(0,i),value:radio.value.slice(i+1)};phaseTouched(r=>[...r.querySelectorAll('input[name=active-phase-radio]')].find(x=>x.value===radio.value));};
  for(const link of root.querySelectorAll('[data-phase-name]')){const open=()=>phaseOpen(link.dataset.phaseName);link.onclick=open;link.onkeydown=ev=>{if(['Enter',' '].includes(ev.key)){ev.preventDefault();open();}};}}
 function fieldHelp(root,live){for(const hint of root.querySelectorAll('.field-help')){if(hint.dataset.bound)continue;hint.dataset.bound='1';overviewCatalogue.then(c=>{if(!live()||!hint.isConnected)return;hint.querySelector('.help-text').textContent=[c[hint.dataset.helpKey],hint.dataset.extraText].filter(t=>typeof t==='string'&&t).join('\n');});
  const b=hint.querySelector('button');const hide=()=>{overviewTip?.remove();overviewTip=null;b.removeAttribute('aria-describedby');};const show=()=>{overviewTip?.remove();overviewTip=document.createElement('div');overviewTip.className='help-float';overviewTip.id='overview-field-help';overviewTip.setAttribute('role','tooltip');overviewTip.textContent=hint.querySelector('.help-text').textContent||hint.dataset.extraText||'';document.querySelector('#dialog').append(overviewTip);const r=b.getBoundingClientRect(),t=overviewTip.getBoundingClientRect();overviewTip.style.left=Math.max(8,Math.min(r.left,innerWidth-t.width-8))+'px';overviewTip.style.top=Math.max(8,Math.min(r.bottom+8,innerHeight-t.height-8))+'px';b.setAttribute('aria-describedby','overview-field-help');};
  b.onclick=e=>{e.preventDefault();show();};b.onfocus=show;b.onmouseenter=show;b.onblur=hide;b.onmouseleave=hide;}}
 // カスタムフェーズの作成・編集モーダル（採用mockの項目：フェーズ名・最大登録数・有効化日時・無効化日時）。「下書きに反映」はメモリ上の下書きにするだけで、保存はしない。
 function phaseOpen(ref){const s=phase,o=phaseOptions,dialog=document.querySelector('#dialog');if(!s||s.status!=='ready'||!o||overviewSave.busy||dialog.open)return;
  const c=ref?s.work.custom.find(x=>phaseRef(x)===ref):null;if(ref&&!c)return;const esc=o.esc,epoch=++phaseEpoch,local=overviewLocal;
  o.notice(c?'カスタムフェーズ編集':'カスタムフェーズ作成','');dialog.dataset.phaseEditor='true';phaseModal={epoch,ref,original:c?{...c}:null};
  document.querySelector('#modal-submit').textContent='下書きに反映';document.querySelector('#cancel').hidden=false;document.querySelector('#cancel').onclick=()=>dialog.close();
  const date=(name,value)=>`<input name="${name}" type="text" value="${esc(local(value))}" data-datetime="true" data-sem-picker="datetime" placeholder="yyyy/MM/dd HH:mm" pattern="[0-9]{4}/[0-9]{2}/[0-9]{2} [0-9]{2}:[0-9]{2}" maxlength="16" autocomplete="off">`;
  const protectedBy=!c?null:phaseActive(s)===ref?'active':c.id&&c.id===s.base.effectiveId?'saved':null;
  const body=document.querySelector('#dialog-body');body.innerHTML=createLabel('フェーズ名',true,'event.title','',`<input name="Name" required value="${esc(c?c.name:'')}">`)+createLabel('最大登録数',true,'phase.maxPicks','-1 は無制限',`<input name="MaxPicks" type="number" min="-1" step="1" required value="${c?c.maxPicks:2}">`)+createLabel('有効化日時',false,'phase.activate','',date('ActivateAt',c?c.activateAt:null))+createLabel('無効化日時',false,'phase.deactivate','',date('DeactivateAt',c?c.deactivateAt:null))+
   (c?`<div class="row-delete-area"><button type="button" id="delete-phase-in-modal" class="danger"${protectedBy?' disabled':''}>このフェーズを削除</button><p class="tiny muted">${protectedBy==='active'?'有効なフェーズは削除できません。先に別のフェーズを有効にしてください。':protectedBy==='saved'?'現在有効なフェーズは削除できません。先に別のフェーズを有効にして保存してから、あらためて削除してください。':'削除しても既存の参加登録は保持します。変更は最後の保存で確定します。'}</p></div>`:'');
  body.addEventListener('input',()=>{const e=document.querySelector('#modal-error');if(e)e.textContent='';});
  for(const field of body.querySelectorAll('[data-datetime]')){field.oninput=()=>field.setCustomValidity('');field.oninvalid=()=>field.setCustomValidity('yyyy/MM/dd HH:mm の形式で入力してください');}
  fieldHelp(body,()=>phaseModal&&phaseModal.epoch===epoch);
  const del=body.querySelector('#delete-phase-in-modal');if(del)del.onclick=()=>{if(del.disabled||!phase||phase!==s||overviewSave.busy)return;s.work.custom=s.work.custom.filter(x=>x!==c&&phaseRef(x)!==ref);if(c.id&&!s.work.deleted.includes(c.id))s.work.deleted.push(c.id);dialog.close();phaseTouched(r=>r.querySelector('#new-phase'));};
  body.querySelector('[name=Name]').focus();}
 // 「下書きに反映」：入力を検査し（項目別の固定文言。入力値はエコーしない）、問題なければ下書きへ。日時は、触れていない欄は元の値をそのまま持つ。
 function phaseApply({close}){const m=phaseModal,s=phase;if(!m||!s||s.status!=='ready'||overviewSave.busy)return;const error=document.querySelector('#modal-error');if(error)error.textContent='';
  const f=name=>document.querySelector('#dialog-body [name="'+name+'"]').value,o=m.original;let v;
  try{const raw=f('Name').trim();if(raw.length<1||raw.length>100||/[\u0000-\u001f\u007f-\u009f]/.test(raw)||/[\ud800-\udbff](?![\udc00-\udfff])|(?<![\ud800-\udbff])[\udc00-\udfff]/.test(raw))throw Error(phaseFixed.name);
   const pt=f('MaxPicks').trim();if(!/^-?\d{1,4}$/.test(pt)||Number(pt)<-1||Number(pt)>999)throw Error(phaseFixed.maxPicks);
   const instant=(name,original,code)=>{const t=f(name).trim();if(t===overviewLocal(original))return original;if(t==='')return null;const r=createInstant(t);if(!r)throw Error(phaseFixed[code]);return r.iso;};
   const activateAt=instant('ActivateAt',o?o.activateAt:null,'activateAt'),deactivateAt=instant('DeactivateAt',o?o.deactivateAt:null,'deactivateAt');
   if(activateAt!==null&&deactivateAt!==null&&Date.parse(deactivateAt)<=Date.parse(activateAt))throw Error(phaseFixed.period);
   if(!o&&s.work.custom.length>=50)throw Error(phaseFixed.count);
   v={name:raw,maxPicks:Number(pt),activateAt,deactivateAt};}
  catch(e){if(error)error.textContent=e.message;return;}
  if(o){const target=s.work.custom.find(x=>phaseRef(x)===m.ref);if(!target){if(error)error.textContent='このフェーズは最新の取得で変更されました。閉じて開き直してください。';return;}Object.assign(target,v);}else s.work.custom.push({key:'k-'+createUuid(),...v});
  phaseTouched(r=>m.ref?[...r.querySelectorAll('[data-phase-name]')].find(x=>x.dataset.phaseName===m.ref):r.querySelector('#new-phase'));close();}
 function closePhase(){const m=phaseModal;overviewTip?.remove();overviewTip=null;if(!m)return;phaseModal=null;phaseEpoch++;
  const root=document.querySelector('#phase-settings');if(root&&phase&&phase.status==='ready'){const el=m.ref?[...root.querySelectorAll('[data-phase-name]')].find(x=>x.dataset.phaseName===m.ref):null;(el||root.querySelector('#new-phase'))?.focus();}}
 function phasePayload(s){const w=s.work,a=w.mode==='manual'?w.active:null;return{expectedVersion:s.base.phaseVersion,mode:w.mode,activePhaseId:a&&a.type==='id'?a.value:null,activePhaseKey:a&&a.type==='key'?a.value:null,
  custom:w.custom.map(c=>({[c.id?'id':'key']:c.id||c.key,name:c.name,maxPicks:c.maxPicks,activateAt:c.activateAt,deactivateAt:c.deactivateAt})),deleted:[...w.deleted],...(w.view!==s.base.viewAfterRecruitment?{viewAfterRecruitment:w.view}:{}),...(a&&a.type==='id'&&phasePublished(s)&&s.base.phases.some(p=>p.id===a.value&&p.kind==='Hidden')?{unpublish:true}:{})};}
 // フェーズの保存。結果不明のときは同じoperationId・同じ内容（版を含む）で再送する（サーバーは保存済みなら200で現在の状態を返し、二重に保存しない）。内容を変えたら新しいoperationId。
 async function phaseStep(s,cache){const payload=phasePayload(s),sig=JSON.stringify(payload);if(!phaseSave.op||phaseSave.sig!==sig){phaseSave.op=createUuid();phaseSave.sig=sig;}
  let result;try{result=await overviewSend(s.eventId,JSON.stringify({operationId:phaseSave.op,...payload}),'phases',cache);}catch{result={status:0};}
  if(phase!==s)return{aborted:true};
  const {status,body}=result;
  if(status===200&&phaseValid(body)){s.base=body;s.work=phaseFromBase(body);s.conflict=false;phaseSave.op=null;phaseSave.sig=null;return{ok:true};}
  if(status===401)return{unauthorized:true};
  if(status===400)return{text:(phaseServerFixed[body?.code]||phaseServerFixed.body)+' 下書きは保持しています。フェーズ設定の区画で内容を確認して、もう一度保存してください。'};
  if(status===403)return{text:'この操作はこのログイン状態では使用できません。下書きは保持しています。'};
  if(status===404)return{text:'イベントがないか、フェーズを編集する権限がなくなりました。下書きは保持しています。イベント一覧で確認してください。'};
  if(status===409&&body?.code==='active-phase')return{text:'有効なフェーズは削除できません。先に別のフェーズを有効にして保存してから、あらためて削除してください。下書きは保持しています。'};
  if(status===409&&(body?.code==='published'||body?.code==='publishedAdminOnly'))return{text:body.error+' 下書きは保持しています。有効にするフェーズを選び直してから保存してください。'};
  if(status===409&&body?.code==='operationId'){phaseSave.op=null;phaseSave.sig=null;return{text:'保存の要求が競合しました。下書きは保持しています。もう一度保存してください。'};}
  if(status===409&&body&&typeof body.currentVersion==='string'){s.conflict=true;return{text:'フェーズが他の操作で更新されています。下書きは保持しています（自動では上書きしません）。「最新のフェーズ設定を取得して下書きを重ねる」を押すと最新の内容に下書きを重ねて表示するので、確認してもう一度保存してください。'};}
  if(status===422)return{text:'保存済みのイベントを確認できないため保存できません。管理者へ確認してください。下書きは保持しています。'};
  if(status===429)return{text:'操作が多すぎます。しばらく待ってからもう一度お試しください。下書きは保持しています。'};
  return{unknown:true,text:'フェーズを保存できたかどうかを確認できませんでした。保存済みの可能性があります。「保存結果を確認する」を押すと同じ内容で再送して確認します（保存済みなら二重には保存されません）。下書きは保持しています。'};}

 // ---- タイムテーブル編集（WP12 PR③）。採用mockのタイムテーブル編集（曲・進行行の追加／編集／削除・パートON/OFF・並べ替え・基本設定）の最終DOMだけを使い、保存は製品API（GET/POST .../timetable）だけ。
 // 操作はすべてメモリ上の下書きで、確定は編集barの「変更を保存」（概要→フェーズ→タイムテーブルの順。終了予定と開始日時の前後関係で概要が400になる組み合わせだけ、タイムテーブルを先に送る）。
 // 下書きの表示用に TimetableCalculator の小さなJS移植版（timetableCalc。表示専用）で連鎖計算する。保存済みの状態と保存後はサーバー計算済みの行が最終判断で、JSの結果とは検査で一致を確認する。
 // 開場行は読取専用（概要の開場日時から作る。保存しない）。CSVインポートは下書きへ追加するだけ（下の「インポート（WP21 PR③）」）。URL取込・登録／解除・実績／見積／短縮は未接続。mockのlocalStorage・デモ時計・模擬保存は使わない。名前・曲名は常に文字として表示する（HTMLとして実行しない）。端末ストレージは使わない。
 let tt=null,ttOptions=null,ttModal=null,ttEpoch=0,ttDragRef=null;const ttSave={unknown:false,op:null,sig:null};
 const ttFixed={registrants:'登録者を確認できないため、この曲は削除できません。イベントの表示を読み込み直してから、もう一度お試しください。',releases:'理由つきで削除できる曲は20曲まで・登録解除は合計100枠までです。いったん保存してから続けてください。',title:'曲名・進行パート名は1〜200文字で入力してください（改行・制御文字は使えません）。',artist:'アーティストは200文字以内で入力してください（制御文字は使えません）。',
  performance:'曲長は m:ss または h:mm:ss の形式で、1秒以上24時間以内で入力してください。',duration:'所要時間は m:ss または h:mm:ss の形式で、0秒以上24時間以内で入力してください。',
  prep:'準備時間は m:ss または h:mm:ss の形式で、0秒以上24時間以内で入力するか、空欄（既定の準備時間を使用）にしてください。0:00は準備なしです。',parts:'演奏パートを1つ以上ONにしてください。',
  rows:'タイムパートは合計300件までです。',end:'終了予定時刻は HH:mm:ss の形式で入力するか、空欄にしてください。',defaultPrep:'既定の曲準備時間は m:ss または h:mm:ss の形式で、0秒以上24時間以内で入力してください。'};
 const ttServerFixed={title:ttFixed.title,artist:ttFixed.artist,performance:ttFixed.performance,duration:ttFixed.duration,prep:ttFixed.prep,parts:'演奏パートの指定を確認してください（曲ごとに1つ以上。他の編集で定義が変わった可能性があります）。',
  rows:'タイムパートの一覧を確認してください（合計300件まで）。',duplicate:'同じ行が重複しています。最新を取得して確認してください。',deleted:'削除する行を確認してください。',icon:'アイコンを選び直してください。',
  settings:'基本設定の内容を確認してください（終了予定は開始日時以降、既定の準備時間は0秒以上24時間以内）。',timetable:'時刻が計算できる範囲を超えています。所要時間を確認してください。',
  releases:'登録者がいる曲の削除の理由・対象を確認してください（理由は1〜500文字）。',import:'インポートした行の内容を確認してください。取込行を削除してから保存し直すこともできます。','import-duplicate':'インポートした行がほかの行と重複しています。重複する行を削除してから保存してください。',
  operationId:'入力内容を確認してください。',expectedVersion:'入力内容を確認してください。',body:'入力内容を確認してください。'};
 const ttIcons=['🎵','💿','🎤'],ttP2=n=>String(n).padStart(2,'0');
 const ttFormat=n=>{const h=Math.floor(n/3600),m=Math.floor(n%3600/60),s=n%60;return h?`${h}:${ttP2(m)}:${ttP2(s)}`:`${m}:${ttP2(s)}`;};
 // m:ss / h:mm:ss → 秒（0〜86400）。形式違い・範囲外はnull。
 const ttParse=text=>{const t=String(text).trim();let m=/^(\d{1,4}):([0-5]\d)$/.exec(t),n=null;if(m)n=Number(m[1])*60+Number(m[2]);else if((m=/^(\d{1,2}):([0-5]\d):([0-5]\d)$/.exec(t)))n=Number(m[1])*3600+Number(m[2])*60+Number(m[3]);return n!==null&&n<=86400?n:null;};
 const ttText=(raw,min)=>{const t=raw.trim();return t.length>=min&&t.length<=200&&!/[\u0000-\u001f\u007f-\u009f]/.test(t)&&!/[\ud800-\udbff](?![\udc00-\udfff])|(?<![\ud800-\udbff])[\udc00-\udfff]/.test(t)?t:null;};
 const ttClock=format=>value=>new Intl.DateTimeFormat('ja-JP',{timeZone:'Asia/Tokyo',hour:'2-digit',minute:'2-digit',...(format==='seconds'?{second:'2-digit'}:{}),hourCycle:'h23'}).format(new Date(value));
 // 終了予定（日時）の表示用の時刻（Asia/Tokyo。HH:mm:ss）と、時刻だけから日時へ戻す変換（開始より早い時刻は翌日）。
 const ttEndText=iso=>iso===null?'':new Date(Date.parse(iso)+9*3600000).toISOString().slice(11,19);
 const ttEndInstant=(time,startMs)=>{const day=new Date(startMs+9*3600000).toISOString().slice(0,10);let ms=Date.parse(day+'T'+time+'+09:00');if(ms<startMs)ms+=86400000;return new Date(ms+9*3600000).toISOString().slice(0,19)+'+09:00';};
 // TimetableCalculator.Calculate の表示専用の移植（ミリ秒精度。曲は準備開始→演奏開始→終了、進行は開始→終了。繰り上げONは曲の準備開始と演奏開始だけ次の分へ。準備nullは既定を継承、0は準備なし）。
 // 保存の可否・保存後の値はサーバーの計算が最終判断（このJSは下書きの表示と超過の警告にだけ使う）。
 function timetableCalc(settings,rows,startMs,opensMs){
  const ceil=ms=>Math.ceil(ms/60000)*60000,out=[];let cursor=startMs;
  if(opensMs!==null&&opensMs!==undefined){if(opensMs>cursor)throw Error('opens');out.push({id:'opening',kind:'Opening',prepStart:null,start:opensMs,end:cursor,lengthSeconds:Math.trunc((cursor-opensMs)/1000),prepSeconds:null});}
  for(const r of rows){const id=r.id||r.key;
   if(r.kind==='Song'){const prep=r.prep===null?settings.defaultPrepSeconds:r.prep,begin=settings.roundStarts?ceil(cursor):cursor;let start=begin+prep*1000;if(settings.roundStarts)start=ceil(start);cursor=start+r.seconds*1000;out.push({id,kind:'Song',prepStart:begin,start,end:cursor,lengthSeconds:r.seconds,prepSeconds:prep});}
   else{const begin=cursor;cursor+=r.seconds*1000;out.push({id,kind:'Transition',prepStart:null,start:begin,end:cursor,lengthSeconds:r.seconds,prepSeconds:null});}}
  const limit=settings.plannedEndAt?Date.parse(settings.plannedEndAt):null;
  return{rows:out,end:cursor,overrunSeconds:limit===null?0:Math.max(0,Math.ceil((cursor-limit)/1000))};}
 // 検査用：編集用取得の値（保存済み）を移植版で計算し直す。サーバー計算済みの行（timetable）と一致することをブラウザー検査で確認する。
 function timetablePreview(b){const w=ttFromBase(b);return timetableCalc(w.settings,w.rows,Date.parse(b.scheduledDate),b.opensAt===null?null:Date.parse(b.opensAt));}
 const ttKeys='definitions,endsAt,opensAt,overrunSeconds,rows,scheduledDate,settings,timetable,timetableVersion',ttSettingKeys='clockFormat,defaultPrepSeconds,durationFormat,plannedEndAt,roundStarts,songIcon';
 const ttSecs=(n,min)=>Number.isSafeInteger(n)&&n>=min&&n<=86400;
 // 編集用取得（GET .../timetable/editor）と保存の成功応答は同じ形。余分・不足・型違いは受けない。
 function ttValid(v){
  if(!v||typeof v!=='object'||Object.keys(v).sort().join(',')!==ttKeys||typeof v.timetableVersion!=='string'||!/^[0-9a-f]{64}$/.test(v.timetableVersion)||typeof v.scheduledDate!=='string'||!Number.isFinite(Date.parse(v.scheduledDate))||!(v.opensAt===null||typeof v.opensAt==='string'&&Number.isFinite(Date.parse(v.opensAt)))||typeof v.endsAt!=='string'||!Number.isFinite(Date.parse(v.endsAt))||!Number.isSafeInteger(v.overrunSeconds)||v.overrunSeconds<0)return false;
  const s=v.settings;if(!s||typeof s!=='object'||Object.keys(s).sort().join(',')!==ttSettingKeys||!(s.plannedEndAt===null||typeof s.plannedEndAt==='string'&&Number.isFinite(Date.parse(s.plannedEndAt)))||!ttSecs(s.defaultPrepSeconds,0)||!['seconds','minutes'].includes(s.clockFormat)||!['units','colon'].includes(s.durationFormat)||typeof s.roundStarts!=='boolean'||!ttIcons.includes(s.songIcon))return false;
  if(!Array.isArray(v.definitions)||v.definitions.length>200||!Array.isArray(v.rows)||v.rows.length>300||!Array.isArray(v.timetable))return false;
  const defs=new Set();for(const d of v.definitions){if(!d||Object.keys(d).sort().join(',')!=='category,id,name'||![d.id,d.name,d.category].every(x=>typeof x==='string')||!d.id||d.id.length>128||d.name.length>4096||defs.has(d.id))return false;defs.add(d.id);}
  const ids=new Set();for(const r of v.rows){if(!r||typeof r.id!=='string'||!r.id||r.id.length>128||ids.has(r.id)||typeof r.title!=='string'||r.title.length>4096)return false;ids.add(r.id);
   if(r.kind==='Transition'){if(Object.keys(r).sort().join(',')!=='durationSeconds,id,kind,title'||!ttSecs(r.durationSeconds,0))return false;}
   else if(r.kind==='Song'){if(Object.keys(r).sort().join(',')!=='artist,icon,id,kind,parts,performanceSeconds,prepSeconds,title'||typeof r.artist!=='string'||r.artist.length>4096||!ttSecs(r.performanceSeconds,1)||!(r.prepSeconds===null||ttSecs(r.prepSeconds,0))||!(r.icon===null||ttIcons.includes(r.icon))||!Array.isArray(r.parts)||r.parts.length>200||!r.parts.every(p=>p&&Object.keys(p).sort().join(',')==='definitionId,id,registered'&&typeof p.id==='string'&&typeof p.definitionId==='string'&&defs.has(p.definitionId)&&typeof p.registered==='boolean'))return false;}
   else return false;}
  return v.timetable.length===v.rows.length+(v.opensAt===null?0:1)&&v.timetable.every(r=>r&&typeof r.id==='string'&&['Opening','Song','Transition'].includes(r.kind)&&Number.isFinite(Date.parse(r.start))&&Number.isFinite(Date.parse(r.end))&&Number.isSafeInteger(r.lengthSeconds)&&(r.prepStart===null||Number.isFinite(Date.parse(r.prepStart))));}
 // 下書き（work）＝設定・行の完全な一覧（既存は id、新規は key）・削除する既存行のID。parts＝ONの定義ID、locked＝登録者がいる定義（OFF・削除不可）、baseParts＝保存済みの枠（表示用）。
 const ttRowOf=r=>r.kind==='Song'?{id:r.id,kind:'Song',title:r.title,artist:r.artist,seconds:r.performanceSeconds,prep:r.prepSeconds,icon:r.icon,parts:[...new Set(r.parts.map(p=>p.definitionId))],baseParts:r.parts,locked:[...new Set(r.parts.filter(p=>p.registered).map(p=>p.definitionId))]}:{id:r.id,kind:'Transition',title:r.title,artist:'',seconds:r.durationSeconds,prep:null,icon:null,parts:[],baseParts:[],locked:[]};
 const ttFromBase=b=>({settings:{...b.settings},rows:b.rows.map(ttRowOf),deleted:[],releases:new Map()});
 const ttRef=r=>r.id?'id:'+r.id:'key:'+r.key;
 const ttNorm=w=>JSON.stringify({s:ttSettingKeys.split(',').map(k=>w.settings[k]),r:w.rows.map(r=>[ttRef(r),r.kind,r.title,r.artist,r.seconds,r.prep,r.icon,[...r.parts].sort()]),d:[...w.deleted].sort()});
 const ttDirty=()=>!!tt&&tt.status==='ready'&&ttNorm(tt.work)!==ttNorm(ttFromBase(tt.base));
 function ttReset(){if(tt)tt.controller?.abort();tt=null;ttModal=null;ttEpoch++;ttSave.unknown=false;ttSave.op=null;ttSave.sig=null;imClose();
  const d=document.querySelector('#dialog');if(d?.open&&(d.dataset.timetableEditor==='true'||d.dataset.timetableImport==='true'))d.close();}
 // 概要の下書き（開始日時・開場日時）を反映した計算の起点。概要を保存した直後は、保存した値（startOv）を使う。
 function ttStart(){const e=overviewDraft&&overviewDraft.scope===overviewScope?overviewDraft.edits:{},b=tt.startOv||tt.base;return{scheduledDate:'scheduledDate' in e?e.scheduledDate:b.scheduledDate,opensAt:'opensAt' in e?e.opensAt:b.opensAt};}
 // 表示する計算結果。保存済みの状態（下書き・開始日時の変更なし）はサーバー計算済みの行、下書きはJS移植版。
 function ttShown(){const s=tt,st=ttStart(),same=!tt.startOv&&st.scheduledDate===s.base.scheduledDate&&st.opensAt===s.base.opensAt;
  if(same&&!ttDirty()){const rows=s.base.timetable.map(r=>({id:r.id,kind:r.kind,prepStart:r.prepStart===null?null:Date.parse(r.prepStart),start:Date.parse(r.start),end:Date.parse(r.end),lengthSeconds:r.lengthSeconds,prepSeconds:r.prepSeconds}));return{rows,end:Date.parse(s.base.endsAt),overrunSeconds:s.base.overrunSeconds,server:true};}
  try{return{...timetableCalc(s.work.settings,s.work.rows,Date.parse(st.scheduledDate),st.opensAt===null?null:Date.parse(st.opensAt)),server:false};}catch{return null;}}
 function ttMount(v,options){ttOptions=options;const sec=ttSection();if(!sec)return;sec.id='timetable-section';
  if(!tt||tt.scope!==overviewScope){const s=tt={scope:overviewScope,eventId:v.id,status:'loading',base:null,work:null,error:'',controller:null,conflict:false,startOv:null};ttFetch(s);}else ttPaint();}
 const ttSection=()=>[...document.querySelectorAll('.event-layout > div > section')].find(x=>x.querySelector('h2')?.textContent==='タイムテーブル');
 // 取得し直した最新（nb）へ、旧下書き（ow。旧base＝ob）の変更だけを重ねる（編集した設定・既存行・新規・削除・並び順）。存在しない対象は落とす。登録者がいる定義は最新ではOFFにしない。
 function ttRebase(ob,ow,nb){const w=ttFromBase(nb),o=ttFromBase(ob),sig=r=>JSON.stringify([r.title,r.artist,r.seconds,r.prep,r.icon,[...r.parts].sort()]);
  for(const k of Object.keys(ow.settings))if(ow.settings[k]!==o.settings[k])w.settings[k]=ow.settings[k];
  for(const r of ow.rows){if(!r.id)continue;const before=o.rows.find(x=>x.id===r.id),target=w.rows.find(x=>x.id===r.id);
   if(!target&&before&&sig(before)!==sig(r))(w.lostEdits||(w.lostEdits=[])).push(r.title||before.title); // ほかの人が削除した行への自分の編集は、削除を優先して反映しない（行の名前を知らせる）
   if(target&&before&&sig(before)!==sig(r)&&target.kind===r.kind){for(const k of ['title','artist','seconds','prep','icon'])if(before[k]!==r[k])target[k]=r[k]; // 自分が変えた項目だけ重ねる（ほかの人が直した別の項目を、自分の下書きの古い値で上書きしない）
   if(JSON.stringify([...before.parts].sort())!==JSON.stringify([...r.parts].sort()))target.parts=[...new Set([...r.parts,...target.locked])];}}
  // 削除の下書き：登録者がいる曲は、最新でも登録枠の集合が理由つきの下書きと同じときだけ重ねる（変わっていれば削除を外し、登録者を確認し直してもらう）。
  for(const id of ow.deleted){const i=w.rows.findIndex(x=>x.id===id);if(i<0)continue;const reg=w.rows[i].baseParts.filter(p=>p.registered).map(p=>p.id).sort(),rel=ow.releases?.get(id);
   if(rel?JSON.stringify(rel.slots.map(x=>x[0]).sort())!==JSON.stringify(reg):reg.length>0){w.dropped=(w.dropped||0)+1;continue;}
   w.rows.splice(i,1);w.deleted.push(id);if(rel)w.releases.set(id,rel);}
  const kept=ow.rows.filter(r=>r.id&&w.rows.some(x=>x.id===r.id)).map(r=>r.id),was=o.rows.filter(r=>kept.includes(r.id)).map(r=>r.id);
  if(JSON.stringify(kept)!==JSON.stringify(was)){const rank=new Map(kept.map((id,i)=>[id,i])),mine=w.rows.filter(r=>rank.has(r.id)).sort((a,b)=>rank.get(a.id)-rank.get(b.id)),others=w.rows.filter(r=>!rank.has(r.id));w.rows=[...mine,...others];}
  ow.rows.forEach((r,i)=>{if(r.id)return;const prev=ow.rows[i-1],at=prev?w.rows.findIndex(x=>ttRef(x)===ttRef(prev)):-1;w.rows.splice(at>=0?at+1:(prev?w.rows.length:0),0,{...r});});
  return w;}
 async function ttFetch(s,{keep=false,quiet=false}={}){
  s.controller?.abort();const c=s.controller=new AbortController(),live=()=>tt===s&&s.controller===c;
  if(!keep){s.status='loading';ttPaint();}
  try{const r=await fetch('/api/ui/events/'+encodeURIComponent(s.eventId)+'/timetable/editor',{cache:'no-store',credentials:'same-origin',signal:c.signal});if(!live())return;
   if(r.status===401){ttOptions?.unauthorized?.();return;}
   if(!r.ok){if(!keep){s.status='error';s.error=r.status===403||r.status===404?'タイムテーブルの編集内容を表示できません。イベントがないか、管理権限がなくなった可能性があります。':'タイムテーブルの編集内容を読み込めませんでした。';ttPaint();}else if(!quiet){overviewNote={text:'最新のタイムテーブルを取得できませんでした。下書きは保持しています。',error:true};overviewPaint();}return;}
   const text=await r.text();if(text.length>4194304)throw Error('timetable');const v=JSON.parse(text);if(!live())return;if(!ttValid(v))throw Error('timetable');
   if(keep&&s.work){s.work=ttRebase(s.base,s.work,v);s.base=v;s.conflict=false;s.startOv=null;const dropped=s.work.dropped||0,lost=s.work.lostEdits||[];delete s.work.dropped;delete s.work.lostEdits;if(!quiet)overviewNote={text:'最新のタイムテーブルを取得し、下書きを重ねました。'+(dropped?'登録の状況が変わった曲の削除は下書きから外しました（理由を付けてやり直してください）。':'')+(lost.length?'ほかの人が削除した行への編集は反映していません：'+lost.slice(0,5).map(x=>'「'+x+'」').join('')+(lost.length>5?'ほか'+(lost.length-5)+'行':'')+'。必要なら行を追加し直してください。':'')+'内容を確認してから保存してください。',error:!!lost.length};}else{s.base=v;s.work=ttFromBase(v);s.startOv=null;}
   s.status='ready';ttPaint();
  }catch{if(!live())return;if(!keep){s.status='error';s.error='タイムテーブルの編集内容を読み込めませんでした。';ttPaint();}else if(!quiet){overviewNote={text:'最新のタイムテーブルを取得できませんでした。下書きは保持しています。',error:true};overviewPaint();}}}
 function ttInner(){const s=tt,esc=ttOptions.esc,lock=overviewSave.busy?' disabled':'',w=s.work,set=w.settings,show=ttShown(),clock=ttClock(set.clockFormat),defs=s.base.definitions,st=ttStart(),at=ms=>ttOptions.dateText(new Date(ms).toISOString());
  const slots=(r,d)=>{if(r.kind!=='Song')return '';if(!r.parts.includes(d.id))return '<div class="null-cell" aria-label="該当パートなし"></div>';const own=r.baseParts.filter(p=>p.definitionId===d.id);
   return (own.length?own:[{registered:false}]).map(p=>p.registered?(()=>{const x=rl&&rl.v.slots.find(y=>y.id===p.id&&typeof y.userId==='string');return x?rlCell(x,r.title+' / '+d.name,esc):`<span class="assigned-profile"><button type="button" class="cell occupied" disabled aria-label="${esc(r.title+' / '+d.name+'：登録済み')}">登録済み</button></span>`;})():`<button type="button" class="cell empty" disabled aria-label="${esc(r.title+' / '+d.name)}">＋ 選択</button>`).join('');};
  const rows=show?show.rows.map((c,k)=>{if(c.kind==='Opening')return `<tr class="opening-row"><td><strong>📄 開場・受付開始</strong></td><td class="time">—</td><td class="time" title="${esc(at(c.start))}">${clock(c.start)}</td><td class="duration">${duration(c.lengthSeconds,set.durationFormat)}</td><td class="time" title="${esc(at(c.end))}">${clock(c.end)}</td>${defs.map(()=>'<td></td>').join('')}<td></td></tr>`;
   const i=k-(show.rows[0]?.kind==='Opening'?1:0),r=w.rows[i],ref=ttRef(r);
   return `<tr draggable="true" data-row-id="${esc(ref)}" aria-label="ドラッグして並び替え。上下ボタンも利用できます"><td><span class="drag-handle" draggable="true" title="ドラッグして並び替え">⠿ </span><strong class="row-title-edit" tabindex="0" role="button" aria-label="クリックして項目を編集、ドラッグで移動" data-row-edit="${esc(ref)}"><span class="part-icon" aria-hidden="true">${esc(r.kind==='Song'?(r.icon||set.songIcon):'📄')}</span> ${esc(r.title)}</strong>${r.artist?`<small class="artist-right">${esc(r.artist)}</small>`:''}</td><td class="time"${c.prepStart!==null?` title="${esc(at(c.prepStart))}"`:''}>${c.prepStart!==null?clock(c.prepStart):'—'}</td><td class="time" title="${esc(at(c.start))}">${clock(c.start)}</td><td class="duration">${duration(c.lengthSeconds,set.durationFormat)}</td><td class="time" title="${esc(at(c.end))}">${clock(c.end)}</td>${defs.map(d=>`<td>${slots(r,d)}</td>`).join('')}<td><div class="actions"><button type="button" class="compact" data-move="${i},-1" aria-label="上に移動"${i===0||lock?' disabled':''}>↑</button><button type="button" class="compact" data-move="${i},1" aria-label="下に移動"${i===w.rows.length-1||lock?' disabled':''}>↓</button></div></td></tr>`;}).join(''):'';
  const startText=at=>clock(Date.parse(at));
  return `<div class="toolbar"><h2 style="margin:0">タイムテーブル</h2><div class="actions"><button type="button" class="compact" id="add-song"${lock}>＋ 曲パート</button><button type="button" class="compact" id="add-transition"${lock}>＋ 進行パート</button><button type="button" class="compact" id="import-open"${imOff()?' disabled':''} title="${esc(imTitle())}">↓ インポート</button><button type="button" id="start-time" class="compact"${lock}>基本設定</button></div></div>${ttReleaseNote(esc,lock)}${s.conflict?`<div class="actions"><button type="button" id="timetable-reload" class="compact"${lock}>最新のタイムテーブルを取得して下書きを重ねる</button></div>`:''}<p class="tiny muted">${set.roundStarts?'曲の準備開始・演奏開始は次の分（秒00）へ繰り上げます。演奏終了・進行パートの開始は丸めません。':'時刻を分へ繰り上げず、秒単位で連鎖計算します。'}所要時間欄は指定した準備時間・曲長です。</p>${show&&show.overrunSeconds>0?`<p class="notice" id="timetable-overrun">終了予定を${duration(show.overrunSeconds,'units')}超えています。保存はできます（保存時に確認します）。</p>`:''}${show?'':'<p class="error" role="alert">下書きの時刻を計算できません。所要時間を確認してください。</p>'}<p class="mobile-hint">表は左右にスクロールできます →</p><div class="table-wrap"><table class="board"><thead><tr><th>曲 / アーティスト</th><th>準備開始時刻</th><th>（演奏）開始時刻</th><th>所要時間</th><th>演奏終了時刻</th>${defs.map(d=>`<th>${esc(d.name)}</th>`).join('')}<th>編集</th></tr></thead><tbody>${rows}</tbody></table></div>${w.rows.length?'':'<p role="status">タイムパートはまだありません。</p>'}<p class="tiny manual-order">並び順：タイムパートの手動順序（ドラッグ／上下で変更）</p><p class="tiny muted" id="timetable-scope">変更は最後の保存で確定します。時刻は下書きの表示用に計算しており、保存後はサーバーの計算結果を表示します。CSVインポートは「↓ インポート」から下書きへ追加します（非表示フェーズのみ。公開Spreadsheet URLも同じ入口から取り込めます。サーバーで有効なときだけ使えます）。登録／解除・実績／見積／短縮は未接続です。登録者がいるパートはOFFにできず、登録者がいる曲は削除できません。</p>`;}
 function ttPaint(focus){const root=ttSection();if(!root||!tt||!ttOptions)return;
  if(tt.status!=='ready'){root.querySelector('#timetable-status')?.remove();const p=document.createElement('p');p.id='timetable-status';p.className='tiny muted';
   if(tt.status==='error'){p.setAttribute('role','alert');p.textContent=tt.error+' ';const b=document.createElement('button');b.type='button';b.id='timetable-retry';b.className='compact';b.textContent='再読み込み';b.onclick=()=>ttFetch(tt);p.append(b);}else{p.setAttribute('role','status');p.textContent='タイムテーブルの編集内容を読み込んでいます。';}
   (root.querySelector('.toolbar')||root.firstChild).after(p);overviewPaint();return;}
  root.innerHTML=ttInner();ttBind(root);if(rl)rlBindCells(rl.v,rlOptions);overviewPaint();if(focus)focus(root)?.focus();}
 function ttTouched(focus){ttSave.unknown=false;overviewNote=null;ttPaint(focus);}
 function ttBind(root){const s=tt;if(s.status!=='ready')return;
  root.querySelector('#add-song').onclick=()=>ttOpen(null,'Song');root.querySelector('#add-transition').onclick=()=>ttOpen(null,'Transition');root.querySelector('#start-time').onclick=()=>ttSettingsOpen();root.querySelector('#import-open').onclick=()=>imOpen();
  for(const b of root.querySelectorAll('[data-song-release-undo]'))b.onclick=()=>{if(overviewSave.busy||tt!==s)return;const id=b.dataset.songReleaseUndo,x=s.work.releases.get(id);if(!x)return;
   s.work.releases.delete(id);s.work.deleted=s.work.deleted.filter(d=>d!==id);s.work.rows.splice(Math.min(x.index,s.work.rows.length),0,x.row);ttTouched(r=>r.querySelector('#add-song'));};
  const reload=root.querySelector('#timetable-reload');if(reload)reload.onclick=()=>{if(!overviewSave.busy)ttFetch(s,{keep:true});};
  for(const b of root.querySelectorAll('[data-move]'))b.onclick=()=>{if(overviewSave.busy||b.disabled)return;const [i,n]=b.dataset.move.split(',').map(Number),rows=s.work.rows;if(i+n<0||i+n>=rows.length)return;[rows[i],rows[i+n]]=[rows[i+n],rows[i]];ttTouched(r=>r.querySelector(`[data-move="${i+n},${n}"]:not(:disabled)`)||r.querySelector(`[data-move="${i+n},${-n}"]:not(:disabled)`));};
  for(const t of root.querySelectorAll('[data-row-edit]')){const open=()=>ttOpen(t.dataset.rowEdit);t.onclick=open;t.onkeydown=ev=>{if(['Enter',' '].includes(ev.key)){ev.preventDefault();open();}};}
  for(const tr of root.querySelectorAll('tr[data-row-id]')){tr.addEventListener('dragstart',ev=>{if(overviewSave.busy||ev.target.closest('button,input,textarea')){ev.preventDefault();return;}ttDragRef=tr.dataset.rowId;ev.dataTransfer.setData('text/plain',ttDragRef);ev.dataTransfer.effectAllowed='move';tr.classList.add('dragging');});
   tr.addEventListener('dragover',ev=>{if(ttDragRef===null)return;ev.preventDefault();tr.classList.add('drop-target');});tr.addEventListener('dragleave',()=>tr.classList.remove('drop-target'));
   tr.addEventListener('dragend',()=>{ttDragRef=null;for(const x of root.querySelectorAll('tr'))x.classList.remove('dragging','drop-target');});
   tr.addEventListener('drop',ev=>{ev.preventDefault();const rows=s.work.rows,from=rows.findIndex(x=>ttRef(x)===ttDragRef),to=rows.findIndex(x=>ttRef(x)===tr.dataset.rowId);ttDragRef=null;if(overviewSave.busy||from<0||to<0||from===to)return;const [m]=rows.splice(from,1);rows.splice(to,0,m);ttTouched(r=>[...r.querySelectorAll('[data-row-edit]')].find(x=>x.dataset.rowEdit===ttRef(m)));});}}
 // 曲・進行行の追加／編集モーダル（採用mockの項目：曲名・アーティスト・曲長・曲別の準備時間〔空欄＝既定を使用、0:00＝準備なし〕・演奏パートのON/OFF・この曲のアイコン・削除）。「下書きに反映」は下書きにするだけで、保存はしない。
 function ttOpen(ref,kind){const s=tt,o=ttOptions,dialog=document.querySelector('#dialog');if(!s||s.status!=='ready'||!o||overviewSave.busy||dialog.open)return;
  const r=ref?s.work.rows.find(x=>ttRef(x)===ref):null;if(ref&&!r)return;const song=(r?r.kind:kind)==='Song',esc=o.esc,epoch=++ttEpoch,defs=s.base.definitions,set=s.work.settings;
  o.notice(r?'タイムパート情報を編集':song?'曲パートを追加':'進行パートを追加','');dialog.dataset.timetableEditor='true';ttModal={epoch,ref,kind:song?'Song':'Transition'};
  document.querySelector('#modal-submit').textContent='下書きに反映';document.querySelector('#cancel').hidden=false;document.querySelector('#cancel').onclick=()=>dialog.close();
  const on=r?r.parts:(()=>{const named=defs.filter(d=>['Vo','Gt','Ba','Dr'].includes(d.name)).map(d=>d.id);return named.length?named:defs.map(d=>d.id);})();
  const protectedSong=!!r&&r.locked.length>0,regs=protectedSong?ttRegistered(r):null; // 登録者がいる曲：登録者を確認できるときだけ、理由つきで削除できる
  const body=document.querySelector('#dialog-body');body.innerHTML=createLabel(song?'曲名':'進行パート名',true,song?'song.title':'transition.title','',`<input name="Title" value="${esc(r?r.title:'')}" required>`)+
   (song?createLabel('アーティスト',false,'song.artist','',`<input name="Artist" value="${esc(r?r.artist:'')}">`):'')+
   createLabel(song?'曲長':'所要時間',true,song?'song.duration':'transition.duration','',`<input name="Duration" value="${esc(ttFormat(r?r.seconds:song?270:600))}" required>`)+
   (song?createLabel('曲別の準備時間',false,'song.prep','',`<input name="Prep" id="specific-prep" value="${esc(r&&r.prep!==null?ttFormat(r.prep):'')}" placeholder="${esc(ttFormat(set.defaultPrepSeconds))}"><small class="prep-inheritance-note">空欄はイベント既定値。入力時のみ個別指定。0:00は準備なし。</small>`)+
    `<fieldset><legend>演奏パート（各1枠・ON / OFF）</legend><div class="part-toggles">${defs.map(d=>{const lockedPart=!!r&&r.locked.includes(d.id);return `<label class="part-toggle"><input type="checkbox" data-part="${esc(d.id)}"${on.includes(d.id)?' checked':''}${lockedPart?' disabled':''}><span>${esc(d.name)}${lockedPart?' 🔒':''}</span></label>`;}).join('')}</div></fieldset>`:'')+
   '<p class="tiny muted">m:ss / h:mm:ss。曲長は1秒以上、準備・進行は0秒以上。登録者がいるパートはOFFにできません。先に登録を解除してください。</p>'+
   (r&&song?createLabel('この曲のアイコン',false,'','',`<select name="RowIcon"><option value="">イベントの既定アイコン</option>${ttIcons.map(i=>`<option${r.icon===i?' selected':''}>${i}</option>`).join('')}</select>`):'')+
   (r?`<div class="row-delete-area"><button type="button" id="delete-modal-row" class="danger"${protectedSong&&!regs?' disabled':''}>この項目を削除</button><p class="tiny muted">${protectedSong?(regs?'登録者がいる曲は、理由を入力して削除します（登録者全員の登録を解除してから削除します）。削除は最後の保存で確定します。':ttFixed.registrants):'削除は最後の保存で確定します。'}</p></div>`:'');
  body.addEventListener('input',()=>{const e=document.querySelector('#modal-error');if(e)e.textContent='';});
  fieldHelp(body,()=>ttModal&&ttModal.epoch===epoch);
  const del=body.querySelector('#delete-modal-row');if(del)del.onclick=()=>{if(del.disabled||tt!==s||overviewSave.busy)return;
   if(protectedSong){ // 採用mockのreasonModal（登録者のある曲を削除）と同じ文言で理由を求める。「下書きに反映」は下書きにするだけ。
    ttModal.reason=true;o.notice('登録者のある曲を削除','');document.querySelector('#modal-submit').textContent='下書きに反映';
    body.innerHTML='<p>登録済みユーザーへの変更理由を入力してください。</p><label>理由（必須）<textarea name="reason" aria-required="true"></textarea></label>';
    const field=body.querySelector('textarea');field.oninput=()=>{const e=document.querySelector('#modal-error');if(e)e.textContent='';};field.focus();return;}
   s.work.rows=s.work.rows.filter(x=>x!==r);if(r.id&&!s.work.deleted.includes(r.id))s.work.deleted.push(r.id);dialog.close();ttTouched(x=>x.querySelector('#add-song'));};
  body.querySelector('[name=Title]').focus();}
 function ttApply({close}){const m=ttModal,s=tt;if(!m||!s||s.status!=='ready'||overviewSave.busy)return;const error=document.querySelector('#modal-error');if(error)error.textContent='';
  if(m.settings)return ttSettingsApply({close});
  if(m.reason)return ttReasonApply({close});
  const f=name=>document.querySelector('#dialog-body [name="'+name+'"]').value,song=m.kind==='Song',target=m.ref?s.work.rows.find(x=>ttRef(x)===m.ref):null;let v;
  try{if(m.ref&&!target)throw Error('この行は最新の取得で変更されました。閉じて開き直してください。');
   const title=ttText(f('Title'),1);if(title===null)throw Error(ttFixed.title);
   const seconds=ttParse(f('Duration'));if(seconds===null||seconds<(song?1:0))throw Error(song?ttFixed.performance:ttFixed.duration);
   if(!m.ref&&s.work.rows.length>=300)throw Error(ttFixed.rows);
   if(song){const artist=ttText(f('Artist'),0);if(artist===null)throw Error(ttFixed.artist);const raw=f('Prep').trim(),prep=raw===''?null:ttParse(raw);if(raw!==''&&prep===null)throw Error(ttFixed.prep);
    const parts=s.base.definitions.filter(d=>document.querySelector('#dialog-body [data-part="'+CSS.escape(d.id)+'"]')?.checked||target?.locked.includes(d.id)).map(d=>d.id);if(!parts.length)throw Error(ttFixed.parts);
    const icon=target?(f('RowIcon')||null):null;v={kind:'Song',title,artist,seconds,prep,icon:target?icon:null,parts};}
   else v={kind:'Transition',title,artist:'',seconds,prep:null,icon:null,parts:[]};}
  catch(e){if(error)error.textContent=e.message;return;}
  let ref;if(target){Object.assign(target,v);ref=ttRef(target);}else{const row={key:'k-'+createUuid(),...v,baseParts:[],locked:[]};s.work.rows.push(row);ref=ttRef(row);}
  ttTouched(r=>[...r.querySelectorAll('[data-row-edit]')].find(x=>x.dataset.rowEdit===ref)||r.querySelector('#add-song'));close();}
 // タイムテーブル基本設定モーダル（採用mockの項目：終了予定時刻・既定の曲準備時間・時刻の表示・所要時間の表示・分への繰り上げ・曲パートの既定アイコン）。開始時刻は概要の開催日時で定義する。
 function ttSettingsOpen(){const s=tt,o=ttOptions,dialog=document.querySelector('#dialog');if(!s||s.status!=='ready'||!o||overviewSave.busy||dialog.open)return;const set=s.work.settings,esc=o.esc,epoch=++ttEpoch;
  o.notice('タイムテーブル基本設定','');dialog.dataset.timetableEditor='true';ttModal={epoch,settings:true};
  document.querySelector('#modal-submit').textContent='下書きに反映';document.querySelector('#cancel').hidden=false;document.querySelector('#cancel').onclick=()=>dialog.close();
  const opt=(list,cur)=>list.map(([v,t])=>`<option value="${esc(v)}"${v===cur?' selected':''}>${esc(t)}</option>`).join('');
  const body=document.querySelector('#dialog-body');body.innerHTML=createLabel('終了予定時刻',false,'event.plannedEnd','任意',`<input name="end" type="time" step="1" data-sem-picker="time" value="${esc(ttEndText(set.plannedEndAt))}">`)+
   createLabel('既定の曲準備時間',true,'event.defaultPrep','',`<input name="prep" value="${esc(ttFormat(set.defaultPrepSeconds))}" required>`)+
   '<p class="tiny muted">開始時刻はイベント概要の開催日時で定義します。終了予定が開始より早い時刻なら翌日として扱います。既定準備時間は未指定の曲に適用します。</p><h3>表示と開始時刻の扱い</h3>'+
   createLabel('時刻の表示',false,'','',`<select name="ClockFormat">${opt([['seconds','HH:mm:ss'],['minutes','HH:mm（秒は表示しない）']],set.clockFormat)}</select>`)+
   createLabel('所要時間の表示',false,'','',`<select name="DurationFormat">${opt([['units','5分 / 1時間02分 / 4分05秒'],['colon','m:ss / h:mm:ss']],set.durationFormat)}</select>`)+
   createLabel('曲の準備開始・演奏開始を次の分へ繰り上げる',false,'','',`<input name="RoundStarts" type="checkbox"${set.roundStarts?' checked':''}>`,'inline')+
   createLabel('曲パートの既定アイコン',false,'','',`<select name="SongIcon">${ttIcons.map(i=>`<option${set.songIcon===i?' selected':''}>${i}</option>`).join('')}</select>`)+
   '<p class="tiny muted">繰り上げOFFでは秒をそのまま使用します。表示で秒を隠しても計算・超過判定は秒単位です。進行の開始と演奏終了は丸めません。</p>';
  body.addEventListener('input',()=>{const e=document.querySelector('#modal-error');if(e)e.textContent='';});fieldHelp(body,()=>ttModal&&ttModal.epoch===epoch);body.querySelector('[name=end]').focus();}
 // 登録者がいる曲の削除の理由（下書き）。登録者（枠ID→画面が見ていた登録者ID）は最新の詳細（rl.v）から取り、削除する行の下書きへ理由と一緒に持つ。保存はしない。
 // 保存時は削除する行ID→{reason,slots} を releases として同じ保存要求へ載せる（サーバーが解除→論理削除を1トランザクションで行う）。
 function ttRegistered(r){const slots=rl?.v?.slots;if(!Array.isArray(slots))return null;const out=[];
  for(const p of r.baseParts.filter(x=>x.registered)){const x=slots.find(y=>y.id===p.id&&typeof y.userId==='string'&&y.userId);if(!x)return null;out.push([p.id,x.userId]);}
  return out.length?out:null;}
 function ttReasonApply({close}){const m=ttModal,s=tt,error=document.querySelector('#modal-error'),fail=t=>{if(error)error.textContent=t;};if(error)error.textContent='';
  const r=s.work.rows.find(x=>ttRef(x)===m.ref);if(!r||!r.id){fail('この行は最新の取得で変更されました。閉じて開き直してください。');return;}
  const v=rlReason(document.querySelector('#dialog-body [name="reason"]')?.value);if(v.error){fail(v.error);return;}
  const regs=ttRegistered(r);if(!regs){fail(ttFixed.registrants);return;}
  if(s.work.releases.size>=20||[...s.work.releases.values()].reduce((n,x)=>n+x.slots.length,0)+regs.length>100){fail(ttFixed.releases);return;}
  const index=s.work.rows.indexOf(r);s.work.rows=s.work.rows.filter(x=>x!==r);s.work.deleted.push(r.id);s.work.releases.set(r.id,{reason:v.reason,slots:regs,title:r.title,row:r,index});
  ttTouched(x=>x.querySelector('#add-song'));close();}
 function ttReleaseNote(esc,lock){const w=tt.work;if(!w.releases.size)return '';
  return `<div id="timetable-song-releases"><ul>${[...w.releases.entries()].map(([id,x])=>`<li data-song-release="${esc(id)}"><span>曲「${esc(x.title)}」の削除（登録解除 ${x.slots.length}枠）</span> <small class="tiny muted" style="overflow-wrap:anywhere">理由：${esc(x.reason)}</small> <button type="button" data-song-release-undo="${esc(id)}" class="compact"${lock}>取り消す</button></li>`).join('')}</ul><p class="tiny muted">登録者がいる曲の削除は、最後の「変更を保存」で登録を解除してから確定します。解除した方へは、理由を添えたメールの送信を依頼します。</p></div>`;}
 function ttSettingsApply({close}){const s=tt,error=document.querySelector('#modal-error'),f=name=>document.querySelector('#dialog-body [name="'+name+'"]'),set=s.work.settings;let v;
  try{const raw=f('end').value.trim();let end=set.plannedEndAt;
   if(raw===''){end=null;}else if(raw!==ttEndText(set.plannedEndAt)||Date.parse(set.plannedEndAt)<Date.parse(ttStart().scheduledDate)){const m=/^([01]\d|2[0-3]):([0-5]\d)(?::([0-5]\d))?$/.exec(raw);if(!m)throw Error(ttFixed.end);end=ttEndInstant(`${m[1]}:${m[2]}:${m[3]||'00'}`,Date.parse(ttStart().scheduledDate));}
   const prep=ttParse(f('prep').value);if(prep===null)throw Error(ttFixed.defaultPrep);
   const clockFormat=f('ClockFormat').value,durationFormat=f('DurationFormat').value,songIcon=f('SongIcon').value;if(!['seconds','minutes'].includes(clockFormat)||!['units','colon'].includes(durationFormat)||!ttIcons.includes(songIcon))throw Error(ttServerFixed.body);
   v={plannedEndAt:end,defaultPrepSeconds:prep,clockFormat,durationFormat,roundStarts:f('RoundStarts').checked,songIcon};}
  catch(e){if(error)error.textContent=e.message;return;}
  Object.assign(set,v);ttTouched(r=>r.querySelector('#start-time'));close();}
 function closeTimetable(){const m=ttModal;imClose();overviewTip?.remove();overviewTip=null;if(!m)return;ttModal=null;ttEpoch++;
  const root=ttSection();if(root&&tt&&tt.status==='ready'){const el=m.ref?[...root.querySelectorAll('[data-row-edit]')].find(x=>x.dataset.rowEdit===m.ref):null;(el||root.querySelector(m.settings?'#start-time':'#add-song'))?.focus();}}
 function ttPayload(s){const w=s.work,defs=s.base.definitions;return{expectedVersion:s.base.timetableVersion,settings:{...w.settings},
  rows:w.rows.map(r=>({[r.id?'id':'key']:r.id||r.key,kind:r.kind,title:r.title,...(r.kind==='Song'?{artist:r.artist,performanceSeconds:r.seconds,prepSeconds:r.prep,icon:r.icon,parts:defs.filter(d=>r.parts.includes(d.id)).map(d=>d.id)}:{durationSeconds:r.seconds})})),deleted:[...w.deleted],...(imKeys(w).length?{import:{keys:imKeys(w)}}:{}),...(w.releases.size?{releases:Object.fromEntries([...w.releases].filter(([id])=>w.deleted.includes(id)).map(([id,x])=>[id,{reason:x.reason,slots:Object.fromEntries(x.slots)}]))}:{})};}
 // タイムテーブルの保存。結果不明のときは同じoperationId・同じ内容（版を含む）で再送する（サーバーは保存済みなら200で現在の状態を返し、二重に保存しない）。内容を変えたら新しいoperationId。
 async function ttStep(s,cache){const payload=ttPayload(s),sig=JSON.stringify(payload);if(!ttSave.op||ttSave.sig!==sig){ttSave.op=createUuid();ttSave.sig=sig;}
  let result;try{result=await overviewSend(s.eventId,JSON.stringify({operationId:ttSave.op,...payload}),'timetable',cache);}catch{result={status:0};}
  if(tt!==s)return{aborted:true};
  const {status,body}=result;
  if(status===200&&ttValid(body)){s.base=body;s.work=ttFromBase(body);s.conflict=false;s.startOv=null;ttSave.op=null;ttSave.sig=null;return{ok:true};}
  if(status===401)return{unauthorized:true};
  if(status===400)return{text:(ttServerFixed[body?.code]||ttServerFixed.body)+' 下書きは保持しています。タイムテーブルの区画で内容を確認して、もう一度保存してください。'};
  if(status===403)return{text:'この操作はこのログイン状態では使用できません。下書きは保持しています。'};
  if(status===404)return{text:'イベントがないか、タイムテーブルを編集する権限がなくなりました。下書きは保持しています。イベント一覧で確認してください。'};
  if(status===409&&body?.code==='registered-part'){s.conflict=true;return{text:'登録者がいるパートはOFFにできません（他の操作で登録された可能性があります）。下書きは保持しています。「最新のタイムテーブルを取得して下書きを重ねる」で最新の登録状況を確認してください。'};}
  if(status===409&&body?.code==='registered-song'){s.conflict=true;return{text:'登録者がいる曲は、理由を付けないと削除できません（他の操作で登録された可能性があります）。下書きは保持しています。「最新のタイムテーブルを取得して下書きを重ねる」で最新の登録状況を確認し、理由を付けて削除し直してください。'};}
  if(status===409&&body?.code==='assignmentChanged'){s.conflict=true;s.work.releases.clear();rlOptions?.overviewSaved?.(); // 登録者が画面と違うため何も削除・解除していない。理由つきの削除の下書きは外し（登録者を確認し直す）、最新の表示を読み込み直す。
   return{text:'登録の状況が画面と変わっていたため、何も削除・解除していません。下書きは保持していますが、登録者を確認し直すため曲の削除の理由は破棄しました。最新の内容を読み込み直しています。「最新のタイムテーブルを取得して下書きを重ねる」で確認し、必要なら理由を付けて削除し直してください。'};}
  if(status===409&&body?.code==='progressStarted')return{text:'当日進行が始まっているため、タイムテーブルは変更できません。下書きは保持していますが、保存はできません。'};
  if(status===409&&body?.code==='importNotAllowed')return{text:(body.reason==='history'?'このイベントは受付に入った履歴があるため、インポートを含む保存はできません。取り込んだ行を削除（またはキャンセル）してから保存してください。':'このイベントは現在インポートを含む保存ができません。取り込んだ行を削除してから保存してください。')+' 下書きは保持しています。'};
  if(status===409&&body?.code==='operationId'){ttSave.op=null;ttSave.sig=null;return{text:'保存の要求が競合しました。下書きは保持しています。もう一度保存してください。'};}
  if(status===409&&body&&typeof body.currentVersion==='string'){s.conflict=true;return{text:'タイムテーブルが他の操作で更新されています。下書きは保持しています（自動では上書きしません）。「最新のタイムテーブルを取得して下書きを重ねる」を押すと最新の内容に下書きを重ねて表示するので、確認してもう一度保存してください。'};}
  if(status===422)return{text:'保存済みのタイムテーブルを確認できないため保存できません。管理者へ確認してください。下書きは保持しています。'};
  if(status===429)return{text:'操作が多すぎます。しばらく待ってからもう一度お試しください。下書きは保持しています。'};
  return{unknown:true,text:'タイムテーブルを保存できたかどうかを確認できませんでした。保存済みの可能性があります。「保存結果を確認する」を押すと同じ内容で再送して確認します（保存済みなら二重には保存されません）。下書きは保持しています。'};}
 // 終了予定が開始日時より前になる組み合わせは保存しない（サーバーの検査：終了予定は保存済みの開始日時以降、概要の開始日時は終了予定以前）。
 function ttPreflight(){if(imKeys(tt.work).length&&!imPhaseOk())return 'フェーズ設定の読み込みが終わってから、インポートを含む編集を保存してください。下書きは保持しています。';const end=tt.work.settings.plannedEndAt;return end!==null&&Date.parse(end)<Date.parse(ttStart().scheduledDate)?'終了予定が開始日時より前になるため保存できません。基本設定の終了予定時刻か概要の開始日時を見直してください。下書きは保持しています。':null;}
 // 公開Spreadsheet URLの欄は、運用者が取込を有効にしていないとき隠す（QRQ17＝A）。確認できないとき（通信失敗・形式違い）は隠さず、送ったときのサーバーの案内に任せる。
 async function imSheetOption(m){try{const r=await fetch('/api/ui/events/'+encodeURIComponent(m.s.eventId)+'/timetable/import/options',{cache:'no-store',credentials:'same-origin'});if(!r.ok)return;const b=await r.json();if(im!==m||!b||typeof b!=='object'||Object.keys(b).join(',')!=='sheetImportEnabled'||typeof b.sheetImportEnabled!=='boolean'||b.sheetImportEnabled)return;const box=document.querySelector('#sheet-import');if(box)box.hidden=true;}catch{}}
 // ---- タイムテーブルのインポート（WP21 PR③）。採用mockの「未登録データを追加インポート」（CSVファイル／貼付け→検証・プレビュー→下書きへ追加）の最終DOMだけを使い、
 // 接続先は POST .../timetable/import/preview（プレビュー。サーバーは何も書かない）と、既存の POST .../timetable（保存。省略可能な import.keys を付ける）の2つだけ。
 // 「下書きへ追加」はメモリ上の下書きへ新規行（key 'imp-…'・imp:true）を足すだけで、保存は編集barの「変更を保存」。取込行を下書きから消す（削除・キャンセル）と keys から外れる。
 // 公開Spreadsheet URL取込（T42）：mockと同じ details（#sheet-url・#fetch-sheet）。ブラウザーからはGoogleへ接続せず、URLだけを POST .../timetable/import/sheet-preview へ送り、サーバーが取得して同じプレビューを返す
 // （サーバー側で無効なら409 sheetUnavailable）。取得したCSVはブラウザーへ返らない。端末ストレージは使わない。CSVの内容・URLはログへ出さない。
 let im=null,imEpoch=0;
 const imKeys=w=>w.rows.filter(r=>r.imp&&!r.id).map(r=>r.key);
 const IM_MAX=1048576;
 const imStatus={add:'追加','skip-existing':'スキップ：既存・重複','skip-assignee':'スキップ：担当者情報あり'};
 const imCode={columns:'列数がヘッダーと一致しません',kind:'KindはSong/Transitionです',title:'Titleは1〜200文字で入力してください',artist:'Artistは200文字以内で入力してください',duration:'Durationの形式（m:ss／h:mm:ss、範囲）が正しくありません',prep:'Prepの形式（m:ss／h:mm:ss、範囲）が正しくありません',parts:'Partsがイベントのパート名と一致しません（曲に1つ以上・重複なし・完全一致）'};
 const imBad={csv:'CSVの引用符の形式が正しくありません。',header:'ヘッダー行が正しくありません（必須列 Kind・Title・Duration。列名の重複は不可）。',rows:'データ行がない、または上限（300行・20列・セル1000文字）を超えています。',size:'CSVは1MB以下にしてください。',encoding:'CSVに使えない文字が含まれています。UTF-8形式で保存し直してください。'};
 // 取込できるのは、受付に入る前（履歴の判定はサーバーとプレビューで行う）のイベント。公開後でも取り込める（QTT14）ので、フェーズの種類は問わず、フェーズ設定の読込みが済んでいるかだけを見る。
 function imPhaseOk(){const p=phase;return !!p&&p.status==='ready'&&!!p.base;}
 const imOff=()=>!tt||tt.status!=='ready'||overviewSave.busy||!imPhaseOk();
 const imTitle=()=>!imPhaseOk()?'フェーズ設定の読み込みが終わってから使えます':'受付に入る前のイベントだけ取り込めます（公開後も可）。履歴の条件はプレビューで確認します';
 function imSync(){const b=document.querySelector('#import-open');if(!b||!tt||tt.status!=='ready')return;const off=imOff();b.disabled=off;b.title=imTitle();}
 function imShape(v,defs){
  if(!v||typeof v!=='object'||Object.keys(v).sort().join(',')!=='applicable,rows,summary,timetableVersion'||typeof v.applicable!=='boolean'||typeof v.timetableVersion!=='string'||!Array.isArray(v.rows)||v.rows.length>300)return false;
  const sm=v.summary;if(!sm||typeof sm!=='object'||Object.keys(sm).sort().join(',')!=='add,error,skip'||![sm.add,sm.skip,sm.error].every(n=>Number.isSafeInteger(n)&&n>=0))return false;
  const ids=new Set(defs.map(d=>d.id)),has=(o,k)=>Object.prototype.hasOwnProperty.call(o,k);
  return v.rows.every(r=>r&&typeof r==='object'&&Number.isSafeInteger(r.line)&&r.line>=1&&['add','skip-existing','skip-assignee','error'].includes(r.status)&&(r.title===null||typeof r.title==='string'&&r.title.length<=1000)&&(r.kind===null||['Song','Transition'].includes(r.kind))&&Object.keys(r).every(k=>['line','kind','title','status','code','add'].includes(k))&&(!has(r,'code')||r.code===null||typeof r.code==='string')&&(r.status==='add'||!r.add)&&(r.status!=='error'||typeof r.code==='string')
   &&(r.status!=='add'||r.add&&typeof r.add==='object'&&(r.add.kind==='Song'?Number.isSafeInteger(r.add.performanceSeconds)&&r.add.performanceSeconds>=1&&r.add.performanceSeconds<=86400&&(r.add.prepSeconds===null||Number.isSafeInteger(r.add.prepSeconds)&&r.add.prepSeconds>=0&&r.add.prepSeconds<=86400)&&typeof r.add.artist==='string'&&Array.isArray(r.add.parts)&&r.add.parts.length>0&&r.add.parts.every(x=>ids.has(x))&&new Set(r.add.parts).size===r.add.parts.length:r.add.kind==='Transition'&&Number.isSafeInteger(r.add.durationSeconds)&&r.add.durationSeconds>=0&&r.add.durationSeconds<=86400)&&typeof r.add.title==='string'&&r.add.title.length>=1&&r.add.title.length<=200));}
 // 下書きの行（既存・新規）と重複するかを、曲＝曲名＋アーティスト・進行＝名前（trim後の完全一致）で見直す。
 const imKey=(kind,title,artist)=>kind==='Song'?'S\u0000'+title.trim()+'\u0000'+artist.trim():'T\u0000'+title.trim();
 // 表示用の最終判定。サーバーの「追加」のうち下書きと重複するものは「スキップ：既存・重複」へ変える。
 function imJudge(m){const seen=new Set(m.s.work.rows.map(r=>imKey(r.kind,r.title,r.artist||'')));
  return m.result.rows.map(r=>{if(r.status!=='add')return{r,status:r.status,add:null};const k=imKey(r.add.kind,r.add.title,r.add.artist||'');if(seen.has(k))return{r,status:'skip-existing',add:null};seen.add(k);return{r,status:'add',add:r.add};});}
 function imOpen(){const s=tt,o=ttOptions,dialog=document.querySelector('#dialog');if(!s||s.status!=='ready'||!o||dialog.open||imOff())return;
  const epoch=++imEpoch;o.notice('未登録データを追加インポート','');dialog.dataset.timetableImport='true';
  const m=im={epoch,s,o,result:null,busy:false,error:''};
  document.querySelector('#modal-submit').textContent='下書きへ追加';document.querySelector('#modal-submit').disabled=true;const cancel=document.querySelector('#cancel');cancel.hidden=false;cancel.onclick=()=>dialog.close();
  document.querySelector('#dialog-body').innerHTML='<p><a href="/sample-import.csv" download="sample-import.csv" class="sample-csv">サンプルCSVをダウンロード</a></p><p class="tiny muted">UTF-8。Parts列はイベントで定義されたパート名に合わせて変更してください。</p>'
   +'<p class="tiny muted">非表示状態のみ利用可。既存行は変更せず、重複・担当者付き行はスキップします。</p>'+createLabel('CSVファイル',false,'import.file','UTF-8、1MB以下','<input id="import-file" type="file" accept=".csv,text/csv">')+createLabel('またはCSVを貼り付け',false,'import.csv','','<textarea id="import-text" placeholder="Kind,Title,Artist,Duration,Prep,Parts"></textarea>')
   +'<div id="sheet-import"><h3>Google Spreadsheetから読み込む</h3>'+createLabel('公開されたシートのURL',false,'import.sheetUrl','「リンクを知っている全員が閲覧可」のシート','<input id="sheet-url" type="url" autocomplete="off" placeholder="https://docs.google.com/spreadsheets/d/...">')+'<button type="button" id="fetch-sheet">URLから取得してプレビュー</button><p class="tiny muted">サーバーが取得します。公開設定のシートだけ取り込めます（Googleログインが必要なシートは不可）。</p></div><button type="button" id="parse-import">検証・プレビュー</button><div id="import-preview"></div><p class="tiny muted">追加すると下書きになります。最後に「変更を保存」で確定してください。</p>';
  fieldHelp(document.querySelector('#dialog-body'),()=>im&&im.epoch===epoch);
  const text=document.querySelector('#import-text');
  text.oninput=()=>imInvalidate(m);
  document.querySelector('#sheet-url').oninput=()=>imInvalidate(m);
  document.querySelector('#fetch-sheet').onclick=()=>imPreview(m,'sheet');
  imSheetOption(m);
  document.querySelector('#import-file').onchange=ev=>imFile(m,ev.target);
  document.querySelector('#parse-import').onclick=()=>imPreview(m);
  text.focus();}
 const imErr=t=>{const e=document.querySelector('#modal-error');if(e)e.textContent=t;};
 function imInvalidate(m){if(im!==m)return;m.result=null;document.querySelector('#modal-submit').disabled=true;document.querySelector('#import-preview')?.replaceChildren();imErr('');}
 async function imFile(m,input){const file=input.files&&input.files[0];if(!file||im!==m||m.busy)return;
  if(file.size>IM_MAX){input.value='';imInvalidate(m);imErr('CSVは1MB以下にしてください');return;}
  let text;try{text=new TextDecoder('utf-8',{fatal:true}).decode(await file.arrayBuffer());}catch{if(im!==m)return;input.value='';imInvalidate(m);imErr('CSV UTF-8 形式で保存し直してください');return;}
  if(im!==m)return;document.querySelector('#import-text').value=text;imInvalidate(m);}
 function imBusy(m,on){m.busy=on;for(const e of document.querySelectorAll('#import-file,#import-text,#parse-import,#sheet-url,#fetch-sheet'))e.disabled=on;document.querySelector('#modal-form')?.setAttribute('aria-busy',String(on));if(on)document.querySelector('#modal-submit').disabled=true;}
 async function imPreview(m,mode){if(im!==m||m.busy||tt!==m.s)return;const sheet=mode==='sheet',text=sheet?document.querySelector('#sheet-url').value.trim():document.querySelector('#import-text').value;
  if(sheet){if(!/^https:\/\/docs\.google\.com\/spreadsheets\/d\/[A-Za-z0-9_-]{20,100}/.test(text)||text.length>2000){imInvalidate(m);imErr('Google Spreadsheetの共有URL（https://docs.google.com/spreadsheets/d/…）を入力してください');return;}}
  else{
  if(text.trim()===''){imInvalidate(m);imErr('CSVを貼り付けるか、ファイルを選択してください');return;}
  if(new TextEncoder().encode(text).length>IM_MAX){imInvalidate(m);imErr('CSVは1MB以下にしてください');return;}}
  imInvalidate(m);imBusy(m,true);const epoch=m.epoch;let res;try{res=await overviewSend(m.s.eventId,JSON.stringify(sheet?{url:text}:{csv:text}),sheet?'timetable/import/sheet-preview':'timetable/import/preview',{});}catch{res={status:0};}
  if(im!==m||m.epoch!==epoch||tt!==m.s)return;imBusy(m,false);const {status,body}=res;
  if(status===401){const o=m.o;document.querySelector('#dialog').close();o.unauthorized?.();return;}
  if(status===200&&imShape(body,m.s.base.definitions)){
   if(body.timetableVersion!==m.s.base.timetableVersion){imErr('タイムテーブルが他の操作で更新されています。閉じて「最新のタイムテーブルを取得して下書きを重ねる」を押してから、もう一度取り込んでください。');return;}
   m.result=body;imRender(m);return;}
  imErr(imFail(status,body));}
 function imFail(status,body){
  if(status===400&&body?.code==='url')return 'Google Spreadsheetの共有URL（https://docs.google.com/spreadsheets/d/…）を入力してください。';
  if(status===400)return imBad[body?.code]||'CSVを受け付けられませんでした。';
  if(status===409&&body?.code==='sheetUnavailable')return '公開Spreadsheetの取込は、このサービスでは有効になっていません。CSVを貼り付けてください。';
  if(status===502&&body?.code==='sheetFetch')return {notPublic:'Spreadsheetを取得できませんでした。「リンクを知っている全員が閲覧可」の設定を確認してください。',tooLarge:'Spreadsheetが大きすぎます（1MB以下にしてください）。',notCsv:'Spreadsheetの内容をCSVとして読み取れませんでした。'}[body.reason]||'Spreadsheetへ接続できませんでした。時間をおいてもう一度お試しください。';
  if(status===403)return 'この操作はこのログイン状態では使用できません。';
  if(status===404)return 'イベントがないか、タイムテーブルを編集する権限がなくなりました。';
  if(status===409&&body?.code==='progressStarted')return '当日進行が始まっているため、タイムテーブルは変更できません。インポートはできません。';
  if(status===409&&body?.code==='importNotAllowed')return body.reason==='history'?'受付に入った履歴があるため、このイベントではインポートできません。':'このイベントは現在インポートできません。';
  if(status===422)return '保存済みのタイムテーブルを確認できないためインポートできません。管理者へ確認してください。';
  if(status===429)return '操作が多すぎます。しばらく待ってからもう一度お試しください。';
  return '取込の確認ができませんでした（通信できない、またはサーバーの応答が不正です）。もう一度お試しください。';}
 function imRender(m){const esc=m.o.esc,judged=imJudge(m),add=judged.filter(j=>j.status==='add').length,skip=judged.filter(j=>j.status.startsWith('skip')).length,err=judged.filter(j=>j.status==='error').length,room=300-m.s.work.rows.length;
  const label=j=>j.status==='error'?'エラー：'+(imCode[j.r.code]||'行の内容を確認してください'):imStatus[j.status];
  document.querySelector('#import-preview').innerHTML=`<div class="table-wrap"><table><thead><tr><th>行</th><th>曲・進行名</th><th>結果</th></tr></thead><tbody>${judged.map(j=>`<tr><td>${j.r.line}</td><td>${esc(j.r.title??'')}</td><td>${esc(label(j))}</td></tr>`).join('')}</tbody></table></div><p class="tiny muted" id="import-summary" role="status">追加 ${add}件・スキップ ${skip}件・エラー ${err}件</p>`;
  const ok=add>0&&err===0&&m.result.applicable&&add<=room;m.add=ok?judged.filter(j=>j.status==='add').map(j=>j.add):null;
  imErr(err?'エラーを修正してプレビューを確認してください':add>room?ttFixed.rows+'（取込後の合計が300件を超えます）':add===0?'追加できる行がありません':'');
  document.querySelector('#modal-submit').disabled=!ok;}
 function imSubmit(){const m=im,s=tt;if(!document.querySelector('#dialog').open||!m||m.busy||!s||m.s!==s||s.status!=='ready'||overviewSave.busy||!m.result||!m.add||!m.add.length)return;
  if(imOff()){imErr('インポートは非表示フェーズのときだけ使えます。');return;}
  if(s.work.rows.length+m.add.length>300){imErr(ttFixed.rows);return;}
  const dialog=document.querySelector('#dialog'),n=m.add.length,rows=m.add.map(a=>a.kind==='Song'?{key:'imp-'+createUuid(),imp:true,kind:'Song',title:a.title,artist:a.artist,seconds:a.performanceSeconds,prep:a.prepSeconds,icon:null,parts:[...a.parts],baseParts:[],locked:[]}:{key:'imp-'+createUuid(),imp:true,kind:'Transition',title:a.title,artist:'',seconds:a.durationSeconds,prep:null,icon:null,parts:[],baseParts:[],locked:[]});
  s.work.rows.push(...rows);dialog.close();ttTouched(r=>r.querySelector('#import-open'));overviewNote={text:n+'件を下書きへ追加しました。内容を確認して、最後に「変更を保存」で確定してください。',error:false};overviewPaint();}
 function imClose(){const m=im;im=null;imEpoch++;if(!m)return;const d=document.querySelector('#dialog');if(d)delete d.dataset.timetableImport;document.querySelector('#modal-form')?.removeAttribute('aria-busy');const c=document.querySelector('#cancel');if(c){c.onclick=null;c.disabled=false;}const b=document.querySelector('#import-open');if(b&&!b.disabled)b.focus();}

 // 開始を終了予定（保存済み）より後ろへ動かす概要の保存は、先に終了予定を動かすタイムテーブルの保存が済んでいないと400になる。この組み合わせだけ、タイムテーブルを先に送る。
 // 自動判定から手動（公開中のフェーズ）へ切り替えながら開催日時も変えるときは、フェーズを先に送る。概要を先に送ると、保存前の自動判定のまま開催日時が未来になり、「非表示へ戻る」と断られる（保存後はどちらも非表示にならない）。手動へ切り替えた後なら、開催日時の変更は手動のフェーズのまま通る。
 const phaseFirst=(d,p)=>!!d&&!!p&&'scheduledDate' in d.edits&&p.base.mode==='auto'&&p.work.mode==='manual';
 const ttFirst=(d,t)=>!!d&&!!t&&'scheduledDate' in d.edits&&t.base.settings.plannedEndAt!==null&&Date.parse(d.edits.scheduledDate)>Date.parse(t.base.settings.plannedEndAt);

 // ---- イベント設問（WP13 PR②）。採用mockの「イベント設問」区画（追加・編集・使用停止／再開・並べ替え・削除・回答一覧）と設問の追加／編集モーダル（質問文・回答形式・必須回答・集計の公開・本文の公開）の最終DOMだけを使い、保存は製品API（GET .../questions/editor・POST .../questions）だけ。
 // 操作はすべてメモリ上の下書きで、確定は編集barの「変更を保存」（概要→フェーズ→タイムテーブル→設問の順。設問は常に最後に別の要求で送る）。
 // 回答形式は作成後に変更できない。回答がある設問は削除できない（使用停止を使う）。集計の公開は初期値が非公開で、本文の公開は「自由記述かつ集計公開」のときだけ選べる。
 // 設問の編集用取得・保存は回答の値・回答者を扱わない。回答一覧（管理者のみ）は別の製品API（GET .../questions/answers）を手動の「最新を取得」だけで呼ぶ（下の ans*）。質問文は常に文字として表示する（HTMLとして実行しない）。端末ストレージは使わない。
 let qs=null,qsOptions=null,qsModal=null,qsEpoch=0;const qsSave={unknown:false,op:null,sig:null};
 const qsFixed={text:'質問文は1〜200文字で入力してください（前後の空白は除き、改行・制御文字は使えません）。',count:'設問は合計50件までです。'};
 const qsServerFixed={text:qsFixed.text,count:qsFixed.count,type:'回答形式を確認してください（作成後に回答形式は変更できません）。',publicText:'本文の公開は、自由記述の設問だけ選べます。',
  questionId:'設問の指定を確認してください（他の編集で設問が変わった可能性があります）。「最新の設問を取得して下書きを重ねる」で確認できます。',
  questions:'入力内容を確認してください。',deleted:'入力内容を確認してください。',operationId:'入力内容を確認してください。',expectedVersion:'入力内容を確認してください。',body:'入力内容を確認してください。'};
 const qsKeys='questionVersion,questions',qsItemKeys='disabled,hasAnswers,id,public,publicText,required,text,type';
 // 編集用取得（GET .../questions/editor）と保存の成功応答は同じ形。余分・不足・型違いは受けない（回答の値・回答者は含まれない）。
 function qsValid(v){if(!v||typeof v!=='object'||Object.keys(v).sort().join(',')!==qsKeys||typeof v.questionVersion!=='string'||!/^[0-9a-f]{64}$/.test(v.questionVersion)||!Array.isArray(v.questions)||v.questions.length>50)return false;
  const ids=new Set();return v.questions.every(q=>{if(!q||typeof q!=='object'||Object.keys(q).sort().join(',')!==qsItemKeys||typeof q.id!=='string'||!q.id||q.id.length>128||ids.has(q.id)||typeof q.text!=='string'||!q.text||q.text.length>200||!['YesNo','Text'].includes(q.type)||![q.required,q.disabled,q.public,q.publicText,q.hasAnswers].every(b=>typeof b==='boolean')||q.publicText&&q.type!=='Text')return false;ids.add(q.id);return true;});}
 // 下書き（work）＝削除しない既存設問全件＋新規（key。id は null）の完全な一覧（保存後の並び）と、削除する既存設問のID。hasAnswers＝削除ボタンの事前判定（最終判断はサーバー）。
 const qsRowOf=q=>({id:q.id,text:q.text,type:q.type,required:q.required,disabled:q.disabled,public:q.public,publicText:q.publicText,hasAnswers:q.hasAnswers});
 const qsFromBase=b=>({questions:b.questions.map(qsRowOf),deleted:[]});
 const qsRef=q=>q.id?'id:'+q.id:'key:'+q.key;
 const qsNorm=w=>JSON.stringify({q:w.questions.map(q=>[qsRef(q),q.text,q.type,q.required,q.disabled,q.public,q.publicText]),d:[...w.deleted].sort()});
 const qsDirty=()=>!!qs&&qs.status==='ready'&&qsNorm(qs.work)!==qsNorm(qsFromBase(qs.base));
 function qsReset(){if(qs){qs.controller?.abort();qs.ans?.controller?.abort();}qs=null;qsModal=null;qsEpoch++;qsSave.unknown=false;qsSave.op=null;qsSave.sig=null;
  const d=document.querySelector('#dialog');if(d?.open&&d.dataset.questionEditor==='true')d.close();}
 // 取得し直した最新（nb）へ、旧下書き（ow。旧base＝ob）の変更だけを重ねる（編集した既存・新規・削除・並び順）。存在しない対象は落とし、回答が付いた設問の削除は取り消す。
 function qsRebase(ob,ow,nb){const w=qsFromBase(nb),o=qsFromBase(ob),sig=q=>JSON.stringify([q.text,q.required,q.disabled,q.public,q.publicText]);
  for(const q of ow.questions){if(!q.id)continue;const before=o.questions.find(x=>x.id===q.id),target=w.questions.find(x=>x.id===q.id);
   if(!target&&before&&sig(before)!==sig(q))(w.lostEdits||(w.lostEdits=[])).push(q.text||before.text); // ほかの人が削除した設問への編集は、削除を優先して反映しない（設問文を知らせる）
   if(target&&before&&sig(before)!==sig(q)){for(const k of ['text','required','disabled','public'])if(before[k]!==q[k])target[k]=q[k];if(before.publicText!==q.publicText)target.publicText=target.type==='Text'&&q.publicText;}} // 自分が変えた項目だけ重ねる
  for(const id of ow.deleted){const i=w.questions.findIndex(x=>x.id===id);if(i>=0&&!w.questions[i].hasAnswers){w.questions.splice(i,1);w.deleted.push(id);}else if(i>=0)(w.lostEdits||(w.lostEdits=[])).push((o.questions.find(x=>x.id===id)?.text||'設問')+'の削除（回答が付いたため）');}
  const kept=ow.questions.filter(q=>q.id&&w.questions.some(x=>x.id===q.id)).map(q=>q.id),was=o.questions.filter(q=>kept.includes(q.id)).map(q=>q.id);
  if(JSON.stringify(kept)!==JSON.stringify(was)){const rank=new Map(kept.map((id,i)=>[id,i])),mine=w.questions.filter(q=>rank.has(q.id)).sort((a,b)=>rank.get(a.id)-rank.get(b.id)),others=w.questions.filter(q=>!rank.has(q.id));w.questions=[...mine,...others];}
  ow.questions.forEach((q,i)=>{if(q.id)return;const prev=ow.questions[i-1],at=prev?w.questions.findIndex(x=>qsRef(x)===qsRef(prev)):-1;w.questions.splice(at>=0?at+1:(prev?w.questions.length:0),0,{...q});});
  return w;}
 function qsMount(v,options){qsOptions=options;const left=document.querySelector('.event-layout > div');if(!left)return;
  const section=document.createElement('section');section.className='panel';section.id='question-section';left.append(section);
  if(!qs||qs.scope!==overviewScope){const s=qs={scope:overviewScope,eventId:v.id,status:'loading',base:null,work:null,error:'',controller:null,conflict:false,ans:{status:'idle',data:null,error:'',controller:null},ansOpen:false};qsFetch(s);}else qsPaint();}
 async function qsFetch(s,{keep=false,quiet=false}={}){
  s.controller?.abort();const c=s.controller=new AbortController(),live=()=>qs===s&&s.controller===c;
  if(!keep){s.status='loading';qsPaint();}
  try{const r=await fetch('/api/ui/events/'+encodeURIComponent(s.eventId)+'/questions/editor',{cache:'no-store',credentials:'same-origin',signal:c.signal});if(!live())return;
   if(r.status===401){qsOptions?.unauthorized?.();return;}
   if(!r.ok){if(!keep){s.status='error';s.error=r.status===403||r.status===404?'イベント設問の編集内容を表示できません。イベントがないか、管理権限がなくなった可能性があります。':'イベント設問の編集内容を読み込めませんでした。';qsPaint();}else if(!quiet){overviewNote={text:'最新の設問を取得できませんでした。下書きは保持しています。',error:true};overviewPaint();}return;}
   const text=await r.text();if(text.length>1048576)throw Error('questions');const v=JSON.parse(text);if(!live())return;if(!qsValid(v)){if(!keep){s.status='error';s.error='イベント設問の編集内容の形式が正しくないため、編集を開けません。再読み込みしてください。';qsPaint();}else if(!quiet){overviewNote={text:'最新の設問の形式が正しくないため反映できません。下書きは保持しています。',error:true};overviewPaint();}return;}
   if(keep&&s.work){s.work=qsRebase(s.base,s.work,v);s.base=v;s.conflict=false;const lost=s.work.lostEdits||[];delete s.work.lostEdits;if(!quiet)overviewNote={text:'最新の設問を取得し、下書きを重ねました。'+(lost.length?'反映していない編集があります：'+lost.slice(0,5).map(x=>'「'+x+'」').join('')+(lost.length>5?'ほか'+(lost.length-5)+'件':'')+'（ほかの人が削除した設問、または回答が付いた設問の削除）。必要ならやり直してください。':'')+'内容を確認してから保存してください。',error:!!lost.length};}else{s.base=v;s.work=qsFromBase(v);}
   s.status='ready';qsPaint();
  }catch{if(!live())return;if(!keep){s.status='error';s.error='イベント設問の編集内容を読み込めませんでした。';qsPaint();}else if(!quiet){overviewNote={text:'最新の設問を取得できませんでした。下書きは保持しています。',error:true};overviewPaint();}}}
 function qsInner(){const s=qs,esc=qsOptions.esc;
  if(s.status==='loading')return '<h2>イベント設問</h2><p id="question-status" class="tiny muted" role="status">イベント設問の編集内容を読み込んでいます。</p>';
  if(s.status==='error')return `<h2>イベント設問</h2><p id="question-status" class="tiny muted" role="alert">${esc(s.error)} <button type="button" id="question-retry" class="compact">再読み込み</button></p>`;
  const lock=overviewSave.busy?' disabled':'',list=s.work.questions,n=list.length;
  const items=list.map((q,i)=>{const ref=qsRef(q),info=[q.type==='YesNo'?'YES / NO':'自由記述',q.required?'必須':'任意',q.disabled?'停止中':'使用中',[q.public?'集計を公開':'',q.publicText?'本文を公開':''].filter(Boolean).join('・')||'非公開'];if(q.hasAnswers)info.push('回答あり（削除不可。使用停止を利用）');if(!q.id)info.push('新規（未保存）');
   return `<div class="question-definition" data-question-ref="${esc(ref)}"><strong>${esc(q.text)}</strong><small>${esc(info.join(' · '))}</small><div class="actions"><button type="button" data-question-edit="${esc(ref)}" class="compact"${lock}>編集</button><button type="button" data-question-toggle="${esc(ref)}" class="compact"${lock}>${q.disabled?'再開':'使用停止'}</button><button type="button" data-question-move="${i},-1" class="compact"${i===0||lock?' disabled':''}>↑</button><button type="button" data-question-move="${i},1" class="compact"${i===n-1||lock?' disabled':''}>↓</button><button type="button" data-question-delete="${esc(ref)}" class="compact danger"${q.hasAnswers||lock?' disabled':''}${q.hasAnswers?' title="回答があるため削除できません。使用停止を利用してください。"':''}>削除</button></div></div>`;}).join('');
  return `<h2>イベント設問</h2><button id="add-question" class="compact"${lock}>＋ 設問を追加</button>${s.conflict?`<div class="actions"><button type="button" id="question-reload" class="compact"${lock}>最新の設問を取得して下書きを重ねる</button></div>`:''}${items||'<p class="muted tiny">パート申込み時に回答する設問を追加できます。</p>'}<div class="answer-list-section"><h3>回答一覧（管理者のみ）</h3><div id="question-answer-list">${ansInner(s)}</div></div><p class="tiny muted" id="question-scope">設問 ${n} / 50件。変更は最後の保存で確定します（設問は概要・フェーズ・タイムテーブルの後に別の通信で送ります）。回答形式は作成後に変更できません。回答がある設問は削除できないので、使用停止にして新しい設問を追加してください。使用停止にすると公開の回答状況から隠れ、再開すると戻ります。回答一覧は担当管理者と全体管理者だけが「最新を取得」で表示でき、取得は監査ログに記録されます（保存した設問の回答だけで、下書きの変更は反映しません）。公開集計の即時更新はこの区画では扱いません。</p>`;}
 function qsPaint(focus){const root=document.querySelector('#question-section');if(!root||!qs||!qsOptions)return;root.innerHTML=qsInner();qsBind(root);overviewPaint();if(focus)focus(root)?.focus();}
 function qsTouched(focus){qsSave.unknown=false;overviewNote=null;qsPaint(focus);}
 function qsBind(root){const s=qs;if(s.status==='error'){root.querySelector('#question-retry').onclick=()=>qsFetch(s);return;}if(s.status!=='ready')return;
  ansBind(root.querySelector('#question-answer-list'),s);
  const find=ref=>s.work.questions.find(x=>qsRef(x)===ref),sel=(r,attr,ref)=>[...r.querySelectorAll('['+attr+']')].find(x=>x.getAttribute(attr)===ref);
  root.querySelector('#add-question').onclick=()=>qsOpen(null);
  const reload=root.querySelector('#question-reload');if(reload)reload.onclick=()=>{if(!overviewSave.busy)qsFetch(s,{keep:true});};
  for(const b of root.querySelectorAll('[data-question-edit]'))b.onclick=()=>qsOpen(b.dataset.questionEdit);
  for(const b of root.querySelectorAll('[data-question-toggle]'))b.onclick=()=>{const q=find(b.dataset.questionToggle);if(overviewSave.busy||!q)return;q.disabled=!q.disabled;qsTouched(r=>sel(r,'data-question-toggle',b.dataset.questionToggle));};
  for(const b of root.querySelectorAll('[data-question-move]'))b.onclick=()=>{if(overviewSave.busy||b.disabled)return;const [i,n]=b.dataset.questionMove.split(',').map(Number),list=s.work.questions;if(i+n<0||i+n>=list.length)return;[list[i],list[i+n]]=[list[i+n],list[i]];qsTouched(r=>r.querySelector(`[data-question-move="${i+n},${n}"]:not(:disabled)`)||r.querySelector(`[data-question-move="${i+n},${-n}"]:not(:disabled)`));};
  for(const b of root.querySelectorAll('[data-question-delete]'))b.onclick=()=>{const q=find(b.dataset.questionDelete);if(overviewSave.busy||b.disabled||!q||q.hasAnswers)return;s.work.questions=s.work.questions.filter(x=>x!==q);if(q.id&&!s.work.deleted.includes(q.id))s.work.deleted.push(q.id);qsTouched(r=>r.querySelector('#add-question'));};}
 // 設問の追加／編集モーダル（採用mockの項目：質問文・回答形式〔作成後は変更不可〕・必須回答・回答数と回答者の公開・自由記述の回答本文の公開）。「下書きに反映」は下書きにするだけで、保存はしない。
 function qsOpen(ref){const s=qs,o=qsOptions,dialog=document.querySelector('#dialog');if(!s||s.status!=='ready'||!o||overviewSave.busy||dialog.open)return;
  const q=ref?s.work.questions.find(x=>qsRef(x)===ref):null;if(ref&&!q)return;const esc=o.esc,epoch=++qsEpoch;
  o.notice(q?'設問を編集':'設問を追加','');dialog.dataset.questionEditor='true';qsModal={epoch,ref,original:q?{...q}:null};
  document.querySelector('#modal-submit').textContent='下書きに反映';document.querySelector('#cancel').hidden=false;document.querySelector('#cancel').onclick=()=>dialog.close();
  const inline=(text,required,key,field,hide)=>`<label class="inline"><span class="compact-caption">${text}<span class="field-status${required?' required':''}"${hide?' hidden':''}>${required?'必須':'任意'}</span></span>${field}<span class="field-help" data-help-key="${key}" data-extra-text=""><button type="button" class="help-button" aria-label="入力説明を表示">?</button><span class="help-text" role="tooltip"></span></span></label>`;
  const body=document.querySelector('#dialog-body');body.innerHTML=createLabel('質問文',true,'question.text','',`<input name="text" maxlength="200" required value="${esc(q?q.text:'')}">`)+
   createLabel('回答形式',false,'question.type','',`<select name="type"${q?' disabled':''}><option value="YesNo">YES / NO</option><option value="Text"${q&&q.type==='Text'?' selected':''}>自由記述</option></select>`)+
   inline('必須回答',true,'question.required',`<input type="checkbox" name="required"${q&&q.required?' checked':''}>`)+
   '<p class="tiny muted">回答形式は作成後に変更できません。回答がある設問は削除せず使用停止にできます。</p>'+
   inline('回答数と回答者をイベント閲覧者に公開',false,'question.public',`<input type="checkbox" name="Public"${q&&q.public?' checked':''}>`)+
   '<p class="tiny muted">初期値は非公開。自由記述は回答件数と回答者だけを公開し、回答本文は公開しません。</p>'+
   inline('自由記述の回答本文を公開する',false,'question.publicText',`<input name="PublicText" type="checkbox"${q&&q.publicText?' checked':''}>`,true)+
   '<p class="tiny muted">回答本文は、この許可を明示した設問だけ内容別グラフに表示します。既存の公開設問も初期値は本文非公開です。自由記述で、回答数と回答者を公開するときだけ選べます。</p>';
  const field=name=>body.querySelector('[name="'+name+'"]'),sync=()=>{const type=q?q.type:field('type').value,allowed=type==='Text',pt=field('PublicText');pt.disabled=!allowed;if(!allowed)pt.checked=false;};
  field('type').addEventListener('change',sync);field('Public').addEventListener('change',sync);sync();
  body.addEventListener('input',()=>{const e=document.querySelector('#modal-error');if(e)e.textContent='';});
  fieldHelp(body,()=>qsModal&&qsModal.epoch===epoch);
  field('text').focus();}
 // 「下書きに反映」：入力を検査し（項目別の固定文言。入力値はエコーしない）、問題なければ下書きへ。
 function qsApply({close}){const m=qsModal,s=qs;if(!m||!s||s.status!=='ready'||overviewSave.busy)return;const error=document.querySelector('#modal-error');if(error)error.textContent='';
  const f=name=>document.querySelector('#dialog-body [name="'+name+'"]'),o=m.original;let v;
  try{const text=ttText(f('text').value,1);if(text===null)throw Error(qsFixed.text);
   if(!o&&s.work.questions.length>=50)throw Error(qsFixed.count);
   const type=o?o.type:f('type').value;if(!['YesNo','Text'].includes(type))throw Error(qsServerFixed.type);
   const pub=f('Public').checked;v={text,type,required:f('required').checked,public:pub,publicText:type==='Text'&&f('PublicText').checked};}
  catch(e){if(error)error.textContent=e.message;return;}
  let ref;if(o){const target=s.work.questions.find(x=>qsRef(x)===m.ref);if(!target){if(error)error.textContent='この設問は最新の取得で変更されました。閉じて開き直してください。';return;}Object.assign(target,v);ref=qsRef(target);}
  else{const row={key:'k-'+createUuid(),id:null,...v,disabled:false,hasAnswers:false};s.work.questions.push(row);ref=qsRef(row);}
  qsTouched(r=>[...r.querySelectorAll('[data-question-edit]')].find(x=>x.dataset.questionEdit===ref)||r.querySelector('#add-question'));close();}
 function closeQuestion(){const m=qsModal;overviewTip?.remove();overviewTip=null;if(!m)return;qsModal=null;qsEpoch++;
  const root=document.querySelector('#question-section');if(root&&qs&&qs.status==='ready'){const el=m.ref?[...root.querySelectorAll('[data-question-edit]')].find(x=>x.dataset.questionEdit===m.ref):null;(el||root.querySelector('#add-question'))?.focus();}}
 function qsPayload(s){const w=s.work;return{expectedVersion:s.base.questionVersion,questions:w.questions.map(q=>({id:q.id||null,text:q.text,type:q.type,required:q.required,disabled:q.disabled,public:q.public,publicText:q.publicText})),deleted:[...w.deleted]};}
 // 設問の保存。結果不明のときは同じoperationId・同じ内容（版を含む）で再送する（サーバーは保存済みなら200で現在の状態を返し、二重に保存しない）。内容を変えたら新しいoperationId。
 async function qsStep(s,cache){const payload=qsPayload(s),sig=JSON.stringify(payload);if(!qsSave.op||qsSave.sig!==sig){qsSave.op=createUuid();qsSave.sig=sig;}
  let result;try{result=await overviewSend(s.eventId,JSON.stringify({operationId:qsSave.op,...payload}),'questions',cache);}catch{result={status:0};}
  if(qs!==s)return{aborted:true};
  const {status,body}=result;
  if(status===200&&qsValid(body)){s.base=body;s.work=qsFromBase(body);s.conflict=false;qsSave.op=null;qsSave.sig=null;return{ok:true};}
  if(status===401)return{unauthorized:true};
  if(status===400)return{text:(qsServerFixed[body?.code]||qsServerFixed.body)+' 下書きは保持しています。設問の区画で内容を確認して、もう一度保存してください。'};
  if(status===403)return{text:'この操作はこのログイン状態では使用できません。下書きは保持しています。'};
  if(status===404)return{text:'イベントがないか、設問を編集する権限がなくなりました。下書きは保持しています。イベント一覧で確認してください。'};
  if(status===409&&body?.code==='questionAnswered'){s.conflict=true;return{text:'回答がある設問は削除できません（他の操作で回答が付いた可能性があります）。使用停止にして新しい設問を追加してください。下書きは保持しています。「最新の設問を取得して下書きを重ねる」で最新の回答状況を確認してください。'};}
  if(status===409&&body?.code==='operationId'){qsSave.op=null;qsSave.sig=null;return{text:'保存の要求が競合しました。下書きは保持しています。もう一度保存してください。'};}
  if(status===409&&body&&typeof body.currentVersion==='string'){s.conflict=true;return{text:'設問が他の操作で更新されています。下書きは保持しています（自動では上書きしません）。「最新の設問を取得して下書きを重ねる」を押すと最新の内容に下書きを重ねて表示するので、確認してもう一度保存してください。'};}
  if(status===422)return{text:'保存済みのイベントを確認できないため保存できません。管理者へ確認してください。下書きは保持しています。'};
  if(status===429)return{text:'操作が多すぎます。しばらく待ってからもう一度お試しください。下書きは保持しています。'};
  return{unknown:true,text:'設問を保存できたかどうかを確認できませんでした。保存済みの可能性があります。「保存結果を確認する」を押すと同じ内容で再送して確認します（保存済みなら二重には保存されません）。下書きは保持しています。'};}

 // ---- イベント設問の回答一覧（管理者のみ）。設問区画（qsInner）の「回答一覧」へ描画する。
 // 回答一覧（管理者のみ）。製品API（GET .../questions/answers）だけを手動の「最新を取得」で呼ぶ（自動再取得しない。取得のたびに監査へ記録されるが、同じ管理者・同じイベントの10分以内は増えない）。
 // 回答者の現在の表示名と回答内容を表示する（利用者の決定。メール・内部IDは応答に含まれない）。回答は常に esc 経由の文字として表示し、HTMLとして実行しない。端末ストレージへは保存せず、メモリ上だけに持つ（編集modeを離れると消える）。取得失敗は区画内の表示と再試行だけで、設問の下書きには触れない。
 const ansKeys='questions,truncated',ansQKeys='answers,disabled,text,truncated,type',ansAKeys='at,displayName,userId,value';
 function ansValid(v){if(!v||typeof v!=='object'||Object.keys(v).sort().join(',')!==ansKeys||typeof v.truncated!=='boolean'||!Array.isArray(v.questions)||v.questions.length>50)return false;let total=0;
  return v.questions.every(q=>{if(!q||typeof q!=='object'||Object.keys(q).sort().join(',')!==ansQKeys||typeof q.text!=='string'||!q.text||q.text.length>200||!['YesNo','Text'].includes(q.type)||typeof q.disabled!=='boolean'||typeof q.truncated!=='boolean'||!Array.isArray(q.answers)||q.answers.length>200)return false;total+=q.answers.length;
   return q.answers.every(a=>a&&typeof a==='object'&&Object.keys(a).sort().join(',')===ansAKeys&&(a.at===null||typeof a.at==='string'&&/^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}Z$/.test(a.at))&&(a.displayName===null||typeof a.displayName==='string'&&a.displayName.length>=1&&a.displayName.length<=64)&&typeof a.userId==='string'&&a.userId.length>=1&&a.userId.length<=64&&typeof a.value==='string'&&a.value.length>=1&&a.value.length<=501&&(q.type!=='YesNo'||a.value==='YES'||a.value==='NO'));})&&total<=1000;}
 function ansInner(s){const a=s.ans,esc=qsOptions.esc,busy=a.status==='loading';
  const head=`<p class="muted tiny">回答者の表示名と回答を、担当管理者と全体管理者だけに表示します。メールアドレスは表示しません。取得は監査ログに「回答一覧の閲覧」として記録されます（同じイベントの10分以内の再取得は増えません）。自動では更新しないので、必要なときに取得してください。</p><div class="actions"><button type="button" id="answers-fetch" class="compact"${busy?' disabled':''}>最新を取得</button></div>`;
  if(a.status==='idle')return head+'<p id="answers-status" class="tiny muted" role="status">「最新を取得」を押すと回答一覧を表示します。</p>';
  if(busy)return head+'<p id="answers-status" class="tiny muted" role="status">回答一覧を取得しています。</p>';
  if(a.status==='error')return head+`<p id="answers-status" class="tiny muted" role="alert">${esc(a.error)} <button type="button" id="answers-retry" class="compact">再試行</button></p>`;
  const d=a.data,m=d.questions.reduce((n,q)=>n+q.answers.length,0);
  const body=d.questions.map(q=>`<article class="comment" data-answer-question><strong>${esc(q.text)}</strong>${q.disabled?' <small class="muted">（停止中）</small>':''}${q.answers.map(x=>`<p><span class="answer-person">${x.displayName===null?'<span class="muted">（表示名なし）</span>':esc(x.displayName)}</span>：<span class="answer-value" style="white-space:pre-wrap">${esc(x.value)}</span>${x.at?` <small class="muted">${esc(x.at.slice(0,16).replace('T',' '))} UTC</small>`:''}</p>`).join('')||'<p class="muted tiny">回答はありません。</p>'}${q.truncated?'<p class="tiny muted">件数が多いため、新しい回答の一部だけを表示しています。</p>':''}</article>`).join('')||'<p class="muted tiny">設問がありません。</p>';
  return head+`<p id="answers-status" class="tiny muted" role="status">回答一覧を取得しました（${d.questions.length}設問・${m}件）。${d.truncated?'件数が多いため、一部の回答だけを表示しています。':''}</p>`+body;}
 function ansPaint(s){const box=document.querySelector('#question-answer-list');if(!box||qs!==s||!qsOptions)return;box.innerHTML=ansInner(s);ansBind(box,s);}
 function ansBind(box,s){for(const b of box.querySelectorAll('#answers-fetch,#answers-retry'))b.onclick=()=>ansFetch(s);}
 async function ansFetch(s){const a=s.ans;if(a.status==='loading')return;a.controller?.abort();const c=a.controller=new AbortController(),live=()=>qs===s&&a.controller===c;a.status='loading';ansPaint(s);
  const fail=text=>{a.status='error';a.data=null;a.error=text;ansPaint(s);};
  try{const r=await fetch('/api/ui/events/'+encodeURIComponent(s.eventId)+'/questions/answers',{cache:'no-store',credentials:'same-origin',signal:c.signal});if(!live())return;
   if(r.status===401){qsOptions?.unauthorized?.();return;}
   if(!r.ok){fail(r.status===403||r.status===404?'回答一覧を表示できません。イベントがないか、管理権限がなくなった可能性があります。':r.status===429?'短時間に取得しすぎました。しばらくしてからお試しください。':'回答一覧を読み込めませんでした。');return;}
   const text=await r.text();if(text.length>4194304)throw Error('answers');const v=JSON.parse(text);if(!live())return;
   if(!ansValid(v)){fail('回答一覧の形式が正しくないため表示しません。');return;}
   a.data=v;a.status='ready';ansPaint(s);
  }catch{if(!live())return;fail('回答一覧を読み込めませんでした。');}}
 // ---- 管理者による登録の解除（WP16 PR④）。POST /api/ui/events/{id}/releases（演奏枠の解除・観覧申込みの削除）へ接続する。
 // 編集モードの下書き（メモリだけ）：登録済みの枠を選んで「登録解除」→理由モーダル→下書きのbatchへ。観覧申込みは行ごとの「申込みを削除」→同じ理由モーダル。
 // 確定は編集barの「変更を保存」（概要→フェーズ→タイムテーブル→設問→登録の解除→担当管理者。解除は担当管理者より前＝自己解除で権限を失う前）。
 // 要求の slots は {枠ID:画面が見ていた登録者ID}。登録者が画面と違う枠があるとサーバーは全件拒否の409 assignmentChanged。結果不明は同じoperationId・同じ内容で再送する。
 // 画面・通信・監査へ名前・メールを出さない（理由は管理者が入力した本文だけをその管理者の画面へ表示し、APIの応答には含まれない）。端末ストレージは使わない。
 // 登録者がいる曲の理由付き削除は、タイムテーブルの編集（ttReasonApply）で同じ理由の検査（rlReason）・理由モーダルを使い、保存はタイムテーブルの保存要求（releases）に載せる。管理者による代理登録は未接続のまま。
 let rl=null,rlOptions=null,rlModal=null,rlEpoch=0;const rlSave={unknown:false,op:null,sig:null,done:null};
 const rlFixed={empty:'理由を入力してください。',long:'理由は500文字以内で入力してください。',chars:'理由に使えない文字（改行・タブ以外の制御文字）が含まれています。',batches:'解除の下書きは20件までです。いったん保存してから続けてください。',targets:'解除の対象は100件までです。いったん保存してから続けてください。'};
 const rlDirty=()=>!!rl&&rl.batches.length>0;
 const rlTargets=s=>s.batches.reduce((n,b)=>n+b.slots.length+b.spectators.length,0);
 const rlDrafted=(s,id)=>s.batches.some(b=>b.slots.some(x=>x[0]===id));
 const rlSpecDrafted=(s,u)=>s.batches.some(b=>b.spectators.includes(u));
 function rlReset(){rl=null;rlModal=null;rlEpoch++;rlSave.unknown=false;rlSave.op=null;rlSave.sig=null;rlSave.done=null;
  const d=document.querySelector('#dialog');if(d?.open&&d.dataset.releaseEditor==='true')d.close();}
 function rlSync(v,options){rlOptions=options;const key=options.userId+'|'+v.id;if(!rl||rl.key!==key){rlReset();rl={key,eventId:v.id,picked:new Map(),batches:[],note:null,v};}rl.v=v;rlRebase(rl,v);}
 // 取得し直した最新（v）に合わせる。登録者が変わった・既に空いた枠、既にない観覧申込みは、選択と下書きから外して理由を示す（自動で別の人の登録を解除しない）。
 function rlRebase(s,v){const lost=[],owner=id=>{const x=v.slots.find(y=>y.id===id);return x&&typeof x.userId==='string'?x.userId:null;},spec=new Set(Array.isArray(v.managedSpectators)?v.managedSpectators.map(m=>m.userId):[]);
  for(const [id,u] of [...s.picked])if(owner(id)!==u)s.picked.delete(id);
  for(const b of s.batches){const keep=b.slots.filter(x=>owner(x[0])===x[1]);for(const x of b.slots)if(!keep.includes(x))lost.push(enLabel(v,x[0])||'枠');b.slots=keep;const sp=b.spectators.filter(u=>spec.has(u));if(sp.length!==b.spectators.length)lost.push('観覧のみの申込み');b.spectators=sp;}
  s.batches=s.batches.filter(b=>b.slots.length||b.spectators.length);
  if(lost.length)s.note='最新の状況に合わせ、解除の下書きから外しました（登録者が変わった、既に解除済み、または申込みがありません）：'+lost.join('、');}
 function rlCell(x,label,esc){const s=rl,drafted=rlDrafted(s,x.id),pressed=s.picked.has(x.id)||drafted;
  return `<span class="assigned-profile"><button type="button" class="cell occupied${x.isOwn?' mine':''}${pressed?' release':''}" data-slot="${esc(x.id)}"${drafted?' data-drafted="true"':''} aria-pressed="${pressed}" aria-label="${esc(label)}"${drafted||overviewSave.busy?' disabled':''}>${esc(x.displayName)}</button></span>`;}
 function rlBindCells(v,options){if(!rl)return;for(const b of options.app.querySelectorAll('.cell.occupied[data-slot]'))b.onclick=()=>{const s=rl;if(!s||overviewSave.busy||b.dataset.drafted==='true')return;const id=b.dataset.slot,x=v.slots.find(y=>y.id===id);if(!x||typeof x.userId!=='string')return;
   if(s.picked.has(id))s.picked.delete(id);else s.picked.set(id,x.userId);s.note=null;rlPaint();};}
 function rlInner(v,esc){const s=rl,lock=overviewSave.busy?' disabled':'';
  const items=s.batches.map((b,i)=>{const t=[...b.slots.map(x=>enLabel(v,x[0])),...(b.spectators.length?['観覧のみの申込みの削除 '+b.spectators.length+'件']:[])];
   return `<li data-release-batch="${i}"><span>${esc(t.join('、'))}</span> <small class="tiny muted" style="overflow-wrap:anywhere">理由：${esc(b.reason)}</small> <button type="button" data-release-undo="${i}" class="compact"${lock}>取り消す</button></li>`;}).join('');
  return `${s.picked.size?`<button id="unassign" class="danger" type="button" style="width:100%;margin-top:10px"${lock}>選択した ${s.picked.size} 枠を登録解除</button>`:'<p class="tiny muted" id="release-hint">登録済みの枠を選ぶと、理由を付けて登録を解除できます。</p>'}${items?`<div id="release-draft"><h3>登録解除の下書き</h3><ul>${items}</ul><p class="tiny muted">最後の「変更を保存」で確定します。</p></div>`:''}${s.note?`<p class="tiny error" id="release-note" role="status">${esc(s.note)}</p>`:''}`;}
 function rlPanel(v,esc){return rl&&en&&en.editing&&v.canManage?`<div id="release-panel" tabindex="-1">${rlInner(v,esc)}</div>`:'';}
 function rlBind(root){const panel=root.id==='release-panel'?root:root.querySelector('#release-panel');if(!panel||!rl)return;const s=rl;
  const u=panel.querySelector('#unassign');if(u)u.onclick=()=>rlOpen({kind:'slots'});
  for(const b of panel.querySelectorAll('[data-release-undo]'))b.onclick=()=>{if(overviewSave.busy)return;const i=Number(b.dataset.releaseUndo);if(!s.batches[i])return;s.batches.splice(i,1);s.note=null;rlSave.unknown=false;overviewNote=null;rlPaint();document.querySelector('#release-panel')?.focus();};}
 function rlSpectatorInner(v,esc,dateText){const s=rl,lock=overviewSave.busy?' disabled':'',list=Array.isArray(v.managedSpectators)?v.managedSpectators:[],name=u=>(v.participants.find(p=>p.id===u)||{}).displayName||'ユーザー';
  const rows=list.map(m=>`<p>${esc(name(m.userId))} <span class="tiny muted">${esc(dateText(m.registeredAt))}</span> ${rlSpecDrafted(s,m.userId)?`<span class="tiny error" data-spectator-drafted="${esc(m.userId)}">削除予定（未保存）</span>`:`<button type="button" data-remove-spectator="${esc(m.userId)}" class="compact danger"${lock}>申込みを削除</button>`}</p>`).join('');
  return `<h2>観覧のみの申込み</h2>${rows||'<p class="muted tiny">観覧のみの申込みはありません。</p>'}<p class="tiny muted">削除は管理者による例外対応です。理由と操作者・対象者・日時を記録し、最後の保存で確定します。</p>`;}
 function rlBindSpectators(root){for(const b of root.querySelectorAll('[data-remove-spectator]'))b.onclick=()=>rlOpen({kind:'spectator',userId:b.dataset.removeSpectator});}
 function rlMount(v,options){if(!rl||!v.canManage)return;const left=document.querySelector('.event-layout > div');if(!left)return;
  const section=document.createElement('section');section.className='panel spectator-management';section.id='spectator-management';left.append(section);section.innerHTML=rlSpectatorInner(v,options.esc,options.dateText);rlBindSpectators(section);}
 function rlPaint(){const s=rl,o=rlOptions;if(!s||!o)return;const app=o.app;
  for(const b of app.querySelectorAll('.cell.occupied[data-slot]')){const id=b.dataset.slot,drafted=rlDrafted(s,id),on=s.picked.has(id)||drafted;b.classList.toggle('release',on);b.setAttribute('aria-pressed',String(on));if(drafted)b.dataset.drafted='true';else delete b.dataset.drafted;b.disabled=drafted||overviewSave.busy;}
  const panel=app.querySelector('#release-panel');if(panel){panel.innerHTML=rlInner(s.v,o.esc);rlBind(panel);}
  const section=app.querySelector('#spectator-management');if(section){section.innerHTML=rlSpectatorInner(s.v,o.esc,o.dateText);rlBindSpectators(section);}
  overviewPaint();}
 // 理由モーダル（採用mockのreasonModalの文言）。「下書きに反映」は下書きにするだけで、保存はしない。
 function rlOpen(target){const s=rl,o=rlOptions,dialog=document.querySelector('#dialog');if(!s||!o||overviewSave.busy||dialog.open)return;
  const slots=target.kind==='slots'?[...s.picked].map(x=>[x[0],x[1]]):[],spectators=target.kind==='spectator'?[target.userId]:[];if(!slots.length&&!spectators.length)return;
  if(s.batches.length>=20){s.note=rlFixed.batches;rlPaint();return;}
  if(rlTargets(s)+slots.length+spectators.length>100){s.note=rlFixed.targets;rlPaint();return;}
  const epoch=++rlEpoch;o.notice(target.kind==='slots'?'選択枠を登録解除':'観覧申込みを削除','');dialog.dataset.releaseEditor='true';rlModal={epoch,kind:target.kind,slots,spectators};
  document.querySelector('#modal-submit').textContent='下書きに反映';document.querySelector('#cancel').hidden=false;document.querySelector('#cancel').onclick=()=>dialog.close();
  const body=document.querySelector('#dialog-body');body.innerHTML='<p>登録済みユーザーへの変更理由を入力してください。</p><label>理由（必須）<textarea name="reason" aria-required="true"></textarea></label>';
  const field=body.querySelector('textarea');field.oninput=()=>{const e=document.querySelector('#modal-error');if(e)e.textContent='';};field.focus();}
 // 理由の検査（解除と、登録者がいる曲の削除で共通）：前後trim後に1〜500文字。改行・タブ以外の制御文字と孤立サロゲートは不可。
 function rlReason(value){const raw=String(value??'').replace(/\r\n?/g,'\n'),reason=raw.trim();
  if(!reason)return{error:rlFixed.empty};
  if(/[\u0000-\u0008\u000b\u000c\u000e-\u001f\u007f-\u009f]/.test(raw)||/[\ud800-\udbff](?![\udc00-\udfff])|(?<![\ud800-\udbff])[\udc00-\udfff]/.test(raw))return{error:rlFixed.chars};
  if([...reason].length>500)return{error:rlFixed.long};
  return{reason};}
 function rlApply({close}){const m=rlModal,s=rl;if(!m||!s||overviewSave.busy)return;const error=document.querySelector('#modal-error'),fail=t=>{if(error)error.textContent=t;};if(error)error.textContent='';
  const v=rlReason(document.querySelector('#dialog-body [name="reason"]')?.value);if(v.error){fail(v.error);return;}const reason=v.reason;
  s.batches.push({reason,slots:m.slots.map(x=>[x[0],x[1]]),spectators:[...m.spectators]});for(const x of m.slots)s.picked.delete(x[0]);
  s.note=null;rlSave.unknown=false;overviewNote=null;close();rlPaint();}
 function closeRelease(){const m=rlModal;if(!m)return;rlModal=null;rlEpoch++;
  const next=(m.kind==='spectator'&&m.spectators.length?document.querySelector('[data-remove-spectator="'+CSS.escape(m.spectators[0])+'"]'):null)||document.querySelector('#release-panel')||document.querySelector('#commit-edit');next?.focus();}
 function rlPayload(s){return{batches:s.batches.map(b=>({reason:b.reason,slots:Object.fromEntries(b.slots),spectators:[...b.spectators]}))};}
 // 成功応答の検査：要求した対象がちょうど1回ずつ・許された状態語だけ・余分な項目なし（名前・理由は含まれない）。
 function rlOk(b,op,slots,spectators){if(!b||typeof b!=='object'||Object.keys(b).sort().join(',')!=='operationId,released,removed,results'||b.operationId!==op||!Array.isArray(b.results)||b.results.length!==slots.size+spectators.size||!Number.isSafeInteger(b.released)||!Number.isSafeInteger(b.removed))return false;
  const seenS=new Set(),seenU=new Set();let released=0,removed=0;
  for(const x of b.results){if(!x||typeof x!=='object')return false;
   if(x.kind==='slot'){if(Object.keys(x).sort().join(',')!=='kind,slotId,status'||!slots.has(x.slotId)||seenS.has(x.slotId)||!['released','already'].includes(x.status))return false;seenS.add(x.slotId);if(x.status==='released')released++;}
   else if(x.kind==='spectator'){if(Object.keys(x).sort().join(',')!=='kind,status,userId'||!spectators.has(x.userId)||seenU.has(x.userId)||!['removed','already'].includes(x.status))return false;seenU.add(x.userId);if(x.status==='removed')removed++;}
   else return false;}
  return b.released===released&&b.removed===removed;}
 // 登録の解除の保存。結果不明（通信失敗・5xx・不正な成功応答）は同じoperationId・同じ内容で再送して確認する（サーバーは保存済みなら保存済みの結果を返し、二重に解除しない）。内容を変えたら新しいoperationId。
 async function rlStep(s,cache){const payload=rlPayload(s),sig=JSON.stringify(payload);if(!rlSave.op||rlSave.sig!==sig){rlSave.op=createUuid();rlSave.sig=sig;}
  const slots=new Map(),spectators=new Set();for(const b of payload.batches){for(const [id,u] of Object.entries(b.slots))slots.set(id,u);for(const u of b.spectators)spectators.add(u);}
  const op=rlSave.op;let result;try{result=await overviewSend(s.eventId,JSON.stringify({operationId:op,...payload}),'releases',cache);}catch{result={status:0};}
  if(rl!==s)return{aborted:true};
  const {status,body}=result;
  if(status===200&&rlOk(body,op,slots,spectators)){const already=body.results.filter(x=>x.status==='already').length;
   s.batches=[];s.picked.clear();s.note=null;rlSave.op=null;rlSave.sig=null;
   rlSave.done='登録の解除を保存しました（枠の解除 '+body.released+'件・観覧申込みの削除 '+body.removed+'件'+(already?'・既に解除・削除済み '+already+'件':'')+'）。';return{ok:true};}
  if(status===401)return{unauthorized:true};
  if(status===400)return{text:'解除の内容を受け付けられませんでした（理由は1〜500文字、対象は100件まで、まとまりは20件までです）。下書きは保持しています。区画の内容を確認して、もう一度保存してください。'};
  if(status===403)return{text:'この操作はこのログイン状態では使用できません。下書きは保持しています。'};
  if(status===404)return{text:'イベントがないか、登録を解除する権限がなくなりました。下書きは保持しています。イベント一覧で確認してください。'};
  if(status===409&&body?.code==='operationId'){rlSave.op=null;rlSave.sig=null;return{text:'保存の要求が競合しました。下書きは保持しています。もう一度保存してください。'};}
  if(status===409&&body?.code==='assignmentChanged'){const ids=new Set(Array.isArray(body.slotIds)?body.slotIds.filter(x=>typeof x==='string'):[]),names=[...ids].map(id=>enLabel(s.v,id)).filter(Boolean);
   for(const b of s.batches)b.slots=b.slots.filter(x=>!ids.has(x[0]));s.batches=s.batches.filter(b=>b.slots.length||b.spectators.length);rlSave.op=null;rlSave.sig=null;
   rlOptions?.overviewSaved?.();
   return{text:'登録の状況が画面と変わっていたため、何も解除していません。'+(names.length?'登録者が変わった枠（'+names.join('、')+'）を下書きから外しました。':'')+'最新の内容を読み込み直しています。確認して、必要なら選び直してから保存してください。'};}
  if(status===422)return{text:'保存済みのイベントを確認できないため保存できません。管理者へ確認してください。下書きは保持しています。'};
  if(status===429)return{text:'操作が多すぎます。しばらく待ってからもう一度お試しください。下書きは保持しています。'};
  return{unknown:true,text:'登録の解除を保存できたかどうかを確認できませんでした。保存済みの可能性があります。「保存結果を確認する」を押すと同じ内容で再送して確認します（保存済みなら二重には解除されません）。下書きは保持しています。'};}
 function rlDone(){const t=rlSave.done||'登録の解除を保存しました。';rlSave.done=null;return t;}

 // ---- イベント限定管理者設定（WP14 PR②）。採用mockの「イベント限定管理者設定」区画（検索欄・追加・解除）の最終DOMだけを使い、保存は製品API（GET .../admins/editor・POST .../admins・POST .../admins/candidates）だけ。
 // 追加・解除はメモリ上の下書きで、確定は編集barの「変更を保存」（概要→フェーズ→タイムテーブル→設問→担当管理者。自己解除で権限を失う前に他を保存するため最後）。全件置換で送る。
 // 候補は表示名だけを表示する（メールはAPIが返さず、画面にも出さない。同名の区別は付けない）。自分の解除は確認を取る。名前は常に文字として表示する（HTMLとして実行しない）。端末ストレージは使わない。
 let ad=null,adOptions=null,adView=null,adLost=null,adEpoch=0;const adSave={unknown:false,op:null,sig:null},adCsrf={};
 const adLostText='担当管理者から外れたため、このイベントは閲覧のみになります。';
 const adServerFixed={userId:'追加できないユーザーが含まれています（無効・メール未確認・存在しないユーザーは追加できません）。下書きは保持しています。区画の内容を確認して、もう一度保存してください。',count:'担当管理者は20人までです。下書きは保持しています。',
  body:'入力内容を確認してください。下書きは保持しています。区画の内容を確認して、もう一度保存してください。'};
 const adKeys='adminVersion,admins,canManage',adItemKeys='displayName,self,userId';
 // 編集用取得（GET .../admins/editor）と保存の成功応答は同じ形。余分・不足・型違いは受けない（メールは含まれない）。
 function adValid(v){if(!v||typeof v!=='object'||Object.keys(v).sort().join(',')!==adKeys||typeof v.adminVersion!=='string'||!/^[0-9a-f]{64}$/.test(v.adminVersion)||typeof v.canManage!=='boolean'||!Array.isArray(v.admins)||v.admins.length>20)return false;
  const ids=new Set();return v.admins.every(a=>{if(!a||typeof a!=='object'||Object.keys(a).sort().join(',')!==adItemKeys||typeof a.userId!=='string'||!a.userId||a.userId.length>128||ids.has(a.userId)||typeof a.displayName!=='string'||a.displayName.length>4096||typeof a.self!=='boolean')return false;ids.add(a.userId);return true;});}
 const adFromBase=b=>({admins:b.admins.map(a=>({userId:a.userId,displayName:a.displayName,self:a.self}))});
 const adNorm=w=>JSON.stringify(w.admins.map(a=>a.userId).sort());
 const adDirty=()=>!!ad&&ad.status==='ready'&&adNorm(ad.work)!==adNorm(adFromBase(ad.base));
 function adReset(){if(ad)ad.controller?.abort();ad=null;adView=null;adEpoch++;adSave.unknown=false;adSave.op=null;adSave.sig=null;adCsrf.token=null;}
 // 取得し直した最新（nb）へ、旧下書き（ow。旧base＝ob）の変更（追加した人・解除した人）だけを重ねる。
 function adRebase(ob,ow,nb){const w=adFromBase(nb),before=new Set(ob.admins.map(a=>a.userId)),mine=new Set(ow.admins.map(a=>a.userId));
  for(const a of ow.admins)if(!before.has(a.userId)&&!w.admins.some(x=>x.userId===a.userId))w.admins.push({...a});
  for(const id of before)if(!mine.has(id)){const i=w.admins.findIndex(x=>x.userId===id);if(i>=0)w.admins.splice(i,1);}
  return w;}
 function adMount(v,options){adOptions=options;adView={v,options};const left=document.querySelector('.event-layout > div');if(!left)return;
  const section=document.createElement('section');section.className='panel';section.id='admin-section';left.append(section);
  if(!ad||ad.scope!==overviewScope){const s=ad={scope:overviewScope,eventId:v.id,status:'loading',base:null,work:null,error:'',controller:null,conflict:false};adFetch(s);}else adPaint();}
 async function adFetch(s,{keep=false,quiet=false}={}){
  s.controller?.abort();const c=s.controller=new AbortController(),live=()=>ad===s&&s.controller===c;
  if(!keep){s.status='loading';adPaint();}
  const note=text=>{if(!keep||quiet)return;overviewNote={text,error:true};overviewPaint();};
  try{const r=await fetch('/api/ui/events/'+encodeURIComponent(s.eventId)+'/admins/editor',{cache:'no-store',credentials:'same-origin',signal:c.signal});if(!live())return;
   if(r.status===401){adOptions?.unauthorized?.();return;}
   if(!r.ok){if(!keep){s.status='error';s.error=r.status===403||r.status===404?'イベント限定管理者の編集内容を表示できません。イベントがないか、管理権限がなくなった可能性があります。':'イベント限定管理者の編集内容を読み込めませんでした。';adPaint();}else note('最新の担当管理者を取得できませんでした。下書きは保持しています。');return;}
   const text=await r.text();if(text.length>1048576)throw Error('admins');const v=JSON.parse(text);if(!live())return;if(!adValid(v)){if(!keep){s.status='error';s.error='イベント限定管理者の編集内容の形式が正しくないため、編集を開けません。再読み込みしてください。';adPaint();}else note('最新の担当管理者の形式が正しくないため反映できません。下書きは保持しています。');return;}
   if(keep&&quiet&&s.base&&v.adminVersion===s.base.adminVersion)return; // 保存直後の再取得で版が同じなら描き直さない（入力中の検索語・候補を消さない）
   if(keep&&s.work){s.work=adRebase(s.base,s.work,v);s.base=v;s.conflict=false;if(!quiet)overviewNote={text:'最新の担当管理者を取得し、下書きを重ねました。内容を確認してから保存してください。',error:false};}else{s.base=v;s.work=adFromBase(v);}
   s.status='ready';adPaint();
  }catch{if(!live())return;if(!keep){s.status='error';s.error='イベント限定管理者の編集内容を読み込めませんでした。';adPaint();}else note('最新の担当管理者を取得できませんでした。下書きは保持しています。');}}
 function adInner(){const s=ad,esc=adOptions.esc;
  if(s.status==='loading')return '<h2>イベント限定管理者設定</h2><p id="admin-status" class="tiny muted" role="status">イベント限定管理者の編集内容を読み込んでいます。</p>';
  if(s.status==='error')return `<h2>イベント限定管理者設定</h2><p id="admin-status" class="tiny muted" role="alert">${esc(s.error)} <button type="button" id="admin-retry" class="compact">再読み込み</button></p>`;
  const lock=overviewSave.busy?' disabled':'';
  const rows=s.work.admins.map(a=>`<p>${esc(a.displayName)} <button data-admin-remove="${esc(a.userId)}" class="compact danger"${lock}>解除</button></p>`).join('')||'<p class="muted tiny">イベント限定管理者は未登録です。</p>';
  return `<h2>イベント限定管理者設定</h2><div class="admin-search-area"><div class="actions"><input id="event-admin-email" type="search" placeholder="表示名またはメールアドレスで検索" aria-label="管理者候補を表示名またはメールアドレスで検索" autocomplete="off" aria-controls="event-admin-candidates" maxlength="50"${lock}><button id="add-admin" class="compact" disabled>追加</button></div><div id="event-admin-candidates" class="admin-candidates" aria-live="polite"></div></div>${s.conflict?`<div class="actions"><button type="button" id="admin-reload" class="compact"${lock}>最新の担当管理者を取得して下書きを重ねる</button></div>`:''}${rows}`;}
 function adPaint(focus){const root=document.querySelector('#admin-section');if(!root||!ad||!adOptions)return;root.innerHTML=adInner();adBind(root);overviewPaint();if(focus)focus(root)?.focus();}
 function adTouched(focus){adSave.unknown=false;overviewNote=null;adPaint(focus);}
 // 候補検索はCSRFトークンを使い回す（ログイン系の共通流量制限を、入力のたびに消費しない）。トークン不一致（400で code なし）のときだけ取り直して1回やり直す。
 async function adCandidates(s,query){const body=JSON.stringify({query});let r=await overviewSend(s.eventId,body,'admins/candidates',adCsrf);if(r.status===400&&!r.body?.code){adCsrf.token=null;r=await overviewSend(s.eventId,body,'admins/candidates',adCsrf);}return r;}
 function adBind(root){const s=ad;if(s.status==='error'){root.querySelector('#admin-retry').onclick=()=>adFetch(s);return;}if(s.status!=='ready')return;
  const search=root.querySelector('#event-admin-email'),add=root.querySelector('#add-admin'),box=root.querySelector('#event-admin-candidates'),esc=adOptions.esc;let chosen=null,timer=null,seq=0;
  const say=text=>{box.innerHTML='<p class="tiny muted">'+esc(text)+'</p>';};
  const run=async()=>{const q=search.value.trim(),mine=++seq;if([...q].length<2){box.replaceChildren();if(q)say('2文字以上で入力してください。');return;}
   let r;try{r=await adCandidates(s,q);}catch{r={status:0};}
   if(ad!==s||mine!==seq||!root.isConnected)return;
   if(r.status===401){adOptions?.unauthorized?.();return;}
   if(r.status===429){say('検索が多すぎます。しばらく待ってからもう一度お試しください。');return;}
   if(r.status===403||r.status===404){say('イベントがないか、管理権限がなくなりました。イベント一覧で確認してください。');return;}
   if(r.status===400&&r.body?.code==='query'){say('検索語は2〜50文字で入力してください（改行・制御文字は使えません）。');return;}
   const list=r.body?.candidates;if(r.status!==200||!Array.isArray(list)||list.length>10||!list.every(c=>c&&Object.keys(c).sort().join(',')==='displayName,userId'&&typeof c.userId==='string'&&c.userId&&typeof c.displayName==='string')){say('候補を取得できませんでした。もう一度お試しください。');return;}
   const users=list.filter(c=>!s.work.admins.some(a=>a.userId===c.userId));
   box.innerHTML=users.map(u=>`<button type="button" data-admin-candidate="${esc(u.userId)}">${esc(u.displayName)}</button>`).join('')||'<p class="tiny muted">候補はありません。</p>';
   for(const b of box.querySelectorAll('button'))b.onclick=()=>{const u=users.find(x=>x.userId===b.dataset.adminCandidate);if(!u)return;chosen=u;search.value=u.displayName;box.replaceChildren();add.disabled=false;};};
  search.oninput=()=>{chosen=null;add.disabled=true;clearTimeout(timer);seq++;timer=setTimeout(run,350);};
  search.onkeydown=ev=>{if(ev.key==='ArrowDown'){ev.preventDefault();box.querySelector('button')?.focus();}if(ev.key==='Escape')box.replaceChildren();};
  add.onclick=()=>{if(overviewSave.busy||!chosen||ad!==s)return;if(s.work.admins.some(a=>a.userId===chosen.userId)){say('すでに追加されています。');return;}if(s.work.admins.length>=20){say('担当管理者は20人までです。');return;}
   s.work.admins.push({userId:chosen.userId,displayName:chosen.displayName,self:chosen.userId===adOptions.userId});adTouched(r=>r.querySelector('#event-admin-email'));};
  const reload=root.querySelector('#admin-reload');if(reload)reload.onclick=()=>{if(!overviewSave.busy)adFetch(s,{keep:true});};
  for(const b of root.querySelectorAll('[data-admin-remove]'))b.onclick=()=>{const a=s.work.admins.find(x=>x.userId===b.dataset.adminRemove);if(overviewSave.busy||!a)return;
   if((a.self||a.userId===adOptions.userId)&&!window.confirm('自分自身を担当管理者から外します。保存すると、このイベントは閲覧のみになり、編集できなくなります（全体管理者を除く）。下書きから外しますか？'))return;
   s.work.admins=s.work.admins.filter(x=>x!==a);adTouched(r=>r.querySelector('#event-admin-email'));};}
 // 担当管理者の保存。結果不明のときは同じoperationId・同じ内容（版を含む）で再送する（サーバーは保存済みなら200で現在の状態を返し、二重に保存しない）。内容を変えたら新しいoperationId。
 async function adStep(s,cache){const payload={expectedVersion:s.base.adminVersion,userIds:s.work.admins.map(a=>a.userId).sort()},sig=JSON.stringify(payload);if(!adSave.op||adSave.sig!==sig){adSave.op=createUuid();adSave.sig=sig;}
  let result;try{result=await overviewSend(s.eventId,JSON.stringify({operationId:adSave.op,...payload}),'admins',cache);}catch{result={status:0};}
  if(ad!==s)return{aborted:true};
  const {status,body}=result;
  if(status===200&&adValid(body)){s.base=body;s.work=adFromBase(body);s.conflict=false;adSave.op=null;adSave.sig=null;return{ok:true,canManage:body.canManage};}
  if(status===401)return{unauthorized:true};
  if(status===400)return{text:adServerFixed[body?.code]||adServerFixed.body};
  if(status===403)return{text:'この操作はこのログイン状態では使用できません。下書きは保持しています。'};
  if(status===404)return{text:'イベントがないか、担当管理者を編集する権限がなくなりました。下書きは保持しています。イベント一覧で確認してください。'};
  if(status===409&&body?.code==='operationId'){adSave.op=null;adSave.sig=null;return{text:'保存の要求が競合しました。下書きは保持しています。もう一度保存してください。'};}
  if(status===409&&body&&typeof body.currentVersion==='string'){s.conflict=true;return{text:'担当管理者が他の操作で更新されています。下書きは保持しています（自動では上書きしません）。「最新の担当管理者を取得して下書きを重ねる」を押すと最新の内容に下書きを重ねて表示するので、確認してもう一度保存してください。'};}
  if(status===422)return{text:'保存済みのイベントを確認できないため保存できません。管理者へ確認してください。下書きは保持しています。'};
  if(status===429)return{text:'操作が多すぎます。しばらく待ってからもう一度お試しください。下書きは保持しています。'};
  return{unknown:true,text:'担当管理者を保存できたかどうかを確認できませんでした。保存済みの可能性があります。「保存結果を確認する」を押すと同じ内容で再送して確認します（保存済みなら二重には保存されません）。下書きは保持しています。'};}
 // 自己解除で管理権限を失った保存の後：編集modeを閉じ、閲覧表示へ戻して理由を示す（最新の状態は再取得で確認する。非公開のイベントは閲覧権限も無いので詳細が表示できない）。
 // ---- あなたへの通知（T65 PR-4）。イベント詳細の運営タブ（mockの data-ops-tab 規約と同じDOM）へ「あなたへの通知」タブを足し、GET／POST /api/ui/events/{id}/notification-settings（と /reset）だけへ接続する。 ----
 // 出す条件：GETが200で mode=event（新方式のイベント）のときだけ。従来のイベント（legacy）・404・未接続・失敗ではタブもパネルも出さない。状態はこのクロージャのメモリだけ（Web Storageへ保存しない）。
 // 許可要求・購読の操作はしない（端末のPush登録はマイアカウント）。送信は版つきで、結果不明は自動で再送せず、読み直して版・値が一致すれば成功とみなす。
 const MN_KINDS=[['Opening','開催通知'],['Preparation','曲準備通知'],['PartStart','曲開始通知']],MN_CH=[['push','Push'],['mail','メール']];
 const mnKeys=()=>MN_CH.flatMap(([c])=>MN_KINDS.map(([k])=>c+k));
 const MN_FULL='changedAt,copiedFromDefaultAt,defaults,mailOpening,mailPartStart,mailPreparation,mode,pushOpening,pushPartStart,pushPreparation,rules,source,version';
 const MN_DEF='mailOpening,mailPartStart,mailPreparation,pushOpening,pushPartStart,pushPreparation,version';
 const MN_MSG={saved:'このイベントの通知設定を保存しました。',reset:'このイベントの通知設定を、あなたの既定に戻しました。',conflict:'設定は他の操作で更新されています。「開き直す」を押すと、入力中の内容を捨てて最新の状態を表示します。',invalid:'保存できない内容でした。開き直してからお試しください。',failed:'保存できませんでした。時間をおいて再度お試しください。',throttled:'操作が多すぎます。しばらく待ってからお試しください。',unknown:'通信できず、結果を確認できませんでした。もう一度押すと再実行します（同じ版の保存は二重には反映されません）。',legacy:'このイベントは以前からの通知方式のため、ここでは変更できません。'};
 let mn=null,mnOptions=null;
 const mnIso=v=>v===null||typeof v==='string'&&Number.isFinite(Date.parse(v));
 const mnBools=(o,names)=>names.every(k=>typeof o[k]==='boolean');
 function mnValid(v){return !!v&&typeof v==='object'&&v.mode==='event'&&Object.keys(v).sort().join(',')===MN_FULL&&(v.source==='event'||v.source==='default')&&mnBools(v,mnKeys())&&Number.isInteger(v.version)&&v.version>=0&&mnIso(v.copiedFromDefaultAt)&&mnIso(v.changedAt)&&
  !!v.defaults&&typeof v.defaults==='object'&&Object.keys(v.defaults).sort().join(',')===MN_DEF&&mnBools(v.defaults,mnKeys())&&Number.isInteger(v.defaults.version)&&v.defaults.version>=0&&
  !!v.rules&&typeof v.rules==='object'&&Object.keys(v.rules).sort().join(',')==='opening,preparation'&&typeof v.rules.opening==='boolean'&&typeof v.rules.preparation==='boolean'&&(v.source==='event'?v.version>=1:v.version===0);}
 function mnReset(){if(mn){mn.controller?.abort();mn.tab?.remove();mn.pane?.remove();}mn=null;mnOptions=null;}
 const mnDirty=s=>mnKeys().some(k=>s.draft[k]!==s.data[k]);
 const mnIsDefault=s=>s.data.source==='default'||mnKeys().every(k=>s.data[k]===s.data.defaults[k]);
 function mnMount(v,options){
  mnOptions=options;
  const key=options.userId+'|'+v.id;
  if(!mn||mn.key!==key){mnReset();mnOptions=options;mn={key,eventId:v.id,status:'loading',data:null,draft:null,busy:false,msg:'',conflict:false,confirm:false,controller:null,active:false,tab:null,pane:null};mnLoad();return;}
  if(mn.status!=='ready')return;
  mnEnsure();mnShow(mn.active);mnPaint();mnPlace();}
 function mnEnsure(){
  const c=mn,app=mnOptions.app,nav=app.querySelector('.event-tabs'),layout=app.querySelector('.event-layout');if(!nav||!layout)return false;
  if(c.tab?.isConnected&&c.pane?.isConnected)return true;
  c.tab?.remove();c.pane?.remove();
  const prefix='event-'+encodeURIComponent(c.eventId),el=rqEl;
  const tab=el('button',{type:'button',role:'tab','data-ops-tab':'my-notifications',id:prefix+'-my-notifications-tab','aria-controls':prefix+'-my-notifications-panel','aria-selected':'false'},'あなたへの通知');tab.tabIndex=-1;
  const pane=el('section',{class:'panel operations-pane','data-ops-pane':'my-notifications',id:prefix+'-my-notifications-panel',role:'tabpanel','aria-labelledby':tab.id,'aria-hidden':'true'});pane.hidden=true;
  const roster=nav.querySelector('[data-event-tab="roster"]');nav.insertBefore(tab,roster?roster.nextSibling:nav.firstChild);(opsLastPane(app)||layout).after(pane);c.tab=tab;c.pane=pane;
  for(const b of app.querySelectorAll('[data-event-tab]'))b.addEventListener('click',()=>{if(mn===c&&c.active)mnShow(false);});
  tab.onclick=()=>{if(c.embedded&&pg?.tab?.isConnected){pg.tab.click();return;}mnShow(true);};
  opsKeys(app);return true;}
 // 開催日の前後で「進行状況」のタブがあるあいだは、「あなたへの通知」をそのパネルの中（参加者の進行表示の下）へ置き、独立のタブは隠す。進行状況のタブが無い日は、従来どおり独立のタブ。
 function mnPlace(){
  const c=mn;if(!c||!c.tab||!c.pane)return;
  const host=pg&&pg.pane?.isConnected&&!(pg.data?.view==='manager'&&pg.persp==='manager')?(pg.pane.querySelector('#progress-notify-host')||pg.pane):null;
  if(host){if(c.pane.parentNode!==host)host.append(c.pane);c.embedded=true;c.tab.hidden=true;c.pane.classList.add('embedded');c.pane.hidden=false;c.pane.removeAttribute('aria-hidden');c.pane.removeAttribute('role');c.pane.removeAttribute('aria-labelledby');}
  else if(c.embedded){c.embedded=false;c.tab.hidden=false;c.pane.classList.remove('embedded');c.pane.setAttribute('role','tabpanel');c.pane.setAttribute('aria-labelledby',c.tab.id);const app=mnOptions.app;if(c.pane.parentNode!==app){c.pane.remove();(opsLastPane(app)||app.querySelector('.event-layout')).after(c.pane);}mnShow(false);}}
 function mnShow(on){
  const c=mn;if(!c||!c.tab)return;
  if(on)opsDeactivate(mnOptions.app,c.tab);
  c.active=on;c.tab.classList.toggle('active',on);c.tab.setAttribute('aria-selected',String(on));c.tab.tabIndex=on?0:-1;c.pane.hidden=!on;c.pane.setAttribute('aria-hidden',String(!on));}
 // 取得。新方式（mode=event）だけタブを出す。失敗・legacy・404はタブなし（イベントを開き直すまで取り直さない）。
 async function mnFetch(signal){
  try{const r=await fetch('/api/ui/events/'+encodeURIComponent(mn.eventId)+'/notification-settings',{cache:'no-store',credentials:'same-origin',signal});
   if(r.status!==200)return{status:r.status};
   const t=await r.text();if(t.length>8192)return{status:0};const j=JSON.parse(t);
   if(j&&j.mode==='legacy'&&Object.keys(j).length===1)return{status:200,legacy:true};
   return mnValid(j)?{status:200,json:j}:{status:0};
  }catch{return{status:0};}}
 async function mnLoad(){
  const c=mn;c.controller?.abort();const ctl=c.controller=new AbortController(),live=()=>mn===c&&c.controller===ctl;
  const r=await mnFetch(ctl.signal);if(!live())return;
  if(r.status===401){mnOptions?.unauthorized?.();return;}
  if(r.status!==200||r.legacy){c.status='hidden';return;}
  c.data=r.json;c.draft=Object.fromEntries(mnKeys().map(k=>[k,r.json[k]]));c.status='ready';c.msg='';c.conflict=false;c.confirm=false;
  if(mnEnsure()){mnShow(c.active);mnPaint();mnPlace();opsKeys(mnOptions.app);}}
 function mnSourceText(s,dateText,esc){
  const d=s.data;
  if(d.source==='default')return 'いまは、あなたの既定に従っています（このイベント用にはまだ保存していません）。';
  const copied=d.copiedFromDefaultAt?esc(dateText(d.copiedFromDefaultAt)):null;
  return copied?`既定からコピー：${copied}（その後、変更${d.changedAt&&d.changedAt!==d.copiedFromDefaultAt?'あり':'なし'}）。`:'このイベント用に保存した設定です。';}
 function mnInner(){
  const s=mn,esc=mnOptions.esc,dateText=mnOptions.dateText,d=s.data,off={Opening:!d.rules.opening,Preparation:!d.rules.preparation};
  const row=([k,label])=>{const note=off[k]?'<small class="muted">このイベントでは管理者が送らない設定です。</small>':k==='PartStart'?'<small class="muted">曲ごとの指定（通知管理）がある曲だけが対象です。</small>':'';
   return `<tr><th scope="row">${label}${note?'<br>'+note:''}</th>${MN_CH.map(([c,cl])=>`<td><label><input type="checkbox" id="my-${c}-${k}" data-my="${c}${k}"${s.draft[c+k]?' checked':''}${s.busy?' disabled':''} aria-label="${label}を${cl}で受け取る"> ${cl}</label></td>`).join('')}</tr>`;};
  const diff=mnKeys().filter(k=>s.draft[k]!==d.defaults[k]),names={Opening:'開催',Preparation:'曲準備',PartStart:'曲開始',push:'Push',mail:'メール'};
  const label=k=>{const c=k.startsWith('push')?'push':'mail',kind=k.slice(c.length);return names[kind]+'の'+names[c];};
  const confirmText=s.confirm?`<div id="my-reset-confirm" role="group" aria-label="既定に戻す確認"><p>${mnKeys().filter(k=>d[k]!==d.defaults[k]).map(k=>esc(label(k))+'：'+(d.defaults[k]?'オン':'オフ')+'へ').join('、')||'変わる項目はありません'}。</p><button type="button" id="confirm-reset-my">戻す</button> <button type="button" id="cancel-reset-my">やめる</button></div>`:'';
  void diff;
  return `<h2>あなたへの通知</h2><p class="tiny muted">このイベントだけの通知の受け取り方です。管理者がそのイベントで送らないと決めた通知は、ここがオンでも届きません。メールはアドレスが確認済みの場合だけ届きます。Pushを受けるには、この端末の登録が別に必要です（<a href="#/account">マイアカウント</a>）。管理者が手で送るお知らせの受け取り設定は<a href="#/notifications/manage">通知管理</a>にあります。</p>`+
   `<div class="table-wrap"><table class="my-notification-table"><thead><tr><th scope="col">通知</th><th scope="col">Push</th><th scope="col">メール</th></tr></thead><tbody id="my-notifications-body">${MN_KINDS.map(row).join('')}</tbody></table></div>`+
   `<p id="my-notification-source" class="tiny muted">${mnSourceText(s,dateText,esc)}</p><div class="actions"><button type="button" id="save-my-notifications"${!mnDirty(s)||s.busy?' disabled':''}>変更を保存</button> <button type="button" id="reset-my-notifications"${mnIsDefault(s)||s.busy||s.confirm?' disabled':''}>デフォルトに戻す</button>${s.conflict?' <button type="button" id="reopen-my-notifications">開き直す</button>':''}</div>${confirmText}`+
   `<p id="my-notification-status" role="status"${s.msg?'':' hidden'}>${s.msg?esc(s.msg):''}</p>`;}
 function mnPaint(){
  const s=mn;if(!s||s.status!=='ready'||!s.pane?.isConnected)return;
  const focus=s.pane.contains(document.activeElement)?document.activeElement.id:'';
  s.pane.innerHTML=mnInner();
  s.pane.querySelectorAll('input[data-my]').forEach(i=>i.onchange=()=>{s.draft[i.dataset.my]=i.checked;s.msg='';const save=s.pane.querySelector('#save-my-notifications');if(save)save.disabled=!mnDirty(s);const m=s.pane.querySelector('#my-notification-status');if(m)m.hidden=true;});
  s.pane.querySelector('#save-my-notifications').onclick=mnSave;
  s.pane.querySelector('#reset-my-notifications').onclick=()=>{s.confirm=true;s.msg='';mnPaint();s.pane.querySelector('#confirm-reset-my')?.focus();};
  const cf=s.pane.querySelector('#confirm-reset-my');if(cf){cf.onclick=mnReset2;s.pane.querySelector('#cancel-reset-my').onclick=()=>{s.confirm=false;mnPaint();s.pane.querySelector('#reset-my-notifications')?.focus();};}
  const ro=s.pane.querySelector('#reopen-my-notifications');if(ro)ro.onclick=()=>{s.status='loading';s.conflict=false;mnLoad();};
  if(focus&&focus!=='confirm-reset-my')s.pane.querySelector('#'+CSS.escape(focus))?.focus({preventScroll:true});}
 async function mnSend(path,body,signal){
  try{const t=await fetch('/api/auth/csrf',{cache:'no-store',credentials:'same-origin',signal});if(t.status===401)return{status:401};if(!t.ok)return{status:0};const j=await t.json();if(typeof j?.token!=='string')return{status:0};
   const r=await fetch(path,{method:'POST',cache:'no-store',credentials:'same-origin',headers:{'Content-Type':'application/json','X-CSRF-TOKEN':j.token},body:JSON.stringify(body),signal});
   let json=null;try{const x=await r.text();if(x.length<=8192)json=JSON.parse(x);}catch{json=null;}
   return{status:r.status,json};
  }catch{return{status:0};}}
 // 保存・戻すの共通の結果処理。expect：結果不明のとき、読み直した値が「成功した場合の値」かを確かめる関数。
 async function mnApply(path,body,done,expect){
  const c=mn;if(c.busy)return;c.busy=true;c.msg='';c.confirm=false;mnPaint();
  const ctl=c.controller=new AbortController(),live=()=>mn===c&&c.controller===ctl;
  const r=await mnSend(path,body,ctl.signal);if(!live())return;
  const finish=(msg,ok)=>{c.busy=false;c.msg=msg;if(ok){c.data=ok;c.draft=Object.fromEntries(mnKeys().map(k=>[k,ok[k]]));c.conflict=false;}mnPaint();};
  if(r.status===401){c.busy=false;mnOptions?.unauthorized?.();return;}
  if(r.status===200&&mnValid(r.json)){finish(done,r.json);return;}
  if(r.status===409){c.busy=false;c.conflict=r.json?.code==='version';c.msg=r.json?.code==='legacy'?MN_MSG.legacy:MN_MSG.conflict;mnPaint();return;}
  if(r.status===400){finish(MN_MSG.invalid);return;}
  if(r.status===429){finish(MN_MSG.throttled);return;}
  if(r.status===0||r.status===200){
   // 結果不明：自動で再送せず、読み直して期待どおりなら成功とみなす（失敗扱いにも、成功扱いにもしない）。
   const chk=await mnFetch(ctl.signal);if(!live())return;
   if(chk.status===200&&chk.json&&chk.json.version===body.expectedVersion+1&&expect(chk.json)){finish(done,chk.json);return;}
   if(chk.status===401){c.busy=false;mnOptions?.unauthorized?.();return;}
   finish(MN_MSG.unknown);return;}
  finish(MN_MSG.failed);}
 function mnSave(){
  const s=mn;if(!s||s.busy||!mnDirty(s))return;
  const body={expectedVersion:s.data.version};for(const k of mnKeys())body[k]=s.draft[k];
  mnApply('/api/ui/events/'+encodeURIComponent(s.eventId)+'/notification-settings',body,MN_MSG.saved,j=>mnKeys().every(k=>j[k]===body[k]));}
 function mnReset2(){
  const s=mn;if(!s||s.busy)return;
  const expectedValues=Object.fromEntries(mnKeys().map(k=>[k,s.data.defaults[k]]));
  mnApply('/api/ui/events/'+encodeURIComponent(s.eventId)+'/notification-settings/reset',{expectedVersion:s.data.version},MN_MSG.reset,j=>mnKeys().every(k=>j[k]===expectedValues[k]));}
 // ---- イベント監査ログの閲覧（WP14 PR③）。T56で閲覧モードの運営タブ「監査」へ移設。採用mockの「監査ログ」区画（.audit-scroll／.audit-table）の骨格だけを使い、取得は製品API（GET .../audit）だけ。読取専用で、編集中の下書きには触れない。
 // 担当管理者・全体管理者（canManage）だけにタブを出し、初めてタブを開いたときに取得する（約60秒を過ぎて開き直したときは表示を残したまま取り直す）。
 // 表示は日時・操作者の現在の表示名・種別と名称・操作名・詳細だけ（メール・内部IDはAPIが返さない）。詳細は nullable の短い要約（N04の第1段階。書込みは後続）で、nullなら固定文言、あれば textContent で表示する。全ての文字は textContent 相当（esc）で表示し、端末ストレージは使わない。
 let au=null,auOptions=null;
 const AU_TTL=60000;
 const auKeys='actors,next,rows,truncated',AU_MAX=1000,auRowKeys='action,actorDisplayName,at,category,detail,entityKind,entityLabel',auStrKeys='action,actorDisplayName,at,category,entityKind,entityLabel',AU_CATS=['設定の変更','参加登録・回答','閲覧','受付・当日進行','通知','バックアップ・ロールバック','その他'];
 const auNoDetail='変更内容は記録していません';
 function auValid(v){return !!v&&typeof v==='object'&&Object.keys(v).sort().join(',')===auKeys&&typeof v.truncated==='boolean'&&(v.next===null||typeof v.next==='string'&&/^\d{1,18}\.\d{1,18}$/.test(v.next))&&(v.next!==null)===v.truncated&&Array.isArray(v.actors)&&v.actors.length<=200&&v.actors.every(a=>!!a&&typeof a==='object'&&Object.keys(a).sort().join(',')==='displayName,key'&&/^[0-9a-f]{16}$/.test(a.key)&&typeof a.displayName==='string'&&a.displayName.length<=512)&&Array.isArray(v.rows)&&v.rows.length<=100&&
  v.rows.every(r=>!!r&&typeof r==='object'&&Object.keys(r).sort().join(',')===auRowKeys&&auStrKeys.split(',').every(k=>typeof r[k]==='string'&&r[k].length<=512)&&AU_CATS.includes(r.category)&&(r.detail===null||typeof r.detail==='string'&&r.detail.length>=1&&r.detail.length<=1000&&!/[\u0000-\u001f\u007f-\u009f]/.test(r.detail))&&Number.isFinite(Date.parse(r.at)));}
 function auReset(){if(au){au.controller?.abort();au.tab?.remove();au.pane?.remove();}au=null;auOptions=null;}
 function auMount(v,options){
  if(!v.canManage){auReset();return;}
  const key=options.userId+'|'+v.id;
  if(!au||au.key!==key){auReset();au={key,eventId:v.id,status:'idle',rows:[],truncated:false,next:null,actors:[],more:false,moreError:false,fq:{actor:'',from:'',to:''},error:'',controller:null,at:0,active:false,tab:null,pane:null,filter:''};}
  const c=au;auOptions=options;
  const app=options.app,nav=app.querySelector('.event-tabs'),layout=app.querySelector('.event-layout');if(!nav||!layout)return;
  if(!(c.tab?.isConnected&&c.pane?.isConnected)){
   const prefix='event-'+encodeURIComponent(c.eventId),el=rqEl;
   const tab=el('button',{type:'button',role:'tab','data-ops-tab':'audit',id:prefix+'-audit-tab','aria-controls':prefix+'-audit-panel','aria-selected':'false'},'監査');tab.tabIndex=-1;
   const pane=el('section',{class:'panel operations-pane','data-ops-pane':'audit',id:prefix+'-audit-panel',role:'tabpanel','aria-labelledby':tab.id,'aria-hidden':'true'});pane.hidden=true;
   const section=el('section',{id:'audit-section'});pane.append(section);
   nav.append(tab);(opsLastPane(app)||layout).after(pane);c.tab=tab;c.pane=pane;
   for(const b of app.querySelectorAll('[data-event-tab]'))b.addEventListener('click',()=>{if(au===c&&c.active)auShow(false);});
   opsKeys(app);
   tab.onclick=()=>{auShow(true);if(c.status==='idle')auFetch(c);else if(c.status==='ready'&&Date.now()-c.at>AU_TTL)auFetch(c,{keep:true});else if(c.status==='error')auFetch(c);};}
  auShow(c.active);auPaint();}
 function auShow(on){
  const c=au;if(!c||!c.tab)return;
  if(on)opsDeactivate(auOptions.app,c.tab);
  c.active=on;c.tab.classList.toggle('active',on);c.tab.setAttribute('aria-selected',String(on));c.tab.tabIndex=on?0:-1;c.pane.hidden=!on;c.pane.setAttribute('aria-hidden',String(!on));}
 function auQuery(s,more){const q=new URLSearchParams();if(more&&s.next)q.set('before',s.next);if(s.fq.actor)q.set('actor',s.fq.actor);if(s.fq.from)q.set('from',s.fq.from);if(s.fq.to)q.set('to',s.fq.to);const t=q.toString();return t?'?'+t:'';}
 async function auFetch(s,{keep=false,more=false}={}){
  s.controller?.abort();const c=s.controller=new AbortController(),live=()=>au===s&&s.controller===c;
  if(more){s.more=true;s.moreError=false;auPaint();}else if(!keep){s.status='loading';auPaint();}
  const fail=text=>{if(more){s.more=false;s.moreError=true;auPaint();return;}if(keep&&s.status==='ready')return;s.status='error';s.error=text;auPaint();}; // 取り直し（keep）の失敗は、表示中の行を残して何もしない
  try{const r=await fetch('/api/ui/events/'+encodeURIComponent(s.eventId)+'/audit'+auQuery(s,more),{cache:'no-store',credentials:'same-origin',signal:c.signal});if(!live())return;
   if(r.status===401){auOptions?.unauthorized?.();return;}
   if(!r.ok){fail(r.status===403||r.status===404?'監査ログを表示できません。イベントがないか、閲覧権限がなくなった可能性があります。':'監査ログを読み込めませんでした。');return;}
   const text=await r.text();if(text.length>262144)throw Error('audit');const v=JSON.parse(text);if(!live())return;
   if(!auValid(v)){fail('監査ログの形式が正しくないため表示できません。再読み込みしてください。');return;}
   if(more)s.rows=s.rows.concat(v.rows);else s.rows=v.rows;s.truncated=v.truncated;s.next=v.next;if(!more)s.actors=v.actors;s.more=false;s.moreError=false;s.status='ready';s.at=Date.now();auPaint();
  }catch{if(!live())return;fail('監査ログを読み込めませんでした。');}}
 function auInner(){const s=au,esc=auOptions.esc,head='<h2>監査ログ</h2>';
  if(s.status==='loading'||s.status==='idle')return head+'<p id="audit-status" class="tiny muted" role="status">監査ログを読み込んでいます。</p>';
  if(s.status==='error')return head+`<p id="audit-status" class="tiny muted" role="alert">${esc(s.error)} <button type="button" id="audit-retry" class="compact">再試行</button></p>`;
  const note='<p class="tiny muted">このイベントの操作を新しい順に100件ずつ表示します。変更内容は一部の操作だけ記録します（記録のない操作は「変更内容は記録していません」と表示）。 <button type="button" id="audit-reload" class="compact">最新を取得</button></p>';
  const fq=s.fq,fOn=!!(fq.actor||fq.from||fq.to);
  const period=`<form id="audit-period" class="tiny" novalidate><label>操作者 <select id="audit-actor"><option value="">すべて</option>${s.actors.map(a=>`<option value="${esc(a.key)}"${a.key===fq.actor?' selected':''}>${esc(a.displayName)}</option>`).join('')}</select></label>
   <fieldset style="border:0;margin:8px 0 0;padding:0;min-width:0"><legend style="padding:0">期間（日本時間）</legend><span style="display:flex;flex-wrap:wrap;align-items:center;gap:6px"><input type="date" data-sem-picker="date" id="audit-from" value="${esc(fq.from)}" min="2000-01-01" max="2200-12-31" aria-label="期間の開始日" style="width:auto;flex:0 1 11em"> <span aria-hidden="true">から</span> <input type="date" data-sem-picker="date" id="audit-to" value="${esc(fq.to)}" min="2000-01-01" max="2200-12-31" aria-label="期間の終了日（この日を含む）" style="width:auto;flex:0 1 11em"> <span aria-hidden="true">まで</span></span></fieldset>
   <p style="margin:8px 0 0"><button type="submit" class="compact">絞り込む</button> <button type="button" id="audit-clear" class="compact"${fOn?'':' disabled'}>解除</button> <span id="audit-period-error" class="tiny" role="alert" hidden></span></p></form>`;
  if(!s.rows.length)return head+note+period+(fOn?'<p id="audit-empty" class="muted tiny">この条件に合う操作記録はありません。</p>':'<p id="audit-empty" class="muted tiny">このイベントの操作記録はまだありません。</p>');
  const cnt=n=>s.rows.filter(r=>r.category===n).length,flt=AU_CATS.includes(s.filter)?s.filter:'',shown=flt?s.rows.filter(r=>r.category===flt):s.rows;
  const filter=`<p class="tiny"><label>操作の種類 <select id="audit-filter"><option value=""${flt?'':' selected'}>すべて（${s.rows.length}件）</option>${AU_CATS.filter(n=>cnt(n)>0||n===flt).map(n=>`<option value="${esc(n)}"${n===flt?' selected':''}>${esc(n)}（${cnt(n)}件）</option>`).join('')}</select></label></p>`;
  const rows=shown.map(r=>`<tr><td>${esc(auOptions.dateText(r.at))}</td><td>${esc(r.actorDisplayName)}</td><td>${esc(r.entityKind)}：${esc(r.entityLabel)}</td><td>${esc(r.action)}</td><td><div class="audit-detail" title="${esc(r.detail===null?auNoDetail:r.detail)}">${esc(r.detail===null?auNoDetail:r.detail)}</div></td></tr>`).join('');
  return head+note+period+filter+(shown.length?'':'<p id="audit-filter-empty" class="muted tiny">この種類の記録は、表示中の範囲にありません。</p>')+(s.truncated?(s.rows.length>=AU_MAX?`<p id="audit-truncated" class="tiny muted">${AU_MAX}件を表示しました。これより古い記録は、期間や操作者で絞り込んで見てください。</p>`:`<p id="audit-truncated" class="tiny muted">${s.rows.length}件を表示中。さらに古い記録があります。 <button type="button" id="audit-more" class="compact"${s.more?' disabled':''}>${s.more?'読み込んでいます…':'さらに古い記録を読み込む'}</button>${s.moreError?' <span id="audit-more-error" role="alert">読み込めませんでした。もう一度お試しください。</span>':''}</p>`):'')+
   (shown.length?`<p class="mobile-hint">表は左右にスクロールできます →</p><div class="audit-scroll" tabindex="0" aria-label="監査ログ。5行分の枠内でスクロール"><table class="audit-table"><thead><tr><th>時刻</th><th>操作者</th><th>エンティティ</th><th>操作内容</th><th>詳細</th></tr></thead><tbody>${rows}</tbody></table></div>`:'');}
 function auPaint(){const root=document.querySelector('#audit-section');if(!root||!au||!auOptions)return;root.innerHTML=auInner();const s=au;
  const retry=root.querySelector('#audit-retry'),reload=root.querySelector('#audit-reload');if(retry)retry.onclick=()=>auFetch(s);if(reload)reload.onclick=()=>auFetch(s,{keep:true});
  const more=root.querySelector('#audit-more');if(more)more.onclick=()=>{if(!s.more)auFetch(s,{more:true});};
  const form=root.querySelector('#audit-period');if(form){const err=form.querySelector('#audit-period-error'),val=id=>form.querySelector(id).value;
   form.onsubmit=e=>{e.preventDefault();for(const id of['#audit-from','#audit-to']){const m=window.SemPicker?.dateProblem(form.querySelector(id));if(m){err.hidden=false;err.textContent=m;form.querySelector(id).setAttribute('aria-invalid','true');form.querySelector(id).focus();return;}}const fq={actor:val('#audit-actor'),from:val('#audit-from'),to:val('#audit-to')},bad=(fq.from&&!/^\d{4}-\d{2}-\d{2}$/.test(fq.from))||(fq.to&&!/^\d{4}-\d{2}-\d{2}$/.test(fq.to))||(fq.from&&fq.to&&fq.from>fq.to);
    if(bad){err.hidden=false;err.textContent='期間の開始日が終了日より後になっています。日付を確かめてください。';form.querySelector('#audit-from').setAttribute('aria-invalid','true');return;}
    s.fq=fq;s.filter='';auFetch(s);};
   const clear=form.querySelector('#audit-clear');clear.onclick=()=>{s.fq={actor:'',from:'',to:''};s.filter='';auFetch(s);};}
  const sel=root.querySelector('#audit-filter');if(sel)sel.onchange=()=>{s.filter=sel.value;auPaint();const again=document.querySelector('#audit-filter');if(again)again.focus({preventScroll:true});};}
 function adLockout(options,saved){const view=adView,others=saved.filter(n=>n!=='担当管理者');overviewSave.busy=false;
  adLost={id:view.v.id,text:adLostText+(others.length?others.join('・')+'は保存済みです。':'')};overviewScope=null;overviewReset();render({...view.v,canManage:false},options);options.overviewSaved?.();}
 const overviewKeys='actorId,announcementMessage,capacity,choices,color,description,descriptionFormat,descriptionHtml,eventId,hasHeader,icon,location,locationUrl,mode,opensAt,participantCount,scheduledDate,selfReleaseAllowed,themeVersion,title,version,waitlistDeadline,waitlistEnabled';
 function overviewValid(v,actor,id){return v&&Object.keys(v).sort().join(',')===overviewKeys&&v.actorId===actor&&v.eventId===id&&['actorId','eventId','title','scheduledDate','location','locationUrl','icon','description','descriptionFormat','descriptionHtml','announcementMessage'].every(k=>typeof v[k]==='string')&&v.description.length<=1048576&&v.descriptionHtml.length<=4194304&&v.title.length<=4096&&v.location.length<=8192&&v.locationUrl.length<=8192&&v.icon.length<=256&&v.announcementMessage.length<=65536&&['text','markdown','html'].includes(v.descriptionFormat)&&Number.isFinite(Date.parse(v.scheduledDate))&&(v.opensAt===null||Number.isFinite(Date.parse(v.opensAt))&&Date.parse(v.opensAt)<=Date.parse(v.scheduledDate))&&(v.capacity===null||Number.isSafeInteger(v.capacity)&&v.capacity>=0)&&Number.isSafeInteger(v.participantCount)&&v.participantCount>=0&&Number.isSafeInteger(v.version)&&v.version>=0&&Number.isSafeInteger(v.themeVersion)&&v.themeVersion>=0&&typeof v.hasHeader==='boolean'&&typeof v.selfReleaseAllowed==='boolean'&&typeof v.waitlistEnabled==='boolean'&&(v.waitlistDeadline===null||typeof v.waitlistDeadline==='string')&&(v.mode===null||['system','light','dark'].includes(v.mode))&&Array.isArray(v.choices)&&v.choices.length<=1024&&new Set(v.choices.map(c=>c.id)).size===v.choices.length&&v.choices.every(c=>c&&Object.keys(c).sort().join(',')==='id,name'&&typeof c.id==='string'&&c.id.length>0&&c.id.length<=128&&typeof c.name==='string'&&c.name.length>0&&c.name.length<=256)&&(v.color===null||v.choices.some(c=>c.id===v.color));}
 function overviewContent(v,esc){v=overviewShown(v);const local=overviewLocal;
 const label=(text,field,key='',required=false,extra='')=>`<label><span class="compact-caption">${esc(text)}<span class="field-status${required?' required':''}">${required?'必須':'任意'}</span></span>${key||extra?`<span class="field-help" data-help-key="${esc(key)}" data-extra-text="${esc(extra)}"><button type="button" class="help-button" aria-label="入力説明を表示">?</button><span class="help-text" role="tooltip"></span></span>`:''}${field}</label>`;
 const input=(name,type='text',value=v[name[0].toLowerCase()+name.slice(1)]??'',required=false,max='')=>`<input name="${name}" type="${type==='datetime-local'?'text':type}" value="${esc(value)}" ${required?'required':''} ${max?`maxlength="${max}"`:''}${name==='EventIcon'?' placeholder="例：🎵／🎸"':name==='LocationUrl'?' placeholder="https://..."':''}${type==='datetime-local'?' data-datetime="true" data-sem-picker="datetime" placeholder="yyyy/MM/dd HH:mm" pattern="[0-9]{4}/[0-9]{2}/[0-9]{2} [0-9]{2}:[0-9]{2}" maxlength="16"':''}>`;
 const row=(name,nodes,pair=false)=>`<div class="overview-row${pair?' overview-pair':''}" data-overview-row="${name}">${nodes}</div>`;
 const options=(values,current)=>values.map(([value,text])=>`<option value="${esc(value)}" ${value===(current??'')?'selected':''}>${esc(text)}</option>`).join('');
 return '<div class="overview-layout">'+row('title',label('イベント名',input('Title','text',v.title,true,4096),'event.title',true))+row('dates',label('開場日時',input('OpensAt','datetime-local',local(v.opensAt)), '',false,'開場・受付開始の時刻です。空欄なら開場パートを表示しません。開始日時より前を指定してください。日時はAsia/Tokyoです。')+label('開始日時',input('ScheduledDate','datetime-local',local(v.scheduledDate),true),'event.date',true,'日時はAsia/Tokyoです。'),true)+row('place',label('場所',input('Location','text',v.location,false,8192),'event.location')+label('場所URL',input('LocationUrl','url',v.locationUrl,false,8192),'event.venueUrl'),true)+row('identity',label('イベントアイコン',input('EventIcon','text',v.icon,false,20),'',false,'イベント見出しに表示する絵文字などです。空欄で非表示にできます。')+label('参加人数上限',`<input name="Capacity" type="number" min="${v.participantCount}" step="1" value="${v.capacity??''}">`,'event.capacity'),true)+row('description','<div class="overview-description overview-description-flat">'+label('入力形式','<select id="description-format" name="DescriptionFormat">'+options([['text','プレーンテキスト'],['markdown','Markdown'],['html','HTML（安全なタグのみ）']],v.descriptionFormat)+'</select>','event.descriptionFormat')+label('概要',`<textarea id="description-source" name="Description" maxlength="1048576">${esc(v.description)}</textarea>`,'event.description')+'<div class="rich-preview" id="description-preview"></div></div>')+row('selfRelease',label('本人による登録の取り消し','<select name="SelfReleaseAllowed">'+options([['false','許可しない'],['true','許可する']],v.selfReleaseAllowed?'true':'false')+'</select>','',false,'許可すると、参加者は受付中に、理由を書いて自分の登録（演奏パート・観覧のみ）の取り消しを申請できます。担当管理者が承認したときに取り消されます。許可しないときは「登録後のキャンセルは運営へご相談ください」と表示します。'))+row('waitlist',label('観覧のキャンセル待ち','<select name="WaitlistEnabled">'+options([['false','受け入れない'],['true','受け入れる']],v.waitlistEnabled?'true':'false')+'</select>','',false,'参加人数の上限に達したあとの観覧の申込みを、順番待ち（キャンセル待ち）として受け付けます。枠が空く（参加者の取り消し・上限の引き上げ）と、申込み順に繰り上がり、本人へ通知します。キャンセル待ちの人がいる間は受け入れを止められず、参加人数の上限も減らせません。')+label('キャンセル待ちの期限',input('WaitlistDeadline','datetime-local',local(v.waitlistDeadline)),'',false,'空欄のときは、開催日の7日前の終日（日本時間 23:59）までです。期限を過ぎると、新しいキャンセル待ちの受付と繰り上げを止めます。日時はAsia/Tokyoです。'),true)+row('announcement',label('お知らせ',`<textarea name="AnnouncementMessage" maxlength="65536">${esc(v.announcementMessage)}</textarea>`,'event.announcement'))+row('header','<div class="overview-header">'+label('ヘッダー画像','<input type="file" id="header-upload" accept="image/png,image/jpeg,image/webp,image/gif">')+'<div id="image-preview"></div><button type="button" id="remove-image"'+(v.hasHeader?'':' disabled')+'>画像を削除</button><button type="button" id="revert-image" disabled>画像の下書きを取り消す</button><p class="tiny muted" id="header-status" role="status">JPEG・PNG・GIF・WebP。大きな写真は自動で縮小して送ります。ファイルを選んでも、まだ保存されません（この画面のプレビューは下書きです）。参加者に見える画像が変わるのは、編集バーの「変更を保存」を押したときです。編集を破棄すると元の画像に戻ります。保存時に長辺1600px以下のPNGへ変換し、撮影情報などは取り除きます。</p></div>')+row('theme',label('配色','<select name="EventColor">'+options([['','サイトの既定設定に従う'],...v.choices.map(t=>[t.id,t.name])],v.color)+'</select>','event.color')+label('明るさ','<select name="EventMode">'+options([['','サイトの既定設定に従う'],['system','端末設定に従う'],['light','ライト'],['dark','ダーク']],v.mode)+'</select>','event.mode'),true)+'</div><p class="tiny muted" role="status">「下書きに反映」は入力をこの画面のメモリ内の下書きにするだけで、まだ保存されません。編集バーの「変更を保存」で概要と配色を保存します（フェーズは「フェーズ設定」の区画、タイムテーブルは「タイムテーブル」の区画で別に下書きし、同じ「変更を保存」で概要の後（フェーズ、タイムテーブルの順）に保存します。配色プレビュー・入力中のHTML／Markdownプレビューは未接続で、保存済みの安全化済み概要だけを表示します）。キャンセル・閉じる・Escape・背景操作では、この画面の入力を破棄します。</p>';
 }

 // ヘッダー画像は、選ぶ・削除するは下書き（メモリだけ）にとどめ、参加者に見える画像が変わるのは編集バーの「変更を保存」を押したときだけ（PUT／DELETEは保存時に送る）。
 // 編集の破棄・編集モードの終了・別イベントへの移動・再読み込みで下書きは消え、元の画像に戻る（サーバーへは何も送っていない）。画像の版は持たず、保存時は最後の操作が残る。
 // 画像のバイト・ファイル名は画面・ログへ残さず、結果の文言は固定語だけ。プレビューはdata URL（CSPはimg-src 'self' data:）。
 const headerMessage={format:'JPEG・PNG・GIF・WebPの画像を選んでください。',decode:'画像を読み取れませんでした。壊れていないか確認してください。',dimensions:'画像の寸法が大きすぎます。別の画像を選ぶか、縮小してからお試しください。',output:'画像を1MiB以下に変換できませんでした。単純な画像を選ぶか、小さくしてからお試しください。',body:'画像を送信できませんでした。もう一度お試しください。'};
 function headerFail(r){return r.status===401?'ログインの有効期限が切れました。ログインし直してください。':r.status===403?'このログイン状態では画像を変更できません。ログインし直してください。':r.status===404?'イベントがないか、画像を編集する権限がありません。':r.status===400||r.status===415?(headerMessage[r.body?.code]||headerMessage.format):r.status===413||r.status===411?'画像が大きすぎます。10MiB以下の画像を選んでください。':r.status===429?'操作が多すぎます。しばらく待ってからもう一度お試しください。画像は変更されていません。':'ヘッダー画像を保存できませんでした。画像は変更されていません。';}
 async function headerRequest(id,method,body){
  const t=await fetch('/api/auth/csrf',{cache:'no-store',credentials:'same-origin'});if(t.status===401)return{status:401};if(!t.ok)return{status:0};const j=await t.json();if(typeof j?.token!=='string')return{status:0};
  const headers={'X-CSRF-TOKEN':j.token};if(body)headers['Content-Type']='application/octet-stream';
  const r=await fetch('/api/ui/events/'+encodeURIComponent(id)+'/header',{method,cache:'no-store',credentials:'same-origin',headers,body});
  let parsed=null;try{const text=await r.text();parsed=text.length<=4096?JSON.parse(text):null;}catch{parsed=null;}
  return{status:r.status,body:parsed};
 }
 function bindHeaderImage(root,v,epoch){
  const input=root.querySelector('#header-upload'),remove=root.querySelector('#remove-image'),revert=root.querySelector('#revert-image'),preview=root.querySelector('#image-preview'),status=root.querySelector('#header-status');
  if(!input||!remove||!revert||!preview||!status)return;
  const initial=status.textContent;let busy=false;
  const live=()=>epoch===overviewEpoch&&root.isConnected;
  const draft=()=>hdDraft&&hdDraft.scope===overviewScope?hdDraft:null;
  const paint=()=>{preview.textContent='';const d=draft(),locked=busy||overviewSave.busy;remove.disabled=locked||!(d?d.kind==='put':v.hasHeader);revert.disabled=locked||!d;input.disabled=locked;
   if(d&&d.kind==='delete'){const p=document.createElement('p');p.className='tiny muted';p.textContent='ヘッダー画像を削除する下書きです（保存するまで画像は残ります）。';preview.append(p);return;}
   if(!d&&!v.hasHeader)return;
   const img=document.createElement('img');img.className='header-image';img.alt=d?'ヘッダー画像の下書き（未保存）':'保存済みイベントヘッダー';img.onerror=()=>{img.removeAttribute('src');img.alt=d?'下書きの画像を表示できません。':'保存済み画像を表示できません。';};img.src=d?d.url:'/api/ui/events/'+encodeURIComponent(v.eventId)+'/header';preview.append(img);};
  const change=text=>{status.textContent=text;paint();overviewPaint();};
  // スマホの写真（約2400万〜4800万画素・10MiB超）は、下書きにする前にブラウザーで縮小する（サーバーの上限・メモリ制限は緩めない）。
  // 大きい（3MiB超または長辺3200px超）ときだけ、EXIFの向きを適用して長辺2400pxのJPEG（品質0.9）へ描き直す。透明部分は白。縮小できなければ原本を使う（10MiB以下のときだけ）。
  const HEADER_MAX=10*1024*1024,HEADER_ORIGINAL_MAX=100*1024*1024;
  async function shrinkHeader(file){
   if(typeof createImageBitmap!=='function')return null;
   let bitmap=null;
   try{
    bitmap=await createImageBitmap(file,{imageOrientation:'from-image'});
    const longest=Math.max(bitmap.width,bitmap.height);
    if(file.size<=3*1024*1024&&longest<=3200)return null;
    const scale=Math.min(1,2400/longest),w=Math.max(1,Math.round(bitmap.width*scale)),h=Math.max(1,Math.round(bitmap.height*scale));
    const canvas=document.createElement('canvas');canvas.width=w;canvas.height=h;
    const g=canvas.getContext('2d');if(!g)return null;
    g.fillStyle='#fff';g.fillRect(0,0,w,h);g.drawImage(bitmap,0,0,w,h);
    const blob=await new Promise(r=>canvas.toBlob(r,'image/jpeg',0.9));
    return blob&&blob.size>=12&&blob.size<=HEADER_MAX?blob:null;
   }catch{return null;}finally{bitmap?.close?.();}
  }
  // 先頭バイトで画像の種類を確かめる（PNG・JPEG・GIF・WebPだけ）。サーバーが保存時に改めて検査する。
  async function headerKind(file){const b=new Uint8Array(await file.slice(0,12).arrayBuffer()),at=(i,t)=>[...t].every((c,k)=>b[i+k]===c.charCodeAt(0));
   return b.length>=12&&(b[0]===0x89&&at(1,'PNG')||b[0]===0xff&&b[1]===0xd8&&b[2]===0xff||at(0,'GIF8')||at(0,'RIFF')&&at(8,'WEBP'));}
  const readUrl=blob=>new Promise(res=>{const fr=new FileReader();fr.onload=()=>res(typeof fr.result==='string'?fr.result:null);fr.onerror=()=>res(null);fr.readAsDataURL(blob);});
  input.onchange=async()=>{const file=input.files?.[0];input.value='';if(!file||busy||overviewSave.busy)return;
   if(file.size<12||file.size>HEADER_ORIGINAL_MAX){status.textContent=file.size>HEADER_ORIGINAL_MAX?'画像が大きすぎます（100MiB以下の画像を選んでください）。':headerMessage.decode;return;}
   busy=true;paint();status.textContent='画像を準備しています…';
   let body=null,url=null,kindOk=false;
   try{kindOk=await headerKind(file);if(kindOk){body=(await shrinkHeader(file))||file;if(body.size<=HEADER_MAX)url=await readUrl(body);}}catch{url=null;}
   if(!live())return;busy=false;
   if(!kindOk){status.textContent=headerMessage.format;paint();return;}
   if(body.size>HEADER_MAX){status.textContent='画像を縮小できませんでした。10MiB以下の画像を選んでください。';paint();return;}
   if(!url){status.textContent=headerMessage.decode;paint();return;}
   hdSave.unknown=false;hdDraft={scope:overviewScope,eventId:v.eventId,kind:'put',blob:body,url,hadHeader:v.hasHeader};
   change('画像を下書きにしました（まだ保存されていません）。参加者に見える画像が変わるのは、編集バーの「変更を保存」を押したときです。編集を破棄すると元の画像に戻ります。');};
  remove.onclick=()=>{if(busy||overviewSave.busy)return;const d=draft();
   if(d&&d.kind==='put'&&!v.hasHeader){hdReset();change('画像の下書きを取り消しました。');return;}
   if(!d&&!v.hasHeader)return;
   hdSave.unknown=false;hdDraft={scope:overviewScope,eventId:v.eventId,kind:'delete',blob:null,url:null,hadHeader:true};
   change('画像を削除する下書きにしました（まだ削除されていません）。参加者に見える画像が変わるのは、編集バーの「変更を保存」を押したときです。編集を破棄すると元の画像に戻ります。');};
  revert.onclick=()=>{if(busy||overviewSave.busy||!draft())return;hdReset();change('画像の下書きを取り消しました。保存済みの画像のままです。');};
  status.dataset.initial=initial;paint();
 }
 const overviewCatalogue=fetch('/field-help.ja.json',{cache:'no-store',credentials:'same-origin'}).then(r=>r.ok?r.json():{}).catch(()=>({}));
 function bindOverview(root,v){const epoch=++overviewEpoch,preview=root.querySelector('#description-preview');overviewBase=v;document.querySelector('#modal-submit').disabled=false;root.addEventListener('input',()=>{const e=document.querySelector('#modal-error');if(e)e.textContent='';});preview.innerHTML=v.descriptionHtml;preview.setAttribute('aria-label','保存済み概要の表示');for(const field of root.querySelectorAll('#description-source,#description-format'))field.oninput=()=>{preview.textContent='入力中のプレビューは未接続です。';};
 bindHeaderImage(root,v,epoch);
 for(const hint of root.querySelectorAll('.field-help')){overviewCatalogue.then(c=>{if(epoch!==overviewEpoch||!hint.isConnected)return;hint.querySelector('.help-text').textContent=[c[hint.dataset.helpKey],hint.dataset.extraText].filter(t=>typeof t==='string'&&t).join('\n');});const b=hint.querySelector('button');const hide=()=>{overviewTip?.remove();overviewTip=null;b.removeAttribute('aria-describedby');};const show=()=>{overviewTip?.remove();overviewTip=document.createElement('div');overviewTip.className='help-float';overviewTip.id='overview-field-help';overviewTip.setAttribute('role','tooltip');overviewTip.textContent=hint.querySelector('.help-text').textContent;document.querySelector('#dialog').append(overviewTip);const r=b.getBoundingClientRect(),t=overviewTip.getBoundingClientRect();overviewTip.style.left=Math.max(8,Math.min(r.left,innerWidth-t.width-8))+'px';overviewTip.style.top=Math.max(8,Math.min(r.bottom+8,innerHeight-t.height-8))+'px';b.setAttribute('aria-describedby','overview-field-help');};b.onclick=e=>{e.preventDefault();show();};b.onfocus=show;b.onmouseenter=show;b.onblur=hide;b.onmouseleave=hide;}
 for(const field of root.querySelectorAll('[data-datetime]')){field.oninput=()=>field.setCustomValidity('');field.oninvalid=()=>field.setCustomValidity('yyyy/MM/dd HH:mm の形式で入力してください');}root.querySelector('[name=Title]').focus();
 }
 document.querySelector('#dialog').addEventListener('keydown',e=>{if(e.key!=='Tab'||e.currentTarget.dataset.overviewEditor!=='true'&&e.currentTarget.dataset.phaseEditor!=='true'&&e.currentTarget.dataset.timetableEditor!=='true'&&e.currentTarget.dataset.timetableImport!=='true'&&e.currentTarget.dataset.questionEditor!=='true'&&e.currentTarget.dataset.releaseEditor!=='true')return;const controls=[...e.currentTarget.querySelectorAll('button,input,textarea,select,a[href]')].filter(b=>!b.disabled&&b.tabIndex>=0&&b.getClientRects().length),index=controls.indexOf(document.activeElement);if(controls.length&&(index<0||e.shiftKey&&index===0||!e.shiftKey&&index===controls.length-1)){e.preventDefault();controls[e.shiftKey?controls.length-1:0].focus();}});


 // ---- 全体管理者によるイベント作成（WP09 PR①）。採用mockの作成モーダル（イベント名・開始日時・演奏パート・開場日時）のDOMだけを使う。 ----
 // 採用mockの作成モーダルに場所の入力欄は無い（概要編集で後から入力する）ため、場所は空で作成する。カレンダーピッカーは未接続（テキスト入力のみ。概要編集と同じ）。
 // 送信はサーバーAPIだけ（mockの端末内保存・模擬作成は使わない）。入力値はDOM以外へ保存せず、メッセージ・ログへ出さない。
 // operationId は最初の送信で決め、結果不明のときは同じ内容・同じoperationIdで再送して確認する（新しいIDで再実行しない）。
 let create=null,createEpoch=0;
 const createSafeName=n=>n.length>0&&n.length<=40&&!/[<>&"'|\r\n\u0000-\u001f\u007f]/.test(n);
 const createFixed={title:'イベント名は1〜200文字で入力してください（改行・制御文字は使えません）。',
  date:'開始日時は yyyy/MM/dd HH:mm の形式で、2000〜2100年の存在する日時（Asia/Tokyo）を入力してください。',opens:'開場日時は、開始日時以前の存在する日時（yyyy/MM/dd HH:mm・Asia/Tokyo）を入力するか、空欄にしてください。',
  part:'パート名は1〜40文字で、< > & 引用符 | 改行は使用できません。',duplicate:'同じ名前のパートが既にあります。',parts:'パートは合計50件までです。'};
 const serverFixed={title:createFixed.title,scheduledDate:createFixed.date,opensAt:createFixed.opens,location:'入力内容を確認してください。',addedParts:'追加したパートの名前・分類・重複を確認してください（合計50件まで）。',
  presetIds:'選択したパートが現在のプリセットにありません。キャンセルして開き直してください。',body:'入力内容を確認してください。',operationId:'入力内容を確認してください。'};
 const createUuid=()=>crypto.randomUUID?crypto.randomUUID():'xxxxxxxx-xxxx-4xxx-yxxx-xxxxxxxxxxxx'.replace(/[xy]/g,c=>{const r=crypto.getRandomValues(new Uint8Array(1))[0]&15;return (c==='x'?r:(r&3|8)).toString(16);});
 function createValid(v){return !!v&&Object.keys(v).sort().join(',')==='presets,version'&&Number.isSafeInteger(v.version)&&v.version>=0&&Array.isArray(v.presets)&&v.presets.length<=50&&
  v.presets.every(p=>p&&Object.keys(p).sort().join(',')==='category,id,name'&&typeof p.id==='string'&&p.id.length>=1&&p.id.length<=64&&typeof p.name==='string'&&createSafeName(p.name)&&['Sing','Play'].includes(p.category))&&
  new Set(v.presets.map(p=>p.id)).size===v.presets.length&&new Set(v.presets.map(p=>p.name.toUpperCase())).size===v.presets.length;}
 // 採用mockの最終DOM（compact-caption・field-status・field-help）。入力説明は固定の外部日本語JSON（event.title／event.date）と、項目固有の補足を表示する。
 function createLabel(text,required,key,extra,field,cls=''){const help=key||extra?`<span class="field-help" data-help-key="${key}" data-extra-text="${extra}"><button type="button" class="help-button" aria-label="入力説明を表示">?</button><span class="help-text" role="tooltip"></span></span>`:'';
  return `<label${cls?` class="${cls}"`:''}><span class="compact-caption">${text}<span class="field-status${required?' required':''}">${required?'必須':'任意'}</span></span>${help}${field}</label>`;}
 function createContent(){const dateInput=(name,req)=>`<input name="${name}" type="text"${req?' required':''} data-datetime="true" data-sem-picker="datetime" placeholder="yyyy/MM/dd HH:mm" pattern="[0-9]{4}/[0-9]{2}/[0-9]{2} [0-9]{2}:[0-9]{2}" maxlength="16" autocomplete="off">`;
  return createLabel('イベント名',true,'event.title','','<input name="title" required maxlength="200" autocomplete="off">')+createLabel('開始日時',true,'event.date','必須・先頭パートの準備開始',dateInput('date',true))+
  '<fieldset><legend>イベントの演奏パート</legend><p class="tiny muted">プリセットから不要なパートをOFFにし、不足するパートを追加できます。</p><div id="creation-parts"></div><div class="form-grid">'+createLabel('追加するパート名',false,'','','<input id="creation-part-name" maxlength="40" autocomplete="off">')+createLabel('分類',false,'','','<select id="creation-part-category"><option value="Sing">声パート</option><option value="Play">楽器パート</option></select>')+'</div><button type="button" id="creation-part-add">このイベントへパート追加</button></fieldset>'+
  createLabel('開場日時',false,'','任意。開場・受付開始の時刻です。空欄なら開場パートを表示しません。開始日時より前を指定してください。',dateInput('OpensAt',false))+
  '<p class="tiny muted">未入力なら開場・受付パートを表示しません。先頭が曲の場合、開始日時から準備を始め、その後に演奏開始となります。</p>';}
 function createParts(){const box=document.querySelector('#creation-parts');if(!box||!create)return;box.replaceChildren();create.parts.forEach(part=>{const label=document.createElement('label');label.className='inline';const caption=document.createElement('span');caption.className='compact-caption';caption.textContent=part.name;const status=document.createElement('span');status.className='field-status';status.textContent='任意';caption.append(status);
  const help=document.createElement('span');help.className='field-help';help.dataset.extraText=part.category;const hb=document.createElement('button');hb.type='button';hb.className='help-button';hb.setAttribute('aria-label','入力説明を表示');hb.textContent='?';const ht=document.createElement('span');ht.className='help-text';ht.setAttribute('role','tooltip');help.append(hb,ht);
  const input=document.createElement('input');input.type='checkbox';input.dataset.creationPart=part.key;input.checked=part.on;input.disabled=create.locked||create.busy;input.onchange=()=>{part.on=input.checked;};label.append(caption,help,input);box.append(label);});createHelp(box);}
 // 入力説明のツールチップ（概要編集と同じ表示）。説明文は固定の外部JSONから読み、失敗しても入力は妨げない。
 function createHelp(root){const epoch=create?.epoch;for(const hint of root.querySelectorAll('.field-help')){if(hint.dataset.bound)continue;hint.dataset.bound='1';overviewCatalogue.then(c=>{if(!create||epoch!==create.epoch||!hint.isConnected)return;hint.querySelector('.help-text').textContent=[c[hint.dataset.helpKey],hint.dataset.extraText].filter(t=>typeof t==='string'&&t).join('\n');});
  const b=hint.querySelector('button');const hide=()=>{overviewTip?.remove();overviewTip=null;b.removeAttribute('aria-describedby');};const show=()=>{overviewTip?.remove();overviewTip=document.createElement('div');overviewTip.className='help-float';overviewTip.id='overview-field-help';overviewTip.setAttribute('role','tooltip');overviewTip.textContent=hint.querySelector('.help-text').textContent||hint.dataset.extraText||'';document.querySelector('#dialog').append(overviewTip);const r=b.getBoundingClientRect(),t=overviewTip.getBoundingClientRect();overviewTip.style.left=Math.max(8,Math.min(r.left,innerWidth-t.width-8))+'px';overviewTip.style.top=Math.max(8,Math.min(r.bottom+8,innerHeight-t.height-8))+'px';b.setAttribute('aria-describedby','overview-field-help');};
  b.onclick=e=>{e.preventDefault();show();};b.onfocus=show;b.onmouseenter=show;b.onblur=hide;b.onmouseleave=hide;}}
 function createLock(locked){if(!create)return;create.locked=locked;for(const e of document.querySelectorAll('#dialog-body input,#dialog-body select,#dialog-body button:not(.help-button)'))e.disabled=locked||create.busy;}
 function createBusy(on){if(!create)return;create.busy=on;document.querySelector('#modal-form')?.setAttribute('aria-busy',String(on));document.querySelector('#modal-submit').disabled=on||create.dead;for(const e of document.querySelectorAll('#dialog-body input,#dialog-body select,#dialog-body button:not(.help-button)'))e.disabled=on||create.locked;document.querySelector('#cancel').disabled=on;}
 function createError(text){const e=document.querySelector('#modal-error');if(e)e.textContent=text;}
 function createBind(root,editor){create={epoch:++createEpoch,editor,parts:editor.presets.map(p=>({key:'preset:'+p.id,id:p.id,name:p.name,category:p.category,source:'preset',on:true})),busy:false,locked:false,dead:false,pending:null,controller:null,added:0};
  createParts();createHelp(root);for(const field of root.querySelectorAll('[data-datetime]')){field.oninput=()=>field.setCustomValidity('');field.oninvalid=()=>field.setCustomValidity('yyyy/MM/dd HH:mm の形式で入力してください');}
  const name=root.querySelector('#creation-part-name');
  const add=()=>{if(!create||create.busy||create.locked)return;try{const text=name.value.trim(),category=root.querySelector('#creation-part-category').value;
   if(!createSafeName(text))throw Error(createFixed.part);if(!['Sing','Play'].includes(category))throw Error(createFixed.part);
   if(create.parts.some(p=>p.name.toLocaleLowerCase()===text.toLocaleLowerCase()))throw Error(createFixed.duplicate);if(create.parts.length>=50)throw Error(createFixed.parts);
   create.parts.push({key:'added:'+(++create.added),name:text,category,source:'added',on:true});createParts();name.value='';createError('');}catch(err){createError(err.message);}};
  root.querySelector('#creation-part-add').onclick=add;name.onkeydown=e=>{if(e.key==='Enter'){e.preventDefault();add();}};
  document.querySelector('#modal-submit').disabled=false;root.querySelector('[name=title]').focus();}
 // yyyy/MM/dd HH:mm（Asia/Tokyo）→ {iso, ms}。存在しない日時・2000〜2100年（UTC）の範囲外は null。
 function createInstant(text){const m=/^(\d{4})\/(\d{2})\/(\d{2}) (\d{2}):(\d{2})$/.exec(text);if(!m)return null;const [y,mo,d,h,mi]=m.slice(1).map(Number),utc=Date.UTC(y,mo-1,d,h,mi),check=new Date(utc);
  if(check.getUTCFullYear()!==y||check.getUTCMonth()!==mo-1||check.getUTCDate()!==d||h>23||mi>59)return null;const real=utc-9*3600000;if(real<Date.UTC(2000,0,1)||real>=Date.UTC(2101,0,1))return null;return{iso:`${m[1]}-${m[2]}-${m[3]}T${m[4]}:${m[5]}:00+09:00`,ms:real};}
 // 入力を検査して送信本文を作る。不正なら固定文言を投げる（入力値は含めない）。
 function createBody(){const f=name=>document.querySelector('#dialog-body [name='+name+']').value.trim();
  const title=f('title'),start=createInstant(f('date')),rawOpens=f('OpensAt'),opens=rawOpens===''?null:createInstant(rawOpens);
  if(title.length<1||title.length>200||/[\u0000-\u001f\u007f]/.test(title))throw Error(createFixed.title);if(!start)throw Error(createFixed.date);if(rawOpens!==''&&(!opens||opens.ms>start.ms))throw Error(createFixed.opens);
  const on=create.parts.filter(p=>p.on);if(on.length>50)throw Error(createFixed.parts);
  return JSON.stringify({operationId:createUuid(),title,scheduledDate:start.iso,opensAt:opens?opens.iso:null,location:'',presetVersion:create.editor.version,presetIds:on.filter(p=>p.source==='preset').map(p=>p.id),addedParts:on.filter(p=>p.source==='added').map(p=>({name:p.name,category:p.category}))});}
 async function createSend(body,signal){const r=await fetch('/api/auth/csrf',{cache:'no-store',credentials:'same-origin',signal});if(r.status===401)return{status:401};if(!r.ok)return{status:0};const j=await r.json();if(typeof j?.token!=='string')return{status:0};
  const response=await fetch('/api/ui/events',{method:'POST',cache:'no-store',credentials:'same-origin',signal,headers:{'Content-Type':'application/json','X-CSRF-TOKEN':j.token},body});let parsed=null;try{const text=await response.text();parsed=text.length<=4096?JSON.parse(text):null;}catch{parsed=null;}return{status:response.status,body:parsed};}
 async function createSubmit({unauthorized,done}){const current=create,dialog=document.querySelector('#dialog');if(!current||current.busy||current.dead||!dialog.open||dialog.dataset.eventCreate!=='true')return;const epoch=current.epoch;createError('');
  if(!current.pending){let body;try{body=createBody();}catch(err){createError(err.message);return;}current.pending={body};}
  current.controller=new AbortController();createBusy(true);let result;try{result=await createSend(current.pending.body,current.controller.signal);}catch{result={status:0};}
  if(create!==current||epoch!==current.epoch)return;createBusy(false);current.controller=null;const status=result.status,body=result.body;
  if(status===200&&body&&Object.keys(body).join(',')==='id'&&typeof body.id==='string'&&/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/.test(body.id)){current.dead=true;dialog.close();done(body.id);return;}
  // 何も書かれなかったと確実に言える応答（400・401・403・409のプリセット・429）だけ、次の送信で新しいoperationIdを使う。それ以外は結果不明として同じ内容で再送する。
  const definite=[400,401,403,429].includes(status)||status===409&&body?.code==='presetVersion';
  if(status===401){current.pending=null;unauthorized();return;}
  if(definite){current.pending=null;}
  if(status===400){createError(serverFixed[body?.code]||serverFixed.body);return;}
  if(status===403){current.dead=true;createLock(true);document.querySelector('#modal-submit').disabled=true;createError('イベントを作成できるのは全体管理者だけです。権限が変更された可能性があります。キャンセルして開き直してください。');return;}
  if(status===429){createError('操作が多すぎます。しばらく待ってからもう一度お試しください。');return;}
  if(status===409&&body?.code==='presetVersion'){current.dead=true;createLock(true);document.querySelector('#modal-submit').disabled=true;createError('パートのプリセットが更新されました。キャンセルして開き直し、最新の内容を確認してください。');return;}
  if(status===409){current.dead=true;createLock(true);document.querySelector('#modal-submit').disabled=true;createError('この操作は別の内容で記録されています。イベント一覧で作成済みか確認してから、開き直してください。');return;}
  // 結果不明（通信失敗・5xx・不正な成功応答）。作成済みの可能性があるため、入力を固定して同じoperationIdで再送し確認する。
  createLock(true);document.querySelector('#modal-submit').textContent='結果を確認する';
  createError(status===0?'通信に失敗しました。作成されたかどうかを確認できません。「結果を確認する」を押すと同じ操作として再送し、作成済みか確認します。キャンセルする場合は、先にイベント一覧を確認してください。':'結果を確認できませんでした。作成済みの可能性があります。「結果を確認する」を押すと同じ操作として再送し、作成済みか確認します。キャンセルする場合は、先にイベント一覧を確認してください。');}
 function createBusyNow(){return !!create?.busy;}
 function closeCreate(){if(!create)return;createEpoch++;const current=create;create=null;current.controller?.abort();overviewTip?.remove();overviewTip=null;const d=document.querySelector('#dialog');if(d)delete d.dataset.eventCreate;document.querySelector('#modal-form')?.removeAttribute('aria-busy');const c=document.querySelector('#cancel');if(c){c.disabled=false;c.onclick=null;}const s=document.querySelector('#modal-submit');if(s)s.disabled=false;document.querySelector('#new-event')?.focus();}
 // ---- 当日進行の参加者表示・管理者表示（WP20 PR⑥・PR⑦）。GET /api/ui/events/{id}/progress へ接続する（読取専用）。 ----
 // 詳細の開催日時がクライアント日付（JST）の前後1日以内のときだけ取得する。応答が eventDay:true のときだけ、mockと同じ位置（チェックインの後）へ data-ops-tab="progress"「当日進行」と [data-ops-pane="progress"] を動的に足す。
 // 管理者（応答が view:"manager" の人だけ）には、参加者向けの「当日進行」と管理者向けの「当日進行（管理）」の2つのタブを出す（切替ボタンはない。2つのタブは同じパネルを共有し、選択はメモリだけ）。参加者の応答では管理者のタブを出さない。
 // タブの選択・取得結果・時計のずれはこのクロージャのメモリだけ（端末ストレージ・console・DOM属性へ残さない）。短縮案のトークンは検証だけして保持しない。
 // 状態の切替えはサーバーの記録だけ。端末の時計はカウントダウンの残り時間の計算にだけ使う（serverNow と送受信時刻の中点でずれを補正する）。取得できなければ「終了」「オンスケ」を出さず、読み込めなかったことを示す。
 const PG_BASE='current,eventDay,health,mine,next,serverNow,started,version,view',PG_MANAGER='canRecord,nextAction,proposal,rows,target';
 const PG_ALL=[...PG_BASE.split(','),...PG_MANAGER.split(',')].sort().join(','),PG_ZONE={timeZone:'Asia/Tokyo'};
 const PG_CUR='kind,partId,phase,target,targetKind,title',PG_NEXT='end,kind,partId,prepStart,start,title',PG_MINE='partId,prepStart,start,title';
 let pg=null;
 const pgDay=ms=>Math.floor((ms+32400000)/86400000);
 const pgText=(t,n)=>typeof t==='string'&&t.length>=1&&t.length<=n;
 const pgKind=k=>['opening','song','transition'].includes(k);
 // 応答は厳格に検査する。形式違いの200は失敗として扱い、何も成功表示しない。管理者の項目（短縮案のトークンを含む）は保持しない。
 function pgParse(b){
  if(!b||typeof b!=='object'||Array.isArray(b)||!['participant','manager'].includes(b.view)||typeof b.eventDay!=='boolean'||!ckTime(b.serverNow))return null;
  if(!b.eventDay)return ckKeys(b,'eventDay,serverNow,view')?{view:b.view,eventDay:false,serverNow:Date.parse(b.serverNow)}:null;
  if(!ckKeys(b,b.view==='manager'?PG_ALL:PG_BASE)||typeof b.started!=='boolean'||!Number.isSafeInteger(b.version)||b.version<0)return null;
  let admin=null;if(b.view==='manager'){admin=pgParseManager(b);if(!admin)return null;}
  const h=b.health;if(!ckKeys(h,'behind,deltaMs')||!Number.isSafeInteger(h.deltaMs)||typeof h.behind!=='boolean'||h.behind!==h.deltaMs>0)return null;
  let current=null,next=null;const c=b.current;
  if(c!==null){
   if(!ckKeys(c,PG_CUR)||!pgKind(c.kind)||!pgText(c.partId,200)||!pgText(c.title,500)||!ckTime(c.target))return null;
   const ok=c.kind==='song'?{waiting:['PrepStart','Start'],prep:['Start'],performing:['End']}:{waiting:['Start'],running:['End']};
   if(!Object.hasOwn(ok,c.phase)||!ok[c.phase].includes(c.targetKind))return null;
   current={kind:c.kind,partId:c.partId,title:c.title,phase:c.phase,target:Date.parse(c.target),targetText:c.target,targetKind:c.targetKind};}
  const n=b.next;
  if(n!==null){
   if(!ckKeys(n,PG_NEXT)||!pgKind(n.kind)||!pgText(n.partId,200)||!pgText(n.title,500)||!ckTime(n.start)||!ckTime(n.end)||!(n.prepStart===null?n.kind!=='song':n.kind==='song'&&ckTime(n.prepStart)))return null;
   next={kind:n.kind,title:n.title,prepStart:n.prepStart===null?null:Date.parse(n.prepStart),start:Date.parse(n.start),end:Date.parse(n.end)};}
  if(!Array.isArray(b.mine)||b.mine.length>500)return null;
  const mine=[];for(const m of b.mine){if(!ckKeys(m,PG_MINE)||!pgText(m.partId,200)||!pgText(m.title,500)||!ckTime(m.prepStart)||!ckTime(m.start))return null;mine.push({partId:m.partId,title:m.title,prepStart:Date.parse(m.prepStart),start:Date.parse(m.start)});}
  if(admin&&((current===null)!==(admin.nextAction===null)||current&&(current.partId!==admin.nextAction.partId||admin.rows.find(r=>r.status!=='done')?.partId!==current.partId)))return null;
  return{view:b.view,eventDay:true,serverNow:Date.parse(b.serverNow),started:b.started,version:b.version,deltaMs:h.deltaMs,behind:h.behind,current,next,mine,admin};}
 // 管理者の項目（行・次の操作・短縮案）。キー集合・型・範囲を厳格に検査し、通らなければ応答全体を失敗として扱う。短縮案のトークンは形式だけ確かめて保持しない（承認はPR⑩）。
 const PG_ROW='artist,estimable,icon,kind,lengthSeconds,partId,points,prepInput,prepSeconds,shorten,status,title',PG_PT='actual,latest,original,point',PG_PROP='absorbedSeconds,cuts,delaySeconds,remainingSeconds,target,token',PG_CUT='afterSeconds,beforeSeconds,field,partId,title',PG_POINTS=['PrepStart','Start','End'];
 const pgSec=n=>Number.isSafeInteger(n)&&n>=0&&n<=31622400;
 function pgParseManager(b){
  if(!Array.isArray(b.rows)||b.rows.length>500||typeof b.canRecord!=='boolean'||!(b.target===null||ckTime(b.target)))return null;
  const rows=[],ids=new Set();
  for(const r of b.rows){
   if(!ckKeys(r,PG_ROW)||!pgKind(r.kind)||!pgText(r.partId,200)||ids.has(r.partId)||!pgText(r.title,500)||typeof r.artist!=='string'||r.artist.length>500||typeof r.icon!=='string'||r.icon.length>100||typeof r.estimable!=='boolean')return null;
   ids.add(r.partId);const song=r.kind==='song';
   if(!(song?['waiting','prep','performing','done']:['waiting','running','done']).includes(r.status)||!pgSec(r.lengthSeconds)||!(song?pgSec(r.prepSeconds):r.prepSeconds===null)||!(r.prepInput===null||song&&pgSec(r.prepInput)))return null;
   if(!(r.shorten===null||ckKeys(r.shorten,'allow,minSeconds')&&typeof r.shorten.allow==='boolean'&&pgSec(r.shorten.minSeconds)))return null;
   const names=song?PG_POINTS:PG_POINTS.slice(1);if(!Array.isArray(r.points)||r.points.length!==names.length)return null;
   const points=[];for(let i=0;i<names.length;i++){const p=r.points[i];if(!ckKeys(p,PG_PT)||p.point!==names[i]||!ckTime(p.original)||!ckTime(p.latest)||!(p.actual===null||ckTime(p.actual)))return null;points.push({point:p.point,original:Date.parse(p.original),latest:Date.parse(p.latest),actual:p.actual===null?null:Date.parse(p.actual)});}
   rows.push({partId:r.partId,kind:r.kind,title:r.title,artist:r.artist,status:r.status,prepSeconds:r.prepSeconds,lengthSeconds:r.lengthSeconds,estimable:r.estimable,prepInput:r.prepInput,shorten:r.shorten===null?null:{allow:r.shorten.allow,minSeconds:r.shorten.minSeconds},points});}
  let nextAction=null;const a=b.nextAction;
  if(a!==null){
   const row=a&&typeof a==='object'?rows.find(r=>r.partId===a.partId):null;
   if(!ckKeys(a,'also,label,partId,point')||!row||!row.points.some(p=>p.point===a.point)||!pgText(a.label,300)||!(a.also===null||ckKeys(a.also,'partId,point')&&ids.has(a.also.partId)&&PG_POINTS.includes(a.also.point)))return null;
   nextAction={partId:a.partId,point:a.point,label:a.label};}
  const q=b.proposal;
  if(!ckKeys(q,PG_PROP)||typeof q.token!=='string'||!/^[0-9a-f]{64}$/.test(q.token)||!(q.target===null||ckTime(q.target))||!pgSec(q.delaySeconds)||!pgSec(q.absorbedSeconds)||!pgSec(q.remainingSeconds)||q.absorbedSeconds+q.remainingSeconds!==q.delaySeconds||!Array.isArray(q.cuts)||q.cuts.length>500)return null;
  const cuts=[];for(const c of q.cuts){if(!ckKeys(c,PG_CUT)||!ids.has(c.partId)||!pgText(c.title,500)||!['prep','duration'].includes(c.field)||!pgSec(c.beforeSeconds)||!pgSec(c.afterSeconds)||c.afterSeconds>=c.beforeSeconds)return null;cuts.push({title:c.title,field:c.field,beforeSeconds:c.beforeSeconds,afterSeconds:c.afterSeconds});}
  return{rows,nextAction,canRecord:b.canRecord,target:b.target===null?null:Date.parse(b.target),proposal:{token:q.token,target:q.target===null?null:Date.parse(q.target),delaySeconds:q.delaySeconds,absorbedSeconds:q.absorbedSeconds,remainingSeconds:q.remainingSeconds,cuts}};}
 async function pgRead(id,signal){
  const t0=Date.now();
  try{const r=await fetch('/api/ui/events/'+encodeURIComponent(id)+'/progress',{cache:'no-store',credentials:'same-origin',signal});if(r.status!==200)return{status:r.status};
   const text=await r.text(),t1=Date.now();if(text.length>3000000)return{status:0};const d=pgParse(JSON.parse(text));return d?{status:200,data:d,offset:d.serverNow-Math.round((t0+t1)/2)}:{status:0};
  }catch{return{status:0};}}
 function pgReset(){pgEstClose();if(pg){pg.controller?.abort();pg.tab?.remove();pg.tab2?.remove();pg.pane?.remove();pg=null;}}
 const pgShown=c=>c.data?c.data.eventDay===true:c.error;
 // タブ・パネルの共通操作（チェックインのタブと同じ並びの中で、選択は常に1つだけ）。
 function opsDeactivate(app,keep){
  const grp=keep?.closest?.('.group-pane'),gt=grp?app.querySelector('[data-group-tab][aria-controls="'+grp.id+'"]'):null;
  for(const b of app.querySelectorAll('[data-event-tab],[data-ops-tab],[data-group-tab]')){if(b===keep)continue;
   if(b===gt){b.classList.add('active');b.setAttribute('aria-selected','true');b.tabIndex=0;grp.hidden=false;grp.setAttribute('aria-hidden','false');continue;}
   b.classList.remove('active');b.setAttribute('aria-selected','false');b.tabIndex=-1;if(keep&&b.getAttribute('aria-controls')===keep.getAttribute('aria-controls'))continue;const p=document.getElementById(b.getAttribute('aria-controls'));if(p){p.hidden=true;p.setAttribute('aria-hidden','true');}}
  if(ck&&ck.tab!==keep)ck.active=false;if(pg&&pg.tab!==keep&&pg.tab2!==keep)pg.active=false;if(nx&&nx.tab!==keep)nx.active=false;if(bk&&bk.tab!==keep)bk.active=false;if(au&&au.tab!==keep)au.active=false;if(mn&&mn.tab!==keep)mn.active=false;}
 function opsKeys(app){
  opsTrack(app);
  const all=()=>[...app.querySelectorAll('[data-event-tab],[data-ops-tab],[data-group-tab]')].filter(b=>!b.closest('.subtabs')&&!b.hidden);
  for(const b of all())b.onkeydown=e=>{const list=all(),i=list.indexOf(b),n=e.key==='ArrowRight'?(i+1)%list.length:e.key==='ArrowLeft'?(i+list.length-1)%list.length:e.key==='Home'?0:e.key==='End'?list.length-1:-1;if(n<0)return;e.preventDefault();list[n].click();list[n].focus();};}
 // 運営タブ（data-ops-tab）の置き場所。グループのパネル（その他管理項目）の中のパネルは数えない（あとから作るパネルをグループの中へ入れない）。
 function opsLastPane(app){return[...app.querySelectorAll('.operations-pane')].filter(p=>!p.closest('.group-pane')&&!p.parentElement.closest('.operations-pane')).pop();}
 // タブの並びと、まとめ（その他管理項目＝監査＋バックアップ）。各機能は自分のタブとパネルを作り、ここで決まった順に並べ直す（機能側のコードと検査が使う data-* 属性・id は変えない）。
 const TAB_RANK={progress:0,main:2,roster:3,checkin:4,'my-notifications':4.5,'progress-admin':5,manage:6,messages:7,other:8};
 let tabObserver=null;
 function tabsArrange(app){
  const nav=app.querySelector('.event-tabs');if(!nav)return;
  tabObserver?.disconnect();
  try{
   const subs=['audit','backup'].map(k=>app.querySelector('[data-ops-tab="'+k+'"]')).filter(Boolean);
   let gt=nav.querySelector('[data-group-tab="other"]'),gp=app.querySelector('.group-pane[data-group-pane="other"]');
   if(!subs.length){if(gt){const was=gt.getAttribute('aria-selected')==='true';gt.remove();gp?.remove();if(was){const m=nav.querySelector('[data-event-tab="main"]');m?.click();}}}
   else{
    const prefix=(nav.querySelector('[data-event-tab="main"]')?.id||'event-x-main-tab').replace(/-main-tab$/,'');
    if(!gt||!gp){
     gt=rqEl('button',{type:'button',role:'tab','data-group-tab':'other',id:prefix+'-other-tab','aria-controls':prefix+'-other-panel','aria-selected':'false'},'その他管理項目');gt.tabIndex=-1;
     gp=rqEl('section',{class:'panel group-pane','data-group-pane':'other',id:prefix+'-other-panel',role:'tabpanel','aria-labelledby':gt.id,'aria-hidden':'true'});gp.hidden=true;
     const strip=rqEl('div',{class:'tabs subtabs',role:'tablist','aria-label':'その他管理項目'});gp.append(strip);
     strip.onkeydown=e=>{const list=[...strip.querySelectorAll('[role=tab]')],i=list.indexOf(document.activeElement);if(i<0)return;const n=e.key==='ArrowRight'?(i+1)%list.length:e.key==='ArrowLeft'?(i+list.length-1)%list.length:e.key==='Home'?0:e.key==='End'?list.length-1:-1;if(n<0)return;e.preventDefault();list[n].click();list[n].focus();};
     gt.onclick=()=>{if(!strip.querySelector('[aria-selected=true]'))strip.querySelector('[role=tab]')?.click();else{opsDeactivate(app,strip.querySelector('[aria-selected=true]'));}};
     for(const b of nav.querySelectorAll('[data-event-tab]'))b.addEventListener('click',()=>{gt.classList.remove('active');gt.setAttribute('aria-selected','false');gt.tabIndex=-1;gp.hidden=true;gp.setAttribute('aria-hidden','true');});
     nav.append(gt);(opsLastPane(app)||app.querySelector('.event-layout')).after(gp);}
    const strip=gp.querySelector('.subtabs');
    subs.forEach((t,i)=>{if(strip.children[i]!==t)strip.insertBefore(t,strip.children[i]||null);const pane=document.getElementById(t.getAttribute('aria-controls'));if(pane&&pane.parentNode!==gp)gp.append(pane);});}
   const rank=b=>TAB_RANK[b.dataset.eventTab||b.dataset.opsTab||b.dataset.groupTab]??9,tabs=[...nav.children],sorted=[...tabs].sort((a,b)=>rank(a)-rank(b));
   if(sorted.some((b,i)=>b!==tabs[i]))for(const b of sorted)nav.append(b);
   opsKeys(app);
  }finally{if(nav.isConnected)tabObserver?.observe(nav,{childList:true});}}
 function tabsWatch(app){
  tabObserver?.disconnect();const nav=app.querySelector('.event-tabs');if(!nav)return;
  tabObserver=new MutationObserver(()=>{if(app.isConnected)tabsArrange(app);});tabsArrange(app);}
 function pgSnap(){const a=document.activeElement;if(!pg||!a)return null;if(a.dataset?.opsTab==='progress'||a.dataset?.opsTab==='progress-admin')return{sel:'[data-ops-tab="'+a.dataset.opsTab+'"]'};if(a.id==='retry-progress')return{sel:'#retry-progress'};if(a.id==='show-progress-plan')return{sel:'#show-progress-plan'};if(a.id==='advance-progress')return{sel:'#advance-progress'};if(a.id==='approve-live-buffer')return{sel:'#approve-live-buffer'};return null;}
 function pgRefocus(app,snap){if(!snap||!['[data-ops-tab="progress"]','[data-ops-tab="progress-admin"]','#retry-progress','#show-progress-plan','#advance-progress','#approve-live-buffer'].includes(snap.sel))return;const f=app.querySelector(snap.sel);if(f&&!f.disabled)f.focus({preventScroll:true});}
 // 取得の保留：非表示・ダイアログ表示中・送信中・編集中。間隔は参加者10秒以上・管理者5秒以上。
 function pgBusy(c){return document.hidden||!!document.querySelector('#dialog')?.open||c.editing||overviewScope!==null||overviewSave.busy||createBusyNow()||commentBusyNow()||!!commentDelete?.busy||!!selfRelease?.busy||!!en?.busy||!!rqModal?.busy||!!scModal?.busy||!!mnModal?.busy||!!cnModal?.busy||!!c.rec?.busy||!!c.apr?.busy||!!peModal?.busy;}
 const pgEvery=c=>c.manage||c.data?.view==='manager'?5000:10000;
 function pgMount(v,options,editing,snap){
  const near=Math.abs(pgDay(Date.parse(v.scheduledDate))-pgDay(Date.now()))<=1;
  if(!near){pgReset();return;}
  const key=options.userId+'|'+v.id;
  if(!pg||pg.key!==key){pgReset();pg={key,eventId:v.id,options,manage:v.canManage,scheduledDate:Date.parse(v.scheduledDate),data:null,error:false,loading:false,at:0,active:false,gone:false,controller:null,offset:0,tab:null,tab2:null,pane:null,editing:false,persp:'participant',planOpen:false,auditOpen:false,rec:{busy:false,req:null,unknown:false,msg:'',err:false},apr:{busy:false,req:null,unknown:false,msg:'',err:false},reload:false};}
  const c=pg;c.options=options;c.manage=v.canManage;c.scheduledDate=Date.parse(v.scheduledDate);c.editing=!!editing;c.rows=Array.isArray(v.timetable?.rows)?v.timetable.rows:[];
  if(c.gone)return;
  pgSync(c);pgRefocus(options.app,snap);
  if(!c.loading&&!pgBusy(c)&&Date.now()-c.at>=pgEvery(c))pgLoad();}
 async function pgLoad(){
  const c=pg;if(!c||c.loading||c.gone)return;c.loading=true;c.controller=new AbortController();
  const r=await pgRead(c.eventId,c.controller.signal);if(pg!==c)return;c.loading=false;c.at=Date.now();
  if(r.status===401){const o=c.options;pgReset();o.unauthorized?.();return;}
  if(r.status===403||r.status===404){c.gone=true;c.data=null;c.error=false;pgDrop(c);return;}
  if(r.status===200){c.data=r.data;c.offset=r.offset;c.error=false;}else c.error=true;
  pgSync(c);
  if(c.reload&&pg===c&&!c.gone){c.reload=false;pgLoad();}}
 function pgDrop(c){const was=c.active,app=c.options.app;c.active=false;c.tab?.remove();c.tab2?.remove();c.pane?.remove();c.tab=null;c.tab2=null;c.pane=null;c.persp='participant';if(was){const m=app.querySelector('[data-event-tab="main"]');m?.click();m?.focus();}}
 function pgSync(c){
  if(pg!==c)return;
  if(!pgShown(c)){if(c.tab)pgDrop(c);return;}
  if(!c.tab||!c.tab.isConnected){if(!pgBuild(c))return;}
  pgAdminTab(c);pgPaint(c);}
 function pgBuild(c){
  const app=c.options.app,nav=app.querySelector('.event-tabs'),layout=app.querySelector('.event-layout');
  if(!nav||!layout||location.hash.split('?')[0]!=='#/events/'+encodeURIComponent(c.eventId))return false;
  const prefix='event-'+encodeURIComponent(c.eventId),el=rqEl;
  const tab=el('button',{type:'button',role:'tab','data-ops-tab':'progress',id:prefix+'-progress-tab','aria-controls':prefix+'-progress-panel','aria-selected':'false'},'進行状況');tab.tabIndex=-1;
  const pane=el('section',{class:'panel operations-pane','data-ops-pane':'progress',id:prefix+'-progress-panel',role:'tabpanel','aria-labelledby':tab.id,'aria-hidden':'true'});pane.hidden=true;
  nav.insertBefore(tab,nav.querySelector('[data-ops-tab="messages"]'));layout.after(pane);c.tab=tab;c.pane=pane;
  for(const b of app.querySelectorAll('[data-event-tab]'))b.addEventListener('click',()=>{if(pg===c&&c.active)pgShow(c,false);});
  tab.onclick=()=>{c.persp='participant';pgShow(c,true);pgPaint(c);if(!c.loading&&!pgBusy(c)&&(c.error||!c.data||Date.now()-c.at>=pgEvery(c)))pgLoad();};
  opsKeys(app);if(c.active)pgShow(c,true);return true;}
 function pgShow(c,on){
  if(!c.tab)return;const t=c.persp==='manager'&&c.tab2?c.tab2:c.tab;if(on)opsDeactivate(c.options.app,t);
  c.active=on;for(const b of [c.tab,c.tab2]){if(!b)continue;const me=on&&b===t;b.classList.toggle('active',me);b.setAttribute('aria-selected',String(me));b.tabIndex=me?0:-1;}
  c.pane.hidden=!on;c.pane.setAttribute('aria-hidden',String(!on));if(on)c.pane.setAttribute('aria-labelledby',t.id);}
 // 管理者（応答が view:"manager"）だけに、参加者向けのタブの後ろへ「当日進行（管理）」を足す。管理者でなくなったときは外し、参加者向けへ戻す。
 function pgAdminTab(c){
  const want=c.data?.view==='manager'&&!!c.tab&&c.tab.isConnected;
  if(!want){if(c.tab2){const was=c.active&&c.persp==='manager';c.tab2.remove();c.tab2=null;c.persp='participant';if(was)pgShow(c,true);}return;}
  if(c.tab2?.isConnected)return;
  const prefix='event-'+encodeURIComponent(c.eventId),tab=rqEl('button',{type:'button',role:'tab','data-ops-tab':'progress-admin',id:prefix+'-progress-admin-tab','aria-controls':prefix+'-progress-panel','aria-selected':'false'},'進行管理');tab.tabIndex=-1;
  c.tab.after(tab);c.tab2=tab;
  tab.onclick=()=>{c.persp='manager';pgShow(c,true);pgPaint(c);if(!c.loading&&!pgBusy(c)&&(c.error||!c.data||Date.now()-c.at>=pgEvery(c)))pgLoad();};
  opsKeys(c.options.app);if(c.active)pgShow(c,true);}
 // 文言は固定mock（progress-audience.js／time-comparison.js）と同じ規則。残りは serverNow に補正した現在時刻との差。
 function pgCountdown(ms){if(ms===0)return '切替予定時刻です';if(ms>0)return ms<60000?'あと'+Math.ceil(ms/1000)+'秒':'あと'+Math.ceil(ms/60000)+'分';const s=Math.ceil(-ms/1000);return (s<60?s+'秒':Math.floor(s/60)+'分'+String(s%60).padStart(2,'0')+'秒')+'遅れ中';}
 const pgRemain=c=>c.data.current.target-(Date.now()+c.offset);
 function pgTime(ms,c){const d=new Date(ms),day=x=>x.toLocaleDateString('ja-JP',PG_ZONE),same=day(d)===day(new Date(c.scheduledDate));return (same?'':day(d)+' ')+d.toLocaleTimeString('ja-JP',{...PG_ZONE,hour:'2-digit',minute:'2-digit',second:'2-digit'});}
 const PG_BADGE={waiting:'開始待ち',prep:'準備中',performing:'演奏中',running:'進行中'};
 function pgLabel(cur,next){if(cur.phase==='waiting')return cur.targetKind==='PrepStart'?'準備開始':cur.kind==='song'?'演奏開始':'進行開始';if(cur.phase==='prep')return '演奏開始';return next?(next.kind==='song'?'次パートの準備開始':'次パートの進行開始'):'イベント終了';}
 function pgPaint(c){pgPaintBody(c);mnPlace();}
 function pgPaintBody(c){
  if(pg!==c||!c.pane||!c.pane.isConnected)return;
  const el=rqEl,pane=c.pane,{esc}=c.options,d=c.data;pane.replaceChildren();
  const retry=(text,role)=>{const p=el('p',{role},text),b=el('button',{type:'button',id:'retry-progress'},'再読み込み');b.onclick=()=>{if(pg===c&&!c.loading)pgLoad();};return[p,b];};
  if(!d){pane.append(el('h2',{},'イベントの進行'),...retry('進行を読み込めませんでした。空や終了とは限りません。通信状態を確認して、もう一度お試しください。','alert'));return;}
  if(d.view==='manager'&&c.persp==='manager'){pgPaintAdmin(c);if(c.error)pane.append(...retry('最新の進行に更新できませんでした。表示は最後に取得できた内容です。オンスケや終了とは限りません。','status'));return;}
  const cur=d.current,next=d.next;
  const label=cur?PG_BADGE[cur.phase]:d.started?'終了':'開始待ち',head=cur?cur.title:d.started?'イベントが終了しました':'進行するタイムパートがありません';
  let html='<section class="participant-progress"><h2>イベントの進行</h2>'+pgHealthHtml(d,esc);
  html+='<div class="participant-current"><span class="badge current-phase">'+esc(label)+'</span><h3>'+esc(head)+'</h3>';
  if(cur){const ms=pgRemain(c);html+='<p class="phase-deadline">'+esc(pgLabel(cur,next))+'予定：<time datetime="'+esc(cur.targetText)+'">'+esc(pgTime(cur.target,c))+'</time></p><p class="phase-countdown'+(ms<0?' overdue':'')+'" role="timer" aria-live="off">'+esc(pgCountdown(ms))+'</p><small class="tiny muted">状態は管理者の記録で切り替わります。予定時刻だけでは自動で切り替えません。</small>';}
  html+='</div>';
  if(cur&&next){const row=(t,ms)=>'<div><dt>'+t+'</dt><dd>'+esc(pgTime(ms,c))+'</dd></div>';
   html+='<div class="participant-next"><span>次のタイムパート</span><strong>'+esc(next.title)+'</strong><dl class="next-part-times">'+(next.kind==='song'?row('準備開始予定',next.prepStart)+row('演奏開始予定',next.start)+row('演奏終了予定',next.end):row('開始予定',next.start)+row('終了予定',next.end))+'</dl><small class="tiny muted">当日見積を反映した予定時刻</small></div>';}
  // 自分の曲のうち、まだ終わっていないもの（現在の行、またはその後の行）の先頭。
  const mine=cur?d.mine.find(m=>m.partId===cur.partId||m.start>cur.target):null;
  if(mine)html+='<div class="participant-mine"><strong>あなたの登録曲：'+esc(mine.title)+'</strong><p>準備開始の見込み '+esc(pgTime(mine.prepStart,c))+'</p></div>';
  // 当日のタイムテーブル（予定。当日見積は反映しない）。通知の受け取り設定（あなたへの通知）は、この表の直下に置く。
  {const rows=(c.rows||[]).map(r=>{const t=x=>x?esc(pgTime(new Date(x).getTime(),c)):'—';return '<tr'+(cur&&r.songId&&cur.partId===r.songId?' class="current-row"':'')+'><th scope="row">'+(r.kind==='Opening'?'開場・受付開始':'<span aria-hidden="true">'+esc(r.icon||'')+'</span> '+esc(r.title))+(r.artist?'<small class="muted"> '+esc(r.artist)+'</small>':'')+'</th><td class="time">'+t(r.prepStart)+'</td><td class="time">'+t(r.start)+'</td><td class="time">'+t(r.end)+'</td></tr>';}).join('');
   html+='<section class="progress-day-timetable" id="progress-day-timetable"><h3>当日のタイムテーブル</h3>'+(rows?'<div class="table-wrap"><table class="board"><thead><tr><th scope="col">パート</th><th scope="col">準備開始</th><th scope="col">開始</th><th scope="col">終了</th></tr></thead><tbody>'+rows+'</tbody></table></div>':'<p class="muted">タイムパートはまだありません。</p>')+'<div id="progress-notify-host"></div></section>';}
  html+='<p class="tiny muted">時間は見込みです。準備の案内と当日の運営指示を確認してください。</p></section>';
  pane.innerHTML=html;pane.classList.remove('show-plan');
  if(c.error)pane.append(...retry('最新の進行に更新できませんでした。表示は最後に取得できた内容です。オンスケや終了とは限りません。','status'));}
 // 遅れ表示：1分以内＝順調、5分未満＝やや遅延、5分以上＝遅延（先行は順調）。
 function pgHealthLevel(ms){return ms<=60000?'ok':ms<300000?'slight':'late';}
 function pgHealthHtml(d,esc){
  const delta=d.deltaMs,lv=pgHealthLevel(delta),name={ok:'順調',slight:'やや遅延',late:'遅延'}[lv],health=name+(lv==='ok'?'':'（'+Math.ceil(delta/60000)+'分遅れ）');
  return '<div class="schedule-health '+(lv==='ok'?'on-time':'behind')+' level-'+lv+'" role="status"><strong>'+esc(health)+'</strong><small>順調＝1分以内、やや遅延＝5分未満、遅延＝5分以上。現在の進行を元の予定と比較。未実施の短縮案による将来の回復は含めません。</small></div>';}
 // ---- 管理者表示（PR⑦：読取専用）。mock の progress-refinement.js／time-comparison.js／progress-emphasis.js／live-buffer-proposal.js の骨格・文言。「時刻を記録」はPR⑧で接続済み（次の節）。当日見積・短縮案の承認は無効のまま（PR⑨⑩で接続）。 ----
 const PG_STATUS={waiting:'未開始',prep:'準備中',performing:'進行中',running:'進行中',done:'完了'};
 const pgPointLabel=(kind,point)=>point==='PrepStart'?'準備開始':point==='Start'?(kind==='song'?'演奏開始':'進行開始'):(kind==='song'?'演奏終了':'終了');
 const pgSeverity=ms=>ms<=0?'none':ms<60000?'low':ms<300000?'medium':'high';
 const pgDelayText=ms=>{if(ms<=0)return '';const t=Math.ceil(ms/1000);return (t<60?t+'秒':Math.floor(t/60)+'分'+String(t%60).padStart(2,'0')+'秒')+'遅れ';};
 // 現在の行の次の記録点だけ、予定を過ぎた分（端末時計＋補正）も遅れに数える。実績は作らない。
 function pgDelays(c){
  const a=c.data.admin,now=Date.now()+c.offset,cur=a.rows.find(r=>r.status!=='done'),stage=cur&&a.nextAction?.partId===cur.partId?a.nextAction.point:null;let late=false;
  const groups=c.pane.querySelectorAll('[data-comparison-part]');
  a.rows.forEach((r,i)=>{const g=groups[i];if(!g)return;g.classList.toggle('current-part-emphasis',r===cur);const trs=g.querySelectorAll('tr');
   r.points.forEach((p,j)=>{const tr=trs[j];if(!tr)return;let delta=p.latest-p.original;if(r===cur&&p.point===stage&&p.actual===null&&now>p.latest)delta=Math.max(delta,now-p.original);
    tr.dataset.delayLevel=pgSeverity(delta);const tag=tr.querySelector('.record-delay');if(tag){tag.textContent=pgDelayText(delta);tag.hidden=delta<=0;}if(r===cur&&p.point===stage&&delta>0)late=true;});});
  const alert=c.pane.querySelector('.current-part-alert');if(alert){alert.hidden=!late;alert.textContent=late?'⚠ 現在のパートに遅延があります。色の濃さと各記録点の遅延時間を確認してください。':'';}
  const clock=c.pane.querySelector('.live-now');if(clock){const t=pgTime(now,c);if(clock.textContent!==t)clock.textContent=t;}}
 function pgPaintAdmin(c){
  const pane=c.pane,{esc}=c.options,d=c.data,a=d.admin,rows=a.rows,done=rows.filter(r=>r.status==='done').length,act=a.nextAction?rows.find(r=>r.partId===a.nextAction.partId):null;
  const dur=n=>duration(n,'colon'),t=ms=>esc(pgTime(ms,c)),estOff=pgEstOff(c);
  let h=pgHealthHtml(d,esc);
  h+='<div class="live-record-bar"><div><p class="tiny muted"><span class="live-now">'+t(Date.now()+c.offset)+'</span> ／ '+done+' / '+rows.length+' 完了</p><h2>'+esc(act?act.title:rows.length?'イベント完了':'タイムパートなし')+'</h2><p id="next-record">次の記録：'+esc(a.nextAction?a.nextAction.label:rows.length?'全パートの終了を記録済み':'記録するパートがありません')+'</p></div><div>'+pgRecHtml(c,esc)+'</div></div>';
  const q=a.proposal,target=q.target===null?'未設定':new Date(q.target).toLocaleString('ja-JP',{timeZone:'Asia/Tokyo',hour12:false});
  h+='<section class="live-buffer-proposal"><h3>巻き・バッファ短縮の最新提案</h3><p class="tiny muted">実績・当日見積・短縮可否の変更に合わせて更新。承認するまで反映しません。</p><div class="buffer-proposal-summary"><span>終了目標 <strong>'+esc(target)+'</strong></span><span>遅れ <strong>'+dur(q.delaySeconds)+'</strong></span><span>吸収可能 <strong>'+dur(q.absorbedSeconds)+'</strong></span><span>残る遅れ <strong>'+dur(q.remainingSeconds)+'</strong></span></div>';
  h+=q.cuts.length?'<div class="table-wrap"><table class="live-buffer-table"><thead><tr><th>対象パート</th><th>対象時間</th><th>現在の見積</th><th>短縮後</th><th>短縮量</th></tr></thead><tbody>'+q.cuts.map(x=>'<tr><th>'+esc(x.title)+'</th><td>'+(x.field==='prep'?'準備':'進行')+'</td><td>'+dur(x.beforeSeconds)+'</td><td><strong>'+dur(x.afterSeconds)+'</strong></td><td>'+dur(x.beforeSeconds-x.afterSeconds)+'</td></tr>').join('')+'</tbody></table></div>':'<p class="buffer-proposal-empty">'+(q.delaySeconds?'短縮できる未開始の許可枠がありません。':'現在は短縮が必要な遅れがありません。')+'</p>';
  h+=(q.remainingSeconds?'<p class="notice tiny">この案を承認しても遅れが残ります。保護された時間や開始済みパートは削りません。</p>':'')+''+pgAprHtml(c,esc)+'<p class="tiny muted">当日の見積だけに反映します。実績・元の予定・演奏時間は変更しません。</p></section>';
  h+='<button type="button" id="show-progress-plan" class="compact" aria-expanded="false" aria-controls="progress-planning">予実・時間管理を表示</button><div class="progress-planning" id="progress-planning"><div class="toolbar"><h3>当日タイムテーブル</h3></div><p class="tiny muted">各行は1つの記録点です。当初計画は事前の予定、最新計画は実績と当日見積を反映した時刻、実績は管理者が記録した時刻です。記録ボタンは上部の1つを使用します。当日見積は各パートのボタンから変更します。</p><div class="table-wrap"><p class="current-part-alert notice" role="status" hidden></p><table class="progress-board time-comparison"><caption>記録点ごとに計画と実績を比較。最新計画は当日の見積を反映します。</caption><thead><tr><th scope="col">タイムパート</th><th scope="col">記録点</th><th scope="col">当初計画</th><th scope="col">最新計画</th><th scope="col">実績</th></tr></thead>';
  for(const r of rows){const song=r.kind==='song';
   h+='<tbody data-comparison-part="'+esc(r.partId)+'" class="'+(r.status==='done'?'completed-part':r.status==='waiting'?'':'active-part')+'">'+r.points.map((p,i)=>'<tr>'+(i?'':'<th scope="rowgroup" rowspan="'+r.points.length+'" class="comparison-part"><strong title="'+esc(r.title)+'">'+esc(r.title)+'</strong>'+(song?'<small>'+esc(r.artist)+'</small>':'')+'<small>'+(song?'準備 '+dur(r.prepSeconds)+' ／ 演奏 '+dur(r.lengthSeconds):'所要 '+dur(r.lengthSeconds))+'</small><div class="comparison-controls"><span class="badge">'+PG_STATUS[r.status]+'</span>'+(r.estimable?'<button type="button" data-progress-estimate="'+esc(r.partId)+'"'+(estOff?' disabled title="'+esc(estOff)+'"':'')+'>当日見積</button>':'')+'</div></th>')+'<th scope="row">'+pgPointLabel(r.kind,p.point)+'</th><td class="time initial-plan">'+t(p.original)+'</td><td class="time'+(p.latest!==p.original?' revised-plan':'')+'">'+t(p.latest)+'<small class="record-delay" hidden></small></td><td class="time actual-time">'+(p.actual===null?'未記録':t(p.actual))+'</td></tr>').join('')+'</tbody>';}
  h+='</table></div><div class="progress-audit-note"><h4>進行操作の監査</h4><p class="tiny muted">監査ログはイベント詳細の「監査」で確認できます。</p></div></div>';
  pane.innerHTML=h;
  pane.classList.toggle('show-plan',c.planOpen);
  const btn=pane.querySelector('#show-progress-plan');btn.setAttribute('aria-expanded',String(c.planOpen));btn.onclick=()=>{c.planOpen=!c.planOpen;pane.classList.toggle('show-plan',c.planOpen);btn.setAttribute('aria-expanded',String(c.planOpen));};
  const rb=pane.querySelector('#advance-progress');if(rb)rb.onclick=()=>pgRecord(c);
  const ab=pane.querySelector('#approve-live-buffer');if(ab)ab.onclick=()=>pgApprove(c);
  pgEstBind(c);
    pgDelays(c);}
 // ---- 実績の記録（WP20 PR⑧）。「時刻を記録」から POST /api/ui/events/{id}/progress/records へ接続する。 ----
 // 送るのは operationId・expectedVersion（表示中のGETの version）・partId・point（表示中の nextAction）だけ。時刻は送らない（サーバー時刻）。
 // 送信中は再送・再取得をしない（二重クリックでもPOSTは1回）。結果不明（通信失敗・5xx・形式違いの200）は「結果を確認する」で、同じ operationId・同じ内容を明示的に再送する（自動再送しない。サーバーが冪等に扱う）。
 // 成功は応答の検証後にだけ表示する。画面の記録は応答の marks で更新せず、GETを取り直して表示する。operationId・partId・時刻はこのクロージャのメモリだけに置き、DOM属性・URL・storage・consoleへ出さない。
 function pgRecBlocked(c){
  if(c.apr?.busy)return '短縮案を承認しています。';
  if(c.editing||overviewScope!==null)return '編集中は記録できません。';
  if(document.querySelector('#dialog')?.open||overviewSave.busy||createBusyNow()||commentBusyNow()||commentDelete||en?.busy||rqModal||scModal||mnModal||cnModal)return '他の操作を完了してから記録してください。';
  return '';}
 // 記録バーのボタンと注記。理由の文言は無効のときの説明（成功や失敗の結果は c.rec.msg）。
 function pgRecView(c){
  const a=c.data.admin,r=c.rec,blocked=pgRecBlocked(c);let reason='',off=false;
  if(r.busy){off=true;reason='記録しています。';}
  else if(blocked){off=true;reason=blocked;}
  else if(!r.unknown&&!a.nextAction){off=true;reason=a.rows.length?'全パートの終了を記録済みです。':'記録するパートがありません。';}
  else if(!r.unknown&&!a.canRecord){off=true;reason='開催日の操作期間外のため記録できません。';}
  return{off,label:r.unknown&&!r.busy?'結果を確認する':'時刻を記録',note:[r.msg,reason].filter(Boolean).join(' '),alert:r.err&&!!r.msg};}
 function pgRecHtml(c,esc){const v=pgRecView(c);return '<button type="button" id="advance-progress" class="primary"'+(v.off?' disabled':'')+' aria-describedby="record-status">'+esc(v.label)+'</button> <small id="record-status" class="tiny muted" role="'+(v.alert?'alert':'status')+'">'+esc(v.note)+'</small>';}
 const PG_REC_FAIL={
  400:'入力を受け付けられませんでした。時刻は記録していません。',
  403:'この操作を行う権限がありません。ログインし直してください。時刻は記録していません。',
  404:'このイベントを操作できなくなりました。時刻は記録していません。',
  422:'進行の計画を計算できないため記録できません。タイムテーブルを確認してください。時刻は記録していません。',
  429:'操作が多すぎます。しばらく待ってから（1分ほど後に）もう一度お試しください。時刻は記録していません。'};
 const PG_REC_409={
  versionChanged:'他の操作で記録が進みました。最新の状態を表示します。時刻は記録していません。',
  stateChanged:'他の操作で記録が進みました。最新の状態を表示します。時刻は記録していません。',
  timeReversed:'サーバー時刻が既存の記録より前です。時刻を確認してください。時刻は記録していません。',
  notEventDay:'開催日の操作期間外です。時刻は記録していません。',
  operationId:'操作番号が重複しました。時刻は記録していません。もう一度お試しください。'};
 function pgRecParse(b,q){
  if(!ckKeys(b,'marks,operationId,replayed,version')||b.operationId!==q.op||typeof b.replayed!=='boolean'||!Number.isSafeInteger(b.version)||b.version<1||!Array.isArray(b.marks)||b.marks.length<1||b.marks.length>2)return null;
  const out=[];
  for(const m of b.marks){const row=ckKeys(m,'at,partId,point')?q.rows[m.partId]:null;if(!row||!ckTime(m.at)||!PG_POINTS.includes(m.point)||(m.point==='PrepStart'&&row.kind!=='song'))return null;out.push({title:row.title,kind:row.kind,point:m.point,partId:m.partId,at:Date.parse(m.at)});}
  return out.some(m=>m.partId===q.partId&&m.point===q.point)?out:null;}
 async function pgRecord(c){
  if(pg!==c||c.rec.busy||c.persp!=='manager'||c.data?.view!=='manager'||pgRecBlocked(c))return;
  const r=c.rec,a=c.data.admin;
  if(!r.req){
   const n=a.nextAction;if(!n||!a.canRecord)return;
   const op=crypto.randomUUID(),rows={};for(const x of a.rows)rows[x.partId]={kind:x.kind,title:x.title};
   r.req={op,partId:n.partId,point:n.point,rows,body:JSON.stringify({operationId:op,expectedVersion:c.data.version,partId:n.partId,point:n.point})};}
  const q=r.req;r.msg='';r.err=false;r.busy=true;pgPaint(c);
  let res;try{res=await overviewSend(c.eventId,q.body,'progress/records',{});}catch{res={status:0};}
  if(pg!==c)return;
  r.busy=false;const b=res.body,again=()=>{c.at=0;if(c.loading)c.reload=true;else pgLoad();};
  const keep=document.activeElement===document.body||document.activeElement?.id==='advance-progress';
  const done=()=>{pgPaint(c);if(keep)c.pane?.querySelector('#advance-progress:not([disabled])')?.focus({preventScroll:true});};
  if(res.status===200){
   const marks=pgRecParse(b,q);
   if(marks){r.req=null;r.unknown=false;r.msg='';r.err=false;toast('時刻を記録しました（'+marks.map(m=>m.title+' '+pgPointLabel(m.kind,m.point)).join('、')+' '+pgTime(marks[0].at,c)+'）');again();done();return;}}
  else if(res.status===401){r.req=null;r.unknown=false;c.options.unauthorized?.();return;}
  else if(res.status===409&&b&&typeof b.code==='string'&&typeof b.error==='string'){
   r.req=null;r.unknown=false;r.err=true;r.msg=PG_REC_409[b.code]||'時刻は記録していません。最新の状態を表示します。';again();done();return;}
  else if(PG_REC_FAIL[res.status]){r.req=null;r.unknown=false;r.err=true;r.msg=PG_REC_FAIL[res.status];if(res.status===404||res.status===422)again();done();return;}
  // 結果不明（通信失敗・5xx・形式違いの200・想定外の応答）。同じ操作番号・同じ内容で、利用者が明示したときだけ再送する。
  r.unknown=true;r.err=true;r.msg=(res.status===500?'サーバーでエラーが発生しました。':res.status===0?'通信できませんでした。':'サーバーの応答を確認できませんでした。')+'時刻が記録されたかどうかを確認できません。「結果を確認する」を押すと同じ操作番号で再送します（二重には記録されません）。';again();done();}
 // カウントダウンは1秒ごとに文言だけを更新する（取得はしない。非表示の間は止める）。
 setInterval(()=>{const c=pg;if(!c||!c.active||document.hidden||!c.data||!c.pane?.isConnected)return;if(c.data.view==='manager'&&c.persp==='manager'){pgDelays(c);return;}if(!c.data.current)return;const n=c.pane.querySelector('.phase-countdown');if(!n)return;const ms=pgRemain(c),t=pgCountdown(ms);if(n.textContent!==t)n.textContent=t;n.classList.toggle('overdue',ms<0);},1000);
 window.addEventListener('pagehide',()=>pgReset());
 window.addEventListener('hashchange',()=>{if(pg&&location.hash.split('?')[0]!=='#/events/'+encodeURIComponent(pg.eventId))pgReset();});
 // ---- 当日見積・短縮可否（WP20 PR⑨）。管理者表示の各行の「当日見積」から POST /api/ui/events/{id}/progress/estimates へ接続する。 ----
 // 入口は応答の行の estimable が true の行だけ。曲は準備（空欄＝既定を使う＝null／0:00＝準備なし／m:ss）と短縮可否（準備を短縮可＋最短準備）、進行は所要時間と短縮可否（所要時間を短縮可＋最短時間）。
 // 曲の演奏時間は表示だけ（readonly）で送らない（durationSeconds は null）。進行の準備は持たない（prepSeconds は null）。allow:true なら最短は見積以下（送る前に確かめる。サーバーも400で拒否する）。
 // 送るのは operationId・expectedVersion（表示中のGETの version）・partId・prepSeconds・durationSeconds・shorten の6項目だけ。時刻は送らない。
 // operationId は保存操作ごとに作り、結果不明（通信失敗・5xx・形式違いの200）のときだけ、利用者が明示して同じ内容・同じ operationId で再送する（自動再送しない。サーバーが冪等に扱う）。
 // 成功は応答の検証後にだけ表示し、画面の見積は応答で更新せずGETを取り直す。送信中は二重送信・閉じる・自動再取得をしない。入力値・operationId・partIdは端末ストレージ・URL・console・DOM属性へ残さない。
 let peModal=null;
 const PE_MSG={
  prep:'準備時間は m:ss または h:mm:ss の形式で、0秒以上24時間以内で入力するか、空欄（計画のまま）にしてください。0:00は準備なしです。',
  duration:'所要時間は m:ss または h:mm:ss の形式で、0秒以上24時間以内で入力してください。',
  min:'最短時間は m:ss または h:mm:ss の形式で、0秒以上24時間以内で入力してください。',
  over:'最短時間は見積の時間以下にしてください。'};
 const PE_STALE={
  versionChanged:'他の操作で進行の状態が更新されました。見積は保存していません。最新の状態を表示します。閉じてから開き直してください。',
  partChanged:'この行は当初計画にありません（タイムテーブルが変わった可能性があります）。見積は保存していません。最新の状態を表示します。',
  partLocked:'開場・終了済みの行・演奏開始済みの曲の見積は変更できません。見積は保存していません。最新の状態を表示します。',
  notEventDay:'開催日の操作期間外です。見積は保存していません。'};
 const PE_BAD={prepSeconds:'prep',durationSeconds:'duration',minSeconds:'min'};
 const PE_FAIL={
  403:'この操作を行う権限がありません。ログインし直してください。見積は保存していません。',
  429:'操作が多すぎます。しばらく待ってから（1分ほど後に）もう一度お試しください。見積は保存していません。'};
 function pgEstOff(c){if(c.rec.busy)return '記録しています。';if(c.editing||overviewScope!==null)return '編集中は当日見積を変更できません。';return pgRecBlocked(c)?'他の操作を完了してから変更してください。':'';}
 function pgEstBind(c){const pane=c.pane;if(!pane)return;for(const b of pane.querySelectorAll('[data-progress-estimate]'))b.onclick=()=>{if(!b.disabled)pgEstOpen(c,b.dataset.progressEstimate);};}
 function pgEstOpen(c,partId){
  const d=document.querySelector('#dialog');
  if(pg!==c||peModal||!d||d.open||c.persp!=='manager'||c.data?.view!=='manager'||pgEstOff(c))return;
  const row=c.data.admin.rows.find(r=>r.partId===partId);if(!row||!row.estimable)return;
  const song=row.kind==='song',sh=row.shorten,base=song?row.prepSeconds:row.lengthSeconds;
  c.options.notice('当日見積・短縮可否','');
  d.dataset.progressEstimate='1';
  const m=peModal={ctx:c,partId,song,title:row.title,length:row.lengthSeconds,defaultPrep:song&&row.prepInput===null?row.prepSeconds:null,
   f:{prep:song&&row.prepInput!==null?duration(row.prepInput,'colon'):'',duration:duration(row.lengthSeconds,'colon'),allow:!!sh&&sh.allow,min:duration(sh&&sh.allow?sh.minSeconds:base,'colon')},
   errs:{},req:null,busy:false,unknown:false,stale:false,error:'',focus:song?'prep':'duration'};
  pgEstFill(m);}
 function pgEstKeep(m){
  const q=s=>document.querySelector('#dialog-body '+s);
  if(m.stale||m.unknown||m.busy)return;
  const pr=q('[name=Prep]'),du=q('[name=Duration]'),al=q('[name=Shorten]'),mi=q('[name=Min]');
  if(pr)m.f.prep=pr.value;if(du&&!du.readOnly)m.f.duration=du.value;if(al)m.f.allow=al.checked;if(mi)m.f.min=mi.value;}
 function pgEstFill(m){
  const d=document.querySelector('#dialog');if(peModal!==m||!d?.open)return;
  const body=document.querySelector('#dialog-body'),submit=document.querySelector('#modal-submit'),cancel=document.querySelector('#cancel'),el=rqEl,nodes=[];
  const lock=m.busy||m.unknown||m.stale;
  document.querySelector('#modal-error').textContent=m.error;
  cancel.onclick=()=>{if(!m.busy)d.close();};
  document.querySelector('#dialog-title').textContent='当日見積・短縮可否';
  nodes.push(el('p',{},m.title+'。元の予定を残して当日の見積を変更します。'));
  const field=(key,label,input)=>{
   const l=el('label'),e=el('small',{class:'error tiny',id:'pe-err-'+key,role:'alert'},m.errs[key]||'');e.hidden=!m.errs[key];
   input.setAttribute('aria-describedby',e.id);if(m.errs[key])input.setAttribute('aria-invalid','true');if(lock)input.disabled=true;
   l.append(label,input);return[l,e];};
  const text=(name,value,extra)=>{const i=el('input',{name,type:'text',autocomplete:'off',...extra});i.value=value;return i;};
  if(m.song){
   nodes.push(...field('prep','準備時間',text('Prep',m.f.prep,{placeholder:m.defaultPrep!==null?duration(m.defaultPrep,'colon'):'計画のまま',inputmode:'numeric'})));
   nodes.push(el('p',{class:'tiny muted'},'空欄は計画のままです（準備時間の見積は付けません）。0:00は準備なしです。入力は m:ss（例 1:30）。'));
   const ro=text('Duration',duration(m.length,'colon'),{readonly:'','aria-readonly':'true'});
   nodes.push(...field('duration','所要時間（演奏時間）',ro));}
  else nodes.push(...field('duration','所要時間',text('Duration',m.f.duration,{inputmode:'numeric','aria-required':'true'})));
  const set=el('fieldset',{class:'buffer-policy'});set.append(el('legend',{},'当日の短縮可否・最短時間'));
  const lc=el('label',{class:'inline'}),cb=el('input',{name:'Shorten',type:'checkbox'});cb.checked=m.f.allow;if(lock)cb.disabled=true;
  lc.append(cb,m.song?'準備を短縮可':'所要時間を短縮可');set.append(lc);
  const mn=text('Min',m.f.min,{inputmode:'numeric'});
  const[ml,me]=field('min',m.song?'最短準備時間':'最短時間',mn);mn.disabled=lock||!m.f.allow;set.append(ml,me);
  cb.onchange=()=>{mn.disabled=!cb.checked||lock;if(!cb.checked){m.errs.min='';me.hidden=true;me.textContent='';}};
  if(m.song)set.append(el('p',{class:'tiny performance-protected'},'演奏時間は短縮不可（時間を確保）'));
  set.append(el('p',{class:'tiny muted'},'未チェックは時間を確保します。短縮は未開始の枠に限り、提案を管理者が承認した場合だけ反映します。'));
  nodes.push(set);
  if(m.unknown)nodes.push(el('p',{class:'notice',role:'status'},'保存されたかどうかを確認できません。「結果を確認して再送する」を押すと、同じ操作番号・同じ内容で再送します（二重には保存されません）。'));
  submit.textContent=m.stale?'閉じる':m.unknown?'結果を確認して再送する':'当日見積を保存';
  cancel.hidden=m.stale;cancel.textContent='キャンセル';
  body.replaceChildren(...nodes);
  submit.disabled=m.busy;cancel.disabled=m.busy;document.querySelector('#modal-form')?.setAttribute('aria-busy',String(m.busy));
  if(m.focus&&!m.busy){const key=m.focus==='min'?'Min':m.focus==='prep'?'Prep':'Duration',t=body.querySelector('[name='+key+']');m.focus=null;if(t&&!t.disabled&&!t.readOnly)t.focus();}}
 function pgEstSubmit(){
  const m=peModal;if(!m||m.busy)return;
  if(m.stale){document.querySelector('#dialog').close();return;}
  pgEstKeep(m);pgEstSave(m);}
 // 入力を検査して要求を作る（不正なら項目別のエラーを置いて null）。allow:false のとき minSeconds はサーバーが使わない（見積値で保存する）ので、分かる見積値（なければ0）を送る。
 function pgEstBuild(m){
  const f=m.f,errs={};let prep=null,dur=null,min=0,known=null;
  if(m.song){if(f.prep.trim()!==''){prep=ttParse(f.prep);if(prep===null)errs.prep=PE_MSG.prep;}known=prep!==null?prep:m.defaultPrep;}
  else{dur=ttParse(f.duration);if(dur===null)errs.duration=PE_MSG.duration;else known=dur;}
  if(f.allow){min=ttParse(f.min);if(min===null)errs.min=PE_MSG.min;else if(known!==null&&min>known)errs.min=PE_MSG.over;}
  else min=known??0;
  const bad=Object.keys(errs);
  if(bad.length){m.errs=errs;m.error='入力を確認してください。見積は保存していません。';m.focus=bad[0];return null;}
  const op=crypto.randomUUID(),expected=m.ctx.data.version;
  return{op,expected,partId:m.partId,body:JSON.stringify({operationId:op,expectedVersion:expected,partId:m.partId,prepSeconds:m.song?prep:null,durationSeconds:m.song?null:dur,shorten:{allow:f.allow,minSeconds:min}})};}
 function pgEstParse(b,q){return ckKeys(b,'operationId,replayed,version')&&b.operationId===q.op&&typeof b.replayed==='boolean'&&b.version===q.expected+1;}
 async function pgEstSave(m){
  const c=m.ctx;if(pg!==c||peModal!==m||m.busy)return;
  if(!m.req){m.errs={};m.error='';const q=pgEstBuild(m);if(!q){pgEstFill(m);return;}m.req=q;}
  const q=m.req;m.error='';m.errs={};m.busy=true;pgEstFill(m);
  let res;try{res=await overviewSend(c.eventId,q.body,'progress/estimates',{});}catch{res={status:0};}
  if(pg!==c||peModal!==m)return;
  m.busy=false;const b=res.body,again=()=>{c.at=0;if(c.loading)c.reload=true;else pgLoad();};
  if(res.status===200&&pgEstParse(b,q)){pgEstClose();toast('当日見積を保存しました（'+m.title+'）');again();return;}
  if(res.status===401){m.req=null;pgEstClose();c.options.unauthorized?.();return;}
  if(res.status===409&&b&&typeof b.code==='string'&&typeof b.error==='string'){
   m.req=null;
   if(b.code==='operationId'){m.error='操作番号が重複しました。見積は保存していません。もう一度お試しください。';pgEstFill(m);return;}
   m.stale=true;m.error=PE_STALE[b.code]||'見積は保存していません。最新の状態を表示します。';again();pgEstFill(m);return;}
  if(res.status===400&&b&&typeof b.code==='string'){
   m.req=null;const key=PE_BAD[b.code];
   if(key){m.errs[key]=key==='min'?'最短時間が見積の時間を超えている、または形式が正しくありません。':PE_MSG[key];m.focus=key;m.error='入力を確認してください。見積は保存していません。';}
   else m.error=b.code==='range'?'この見積では、以降の予定が日時の範囲を超えるため保存できません。見積は保存していません。':'入力を受け付けられませんでした。見積は保存していません。';
   pgEstFill(m);return;}
  if(res.status===400){m.req=null;m.error='入力を受け付けられませんでした。見積は保存していません。';pgEstFill(m);return;}
  if(PE_FAIL[res.status]){m.req=null;m.error=PE_FAIL[res.status];pgEstFill(m);return;}
  if(res.status===404||res.status===422){m.req=null;m.stale=true;m.error=res.status===404?'このイベントを操作できなくなりました。見積は保存していません。':'進行の計画を計算できないため保存できません。タイムテーブルを確認してください。見積は保存していません。';again();pgEstFill(m);return;}
  // 結果不明（通信失敗・503を含む5xx・形式違いの200・想定外の応答）。同じ操作番号・同じ内容で、利用者が明示したときだけ再送する。
  m.unknown=true;m.error=(res.status===503?'サーバーが一時的に利用できません。':res.status===500?'サーバーでエラーが発生しました。':res.status===0?'通信できませんでした。':'サーバーの応答を確認できませんでした。')+'見積が保存されたかどうかを確認できません。';again();pgEstFill(m);}
 function pgEstClose(){
  const m=peModal;peModal=null;if(!m)return;
  const d=document.querySelector('#dialog'),cancel=document.querySelector('#cancel'),submit=document.querySelector('#modal-submit');
  if(d){delete d.dataset.progressEstimate;if(d.open)d.close();}
  if(cancel){cancel.onclick=null;cancel.disabled=false;cancel.hidden=false;}if(submit)submit.disabled=false;document.querySelector('#modal-form')?.removeAttribute('aria-busy');
  for(const b of document.querySelectorAll('[data-progress-estimate]'))if(b.dataset.progressEstimate===m.partId&&!b.disabled){b.focus({preventScroll:true});break;}}
 // ---- 短縮案の承認（WP20 PR⑩）。管理者表示の「この提案を承認」から POST /api/ui/events/{id}/progress/shortening/approve へ接続する。 ----
 // 送るのは operationId・expectedVersion（表示中のGETの version）・proposalToken（表示中の proposal.token）の3項目だけ。表示と承認の一致のため、画面に出している案のトークンと版をそのまま送る（承認の直前に取り直さない）。
 // 削減量・時刻は送らない（サーバーが再計算し、トークンが一致しなければ409 proposalChanged）。曲の演奏時間は案にも結果にも含まれない（cuts の field は prep／duration だけ）。
 // 送信中は二重送信・自動再取得をしない。結果不明（通信失敗・5xx・形式違いの200）は「結果を確認する」で、同じ operationId・同じ内容を明示的に再送する（自動再送しない。サーバーが冪等に扱う）。
 // 成功は応答の検証後にだけ表示し、画面は応答で更新せずGETを取り直す。承認後も health は当初計画との比較なので変わらない。トークン・operationId はこのクロージャとメモリの投影だけに置き、DOM・URL・storage・consoleへ出さない。
 function pgAprView(c){
  const q=c.data.admin.proposal,r=c.apr,blocked=c.rec.busy?'記録しています。':c.editing||overviewScope!==null?'編集中は承認できません。':pgRecBlocked(c)?'他の操作を完了してから承認してください。':'';let reason='',off=false;
  if(r.busy){off=true;reason='承認しています。';}
  else if(blocked){off=true;reason=blocked;}
  else if(!r.unknown&&!q.cuts.length){off=true;reason='承認できる短縮案がありません。';}
  return{off,label:r.unknown&&!r.busy?'結果を確認する':'この提案を承認',note:[r.msg,reason].filter(Boolean).join(' '),alert:r.err&&!!r.msg};}
 function pgAprHtml(c,esc){const v=pgAprView(c);return '<button type="button" id="approve-live-buffer" class="primary"'+(v.off?' disabled':'')+' aria-describedby="approve-status">'+esc(v.label)+'</button> <small id="approve-status" class="tiny muted" role="'+(v.alert?'alert':'status')+'">'+esc(v.note)+'</small>';}
 const PA_FAIL={
  400:'入力を受け付けられませんでした。承認は反映していません。',
  403:'この操作を行う権限がありません。ログインし直してください。承認は反映していません。',
  404:'このイベントを操作できなくなりました。承認は反映していません。',
  422:'進行の計画を計算できないため承認できません。タイムテーブルを確認してください。承認は反映していません。',
  429:'操作が多すぎます。しばらく待ってから（1分ほど後に）もう一度お試しください。承認は反映していません。'};
 const PA_409={
  proposalChanged:'短縮案が更新されました。承認は反映していません。最新の案を表示します。内容を確認してから、もう一度承認してください。',
  noCuts:'削れる枠がなくなったため承認できません。承認は反映していません。最新の状態を表示します。',
  versionChanged:'他の操作で進行の状態が更新されました。承認は反映していません。最新の案を表示します。',
  notEventDay:'開催日の操作期間外です。承認は反映していません。',
  progressStarted:'当日進行の状態が変わったため承認できません。承認は反映していません。最新の状態を表示します。',
  operationId:'操作番号が重複しました。承認は反映していません。もう一度お試しください。'};
 function pgAprParse(b,q){
  if(!ckKeys(b,'cuts,operationId,remainingSeconds,replayed,version')||b.operationId!==q.op||typeof b.replayed!=='boolean'||b.version!==q.expected+1||!pgSec(b.remainingSeconds)||!Array.isArray(b.cuts)||b.cuts.length!==q.cuts)return false;
  for(const x of b.cuts)if(!ckKeys(x,PG_CUT)||!pgText(x.title,500)||!['prep','duration'].includes(x.field)||!pgSec(x.beforeSeconds)||!pgSec(x.afterSeconds)||x.afterSeconds>=x.beforeSeconds)return false;
  return true;}
 async function pgApprove(c){
  if(pg!==c||c.apr.busy||c.rec.busy||c.persp!=='manager'||c.data?.view!=='manager'||pgRecBlocked(c))return;
  const r=c.apr,a=c.data.admin;
  if(!r.req){
   const q=a.proposal;if(!q.cuts.length)return;
   const op=crypto.randomUUID(),expected=c.data.version;
   r.req={op,expected,cuts:q.cuts.length,body:JSON.stringify({operationId:op,expectedVersion:expected,proposalToken:q.token})};}
  const q=r.req;r.msg='';r.err=false;r.busy=true;pgPaint(c);
  let res;try{res=await overviewSend(c.eventId,q.body,'progress/shortening/approve',{});}catch{res={status:0};}
  if(pg!==c)return;
  r.busy=false;const b=res.body,again=()=>{c.at=0;if(c.loading)c.reload=true;else pgLoad();};
  const keep=document.activeElement===document.body||document.activeElement?.id==='approve-live-buffer';
  const done=()=>{pgPaint(c);if(keep)c.pane?.querySelector('#approve-live-buffer:not([disabled])')?.focus({preventScroll:true});};
  if(res.status===200&&pgAprParse(b,q)){r.req=null;r.unknown=false;r.msg='';r.err=false;toast('表示中の短縮提案を当日見積へ反映しました');again();done();return;}
  if(res.status===401){r.req=null;r.unknown=false;c.options.unauthorized?.();return;}
  if(res.status===409&&b&&typeof b.code==='string'&&typeof b.error==='string'){
   r.req=null;r.unknown=false;r.err=true;r.msg=PA_409[b.code]||'承認は反映していません。最新の状態を表示します。';if(b.code!=='operationId')again();done();return;}
  if(PA_FAIL[res.status]){r.req=null;r.unknown=false;r.err=true;r.msg=PA_FAIL[res.status];if(res.status===404||res.status===422)again();done();return;}
  // 結果不明（通信失敗・503を含む5xx・形式違いの200・想定外の応答）。同じ操作番号・同じ内容で、利用者が明示したときだけ再送する。
  r.unknown=true;r.err=true;r.msg=(res.status===503?'サーバーが一時的に利用できません。':res.status===500?'サーバーでエラーが発生しました。':res.status===0?'通信できませんでした。':'サーバーの応答を確認できませんでした。')+'承認されたかどうかを確認できません。「結果を確認する」を押すと同じ操作番号で再送します（二重には承認されません）。';again();done();}
 // ---- 本人の「自分のチェックインQR」（WP19 PR⑥）。GET／POST /api/ui/events/{id}/checkin-qr へ接続する。 ----
 // 対象は参加者（演奏者または観覧者）の本人だけ。参加していない・APIが404のときは何も出さない。受付状態（未受付／チェックイン済み）は取得できた値だけを表示する。
 // トークン・URL・QR画像のSVGは、モーダルを開いている間だけこのクロージャのメモリへ置く（DOM属性・URL・console・端末ストレージへ残さない。再表示はモーダルを開くたびのGET）。
 // 状態表示のための背景取得（30秒以上たった再描画のときだけ）は url・qrSvg を捨てる。再発行は旧QR・旧リンクを失効させるので、モーダル内で確認してから POST {expectedVersion} を1回だけ送る（二重送信防止）。
 // 結果不明（通信失敗・500・形式違いの200など）は再取得（GET）で実際の版を確かめてから操作を再開できる。同じ内容の再送は無い（再送で版が進むため）。
 const RQ_URL=/^https?:\/\/[^\s#]+\/#\/checkin\?token=[A-Za-z0-9_-]{43}$/,RQ_BASE='displayable,expired,expiresAt,issued,reception,version',RQ_FULL='code,displayable,expired,expiresAt,issued,qrSvg,reception,url,version',RQ_CODE=/^[0-9]{8}$/;
 let rq=null,rqModal=null;
 const rqEl=(tag,props,text)=>{const e=document.createElement(tag);for(const[k,v]of Object.entries(props||{}))e.setAttribute(k,v);if(text!==undefined)e.textContent=text;return e;};
 // サーバーのSVG（固定構造）を再検査してから data URI にする。異常なら画像を出さない（受付リンクの表示は続ける）。
 function rqImage(svg){if(typeof svg!=='string'||svg.length>262144||!svg.startsWith('<svg ')||/<script|<foreignObject|<image|<use|<style|<a[\s>]|\son[a-z]+\s*=|href|javascript:|data:|&#/i.test(svg))return null;return 'data:image/svg+xml;charset=utf-8,'+encodeURIComponent(svg);}
 function rqParse(b){
  if(!b||typeof b!=='object'||Array.isArray(b))return null;const keys=Object.keys(b).sort().join(',');if(keys!==RQ_BASE&&keys!==RQ_FULL)return null;
  if(typeof b.issued!=='boolean'||typeof b.expired!=='boolean'||typeof b.displayable!=='boolean'||!Number.isSafeInteger(b.version)||b.version<0||typeof b.expiresAt!=='string'||!Number.isFinite(Date.parse(b.expiresAt))||!['none','received'].includes(b.reception))return null;
  if(b.displayable!==(keys===RQ_FULL)||!b.issued&&b.version!==0||b.issued&&b.version<1)return null;
  if(b.displayable&&(!b.issued||b.expired||typeof b.url!=='string'||!RQ_URL.test(b.url)||typeof b.qrSvg!=='string'||!(b.code===null||typeof b.code==='string'&&RQ_CODE.test(b.code))))return null;
  return{state:{issued:b.issued,version:b.version,expiresAt:b.expiresAt,expired:b.expired,displayable:b.displayable,reception:b.reception},secret:b.displayable?{url:b.url,qrSvg:b.qrSvg,code:b.code}:null};}
 function rqPostParse(b,expected){return !!b&&typeof b==='object'&&Object.keys(b).sort().join(',')==='code,expiresAt,qrSvg,url,version'&&(b.code===null||typeof b.code==='string'&&RQ_CODE.test(b.code))&&Number.isSafeInteger(b.version)&&b.version>expected&&typeof b.expiresAt==='string'&&Number.isFinite(Date.parse(b.expiresAt))&&typeof b.url==='string'&&RQ_URL.test(b.url)&&typeof b.qrSvg==='string';}
 async function rqRead(id){
  try{const r=await fetch('/api/ui/events/'+encodeURIComponent(id)+'/checkin-qr',{cache:'no-store',credentials:'same-origin'});if(r.status!==200)return{status:r.status};
   const text=await r.text();if(text.length>400000)return{status:0};const p=rqParse(JSON.parse(text));return p?{status:200,...p}:{status:0};
  }catch{return{status:0};}}
 function rqReset(){closeCheckinQr(true);rq=null;document.querySelectorAll('[data-checkin-block]').forEach(n=>n.remove());}
 function rqMount(v,options,editing){
  const key=options.userId+'|'+v.id;
  if(!rq||rq.key!==key){rqReset();rq={key,eventId:v.id,state:null,at:0,loading:false,error:false,hidden:false,options,editing:!!editing};}
  rq.options=options;rq.editing=!!editing;
  if(v.selfState!=='performer'&&v.selfState!=='spectator'){rq.state=null;rq.at=0;rq.error=false;rq.hidden=false;rqPaint();return;}
  rqPaint();if(!rq.loading&&(rq.at===0||Date.now()-rq.at>30000))rqLoad();}
 async function rqLoad(){
  const ctx=rq;if(!ctx||ctx.loading)return;ctx.loading=true;const r=await rqRead(ctx.eventId);if(rq!==ctx)return;ctx.loading=false;ctx.at=Date.now();
  if(r.status===401){const o=ctx.options;rqReset();o.unauthorized?.();return;}
  if(r.status===200){ctx.state=r.state;ctx.img=r.secret?rqImage(r.secret.qrSvg):null;ctx.code=r.secret?.code||null;ctx.hidden=false;ctx.error=false;}else if(r.status===404){ctx.state=null;ctx.img=null;ctx.code=null;ctx.hidden=true;ctx.error=false;}else ctx.error=true;
  rqPaint();}
 // mockと同じ <hr><button id="my-checkin-qr"> と受付状態の <p class="tiny"> を .side の末尾へ置く。取得できていない間・404は何も出さず、取得失敗だけは案内を出す（受付済みとも未受付とも言わない）。
 function rqPaint(){
  const side=rq?.options?.app?.querySelector('#checkin-self');if(!side)return;const focused=document.activeElement?.id==='my-checkin-qr';side.querySelectorAll('[data-checkin-block]').forEach(n=>n.remove());
  const s=rq.state;if(rq.hidden||!s&&!rq.error){ckIdle();return;}
  const nodes=[];
  if(!s)nodes.push(rqEl('p',{class:'tiny',role:'status','data-checkin-block':''},'受付QRの状態を取得できませんでした。自動で再取得します。'));
  else{const b=rqEl('button',{id:'my-checkin-qr','data-checkin-block':''},'自分のチェックインQR');if(rq.editing)b.disabled=true;b.onclick=rqOpen;
   // タブを開くと自分の受付QRが見える（受付で素早く見せるため）。発行前・期限切れ・表示できないときは出さず、ボタンから発行・再発行する。
   if(rq.img&&s.displayable&&!s.expired){const im=rqEl('img',{'data-checkin-block':'',id:'my-checkin-qr-image',alt:'自分の受付用QR（受付担当者に見せてください）',width:'240',height:'240'});im.setAttribute('style','display:block;width:240px;max-width:100%;height:auto;background:#fff');im.src=rq.img;nodes.push(im);if(rq.code)nodes.push(rqEl('p',{'data-checkin-block':'',id:'my-checkin-code'},'受付コード：'+rqCodeText(rq.code)),rqEl('p',{class:'tiny','data-checkin-block':''},'QRが読み取れないときは、このコードを受付担当者に伝えてください。'));nodes.push(rqEl('p',{class:'tiny','data-checkin-block':''},'受付担当者にこのQRを見せてください。画面を他の人に見せないようにしてください。'));}
   nodes.push(b,rqEl('p',{class:'tiny','data-checkin-block':''},'受付状態：'+(s.reception==='received'?'チェックイン済み':'未受付')));}
  side.append(...nodes);ckIdle();if(focused)side.querySelector('#my-checkin-qr')?.focus();}
 // 自分のQRも受付の一覧も無いあいだだけ、チェックインのタブに案内を出す。
 function ckIdle(){const a=document.querySelector('#checkin-idle');if(a)a.hidden=!!document.querySelector('#checkin-self [data-checkin-block]')||!!document.querySelector('#checkin-content table, #checkin-content [data-rx]');}
 const rqCodeText=c=>c.slice(0,4)+' '+c.slice(4);
 function rqOpen(){
  const ctx=rq,d=document.querySelector('#dialog');if(!ctx||!ctx.state||ctx.editing||!d||d.open||rqModal||overviewSave.busy)return;
  ctx.options.notice('イベント用チェックインQR','');d.dataset.checkinQr='view';
  const m=rqModal={ctx,mode:'view',state:ctx.state,secret:null,note:'',error:'',busy:false,dead:false,unknown:false,loading:true,loadError:false,expected:ctx.state.version};rqFill(m);rqPull(m);}
 async function rqPull(m){
  m.loading=true;m.loadError=false;rqFill(m);const r=await rqRead(m.ctx.eventId);if(rqModal!==m||rq!==m.ctx)return;m.loading=false;
  if(r.status===401){m.ctx.options.unauthorized?.();return;}
  if(r.status===200)rqApply(m,r);else if(r.status===404){m.dead=true;m.error='参加者ではなくなったか、イベントを表示できません。閉じると画面を更新します。';}else m.loadError=true;
  rqFill(m);}
 function rqApply(m,r){m.state=r.state;m.expected=r.state.version;m.secret=r.secret?{url:r.secret.url,img:rqImage(r.secret.qrSvg),code:r.secret.code||null}:null;m.ctx.state=r.state;m.ctx.img=m.secret?.img||null;m.ctx.code=m.secret?.code||null;m.ctx.at=Date.now();m.ctx.hidden=false;m.ctx.error=false;rqPaint();}
 function rqMode(m,mode){m.mode=mode;const d=document.querySelector('#dialog');if(d)d.dataset.checkinQr=mode;}
 function rqFill(m){
  const d=document.querySelector('#dialog');if(rqModal!==m||!d?.open)return;
  const body=document.querySelector('#dialog-body'),submit=document.querySelector('#modal-submit'),cancel=document.querySelector('#cancel'),s=m.state,fmt=m.ctx.options.dateText,nodes=[];
  const intro=()=>rqEl('p',{},'ユーザー×イベントの受付用です。プロフィールQRとは別です。');
  document.querySelector('#modal-error').textContent=m.error;
  const expired=!!s&&s.issued&&(s.expired||Date.parse(s.expiresAt)<=Date.now());
  if(m.mode==='confirm'){
   nodes.push(rqEl('p',{},m.unknown?'再発行の結果を確認できていません。QRが更新された可能性があります。「結果を確認する」を押すと、いまの状態を取得して確かめます（確かめるまで再発行は送りません）。':'再発行すると、いまのQRと受付リンクは（期限内でも）すぐに使えなくなります。新しいQRはこの画面にすぐ表示します。再発行しますか？'));
   submit.textContent=m.unknown?'結果を確認する':'再発行する';cancel.hidden=false;cancel.textContent='キャンセル';cancel.onclick=()=>rqBack(m);
  }else{
   cancel.hidden=true;submit.textContent='閉じる';cancel.onclick=null;if(m.note)nodes.push(rqEl('p',{role:'status'},m.note));
   if(m.loading)nodes.push(rqEl('p',{role:'status'},'受付QRを読み込んでいます。'));
   else if(m.loadError){nodes.push(rqEl('p',{role:'alert'},'受付QRを読み込めませんでした。通信状態を確認して、もう一度お試しください。'));const b=rqEl('button',{type:'button',id:'retry-checkin-qr'},'再読み込み');b.onclick=()=>{if(!m.busy&&!m.loading)rqPull(m);};nodes.push(b);}
   else if(m.dead){/* 理由は #modal-error に出す */}
   else if(!s.issued){
    nodes.push(intro(),rqEl('p',{class:'tiny muted'},'受付用のQRはまだ発行していません。「QRを発行」を押すと、このイベントの受付用QRと受付リンクを発行します（期限：'+fmt(s.expiresAt)+'）。'));
    const b=rqEl('button',{type:'button',id:'issue-checkin'},'QRを発行');b.onclick=()=>rqIssue(m);if(m.busy)b.disabled=true;nodes.push(b);
   }else if(expired)nodes.push(intro(),rqEl('p',{role:'status'},'受付用QRの期限（'+fmt(s.expiresAt)+'）を過ぎています。このイベントでは再発行できません。受付担当者に手動での受付を依頼してください。'));
   else{
    nodes.push(intro());
    if(s.displayable&&m.secret){
     if(m.secret.img){const box=rqEl('div',{class:'checkin-dummy'}),img=rqEl('img',{alt:'受付用QR（受付担当者に見せてください）'});img.setAttribute('style','display:block;width:100%;height:100%');img.src=m.secret.img;box.append(img);nodes.push(box);}
     else nodes.push(rqEl('p',{role:'alert'},'QR画像を表示できませんでした。受付リンクを受付担当者へ伝えるか、QRを再発行してください。'));
     const label=rqEl('label'),cap=rqEl('span',{class:'compact-caption'},'受付リンク'),input=rqEl('input',{readonly:'',id:'checkin-link',type:'text',autocomplete:'off',spellcheck:'false'});input.value=m.secret.url;label.append(cap,input);nodes.push(label);
     nodes.push(m.secret.code?rqEl('p',{id:'checkin-code'},'受付コード：'+rqCodeText(m.secret.code)+'（QRが読み取れないときに受付担当者へ伝える8桁）'):rqEl('p',{class:'tiny muted',id:'checkin-code-missing'},'受付コードは、QRを再発行すると使えます。'));
     nodes.push(rqEl('p',{class:'tiny muted'},'期限：'+fmt(s.expiresAt)+'（イベント開催日の終わりまで）。受付担当者にこのQRを見せてください。再発行すると旧リンクは使えなくなります。'));
    }else nodes.push(rqEl('p',{role:'status'},'受付用QRを表示できません。「QRを再発行」で新しいQRを発行してください（旧リンクは使えなくなります）。'));
    const b=rqEl('button',{type:'button',id:'reissue-checkin'},'QRを再発行（旧リンク無効）');b.onclick=()=>{if(m.busy||m.loading)return;m.error='';m.note='';rqMode(m,'confirm');rqFill(m);};if(m.busy)b.disabled=true;nodes.push(b);
   }
  }
  const keep=document.activeElement?.id;body.replaceChildren(...nodes);
  submit.disabled=m.busy;cancel.disabled=m.busy;document.querySelector('#modal-form')?.setAttribute('aria-busy',String(m.busy));
  if(keep&&['checkin-link','reissue-checkin','issue-checkin','retry-checkin-qr'].includes(keep))body.querySelector('#'+keep)?.focus();
  if(m.mode==='confirm'&&!m.busy)submit.focus();}
 function rqBack(m){if(rqModal!==m||m.busy)return;m.error='';rqMode(m,'view');rqFill(m);document.querySelector('#reissue-checkin')?.focus();}
 function checkinQrSubmit(){const m=rqModal;if(!m||m.busy||m.dead||document.querySelector('#dialog').dataset.checkinQr!=='confirm')return;if(m.unknown)rqVerify(m,'');else rqIssue(m);}
 const RQ_FAIL={400:'リクエストを受け付けられませんでした。画面を再読み込みして、もう一度お試しください。再発行していません。',403:'この操作を行う権限がありません。ログインし直してください。再発行していません。',429:'操作が多すぎます。しばらく待ってからもう一度お試しください。再発行していません。'};
 async function rqIssue(m){
  if(rqModal!==m||rq!==m.ctx||m.busy||m.dead||m.loading||m.unknown)return;
  const ctx=m.ctx,first=!m.state.issued,expected=m.expected;m.error='';m.note='';m.busy=true;rqFill(m);
  let r;try{r=await overviewSend(ctx.eventId,JSON.stringify({expectedVersion:expected}),'checkin-qr',{});}catch{r={status:0};}
  if(rqModal!==m||rq!==ctx)return;
  const b=r.body;m.busy=false;
  if(r.status===200&&rqPostParse(b,expected)){
   const img=rqImage(b.qrSvg);m.secret={url:b.url,img,code:b.code};m.state={...m.state,issued:true,version:b.version,expiresAt:b.expiresAt,expired:false,displayable:true};m.expected=b.version;ctx.state=m.state;ctx.img=img;ctx.code=b.code;ctx.at=Date.now();
   m.note=(first?'QRを発行しました。':'QRを再発行しました。旧QR・旧リンクは使えなくなりました。')+(img?'':'（QR画像を表示できなかったため、受付リンクだけ表示しています。）');rqMode(m,'view');rqPaint();rqFill(m);document.querySelector('#reissue-checkin')?.focus();return;}
  if(r.status===401){ctx.options.unauthorized?.();return;}
  if(r.status===409&&b&&b.code==='expired'){m.state={...m.state,expired:true};ctx.state=m.state;m.error='受付用QRの期限を過ぎているため、再発行していません。';rqMode(m,'view');rqPaint();rqFill(m);return;}
  if(r.status===409&&b&&b.code==='versionChanged'){m.error='他の画面や操作でQRが更新されています。再発行していません。最新の状態を取得したので、確認してからもう一度操作してください。';rqMode(m,'view');rqPull(m);return;}
  if(r.status===404){m.dead=true;m.error='参加者ではなくなったか、イベントを表示できません。QRは再発行していません。閉じると画面を更新します。';rqMode(m,'view');rqFill(m);return;}
  if(RQ_FAIL[r.status]){m.error=RQ_FAIL[r.status];rqMode(m,'view');rqFill(m);return;}
  // 結果不明（通信失敗・500・その他の5xx・形式違いの200・想定外の409）。再取得で実際の版を確かめる。
  rqVerify(m,r.status===500?'サーバーでエラーが発生しました。':r.status===0?'通信できませんでした。':'サーバーの応答を確認できませんでした。');}
 async function rqVerify(m,lead){
  const ctx=m.ctx,expected=m.expected;m.busy=true;m.error='';rqFill(m);const r=await rqRead(ctx.eventId);if(rqModal!==m||rq!==ctx)return;m.busy=false;
  if(r.status===401){ctx.options.unauthorized?.();return;}
  if(r.status===404){m.dead=true;m.error='参加者ではなくなったか、イベントを表示できません。閉じると画面を更新します。';m.unknown=false;rqMode(m,'view');rqFill(m);return;}
  if(r.status!==200){m.unknown=true;m.error=lead+'QRが更新されたかどうかを確認できませんでした。通信状態を確認してから「結果を確認する」を押してください。';rqMode(m,'confirm');rqFill(m);return;}
  rqApply(m,r);m.unknown=false;
  if(r.state.version===expected)m.error=lead+'QRは更新されていません。時間をおいて、もう一度お試しください。';
  else m.note='応答は確認できませんでしたが、QRは更新されていました。いまのQRを表示しています（以前のQR・リンクは使えません）。';
  rqMode(m,'view');rqFill(m);}
 function closeCheckinQr(quiet){
  const m=rqModal;rqModal=null;if(!m)return;const d=document.querySelector('#dialog'),cancel=document.querySelector('#cancel'),submit=document.querySelector('#modal-submit');
  if(d){delete d.dataset.checkinQr;if(d.open)d.close();}
  if(cancel){cancel.onclick=null;cancel.disabled=false;}if(submit)submit.disabled=false;document.querySelector('#modal-form')?.removeAttribute('aria-busy');
  document.querySelector('#my-checkin-qr')?.focus();if(m.dead&&!quiet)m.ctx.options.overviewSaved?.();}
 window.addEventListener('pagehide',()=>rqReset()); // 画面を離れるときはトークン・URL・QR画像を捨てる
 window.addEventListener('hashchange',()=>{if(rq&&location.hash.split('?')[0]!=='#/events/'+encodeURIComponent(rq.eventId))rqReset();});
 // ---- 管理者の「チェックイン」タブ（WP19 PR⑦。読取専用）。GET /api/ui/events/{id}/receptions へ接続する。 ----
 // T55 PR55-2：「チェックイン」タブは廃止し、「参加者」タブ（名簿）へ統合した。全体管理者または担当管理者（詳細の canManage）にだけ、名簿の表へ受付の4列（受付・直近QR読取り・受付完了の記録・操作）と、表の上の読取ボタン・検索欄、表の下の読取り履歴を足す（名簿のパネルに data-participants-reception を付ける）。一般ユーザー・非担当管理者には受付の列もAPI呼出しも出さない。
 // QRの読取（PR⑧）・手動受付（PR⑨）・受付の取消（PR⑩）は各節で接続済み。タブの選択・検索語・取得結果はこのクロージャのメモリだけ（端末ストレージへは残さない）。
 // 取得はタブを開いたときと、タブを開いている間の再描画（自動再取得＝WP18。5秒以上あけて）。検索欄は操作から30秒未満・変換中は再取得を保留し、再描画の後に文字列・フォーカス・カーソルを戻す。
 const CK_P='displayName,entry,lastRead,reading,reception,userId',CK_R='actorDisplayName,at,method,note,receptionId,state,version',CK_H='actorDisplayName,at,cancelledAt,cancelledByDisplayName,method,receptionId,userId',CK_TIME=/^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z$/;
 const CK_FORMAT=new Intl.DateTimeFormat('ja-JP',{timeZone:'Asia/Tokyo',year:'numeric',month:'2-digit',day:'2-digit',hour:'2-digit',minute:'2-digit',second:'2-digit',hourCycle:'h23'});
 let ck=null,rxRoster=null;
 const ckDate=at=>{const t=Date.parse(at);if(!Number.isFinite(t))return '—';const p=CK_FORMAT.formatToParts(new Date(t)),g=k=>p.find(x=>x.type===k).value;return `${g('year')}/${g('month')}/${g('day')} ${g('hour')}:${g('minute')}:${g('second')}`;};
 const ckNorm=x=>String(x||'').normalize('NFKC').toLocaleLowerCase('ja').replace(/\s/g,'').replace(/[ァ-ヶ]/g,c=>String.fromCharCode(c.charCodeAt(0)-0x60));
 const ckTime=t=>typeof t==='string'&&CK_TIME.test(t)&&Number.isFinite(Date.parse(t));
 const ckStr=t=>typeof t==='string'&&t.length<=200;
 const ckKeys=(o,k)=>!!o&&typeof o==='object'&&!Array.isArray(o)&&Object.keys(o).sort().join(',')===k;
 const ckNext=v=>v===null||typeof v==='string'&&/^[0-9TZ:.\-]{10,40}\|[0-9]{1,18}$/.test(v);
 // 形式違いの200は失敗として扱う（何も成功表示しない）。
 function ckParse(b){
  if(ckKeys(b,'history,participants,reads')){b.readsNext=null;b.historyNext=null;}/* 続きの起点が無い応答（旧形式・続きなし）も受ける */
  if(!ckKeys(b,'history,historyNext,participants,reads,readsNext')||!ckNext(b.readsNext)||!ckNext(b.historyNext)||!Array.isArray(b.participants)||!Array.isArray(b.reads)||!Array.isArray(b.history)||b.participants.length>5000||b.reads.length>200||b.history.length>200)return null;
  const ids=new Set();
  for(const p of b.participants){
   if(!ckKeys(p,CK_P)||!ckStr(p.userId)||p.userId===''||ids.has(p.userId)||!ckStr(p.displayName)||!ckStr(p.reading)||!['performer','spectator'].includes(p.entry))return null;ids.add(p.userId);
   const r=p.reception;if(!ckKeys(r,CK_R)||!['none','received'].includes(r.state)||!Number.isSafeInteger(r.version)||r.version<0)return null;
   if(r.state==='none'){if([r.receptionId,r.at,r.actorDisplayName,r.method,r.note].some(x=>x!==null))return null;}
   else if(!ckStr(r.receptionId)||r.receptionId===''||!ckTime(r.at)||!ckStr(r.actorDisplayName)||!['Manual','QR'].includes(r.method)||!(r.note===null||typeof r.note==='string'&&r.note.length<=2000))return null;
   if(p.lastRead!==null&&!(ckKeys(p.lastRead,'actorDisplayName,at')&&ckTime(p.lastRead.at)&&ckStr(p.lastRead.actorDisplayName)))return null;}
  for(const x of b.reads)if(!ckKeys(x,'actorDisplayName,at,displayName')||!ckTime(x.at)||!ckStr(x.displayName)||!ckStr(x.actorDisplayName))return null;
  for(const x of b.history)if(!ckKeys(x,CK_H)||!ckStr(x.receptionId)||!ckStr(x.userId)||!ckTime(x.at)||!ckStr(x.actorDisplayName)||!['Manual','QR'].includes(x.method)||!(x.cancelledAt===null&&x.cancelledByDisplayName===null||ckTime(x.cancelledAt)&&ckStr(x.cancelledByDisplayName)))return null;
  return b;}
 async function ckRead(id,signal){
  try{const r=await fetch('/api/ui/events/'+encodeURIComponent(id)+'/receptions',{cache:'no-store',credentials:'same-origin',signal});if(r.status!==200)return{status:r.status};
   const text=await r.text();if(text.length>3000000)return{status:0};const d=ckParse(JSON.parse(text));return d?{status:200,data:d}:{status:0};
  }catch{return{status:0};}}
 function ckReset(){scClose(true);mnClose(true);cnClose(true);if(ck){ck.controller?.abort();ck=null;}}
 // 検索欄の操作時刻と文字の変換中（IME）を文書で1回だけ記録する（欄は再描画のたびに作り直されるため）。
 for(const type of ['focusin','keydown','input','compositionstart','compositionend'])document.addEventListener(type,e=>{if(!ck||!e.target||e.target.id!=='reception-search')return;if(type==='compositionstart')ck.composing=true;else if(type==='compositionend')ck.composing=false;ck.touched=Date.now();},true);
 function ckHold(){if(!ck)return false;const a=document.activeElement;if(!(a&&a.id==='reception-search'))return false;return ck.composing||Date.now()-ck.touched<EN_IDLE;}
 function ckSnap(){const a=document.activeElement;if(!ck||!a)return null;if(a.id==='reception-search'){let s=null,e=null,d='none';try{s=a.selectionStart;e=a.selectionEnd;d=a.selectionDirection||'none';}catch{}return{sel:'#reception-search',s,e,d};}if(a.id==='retry-reception-list')return{sel:'#retry-reception-list'};return null;}
 function ckRefocus(app,snap){if(!snap)return;const f=app.querySelector(snap.sel);if(!f||f.disabled)return;const t=ck?.touched;f.focus({preventScroll:true});try{if(typeof snap.s==='number')f.setSelectionRange(snap.s,snap.e,snap.d);}catch{}if(ck)ck.touched=t;}
 // チェックイン項目：本人の確認・管理者の確認状況（チェックインタブ）と、項目の編集（イベント管理タブ）。画面は checkin-item-view.js が持つ。
 // 通知のルール（開催通知・曲準備通知のオン・オフと何分前）：イベント管理タブの独立した枠。画面と保存は notification-view.js が持つ（通知管理と同じ保存）。
 function nrMount(v,options,editing){const w=window.SemNotificationView;if(!w||!w.mountEventRules||!v.canManage||editing)return;const host=options.app.querySelector('.manage-panel');if(host)w.mountEventRules({esc:options.esc,unauthorized:options.unauthorized},v.id,host);}
 function ciMount(v,options,editing){const w=window.SemCheckinItemView;if(!w)return;
  w.syncCheckin({editing:!!editing,app:options.app,esc:options.esc,eventId:v.id,userId:options.userId,selfState:v.selfState,canManage:!!v.canManage,unauthorized:options.unauthorized,readers:()=>(ck?.data?.participants||[]).filter(r=>r.lastRead!==null||r.reception.state==='received').map(r=>({userId:r.userId,displayName:r.displayName}))});
  if(v.canManage&&!editing){const host=options.app.querySelector('.manage-panel');if(host)w.mountEvent({app:options.app,esc:options.esc,unauthorized:options.unauthorized,reload:()=>{}},v.id,host);}}
 function ckMount(v,options,editing,snap){
  const key=options.userId+'|'+v.id;
  if(!v.canManage){ckReset();return;}
  if(!ck||ck.key!==key){ckReset();ck={key,eventId:v.id,options,data:null,error:false,loading:false,at:0,active:false,hidden:false,query:'',historyOpen:true,touched:0,composing:false,controller:null,editing:false,people:new Map()};}
  const c=ck;c.options=options;c.editing=!!editing;c.people=new Map(v.participants.map(p=>[p.id,p]));
  if(c.hidden)return;
  ckBuild(v,options.app);ckRefocus(options.app,snap);
  if(c.active&&!c.editing&&!c.loading&&Date.now()-c.at>=5000)ckLoad();}
 function ckBuild(v,app){
  const c=ck,panel=app.querySelector('.checkin-panel'),content=app.querySelector('#checkin-content');if(!panel||!content)return;
  const el=rqEl;
  const scan=el('button',{id:'scan-checkin',type:'button'},'QRリンクを読み取る');if(c.editing){scan.disabled=true;scan.title='編集中は使用できません';}scan.onclick=scOpen;
  // mockの最終DOM（field-help.js が「任意」を足す。説明文の登録がない欄の ? ボタンは隠れる）と同じ構造。「（表示名・読み）」は見出しに残す。
  const label=el('label',{class:'reception-search'}),cap=el('span',{class:'compact-caption'},'参加登録者を検索（表示名・読み）');cap.append(el('span',{class:'field-status'},'任意'));
  const input=el('input',{id:'reception-search',type:'search',placeholder:'例：表示名／よみ',autocomplete:'off'});label.append(cap,input);input.value=c.query;
  input.oninput=()=>{c.query=input.value;ckFill();};
  panel.setAttribute('data-participants-reception','');content.before(scan);
  mnBind(content);cnBind(content);
  c.pane=panel;c.scan=scan;c.label=label;
  // 名簿のタブ（再読込みでの選択の復元を含む）が選ばれているあいだだけ受付一覧を取る。他のタブを選ぶと止める。
  c.active=app.querySelector('[data-event-tab="checkin"]')?.getAttribute('aria-selected')==='true';
  for(const b of app.querySelectorAll('[data-event-tab]'))b.addEventListener('click',()=>{if(ck!==c)return;c.active=b.dataset.eventTab==='checkin';if(c.active){ckPaint();if(!c.loading&&!c.editing&&(c.error||!c.data||Date.now()-c.at>=5000))ckLoad();}});
  ckPaint();}
 // 403／404（権限の消失・イベントなし）は何も出さない。受付の部分（列・読取ボタン・検索・履歴）を取り除き、一般の名簿表示へ戻す（タブは残す）。
 function ckGone(c){c.hidden=true;c.data=null;c.active=false;if(c.pane){c.pane.removeAttribute('data-participants-reception');c.pane.querySelectorAll('[data-rx]').forEach(n=>n.remove());}c.scan?.remove();c.label?.remove();rxRoster?.();}
 async function ckLoad(){
  const c=ck;if(!c||c.loading||c.hidden)return;c.loading=true;c.controller=new AbortController();if(!c.data){c.error=false;ckPaint();}
  const r=await ckRead(c.eventId,c.controller.signal);if(ck!==c)return;c.loading=false;c.at=Date.now();
  if(r.status===401){const o=c.options;ckReset();o.unauthorized?.();return;}
  if(r.status===403||r.status===404){ckGone(c);return;}
  if(r.status===200){c.data=r.data;c.error=false;}else c.error=true;
  ckPaint();if(c.reload){c.reload=false;ckLoad();}}
 function ckNote(c,kind){
  const el=rqEl,p=el('p',{'data-rx':'',role:kind==='first'?'alert':'status'},kind==='first'?'受付の一覧を読み込めませんでした。空とは限りません。通信状態を確認して、もう一度お試しください。':'最新の状態に更新できませんでした。表示は最後に取得できた内容です。空や未受付とは限りません。'),b=el('button',{type:'button',id:'retry-reception-list','data-rx':''},'再読み込み');b.onclick=()=>{if(ck===c&&!c.loading)ckLoad();};
  return[p,b];}
 // 履歴の続き。一覧の先頭ページ（最大200件）の続きを、同じ件数ずつ取り寄せる。一覧を取り直して起点が変わったら、取り寄せた分は捨てる。
 function ckMore(c,d){
  const m=c.more;
  if(!m||m.baseR!==d.readsNext||m.baseH!==d.historyNext||m.first!==d.reads[0]?.at+'|'+d.history[0]?.at)c.more={baseR:d.readsNext,baseH:d.historyNext,first:d.reads[0]?.at+'|'+d.history[0]?.at,reads:[],history:[],nextR:d.readsNext,nextH:d.historyNext,busy:'',error:''};
  return c.more;}
 async function ckMoreLoad(c,kind){
  const m=c.more;if(!m||m.busy||ck!==c||c.editing)return;const cursor=kind==='reads'?m.nextR:m.nextH;if(cursor===null)return;
  m.busy=kind;m.error='';ckPaint();
  let out=null;
  try{
   const r=await fetch('/api/ui/events/'+encodeURIComponent(c.eventId)+'/reception-log?kind='+kind+'&cursor='+encodeURIComponent(cursor),{cache:'no-store',credentials:'same-origin'});
   if(r.status===401){c.options.unauthorized?.();return;}
   if(r.status===200){const b=JSON.parse(await r.text());
    if(ckKeys(b,kind==='reads'?'next,reads':'history,next')&&ckNext(b.next)){const v=ckParse({participants:[],reads:b.reads||[],history:b.history||[],readsNext:null,historyNext:null});if(v)out={rows:kind==='reads'?v.reads:v.history,next:b.next};}}
  }catch{out=null;}
  if(c.more!==m||ck!==c)return;
  m.busy='';if(out){m[kind]=m[kind].concat(out.rows);if(kind==='reads')m.nextR=out.next;else m.nextH=out.next;}else m.error=kind;
  ckPaint();}
 // 状態の部分だけを描き直す（検索欄は作り直さない＝入力・変換・フォーカスを壊さない）。
 function ckPaint(){
  const c=ck;if(!c||!c.pane||!c.pane.isConnected)return;const el=rqEl,pane=c.pane,d=c.data,content=pane.querySelector('#checkin-content');if(!content)return;
  pane.querySelectorAll('[data-rx]').forEach(n=>n.remove());
  if(!d){if(c.label.parentNode)c.label.remove();content.before(...(c.error?ckNote(c,'first'):[el('p',{'data-rx':'',role:'status'},'受付の状況を読み込んでいます。')]));ckFill();return;}
  if(c.label.parentNode!==pane)c.scan.after(c.label);
  const det=el('div',{class:'reception-history','data-rx':''});
  const {esc}=c.options,mr=ckMore(c,d),reads=d.reads.concat(mr.reads),hist=d.history.concat(mr.history),names=new Map(d.participants.map(p=>[p.userId,p.displayName]));
  const rows=reads.map(r=>`<tr><td>${esc(ckDate(r.at))}</td><td>${esc(r.displayName)}</td><td>${esc(r.actorDisplayName)}</td></tr>`).join('')||'<tr><td colspan="3">読取り記録はまだありません</td></tr>';
  const hrows=hist.map(h=>`<tr><td>${esc(ckDate(h.at))}</td><td>${esc(names.get(h.userId)||'（参加を解除した人）')}</td><td>${h.method==='QR'?'QR読取り':'手動'}</td><td>${esc(h.actorDisplayName)}</td><td>${h.cancelledAt===null?'—':esc('取消 '+ckDate(h.cancelledAt)+' ／ '+h.cancelledByDisplayName)}</td></tr>`).join('')||'<tr><td colspan="5">受付完了の記録はまだありません</td></tr>';
  const more=(kind,next)=>next===null?'':`<p><button type="button" data-log-more="${kind}"${mr.busy?' disabled':''}>${mr.busy===kind?'読み込んでいます…':'さらに読み込む'}</button></p>`+(mr.error===kind?'<p class="tiny" role="alert">続きを読み込めませんでした。時間をおいて、もう一度お試しください。</p>':'');
  det.innerHTML=`<h3>QR読取り履歴（${reads.length}件${mr.nextR===null?'':'まで'}）</h3><div class="table-wrap"><table><thead><tr><th>読取り時刻</th><th>参加者</th><th>読み取った管理者</th></tr></thead><tbody>${rows}</tbody></table></div>${more('reads',mr.nextR)}<p class="tiny muted">有効な参加者QRの読取りを記録。受付をキャンセルしても読取り履歴は残ります。</p>`
   +`<h3>受付完了・取消の履歴（${hist.length}件${mr.nextH===null?'':'まで'}）</h3><div class="table-wrap"><table><thead><tr><th>受付完了</th><th>参加者</th><th>方法</th><th>受付した管理者</th><th>取消</th></tr></thead><tbody>${hrows}</tbody></table></div>${more('history',mr.nextH)}<p class="tiny muted">受付完了と取消の記録（新しい順）。取り消しても記録は残ります。</p>`;
  det.querySelectorAll('[data-log-more]').forEach(b=>{b.onclick=()=>ckMoreLoad(c,b.dataset.logMore);});
  content.after(det);
  ckFill();
  if(c.error)det.after(...ckNote(c,'stale'));window.SemCheckinItemView?.refreshAdmin();}
 // 名簿の表を描き直す（検索語・受付一覧の変更のとき）。表は名簿の roster() が描く。
 function ckFill(){if(ck&&ck.pane?.isConnected)rxRoster?.();}
 // ---- 名簿の表へ足す受付の列（T55）。行の元は詳細の参加者。受付一覧（/receptions）を userId で突き合わせる。取得前・失敗のときは「未受付」とは出さない。 ----
 const ckAdmin=v=>ck&&!ck.hidden&&ck.eventId===v.id&&v.canManage&&ck.pane?.isConnected?ck:null;
 const ckHead=()=>'<th>受付</th><th>直近QR読取り</th><th>受付完了の記録</th><th>操作</th>';
 // 詳細の参加者に、受付一覧にだけ居る人を足し、検索語（表示名・読み）で絞る。
 function ckPeople(c,list){
  const known=new Set(list.map(p=>p.id)),all=[...list];
  for(const r of c.data?.participants||[])if(!known.has(r.userId))all.push({id:r.userId,displayName:r.displayName,spectator:r.entry==='spectator',songs:[]});
  const q=ckNorm(c.query),read=new Map((c.data?.participants||[]).map(r=>[r.userId,r.reading]));
  return q?all.filter(p=>ckNorm(p.displayName).includes(q)||ckNorm(read.get(p.id)).includes(q)):all;}
 function ckIndex(c){
  if(!c.data)return null;if(c.index?.data===c.data)return c.index;
  const cancelled=new Map();for(const h of c.data.history)if(h.cancelledAt!==null&&!cancelled.has(h.userId))cancelled.set(h.userId,h);
  return c.index={data:c.data,cancelled,rec:new Map(c.data.participants.map(r=>[r.userId,r]))};}
 // 名前の下の読み（受付一覧の reading）。受付一覧が無いあいだは出さない。
 function ckReading(c,p){const r=ckIndex(c)?.rec.get(p.id);return r?'<small>'+c.options.esc(r.reading||'読み未設定')+'</small>':'';}
 // 受付の4列（td）。
 function ckCells(c,p){
  const {esc}=c.options,ix=ckIndex(c);
  if(!ix)return '<td>'+(c.error?'取得できませんでした':'読み込み中')+'</td><td>—</td><td>—</td><td></td>';
  const r=ix.rec.get(p.id);if(!r)return '<td>—</td><td>—</td><td>—</td><td></td>';
  const method=m=>m==='Manual'?'手動':'QR';
  const rc=r.reception,record=()=>{if(rc.state==='received')return esc(ckDate(rc.at))+'<small>'+esc(rc.actorDisplayName)+' ／ '+method(rc.method)+'</small>'+(typeof rc.note==='string'&&rc.note!==''?'<small style="white-space:pre-wrap;overflow-wrap:anywhere">メモ：'+esc(rc.note)+'</small>':'');
   const h=ix.cancelled.get(r.userId);return h?esc(ckDate(h.at))+'<small>'+esc(h.actorDisplayName)+' ／ '+method(h.method)+'</small><small>取消：'+esc(ckDate(h.cancelledAt))+' ／ '+esc(h.cancelledByDisplayName)+'</small>':'—';};
  return `<td>${rc.state==='received'?'チェックイン済み':'未受付'}</td><td>${r.lastRead?esc(ckDate(r.lastRead.at))+'<small>'+esc(r.lastRead.actorDisplayName)+'</small>':'—'}</td><td>${record()}</td><td><div class="reception-actions">${mnButton(r,c.editing,esc)}${cnButton(r,c.editing,esc)}</div></td>`;}
 window.addEventListener('pagehide',()=>ckReset());
 window.addEventListener('hashchange',()=>{if(ck&&location.hash.split('?')[0]!=='#/events/'+encodeURIComponent(ck.eventId))ckReset();});
 // ---- 観覧のキャンセル待ち。上限に達した観覧申込みは、イベントの設定が「受け入れる」かつ期限内ならキャンセル待ちになる（申込みは POST /spectator。応答 status=waitlisted）。
 // 本人：順番の表示と取り下げ（POST /my-waitlist-cancel、本文 {}。順番待ちをやめるだけなので承認は不要）。管理者：受け入れ設定（POST /waitlist-setting）・待ちの一覧・参加状況の更新を促す通知の提案。
 function wlBlock(v,esc){const w=v.waitlist;if(!w||!Number.isSafeInteger(w.position))return '';
  return `<div id="waitlist-own"><h3>キャンセル待ち</h3><p class="tiny" id="waitlist-own-state" role="status">観覧のキャンセル待ちに並んでいます（${w.position}番目）。${w.open?'空きが出ると申込み順に繰り上がり、受信箱へお知らせします。':'受付期限を過ぎたため、これ以上は繰り上がりません。'}</p><button type="button" class="compact danger" data-wl-cancel="1"${en&&en.busy?' disabled':''}>キャンセル待ちを取り下げる</button><p class="error tiny" id="waitlist-own-error" role="alert" hidden></p></div>`;}
 function wlAdminBlock(v,esc){const w=v.waitlist;if(!en||en.editing||v.canManage!==true||!w)return '';
  const dateText=t=>{try{return new Date(t).toLocaleString('ja-JP',{timeZone:'Asia/Tokyo'});}catch{return t;}};
  const rows=Array.isArray(w.waiters)?w.waiters.map((x,i)=>`<tr><td>${i+1}</td><td>${esc(x.displayName)}</td><td class="tiny muted">${esc(dateText(x.registeredAt))}</td></tr>`).join(''):'';
  const prompt=w.count>0?`<div class="notice" id="waitlist-prompt" role="status"><p>キャンセル待ちが${w.count}人います。参加者に、参加状況の更新（来られなくなった登録の取り消し）を促す通知を送りますか？</p><button type="button" class="compact" data-wl-notify="1">「参加者への通知」を開く</button></div>`:'';
  return `<div id="waitlist-setting" role="group" aria-labelledby="waitlist-setting-title"><h3 id="waitlist-setting-title">観覧のキャンセル待ち</h3><p class="tiny muted" id="waitlist-state">現在：${w.enabled?'受け入れる':'受け入れない'}（期限：${w.deadline?esc(dateText(w.deadline)):'不明'}${w.custom?'・指定':'・既定は開催の7日前の終日まで'}）。受け入れと期限は「概要を編集」の「観覧のキャンセル待ち」で変更します。上限を減らせるのは、キャンセル待ちがいなく、登録済みの人数を下回らないときだけです。</p>
  <h4>キャンセル待ちの人（${w.count||0}人）</h4>${rows?`<table id="waitlist-waiters"><thead><tr><th scope="col">順位</th><th scope="col">表示名</th><th scope="col">申込み日時</th></tr></thead><tbody>${rows}</tbody></table>`:'<p class="tiny muted">いません。</p>'}${prompt}</div>`;}
 async function wlPost(options,v,path,body){let r;try{r=await overviewSend(v.id,JSON.stringify(body),path,{});}catch{r={status:0};}if(r.status===401){options.unauthorized?.();return null;}return r;}
 function wlBind(root,v,options){
  const cancel=root.querySelector('[data-wl-cancel]');
  if(cancel)cancel.onclick=async()=>{if(!en||en.busy)return;cancel.disabled=true;const r=await wlPost(options,v,'my-waitlist-cancel',{});if(!r)return;const b=r.body;
   if(r.status===200&&b&&Object.keys(b).join(',')==='status'&&['cancelled','already'].includes(b.status)){options.overviewSaved?.();return;}
   const e=root.querySelector('#waitlist-own-error');if(e){e.hidden=false;e.textContent='取り下げられませんでした。時間をおいて再度お試しください。';}cancel.disabled=false;};
  const nt=root.querySelector('[data-wl-notify]');
  if(nt)nt.onclick=()=>{const tab=document.querySelector('[data-ops-tab="messages"]');if(tab)tab.click();else{const m=root.querySelector('#waitlist-prompt');if(m)m.append(' （管理者の「参加者への通知」タブから送れます）');}};}
 // ---- 要確認通知の設問セット（作成・選択）と回答の一覧。画面の外へは設問・回答の本文を出さない。 ----

 async function nqFetch(path,body){let t;try{const r=await fetch('/api/auth/csrf',{cache:'no-store',credentials:'same-origin'});if(!r.ok)return{status:r.status};t=(await r.json())?.token;}catch{return{status:0};}if(typeof t!=='string')return{status:0};
  try{const r=await fetch(path,{method:'POST',cache:'no-store',credentials:'same-origin',headers:{'Content-Type':'application/json','X-CSRF-TOKEN':t},body:JSON.stringify(body)});let b=null;try{b=await r.json();}catch{}return{status:r.status,body:b};}catch{return{status:0};}}
 const nqSetOk=x=>x&&typeof x.id==='string'&&typeof x.name==='string'&&typeof x.shared==='boolean'&&typeof x.mine==='boolean'&&typeof x.canEdit==='boolean'&&Array.isArray(x.questions)&&x.questions.every(q=>q&&typeof q.id==='string'&&typeof q.text==='string'&&['YesNo','Text'].includes(q.type)&&typeof q.required==='boolean');
 async function nqLoad(c){const q=c.nq;q.loading=true;q.error='';nqRender(c);let r;try{const res=await fetch('/api/ui/notice-question-sets',{cache:'no-store',credentials:'same-origin'});r={status:res.status,body:res.ok?await res.json():null};}catch{r={status:0};}
  if(nx!==c)return;q.loading=false;if(r.status===200&&Array.isArray(r.body?.sets)&&r.body.sets.every(nqSetOk)){q.sets=r.body.sets;if(!q.sets.some(x=>x.id===c.questionSetId))c.questionSetId=q.sets[0]?.id??null;}else q.error=r.status===403?'設問セットを使えるのは、通知を作れる管理者だけです。':'設問セットを読み込めませんでした。';nqRender(c);}
 function nqRender(c){const box=c.pane?.querySelector('#manual-notify-question-box');if(!box)return;const el=rqEl,q=c.nq;box.replaceChildren();box.hidden=c.confirm!=='question';if(c.confirm!=='question')return;
  if(q.loading){box.append(el('p',{role:'status'},'設問セットを読み込んでいます。'));return;}
  if(q.error){const b=el('button',{type:'button'},'再読み込み');b.onclick=()=>nqLoad(c);box.append(el('p',{role:'alert'},q.error),b);return;}
  if(q.edit){nqEditor(c,box);return;}
  const sets=q.sets||[];const sel=el('select',{id:'manual-notify-question-set','aria-label':'設問セット'});
  if(!sets.length)sel.append(el('option',{value:''},'セットがありません'));
  for(const x of sets){const o=el('option',{value:x.id},x.name+(x.shared?'（共有）':'（自分だけ）')+(x.mine?'':'　作成：他の管理者'));if(x.id===c.questionSetId)o.selected=true;sel.append(o);}
  sel.onchange=()=>{c.questionSetId=sel.value||null;nqRender(c);};
  const add=el('button',{type:'button'},'新しいセット');add.onclick=()=>{q.edit={id:null,name:'',shared:true,questions:[{text:'',type:'YesNo',required:true}],error:'',busy:false};nqRender(c);};
  box.append(el('p',{class:'tiny'},'受け手に出す設問のセットを選びます。送信した時点の設問が通知に固定され、あとでセットを直しても送信済みの通知は変わりません。'),sel,add);
  const cur=sets.find(x=>x.id===c.questionSetId);
  if(cur){const ul=el('ol',{class:'tiny'});for(const x of cur.questions)ul.append(el('li',{},x.text+(x.type==='YesNo'?'（はい／いいえ）':'（自由記述）')+(x.required?'・必須':'')));box.append(ul);
   if(cur.canEdit){const ed=el('button',{type:'button'},'このセットを編集');ed.onclick=()=>{q.edit={id:cur.id,name:cur.name,shared:cur.shared,questions:cur.questions.map(z=>({text:z.text,type:z.type,required:z.required})),error:'',busy:false};nqRender(c);};
    const del=el('button',{type:'button'},'このセットを削除');del.onclick=async()=>{del.disabled=true;const r=await nqFetch('/api/ui/notice-question-sets/'+encodeURIComponent(cur.id)+'/delete',{});if(nx!==c)return;if(r.status===200){q.sets=q.sets.filter(z=>z.id!==cur.id);c.questionSetId=q.sets[0]?.id??null;}else q.error='削除できませんでした。';nqRender(c);};box.append(ed,del);}}}
 function nqEditor(c,box){const el=rqEl,q=c.nq,d=q.edit;
  const name=el('input',{type:'text',id:'notice-set-name',maxlength:'80','aria-label':'セット名'});name.value=d.name;name.oninput=()=>{d.name=name.value;};
  const shared=el('input',{type:'checkbox',id:'notice-set-shared'});shared.checked=d.shared;shared.onchange=()=>{d.shared=shared.checked;};
  const sl=el('label',{class:'inline'});sl.append(shared,el('span',{},'ほかの通知作成者と共有する（共有しないときだけ、チェックを外します）'));
  const list=el('div',{id:'notice-set-questions'});
  d.questions.forEach((z,i)=>{const row=el('div',{class:'field'});const t=el('input',{type:'text',maxlength:'200',placeholder:'例：集合場所を確認しましたか？'});t.value=z.text;t.oninput=()=>{z.text=t.value;};const tl=el('label');tl.append(el('span',{},'設問'+(i+1)+'（受け手に表示する文）'),t);
   const ty=el('select',{'aria-label':'種類'});for(const[v,l]of[['YesNo','はい／いいえ'],['Text','自由記述']]){const o=el('option',{value:v},l);if(z.type===v)o.selected=true;ty.append(o);}ty.onchange=()=>{z.type=ty.value;};
   const rl=el('label',{class:'inline'}),rq=el('input',{type:'checkbox'});rq.checked=z.required;rq.onchange=()=>{z.required=rq.checked;};rl.append(rq,el('span',{},'必須'));
   const rm=el('button',{type:'button'},'削除');rm.onclick=()=>{d.questions.splice(i,1);nqRender(c);};row.append(tl,ty,rl,rm);list.append(row);});
  const add=el('button',{type:'button'},'設問を追加');add.onclick=()=>{if(d.questions.length<50){d.questions.push({text:'',type:'YesNo',required:false});nqRender(c);}};
  const save=el('button',{type:'button',id:'notice-set-save'},'セットを保存'),cancel=el('button',{type:'button'},'キャンセル'),msg=el('p',{role:'alert',class:'tiny'},d.error);
  cancel.onclick=()=>{q.edit=null;nqRender(c);};
  save.onclick=async()=>{const nm=d.name.trim();if(!nm||nm.length>80){d.error='セット名は1〜80字で入力してください。';msg.textContent=d.error;return;}if(!d.questions.length||d.questions.some(z=>!z.text.trim()||z.text.trim().length>200)){d.error='設問を1つ以上入れ、どの設問も1〜200字にしてください。';msg.textContent=d.error;return;}
   save.disabled=true;const r=await nqFetch('/api/ui/notice-question-sets',{id:d.id,name:nm,shared:d.shared,questions:d.questions.map(z=>({text:z.text.trim(),type:z.type,required:z.required}))});if(nx!==c)return;
   if(r.status===200&&nqSetOk(r.body?.set)){const n=r.body.set;q.sets=[n,...(q.sets||[]).filter(z=>z.id!==n.id)];c.questionSetId=n.id;q.edit=null;}else{d.error=r.status===403?'このセットを編集する権限がありません。':'保存できませんでした。入力を確認してください。';save.disabled=false;msg.textContent=d.error;return;}nqRender(c);};
  box.append(el('label',{for:'notice-set-name'},'セット名'),name,sl,el('p',{class:'tiny muted'},'種類はイベント設問と同じです（はい／いいえ・自由記述）。必須の設問がすべて埋まったとき、受け手は確認済みになります。'),list,add,save,cancel,msg);}
 // 設問つき通知の回答の一覧（送信者と全体管理者だけが見られる）。
 async function nqSheet(c,x){const q=c.nq;q.sheet={id:x.id,title:x.title,loading:true};nqSheetPaint(c);let r;try{const res=await fetch('/api/ui/events/'+encodeURIComponent(c.eventId)+'/notifications/manual/'+encodeURIComponent(x.id)+'/answers',{cache:'no-store',credentials:'same-origin'});r={status:res.status,body:res.ok?await res.json():null};}catch{r={status:0};}
  if(nx!==c||q.sheet?.id!==x.id)return;q.sheet={id:x.id,title:x.title,loading:false,status:r.status,data:r.status===200&&Array.isArray(r.body?.questions)&&Array.isArray(r.body?.recipients)?r.body:null};nqSheetPaint(c);}
 function nqSheetPaint(c){const host=c.pane?.querySelector('#manual-notify-answers');if(!host)return;const el=rqEl,sh=c.nq.sheet;host.replaceChildren();if(!sh)return;
  host.append(el('h3',{},'回答の一覧：'+sh.title));
  if(sh.loading){host.append(el('p',{role:'status'},'読み込んでいます。'));return;}
  if(!sh.data){host.append(el('p',{role:'alert'},sh.status===404?'この通知の回答を見られるのは、送信した本人と全体管理者だけです。':'回答を読み込めませんでした。'));return;}
  const d=sh.data,table=el('table',{id:'manual-notify-answer-table'}),hr=el('tr');for(const h of ['宛先','確認',...d.questions.map(z=>z.text)])hr.append(el('th',{},h));const th=el('thead');th.append(hr);table.append(th);
  const body=el('tbody');for(const r of d.recipients){const tr=el('tr');tr.append(el('td',{},r.displayName||'（削除済み）'),el('td',{},r.confirmedAt?ckDate(r.confirmedAt):'未回答'));for(const z of d.questions){const v=r.answers?.[z.id];tr.append(el('td',{style:'white-space:pre-wrap;overflow-wrap:anywhere'},v===undefined||v===''?'—':z.type==='YesNo'?(v==='YES'?'はい':'いいえ'):v));}body.append(tr);}
  table.append(body);host.append(el('p',{class:'tiny'},d.confirmedCount+'/'+d.recipients.length+'人が確認済みです。送信後も受け手は回答を直せます（最後の回答が表示されます）。'),table);}
 // ---- 送付先の条件（要確認通知 QRC6。選択肢は GET .../notifications/manual/audience、送信・プレビューの audience に載せる。条件なし＝従来どおり参加登録者すべて）
 const auNew=()=>({opts:null,loading:false,error:'',scope:'event',role:'all',partIds:[],fromOp:'',fromState:'unconfirmed',pickUsers:false,userIds:[]});
 function auWire(c){const a=c.au;if(!a)return null;const w={};if(a.scope==='all')w.scope='all';
  if(a.scope!=='all'){if(a.partIds.length>0)w.partIds=[...a.partIds];else if(a.role!=='all')w.role=a.role;}
  if(a.fromOp!=='')w.from={operationId:a.fromOp,state:a.fromState};if(a.pickUsers&&a.userIds.length>0)w.userIds=[...a.userIds];
  return Object.keys(w).length===0?null:w;}
 const auOk=b=>b&&Array.isArray(b.parts)&&Array.isArray(b.operations)&&Array.isArray(b.people)&&typeof b.canAll==='boolean'&&b.parts.every(x=>typeof x.id==='string'&&typeof x.name==='string')&&b.operations.every(x=>typeof x.id==='string'&&typeof x.title==='string'&&['view','button','question'].includes(x.confirm)&&typeof x.sentAt==='string')&&b.people.every(x=>typeof x.id==='string'&&typeof x.displayName==='string'&&['performer','spectator'].includes(x.role));
 async function auLoad(c){const a=c.au;a.loading=true;a.error='';auRender(c);let r;try{const res=await fetch('/api/ui/events/'+encodeURIComponent(c.eventId)+'/notifications/manual/audience',{cache:'no-store',credentials:'same-origin'});r={status:res.status,body:res.ok?await res.json():null};}catch{r={status:0};}
  if(nx!==c)return;a.loading=false;if(r.status===200&&auOk(r.body))a.opts=r.body;else a.error='送付先の条件を読み込めませんでした。';auRender(c);}
 function auRender(c){const box=c.pane?.querySelector('#manual-notify-audience-box');if(!box)return;const el=rqEl;if(!c.au)c.au=auNew();const a=c.au;box.replaceChildren();
  box.append(el('legend',{},'送付先（初期は、このイベントの参加登録者すべて）'));
  if(!a.opts&&!a.loading&&!a.error){const b=el('button',{type:'button',id:'manual-notify-audience-open'},'送付先の条件を指定する');b.onclick=()=>{if(nx===c)auLoad(c);};box.append(el('p',{},'条件を指定しないときは、参加登録者すべてへ送ります。'),b);return;}
  if(a.loading){box.append(el('p',{role:'status'},'送付先の条件を読み込んでいます。'));return;}
  if(a.error){const b=el('button',{type:'button'},'再読み込み');b.onclick=()=>{a.error='';auLoad(c);};box.append(el('p',{role:'alert'},a.error),b);return;}
  const o=a.opts,changed=()=>{if(c.note){c.note='';c.noteKind='';}nxNote();auRender(c);};
  const sel=(label,id,items,cur,on)=>{const l=el('label',{},label),s=el('select',{id});for(const[v,t] of items){const op=el('option',{value:v},t);if(v===cur)op.selected=true;s.append(op);}s.onchange=()=>{if(nx!==c)return;on(s.value);changed();};l.append(s);return l;};
  if(o.canAll)box.append(sel('対象の母集団','manual-notify-audience-scope',[['event','このイベントの参加登録者'],['all','全登録ユーザー（全体管理者だけ）']],a.scope,v=>{a.scope=v;if(v==='all'){a.role='all';a.partIds=[];}a.userIds=[];}));
  if(a.scope==='event'){
   box.append(sel('参加状況','manual-notify-audience-role',[['all','演奏・観覧のすべて'],['performer','演奏する人だけ'],['spectator','観覧だけの人']],a.partIds.length>0?'performer':a.role,v=>{a.role=v;if(v!=='performer')a.partIds=[];}));
   if(o.parts.length>0&&a.role!=='spectator'){const f=el('fieldset',{id:'manual-notify-audience-parts'});f.append(el('legend',{},'パートで絞る（選んだパートを演奏する人。複数可）'));
    for(const p of o.parts){const l=el('label',{class:'inline'}),i=el('input',{type:'checkbox',value:p.id});i.checked=a.partIds.includes(p.id);i.onchange=()=>{if(nx!==c)return;a.partIds=i.checked?[...a.partIds,p.id]:a.partIds.filter(x=>x!==p.id);if(a.partIds.length>0)a.role='performer';changed();};l.append(i,el('span',{},p.name));f.append(l);}box.append(f);}}
  if(o.operations.length>0){box.append(sel('以前の要確認通知で絞る','manual-notify-audience-from',[['','絞らない'],...o.operations.map(x=>[x.id,x.title+'（'+x.sentAt.slice(0,16).replace('T',' ')+'）'])],a.fromOp,v=>{a.fromOp=v;}));
   if(a.fromOp!=='')box.append(sel('その通知の','manual-notify-audience-from-state',[['unconfirmed','未確認の人'],...(o.operations.find(x=>x.id===a.fromOp)?.confirm==='question'?[['unanswered','未回答の人']]:[])],a.fromState,v=>{a.fromState=v;}));}
  const pl=el('label',{class:'inline'}),pi=el('input',{type:'checkbox',id:'manual-notify-audience-pick'});pi.checked=a.pickUsers;pi.onchange=()=>{if(nx!==c)return;a.pickUsers=pi.checked;if(!pi.checked)a.userIds=[];changed();};pl.append(pi,el('span',{},'個別に選ぶ'));box.append(pl);
  if(a.pickUsers){const list=(a.scope==='all'?o.allUsers:o.people)||[],f=el('fieldset',{id:'manual-notify-audience-people'});f.append(el('legend',{},'送る相手（'+list.length+'人から選ぶ'+(o.truncated?'。多いため先頭'+list.length+'人だけ':'')+'）'));
   for(const u of list){const l=el('label',{class:'inline'}),i=el('input',{type:'checkbox',value:u.id});i.checked=a.userIds.includes(u.id);i.onchange=()=>{if(nx!==c)return;a.userIds=i.checked?[...a.userIds,u.id].slice(0,200):a.userIds.filter(x=>x!==u.id);if(a.userIds.length>200)return;if(c.note){c.note='';c.noteKind='';}nxNote();};l.append(i,el('span',{},u.displayName));f.append(l);}box.append(f);}
  box.append(el('p',{class:'tiny muted'},'条件はすべて満たす人が宛先です。人数は送信前の確認画面に出ます。自動の督促はしません。'));}
 // ---- 管理者の任意通知（WP25 PR④）。イベント詳細の「参加者への通知」タブ（mockの data-ops-tab="messages"）へ、任意通知のAPIを接続する。 ----
 // GET /api/ui/events/{id}/notifications/manual（送信履歴。タブを最初に開いたときの1回だけ。定期再取得には入れない）、POST …/manual/preview（宛先人数。確認モーダルを開いたときだけ）、POST …/manual（送信）。
 // 全体管理者または担当管理者（詳細の canManage）にだけタブを出し、一般ユーザー・非担当にはタブもAPI呼出しも出さない。通知は受信箱へ届ける（メールは送らない。Pushはサーバー側の設定次第で別途送られ得る。既読・到達は保証しない）。
 // 件名（1〜80字。改行不可）・本文（1〜2000字。前後の空白を除く）を送信前に検査し、確認モーダルで宛先人数を示してから送る。requestId はクライアントで作り、同じ内容の再試行（結果不明など）だけ同じ値で再送する（サーバーが冪等に扱う）。
 // 失敗時は入力を残し、成功を応答で確認するまで成功とは表示しない。成功したら履歴へ応答から即時に反映する（履歴の再取得はしない）。入力・送信内容はこのクロージャのメモリだけに置き、DOM属性・URL・console・端末ストレージへ出さない。
 const NX_BODY=/[\u0000-\u0009\u000B-\u001F\u007F-\u009F\u00AD\u200B-\u200F\u2028-\u202E\u2060-\u206F\uFEFF]/,NX_TITLE=/[\u0000-\u001F\u007F-\u009F\u00AD\u200B-\u200F\u2028-\u202E\u2060-\u206F\uFEFF]/,NX_FIELDS=['manual-notify-title','manual-notify-body','manual-notify-force-reason'];
 const NX_FORCE_NOTICE='利用者がオプトアウトしていても送ります。実行理由は記録されます。',NX_MODES=['off','on','force'];
 const NX_INFO='宛先は、このイベントの現在の参加登録者（演奏・観覧）のうち、有効でメール確認済みの利用者です。通知は受信箱へ届けます。Push通知は下の指定に従い、受信者が端末を登録し、サイト全体のPush配信が有効な場合に限り送られます。メールは、下の指定でオンにしたときだけ、受け取りを有効にしている宛先に送られます。既読や到達は保証しません。';
 let nx=null,nxm=null;
 const nxLen=s=>[...s].length;
 function nxCheck(t,b,mode,reasonText){
  const title=String(t).trim(),body=String(b).replace(/\r\n/g,'\n').trim();
  if(title==='')return{error:'件名を入力してください。'};
  if(body==='')return{error:'本文を入力してください。'};
  if(nxLen(title)>80)return{error:'件名は80文字までです（現在'+nxLen(title)+'文字）。'};
  if(nxLen(body)>2000)return{error:'本文は2000文字までです（現在'+nxLen(body)+'文字）。'};
  if(NX_TITLE.test(title)||(title.isWellFormed&&!title.isWellFormed()))return{error:'件名に改行や使えない文字が含まれています。'};
  if(NX_BODY.test(body)||(body.isWellFormed&&!body.isWellFormed()))return{error:'本文に使えない文字が含まれています（改行は使えます）。'};
  if(mode==='force'){
   const reason=String(reasonText).trim();
   if(reason==='')return{error:'強制送信の理由を入力してください。'};
   if(nxLen(reason)>200)return{error:'強制送信の理由は200文字までです（現在'+nxLen(reason)+'文字）。'};
   if(NX_TITLE.test(reason)||(reason.isWellFormed&&!reason.isWellFormed()))return{error:'強制送信の理由に改行や使えない文字が含まれています。'};
   return{title,body,mode,reason};}
  return{title,body,mode,reason:null};}
 function nxHist(b){
  if(!ckKeys(b,'notifications,truncated')||!Array.isArray(b.notifications)||b.notifications.length>50||typeof b.truncated!=='boolean')return null;
  for(const x of b.notifications)if(!ckKeys(x,'body,confirm,confirmedCount,id,mail,pushAdmitted,pushMode,recipientCount,sentAt,title')||!['none','view','button','question'].includes(x.confirm)||!Number.isSafeInteger(x.confirmedCount)||x.confirmedCount<0||x.confirmedCount>x.recipientCount||!NX_MODES.includes(x.pushMode)||typeof x.pushAdmitted!=='boolean'||typeof x.mail!=='boolean'||x.pushMode==='off'&&x.pushAdmitted||typeof x.id!=='string'||x.id===''||x.id.length>200||typeof x.title!=='string'||x.title===''||typeof x.body!=='string'||x.body===''||!Number.isSafeInteger(x.recipientCount)||x.recipientCount<1||x.recipientCount>1000||typeof x.sentAt!=='string'||!Number.isFinite(Date.parse(x.sentAt)))return null;
  return b;}
 const nxSentOk=(b,mode,mail)=>ckKeys(b,'id,mail,pushAdmitted,pushMode,recipientCount,sentAt')&&b.pushMode===mode&&b.mail===mail&&typeof b.pushAdmitted==='boolean'&&!(mode==='off'&&b.pushAdmitted)&&typeof b.id==='string'&&b.id!==''&&b.id.length<=200&&Number.isSafeInteger(b.recipientCount)&&b.recipientCount>=1&&b.recipientCount<=1000&&typeof b.sentAt==='string'&&Number.isFinite(Date.parse(b.sentAt));
 const nxPreviewOk=b=>ckKeys(b,'recipientCount,recipientMax')&&Number.isSafeInteger(b.recipientCount)&&b.recipientCount>=0&&b.recipientCount<=100000&&Number.isSafeInteger(b.recipientMax)&&b.recipientMax>=1&&b.recipientMax<=100000;
 function nxReset(){nxClose(true);if(nx){nx.controller?.abort();nx.tab?.remove();nx.pane?.remove();nx=null;}}
 function nxHold(){if(nxm?.busy)return true;if(!nx)return false;const a=document.activeElement;if(!a||!NX_FIELDS.includes(a.id))return false;return nx.composing||Date.now()-nx.touched<EN_IDLE;}
 function nxSnap(){const a=document.activeElement;if(!nx||!a||!NX_FIELDS.includes(a.id))return null;let s=null,e=null,d='none';try{s=a.selectionStart;e=a.selectionEnd;d=a.selectionDirection||'none';}catch{}return{sel:'#'+a.id,s,e,d,nx:true};}
 function nxMount(v,options,editing,snap){
  const key=options.userId+'|'+v.id;
  if(!v.canManage){nxReset();return;}
  if(!nx||nx.key!==key){nxReset();nx={key,eventId:v.id,options,tab:null,pane:null,active:false,hidden:false,title:'',body:'',mode:'on',reason:'',mail:true,confirm:'none',questionSetId:null,au:null,nq:{sets:null,loading:false,error:'',edit:null,sheet:null},switchOn:null,switchTried:false,req:null,items:null,truncated:false,loading:false,error:false,editing:false,touched:0,composing:false,controller:null,note:'',noteKind:''};}
  const c=nx;c.options=options;c.editing=!!editing;
  if(c.hidden)return;
  nxBuild(options.app);
  if(snap&&snap.nx){const f=options.app.querySelector(snap.sel);if(f&&!f.disabled){const t=c.touched;f.focus({preventScroll:true});try{if(typeof snap.s==='number')f.setSelectionRange(snap.s,snap.e,snap.d);}catch{}c.touched=t;}}}
 function nxBuild(app){
  const c=nx,nav=app.querySelector('.event-tabs'),layout=app.querySelector('.event-layout');if(!nav||!layout)return;
  const prefix='event-'+encodeURIComponent(c.eventId),el=rqEl;
  const tab=el('button',{type:'button',role:'tab','data-ops-tab':'messages',id:prefix+'-messages-tab','aria-controls':prefix+'-messages-panel','aria-selected':'false'},'参加者への通知');tab.tabIndex=-1;
  const pane=el('section',{class:'panel operations-pane','data-ops-pane':'messages',id:prefix+'-messages-panel',role:'tabpanel','aria-labelledby':tab.id,'aria-hidden':'true'});pane.hidden=true;
  const field=(tag,id,name,label)=>{const l=el('label'),cap=el('span',{class:'compact-caption'},label),i=el(tag,{id,name,autocomplete:'off'});cap.append(el('span',{class:'field-status required'},'必須'));if(tag==='textarea')i.rows=6;i.value=id===NX_FIELDS[0]?c.title:c.body;
   for(const t of ['focus','keydown','input','compositionstart','compositionend'])i.addEventListener(t,()=>{if(nx!==c)return;if(t==='compositionstart')c.composing=true;else if(t==='compositionend')c.composing=false;c.touched=Date.now();});
   i.addEventListener('input',()=>{if(nx!==c)return;if(id===NX_FIELDS[0])c.title=i.value;else c.body=i.value;if(c.note){c.note='';c.noteKind='';}nxNote();nxCount();});
   l.append(cap,i,el('small',{class:'tiny muted',id:id+'-count'}));return l;};
  const push=el('fieldset',{id:'manual-notify-push'});push.append(el('legend',{},'Push通知'));
  for(const[value,label]of[['off','オフ（受信箱のみ。Pushは送りません）'],['on','オン（受信者の設定に従います）']]){
   const l=el('label',{class:'inline'}),r=el('input',{type:'radio',name:'manual-notify-push-mode',id:'manual-notify-push-'+value,value});r.checked=c.mode===value;
   r.addEventListener('change',()=>{if(nx!==c||!r.checked)return;c.mode=value;if(c.note){c.note='';c.noteKind='';}nxNote();nxPushPaint();});l.append(r,el('span',{},label));push.append(l);}
  const reasonWrap=el('div',{id:'manual-notify-force'}),reasonLabel=el('label'),reasonCap=el('span',{class:'compact-caption'},'強制送信の理由');reasonCap.append(el('span',{class:'field-status required'},'必須'));
  const reasonInput=el('input',{id:NX_FIELDS[2],name:'OpsForceReason',autocomplete:'off'});reasonInput.value=c.reason;
  for(const t of ['focus','keydown','input','compositionstart','compositionend'])reasonInput.addEventListener(t,()=>{if(nx!==c)return;if(t==='compositionstart')c.composing=true;else if(t==='compositionend')c.composing=false;c.touched=Date.now();});
  reasonInput.addEventListener('input',()=>{if(nx!==c)return;c.reason=reasonInput.value;if(c.note){c.note='';c.noteKind='';}nxNote();nxPushPaint();});
  reasonLabel.append(reasonCap,reasonInput,el('small',{class:'tiny muted',id:'manual-notify-force-reason-count'}));
  reasonWrap.append(reasonLabel,el('p',{class:'notice',id:'manual-notify-force-notice',role:'note'},NX_FORCE_NOTICE),el('p',{class:'tiny muted'},'端末の登録や端末の通知許可がない利用者へは、強制しても送れません。強制送信は24時間に3回までです。'));
  push.append(el('p',{class:'notice',id:'manual-notify-push-switch',role:'status'},'サイト全体のPush配信が無効（送信設定のVAPIDが未設定）のため、Pushは送られません（受信箱へは届きます）。'));
  const confirmBox=el('fieldset',{id:'manual-notify-confirm-group'});confirmBox.append(el('legend',{},'確認を求める（要確認通知）'));
  for(const [val,text] of [['none','求めない'],['view','受信箱で表示されたら確認済みにする'],['button','受け手が「確認した」ボタンを押したら確認済みにする'],['question','受け手が設問に回答して送信したら確認済みにする']]){const l=el('label',{class:'inline'}),r=el('input',{type:'radio',name:'manual-notify-confirm',value:val});r.checked=c.confirm===val;r.addEventListener('change',()=>{if(nx!==c||!r.checked)return;c.confirm=val;nqRender(c);if(val==='question'&&c.nq.sets===null&&!c.nq.loading)nqLoad(c);if(c.note){c.note='';c.noteKind='';}nxNote();});l.append(r,el('span',{},text));confirmBox.append(l);}
  confirmBox.append(el('div',{id:'manual-notify-question-box'}));
  const audienceBox=el('fieldset',{id:'manual-notify-audience-box'});
  confirmBox.append(el('p',{class:'tiny muted'},'確認の状況は、下の送信履歴の「確認」欄に人数で出ます。受信箱への通知は、確認を求める設定にかかわらず同じように届けます。'));
  const mailBox=el('fieldset',{id:'manual-notify-mail-group'});mailBox.append(el('legend',{},'メール'));
  const mailLabel=el('label',{class:'inline'}),mailInput=el('input',{type:'checkbox',id:'manual-notify-mail',name:'manual-notify-mail'});mailInput.checked=c.mail;
  mailInput.addEventListener('change',()=>{if(nx!==c)return;c.mail=mailInput.checked;if(c.note){c.note='';c.noteKind='';}nxNote();});
  mailLabel.append(mailInput,el('span',{},'メールでも送る（受信箱へは常に届けます）'));
  mailBox.append(mailLabel,el('p',{class:'tiny muted',id:'manual-notify-mail-note'},'メールは、宛先のうち「管理者からの任意通知をメールでも受け取る」を有効にしている利用者にだけ送られます（初期はオフのため、届く人が少ないことがあります）。件名と本文はそのままメールに載ります。個人情報を書かないでください。強制はPushだけに効き、メールの受け取り設定は上書きしません。'));
  const open=el('button',{type:'button',id:'manual-notify-open'},'内容を確認して送信');open.onclick=()=>nxOpen(false);if(c.editing){open.disabled=true;open.title='編集中は使用できません';}
  // T59：強制送付は送信ボタンの下のサブメニューへ置く（折りたたまない）。選ぶ指定（オフ／オン）は変えず、強制は専用ボタンの確認だけで送る。確認モーダルで対象人数の入力が要る。
  const forceMenu=el('div',{id:'manual-notify-force-menu',class:'force-menu'}),forceSummary=el('h3',{},'強制送付（受信者のPushオプトアウトを上書きする）');
  const forceOpen=el('button',{type:'button',id:'manual-notify-force-open'},'強制送付の内容を確認');forceOpen.onclick=()=>nxOpen(true);if(c.editing){forceOpen.disabled=true;forceOpen.title='編集中は使用できません';}
  
  reasonWrap.append(forceOpen);forceMenu.append(forceSummary,reasonWrap);
  const form=el('div',{id:'manual-notify-form'}),actions=el('div',{class:'actions'});actions.append(open);
  form.append(field('input',NX_FIELDS[0],'OpsSubject','件名'),field('textarea',NX_FIELDS[1],'OpsBody','本文'),confirmBox,audienceBox,mailBox,push,actions,forceMenu,el('p',{id:'manual-notify-status','aria-live':'polite'}));
  pane.append(el('h2',{},'参加者への通知'),el('p',{class:'tiny muted'},NX_INFO),el('p',{class:'tiny muted'},'開催・準備の通知ルール（ON/OFF）は「通知管理」画面で設定します。ルールがONの開催・準備の通知は、予約に基づき、端末の登録とサーバーの送信設定がある場合だけPush通知が送られます（到達は保証されません）。ここでは任意の通知を1件ずつ送ります。'),form,el('h3',{},'送信履歴'),el('div',{id:'manual-notify-history'}),el('div',{id:'manual-notify-answers'}));
  nav.append(tab);(opsLastPane(app)||layout).after(pane);c.tab=tab;c.pane=pane;
  for(const b of app.querySelectorAll('[data-event-tab]'))b.addEventListener('click',()=>{if(nx===c&&c.active)nxShow(false);});
  opsKeys(app);
  tab.onclick=()=>{nxShow(true);nxPaint();if(!c.loading&&c.items===null)nxLoad();nxSwitch();};
  nxNote();nxCount();nxPushPaint();nxPaint();nqRender(c);auRender(c);if(c.active)nxShow(true);}
 function nxShow(on){
  const c=nx;if(!c||!c.tab)return;
  if(on)opsDeactivate(c.options.app,c.tab);
  c.active=on;c.tab.classList.toggle('active',on);c.tab.setAttribute('aria-selected',String(on));c.tab.tabIndex=on?0:-1;c.pane.hidden=!on;c.pane.setAttribute('aria-hidden',String(!on));}
 function nxGone(c){const was=c.active,app=c.options.app;c.hidden=true;c.items=null;c.active=false;c.tab?.remove();c.pane?.remove();c.tab=null;c.pane=null;if(was){const m=app.querySelector('[data-event-tab="main"]');m?.click();m?.focus();}}
 function nxCount(){const c=nx;if(!c?.pane)return;const t=c.pane.querySelector('#manual-notify-title-count'),b=c.pane.querySelector('#manual-notify-body-count');if(t)t.textContent=nxLen(c.title.trim())+' / 80文字';if(b)b.textContent=nxLen(c.body.replace(/\r\n/g,'\n').trim())+' / 2000文字';}
 function nxPushPaint(){
  const c=nx;if(!c?.pane)return;const w=c.pane.querySelector('#manual-notify-force'),sw=c.pane.querySelector('#manual-notify-push-switch'),n=c.pane.querySelector('#manual-notify-force-reason-count');
  if(n)n.textContent=nxLen(c.reason.trim())+' / 200文字';if(sw)sw.hidden=!(c.switchOn===false&&true);}
 // サービス全体のPush配信の状態（VAPID設定の有無）は、全体管理者（options.isAdmin）だけが GET /api/ui/admin/push-service で1回だけ確認する。権限がない・失敗・形式違いのときは何も表示しない（無効と断定できないため）。
 async function nxSwitch(){
  const c=nx;if(!c||c.switchTried||!c.options.isAdmin)return;c.switchTried=true;
  let r;try{const res=await fetch('/api/ui/admin/push-service',{cache:'no-store',credentials:'same-origin'});r={status:res.status};if(res.status===200){const t=await res.text();const b=t.length<=1000?JSON.parse(t):null;r.data=ckKeys(b,'enabled')&&typeof b.enabled==='boolean'?b:null;}}catch{r={status:0};}
  if(nx!==c)return;if(r.status===200&&r.data){c.switchOn=r.data.enabled;nxPushPaint();}}
 function nxNote(){const c=nx;const p=c?.pane?.querySelector('#manual-notify-status');if(!p)return;p.textContent=c.note;p.className=c.noteKind==='error'?'error':'tiny muted';p.setAttribute('role',c.noteKind==='error'?'alert':'status');}
 function nxSync(){const c=nx;if(!c?.pane)return;const t=c.pane.querySelector('#'+NX_FIELDS[0]),b=c.pane.querySelector('#'+NX_FIELDS[1]),r=c.pane.querySelector('#'+NX_FIELDS[2]);if(t&&t.value!==c.title)t.value=c.title;if(b&&b.value!==c.body)b.value=c.body;if(r&&r.value!==c.reason)r.value=c.reason;for(const x of c.pane.querySelectorAll('input[name=manual-notify-push-mode]'))x.checked=x.value===c.mode;const mb=c.pane.querySelector('#manual-notify-mail');if(mb)mb.checked=c.mail;const fm=c.pane.querySelector('#manual-notify-force-menu');if(fm&&fm.open!==(c.forceMenu===true))fm.open=c.forceMenu===true;nxNote();nxCount();nxPushPaint();nxPaint();}
 const nxPushLabel=x=>x.pushMode==='off'?'オフ':(x.pushMode==='force'?'強制':'オン')+(x.pushAdmitted?'（受付済み）':'（Push未受付）');
 function nxPaint(){
  const c=nx;if(!c?.pane)return;const box=c.pane.querySelector('#manual-notify-history');if(!box)return;const el=rqEl,nodes=[];
  if(c.items===null){
   if(c.error){const b=el('button',{type:'button',id:'retry-manual-notify-history'},'再読み込み');b.onclick=()=>{if(nx===c&&!c.loading)nxLoad();};nodes.push(el('p',{role:'alert'},'送信履歴を読み込めませんでした。空とは限りません。通信状態を確認して、もう一度お試しください。'),b);}
   else nodes.push(el('p',{role:'status'},c.loading?'送信履歴を読み込んでいます。':'「参加者への通知」を開くと送信履歴を読み込みます。'));}
  else if(!c.items.length)nodes.push(el('p',{role:'status'},'送信履歴はまだありません。'));
  else{
   const wrap=el('div',{class:'table-wrap'}),table=el('table',{id:'manual-notify-table'}),head=el('thead'),hr=el('tr');for(const h of ['件名・本文','宛先','Push','メール','確認','送信日時'])hr.append(el('th',{},h));head.append(hr);table.append(head);
   const body=el('tbody');for(const x of c.items){const tr=el('tr',{'data-manual-notify-row':''}),td=el('td');td.append(el('strong',{},x.title),el('div',{style:'white-space:pre-wrap;overflow-wrap:anywhere'},x.body));tr.append(td,el('td',{},x.recipientCount+'人'),el('td',{'data-manual-notify-push':x.pushMode},nxPushLabel(x)),el('td',{'data-manual-notify-mail':String(x.mail)},x.mail?'受付済み':'送らない'),(()=>{const cf=el('td',{'data-manual-notify-confirm':x.confirm},x.confirm==='none'?'求めない':(x.confirm==='view'?'表示で既読':x.confirm==='question'?'設問へ回答':'ボタン')+'：'+x.confirmedCount+'/'+x.recipientCount+'人');if(x.confirm==='question'){const b=el('button',{type:'button','data-manual-notify-answers':x.id},'回答を見る');b.onclick=()=>nqSheet(c,x);cf.append(' ',b);}return cf;})(),el('td',{},ckDate(x.sentAt)));body.append(tr);}
   table.append(body);wrap.append(table);nodes.push(wrap);
   if(c.truncated)nodes.push(el('p',{class:'tiny muted'},'新しい順に最大50件を表示しています。'));
   nodes.push(el('p',{class:'tiny muted'},'宛先人数は送信時点の人数です。受信箱へ届けた記録で、既読や到達を示すものではありません。Pushとメールの「受付済み」は、サーバーが配信を受け付けたことだけを示し、端末・受信箱への到達は保証しません。メールは受け取りを有効にしている宛先にだけ送られます。'));}
  box.replaceChildren(...nodes);}
 async function nxLoad(){
  const c=nx;if(!c||c.loading||c.hidden)return;c.loading=true;c.error=false;c.controller=new AbortController();nxPaint();
  let r;try{const res=await fetch('/api/ui/events/'+encodeURIComponent(c.eventId)+'/notifications/manual',{cache:'no-store',credentials:'same-origin',signal:c.controller.signal});r={status:res.status};if(res.status===200){const t=await res.text();r.data=t.length<=400000?nxHist(JSON.parse(t)):null;}}catch{r={status:0};}
  if(nx!==c)return;c.loading=false;
  if(r.status===401){const o=c.options;nxReset();o.unauthorized?.();return;}
  if(r.status===403||r.status===404){nxGone(c);return;}
  if(r.status===200&&r.data){c.items=r.data.notifications;c.truncated=r.data.truncated;c.error=false;}else c.error=true;
  nxPaint();}
 function nxOpen(forced){
  const c=nx,d=document.querySelector('#dialog');if(!c||c.hidden||c.editing||!d||d.open||nxm||mnModal||scModal||cnModal||rqModal||peModal||overviewSave.busy)return;
  const v=nxCheck(c.title,c.body,forced===true?'force':c.mode,c.reason);
  if(!v.error&&c.confirm==='question'&&!c.nq.sets?.some(x=>x.id===c.questionSetId)){c.note='設問セットを選んでください（まだ無いときは「新しいセット」で作ります）。';c.noteKind='error';nxNote();return;}
  if(v.error){c.note=v.error;c.noteKind='error';nxNote();const f=c.pane.querySelector('#'+(v.error.startsWith('件名')?NX_FIELDS[0]:v.error.startsWith('強制')?NX_FIELDS[2]:NX_FIELDS[1]));f?.focus();return;}
  c.note='';c.noteKind='';nxNote();
  c.options.notice('参加者への通知の確認','');
  const m=nxm={ctx:c,title:v.title,body:v.body,mode:v.mode,mail:c.mail,confirm:c.confirm,questionSetId:c.questionSetId,audience:auWire(c),reason:v.reason,phase:'preview',count:null,max:null,busy:false,dead:false,unknown:false,error:''};
  d.dataset.manualNotify='confirm';nxFill(m);nxPreview(m);}
 function nxFill(m){
  const d=document.querySelector('#dialog');if(nxm!==m||!d?.open)return;
  const body=document.querySelector('#dialog-body'),submit=document.querySelector('#modal-submit'),cancel=document.querySelector('#cancel'),el=rqEl,nodes=[];
  document.querySelector('#modal-error').textContent=m.error;
  cancel.hidden=false;cancel.textContent='戻る';cancel.onclick=()=>{if(!m.busy)d.close();};
  document.querySelector('#dialog-title').textContent='参加者への通知の確認';
  const text=el('div',{id:'manual-notify-confirm-text'});text.append(el('strong',{},m.title),el('div',{style:'white-space:pre-wrap;overflow-wrap:anywhere'},m.body));
  let count,label,off=m.busy;
  if(m.dead){count='このイベントの通知を送れなくなりました。送信していません。';label='閉じる';}
  else if(m.phase==='preview'){count='宛先の人数を確認しています。';label='確認しています';off=true;}
  else if(m.phase==='previewFailed'){count='宛先の人数を確認できませんでした。送信していません。';label='宛先の人数を確認し直す';}
  else if(m.phase==='blocked'){count=m.count===0?'宛先がいません。送信できません。':'宛先が上限（'+m.max+'人）を超えています。送信できません。';label='閉じる';}
  else{count='宛先：'+m.count+'人（このイベントの現在の参加登録者のうち、有効でメール確認済みの利用者）';label=m.unknown?'結果を確認して再送する':m.mode==='force'?'強制して送る':'受信箱へ送る';}
  const pushText=m.mode==='off'?'Push通知：オフ（Pushは送りません。受信箱へだけ届けます）。':m.mode==='force'?'Push通知：強制。'+NX_FORCE_NOTICE+'端末の登録や端末の通知許可がない利用者へは送れません。':'Push通知：オン。受信者が端末を登録し、オプトアウトしておらず、サイト全体のPush配信が有効な場合に限り、別途送られることがあります。';
  const mailText=m.mail?'メール：送る。件名と本文がそのままメールに載ります。受け取りを有効にしている宛先にだけ届きます（強制でも上書きしません）。':'メール：送りません。';
  nodes.push(el('p',{class:'notice'},'次の内容を、宛先の受信箱へ届けます。'),text,el('p',{id:'manual-notify-confirm-push'},pushText),el('p',{id:'manual-notify-confirm-mail'},mailText));
  if(m.mode==='force')nodes.push(el('p',{id:'manual-notify-confirm-reason'},'強制の理由：'+m.reason));
  if(m.mode!=='off'&&m.ctx.switchOn===false)nodes.push(el('p',{class:'notice',id:'manual-notify-confirm-switch'},'サイト全体のPush配信が無効（送信設定のVAPIDが未設定）のため、Pushは送られません（受信箱へは届きます）。'));
  nodes.push(el('p',{id:'manual-notify-count',role:'status'},count),el('p',{class:'tiny muted'},'受信箱へは常に届けます。既読や到達は保証しません。人数は確認時点のもので、送信時に改めて決まります。'));
  // T59（Q13=A）：強制送付は、対象人数（オプトアウトした人を含む宛先全員）と同じ数字を入力しないと送れない。
  const needCount=m.mode==='force'&&m.phase==='ready'&&!m.dead;
  if(needCount){const l=el('label'),cap=el('span',{class:'compact-caption'},'対象人数（'+m.count+'人。Pushをオプトアウトした人を含みます）と同じ数字を入力');cap.append(el('span',{class:'field-status required'},'必須'));
   const inp=el('input',{id:'manual-notify-force-count',name:'OpsForceCount',inputmode:'numeric',autocomplete:'off'});inp.value=m.typed||'';inp.disabled=m.busy;
   inp.addEventListener('input',()=>{if(nxm!==m)return;m.typed=inp.value;submit.disabled=m.busy||inp.value.trim()!==String(m.count);});l.append(cap,inp);nodes.push(l);off=off||m.typed===undefined||m.typed.trim()!==String(m.count);}
  body.replaceChildren(...nodes);submit.textContent=label;submit.disabled=off;cancel.disabled=m.busy;document.querySelector('#modal-form')?.setAttribute('aria-busy',String(m.busy));}
 async function nxPreview(m){
  const c=m.ctx;if(nxm!==m||nx!==c)return;m.error='';m.busy=true;m.phase='preview';nxFill(m);
  let r;try{r=await overviewSend(c.eventId,JSON.stringify(m.audience?{audience:m.audience}:{}),'notifications/manual/preview',{});}catch{r={status:0};}
  if(nxm!==m||nx!==c)return;m.busy=false;const b=r.body;
  if(r.status===401){c.options.unauthorized?.();return;}
  if(r.status===404){m.dead=true;nxFill(m);return;}
  if(r.status===200&&nxPreviewOk(b)){m.count=b.recipientCount;m.max=b.recipientMax;m.phase=b.recipientCount===0||b.recipientCount>b.recipientMax?'blocked':'ready';nxFill(m);return;}
  m.phase='previewFailed';m.error=r.status===429?'人数の確認が多すぎます。しばらく待ってからもう一度お試しください。送信していません。':SC_FAIL[r.status]?SC_FAIL[r.status]+'送信していません。':'宛先の人数を確認できませんでした。送信していません。';nxFill(m);}
 function nxSubmit(){
  const m=nxm;if(!m||m.busy)return;
  if(m.dead||m.phase==='blocked'){document.querySelector('#dialog').close();return;}
  if(m.phase==='previewFailed'){nxPreview(m);return;}
  if(m.phase==='ready'){if(m.mode==='force'&&(m.typed||'').trim()!==String(m.count))return;nxSend(m);}}
 // 送信本文。確認方法が none のときは confirm を載せない（従来と同じ形）。
 const nxPayload=(m,id)=>{const b=m.mode==='force'?{title:m.title,body:m.body,requestId:id,pushMode:m.mode,mail:m.mail,forceReason:m.reason}:{title:m.title,body:m.body,requestId:id,pushMode:m.mode,mail:m.mail};if(m.confirm!=='none')b.confirm=m.confirm;if(m.confirm==='question')b.questionSetId=m.questionSetId;if(m.audience)b.audience=m.audience;return b;};
 async function nxSend(m){
  const c=m.ctx;if(nxm!==m||nx!==c||m.busy)return;
  if(!c.req||c.req.title!==m.title||c.req.body!==m.body||c.req.mode!==m.mode||c.req.mail!==m.mail||c.req.reason!==m.reason||c.req.confirm!==m.confirm||c.req.questionSetId!==m.questionSetId)c.req={id:crypto.randomUUID(),title:m.title,body:m.body,mode:m.mode,mail:m.mail,confirm:m.confirm,questionSetId:m.questionSetId,reason:m.reason};
  const id=c.req.id;m.error='';m.busy=true;nxFill(m);
  let r;try{r=await overviewSend(c.eventId,JSON.stringify(nxPayload(m,id)),'notifications/manual',{});}catch{r={status:0};}
  if(nxm!==m||nx!==c)return;m.busy=false;const b=r.body,code=b&&typeof b.code==='string'?b.code:'';
  if(r.status===200&&nxSentOk(b,m.mode,m.mail)){
   c.req=null;c.title='';c.body='';c.reason='';c.mode='on';c.forceMenu=false;c.mail=true;c.confirm='none';c.questionSetId=null;c.au=auNew();c.note='受信箱へ届けました（'+b.recipientCount+'人）。'+(b.pushMode==='off'?'Pushは送りません（オフ）。':b.pushAdmitted?'Pushの配信を受け付けました（端末への到達は保証しません）。':'Pushの配信は受け付けていません（サイト全体のPush配信が停止中などの場合）。')+(b.mail?'メールの配信を受け付けました（受け取りを有効にしている宛先にだけ送られます。到達は保証しません）。':'メールは送りません。');c.noteKind='ok';
   if(c.items!==null){c.items=[{id:b.id,title:m.title,body:m.body,recipientCount:b.recipientCount,sentAt:b.sentAt,pushMode:b.pushMode,pushAdmitted:b.pushAdmitted,mail:b.mail,confirm:m.confirm,confirmedCount:0},...c.items.filter(x=>x.id!==b.id)];if(c.items.length>50){c.items.length=50;c.truncated=true;}}
   nxClose(true);nxSync();toast(b.recipientCount+'人の受信箱へ届けました');if(c.items===null&&!c.loading)nxLoad();return;}
  if(r.status===401){c.options.unauthorized?.();return;}
  if(r.status===404){m.dead=true;nxFill(m);return;}
  if(r.status===400){if(code==='noRecipients'){m.count=0;m.phase='blocked';m.error='';}else m.error='入力内容を受け付けられませんでした（件名1〜80文字・本文1〜2000文字。使えない制御文字は含められません）。送信していません。入力は残してあります。';nxFill(m);return;}
  if(r.status===409){
   if(code==='recipientLimit'){m.phase='blocked';m.count=Math.max(m.count??0,1001);m.max=m.max??1000;m.error='';nxFill(m);return;}
   if(code==='requestId'){c.req=null;m.error='送信番号が重複しました。送信していません。もう一度「受信箱へ送る」を押してください（新しい送信番号を使います）。';nxFill(m);return;}}
  if(r.status===429&&code==='forceLimit'){m.error='強制送信は24時間に3回までです。送信していません。Pushを強制しない設定にするか、時間をおいてお試しください。入力は残してあります。';nxFill(m);return;}
  if(r.status===429){m.error='送信回数が多すぎます。しばらく待ってからもう一度お試しください。送信していません。入力は残してあります。';nxFill(m);return;}
  if(SC_FAIL[r.status]){m.error=SC_FAIL[r.status]+'送信していません。';nxFill(m);return;}
  m.unknown=true;m.error=(r.status===500?'サーバーでエラーが発生しました。':r.status===0?'通信できませんでした。':'サーバーの応答を確認できませんでした。')+'送信されたかどうかを確認できません。もう一度押すと同じ送信番号で再送します（二重には送られません）。入力は残してあります。';nxFill(m);}
 function nxClose(quiet){
  const m=nxm;nxm=null;if(!m)return;
  const d=document.querySelector('#dialog'),cancel=document.querySelector('#cancel'),submit=document.querySelector('#modal-submit');
  if(d){delete d.dataset.manualNotify;if(d.open)d.close();}
  if(cancel){cancel.onclick=null;cancel.disabled=false;}if(submit)submit.disabled=false;document.querySelector('#modal-form')?.removeAttribute('aria-busy');
  if(nx===m.ctx&&nx.pane?.isConnected&&!m.dead)document.querySelector('#manual-notify-open')?.focus();
  if(m.dead&&!quiet){const c=m.ctx;if(nx===c)nxGone(c);m.ctx.options.overviewSaved?.();}}
 window.addEventListener('pagehide',()=>nxReset());
 window.addEventListener('hashchange',()=>{if(nx&&location.hash.split('?')[0]!=='#/events/'+encodeURIComponent(nx.eventId))nxReset();});
 // ---- 日次バックアップの管理（PR6）。イベント詳細の運営タブ（mockの data-ops-tab 規約と同じDOM）へ「バックアップ」タブを足し、既存の製品APIへ接続する。 ----
 // mockに無い追加（wwwroot は変更しない。docs/ui/BACKUP-SCREEN-CONNECTION.ja.md）。タブは、GET /api/ui/admin/backup-runs が 200 かつ state が idle／running のときだけ出す。
 // 一般ユーザー・非担当は canManage が偽なのでタブもAPI呼出しも無い。バックアップ先が未構成（disabled・503）・権限なし（403）・404 のときはタブを出さない（未接続を成功・待機に見せない）。
 // 時刻設定（GET／POST /api/ui/admin/backup-schedule）は全体管理者（options.isAdmin）だけが、タブを最初に開いたときに読む。担当管理者には読取・編集とも出さない。
 // 手動実行（POST /api/ui/admin/backup-runs）は全体管理者と担当管理者。クールダウン10分・冪等（同じ内容の再試行は同じ operationId）・結果は固定語を日本語にして出す。削除・復元・自動の停止の操作は置かない。
 // 保管中の一覧と自動バックアップの最終結果は GET /api/ui/admin/backups（docs/ui/BACKUP-LIST-CONNECTION.ja.md。専用窓 sem-backup-state）から読む。読むのは、タブを初めて開いたとき（以後は約60秒を過ぎて開き直したとき）・「再読み込み」・手動実行の完了後だけで、イベント詳細を開くたびには読まない。
 // nextAuto は全体管理者の応答にだけあり、あれば「次回の自動実行」へ使う（時刻設定の読取とは別に計算しない）。担当管理者の応答にはキーが無く「全体管理者が設定します」のまま。失敗・未構成・形式違いを成功や「なし」に見せない。
 // 秘密値・パス・メール・コピー名はDTOに無く、画面・ログにも出さない。入力は閉じたクロージャのメモリだけに置く。
 const BK_WORDS={ok:'成功',space:'失敗（保存先の空き容量が足りません）',copy:'失敗（コピーを作れませんでした）',verify:'失敗（作成後の検証に通りませんでした）',mark:'失敗（完了の記録を残せませんでした）',cancelled:'中断（アプリの停止などで途中で止まりました）',unavailable:'失敗（バックアップ先に書き込めません）',failed:'失敗'};
 const BK_THROTTLE='操作が多すぎます。しばらく待ってからもう一度お試しください。',BK_FAIL='通信できませんでした。通信状態を確認して、もう一度お試しください。';
 let bk=null,bkTick=0,bkSess=null;
 // 状態の取得結果（タブの可否・状態・冷却）は、同じ利用者の間はこのページの中（メモリだけ。Web Storage には置かない）で使い回し、イベント詳細を開き直すたびには読まない。
 // 取り直すのは、ページの再読み込み・別の利用者・失効（401）・実行中（running）だったとき・再読み込みボタン・手動実行／状態の再確認のときだけ。権限は実行・時刻APIがその都度サーバーで確認する。
 const bkInt=(v,lo,hi)=>Number.isSafeInteger(v)&&v>=lo&&v<=hi;
 const bkWord=v=>typeof v==='string'&&Object.hasOwn(BK_WORDS,v);
 const bkManualOk=m=>ckKeys(m,'at,bytes,name,result,seconds')&&bkInt(m.at,0,4102444800)&&(m.name===null||typeof m.name==='string'&&m.name.length<=100)&&(m.bytes===null||bkInt(m.bytes,0,Number.MAX_SAFE_INTEGER))&&(m.seconds===null||Number.isFinite(m.seconds)&&m.seconds>=0&&m.seconds<=86400)&&bkWord(m.result);
 const bkRunsOk=b=>ckKeys(b,'cooldownRemainingSeconds,lastManual,state')&&['disabled','idle','running'].includes(b.state)&&bkInt(b.cooldownRemainingSeconds,0,86400)&&(b.lastManual===null||bkManualOk(b.lastManual));
 const bkDoneOk=b=>ckKeys(b,'at,bytes,name,result,seconds,state')&&b.state==='completed'&&b.result==='ok'&&bkManualOk({at:b.at,bytes:b.bytes,name:b.name,result:b.result,seconds:b.seconds});
 const bkFailedOk=b=>ckKeys(b,'at,code,error,result,state')&&b.state==='failed'&&bkWord(b.result)&&b.result!=='ok'&&bkInt(b.at,0,4102444800);
 // 次回の自動実行（目安）：JSTの設定時刻が今日これから来るなら今日、過ぎていれば明日。当日分が作成済み・起動直後・失敗後の再試行などで実際は前後し得る。
 const bkAt=s=>ckDate(new Date(s*1000).toISOString())+'（JST）';
 const bkBytes=b=>b>=1048576?(b/1048576).toFixed(1)+' MB':b===0?'0 B':Math.max(1,Math.round(b/1024))+' KB';
 // 保管一覧（GET /api/ui/admin/backups）。キー・型・範囲を確かめ、外れたら形式違い（失敗）として扱う。nextAuto は全体管理者の応答にだけある。
 const BK_LIST_TTL=60000;
 async function bkFetch(path,body,signal,limit=65536){
  try{
   const init={cache:'no-store',credentials:'same-origin',signal};
   if(body!==undefined){const t=await fetch('/api/auth/csrf',{cache:'no-store',credentials:'same-origin',signal});if(t.status===401)return{status:401};if(!t.ok)return{status:0};const j=await t.json();if(typeof j?.token!=='string')return{status:0};init.method='POST';init.headers={'Content-Type':'application/json','X-CSRF-TOKEN':j.token};init.body=JSON.stringify(body);}
   const res=await fetch(path,init);let parsed=null;try{const t=await res.text();parsed=t.length<=limit?JSON.parse(t):null;}catch{parsed=null;}return{status:res.status,body:parsed};
  }catch{return{status:0};}}
 function bkReset(drop){clearInterval(bkTick);bkTick=0;if(bk){bkSess=drop||!(bk.hidden||bk.runs&&bk.runs.state!=='running')?null:{user:bk.user,hidden:bk.hidden,runs:bk.runs,cooldownUntil:bk.cooldownUntil};bk.controller.abort();clearInterval(bk.poll);bk.tab?.remove();bk.pane?.remove();bk=null;}}
 function bkHold(){if(!bk)return false;return !!(bk.runBusy||bk.sn?.runBusy||bk.sn?.takeBusy);}
 function bkSnap(){return null;}
 function bkMount(v,options,editing,snap){
  const key=options.userId+'|'+v.id;
  if(!v.canManage){bkReset();return;}
  if(!bk||bk.key!==key){bkReset();const hit=bkSess&&bkSess.user===options.userId?bkSess:null;bk={key,user:options.userId,eventId:v.id,options,tab:null,pane:null,active:false,hidden:hit?hit.hidden:false,runs:hit?hit.runs:null,probing:false,probeError:false,controller:new AbortController(),poll:0,polls:0,stale:false,runBusy:false,runOp:null,runNote:'',runKind:'',cooldownUntil:hit?hit.cooldownUntil:0,touched:0};}
  const c=bk;c.options=options;if(c.hidden)return;
  if(c.runs===null&&!c.probing&&!c.probeError)bkProbe();
  if(c.runs!==null||c.probeError){bkBuild(options.app);if(snap&&snap.bk){const f=options.app.querySelector(snap.sel);if(f){const t=c.touched;f.focus({preventScroll:true});c.touched=t;}}}}
 function bkGone(c){const was=c.active,app=c.options.app;c.hidden=true;c.active=false;clearInterval(c.poll);c.poll=0;c.tab?.remove();c.pane?.remove();c.tab=null;c.pane=null;if(was){const m=app.querySelector('[data-event-tab="main"]');m?.click();m?.focus();}}
 async function bkProbe(){
  const c=bk;if(!c||c.probing)return;c.probing=true;c.probeError=false;
  const r=await bkFetch('/api/ui/admin/backup-runs',undefined,c.controller.signal);
  if(bk!==c)return;c.probing=false;
  if(r.status===401){const o=c.options;bkReset(true);o.unauthorized?.();return;}
  if(r.status===403||r.status===404){bkGone(c);return;}
  if(r.status===200&&bkRunsOk(r.body)){if(r.body.state==='disabled'){bkGone(c);return;}bkApply(c,r.body);}
  else c.probeError=true;
  bkBuild(c.options.app);bkPaint();}
 function bkApply(c,b){c.runs=b;c.cooldownUntil=b.cooldownRemainingSeconds>0?Date.now()+b.cooldownRemainingSeconds*1000:0;if(b.state==='running')bkWatch(c);else{clearInterval(c.poll);c.poll=0;}}
 // 実行中（202・再読込直後）は、完了を数秒おきに GET で確かめる。上限（約6分）を超えたら止めて、確認できていないことを示す。
 function bkWatch(c){if(c.poll)return;c.polls=0;c.poll=setInterval(async()=>{
  if(bk!==c){clearInterval(c.poll);c.poll=0;return;}
  if(++c.polls>120){clearInterval(c.poll);c.poll=0;c.runNote='実行の完了をまだ確認できていません。しばらくしてから「状態を再確認」を押してください。';c.runKind='error';c.stale=true;bkPaint();return;}
  await bkRefresh(c,true);},3000);}
 async function bkRefresh(c,quiet){
  const r=await bkFetch('/api/ui/admin/backup-runs',undefined,c.controller.signal);if(bk!==c)return;
  if(r.status===401){const o=c.options;bkReset(true);o.unauthorized?.();return;}
  if(r.status===403||r.status===404){bkGone(c);return;}
  if(r.status===200&&bkRunsOk(r.body)&&r.body.state!=='disabled'){const was=c.runs?.state;bkApply(c,r.body);c.stale=false;if(was==='running'&&r.body.state==='idle'){const m=r.body.lastManual;c.runNote=m&&m.result==='ok'?'バックアップを作成しました（検証済み）。':'バックアップは完了しましたが、成功を確認できませんでした：'+(m?BK_WORDS[m.result]:'結果の記録がありません')+'。';c.runKind=m&&m.result==='ok'?'ok':'error';bkPaint();return;}bkPaint();return;}
  if(!quiet){c.runNote='状態を確認できませんでした。通信状態を確認して、もう一度お試しください。';c.runKind='error';bkPaint();}}
 function bkBuild(app){
  const c=bk,nav=app.querySelector('.event-tabs'),layout=app.querySelector('.event-layout');if(!c||!nav||!layout||c.tab?.isConnected&&c.pane?.isConnected)return;
  const prefix='event-'+encodeURIComponent(c.eventId),el=rqEl;
  const tab=el('button',{type:'button',role:'tab','data-ops-tab':'backup',id:prefix+'-backup-tab','aria-controls':prefix+'-backup-panel','aria-selected':'false'},'バックアップ');tab.tabIndex=-1;
  const pane=el('section',{class:'panel operations-pane','data-ops-pane':'backup',id:prefix+'-backup-panel',role:'tabpanel','aria-labelledby':tab.id,'aria-hidden':'true'});pane.hidden=true;
  nav.append(tab);(opsLastPane(app)||layout).after(pane);c.tab=tab;c.pane=pane;
  for(const b of app.querySelectorAll('[data-event-tab]'))b.addEventListener('click',()=>{if(bk===c&&c.active)bkShow(false);});
  opsKeys(app);
  tab.onclick=()=>{bkShow(true);const sc=snBox(c)&&c.sn;if(!sc.listBusy&&!sc.runBusy&&(sc.listState==='idle'||sc.listState==='ready'&&Date.now()-sc.listAt>BK_LIST_TTL))snLoad(c);};
  bkPaint();if(c.active)bkShow(true);}
 function bkShow(on){
  const c=bk;if(!c||!c.tab)return;
  if(on)opsDeactivate(c.options.app,c.tab);
  c.active=on;c.tab.classList.toggle('active',on);c.tab.setAttribute('aria-selected',String(on));c.tab.tabIndex=on?0:-1;c.pane.hidden=!on;c.pane.setAttribute('aria-hidden',String(!on));}
 // ---- このイベントのスナップショットとロールバック（T57 PR④。docs/runtime/EVENT-BACKUP-ROLLBACK-DESIGN.ja.md 12章・EVENT-ROLLBACK-EXECUTE-DESIGN.ja.md）。 ----
 // 「バックアップ」タブの末尾の区画。API：GET／POST /api/ui/events/{id}/snapshots、POST …/rollback-previews、…/rollback-reauth-options、…/rollbacks。
 // 実行系（再認証のoptionsと実行）は EventRollbackExecuteEnabled（既定 false）の間、サーバーが404を返す。404は「失敗」ではなく「無効（または権限なし）」として表示し、実行済みに見せない。
 // 影響ユーザーにメールアドレスは含まれない（表示名だけ）。外部の値はすべて textContent で出す。入力・選択・操作番号は閉じたクロージャのメモリだけに置く（Web Storage には置かない）。
 const SN_KIND={auto:'自動',manual:'手動',prerb:'直前の退避'};
 const SN_ERR='スナップショットの一覧を読み込めませんでした。ないとは限りません。通信状態を確認して、もう一度お試しください。';
 const SN_OFF='ロールバックは現在無効です。サーバーの設定で実行が有効になっていないか、このイベントを扱う権限がありません。何も実行していません。';
 const SN_TAKE_CODE={busy:'別のバックアップを実行中です。終わってから、もう一度お試しください。保存していません。',operationId:'この操作番号は別の内容で使用済みです。保存していません。もう一度押すと新しい操作として扱います。',cooldown:'このイベントのスナップショットは1分に1件までです。保存していません。',disabled:'バックアップ先が設定されていません。保存していません。',unavailable:'バックアップ先を使用できません。保存していません。',reason:'理由を確認してください。保存していません。'};
 const SN_RUN_CODE={busy:'別のバックアップまたはロールバックを実行中です。何も実行していません。しばらくしてから、もう一度お試しください。',operationId:'この操作番号は別の内容で使用済みです。何も実行していません。もう一度「影響を確認」から始めてください。',incompatible:'このスナップショットは、取ったあとに保存の形が変わったため戻せません。何も実行していません。',conflict:'現在のイベントの内容と衝突するため、戻せませんでした。何も実行していません。',
  'too-many-users':'影響を受ける人が多すぎるため戻せません。何も実行していません。','reception-exists':'このイベントには受付（チェックイン）の記録があるため戻せません。何も実行していません。',disabled:'バックアップ先が設定されていません。何も実行していません。',unavailable:'バックアップ先を使用できません。何も実行していません。',
  'reauth-locked':'本人確認の失敗が続いたため、しばらくロックされています。時間をおいて、もう一度お試しください。何も実行していません。',reauthentication:'パスキーの本人確認を確認できませんでした。何も実行していません。もう一度お試しください。',checks:'確認の内容がプレビューと一致しません。何も実行していません。もう一度「影響を確認」からやり直してください。',
  space:'失敗しました（保存先の空き容量が足りません）。戻していません。',copy:'失敗しました（直前の状態を退避できませんでした）。戻していません。',verify:'失敗しました（退避の検証に通りませんでした）。戻していません。',mark:'失敗しました（完了の記録を残せませんでした）。戻していません。','remnant-limit':'失敗しました（作成途中の退避が残っています）。戻していません。',failed:'ロールバックに失敗しました。戻していません。時間をおいて、もう一度お試しください。'};
 const SN_NOTIFY={queued:'影響を受けた人への知らせ（受信箱・Push・メール）を積みました。積んだだけで、送信の完了や到達を意味しません。',
  'not-required':'知らせる相手がいなかったため、通知は積んでいません。','not-connected':'通知を積めませんでした。影響を受けた人へは知らせが送られていません。必要なら別の手段で知らせてください。'};
 const SN_HEX=(v,n)=>typeof v==='string'&&v.length===n&&/^[0-9a-f]+$/.test(v);
 const snItemOk=i=>ckKeys(i,'at,bytes,kind,reason,restorable,snapshotId,takenBy')&&SN_HEX(i.snapshotId,32)&&Object.hasOwn(SN_KIND,i.kind)&&bkInt(i.at,0,4102444800)&&typeof i.restorable==='boolean'&&(i.reason===null||typeof i.reason==='string'&&i.reason.length<=1000)&&(i.takenBy===null||typeof i.takenBy==='string'&&i.takenBy.length<=1000)&&(i.bytes===null||bkInt(i.bytes,0,Number.MAX_SAFE_INTEGER));
 const snListOk=b=>ckKeys(b,'snapshots,state,truncated')&&['disabled','unavailable','idle','busy'].includes(b.state)&&Array.isArray(b.snapshots)&&b.snapshots.length<=1000&&b.snapshots.every(snItemOk)&&typeof b.truncated==='boolean';
 const snSlotOk=s=>ckKeys(s,'kind,part,phase,song')&&(s.kind==='part'||s.kind==='spectator')&&['part','phase','song'].every(k=>s[k]===null||typeof s[k]==='string'&&s[k].length<=1000);
 const snUserOk=u=>ckKeys(u,'after,before,change,changeHash,displayName,key,profileId,status')&&SN_HEX(u.key,32)&&SN_HEX(u.changeHash,64)&&['added','removed','changed'].includes(u.change)&&['active','disabled','missing'].includes(u.status)&&typeof u.profileId==='string'&&(u.displayName===null||typeof u.displayName==='string'&&u.displayName.length<=1000)&&[u.before,u.after].every(a=>Array.isArray(a)&&a.length<=200&&a.every(snSlotOk));
 const snPreviewOk=b=>ckKeys(b,'counts,keptTables,previewFingerprint,snapshot,users')&&Array.isArray(b.keptTables)&&b.keptTables.length<=10&&b.keptTables.every(x=>typeof x==='string'&&x.length<=40)&&SN_HEX(b.previewFingerprint,64)&&snItemOk(b.snapshot)&&Array.isArray(b.users)&&b.users.length<=2000&&b.users.every(snUserOk)&&new Set(b.users.map(u=>u.key)).size===b.users.length&&ckKeys(b.counts,'answersChangedUsers,commentsAdded,commentsChanged,commentsRemoved,songsAdded,songsRemoved,users')&&Object.values(b.counts).every(n=>bkInt(n,0,1000000));
 const snDoneOk=b=>ckKeys(b,'replayed,rollback,state')&&b.state==='completed'&&typeof b.replayed==='boolean'&&ckKeys(b.rollback,'affectedUsers,at,counts,notification,operationId,preRollback,snapshot')&&bkInt(b.rollback.affectedUsers,0,1000000)&&bkInt(b.rollback.at,0,4102444800)&&ckKeys(b.rollback.notification,'state')&&Object.hasOwn(SN_NOTIFY,b.rollback.notification.state)&&ckKeys(b.rollback.preRollback,'at,snapshotId')&&ckKeys(b.rollback.snapshot,'at,kind,snapshotId')&&ckKeys(b.rollback.counts,'answersChangedUsers,commentsAdded,commentsChanged,commentsRemoved,songsAdded,songsRemoved,users');
 const snReasonOk=t=>{const s=t.trim();return s.length>0&&[...s].length<=200&&!/[\u0000-\u001f\u007f-\u009f]/.test(s);};
 const snSlot=s=>s.kind==='spectator'?'観覧'+(s.phase?'（'+s.phase+'）':''):(s.song||'（曲名なし）')+'・'+(s.part||'（パートなし）')+(s.phase?'（'+s.phase+'）':'');
 const snSlots=a=>a.length?a.map(snSlot).join('、'):'なし';
 const SN_CHANGE={added:'参加登録が増えます',removed:'参加登録が減ります',changed:'参加登録が入れ替わります'};
 const snBase=c=>'/api/ui/events/'+encodeURIComponent(c.eventId);
 const snInit=()=>({list:null,listState:'idle',listAt:0,listBusy:false,takeReason:'',takeOp:null,takeSig:'',takeBusy:false,takeNote:'',takeKind:'',pv:null,runBusy:false,runNote:'',runKind:'',off:false,done:null,focus:null,box:null});
 function snBox(c){const s=c.sn||(c.sn=snInit());if(!s.box){s.box=rqEl('div',{id:'snapshot-section'});snPaint(c);}return s.box;}
 async function snLoad(c){
  const s=c.sn;if(!s||s.listBusy)return;s.listBusy=true;s.listState='loading';snPaint(c);
  const r=await bkFetch(snBase(c)+'/snapshots',undefined,c.controller.signal);if(bk!==c)return;
  s.listBusy=false;
  if(r.status===401){const o=c.options;bkReset(true);o.unauthorized?.();return;}
  if(r.status===200&&snListOk(r.body)){s.list=r.body;s.listState='ready';s.listAt=Date.now();}
  else{s.list=null;s.listAt=0;s.listState=r.status===403||r.status===404?'forbidden':r.status===429?'throttled':'error';}
  snPaint(c);}
 function snFail(c,r){if(r.status===401){const o=c.options;bkReset(true);o.unauthorized?.();return true;}return false;}
 async function snTake(c){
  const s=c.sn;if(!s||s.takeBusy||s.runBusy||!snReasonOk(s.takeReason))return;
  const reason=s.takeReason.trim();if(!s.takeOp||s.takeSig!==reason){s.takeOp=crypto.randomUUID();s.takeSig=reason;}
  s.takeBusy=true;s.takeNote='';s.takeKind='';snPaint(c);
  const r=await bkFetch(snBase(c)+'/snapshots',{operationId:s.takeOp,reason},c.controller.signal);if(bk!==c)return;
  s.takeBusy=false;if(snFail(c,r))return;const b=r.body,code=b&&typeof b.code==='string'?b.code:'';
  const end=(note,kind,clear)=>{if(clear){s.takeOp=null;s.takeSig='';}s.takeNote=note;s.takeKind=kind;s.focus='snap-take-note';snPaint(c);};
  if(r.status===200&&b&&b.state==='completed'&&snItemOk(b.snapshot)&&typeof b.replayed==='boolean'){s.takeOp=null;s.takeSig='';s.takeReason='';s.takeNote=(b.replayed?'同じ操作として記録済みです（二重には保存していません）。':'今の状態を保存しました（検証済み）。')+'一覧に追加しました。';s.takeKind='ok';s.focus='snap-take-note';snPaint(c);toast('スナップショットを保存しました');snLoad(c);return;}
  if(r.status===404){end('このイベントのスナップショットを扱う権限がありません。保存していません。','error',true);return;}
  if(r.status===429)return end((code==='cooldown'?SN_TAKE_CODE.cooldown:BK_THROTTLE+'保存していません。'),'error',false);
  if(r.status===400)return end(SN_TAKE_CODE.reason,'error',true);
  if((r.status===409||r.status===503)&&Object.hasOwn(SN_TAKE_CODE,code))return end(SN_TAKE_CODE[code],'error',code==='operationId');
  if(r.status===500&&b&&b.state==='failed'){const w={space:'保存先の空き容量が足りません',copy:'コピーを作れませんでした',verify:'作成後の検証に通りませんでした',mark:'完了の記録を残せませんでした','remnant-limit':'作成途中の残りが多すぎます',audit:'監査の記録を残せませんでした'}[code]||'処理できませんでした';return end('保存に失敗しました（'+w+'）。時間をおいて、もう一度お試しください。','error',true);}
  end((r.status===0?BK_FAIL:'サーバーの応答を確認できませんでした。')+'保存されたかどうかを確認できません。もう一度押すと同じ操作として再送します（二重には保存されません）。入力は残してあります。','error',false);}
 async function snPreview(c,item){
  const s=c.sn;if(!s||s.runBusy||s.takeBusy)return;
  s.done=null;s.runNote='';s.runKind='';s.pv={snapshot:item,state:'loading',note:'',fp:'',users:[],counts:null,checked:new Set(),reason:s.pv&&s.pv.snapshot.snapshotId===item.snapshotId?s.pv.reason:'',op:null,opSig:'',confirm:false};s.focus='snap-preview-title';snPaint(c);
  const p=s.pv,r=await bkFetch(snBase(c)+'/rollback-previews',{snapshotId:item.snapshotId},c.controller.signal,4194304);if(bk!==c||s.pv!==p)return;
  if(snFail(c,r))return;const b=r.body,code=b&&typeof b.code==='string'?b.code:'';
  if(r.status===200&&snPreviewOk(b)&&b.snapshot.snapshotId===item.snapshotId){p.state='ready';p.fp=b.previewFingerprint;p.users=b.users;p.counts=b.counts;p.kept=b.keptTables;}
  else if(r.status===409&&code==='reception-exists'){p.state='blocked';p.note=SN_RUN_CODE['reception-exists'];}
  else if(r.status===409&&code==='incompatible'){p.state='blocked';p.note=SN_RUN_CODE.incompatible;}
  else if(r.status===503){p.state='blocked';p.note='バックアップ先を使用できません。影響を確認できませんでした。';}
  else if(r.status===404){p.state='blocked';p.note='このスナップショットまたはイベントを扱う権限がありません。影響を確認できませんでした。';}
  else{p.state='error';p.note=r.status===429?BK_THROTTLE:r.status===0?BK_FAIL:'影響を確認できませんでした。変更はありません。もう一度お試しください。';}
  snPaint(c);}
 // 実行：パスキー再認証のoptions→navigator.credentials.get（UV必須はサーバーが要求）→実行API。操作番号は同じ内容の間は固定し、結果が不明なときの再送を冪等にする（再認証は毎回やり直す）。
 async function snRun(c){
  const s=c.sn,p=s&&s.pv;if(!s||!p||p.state!=='ready'||s.runBusy||s.takeBusy||p.users.some(u=>!p.checked.has(u.key))||!snReasonOk(p.reason))return;
  const sup=window.isSecureContext&&!!window.PublicKeyCredential&&typeof PublicKeyCredential.parseRequestOptionsFromJSON==='function';
  const end=(note,kind)=>{s.runBusy=false;s.runNote=note;s.runKind=kind;p.confirm=false;s.focus='snap-run-note';snPaint(c);};
  if(!sup)return end('この端末・ブラウザーではパスキーの本人確認を使えないため、実行できません。何も実行していません。','error');
  const reason=p.reason.trim(),sig=p.snapshot.snapshotId+'|'+p.fp+'|'+reason;if(!p.op||p.opSig!==sig){p.op=crypto.randomUUID();p.opSig=sig;}
  const ident={operationId:p.op,snapshotId:p.snapshot.snapshotId,previewFingerprint:p.fp};
  s.runBusy=true;s.runNote='パスキーで本人確認をします。ブラウザーの案内に従ってください。';s.runKind='';p.confirm=false;snPaint(c);
  const o=await bkFetch(snBase(c)+'/rollback-reauth-options',ident,c.controller.signal);if(bk!==c)return;
  if(snFail(c,o))return;const ob=o.body,oc=ob&&typeof ob.code==='string'?ob.code:'';
  if(o.status===404){s.off=true;p.op=null;return end(SN_OFF,'error');}
  if(o.status===429)return end(oc==='reauth-locked'?SN_RUN_CODE['reauth-locked']:BK_THROTTLE+'何も実行していません。','error');
  if(o.status===503)return end(SN_RUN_CODE[oc==='unavailable'?'unavailable':'disabled'],'error');
  if(o.status===400){p.op=null;return end('入力を受け付けられませんでした。何も実行していません。もう一度「影響を確認」からやり直してください。','error');}
  if(!(o.status===200&&ckKeys(ob,'expiresAt,options')&&ob.options&&typeof ob.options==='object'))return end((o.status===0?BK_FAIL:'サーバーの応答を確認できませんでした。')+'何も実行していません。もう一度お試しください。','error');
  let credential;
  try{credential=await navigator.credentials.get({publicKey:PublicKeyCredential.parseRequestOptionsFromJSON(ob.options),signal:c.controller.signal});}
  catch(e){if(bk!==c)return;return end('本人確認を完了できなかったため、実行していません。もう一度お試しください。','error');}
  if(bk!==c)return;
  const text=credential?JSON.stringify(credential.toJSON()):'';
  if(!text||text.length>50000)return end('本人確認を完了できなかったため、実行していません。もう一度お試しください。','error');
  s.runNote='ロールバックを実行しています。画面を閉じずにお待ちください。';snPaint(c);
  const reqBody={...ident,reason,checks:p.users.map(u=>({key:u.key,changeHash:u.changeHash})),credential:text};
  const r=await bkFetch(snBase(c)+'/rollbacks',reqBody,c.controller.signal);if(bk!==c)return;
  if(snFail(c,r))return;const b=r.body,code=b&&typeof b.code==='string'?b.code:'';
  if(r.status===200&&snDoneOk(b)&&b.rollback.operationId===p.op&&b.rollback.snapshot.snapshotId===p.snapshot.snapshotId){
   s.runBusy=false;s.runNote='';s.runKind='';s.done={...b.rollback,replayed:b.replayed,resend:b.rollback.notification.state==='not-connected'?reqBody:null,resendBusy:false,resendNote:''};s.pv=null;s.focus='snap-run-result';snPaint(c);toast('ロールバックを実行しました');snLoad(c);return;}
  if(r.status===404){s.off=true;p.op=null;return end(SN_OFF,'error');}
  if(r.status===409&&code==='changed'){p.op=null;p.state='stale';p.note='その間に登録が変わりました。何も実行していません。もう一度確認してください。';return end(p.note,'error');}
  if(r.status===409||r.status===503||r.status===400||r.status===429){
   if(code==='operationId'||code==='checks'||r.status===400&&code!=='reauthentication')p.op=null;
   if(r.status===429&&code!=='reauth-locked')return end(BK_THROTTLE+'何も実行していません。','error');
   if(Object.hasOwn(SN_RUN_CODE,code))return end(SN_RUN_CODE[code],'error');
   return end('入力を受け付けられませんでした。何も実行していません。もう一度「影響を確認」からやり直してください。','error');}
  if(r.status===500&&b&&b.state==='failed')return end(SN_RUN_CODE[Object.hasOwn(SN_RUN_CODE,code)?code:'failed'],'error');
  // 通信失敗・形式違いの200・その他：実行されたかどうかを確認できない。もう一度押すと、同じ操作番号で（再認証をやり直して）再送する。
  end((r.status===0?BK_FAIL:'サーバーの応答を確認できませんでした。')+'ロールバックが実行されたかどうかを確認できません。一覧と登録の状態を確認してください。もう一度「実行する」を押すと、同じ操作として再送します（二重には実行されません）。','error');}
 async function snRequeue(c){
  const s=c.sn,d=s&&s.done;if(!d||!d.resend||d.resendBusy)return;
  d.resendBusy=true;d.resendNote='';snPaint(c);
  const r=await bkFetch(snBase(c)+'/rollbacks',d.resend,c.controller.signal);if(bk!==c)return;
  if(snFail(c,r))return;d.resendBusy=false;const b=r.body;
  if(r.status===200&&snDoneOk(b)&&b.rollback.operationId===d.operationId){
   d.notification=b.rollback.notification;d.replayed=true;
   if(d.notification.state!=='not-connected'){d.resend=null;d.resendNote='';s.focus='snap-run-notify';toast('通知を積み直しました');}
   else d.resendNote='通知をまだ積めませんでした。しばらくしてからもう一度お試しください。';
   return snPaint(c);}
  d.resendNote=(r.status===0?BK_FAIL:'サーバーの応答を確認できませんでした。')+'通知を積み直せたかどうか確認できません。もう一度押しても二重には実行されません。';snPaint(c);}
 function snSync(c){
  const s=c.sn;if(!s?.box)return;const p=s.pv,box=s.box;
  const take=box.querySelector('#snap-take');if(take)take.disabled=s.takeBusy||s.runBusy||!snReasonOk(s.takeReason);
  const run=box.querySelector('#snap-rb-run');
  if(run&&p){const miss=p.users.filter(u=>!p.checked.has(u.key)).length,ok=miss===0&&snReasonOk(p.reason)&&!s.runBusy&&!s.takeBusy&&!s.off;run.disabled=!ok;
   const hint=box.querySelector('#snap-rb-hint');if(hint)hint.textContent=s.off?'ロールバックは現在無効です。':miss>0?'まだ確認していない人が '+miss+' 人います。全員を1人ずつ確認すると押せます。':!snReasonOk(p.reason)?'操作の理由（200字まで）を入力してください。':'実行すると、パスキーでの本人確認を求めます。';
   const cnt=box.querySelector('#snap-rb-count');if(cnt)cnt.textContent=p.users.length-miss+'人を確認済み（全 '+p.users.length+' 人）';
   const rc=box.querySelector('#snap-rb-reason-count');if(rc)rc.textContent=[...p.reason.trim()].length+' 字（200字まで）';}}
 function snPaint(c){
  const s=c.sn;if(!s?.box)return;const h=rqEl,box=s.box,a=document.activeElement,keep=a&&box.contains(a)&&a.id?a.id:null,n=[];
  n.push(h('h3',{id:'snap-title'},'このイベントのスナップショット'));
  n.push(h('p',{class:'tiny muted',id:'snap-intro'},'このイベントだけを以前の時点へ戻すためのコピーです。戻せるのは、担当管理者と全体管理者です。'));
  n.push(h('p',{class:'tiny',id:'snap-reception-note'},'このイベントに受付（チェックイン）の記録が1件でもあると、ロールバックはできません。'));
  n.push(h('p',{class:'tiny muted',id:'snap-enable-note'},'ロールバックの実行は、サーバーの設定で有効になっているときだけ行えます。無効のときは、実行を押した時点でその旨を表示し、何も実行しません。'));
  if(s.off)n.push(h('p',{role:'alert',id:'snap-off'},SN_OFF));
  const L=s.list,retry=()=>{const b=h('button',{type:'button',id:'snap-retry'},'再読み込み');b.onclick=()=>{if(bk===c&&!s.listBusy)snLoad(c);};return b;};
  if(!L){
   if(s.listState==='forbidden')n.push(h('p',{role:'alert',id:'snap-forbidden'},'スナップショットを扱う権限がありません。'));
   else if(s.listState==='error'||s.listState==='throttled')n.push(h('p',{role:'alert',id:'snap-error'},s.listState==='throttled'?BK_THROTTLE:SN_ERR),retry());
   else n.push(h('p',{role:'status',id:'snap-loading'},s.listState==='loading'?'スナップショットを読み込んでいます。':'「バックアップ」を開くと読み込みます。'));
  }else if(L.state==='disabled')n.push(h('p',{role:'status',id:'snap-disabled'},'バックアップ先が未構成のため、スナップショットを扱えません（保存・ロールバックはできません）。'));
  else if(L.state==='unavailable')n.push(h('p',{role:'alert',id:'snap-unavailable'},'バックアップ先を読めません。スナップショットを確認できません。保存先の状態を確認してください。'),retry());
  else{
   // 手動取得（理由つき）
   const f=h('div',{id:'snap-take-form',class:'form-grid'}),lab=h('label'),cap=h('span',{class:'compact-caption'},'今の状態を保存する理由（必須・200字まで）'),inp=h('input',{id:'snap-take-reason',name:'SnapshotReason',type:'text',autocomplete:'off',maxlength:'200',required:'required'});inp.value=s.takeReason;if(s.takeBusy)inp.disabled=true;
   inp.addEventListener('input',()=>{s.takeReason=inp.value;if(s.takeNote){s.takeNote='';s.takeKind='';const q=box.querySelector('#snap-take-note');if(q){q.textContent='';q.className='';}}snSync(c);});
   inp.addEventListener('keydown',e=>{if(e.key==='Enter'){e.preventDefault();snTake(c);}});
   lab.append(cap,inp);const tb=h('button',{type:'button',id:'snap-take',class:'primary'},s.takeBusy?'保存しています':'今の状態を保存');tb.onclick=()=>snTake(c);const act=h('div',{class:'actions'});act.append(tb);f.append(lab,act);
   const tn=h('p',{id:'snap-take-note','aria-live':'polite',tabindex:'-1'},s.takeNote);tn.className=s.takeKind==='error'?'error':'tiny muted';tn.setAttribute('role',s.takeKind==='error'?'alert':'status');
   n.push(f,tn);
   if(L.state==='busy')n.push(h('p',{role:'status',id:'snap-busy',class:'tiny muted'},'別のバックアップを実行中です。終わるまで保存・ロールバックは受け付けられないことがあります。'));
   if(L.snapshots.length===0)n.push(h('p',{id:'snap-empty'},'このイベントのスナップショットはまだありません。'));
   else{
    const ul=h('ul',{id:'snap-items',tabindex:'-1'});
    for(const i of L.snapshots){
     const li=h('li',{'data-snapshot-kind':i.kind,'data-restorable':String(i.restorable)});
     li.append(h('span',{},SN_KIND[i.kind]+'　'+bkAt(i.at)+(i.bytes!==null?'　'+bkBytes(i.bytes):'')+(i.takenBy?'　取得者：'+i.takenBy:'')+(i.reason?'　理由：'+i.reason:'')));
     if(i.restorable){const b=h('button',{type:'button','data-snap-preview':i.snapshotId,'aria-label':SN_KIND[i.kind]+' '+bkAt(i.at)+' の影響を確認'},'影響を確認');if(s.runBusy||s.takeBusy||s.pv?.state==='loading')b.disabled=true;b.onclick=()=>snPreview(c,i);li.append(' ',b);}
     else li.append(h('span',{class:'tiny muted'},'　戻せません（取ったあとに保存の形が変わりました）'));
     ul.append(li);}
    n.push(ul);}
   if(L.truncated)n.push(h('p',{role:'status',class:'tiny',id:'snap-truncated'},'新しい順に上限まで表示しています。これより古いものは表示されていません。'));
   const rb=h('button',{type:'button',id:'snap-reload'},s.listBusy?'読み込んでいます':'スナップショットを再読み込み');if(s.listBusy)rb.disabled=true;rb.onclick=()=>{if(bk===c&&!s.listBusy)snLoad(c);};n.push(rb);}
  if(s.done)n.push(snDoneNode(c,s.done));
  if(s.pv)n.push(snPreviewNode(c,s,s.pv));
  box.replaceChildren(...n);snSync(c);
  const want=s.focus;s.focus=null;const t=box.querySelector('#'+(want||keep||'x-none'));if(t&&!t.disabled){const tt=c.touched;t.focus({preventScroll:!want});c.touched=tt;}}
 function snDoneNode(c,d){
  const h=rqEl,w=h('div',{id:'snap-run-result',role:'status',tabindex:'-1',class:'panel'});
  w.append(h('h4',{},'ロールバックを実行しました'));
  w.append(h('p',{},(d.replayed?'同じ操作の結果を再表示しています（二重には実行していません）。':'')+'参加登録が変わった人：'+d.affectedUsers+'人。'+'　実行：'+bkAt(d.at)+'。'));
  w.append(h('p',{},'直前の状態を保存しました（一覧の「直前の退避」を選ぶと元に戻せます）。'));
  w.append(h('p',{id:'snap-run-notify','data-notification':d.notification.state,class:d.notification.state==='not-connected'?'error':''},SN_NOTIFY[d.notification.state]));
  if(d.resend){
   // 実行は成功したが知らせを積めなかった（not-connected）。同じ操作番号で再送すると、サーバーが保存済みの影響者一覧から知らせだけを積み直す（再認証・再実行なし。メモリ上の本文だけを使い、端末の保存先へは置かない）。
   const rq=h('button',{type:'button',id:'snap-run-requeue'},d.resendBusy?'積み直しています':'通知を積み直す');rq.disabled=!!d.resendBusy;rq.onclick=()=>snRequeue(c);
   w.append(rq,h('p',{id:'snap-run-requeue-note',role:'status','aria-live':'polite',class:d.resendNote?'error':'tiny muted'},d.resendNote||'ロールバックは実行済みです。押すと、通知だけを積み直します（二重には実行されません）。'));}
  w.append(h('p',{class:'tiny muted'},'画面の登録状況は、このページを読み込み直すと最新になります。'));
  const b=h('button',{type:'button',id:'snap-run-reload'},'このページを読み込み直す');b.onclick=()=>location.reload();w.append(b);return w;}
 function snPreviewNode(c,s,p){
  const h=rqEl,w=h('div',{id:'snap-preview',class:'panel'});
  w.append(h('h4',{id:'snap-preview-title',tabindex:'-1'},'影響の確認：'+SN_KIND[p.snapshot.kind]+'　'+bkAt(p.snapshot.at)));
  const close=h('button',{type:'button',id:'snap-preview-close'},'閉じる');close.disabled=s.runBusy;close.onclick=()=>{if(s.runBusy)return;s.pv=null;s.runNote='';s.runKind='';s.focus='snap-items';snPaint(c);};
  if(p.state==='loading'){w.append(h('p',{role:'status',id:'snap-preview-loading'},'影響を確認しています。何も変更しません。'));return w;}
  if(p.state==='blocked'||p.state==='error'){w.append(h('p',{role:'alert',id:'snap-preview-blocked','data-state':p.state},p.note),close);return w;}
  if(p.state==='stale'){const b=h('button',{type:'button',id:'snap-preview-again'},'もう一度影響を確認する');b.onclick=()=>snPreview(c,p.snapshot);w.append(h('p',{role:'alert',id:'snap-preview-stale'},p.note),b,' ',close);return w;}
  const ct=p.counts;
  w.append(h('p',{id:'snap-counts'},'参加登録が変わる人：'+ct.users+'人　回答だけが変わる人：'+ct.answersChangedUsers+'人　コメント：追加'+ct.commentsAdded+'件・削除'+ct.commentsRemoved+'件・変更'+ct.commentsChanged+'件　曲：追加'+ct.songsAdded+'曲・削除'+ct.songsRemoved+'曲'));
  if(p.kept&&p.kept.length>0)w.append(h('p',{class:'tiny',id:'snap-kept'},'この項目は保管に無いため、今のまま残ります：'+p.kept.join('、')));
  w.append(h('p',{class:'tiny muted'},'メールアドレスは表示しません。停止中の人には通知しません。イベント全体の設定（曲・フェーズ・設問など）もこの時点へ戻ります。'));
  if(p.users.length===0)w.append(h('p',{id:'snap-no-users'},'参加登録が変わる人はいません。'));
  else{
   w.append(h('p',{id:'snap-rb-count',role:'status'}));
   const ul=h('ul',{id:'snap-users'});
   p.users.forEach((u,k)=>{
    const li=h('li',{'data-change':u.change,'data-status':u.status}),lab=h('label'),cb=h('input',{type:'checkbox',id:'snap-chk-'+k});cb.checked=p.checked.has(u.key);
    cb.onchange=()=>{if(cb.checked)p.checked.add(u.key);else p.checked.delete(u.key);snSync(c);};
    lab.append(cb,h('strong',{},' '+(u.displayName||'（表示名なし）')),h('span',{class:'tiny muted'},'　'+SN_CHANGE[u.change]+(u.status==='active'?'':u.status==='disabled'?'（停止中のため通知しません）':'（アカウントがないため通知しません）')));
    li.append(lab,h('div',{class:'tiny'},'今：'+snSlots(u.before)),h('div',{class:'tiny'},'戻した後：'+snSlots(u.after)));ul.append(li);});
   w.append(ul);}
  const f=h('div',{class:'form-grid'}),lab=h('label'),cap=h('span',{class:'compact-caption'},'操作の理由（必須・200字まで。監査には先頭の100文字まで残ります）'),inp=h('input',{id:'snap-rb-reason',name:'RollbackReason',type:'text',autocomplete:'off',maxlength:'200',required:'required'});inp.value=p.reason;if(s.runBusy)inp.disabled=true;
  inp.addEventListener('input',()=>{p.reason=inp.value;snSync(c);});lab.append(cap,inp);f.append(lab);w.append(f,h('p',{class:'tiny muted',id:'snap-rb-reason-count'}));
  const act=h('div',{class:'actions'}),run=h('button',{type:'button',id:'snap-rb-run',class:'primary'},s.runBusy?'実行しています':'この時点へ戻す');
  run.onclick=()=>{if(run.disabled)return;p.confirm=true;s.focus='snap-rb-confirm-yes';snPaint(c);};act.append(run);if(!s.runBusy)act.append(' ',close);w.append(act,h('p',{class:'tiny muted',id:'snap-rb-hint'}));
  if(p.confirm&&!s.runBusy){
   const cf=h('div',{id:'snap-rb-confirm',role:'group','aria-labelledby':'snap-rb-confirm-text',class:'notice'});
   cf.append(h('p',{id:'snap-rb-confirm-text'},p.users.length===0?'この時点へ戻します。参加登録が変わる人はいません。パスキーでの本人確認を求めます。':p.users.length+'人の参加登録が変わり、メールとPushと受信箱で知らせます（通知の設定にかかわらず送ります）。パスキーでの本人確認を求めます。'));
   const y=h('button',{type:'button',id:'snap-rb-confirm-yes',class:'primary'},'実行する（パスキーで確認）'),no=h('button',{type:'button',id:'snap-rb-confirm-no'},'やめる');
   y.onclick=()=>snRun(c);no.onclick=()=>{p.confirm=false;s.focus='snap-rb-run';snPaint(c);};cf.append(y,' ',no);w.append(cf);}
  const rn=h('p',{id:'snap-run-note','aria-live':'polite',tabindex:'-1'},s.runNote);rn.className=s.runKind==='error'?'error':'tiny muted';rn.setAttribute('role',s.runKind==='error'?'alert':'status');w.append(rn);
  return w;}
 const bkCooldownLeft=c=>Math.max(0,Math.ceil((c.cooldownUntil-Date.now())/1000));
 const bkLeftText=s=>Math.floor(s/60)+'分'+String(s%60).padStart(2,'0')+'秒';
 const bkRunBlocked=c=>c.runBusy||c.runs?.state==='running'||bkCooldownLeft(c)>0;
 // 画面（パネルの中身）を状態から描き直す。入力中のフォーカスは描き直しの前後で戻す。
 function bkPaint(){
  const c=bk;if(!c?.pane)return;const el=rqEl,pane=c.pane,a=document.activeElement,keep=a&&pane.contains(a)&&a.id?a.id:null;
  const nodes=[el('h2',{},'バックアップ')];
  if(c.runs===null){
   const b=el('button',{type:'button',id:'retry-backup'},'再読み込み');b.onclick=()=>{if(bk!==c||c.probing)return;c.probeError=false;bkPaint();bkProbe();};
   nodes.push(el('p',{role:'alert',id:'backup-error'},'バックアップの状態を読み込めませんでした。未実施とは限りません。通信状態を確認して、もう一度お試しください。'),b);
   pane.replaceChildren(...nodes);return;}
  const man=el('div',{id:'backup-manual'});man.append(el('h3',{},'手動バックアップ'));
  const run=el('button',{type:'button',id:'backup-run'},c.runBusy?'実行しています':'今すぐバックアップを作成');run.onclick=bkRun;
  man.append(run,el('p',{id:'backup-cooldown',role:'status'}),el('p',{id:'backup-run-status','aria-live':'polite'}));
  if(c.runs.state==='running'||c.stale){const re=el('button',{type:'button',id:'refresh-backup'},'状態を再確認');re.onclick=()=>{if(bk!==c)return;c.stale=false;bkRefresh(c,false);if(c.runs?.state==='running')bkWatch(c);};man.append(re);}
  const m=c.runs.lastManual;
  man.append(el('p',{id:'backup-last'},m?'最後の手動バックアップ：'+BK_WORDS[m.result]+'　'+bkAt(m.at)+(m.result==='ok'&&m.seconds!==null?'　所要 '+Math.round(m.seconds)+'秒':'')+(m.result==='ok'&&m.bytes!==null?'　'+(m.bytes/1048576).toFixed(1)+' MB':''):'最後の手動バックアップ：記録はありません。'),el('p',{class:'tiny muted'},'手動バックアップは10分に1回までです（失敗した場合も数えます）。実行中に画面を離れても実行は続き、戻ると結果を確認できます。'));
  pane.replaceChildren(...nodes,man,snBox(c));
  bkNote();bkTickSet();
  if(keep){const f=pane.querySelector('#'+keep);if(f&&!f.disabled){const t=c.touched;f.focus({preventScroll:true});c.touched=t;}}}
 function bkNote(){
  const c=bk;if(!c?.pane)return;
  const r=c.pane.querySelector('#backup-run-status');if(r){r.textContent=c.runNote;r.className=c.runKind==='error'?'error':'tiny muted';r.setAttribute('role',c.runKind==='error'?'alert':'status');}}
 // クールダウンの残りを1秒ごとに表示する（0になれば自動で押せるようにする）。ペインが無くなれば止める。
 function bkTickSet(){
  const c=bk;if(!c?.pane)return;const left=bkCooldownLeft(c),btn=c.pane.querySelector('#backup-run'),t=c.pane.querySelector('#backup-cooldown');
  if(btn)btn.disabled=bkRunBlocked(c);
  if(t)t.textContent=c.runs?.state==='running'?'バックアップを実行しています。完了すると結果が表示されます。':left>0?'次の手動バックアップまで '+bkLeftText(left)+'（10分に1回までです）。':'';
  if(left>0&&!bkTick)bkTick=setInterval(()=>{if(bk!==c||!c.pane?.isConnected){clearInterval(bkTick);bkTick=0;return;}if(bkCooldownLeft(c)<=0){clearInterval(bkTick);bkTick=0;}bkTickSet();},1000);
  else if(left<=0&&bkTick){clearInterval(bkTick);bkTick=0;}}
 async function bkRun(){
  const c=bk;if(!c||bkRunBlocked(c))return;
  if(!c.runOp)c.runOp=crypto.randomUUID();
  const op=c.runOp;c.runBusy=true;c.runNote='';c.runKind='';bkPaint();
  const r=await bkFetch('/api/ui/admin/backup-runs',{operationId:op},c.controller.signal);
  if(bk!==c)return;c.runBusy=false;const b=r.body,code=b&&typeof b.code==='string'?b.code:'';
  const done=(note,kind)=>{c.runOp=null;c.runNote=note;c.runKind=kind;bkPaint();};
  if(r.status===401){const o=c.options;bkReset(true);o.unauthorized?.();return;}
  if(r.status===403||r.status===404){bkGone(c);return;}
  if(r.status===200&&bkDoneOk(b)){c.runs={state:'idle',cooldownRemainingSeconds:600,lastManual:{at:b.at,bytes:b.bytes,name:b.name,result:b.result,seconds:b.seconds}};c.cooldownUntil=Date.now()+600000;done('バックアップを作成しました（検証済み）。次の手動バックアップは10分後からです。','ok');toast('バックアップを作成しました');return;}
  if(r.status===202&&ckKeys(b,'state')&&b.state==='running'){c.runOp=null;c.runs={...c.runs,state:'running'};c.runNote='バックアップを実行しています。完了すると結果が表示されます。画面を離れても実行は続きます。';c.runKind='';bkWatch(c);bkPaint();return;}
  if(r.status===409&&code==='busy'){done('別のバックアップが実行中です。作成していません。しばらくしてから状態を確認してください。','error');bkRefresh(c,true);return;}
  if(r.status===429&&code==='cooldown'&&ckKeys(b,'code,error,retryAfterSeconds')&&bkInt(b.retryAfterSeconds,1,86400)){c.cooldownUntil=Date.now()+b.retryAfterSeconds*1000;done('前回の手動バックアップから10分以内のため、作成していません。','error');return;}
  if(r.status===429){c.runNote=BK_THROTTLE+'作成していません。';c.runKind='error';bkPaint();return;}
  if(r.status===503&&code==='disabled'){c.runOp=null;bkGone(c);return;}
  if((r.status===500||r.status===503)&&bkFailedOk(b)){c.runs={state:'idle',cooldownRemainingSeconds:600,lastManual:{at:b.at,bytes:null,name:null,result:b.result,seconds:null}};c.cooldownUntil=Date.now()+600000;done('バックアップに失敗しました：'+BK_WORDS[b.result]+'。失敗も10分に1回の数に含まれます。時間をおいて、保存先の状態を確認してからやり直してください。','error');return;}
  if(r.status===400){done('操作を受け付けられませんでした。作成していません。画面を再読み込みしてください。','error');return;}
  // 通信失敗・その他の500・形式違いの応答：作成されたかどうかを確認できない。もう一度押すと同じ操作番号で再送する（二重には作られない）。
  c.runNote=(r.status===0?BK_FAIL:r.status===500?'サーバーでエラーが発生しました。':'サーバーの応答を確認できませんでした。')+'バックアップが作成されたかどうかを確認できません。もう一度押すと同じ操作として再送します（二重には作られません）。';c.runKind='error';bkPaint();}
 window.addEventListener('pagehide',()=>{bkReset();auReset();});
 window.addEventListener('hashchange',()=>{if(bk&&location.hash.split('?')[0]!=='#/events/'+encodeURIComponent(bk.eventId))bkReset();if(au&&location.hash.split('?')[0]!=='#/events/'+encodeURIComponent(au.eventId))auReset();});
 // ---- 代理登録（PR⑥：対象者の検索と現状の表示。docs/ui/PROXY-UI-SEARCH-CONNECTION.ja.md・PROXY-SUBJECT-READ-CONNECTION.ja.md・PROXY-REGISTRATION-DESIGN.ja.md 2章）。 ----
 // 運営タブ「代理登録」は T28 PR28-4 で廃止した（画面はタイムテーブルの「代理で操作」＝下の節。深いリンク・保存済みのタブの値は無く、移行は不要）。ここには対象者・現状・回答の下書き・確認ダイアログ・送信の状態と関数（px）だけが残り、代理で操作のバー（pm）が使う。canManage のときだけ作る。
 // 検索 POST /api/ui/events/{id}/proxy/subjects/search と現状読取 POST /api/ui/events/{id}/proxy/subject は、サーバー側でユーザー別の専用の流量窓を使い、sem-event-read の共有窓を使わない。
 // 読むのは「検索」を押したとき・候補を選んだとき・「最新を取得」だけ。タブを開く・イベント詳細を開き直す・定期再取得では一切読まない（現状の読取は回答を返すため、サーバーが閲覧を監査に記録する）。
 // 対象者のIDはリクエスト本文だけに入れる（URL・クエリ・ストレージへ出さない）。検索結果にメールは無い（サーバーはメールを返さず、有効でメール確認済みの利用者だけを返す）。本画面は読み取り専用で、登録・削除・回答の更新は次のPR。
 // 回答（私的な内容を含む）はこのページのメモリだけ。保存せず、イベントを離れる・ページを閉じる・別の利用者へ替わると破棄する。表示は textContent だけ（検証済みの値でも HTML として挿入しない）。
 // 401／403／404／429／500・通信失敗・形式違いの200は、成功や「該当なし／未回答」に見せない。遅延した古い応答は世代番号で捨て、新しい選択へ適用しない。
 const PX_PART={performer:'演奏参加',spectator:'観覧のみ',none:'未参加'};
 const PX_MSG={throttled:'時間をおいてお試しください。',forbidden:'この操作を行う権限を確認できませんでした。もう一度ログインしてください。',query:'検索語は2〜50文字で、制御文字を含めずに入力してください。',subject:'対象の参加者を選び直してください。',unjudged:'保存済みのデータから現在の状況を判定できませんでした。',searchFail:'検索できませんでした。該当する参加者がいないとは限りません。通信状態を確認して、もう一度お試しください。',subjectFail:'現在の状況を読み込めませんでした。登録・回答がないとは限りません。通信状態を確認して、もう一度お試しください。',bad:'サーバーの応答を確認できませんでした。'};
 let px=null;
 const pxInt=(v,lo,hi)=>Number.isSafeInteger(v)&&v>=lo&&v<=hi;
 const pxStr=(s,max)=>typeof s==='string'&&s.length<=max;
 const pxCand=c=>ckKeys(c,'displayName,participation,userId')&&typeof c.userId==='string'&&c.userId!==''&&c.userId.length<=128&&pxStr(c.displayName,200)&&c.displayName!==''&&typeof c.participation==='string'&&Object.hasOwn(PX_PART,c.participation);
 const pxSearchOk=b=>ckKeys(b,'candidates')&&Array.isArray(b.candidates)&&b.candidates.length<=10&&b.candidates.every(pxCand);
 const pxListOk=b=>ckKeys(b,'candidates,hasMore')&&typeof b.hasMore==='boolean'&&Array.isArray(b.candidates)&&b.candidates.length<=10&&b.candidates.every(pxCand);
 const pxSlotOk=s=>ckKeys(s,'partName,slotId,songId')&&['partName','slotId','songId'].every(k=>pxStr(s[k],200));
 const pxQuestionOk=q=>ckKeys(q,'id,required,text,type,updatedAt,value')&&pxStr(q.id,128)&&q.id!==''&&pxStr(q.text,200)&&['YesNo','Text'].includes(q.type)&&typeof q.required==='boolean'&&pxStr(q.value,2000)&&pxStr(q.updatedAt,64)&&(q.type!=='YesNo'||['','YES','NO'].includes(q.value));
 const pxSubjectOk=(b,id)=>ckKeys(b,'displayName,maxPicks,ownPhaseSongs,phaseId,questions,selfState,slots,userId')&&b.userId===id&&pxStr(b.displayName,200)&&b.displayName!==''&&typeof b.selfState==='string'&&Object.hasOwn(PX_PART,b.selfState)&&pxStr(b.phaseId,128)&&pxInt(b.ownPhaseSongs,0,100000)&&pxInt(b.maxPicks,0,100000)&&Array.isArray(b.slots)&&b.slots.length<=2000&&b.slots.every(pxSlotOk)&&Array.isArray(b.questions)&&b.questions.length<=50&&b.questions.every(pxQuestionOk);
 // 検索語の送信前検査（サーバーと同じ範囲：trim後2〜50字・制御文字・孤立サロゲートなし）。
 const pxQueryOk=q=>{const n=[...q].length;return n>=2&&n<=50&&!/[\u0000-\u001f\u007f-\u009f\u2028\u2029]/.test(q)&&!/[\ud800-\udbff](?![\udc00-\udfff])|(?<![\ud800-\udbff])[\udc00-\udfff]/.test(q);};
 function pxReset(){pxModClose(true);if(px){clearTimeout(px.deb);px.sCtl?.abort();px.rCtl?.abort();px=null;}pm=null;}
 function pxBusy(){return !!px&&(px.searching||px.reading);}
 function pxHold(){if(!px)return false;if(pxBusy())return true;const a=document.activeElement;return !!a&&(a.id==='pm-query'||a.id.startsWith('pm-ans-'))&&Date.now()-px.touched<EN_IDLE;}
 function pxSnap(){const a=document.activeElement;if(!px||!a)return null;if(a.id==='pm-query'||a.id.startsWith('pm-ans-'))return{sel:'#'+a.id,px:true};return null;}
 function pxMount(v,options,editing,snap){
  const key=options.userId+'|'+v.id;
  if(!v.canManage){pxReset();return;}
  if(!px||px.key!==key){pxReset();px={key,eventId:v.id,options,hidden:false,editing:false,songs:new Map(),query:'',touched:0,sGen:0,rGen:0,sCtl:null,rCtl:null,searching:false,reading:false,searched:false,candidates:[],searchMsg:'',searchErr:false,listed:false,hasMore:false,deb:null,selectedId:null,subject:null,subjectMsg:'',subjectErr:false,ans:null,pending:null};}
  const c=px;c.options=options;c.editing=!!editing;c.v=v;c.songs=new Map(v.timetable.rows.filter(r=>r.kind==='Song').map(r=>[r.songId,r.title]));
  if(c.hidden)return;
  if(snap&&snap.px){const f=options.app.querySelector(snap.sel);if(f){const t=c.touched;f.focus({preventScroll:true});c.touched=t;}}}
 function pxGone(c){pxModClose(true);clearTimeout(c.deb);c.hidden=true;c.sCtl?.abort();c.rCtl?.abort();c.subject=null;c.ans=null;c.pending=null;c.candidates=[];pmEnd();}
 function pxUnauth(c){const o=c.options;pxReset();o.unauthorized?.();}
 // POST（CSRF つき）。結果は {status, body}。通信失敗は status 0。
 const pxPost=(c,path,body,signal)=>bkFetch('/api/ui/events/'+encodeURIComponent(c.eventId)+path,body,signal);
 // 入力に合わせた絞り込み（インクリメンタルサーチ）：入力が止まって300ms後に自動で検索する。空のときは利用者の一覧（10件ずつ・表示名順）から選べる。
 // 一覧 POST /proxy/subjects/list {offset}（空入力用）、検索 POST /proxy/subjects/search {query}（2文字以上）。どちらも読み取りだけ。1文字のときは送らず、2文字以上の案内を出す。
 const PX_DEBOUNCE=300;
 function pxTyped(){const c=px;if(!c||c.editing)return;clearTimeout(c.deb);const q=c.query.trim();
  if(q.length===1){c.sCtl?.abort();c.sGen++;c.searching=false;c.candidates=[];c.searched=false;c.hasMore=false;c.searchMsg='2文字以上入力すると絞り込みます。';c.searchErr=false;pxPaint();return;}
  c.deb=setTimeout(()=>{if(px===c)pxSearch();},PX_DEBOUNCE);}
 async function pxSearch(more){
  const c=px;if(!c||c.editing)return;clearTimeout(c.deb);
  const q=c.query.trim(),list=q==='';
  if(!list&&!pxQueryOk(q)){c.searchMsg=PX_MSG.query;c.searchErr=true;c.searched=false;c.candidates=[];c.hasMore=false;pxPaint();return;}
  const offset=list&&more===true?c.candidates.length:0;
  c.sCtl?.abort();const ctl=c.sCtl=new AbortController(),gen=++c.sGen;c.searching=true;c.searchMsg='検索しています。';c.searchErr=false;pxPaint();
  const r=await pxPost(c,list?'/proxy/subjects/list':'/proxy/subjects/search',list?{offset}:{query:q},ctl.signal);
  if(px!==c||gen!==c.sGen)return;c.searching=false;
  if(r.status===401){pxUnauth(c);return;}
  if(r.status===404){pxGone(c);return;}
  const prev=list&&more===true?c.candidates:[];
  c.searched=false;c.candidates=[];c.hasMore=false;c.searchErr=true;
  if(r.status===200&&(list?pxListOk(r.body):pxSearchOk(r.body))){c.candidates=[...prev,...r.body.candidates];c.hasMore=list&&r.body.hasMore;c.searched=true;c.searchErr=false;c.listed=true;
   c.searchMsg=list?(c.candidates.length?'参加者の一覧です（'+c.candidates.length+'人'+(c.hasMore?'・続きあり':'')+'）。対象の参加者を選んでください。名前やメールアドレスを入力すると絞り込めます。':'選べる参加者がいません。有効でメール確認済みの参加者だけが対象です。')
    :(r.body.candidates.length?r.body.candidates.length+'件見つかりました。対象の参加者を選んでください。':'該当する参加者はいません。有効でメール確認済みの参加者だけが対象です。');}
  else{c.candidates=prev;c.searchMsg=r.status===429?PX_MSG.throttled:r.status===403?PX_MSG.forbidden:r.status===400?PX_MSG.query:r.status===200?PX_MSG.bad+PX_MSG.searchFail:PX_MSG.searchFail;if(prev.length)c.searched=true;}
  pxPaint();}
 async function pxSelect(id,force){
  const c=px;if(!c||c.editing)return;
  // 回答の下書きがあるときの切替・再取得は、破棄の確認を挟む（設計書2.4）。下書きが空なら黙って捨てる。
  if(c.ans&&!force&&pxAnsDirty(c)){c.pending=id;pxPaint();return;}
  c.ans=null;c.pending=null;
  c.rCtl?.abort();const ctl=c.rCtl=new AbortController(),gen=++c.rGen;
  c.selectedId=id;c.subject=null;c.reading=true;c.subjectMsg='現在の状況を読み込んでいます。';c.subjectErr=false;pxPaint();
  const r=await pxPost(c,'/proxy/subject',{userId:id},ctl.signal);
  if(px!==c||gen!==c.rGen)return;c.reading=false;
  if(r.status===401){pxUnauth(c);return;}
  if(r.status===404){pxGone(c);return;}
  if(r.status===200&&pxSubjectOk(r.body,id)){c.subject=r.body;c.subjectMsg='';c.subjectErr=false;}
  else{c.subject=null;c.subjectErr=true;c.subjectMsg=r.status===429?PX_MSG.throttled:r.status===403?PX_MSG.forbidden:r.status===422?PX_MSG.unjudged:r.status===400?PX_MSG.subject:r.status===200?PX_MSG.bad+PX_MSG.subjectFail:PX_MSG.subjectFail;
   if(r.status===400)c.selectedId=null;}
  pxPaint();}
 const pxAnswer=q=>q.value===''?'未回答':q.value;
 // 描き直しは代理で操作のバー（pmPaint）だけ。入力欄のフォーカス・カーソルは pmPaint が戻す。
 const pxPaint=()=>pmPaint();
  // ---- 代理登録・登録の削除（代理登録の設計書 6.3 PR⑦）。選んだ対象者の現状の「[＋ パートを代理登録]」「[削除]」から、確認ダイアログ（#dialog）で理由を入れて送る。 ----
 // 登録＝POST /proxy/registrations（operationId・subjectId・phaseId・reason・slotIds。本人へ通知を強制。積めなければ409 notifyUnavailableで何も保存しない）。
 // 削除＝既存 POST /releases（1まとまり・枠1つ。表の登録者＝画面が見ていた対象者）。回答の更新はこのPRに無い（次のPR）。
 // 成功は応答を検査してから表示する。一部だけ・0件の登録、すでに解除済みは「成功」と表示せず、結果の一覧を示す。結果不明（通信失敗・5xx・形式違いの200）は同じoperationId・同じ内容でだけ再送できる（内容は固定する）。
 // 理由・選択はこのモーダルのメモリと入力欄だけに置き、端末ストレージ・URL・console・DOM属性へ出さない。表示文は textContent だけで挿入する。
 let pxModal=null;
 const PX_ERR={reason:'理由を1〜500文字で入力してください。',pick:'登録するパートを選んでください。',pickMax:'一度に登録できるのは100パートまでです。',none:'登録できる空きパートがありません。'};
 const PX_RES={registered:'登録しました',taken:'他の人が先に確保していました（登録していません）',already:'すでに対象の参加者の登録です（変更なし）',unavailable:'枠が無効です。曲またはパートが削除された可能性があります（登録していません）'};
 // 画面（詳細の最新）で空いている枠。曲の並び（タイムテーブルの順）でまとめる。実際の可否はサーバーが最終判断する（先に取られたら taken）。
 function pxFreeSlots(c){const v=c.v;if(!v||!Array.isArray(v.slots))return [];const defs=new Map((v.definitions||[]).map(d=>[d.id,d.name])),rank=new Map([...c.songs.keys()].map((id,i)=>[id,i]));
  return v.slots.filter(s=>s.displayName===null&&typeof s.userId!=='string'&&rank.has(s.songId)).sort((a,b)=>rank.get(a.songId)-rank.get(b.songId)).map(s=>({slotId:s.id,songId:s.songId,title:c.songs.get(s.songId),partName:defs.get(s.definitionId)||'演奏パート'}));}
 const pxCanRegister=c=>!!c.subject&&c.v?.phaseKind==='Custom'&&c.subject.maxPicks!==0;
 function pxRegOpen(preset){
  const c=px,d=document.querySelector('#dialog');if(!c||c.hidden||c.editing||!c.subject||c.reading||pxModal||!d||d.open||overviewSave.busy||!pxCanRegister(c))return;
  const s=c.subject;c.options.notice('パートを代理登録','');
  pxModal={ctx:c,kind:'register',verb:'登録',subjectId:s.userId,name:s.displayName,phaseId:s.phaseId,own:new Set(s.slots.map(x=>x.songId)),remaining:s.maxPicks-s.ownPhaseSongs,free:pxFreeSlots(c),picked:new Set(preset||[]),exception:false,askException:false,reason:'',op:null,sig:null,ctl:new AbortController(),busy:false,unknown:false,locked:false,stale:false,result:null,error:'',refresh:false,dead:false,deselect:false};
  d.dataset.proxyEdit='register';pxModFill(pxModal);}
 // 観覧として代理申込み（QNT44=B）。参加登録のない対象者を、理由つきで観覧に申し込む（満員ならキャンセル待ち）。本人へ受付／確定の通知が届く。
 const pxCanSpectate=c=>!!c.subject&&c.v?.phaseKind==='Custom'&&c.subject.selfState==='none';
 function pxSpecOpen(){
  const c=px,d=document.querySelector('#dialog');if(!c||c.hidden||c.editing||!c.subject||c.reading||pxModal||!d||d.open||overviewSave.busy||!pxCanSpectate(c))return;
  const s=c.subject;c.options.notice('観覧として代理申込み','');
  pxModal={ctx:c,kind:'spectate',verb:'申込み',subjectId:s.userId,name:s.displayName,phaseId:s.phaseId,reason:'',op:null,sig:null,ctl:new AbortController(),busy:false,unknown:false,locked:false,stale:false,result:null,error:'',refresh:false,dead:false,deselect:false};
  d.dataset.proxyEdit='spectate';pxModFill(pxModal);}
 // 観覧のみの対象者の申込みを、理由つきで解除する（既存 POST /releases の spectators。本人へ解除の通知）。
 function pxSpecRelOpen(){
  const c=px,d=document.querySelector('#dialog');if(!c||c.hidden||c.editing||!c.subject||c.reading||pxModal||!d||d.open||overviewSave.busy||c.subject.selfState!=='spectator')return;
  const s=c.subject;c.options.notice('観覧の申込みを解除','');
  pxModal={ctx:c,kind:'release',spec:true,verb:'解除',subjectId:s.userId,name:s.displayName,label:'観覧のみの申込み',reason:'',op:null,sig:null,ctl:new AbortController(),busy:false,unknown:false,locked:false,stale:false,result:null,error:'',refresh:false,dead:false,deselect:false};
  d.dataset.proxyEdit='release';pxModFill(pxModal);}
 function pxRelOpen(slotId){
  const c=px,d=document.querySelector('#dialog');if(!c||c.hidden||c.editing||!c.subject||c.reading||pxModal||!d||d.open||overviewSave.busy)return;
  const s=c.subject,x=s.slots.find(y=>y.slotId===slotId);if(!x)return;c.options.notice('登録を削除','');
  pxModal={ctx:c,kind:'release',verb:'削除',subjectId:s.userId,name:s.displayName,slot:x,label:(c.songs.get(x.songId)||'（曲名を確認できません）')+' / '+x.partName,reason:'',op:null,sig:null,ctl:new AbortController(),busy:false,unknown:false,locked:false,stale:false,result:null,error:'',refresh:false,dead:false,deselect:false};
  d.dataset.proxyEdit='release';pxModFill(pxModal);}
 // 再描画の前に入力欄の値をモーダルの状態へ戻す（選択・理由を失わない）。
 function pxModKeep(m){const t=document.querySelector('#proxy-reason');if(t)m.reason=t.value;const l=document.querySelector('#proxy-pick-list');const x=document.querySelector('#proxy-part-exception');if(x)m.exception=x.checked;if(l&&m.kind==='register')m.picked=new Set([...l.querySelectorAll('input[type=checkbox]:checked')].map(i=>i.value));}
 // 今回の選択で増える曲数が残りを超えるときの案内（送信は止めない＝サーバーが最終判断）。
 function pxModLimit(m){const n=document.querySelector('#proxy-reg-limit');if(!n||m.kind!=='register')return;const songs=new Set();for(const x of m.free)if(m.picked.has(x.slotId)&&!m.own.has(x.songId))songs.add(x.songId);
  const left=Math.max(0,m.remaining);n.textContent='このフェーズで選べる曲数は残り'+left+'曲です。'+(songs.size>left?'今回の選択は新しい曲が'+songs.size+'曲あり、上限を超えます（送信すると、超える場合は全件登録されません）。':'');n.className=songs.size>left?'tiny error':'tiny muted';}
 function pxModFill(m){
  const d=document.querySelector('#dialog');if(pxModal!==m||!d?.open)return;pxModKeep(m);
  const body=document.querySelector('#dialog-body'),submit=document.querySelector('#modal-submit'),cancel=document.querySelector('#cancel'),el=rqEl,nodes=[];
  document.querySelector('#modal-error').textContent=m.error;
  cancel.onclick=()=>{if(!m.busy)d.close();};
  document.querySelector('#dialog-title').textContent=m.kind==='register'?'パートを代理登録':m.kind==='spectate'?'観覧として代理申込み':m.kind==='answers'?'回答を更新':'登録を削除';
  let focus=null;
  if(m.result){
   nodes.push(el('h3',{id:'proxy-result-title',role:'status'},m.result.title));
   if(m.result.rows.length){const ul=el('ul',{id:'proxy-result-rows'});for(const r of m.result.rows)ul.append(el('li',{'data-status':r.status},r.label+'：'+r.text));nodes.push(ul);}
   nodes.push(el('p',{class:'notice',id:'proxy-result-note'},m.result.note));
   submit.textContent='閉じる';cancel.hidden=true;}
  else if(m.stale){nodes.push(el('h3',{},m.name+' さん'),el('p',{class:'notice'},m.verb+'は実行していません。'));submit.textContent='閉じる';cancel.hidden=true;}
  else{
   nodes.push(el('h3',{},m.name+' さん'));
   if(m.kind==='answers')nodes.push(...pxAnsConfirmNodes(m));
   else if(m.kind==='spectate')nodes.push(el('p',{class:'notice',id:'proxy-notify-note'},m.name+' さんの代わりに、観覧として申し込みます（満員のときはキャンセル待ちになります）。あなたの名前を添えて、本人へ受付の通知が届きます（省略できません）。入力した理由は監査に記録されます。'));
   else if(m.kind==='register'){
    nodes.push(el('p',{class:'notice',id:'proxy-notify-note'},m.name+' さんの代わりに、次のパートを登録します。あなたの名前を添えて、本人へメールとイベント画面で通知されます（省略できません）。入力した理由はそのメールに含まれます（本人に5分以内に続けて別の変更があり、メールが1通にまとめられたときは、理由が入らないことがあります）（監査にも記録されます）。'));
    if(!m.free.length)nodes.push(el('p',{id:'proxy-pick-empty',class:'error'},PX_ERR.none));
    else{
     const box=el('fieldset',{id:'proxy-pick-list'});box.append(el('legend',{},'登録するパート（空きのあるパート）'));
     const bySong=new Map();for(const x of m.free){if(!bySong.has(x.songId))bySong.set(x.songId,{title:x.title,parts:[]});bySong.get(x.songId).parts.push(x);}
     for(const g of bySong.values()){const row=el('div',{class:'proxy-pick-song'});row.append(el('strong',{},g.title));
      for(const x of g.parts){const l=el('label',{class:'inline'}),cb=el('input',{type:'checkbox',value:x.slotId,name:'ProxySlot'});cb.checked=m.picked.has(x.slotId);if(m.busy||m.locked)cb.disabled=true;cb.onchange=()=>{if(pxModal!==m)return;pxModKeep(m);pxModLimit(m);};l.append(cb,x.partName);row.append(l);}
      box.append(row);}
     nodes.push(box,el('p',{id:'proxy-reg-limit',class:'tiny muted',role:'status'}));
     // 兼務の例外（QRQ19）：サーバーが兼務の制限で断ったあとだけ出す。外すのは兼務の制限だけで、曲数・人数の上限は変わらない。
     if(m.askException){const l=el('label',{class:'inline'}),cb=el('input',{type:'checkbox',id:'proxy-part-exception',name:'PartException'});cb.checked=m.exception;if(m.busy||m.locked)cb.disabled=true;l.append(cb,'兼務の例外として登録する');nodes.push(l,el('p',{class:'tiny muted'},'同じ曲で通常の組み合わせを超えて兼ねる登録です。監査に「兼務の例外」と記録されます。曲数と人数の上限は変わりません。'));}focus=m.unknown?null:'#proxy-pick-list input';}
   }else nodes.push(el('p',{class:'notice',id:'proxy-notify-note'},m.name+' さんの「'+m.label+'」の'+(m.spec?'申込みを解除します。':'登録を削除します。')+'本人へ解除のメールが送られ、イベント画面にも変更が表示されます。'+(m.spec?'観覧の解除メールには、入力した理由は含まれません（理由は監査に記録されます）。':'入力した理由はそのメールに含まれます（本人に5分以内に続けて別の変更があり、メールが1通にまとめられたときは、理由が入らないことがあります）。')));
   const rl=el('label'),ta=el('textarea',{id:'proxy-reason',name:'ProxyReason','aria-required':'true'});ta.value=m.reason;if(m.busy||m.locked)ta.disabled=true;rl.append('理由（必須・1〜500文字。監査には先頭の100文字まで記録されます）',ta);nodes.push(rl);
   if(m.kind==='release'||m.kind==='answers')focus=m.unknown?null:'#proxy-reason';
   submit.textContent=m.unknown?'結果を確認して再送する':(m.kind==='register'?'登録する':m.kind==='spectate'?'申し込む':m.kind==='answers'?'更新する':'削除する');cancel.hidden=false;cancel.textContent=m.unknown?'閉じる':'キャンセル';
  }
  body.replaceChildren(...nodes);pxModLimit(m);
  submit.disabled=m.busy||(m.kind==='register'&&!m.result&&!m.stale&&!m.free.length)||(m.kind==='answers'&&!m.result&&!m.stale&&!pxAnsDiff(m.qs,m.ans.drafts).length);cancel.disabled=m.busy;document.querySelector('#modal-form')?.setAttribute('aria-busy',String(m.busy));
  if(focus&&!m.busy)body.querySelector(focus)?.focus();}
 function pxModSubmit(){
  const m=pxModal;if(!m||m.busy)return;
  if(m.result||m.stale){document.querySelector('#dialog').close();return;}
  pxModKeep(m);
  const v=rlReason(m.reason);if(v.error){m.error=v.error;pxModFill(m);document.querySelector('#proxy-reason')?.focus();return;}
  if(m.kind==='register'){const n=m.free.filter(x=>m.picked.has(x.slotId)).length;if(n<1){m.error=PX_ERR.pick;pxModFill(m);return;}if(n>100){m.error=PX_ERR.pickMax;pxModFill(m);return;}}
  if(m.kind==='answers'){const ch=pxAnsDiff(m.qs,m.ans.drafts),bad=ch.length?pxAnsInvalid(ch):'変更はありません。';if(bad){m.error=bad;pxModFill(m);return;}}
  pxModRun(m,v.reason);}
 const pxIntOk=v=>Number.isSafeInteger(v)&&v>=0;
 // 登録の成功応答：要求した枠がちょうど1回ずつ・許された状態語だけ・集計が一致（名前・メール・理由は含まれない）。
 function pxRegOk(b,op,subjectId,slotIds){
  if(!ckKeys(b,'maxPicks,operationId,ownPhaseSongs,registered,results,spectatorConverted,subjectId')||b.operationId!==op||b.subjectId!==subjectId||!Array.isArray(b.results)||b.results.length!==slotIds.length||!pxIntOk(b.registered)||!pxIntOk(b.ownPhaseSongs)||!pxIntOk(b.maxPicks)||typeof b.spectatorConverted!=='boolean')return false;
  const want=new Set(slotIds),seen=new Set();let n=0;
  for(const x of b.results){if(!ckKeys(x,'slotId,status')||!want.has(x.slotId)||seen.has(x.slotId)||!Object.hasOwn(PX_RES,x.status))return false;seen.add(x.slotId);if(x.status==='registered')n++;}
  return n===b.registered;}
 function pxSpecOk(b,op,subjectId){return ckKeys(b,'operationId,subjectId,waitlisted')&&b.operationId===op&&b.subjectId===subjectId&&typeof b.waitlisted==='boolean';}
 function pxSpecRelOk(b,op,userId){
  if(!ckKeys(b,'operationId,released,removed,results')||b.operationId!==op||b.released!==0||!Array.isArray(b.results)||b.results.length!==1)return false;
  const x=b.results[0];if(!ckKeys(x,'kind,status,userId')||x.kind!=='spectator'||x.userId!==userId||!['removed','already'].includes(x.status))return false;
  return b.removed===(x.status==='removed'?1:0);}
 function pxRelOk(b,op,slotId){
  if(!ckKeys(b,'operationId,released,removed,results')||b.operationId!==op||b.removed!==0||!Array.isArray(b.results)||b.results.length!==1)return false;
  const x=b.results[0];if(!ckKeys(x,'kind,slotId,status')||x.kind!=='slot'||x.slotId!==slotId||!['released','already'].includes(x.status))return false;
  return b.released===(x.status==='released'?1:0);}
 async function pxModRun(m,reason){
  const c=m.ctx;if(px!==c||pxModal!==m)return;
  const ans=m.kind==='answers',sent=ans?pxAnsDiff(m.qs,m.ans.drafts):[],slotIds=ans||m.kind==='spectate'||m.spec?[]:m.kind==='register'?m.free.filter(x=>m.picked.has(x.slotId)).map(x=>x.slotId):[m.slot.slotId];
  // 内容（対象者・フェーズ・理由・枠／設問ごとの値と expectedAt）が同じなら同じ操作番号。内容を変えたら新しい操作番号（結果不明のときは入力欄を固定するので、再送は常に同じ内容）。
  const spec=m.kind==='spectate',sig=JSON.stringify([m.subjectId,m.phaseId||'',reason,m.spec?'spectator':'',ans?sent.map(x=>[x.q.id,x.after,x.q.updatedAt]):slotIds,!!m.exception]);if(!m.op||m.sig!==sig){m.op=createUuid();m.sig=sig;}
  const op=m.op,verb=m.verb;m.error='';m.busy=true;m.sentCount=sent.length;pxModFill(m);
  const payload=ans?{operationId:op,subjectId:m.subjectId,phaseId:m.phaseId,reason,answers:Object.fromEntries(sent.map(x=>[x.q.id,{value:x.after,expectedAt:x.q.updatedAt}]))}:m.kind==='spectate'?{operationId:op,subjectId:m.subjectId,phaseId:m.phaseId,reason}:m.kind==='register'?{operationId:op,subjectId:m.subjectId,phaseId:m.phaseId,reason,slotIds,...(m.exception?{partException:true}:{})}:{operationId:op,batches:[{reason,slots:m.spec?{}:{[slotIds[0]]:m.subjectId},spectators:m.spec?[m.subjectId]:[]}]};
  const r=await pxPost(c,ans?'/proxy/answers':m.kind==='spectate'?'/proxy/spectators':m.kind==='register'?'/proxy/registrations':'/releases',payload,m.ctl.signal);
  if(px!==c||pxModal!==m)return;
  m.busy=false;const b=r.body,st=r.status,code=b&&typeof b.code==='string'?b.code:'';
  if(st===200&&(ans?pxAnsOk(b,op,m.subjectId,sent.length):m.kind==='spectate'?pxSpecOk(b,op,m.subjectId):m.kind==='register'?pxRegOk(b,op,m.subjectId,slotIds):m.spec?pxSpecRelOk(b,op,m.subjectId):pxRelOk(b,op,slotIds[0]))){pxModDone(m,b,slotIds);return;}
  if(st===401){pxUnauth(c);return;}
  const stop=(text,o)=>{m.op=null;m.sig=null;m.unknown=false;m.locked=false;m.error=text+verb+'は実行していません。'+(ans&&o?.refresh?'入力中の回答の下書きは破棄されます。':'');if(o?.stale)m.stale=true;if(o?.refresh)m.refresh=true;if(o?.deselect)m.deselect=true;pxModFill(m);};
  if(st===404){m.dead=true;stop('イベントがないか、代理登録の権限がありません。',{stale:true});return;}
  if(st===403){stop(PX_MSG.forbidden);return;}
  if(st===429){stop(PX_MSG.throttled);return;}
  if(st===422){stop(PX_MSG.unjudged,{stale:true});return;}
  if(st===400){if(code==='reason')stop(PX_ERR.reason);else if(code==='answers')stop(PX_ANS.bad);else if(code==='subjectId')stop(PX_MSG.subject,{stale:true,deselect:true});else stop('入力を受け付けられませんでした。');return;}
  if(st===409&&code==='notifyUnavailable'){stop('本人へ通知できないため、変更しませんでした。',{stale:true});return;}
  if(st===409&&code==='phaseChanged'){stop('受付中のフェーズが変わりました。最新の状況を読み込み直します。',{stale:true,refresh:true});return;}
  if(st===409&&code==='phaseClosed'){stop('現在は代理登録を受け付けていません。',{stale:true,refresh:true});return;}
  if(st===409&&code==='assignmentChanged'){stop('登録の状況が変わっています。最新の状況を読み込み直します。',{stale:true,refresh:true});return;}
  if(st===409&&code==='pickLimit'){const k=['maxPicks','currentSongs','requestedSongs'].every(x=>pxIntOk(b[x]));stop('このフェーズで選べる曲数を超えます。'+(k?'（上限'+b.maxPicks+'曲・登録済み'+b.currentSongs+'曲・今回'+b.requestedSongs+'曲）':''));return;}
  if(st===409&&code==='compatibility'){m.askException=true;stop('同じ曲で選べるのは、1つのパート、または声1つと楽器1つまでです。それでも兼ねる場合は「兼務の例外として登録する」にチェックを入れてください。');return;}
  if(st===409&&code==='capacity'){stop(spec?'参加人数の上限に達しているため申し込めません。':'参加人数の上限に達しているため登録できません。');return;}
  if(st===409&&spec&&code==='performer'){stop('すでに演奏者として登録されています。',{stale:true,refresh:true});return;}
  if(st===409&&spec&&code==='already'){stop('すでに観覧として申し込まれています。',{stale:true,refresh:true});return;}
  if(st===409&&spec&&code==='waiting'){stop('すでにキャンセル待ちです。',{stale:true,refresh:true});return;}
  if(st===409&&spec&&code==='waitlistClosed'){stop('参加人数の上限に達しており、キャンセル待ちも受け付けていません。');return;}
  if(st===409&&code==='answerChanged'&&ans){pxAnsConflict(m,b);return;}
  if(st===409&&code==='notParticipant'&&ans){stop(PX_ANS.notParticipant,{stale:true,refresh:true});return;}
  if(st===409&&code==='operationId'){stop('この操作番号は別の内容で使用済みです。もう一度お試しください。');return;}
  // 通信失敗・5xx・形式違いの200・未知のコード：実行されたか分からない。入力を固定し、同じ操作番号・同じ内容でだけ再送する。
  m.unknown=true;m.locked=true;m.error=(st===500?'サーバーでエラーが発生しました。':st===0?'通信できませんでした。':'サーバーの応答を確認できませんでした。')+verb+'が実行されたかどうかを確認できません。もう一度押すと同じ操作番号で再送します（二重には'+verb+'されません）。';pxModFill(m);}
 function pxModDone(m,b,slotIds){
  m.op=null;m.sig=null;m.unknown=false;m.locked=false;m.refresh=true;
  if(m.kind==='answers'){pxAnsDone(m,b);return;}
  if(m.kind==='release'){
   if(b.released===1||b.removed===1){toast(m.spec?'観覧の申込みを解除しました。本人へ通知されます':'登録を削除しました。本人へ通知されます');pxModClose();return;}
   m.result={title:'すでに解除されています（変更はありません）',rows:[],note:'本人への通知は送られていません。'};pxModFill(m);return;}
  if(m.kind==='spectate'){toast(b.waitlisted?'キャンセル待ちとして申し込みました。本人へ通知されます':'観覧として申し込みました。本人へ通知されます');pxModClose();return;}
  const label=new Map(m.free.map(x=>[x.slotId,x.title+' / '+x.partName]));
  if(b.registered===slotIds.length){toast('代理で登録しました。本人へ通知されます'+(b.spectatorConverted?'（観覧のみから演奏へ切り替わりました）':''));pxModClose();return;}
  m.result={title:b.registered>0?b.registered+'件を登録しました。一部は登録できませんでした':'登録できませんでした（変更はありません）',rows:b.results.map(x=>({status:x.status,label:label.get(x.slotId)||'（枠）',text:PX_RES[x.status]})),note:(b.registered>0?'登録できた分は本人へ通知されます。':'本人への通知は送られていません。')+(b.spectatorConverted?'観覧のみの申込みは演奏へ切り替わりました。':'')};
  pxModFill(m);}
 // 閉じる。作業が反映された・状況が変わったときは、対象者の現状を読み直し、イベント詳細も取り直す。権限を失ったときはタブを閉じる。
 function pxModClose(quiet){
  const m=pxModal;pxModal=null;if(!m)return;
  m.ctl.abort();
  if(m.kind==='answers')document.querySelector('#dialog-body')?.replaceChildren(); // 確認画面の自由記述をDOMへ残さない
  const d=document.querySelector('#dialog'),cancel=document.querySelector('#cancel'),submit=document.querySelector('#modal-submit');
  if(d){delete d.dataset.proxyEdit;if(d.open)d.close();}
  if(cancel){cancel.onclick=null;cancel.disabled=false;}if(submit)submit.disabled=false;document.querySelector('#modal-form')?.removeAttribute('aria-busy');
  if(quiet)return;
  const c=m.ctx;if(px!==c||c.hidden)return;
  if(m.dead){pxGone(c);c.options.overviewSaved?.();return;}
  if(m.deselect){c.selectedId=null;c.subject=null;c.subjectErr=true;c.subjectMsg=PX_MSG.subject;pxPaint();}
  else if(m.refresh&&c.selectedId!==null)pxSelect(c.selectedId,true);
  if(m.refresh)c.options.overviewSaved?.();
  (document.querySelector('#pm-answers-review:not([disabled])')||document.querySelector('#pm-register:not([disabled])')||document.querySelector('#pm-query'))?.focus();}
 // ---- 代理の回答更新（代理登録の設計書 6.3 PR⑧。docs/ui/PROXY-UI-ANSWERS-CONNECTION.ja.md）。現状の「設問への回答」の「回答を変更」で下書きを作り、確認ダイアログ（#dialog。変更前→後の差分・理由）から POST /proxy/answers へ送る。 ----
 // 下書き（YES/NO・自由記述）はこのページのメモリ（c.ans）と入力欄だけに置く。端末ストレージ・URL・console・DOM属性へ出さない。自由記述の内容は確認ダイアログの差分にだけ出し（先頭100文字まで）、結果・toast・閉じた後の画面には残さない。
 // 送信するのは変更した設問だけで、各設問に「現状読取で得た updatedAt」を expectedAt として付ける。1つでも違えば409 answerChanged（何も保存しない）：最新を取得し直し、差分を再確認させる（黙って上書きしない）。
 // 結果不明（通信失敗・5xx・形式違いの200）は登録・削除と同じ規則（同じ操作番号・同じ内容。入力固定）。成功は応答を検査してから表示し、全件変更のときだけ toast。changed=0 は「変更はありません」。
 const PX_ANS={bad:'回答の内容を受け付けられませんでした。必須の設問が空でないか、文字数・使えない文字を確認してください。',notParticipant:'参加登録のない参加者の回答は更新できません。先にパートを登録してください。',none:'変更がありません。回答を変えてから確認してください。',conflict:'他の人が先に回答を更新していました。最新の内容との差分を確認して、よければもう一度「更新する」を押してください。更新は実行していません。',refetchFail:'最新の回答を取得できませんでした。'};
 const pxCanAnswer=c=>!!c.subject&&c.v?.phaseKind==='Custom'&&c.subject.selfState!=='none'&&c.subject.questions.length>0;
 const pxAnsAfter=(q,d)=>q.type==='Text'?d.trim():d;
 // 変更のある設問だけ（下書きが現状と同じ・前後の空白だけの違いは変更に数えない）。
 function pxAnsDiff(qs,drafts){const out=[];if(!drafts)return out;for(const q of qs){const d=drafts.get(q.id);if(typeof d!=='string'||d===q.value)continue;const after=pxAnsAfter(q,d);if(after!==q.value)out.push({q,after});}return out;}
 const pxAnsDirty=c=>!!c.ans&&!!c.subject&&pxAnsDiff(c.subject.questions,c.ans.drafts).length>0;
 const pxAnsBadChars=t=>/[\u0000-\u0008\u000b\u000c\u000e-\u001f\u007f-\u009f]/.test(t)||/[\ud800-\udbff](?![\udc00-\udfff])|(?<![\ud800-\udbff])[\udc00-\udfff]/.test(t);
 function pxAnsInvalid(ch){for(const x of ch){if(x.q.required&&x.after==='')return '必須の設問は空にできません：'+x.q.text;if(x.after.length>2000)return '回答は2000文字以内で入力してください：'+x.q.text;if(pxAnsBadChars(x.after))return '使えない文字が含まれています：'+x.q.text;}return '';}
 function pxAnsStart(){const c=px;if(!c||c.editing||c.ans||!c.subject||c.reading||pxModal||!pxCanAnswer(c))return;c.ans={subjectId:c.subject.userId,drafts:new Map(c.subject.questions.map(q=>[q.id,q.value])),error:''};c.pending=null;pxPaint();}
 function pxAnsOpen(){
  const c=px,d=document.querySelector('#dialog');if(!c||c.hidden||c.editing||!c.ans||!c.subject||c.reading||pxModal||!d||d.open||overviewSave.busy||!pxCanAnswer(c))return;
  const ch=pxAnsDiff(c.subject.questions,c.ans.drafts);
  const bad=ch.length?pxAnsInvalid(ch):PX_ANS.none;if(bad){c.ans.error=bad;pxPaint();return;}
  const s=c.subject;c.options.notice('回答を更新','');
  pxModal={ctx:c,kind:'answers',verb:'更新',subjectId:s.userId,name:s.displayName,phaseId:s.phaseId,qs:s.questions.map(q=>({...q})),ans:c.ans,conflict:new Set(),sentCount:0,reason:'',op:null,sig:null,ctl:new AbortController(),busy:false,unknown:false,locked:false,stale:false,result:null,error:'',refresh:false,dead:false,deselect:false};
  d.dataset.proxyEdit='answers';pxModFill(pxModal);}
 // 自由記述は先頭100文字まで（確認画面だけ）。
 function pxAnsShow(q,v){if(v==='')return '未回答';const t=[...v];return q.type==='Text'&&t.length>100?t.slice(0,100).join('')+'…（長いため先頭のみ表示）':v;}
 function pxAnsConfirmNodes(m){
  const el=rqEl,nodes=[],ch=pxAnsDiff(m.qs,m.ans.drafts);
  nodes.push(el('p',{class:'notice',id:'proxy-notify-note'},m.name+' さんの回答を、次のとおり更新します。あなたの名前を添えて、本人へメールとイベント画面で通知されます（省略できません）。理由・回答の内容は本人への通知に含まれません。監査には、YES/NOは前後の値、自由記述は「更新」だけが記録されます（理由も記録されます）。'));
  if(!ch.length)nodes.push(el('p',{id:'proxy-ans-nochange',class:'error',role:'status'},'変更はありません。'));
  else{const ul=el('ul',{id:'proxy-ans-diff'});for(const x of ch){const li=el('li',{'data-conflict':String(m.conflict.has(x.q.id))});li.append(el('strong',{},x.q.text),el('br'),el('span',{class:'proxy-ans-from'},'変更前：'+pxAnsShow(x.q,x.q.value)),el('span',{},' → '),el('span',{class:'proxy-ans-to'},'変更後：'+pxAnsShow(x.q,x.after)));if(m.conflict.has(x.q.id))li.append(el('br'),el('span',{class:'error'},'他の人が先に更新していました（最新の内容との差分です）。'));ul.append(li);}nodes.push(ul);}
  return nodes;}
 function pxAnsOk(b,op,subjectId,n){return ckKeys(b,'changed,operationId,status,subjectId')&&b.operationId===op&&b.subjectId===subjectId&&b.status==='updated'&&Number.isSafeInteger(b.changed)&&b.changed>=0&&b.changed<=n;}
 function pxAnsDone(m,b){
  const n=m.sentCount,k=b.changed;m.ctx.ans=null;
  if(k===n){toast('回答を更新しました。本人へ通知されます');pxModClose();return;}
  m.result=k===0?{title:'変更はありません（すでに同じ内容でした）',rows:[],note:'本人への通知は送られていません。'}:{title:k+'件の設問を更新しました（残り'+(n-k)+'件はすでに同じ内容でした）',rows:[],note:'更新した分は本人へ通知されます。'};
  pxModFill(m);}
 // 409 answerChanged：対象者の最新を取得し直し（閲覧は監査に記録される）、下書きは「自分が変えた設問」だけ残して、差分を再確認させる。自分が触っていない設問は最新の値へ追従する（上書きして戻さない）。
 async function pxAnsConflict(m,b){
  const c=m.ctx;m.op=null;m.sig=null;m.unknown=false;m.locked=false;m.busy=true;m.error='';pxModFill(m);
  const r=await pxPost(c,'/proxy/subject',{userId:m.subjectId},m.ctl.signal);
  if(px!==c||pxModal!==m)return;m.busy=false;
  if(r.status===401){pxUnauth(c);return;}
  if(r.status===404){m.dead=true;m.stale=true;m.error='イベントがないか、代理登録の権限がありません。更新は実行していません。';pxModFill(m);return;}
  if(r.status!==200||!pxSubjectOk(r.body,m.subjectId)||c.ans!==m.ans){m.stale=true;m.refresh=true;m.error=PX_ANS.refetchFail+'更新は実行していません。入力中の回答の下書きは破棄されます。';pxModFill(m);return;}
  const old=new Map(m.qs.map(q=>[q.id,q])),drafts=new Map(),conflict=new Set(),ids=Array.isArray(b?.questionIds)?b.questionIds.filter(x=>typeof x==='string'):[];
  for(const q of r.body.questions){const o=old.get(q.id),d=m.ans.drafts.get(q.id),mine=!!o&&typeof d==='string'&&d!==o.value;
   if(mine){drafts.set(q.id,d);if(o.updatedAt!==q.updatedAt||ids.includes(q.id))conflict.add(q.id);}else drafts.set(q.id,q.value);}
  m.ans.drafts=drafts;m.qs=r.body.questions.map(q=>({...q}));m.conflict=conflict;
  c.subject=r.body;c.subjectMsg='';c.subjectErr=false;pxPaint();
  m.error=PX_ANS.conflict;pxModFill(m);}
 window.addEventListener('pagehide',()=>pxReset());
 window.addEventListener('hashchange',()=>{if(px&&location.hash.split('?')[0]!=='#/events/'+encodeURIComponent(px.eventId))pxReset();});
 // ---- 代理で操作（タイムテーブル。T28 PR28-1〜3。docs/ui/PROXY-TIMETABLE-CONNECTION.ja.md・docs/ui/EVENT-TABS-MERGE-DESIGN.ja.md 2章）。 ----
 // mockに無い追加（wwwroot は変更しない）。イベント詳細の「タイムテーブル」区画の見出し行へ「代理で操作」を足し、押すと表の上に対象者のバー（#proxy-bar）が出て、表の枠から代理登録・代理の削除・対象者の切替ができる。回答の更新はバーの中。
 // 既定はOFF。OFFのときは入口のボタンを足すだけで、表・本人の登録欄のDOMは今と同じ。入口は canManage（全体管理者・担当管理者）で編集モード外のときだけ作る。編集モード・権限喪失（404）・利用者変更・画面離脱でモードは終わる。
 // 対象者・現状・回答の下書き・確認ダイアログ・送信は、上の代理登録の節の状態（px）と関数を使う（同じAPI・同じ通知・同じ監査。ここでは通信先を増やさない）。読むのは「検索」「対象者を選ぶ」「最新を取得」だけ。モードをONにしただけ・定期再取得では読まない。
 // モード中の本人の登録は無効にする（enButtonState／enPanel）。本人の選択（en.selected）は消さず、モードを終えれば元に戻る。代理の選択（pm.picked）は本人の選択とは別の集合で、本人の登録へは送らない。
 // 状態はこのページのメモリだけ。端末へ保存せず、URL・DOM属性へ対象者のIDを出さない（枠のIDは詳細で既に公開されている値）。表示文は textContent だけで挿入する。
 let pm=null;
 const pmOn=()=>!!pm&&pm.on===true;
 const PM_INTRO='対象の参加者を探すか、表の登録済みの枠を押して選んでください。空き枠（＋ 代理で選択）を選んで「選んだ枠を代理で登録」を押すと、確認のうえ登録します。対象者の枠の「✕」は登録の削除です（理由つき・すぐに反映・本人へ通知）。';
 const PM_CELL_FREE='＋ 代理で選択';
 function pmCanPick(c){return !!c&&!!c.subject&&!c.reading&&!c.ans&&!pxModal&&pxCanRegister(c);}
 // 終了（権限喪失・404など）。表を元の状態へ戻すため描き直す。
 function pmEnd(){if(!pm||!pm.on)return;pm.on=false;pm.picked.clear();pm.notice='';if(pm.v&&pm.options)render(pm.v,pm.options);}
 function pmToggle(){
  const c=px;if(!pm||!c||c.hidden||c.editing||pxModal||!pm.v||!pm.options)return;
  pm.on=!pm.on;pm.picked.clear();pm.notice='';
  render(pm.v,pm.options);document.querySelector('#proxy-mode')?.focus();}
 function pmMount(v,options,editing,snap){
  const key=options.userId+'|'+v.id;
  if(!pm||pm.key!==key)pm={key,on:false,picked:new Set(),notice:'',v:null,options:null};
  pm.v=v;pm.options=options;
  const wasOn=pm.on; // ONのまま編集モード等へ入ったとき、先に表へ付いた代理モードの枠の見た目（enPaintのpmCells）を残さないよう、OFFで描き直す
  if(!v.canManage||editing||!px||px.hidden){pm.on=false;pm.picked.clear();pm.notice='';if(wasOn)render(v,options);return;}
  const panel=options.app.querySelector('.event-layout > div > section.panel'),head=panel?.querySelector('.toolbar');if(!panel||!head)return;
  const btn=rqEl('button',{type:'button',id:'proxy-mode',class:'compact','aria-pressed':String(pm.on)},pm.on?'代理操作を終了':'代理で操作');btn.onclick=()=>pmToggle();head.append(btn);
  if(!pm.on)return;
  const hint=panel.querySelector('.mobile-hint');if(!hint){pm.on=false;return;}
  hint.before(rqEl('section',{id:'proxy-bar','aria-label':'代理で操作'}));
  // 他の人に取られた・無くなった枠は選択から外して知らせる（対象者本人が登録した枠は黙って外す）。
  const free=new Set(v.slots.filter(s=>s.displayName===null&&typeof s.userId!=='string').map(s=>s.id)),sid=px.subject?.userId;let lost=0;
  for(const id of [...pm.picked])if(!free.has(id)){pm.picked.delete(id);const s=v.slots.find(x=>x.id===id);if(!(s&&sid&&s.userId===sid))lost++;}
  if(lost)pm.notice=lost+'枠は他の人に取られたか無くなったため、選択から外しました。';
  pmPaint();
  if(snap&&snap.px&&snap.sel.startsWith('#pm-')){const f=options.app.querySelector(snap.sel);if(f&&!f.disabled){const t=px.touched;f.focus({preventScroll:true});px.touched=t;}}}
 // 表の枠を状態に合わせる。表のDOMは描き直さず、モード中だけ各枠のボタンの表示・動作を差し替える（OFFのDOMは変えない）。
 function pmCellMap(v,app){
  const trs=[...app.querySelectorAll('.event-layout table.board tbody tr')];if(trs.length!==v.timetable.rows.length)return null;
  const out=[];
  v.timetable.rows.forEach((row,i)=>{if(row.kind!=='Song')return;v.definitions.forEach((d,k)=>{
   const td=trs[i].children[5+k],slots=v.slots.filter(s=>s.songId===row.songId&&s.definitionId===d.id);if(!td)return;
   const btns=[...td.querySelectorAll('button.cell')];if(btns.length!==slots.length)return;
   slots.forEach((s,j)=>out.push({s,b:btns[j]}));});});
  return out;}
 function pmCells(){
  const c=px;if(!pmOn()||!c||c.hidden||!pm.v||!pm.options)return;
  const map=pmCellMap(pm.v,pm.options.app);if(!map)return;
  const sid=c.subject?c.subject.userId:null,can=pmCanPick(c),idle=!c.reading&&!pxModal;
  for(const {s,b} of map){
   b.dataset.pmSlot=s.id;
   if(s.displayName===null){const on=pm.picked.has(s.id);b.className='cell empty'+(on?' selected':'');b.setAttribute('aria-pressed',String(on));b.textContent=PM_CELL_FREE;b.disabled=!can;b.onclick=()=>pmPick(s.id);}
   else if(typeof s.userId!=='string'){b.disabled=true;}
   else if(s.isOwn){b.disabled=true;b.title='自分自身は代理の対象にできません';b.onclick=null;}
   else if(sid!==null&&s.userId===sid){b.classList.add('proxy-target');b.textContent=s.displayName+' ✕';b.setAttribute('aria-label',s.displayName+' さんの登録を代理で削除');b.disabled=!idle||!!c.ans;b.onclick=()=>pxRelOpen(s.id);}
   else{b.setAttribute('aria-label',s.displayName+' さんを代理の対象にする');b.disabled=!idle;b.onclick=()=>pxSelect(s.userId);}}}
 function pmPick(id){const c=px;if(!pmOn()||!pmCanPick(c))return;if(pm.picked.has(id))pm.picked.delete(id);else pm.picked.add(id);pm.notice='';pmCells();pmPaint();}
 function pmAnsForm(c){
  const el=rqEl,a=c.ans,box=el('div',{id:'pm-answers-form'});
  c.subject.questions.forEach((q,i)=>{
   const f=el('fieldset',{class:'proxy-ans-q','data-qtype':q.type});f.append(el('legend',{},q.text+(q.required?'（必須）':'（任意）')));
   const cur=a.drafts.get(q.id)??'';
   if(q.type==='YesNo'){for(const [v,t] of [['','未回答'],['YES','YES'],['NO','NO']]){const l=el('label',{class:'inline'}),r=el('input',{type:'radio',name:'PmAns'+i,value:v,id:'pm-ans-'+i+'-'+(v||'none')});r.checked=cur===v;r.onchange=()=>{if(px===c&&c.ans===a){a.drafts.set(q.id,v);a.error='';c.touched=Date.now();}};l.append(r,t);f.append(l);}}
   else{const ta=el('textarea',{id:'pm-ans-'+i,name:'PmAns'+i,maxlength:'2000',rows:'3'});ta.value=cur;ta.oninput=()=>{if(px===c&&c.ans===a){a.drafts.set(q.id,ta.value);a.error='';c.touched=Date.now();}};for(const t of ['focus','keydown'])ta.addEventListener(t,()=>{if(px===c)c.touched=Date.now();});f.append(ta);}
   box.append(f);});
  const review=el('button',{type:'button',id:'pm-answers-review',class:'primary'},'回答の変更を確認'),drop=el('button',{type:'button',id:'pm-answers-discard'},'下書きを破棄');
  review.onclick=()=>pxAnsOpen();drop.onclick=()=>{if(px===c&&c.ans===a){c.ans=null;c.pending=null;pxPaint();document.querySelector('#pm-answers-edit')?.focus();}};
  box.append(el('p',{class:a.error?'error':'tiny muted',id:'pm-answers-error',role:a.error?'alert':'status'},a.error||'変更した設問だけが更新されます。確認画面で変更前と変更後を見比べてから送信します。'),review,drop);return box;}
 function pmPaint(){
  const c=px,bar=document.querySelector('#proxy-bar');if(!pmOn()||!c||c.hidden||!bar){pmCells();return;}
  const el=rqEl,a=document.activeElement,keep=a&&bar.contains(a)&&a.id?a.id:null,pos=keep==='pm-query'||(keep&&a.tagName==='TEXTAREA')?[a.selectionStart,a.selectionEnd]:null;
  const title=el('p',{id:'pm-title'},'代理で操作中'),intro=el('p',{class:'tiny muted',id:'pm-intro'},PM_INTRO);title.style.fontWeight='700';
  const form=el('form',{id:'pm-search-form',novalidate:'novalidate',autocomplete:'off'}),label=el('label'),cap=el('span',{class:'compact-caption'},'対象の参加者（表示名またはメールアドレス。入力すると自動で絞り込みます・空のときは一覧から選べます）');
  const input=el('input',{id:'pm-query',name:'PmQuery',type:'text',maxlength:'50',autocomplete:'off'});input.value=c.query;
  input.addEventListener('input',()=>{if(px===c){c.query=input.value;c.touched=Date.now();pxTyped();}});
  for(const t of ['focus','keydown'])input.addEventListener(t,()=>{if(px===c)c.touched=Date.now();});
  label.append(cap,input);
  const go=el('button',{type:'submit',id:'pm-search',class:'primary'},c.searching?'検索しています':'検索');if(c.searching)go.disabled=true;
  form.onsubmit=e=>{e.preventDefault();pxSearch();};form.append(label,go);
  if(!c.listed&&!c.searching&&!c.editing&&c.query.trim()===''&&!c.listTried){c.listTried=true;queueMicrotask(()=>{if(px===c)pxSearch();});}
  const status=el('p',{id:'pm-search-status',class:c.searchErr?'error':'tiny muted',role:c.searchErr?'alert':'status','aria-live':'polite'},c.searchMsg),list=el('ul',{id:'pm-candidates'});
  for(const x of c.candidates){const li=el('li'),b=el('button',{type:'button','data-pm-user':x.userId,'aria-pressed':String(c.selectedId===x.userId)},x.displayName+'（'+PX_PART[x.participation]+'）');b.onclick=()=>pxSelect(x.userId);li.append(b);list.append(li);}
  if(c.hasMore&&c.query.trim()===''){const li=el('li'),mb=el('button',{type:'button',id:'pm-more'},'さらに表示');if(c.searching)mb.disabled=true;mb.onclick=()=>pxSearch(true);li.append(mb);list.append(li);}
  const sub=el('div',{id:'pm-subject'});
  if(c.selectedId===null)sub.append(el('p',{class:c.subjectErr?'error':'tiny muted',id:'pm-subject-empty',role:c.subjectErr?'alert':'status'},c.subjectErr?c.subjectMsg:'対象の参加者を選ぶと、現在の登録パートと回答を表示します。'));
  else if(c.reading)sub.append(el('p',{role:'status',id:'pm-subject-status'},c.subjectMsg));
  else{
   const reload=el('button',{type:'button',id:'pm-reload'},'最新を取得');reload.onclick=()=>{if(px===c&&!c.reading&&c.selectedId!==null)pxSelect(c.selectedId);};
   if(c.pending!==null){const d=el('div',{id:'pm-discard',role:'alert',class:'notice'});d.append(el('p',{},'回答の下書きがあります。切り替える（または最新を取得する）と、入力中の回答は破棄されます。'));const yes=el('button',{type:'button',id:'pm-discard-yes',class:'danger'},'破棄して切り替える'),no=el('button',{type:'button',id:'pm-discard-no'},'このまま続ける');yes.onclick=()=>{if(px!==c||c.pending===null)return;const id=c.pending;c.pending=null;pxSelect(id,true);};no.onclick=()=>{if(px!==c)return;c.pending=null;pxPaint();document.querySelector('#pm-answers-review')?.focus();};d.append(yes,no);sub.append(d);}
   if(c.subject===null)sub.append(el('p',{role:'alert',class:'error',id:'pm-subject-error'},c.subjectMsg),reload);
   else{
    const s=c.subject,n=pm.picked.size,can=pmCanPick(c);
    sub.append(el('p',{id:'pm-subject-name'},s.displayName+' さん：'+PX_PART[s.selfState]+'・現在のフェーズで登録している曲数 '+s.ownPhaseSongs+'曲（上限 '+s.maxPicks+'曲）'),el('p',{class:'tiny muted',id:'pm-slots'},s.slots.length?'登録中のパート：'+s.slots.length+'件（表の「名前 ✕」を押すと、理由つきで削除します）':'登録しているパートはありません。'));
    const reg=el('button',{type:'button',id:'pm-register',class:'primary'},'選んだ枠を代理で登録');if(!can||n===0)reg.disabled=true;reg.onclick=()=>pxRegOpen([...pm.picked]);
    sub.append(el('p',{id:'pm-picked',role:'status'},'選んだ空き枠：'+n),reg);
    if(s.selfState==='spectator'){const sr=el('button',{type:'button',id:'pm-spectate-release',class:'danger'},'観覧の申込みを解除');if(c.ans)sr.disabled=true;sr.onclick=()=>pxSpecRelOpen();sub.append(sr);}
    if(s.selfState==='none'){const sp=el('button',{type:'button',id:'pm-spectate'},'観覧として代理で申込む');if(!pxCanSpectate(c)||c.ans)sp.disabled=true;sp.onclick=()=>pxSpecOpen();sub.append(sp);}
    if(c.ans&&!c.editing)sub.append(el('p',{class:'tiny muted',id:'pm-register-note'},'回答の下書き中は、パートの登録・削除はできません。'));
    else if(!pxCanRegister(c))sub.append(el('p',{class:'tiny muted',id:'pm-register-note'},'現在は代理登録を受け付けていません（受付中のフェーズではないか、選べる曲数が0です）。登録の削除はできます。'));
    const qs=s.questions;sub.append(el('h4',{id:'pm-answers-title'},'設問への回答（'+qs.length+'）'));
    if(qs.length===0)sub.append(el('p',{id:'pm-questions-empty'},'使用中の設問はありません。'));
    else if(c.ans)sub.append(pmAnsForm(c));
    else{const ul=el('ul',{id:'pm-questions'});for(const q of qs){const li=el('li',{'data-answered':String(q.value!=='')});li.append(el('strong',{},q.text),el('span',{class:'tiny muted'},q.required?'（必須）':'（任意）'),el('br'),el('span',{class:'proxy-answer'},pxAnswer(q)));ul.append(li);}sub.append(ul);
     const ok=pxCanAnswer(c),ed=el('button',{type:'button',id:'pm-answers-edit'},'回答を変更');if(!ok)ed.disabled=true;ed.onclick=()=>{pxAnsStart();document.querySelector('#pm-ans-0, #pm-ans-0-none')?.focus();};sub.append(ed);
     if(!ok)sub.append(el('p',{class:'tiny muted',id:'pm-answers-note'},s.selfState==='none'?'参加登録のない参加者の回答は更新できません。先にパートを登録してください。':'現在は代理で回答を更新できません（受付中のフェーズではありません）。'));}
    sub.append(reload);}}
  const nodes=[title,intro,form,status,list];if(pm.notice)nodes.push(el('p',{class:'tiny error',id:'pm-notice',role:'status'},pm.notice));nodes.push(sub);
  bar.replaceChildren(...nodes);
  if(keep){const f=bar.querySelector('#'+keep);if(f&&!f.disabled){const t=c.touched;f.focus({preventScroll:true});if(pos&&f.setSelectionRange)f.setSelectionRange(pos[0],pos[1]);c.touched=t;}}
  pmCells();}
 // ---- 管理者の受付取消（WP19 PR⑩）。チェックインタブの受付済み行の「受付を取消」から POST /api/ui/events/{id}/receptions/cancel へ接続する。 ----
 // 既存の確認モーダル（#dialog。理由入力なし）で確認してから送る。入力は operationId・receptionId・expectedVersion（行のreception.version）の3項目だけ。取消しても受付行・QR読取りは消えず、取消済みとして残る。取消後は手動受付・QRの再受付ができる（新しい受付行）。
 // operationId はモーダルごとに作り、結果不明（通信失敗・500・形式違いの200）の再送だけ同じ値を再利用する（サーバーが冪等に扱う）。成功を応答で確認するまで成功とは表示しない。取消済みの再取消（status already）は中立表示。
 let cnModal=null;
 const cnButton=(p,editing,esc)=>p.reception.state!=='received'?'':'<button type="button" data-cancel-reception="'+esc(p.userId)+'"'+(editing?' disabled title="編集中は使用できません"':'')+'>受付を取消</button>';
 function cnBind(table){table.addEventListener('click',e=>{const b=e.target?.closest?.('[data-cancel-reception]');if(b&&!b.disabled)cnOpen(b.dataset.cancelReception);});}
 function cnDoneParse(b,op,receptionId){return ckKeys(b,'operationId,receptionId,status,version')&&b.operationId===op&&b.receptionId===receptionId&&(b.status==='cancelled'||b.status==='already')&&Number.isSafeInteger(b.version)&&b.version>=0;}
 function cnOpen(userId){
  const c=ck,d=document.querySelector('#dialog');if(!c||c.hidden||c.editing||!d||d.open||cnModal||mnModal||scModal||rqModal||overviewSave.busy)return;
  const p=c.data?.participants.find(x=>x.userId===userId);if(!p||p.reception.state!=='received')return;
  c.options.notice('受付の取消の確認','');
  const r=p.reception,m=cnModal={ctx:c,userId,name:p.displayName,reading:p.reading,receptionId:r.receptionId,version:r.version,at:r.at,actor:r.actorDisplayName,method:r.method,op:null,busy:false,dead:false,unknown:false,stale:false,error:''};
  d.dataset.receptionCancel='confirm';cnFill(m);}
 function cnFill(m){
  const d=document.querySelector('#dialog');if(cnModal!==m||!d?.open)return;
  const body=document.querySelector('#dialog-body'),submit=document.querySelector('#modal-submit'),cancel=document.querySelector('#cancel'),el=rqEl;
  document.querySelector('#modal-error').textContent=m.error;
  cancel.onclick=()=>{if(!m.busy)d.close();};
  document.querySelector('#dialog-title').textContent='受付の取消の確認';
  const nodes=[el('h3',{},m.name),el('p',{},m.reading||'読み未設定'),el('p',{},'受付：'+ckDate(m.at)+' ／ '+m.actor+' ／ '+(m.method==='Manual'?'手動':'QR')),
   el('p',{class:'notice'},'この受付を取消します。取消すると未受付に戻り、あらためて受付できます。受付の記録とQR読取りの履歴は消えず、取消済みとして残ります。')];
  if(m.stale){submit.textContent='閉じる';cancel.hidden=true;}
  else{submit.textContent=m.unknown?'結果を確認して再送する':'受付を取消す';cancel.hidden=false;cancel.textContent='閉じる';}
  body.replaceChildren(...nodes);
  submit.disabled=m.busy;cancel.disabled=m.busy;document.querySelector('#modal-form')?.setAttribute('aria-busy',String(m.busy));}
 function cnSubmit(){
  const m=cnModal;if(!m||m.busy||m.dead)return;
  if(m.stale){document.querySelector('#dialog').close();return;}
  cnCancel(m);}
 const CN_STALE={receptionChanged:'この受付はすでに変更されています。取消は実行していません。一覧を更新しました。',versionChanged:'受付の状態が他の操作で更新されています。取消は実行していません。一覧を更新しました。'};
 async function cnCancel(m){
  if(cnModal!==m||ck!==m.ctx)return;
  if(!m.op)m.op=crypto.randomUUID();
  const c=m.ctx,op=m.op,receptionId=m.receptionId;m.error='';m.busy=true;cnFill(m);
  let r;try{r=await overviewSend(c.eventId,JSON.stringify({operationId:op,receptionId,expectedVersion:m.version}),'receptions/cancel',{});}catch{r={status:0};}
  if(cnModal!==m||ck!==c)return;
  m.busy=false;const b=r.body;
  if(r.status===200&&cnDoneParse(b,op,receptionId)){cnClose(true);toast(b.status==='cancelled'?'受付を取消しました':'すでに取消されています（変更はありません）');ckRefreshSoon(c);return;}
  if(r.status===401){c.options.unauthorized?.();return;}
  if(r.status===404){m.dead=true;m.error='このイベントを操作できなくなりました。取消は実行していません。閉じると画面を更新します。';cnFill(m);return;}
  if(r.status===409&&b&&typeof b.code==='string'){
   if(b.code==='operationId'){m.op=null;m.error='操作番号が重複しました。取消は実行していません。もう一度お試しください。';cnFill(m);return;}
   if(Object.hasOwn(CN_STALE,b.code)){m.stale=true;m.error=CN_STALE[b.code];ckRefreshSoon(c);cnFill(m);return;}}
  if(SC_FAIL[r.status]){m.error=SC_FAIL[r.status]+'取消は完了していません。';cnFill(m);return;}
  m.unknown=true;m.error=(r.status===500?'サーバーでエラーが発生しました。':r.status===0?'通信できませんでした。':'サーバーの応答を確認できませんでした。')+'取消が実行されたかどうかを確認できません。もう一度押すと同じ操作番号で再送します（二重には取消されません）。';cnFill(m);ckRefreshSoon(c);}
 function cnClose(quiet){
  const m=cnModal;cnModal=null;if(!m)return;
  const d=document.querySelector('#dialog'),cancel=document.querySelector('#cancel'),submit=document.querySelector('#modal-submit');
  if(d){delete d.dataset.receptionCancel;if(d.open)d.close();}
  if(cancel){cancel.onclick=null;cancel.disabled=false;}if(submit)submit.disabled=false;document.querySelector('#modal-form')?.removeAttribute('aria-busy');
  document.querySelector('[data-cancel-reception]:not([disabled])')?.focus();if(m.dead&&!quiet)m.ctx.options.overviewSaved?.();}
 // ---- 管理者の手動受付（WP19 PR⑨）。チェックインタブの行の「手動受付」から POST /api/ui/events/{id}/receptions（method Manual）へ接続する。 ----
 // 確認モーダル（ReceptionDone必須・ReceptionNote 500字）で「受付対応の確認」を入れて初めて送る。readIdはnull、expectedVersionは行のreception.version。
 // operationId は内容（利用者・メモ）ごとに作り、結果不明（通信失敗・500・形式違いの200）の再送だけ同じ値を再利用する（サーバーが冪等に扱う）。成功を応答で確認するまで成功とは表示しない。
 // メモは担当管理者の画面内（このクロージャのメモリと入力欄）だけに置き、DOM属性・URL・console・端末ストレージへ出さない。受付の取消は別節（PR⑩）。
 let mnModal=null;
 const mnButton=(p,editing,esc)=>{const off=p.reception.state==='received'||editing;return '<button type="button" data-manual-checkin="'+esc(p.userId)+'"'+(off?' disabled':'')+(editing&&p.reception.state!=='received'?' title="編集中は使用できません"':'')+'>手動受付</button>';};
 function mnBind(table){table.addEventListener('click',e=>{const b=e.target?.closest?.('[data-manual-checkin]');if(b&&!b.disabled)mnOpen(b.dataset.manualCheckin);});}
 function mnDoneParse(b,op,userId){return ckKeys(b,'at,method,operationId,receptionId,replayed,userId,version')&&b.operationId===op&&b.userId===userId&&b.method==='Manual'&&typeof b.receptionId==='string'&&SC_GUID.test(b.receptionId)&&ckTime(b.at)&&Number.isSafeInteger(b.version)&&b.version>=1&&typeof b.replayed==='boolean';}
 function mnOpen(userId){
  const c=ck,d=document.querySelector('#dialog');if(!c||c.hidden||c.editing||!d||d.open||mnModal||scModal||rqModal||overviewSave.busy)return;
  const p=c.data?.participants.find(x=>x.userId===userId);if(!p||p.reception.state!=='none')return;
  c.options.notice('手動チェックインの確認','');
  const m=mnModal={ctx:c,userId,name:p.displayName,reading:p.reading,entry:p.entry,songs:c.people.get(userId)?.songs,version:p.reception.version,op:null,opNote:null,checked:false,noteText:'',busy:false,dead:false,unknown:false,stale:false,error:''};
  d.dataset.receptionManual='confirm';mnFill(m);}
 function mnKeep(m){const n=document.querySelector('#reception-note'),k=document.querySelector('#reception-done');if(n)m.noteText=n.value;if(k)m.checked=k.checked;}
 function mnFill(m){
  const d=document.querySelector('#dialog');if(mnModal!==m||!d?.open)return;
  mnKeep(m);
  const body=document.querySelector('#dialog-body'),submit=document.querySelector('#modal-submit'),cancel=document.querySelector('#cancel'),el=rqEl,nodes=[];
  document.querySelector('#modal-error').textContent=m.error;
  cancel.onclick=()=>{if(!m.busy)d.close();};
  document.querySelector('#dialog-title').textContent='手動チェックインの確認';
  nodes.push(el('h3',{},m.name),el('p',{},m.reading||'読み未設定'));
  const songs=el('p'),list=m.entry==='performer'&&Array.isArray(m.songs)?m.songs:[];
  if(list.length){songs.append('曲参加：');list.forEach((s,i)=>{if(i)songs.append(el('br'));songs.append(s.title+' / '+(s.parts||[]).join('・'));});}else songs.textContent=m.entry==='performer'?'曲参加あり':'観覧のみ';
  nodes.push(songs,el('p',{class:'notice'},'QRを使用しない管理者による手動受付です。本人・申込状況を確認してください。'));
  let focus=null;
  if(m.stale){submit.textContent='閉じる';cancel.hidden=true;}
  else{
   const l1=el('label',{class:'inline'}),cb=el('input',{id:'reception-done',name:'ReceptionDone',type:'checkbox',required:''});cb.checked=m.checked;if(m.busy)cb.disabled=true;l1.append(cb,'本人確認と、ドリンクチャージ徴収など必要な受付対応を確認した');
   const l2=el('label'),ta=el('textarea',{id:'reception-note',name:'ReceptionNote',maxlength:'500'});ta.value=m.noteText;if(m.busy)ta.disabled=true;l2.append('受付メモ（任意）',ta);
   {const blk=window.SemCheckinItemView?.modalBlock(m.ctx.eventId,m.userId,m.ctx.options.esc);if(blk)nodes.push(blk);}
   nodes.push(l1,l2);focus=m.unknown?null:'reception-done';
   submit.textContent=m.unknown?'結果を確認して再送する':'受付確認してチェックイン完了';cancel.hidden=false;cancel.textContent='閉じる';
  }
  body.replaceChildren(...nodes);
  submit.disabled=m.busy;cancel.disabled=m.busy;document.querySelector('#modal-form')?.setAttribute('aria-busy',String(m.busy));
  if(focus&&!m.busy)body.querySelector('#'+focus)?.focus();}
 function mnSubmit(){
  const m=mnModal;if(!m||m.busy||m.dead)return;mnKeep(m);
  if(m.stale){document.querySelector('#dialog').close();return;}
  mnComplete(m);}
 const MN_STALE={versionChanged:'受付の状態が他の操作で更新されています。受付は完了していません。一覧を更新しました。',notParticipant:'この人はこのイベントの参加者ではなくなっています。受付は完了していません。'};
 async function mnComplete(m){
  if(mnModal!==m||ck!==m.ctx)return;
  if(!m.checked){m.error='受付対応の確認が必要です。受付は完了していません。';mnFill(m);return;}
  const note=String(m.noteText||'');
  if(SC_CTRL.test(note)||note.trim().length>500){m.error='受付メモに使えない文字が含まれているか、長すぎます（500文字まで）。受付は完了していません。';mnFill(m);return;}
  if(!m.op||m.opNote!==note){m.op=crypto.randomUUID();m.opNote=note;}
  const c=m.ctx,op=m.op,userId=m.userId;m.error='';m.busy=true;mnFill(m);
  let r;try{r=await overviewSend(c.eventId,JSON.stringify({operationId:op,userId,method:'Manual',readId:null,expectedVersion:m.version,identityConfirmed:true,note}),'receptions',{});}catch{r={status:0};}
  if(mnModal!==m||ck!==c)return;
  m.busy=false;const b=r.body;
  if(r.status===200&&mnDoneParse(b,op,userId)){mnClose(true);toast('受付対応を確認してチェックインを登録しました');ckRefreshSoon(c);return;}
  if(r.status===401){c.options.unauthorized?.();return;}
  if(r.status===404){m.dead=true;m.error='このイベントを操作できなくなりました。受付は登録していません。閉じると画面を更新します。';mnFill(m);return;}
  if(r.status===409&&b&&typeof b.code==='string'){
   if(b.code==='alreadyReceived'){m.stale=true;m.error='すでに受付済みです。二重には登録していません。'+(ckTime(b.at)&&ckStr(b.actorDisplayName)?'（'+c.options.dateText(b.at)+' ／ '+b.actorDisplayName+'）':'');ckRefreshSoon(c);mnFill(m);return;}
   if(b.code==='operationId'){m.op=null;m.error='操作番号が重複しました。受付は登録していません。もう一度お試しください。';mnFill(m);return;}
   if(Object.hasOwn(MN_STALE,b.code)){m.stale=true;m.error=MN_STALE[b.code];ckRefreshSoon(c);mnFill(m);return;}}
  if(SC_FAIL[r.status]){m.error=SC_FAIL[r.status]+'受付は完了していません。';mnFill(m);return;}
  m.unknown=true;m.error=(r.status===500?'サーバーでエラーが発生しました。':r.status===0?'通信できませんでした。':'サーバーの応答を確認できませんでした。')+'受付が登録されたかどうかを確認できません。もう一度押すと同じ操作番号で再送します（二重には登録されません）。';mnFill(m);ckRefreshSoon(c);}
 function mnClose(quiet){
  const m=mnModal;mnModal=null;if(!m)return;m.noteText='';
  const d=document.querySelector('#dialog'),cancel=document.querySelector('#cancel'),submit=document.querySelector('#modal-submit');
  if(d){delete d.dataset.receptionManual;if(d.open)d.close();}
  if(cancel){cancel.onclick=null;cancel.disabled=false;}if(submit)submit.disabled=false;document.querySelector('#modal-form')?.removeAttribute('aria-busy');
  document.querySelector('[data-manual-checkin]:not([disabled])')?.focus();if(m.dead&&!quiet)m.ctx.options.overviewSaved?.();}
 // ---- 管理者のQR読取→確認→受付完了（WP19 PR⑧）。POST /api/ui/events/{id}/checkin/reads と POST …/receptions（method QR）へ接続する。 ----
 // 入力はQRのリンク全文（…/#/checkin?token=…）または43文字のトークン。読取りは受付完了ではなく、確認モーダルで「受付対応の確認」を入れて初めて受付完了を送る。
 // トークン・読取IDはこのクロージャのメモリだけに置き、DOM属性・URL・console・端末ストレージへ出さない。読取りの成功後トークンは捨てる。
 // operationId は入力ごとに作り、結果不明（通信失敗・500・形式違いの200）の再送だけ同じ値を再利用する（サーバーが冪等に扱う）。成功を確認できるまで成功とは表示しない。
 // 手動受付（PR⑨）・受付の取消（PR⑩）は別節。
 const SC_TOKEN=/^[A-Za-z0-9_-]{43}$/,SC_LINK=/[?&#\/](?:token|checkin)=([A-Za-z0-9_-]{43})(?![A-Za-z0-9_-])/,SC_GUID=/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/,SC_CTRL=/[\u0000-\u0008\u000B\u000C\u000E-\u001F\u007F-\u009F]/;
 let scModal=null;
 const scCode=raw=>{const t=String(raw??'').normalize('NFKC').replace(/[\s\-]/g,'');return /^[0-9]{8}$/.test(t)?t:null;};
 const scToken=raw=>{const t=String(raw??'').trim();if(SC_TOKEN.test(t))return t;if(t===''||t.length>1000)return null;const m=SC_LINK.exec(t);return m?m[1]:null;};
 function scReadParse(b,op){
  if(!ckKeys(b,'actorDisplayName,operationId,participant,readAt,readId,reception')||b.operationId!==op||typeof b.readId!=='string'||!SC_GUID.test(b.readId)||!ckTime(b.readAt)||!ckStr(b.actorDisplayName))return null;
  const p=b.participant;if(!ckKeys(p,'displayName,reading,songs,spectatorOnly,userId')||!ckStr(p.userId)||p.userId===''||!ckStr(p.displayName)||!ckStr(p.reading)||typeof p.spectatorOnly!=='boolean'||!Array.isArray(p.songs)||p.songs.length>200)return null;
  for(const s of p.songs)if(!ckKeys(s,'parts,title')||!ckStr(s.title)||!Array.isArray(s.parts)||s.parts.length>50||!s.parts.every(ckStr))return null;
  const r=b.reception;if(!ckKeys(r,'actorDisplayName,at,method,state,version')||!['none','received'].includes(r.state)||!Number.isSafeInteger(r.version)||r.version<0)return null;
  if(r.state==='received'){if(!ckTime(r.at)||!ckStr(r.actorDisplayName)||!['Manual','QR'].includes(r.method))return null;}else if(r.at!==null||r.actorDisplayName!==null||r.method!==null)return null;
  return b;}
 function scDoneParse(b,op,userId){return ckKeys(b,'at,method,operationId,receptionId,replayed,userId,version')&&b.operationId===op&&b.userId===userId&&b.method==='QR'&&typeof b.receptionId==='string'&&SC_GUID.test(b.receptionId)&&ckTime(b.at)&&Number.isSafeInteger(b.version)&&b.version>=1&&typeof b.replayed==='boolean';}
 function scOpen(){
  const c=ck,d=document.querySelector('#dialog');if(!c||c.hidden||c.editing||!d||d.open||scModal||rqModal||overviewSave.busy)return;
  c.options.notice('受付QRの読取り','');
  const m=scModal={ctx:c,phase:'input',token:'',readOp:null,readTokenSent:null,read:null,doneOp:null,doneNote:null,checked:false,noteText:'',busy:false,dead:false,unknown:false,stale:false,error:'',info:''};
  d.dataset.receptionScan='input';scFill(m);}
 // カメラ読取り：ボタンを押したときだけ部品を読み込む。読めたリンクは入力欄へ入れるだけで、自動では送らない。
 function scLoadCamera(){
  if(window.SemCameraScan)return Promise.resolve();
  return new Promise((ok,ng)=>{const t=document.createElement('script');t.src='/assets/camera-scan.js';t.onload=()=>window.SemCameraScan?ok():ng(new Error('lib'));t.onerror=()=>ng(new Error('lib'));document.head.append(t);});
 }
 async function scCamera(m){
  if(scModal!==m||m.busy)return;
  if(m.cam&&!m.cam.el.hidden){m.cam.stop();return;}
  m.error='';m.info='';
  try{await scLoadCamera();}catch{m.error='カメラの読取り部品を読み込めませんでした。リンクを貼り付けてください。';scFill(m);return;}
  if(scModal!==m)return;
  if(!m.cam)m.cam=window.SemCameraScan.create({
   onText:text=>{if(scModal!==m||m.phase!=='input')return;const t=document.querySelector('#scan-token');if(t)t.value=text;m.token=text;m.info='QRを読み取りました。内容を確かめて「読み取って申込状況を表示」を押してください。';scFill(m);},
   onChange:()=>{if(scModal===m&&m.phase==='input')scFill(m);}});
  m.cam.start();
 }
 function scKeep(m){const n=document.querySelector('#reception-note'),k=document.querySelector('#reception-done'),t=document.querySelector('#scan-token');if(n)m.noteText=n.value;if(k)m.checked=k.checked;if(t)m.token=t.value;}
 function scFill(m){
  const d=document.querySelector('#dialog');if(scModal!==m||!d?.open)return;
  scKeep(m);
  if(m.phase!=='input'&&m.cam&&!m.cam.el.hidden)m.cam.stop();
  const body=document.querySelector('#dialog-body'),submit=document.querySelector('#modal-submit'),cancel=document.querySelector('#cancel'),title=document.querySelector('#dialog-title'),el=rqEl,nodes=[],dt=m.ctx.options.dateText;
  document.querySelector('#modal-error').textContent=m.error;
  cancel.onclick=()=>{if(!m.busy)d.close();};
  let focus=null;
  if(m.phase==='input'){
   title.textContent='受付QRの読取り';
   nodes.push(el('p',{class:'tiny muted'},'参加者の受付QRのリンク（…/#/checkin?token=…）・トークン（43文字）・受付コード（8桁）を入力するか、カメラで読み取ってください。読取りだけでは受付完了になりません。'));
   const label=el('label'),input=el('input',{id:'scan-token',name:'CheckinToken',type:'text',required:'',maxlength:'1000',autocomplete:'off',spellcheck:'false'});input.value=m.token;if(m.busy)input.disabled=true;
   label.append('QR内のリンク／トークン／受付コード（8桁）',input);nodes.push(label);focus='scan-token';
   {const on=!!m.cam&&!m.cam.el.hidden,cb=el('button',{type:'button',id:'scan-camera-toggle'},on?'カメラを止める':'カメラで読み取る');if(m.busy)cb.disabled=true;cb.onclick=()=>scCamera(m);nodes.push(cb);if(m.cam)nodes.push(m.cam.el);if(m.info)nodes.push(el('p',{role:'status'},m.info));}
   submit.textContent='読み取って申込状況を表示';cancel.hidden=false;cancel.textContent='キャンセル';
  }else{
   title.textContent='QR読取り・受付対応の確認';
   const r=m.read,p=r.participant,got=r.reception;
   nodes.push(el('h3',{},p.displayName),el('p',{},p.reading||'読み未設定'));
   const songs=el('p');if(p.songs.length){songs.append('曲参加：');p.songs.forEach((s,i)=>{if(i)songs.append(el('br'));songs.append(s.title+' / '+s.parts.join('・'));});}else songs.textContent='観覧のみ';nodes.push(songs);
   const rd=el('p',{class:'notice'});rd.append('QR読取り：'+dt(r.readAt)+' ／ '+r.actorDisplayName,el('br'),'読取りを記録しました。受付完了とは別の記録です。');nodes.push(rd);
   if(m.info)nodes.push(el('p',{role:'status'},m.info));
   if(got.state==='received'){
    nodes.push(el('p',{class:'notice'},'チェックイン済み：'+dt(got.at)+' ／ '+got.actorDisplayName+'。二重登録しません。'));
    submit.textContent='閉じる';cancel.hidden=true;
   }else if(m.stale){
    nodes.push(el('p',{class:'notice'},'この読取りでは受付を完了できません。「読み取り直す」を押して、QRを読み取り直してください。'));
    submit.textContent='読み取り直す';cancel.hidden=false;cancel.textContent='閉じる';
   }else{
    const l1=el('label',{class:'inline'}),cb=el('input',{id:'reception-done',name:'ReceptionDone',type:'checkbox',required:''});cb.checked=m.checked;if(m.busy)cb.disabled=true;l1.append(cb,'本人確認と、ドリンクチャージ徴収など必要な受付対応を確認した');
    const l2=el('label'),ta=el('textarea',{id:'reception-note',name:'ReceptionNote',maxlength:'500'});ta.value=m.noteText;if(m.busy)ta.disabled=true;l2.append('受付メモ（任意）',ta);
    {const blk=window.SemCheckinItemView?.modalBlock(m.ctx.eventId,p.userId,m.ctx.options.esc);if(blk)nodes.push(blk);}
    nodes.push(l1,l2);focus=m.unknown?null:'reception-done';
    submit.textContent=m.unknown?'結果を確認して再送する':'受付確認してチェックイン完了';cancel.hidden=false;cancel.textContent='閉じる';
   }
  }
  body.replaceChildren(...nodes);
  submit.disabled=m.busy;cancel.disabled=m.busy;document.querySelector('#modal-form')?.setAttribute('aria-busy',String(m.busy));
  d.dataset.receptionScan=m.phase;if(focus&&!m.busy)body.querySelector('#'+focus)?.focus();}
 function receptionScanSubmit(){
  const m=scModal;if(!m||m.busy||m.dead)return;scKeep(m);
  if(m.phase==='input'){scRead(m);return;}
  if(m.read.reception.state==='received'){document.querySelector('#dialog').close();return;}
  if(m.stale){m.phase='input';m.read=null;m.token='';m.readOp=null;m.readTokenSent=null;m.doneOp=null;m.doneNote=null;m.checked=false;m.noteText='';m.stale=false;m.unknown=false;m.error='';m.info='';scFill(m);return;}
  scComplete(m);}
 const SC_FAIL={400:'入力を受け付けられませんでした。',403:'この操作を行う権限がありません。ログインし直してください。',429:'操作が多すぎます。しばらく待ってからもう一度お試しください。'};
 async function scRead(m){
  if(scModal!==m||ck!==m.ctx)return;
  const code=scCode(m.token),token=code!==null?code:scToken(m.token);
  if(token===null){m.error='受付QRのリンク、43文字のトークン、または8桁の受付コードを入力してください。読取りは記録していません。';scFill(m);return;}
  m.cam?.stop();
  if(m.readTokenSent!==token||!m.readOp){m.readOp=crypto.randomUUID();m.readTokenSent=token;}
  const c=m.ctx,op=m.readOp;m.error='';m.busy=true;scFill(m);
  let r;try{r=await overviewSend(c.eventId,JSON.stringify(code!==null?{operationId:op,code}:{operationId:op,token}),'checkin/reads',{});}catch{r={status:0};}
  if(scModal!==m||ck!==c)return;
  m.busy=false;const b=r.body;
  if(r.status===200){const ok=scReadParse(b,op);if(ok){m.read=ok;m.phase='confirm';m.token='';m.readTokenSent=null;m.unknown=false;m.stale=false;m.checked=false;m.noteText='';m.doneOp=null;m.doneNote=null;m.info='';scFill(m);ckRefreshSoon(c);return;}}
  else if(r.status===401){c.options.unauthorized?.();return;}
  else if(r.status===404&&b&&b.code==='qr'){m.error='有効な参加者QRではありません（このイベントのQRではない、期限切れ、または再発行で無効になったQRです）。読取りは記録していません。';m.readOp=null;m.readTokenSent=null;scFill(m);return;}
  else if(r.status===404){m.dead=true;m.error='このイベントを操作できなくなりました。読取りは記録していません。閉じると画面を更新します。';scFill(m);return;}
  else if(r.status===409){m.readOp=null;m.readTokenSent=null;m.error='操作番号が重複しました。読取りは記録していません。もう一度お試しください。';scFill(m);return;}
  else if(SC_FAIL[r.status]){m.error=SC_FAIL[r.status]+'読取りは記録していません。';scFill(m);return;}
  // 結果不明（通信失敗・500・その他の5xx・形式違いの200）。同じ操作番号で再送できる（二重には記録されない）。
  m.error=(r.status===500?'サーバーでエラーが発生しました。':r.status===0?'通信できませんでした。':'サーバーの応答を確認できませんでした。')+'読取りが記録されたかどうかを確認できません。もう一度「読み取って申込状況を表示」を押してください（同じ操作番号で再送するため、二重には記録されません）。';scFill(m);}
 const SC_STALE={versionChanged:'受付の状態が他の操作で更新されています。受付は完了していません。',readMismatch:'この読取りは使用できません（別の参加者の読取り、または使用済みです）。受付は完了していません。',qrReissued:'このQRは再発行されています。新しいQRを読み取ってください。受付は完了していません。',readExpired:'QRの読取りから時間が経っています。読み取り直してください。受付は完了していません。',notParticipant:'この人はこのイベントの参加者ではなくなっています。受付は完了していません。'};
 async function scComplete(m){
  if(scModal!==m||ck!==m.ctx||m.phase!=='confirm')return;
  if(!m.checked){m.error='受付対応の確認が必要です。受付は完了していません。';scFill(m);return;}
  const note=String(m.noteText||'');
  if(SC_CTRL.test(note)||note.trim().length>500){m.error='受付メモに使えない文字が含まれているか、長すぎます（500文字まで）。受付は完了していません。';scFill(m);return;}
  if(!m.doneOp||m.doneNote!==note){m.doneOp=crypto.randomUUID();m.doneNote=note;}
  const c=m.ctx,op=m.doneOp,rd=m.read,userId=rd.participant.userId;m.error='';m.info='';m.busy=true;scFill(m);
  let r;try{r=await overviewSend(c.eventId,JSON.stringify({operationId:op,userId,method:'QR',readId:rd.readId,expectedVersion:rd.reception.version,identityConfirmed:true,note}),'receptions',{});}catch{r={status:0};}
  if(scModal!==m||ck!==c)return;
  m.busy=false;const b=r.body;
  if(r.status===200&&scDoneParse(b,op,userId)){scClose(true);toast('受付対応を確認してチェックインを登録しました');ckRefreshSoon(c);return;}
  if(r.status===401){c.options.unauthorized?.();return;}
  if(r.status===404){m.dead=true;m.error='このイベントを操作できなくなりました。受付は登録していません。閉じると画面を更新します。';scFill(m);return;}
  if(r.status===409&&b&&typeof b.code==='string'){
   if(b.code==='alreadyReceived'){m.stale=true;m.error='すでに受付済みです。二重には登録していません。'+(ckTime(b.at)&&ckStr(b.actorDisplayName)?'（'+c.options.dateText(b.at)+' ／ '+b.actorDisplayName+'）':'');ckRefreshSoon(c);scFill(m);return;}
   if(b.code==='operationId'){m.doneOp=null;m.error='操作番号が重複しました。受付は登録していません。もう一度お試しください。';scFill(m);return;}
   if(Object.hasOwn(SC_STALE,b.code)){m.stale=true;m.error=SC_STALE[b.code];ckRefreshSoon(c);scFill(m);return;}}
  if(SC_FAIL[r.status]){m.error=SC_FAIL[r.status]+'受付は完了していません。';scFill(m);return;}
  m.unknown=true;m.error=(r.status===500?'サーバーでエラーが発生しました。':r.status===0?'通信できませんでした。':'サーバーの応答を確認できませんでした。')+'受付が登録されたかどうかを確認できません。もう一度押すと同じ操作番号で再送します（二重には登録されません）。';scFill(m);ckRefreshSoon(c);}
 // 受付一覧を取り直す（取得中なら終わってからもう一度）。
 function ckRefreshSoon(c){if(ck!==c||c.hidden)return;if(c.loading){c.reload=true;return;}c.at=0;ckLoad();}
 function scClose(quiet){
  const m=scModal;scModal=null;if(!m)return;m.cam?.stop();m.cam=null;m.token='';m.read=null;
  const d=document.querySelector('#dialog'),cancel=document.querySelector('#cancel'),submit=document.querySelector('#modal-submit');
  if(d){delete d.dataset.receptionScan;if(d.open)d.close();}
  if(cancel){cancel.onclick=null;cancel.disabled=false;}if(submit)submit.disabled=false;document.querySelector('#modal-form')?.removeAttribute('aria-busy');
  document.querySelector('#scan-checkin')?.focus();if(m.dead&&!quiet)m.ctx.options.overviewSaved?.();}
 // 直接リンク（#/checkin?token=…）：自動では読み取らない。tokenはここでURLから消し、メモリにも持たない。
 const checkinLinkRoute=h=>/^#\/checkin(?:\?|$)/.test(h);
 function checkinLinkRender(app){
  if(location.hash.includes('?')){try{history.replaceState(history.state,'',location.pathname+location.search+'#/checkin');}catch{/* 消せない環境でもtokenは表示・保持しない */}}
  const s=rqEl('section',{class:'panel'});const link=rqEl('a',{href:'#/',class:'button compact'},'イベント一覧へ'),more=rqEl('p',{});more.append(link);
  s.append(rqEl('h1',{},'受付'),rqEl('p',{role:'status'},'受付担当者に提示してください。'),rqEl('p',{class:'tiny muted'},'受付の読み取りは、イベントの画面の受付（チェックイン）から行います。参加者の方は、イベントの画面の「自分のチェックインQR」を受付担当者に見せてください。'),more);app.replaceChildren(s);}
 window.addEventListener('pagehide',()=>{closeCreate();enReset();});
 return Object.freeze({restoreEntryComment:text=>{if(!en||en.comment||typeof text!=='string')return false;en.comment=text;const t=document.getElementById('comment-input');if(t&&!t.value)t.value=text;return true;},pagingReset:()=>{paging.id=null;},overviewApply,phaseApply,closePhase,timetableApply:ttApply,closeTimetable,timetableImportSubmit:imSubmit,questionApply:qsApply,closeQuestion,releaseApply:rlApply,closeRelease,timetablePreview,timetableCalc,editing:()=>overviewScope!==null||enHold()||ckHold()||nxHold()||bkHold()||pxHold()||!!peModal?.busy||!!rqModal?.busy||!!scModal?.busy||!!mnModal?.busy||!!cnModal?.busy||!!pxModal?.busy,createValid,createContent,createBind,createSubmit,createBusy:()=>createBusyNow()||commentBusyNow()||!!commentDelete?.busy||!!selfRelease?.busy||!!rqModal?.busy||!!scModal?.busy||!!mnModal?.busy||!!cnModal?.busy||!!pxModal?.busy||!!nxm?.busy||!!peModal?.busy,commentSubmit,commentDeleteSubmit,closeCommentDelete,selfReleaseSubmit,closeSelfRelease,checkinQrSubmit,closeCheckinQr,receptionScanSubmit,closeReceptionScan:scClose,receptionManualSubmit:mnSubmit,closeReceptionManual:mnClose,receptionCancelSubmit:cnSubmit,closeReceptionCancel:cnClose,proxySubmit:pxModSubmit,closeProxy:pxModClose,manualNotifySubmit:nxSubmit,closeManualNotify:nxClose,progressEstimateSubmit:pgEstSubmit,closeProgressEstimate:pgEstClose,checkinLinkRoute,checkinLinkRender,closeCreate,overviewValid,overviewContent,bindOverview,closeOverview,resetOverview,valid,render,clearTransient,commentActor,commentContent,bindComment,closeComment});
})();
