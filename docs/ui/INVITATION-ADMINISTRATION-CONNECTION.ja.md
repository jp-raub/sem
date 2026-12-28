# 招待管理者の参照と未送信入力UI

## 採用範囲

要件の正本はNotion「要件・整合性・テスト観点」F03・U05／U06。固定mock `9cf8b031258fa1c9afe9668f54e61f002c4bce17` の全ラッパー適用後を基準にする。171資産は変更せず、実認証モードのProductUIへ接続する。

- `#/invitations/manage`：全体管理者には全体の依頼、Pendingだけの判断入口、直接発行入口を表示する。一般／イベント限定管理者の既存本人参照は維持する。
- `#/admin/users`：採用位置の招待リンク一覧を9列・横スクロール可能なtable-wrapへ接続する。ユーザー・権限・プリセット・テーマの管理は未接続と明記する。
- 判断・直接発行・緊急失効：採用native dialog、短いラベル・必須／任意、理由500文字、人数1〜5・日数1〜7・既定1、選択・入力・取消・起点フォーカス復帰を接続する。

**〔この段落は参照・入力UIの段階の記述。確定保存とリンク表示はWP23 PR⑥で接続した（末尾の節）。通知はWP25で未接続のまま〕** 参照・入力UIの段階では、入力が有効でもsubmitは無効で、フォームsubmitを直接発火しても保存・成功表示・自動閉鎖へ進まなかった。キャンセル／×／Escape／背景は未送信入力を破棄する（PR⑥でも同じ）。

## 認可と参照契約

GET `/api/ui/administration/invitations` と `/page/{page}`。現在のセッション・stamp・失効と、DBの `Users.IsAdmin` を同じSQLite read snapshotで確認する。ServiceAdmin claimやクライアントのisAdminだけでは許可しない。匿名／無効認証401、現DB非管理者403。不正ページ・query・body400、非GET405。既存180読取／分・no-storeを維持する。

依頼と発行記録をそれぞれ100件、**Created降順→`rowid`降順（同じ秒なら後に書かれた行が先）**、101件目は続き判定だけへ使用する。発行台帳の行は秘密コードではなくopaque IDで対応させ、TokenHash・ProtectedTokenをSELECTしない。メール、セキュリティstamp、秘密キーや受信者一覧も返さない。明示Direct／Requestまたは実在する関連依頼を方式に使い、旧方式・欠損人物／日時／上限は不明とする。旧記録の発行者を現在の管理者から補完しない。

入力を開く直前にも同じ現在権限と当該ページを再取得し、判断済み・失効済みの対象は操作入力へ移さない。対象がページから消えた場合も同様。取得失敗・別人DTO・未知／秘密列混入・権限喪失では古い全体記録を消し、正常0件や操作完了へ変換しない。モーダル閉鎖後の遅延応答を再生しない。

## 検証の区別

- 専用.NET回帰：合成DBの実管理者、現権限剥奪、偽claim、多重claim、stamp・session・失効、最小列、100件ページング、欠損記録、DB／WAL不変。
- 同順位の並び（本人の `InvitationReader`・管理者の `InvitationAdministrationReader` 共通）：`Created` は秒精度、`Id` はランダムのため、`Id` を二次キーにすると同一秒の行が多いときページ境界（`Skip/Take`）で重複・欠落しうる。申請・リンクの取得だけ生SQL（`Database.SqlQuery`。`ORDER BY Created DESC, rowid DESC LIMIT 101 OFFSET page*100`。値はすべて補間文字列のパラメーター、LIKE・連結なし、秘密列は選ばない最小投影）にし、保存モデル・migrationは変えない（SQLiteの `Invitations`／`InvitationRequests` は `rowid` を持つ表）。将来PostgreSQL等へ切り替えるときは挿入順の列での並びへ置き換える（`EVENT-AUDIT-CONNECTION.ja.md` と同じ方針）。同一秒150行＋1秒古い20行を1行ずつ保存した検査（`tests/Sem.InvitationAdministration.Checks`）で、2ページを跨いでも重複・欠落がなく、後に書いた行が先、`Created` 降順が優先されることを確認する。同種の `ReceptionListReader`・`ManualNotificationService`・`MessageReader` は別PRの扱い。
- 実HTTPS：実非管理者の403・query／page／非GET拒否。管理者の表示比較には合成admin DTOを使用し、これを実権限付与の証拠にはしない。
- 最終mockと320／390／768／1440px×明暗の区画・モーダル主要スタイル・短いラベル／必須任意を比較。取消4方式、フォーカス循環、理由制約、未接続確定、取得失敗・不正DTO・401・判断済み対象・遅延・正常0件、POST等0を検査する。
- CI既定の全接続回帰を維持し、専用区画で合成プロセスを再起動する。同じDB／鍵／Cookieと各起動時の検証済み保全を保持する。読取制限を緩めず、429なし・クライアント例外0・外部通信0を検査する。

初回の専用検査は、合成招待の空TokenHash重複を既存unique制約が拒否した。各合成値を一意に修正して新規DBから再実行し、その失敗を製品成功へ流用しない。

## 招待依頼の送信API（WP23 PR①）

`POST /api/ui/invitations/requests`（本文 `{operationId, reason, count, days}`）を `MapSemEventCreation` の中の `MapSemInvitationWrites`（実認証モードだけ・`Program.cs` は変更なし）に追加した。**サーバーのみ（UI未接続）**。`POST /api/ui/invitations` は登録せず405のまま。

- 認可：通常セッションの全員（有効・メール確認済み・SecurityStamp一致・未失効）。一般も管理者も送れる。限定Cookie（登録・復旧・初期設定）は403、未認証・失効・停止・未確認は401。検査順序は 境界（CSRF・Origin・本文4KiB・クエリ）→ セッション → 流量（ユーザー別 5回/分・暫定値）→ セッション再確認（401）→ 入力検査（400）→ 書込み。
- 入力：`reason` は改行（CRLF→LF）を許し、LF以外の制御・書式文字・孤立サロゲートは不可、前後の空白を除いて1〜500（UTF-16）。`count` 1〜5、`days` 1〜7（整数のみ。暫定値）。余分・欠落・重複項目は `body`。エラーは固定コード（`body`／`operationId`／`reason`／`count`／`days`）だけで入力値を返さない。
- 書込み：BEGIN IMMEDIATE の1トランザクションで 操作者の再確認 → 冪等照合 → 確認待ち1件の確認 → `InvitationRequests` 1行（`Status=Pending`）＋`Audits` 1行（`InvitationRequested`・EntityId＝依頼ID）。理由は業務列だけに保存し、監査・ログ・応答へ出さない。通知（受信箱）は書かない（WP25）。
- 冪等：`Audits.Id = ivq:H(操作者|operationId):H(正規形)`（migrationなし）。同じ操作番号・同じ内容の再送は既存の依頼を200で返し（現在の状態）、内容違いは409 `operationId`（確認待ちの判定より先）。
- 409 `pendingExists`：確認待ちは1人1件（同じトランザクション内で確認）。判断済み（`Approved`／`Rejected`）なら再び送れる。`Status` の値は既存のReader（`InvitationReader`／`InvitationAdministrationReader`）が読む `Pending` と一致する。
- 応答：200 `{id, status:"Pending", count, days, createdAt}`（ISO 8601）。途中失敗は500で全体を巻き戻す。
- 検査：`tests/Sem.EventAdmin.Checks/InvitationRequestChecks.cs`（認可・入力各種・確認待ち1件・冪等・並列・429・500巻き戻し・CSRF／Origin／本文上限・監査とログに理由が出ない）。静的検査は `scripts/authentication-source-checks.py` のWP23ブロック。

## 招待依頼の判断と直接発行API（WP23 PR②）

`POST /api/ui/administration/invitations/requests/{id}/decision`（本文 `{operationId, decision:"Approved"|"Rejected", comment}`）と `POST /api/ui/administration/invitations/direct`（本文 `{operationId, purpose, count, days}`）を `MapSemInvitationWrites`（実認証モードだけ・`Program.cs` は変更なし）に追加した。**サーバーのみ（UI未接続）**。失効・リンク表示は後続PR。

- 認可：全体管理者だけ。権限は毎回DBで確認し（claim・ロールを信用しない）、書込みでは同じトランザクション内でも再確認する。一般・担当管理者・限定Cookieは403、未認証・失効・停止・未確認・SecurityStamp変更は401。検査順序は PR① と同じ（境界 → セッション → 流量 → 権限 → 入力 → 書込み）。流量はユーザー別 判断30回/分・直接発行10回/分（暫定値。判断と直接発行は別の枠）。
- 判断：`Approved` は依頼者を所有者とする招待を1本作り（`OwnerId`＝依頼者、`IssuerId`＝操作者、`RequestId`、`IssuanceSource="Request"`、`Limit`＝依頼の人数、`Expires`＝判断時刻＋日数×86400秒）、`Rejected` は招待を作らない。依頼は `UPDATE … WHERE Status='Pending'` の行数が1でなければ409 `requestDecided`（競合する二重判断は片方だけ成功）。許可の前提：保存済みの人数・日数が範囲外なら409 `requestInvalid`、依頼者が停止中／メール未確認なら409 `requesterInactive`（拒否はいずれでも可）。存在しない依頼は404、1依頼1リンクの一意索引違反は409で全体を巻き戻す。管理者自身の依頼の許可も可（暫定）。コメントは空でもよい（空は保存しない）。
- 直接発行：`OwnerId`＝`IssuerId`＝操作者、`RequestId` なし、`IssuanceSource="Direct"`、`Purpose` へ目的（1〜500字）。人数1〜5・日数1〜7（暫定値）。
- 文字列：理由・コメント・目的は同じ検査（CRLF→LF、前後の空白を除く、LF以外の制御・書式文字・孤立サロゲートは不可、UTF-16で500以下）。余分・欠落・重複項目は `body`。エラーコードは `body`／`operationId`／`id`／`decision`／`comment`／`purpose`／`count`／`days`、409は `operationId`／`requestDecided`／`requestInvalid`／`requesterInactive`。入力値は応答・ログへ出さない。
- トークン：32バイト乱数のBase64Url。`TokenHash` は `AuthenticationSession.Hash(token)`（登録開始 `JoinService` が照合する形式。検査で実際に登録開始が受理されることを確認）、`ProtectedToken` は目的別Data Protection（`SEM.Invitation.Link.v1`）。**平文・ハッシュ・保護値を応答・一覧DTO・監査・ログへ出さない**（リンクの表示は後続の専用API）。
- 冪等：`Audits.Id` は判断 `ivd:`、直接発行 `ivi:`（`H(操作者|operationId):H(正規形)`。migrationなし）。同じ操作番号・同じ内容の再送は現在の状態を200で返し（再作成しない）、内容違いは409 `operationId`（判断済みの判定より先）。監査は `InvitationRequestApproved`／`InvitationRequestRejected`／`InvitationDirectIssued` の種別とIDだけで、コメント・目的は書かない。通知（受信箱）は書かない（WP25）。
- 応答：判断は200 `{request:{id,status,decidedAt}, invitation:{id,limit,expiresAt}|null}`、直接発行は200 `{invitation:{id,limit,uses,createdAt,expiresAt}}`（日時はISO 8601）。途中失敗は500で全体を巻き戻す。
- 検査：`tests/Sem.EventAdmin.Checks/InvitationIssueChecks.cs`（認可・入力各種・1依頼1リンク・二重判断の競合（2DbContext同時と2管理者の20並列）・権限剥奪のトランザクション内再確認・期限計算・登録開始での利用・一覧／応答／監査／ログの秘密値・冪等・429・500巻き戻し・CSRF／Origin／本文上限）。静的検査は `scripts/authentication-source-checks.py` のWP23ブロック。

## 招待の緊急失効API（WP23 PR③）

`POST /api/ui/administration/invitations/{id}/revoke`（本文 `{operationId, reason}`）を `MapSemInvitationWrites`（実認証モードだけ・`Program.cs` は変更なし）に追加した。**サーバーのみ（UI未接続）**。リンク表示はPR④。

- 認可：全体管理者だけ。権限は毎回DBで確認し、書込みでは同じトランザクション内でも再確認する。一般・担当管理者・限定Cookieは403、未認証・失効・停止・未確認・SecurityStamp変更は401。検査順序は PR②と同じ（クエリ → 境界 → セッション → 流量 → 権限 → 入力 → 書込み）。流量はユーザー別 30回/分（暫定値。判断・直接発行とは別の枠）。
- 入力：`reason` は PR①と同じ検査（CRLF→LF、前後の空白を除く、LF以外の制御・書式文字・孤立サロゲートは不可、1〜500字）。経路の `id` はGUID標準形。余分・欠落・重複項目は `body`。エラーコードは `body`／`operationId`／`id`／`reason`、409は `operationId`／`alreadyRevoked`。入力値は応答・ログへ出さない。
- 書込み：BEGIN IMMEDIATE の1トランザクションで 操作者の再確認 → 冪等照合 → `UPDATE Invitations SET Disabled=1, RevokedBy, RevokedAt, RevocationReason, ProtectedToken='' WHERE Id=? AND Disabled=0 AND RevokedAt IS NULL` → 行数1の確認 → `Audits` 1行。行数が1でなければ、存在しなければ404、あれば409 `alreadyRevoked`（停止済みの旧記録を含む）。`TokenHash` は残す。期限切れ・満員・旧記録（`IssuanceSource` なし）のリンクも失効できる。途中失敗は500で全体を巻き戻す。
- **新規登録だけを拒否する**：失効が書くのは `Invitations` の該当1行と `Audits` の1行だけ。`AspNetUsers`（`SecurityStamp`・`Enabled`・`InvitationId` 等）、パスキー、`RevokedAuthSessions`、`EmailTickets`、プロフィール、通知は書かない。その招待で登録済みの利用者は、既存セッション・新しいログインとも失効後も使える（検査で全テーブルの指紋とセッションで確認）。
- 登録側（`JoinService`）への効果：失効済みトークンでの登録開始は不明トークンと同じ `InvalidInvitation`。失効前に登録を始めていた人は、確認・状態取得・完了のどれも拒否され（`Usable` が `Disabled`／`RevokedAt` を見る）、完了の人数消費は条件付きUPDATEなので完了と失効が同時でも結果は一貫する（完了が先なら人数1・有効化、失効が先なら人数0・未有効化）。`JoinService` は変更しない。
- 冪等：`Audits.Id = ivr:H(操作者|operationId):H(正規形＝招待ID・理由)`（migrationなし）。同じ操作番号・同じ内容の再送は現在の状態を200で返し（時計が進んでも `revokedAt` は変わらない）、内容違いは409 `operationId`（失効済みの判定より先）。監査は `InvitationEmergencyRevoked` の種別とID（EntityId＝招待ID）だけで、理由は書かない。通知（受信箱）は書かない（WP25）。
- 応答：200 `{id, state:"Disabled", revokedAt}`（ISO 8601）。トークン・理由は含めない。失効の理由は管理者向けの既存一覧DTOだけが返す。
- 検査：`tests/Sem.EventAdmin.Checks/InvitationRevokeChecks.cs`（認可・入力各種・404／409・冪等と別内容409・並列・429・500巻き戻し・CSRF／Origin／本文上限・期限切れ／満員／旧記録の失効・`ProtectedToken` 空と `TokenHash` 残存・監査／ログに理由とトークンが出ない・全テーブルの指紋で変わるのが `Invitations` と `Audits` だけ・既存ユーザーの継続・実際の `JoinService` での失効後の登録開始／確認／状態取得／完了の拒否と人数不変・完了と失効の同時実行24回）。静的検査は `scripts/authentication-source-checks.py` のWP23ブロック。
- 未検査：検査ホストの `/test/login` による合成ログインで「新しくログインできる」を確認しており、実際のパスキー認証（WebAuthn）でのログインは検査していない。ブラウザー・実機は未実施。

## 招待リンクの表示API（WP23 PR④）

`GET /api/ui/invitations/{id}/link`（本人）と `GET /api/ui/administration/invitations/{id}/link`（全体管理者）を `MapSemInvitationWrites` から呼ぶ `MapSemInvitationLinks`（実認証モードだけ・`Program.cs` は変更なし）に追加した。**サーバーのみ（UI未接続）・読取専用**：`Invitations` を含めDBを書かず、監査も書かない。

- 認可：本人APIは通常セッション（`Invitation.OwnerId` が自分の行だけ。他人のリンクと存在しないIDは同じ404 `notFound` で存在を漏らさない）。管理者APIは全体管理者だけ（mock準拠で、管理者は有効なリンクをクリック時に表示できる）。権限は毎回DBの現在値で確認（claimを信用しない）。限定Cookieは両APIとも403、未認証・失効・停止・未確認・SecurityStamp変更は401。検査順序：クエリ・本文（400）→ セッション → 流量 → 権限（DB）→ ID検査（400 `id`）→ 状態 → 復号。
- 応答：200 `{token}` だけ。有効（`Disabled`＝0・`RevokedAt` なし・`Expires` ＞ 現在・`Uses` ＜ `Limit`・`ProtectedToken` あり）のときだけ返す。有効でなければ409 `invitationNotUsable`（失効・期限切れ・満員・旧記録を区別しない）。復号は目的 `SEM.Invitation.Link.v1` のData Protectionで行い、結果のハッシュが `TokenHash`（`AuthenticationSession.Hash`）と一致するときだけ返す。復号できない（鍵の入れ替え・別用途・行の取り違え）場合は422 `undecryptable`（固定文言「リンクを表示できません」。別の値は推測しない）。`Cache-Control: no-store`。URLの組み立てはクライアント（`#/register?invite=`）。
- 流量：IPは既存の読取政策（固定窓180/分）、ユーザー別は本API用に 30回/分（暫定値。本人APIと管理者APIは別の枠）。超過は429。
- ログ・例外：`ILogger`／`Console` を使わず、トークン・ハッシュを応答の本文以外へ出さない。時刻は `TimeProvider` だけ。
- 検査：`tests/Sem.EventAdmin.Checks/InvitationLinkChecks.cs`（認可各種・本人／管理者・他人／存在しない404・不正ID・クエリ400・有効のみ返す／失効・期限切れ・満員は409・期限と人数の境界・別鍵／別用途／ハッシュ不一致／暗号文でない値は422・返したトークンのハッシュが `TokenHash` と一致・全テーブルの指紋とDB／WALファイルが前後で不変・ログに出ない・直接発行→表示→失効→409・ユーザー別／IP別の429）。静的検査は `scripts/authentication-source-checks.py` のWP23ブロック。
- 未検査：ブラウザー・実機は未実施。UI（コピー・表示の操作）は後続PR。

## 残り

CSRF／競合／監査／通知、招待の消費と登録フローは後続。公開既定demo・実volume未接触を維持する。全サービス管理・全UI・実機受入の完了ではない。

## 本人の招待画面の依頼送信・リンク表示UI（WP23 PR⑤）

`#/invitations/manage` の**本人側**（依頼フォームと「発行された招待リンク」）を書込みAPI（PR①④）へ接続した。**UIだけの変更**（`ProductUI/invitation-view.js`・`ProductUI/authentication.js`。Runtime・Storage・migration・`Program.cs`・固定mock（`wwwroot`）は変更なし。新しいJSファイルも作らない）。管理者側（他の依頼の判断・直接発行・緊急失効・台帳のリンク）はPR⑥で接続した（次の節）。

### 依頼の送信

- 入口：既存の「発行をリクエスト」→ 採用中央モーダル。入力を開く直前に本人情報を再取得して本人を照合する既存の動作は変更しない。送信ボタン（`リクエストを送信`）はこの取得が済み、かつ確認待ちの依頼が無いときだけ有効。
- クライアント検査（サーバーが最終判断）：理由は改行（CRLF→LF）を許し前後の空白を除いて1〜500字（UTF-16）・LF以外の制御／書式文字・孤立サロゲートは不可、人数は1〜5、日数は1〜7の整数。違反はAPIを呼ばず固定文言を `#modal-error` に出し、該当欄へフォーカスする。
- 送信：CSRFトークン（`/api/auth/csrf`）を取り、本文 `{operationId, reason, count, days}` を `POST /api/ui/invitations/requests` へ送る。`operationId` は拒否された送信ごとに新しいGUID（`crypto.randomUUID`）。送信中はボタンと入力を固定し、再入しない（二重送信防止）。
- 成功：200で、`status:"Pending"`・送った `count`／`days` と一致する応答だけを成功とする。ダイアログを閉じ、ページ0を取り直して「リクエストを送信しました。管理者の確認をお待ちください。」と確認待ちの依頼を表示する（一覧の再取得は成功後の1回だけ。自動再取得の間隔・回数は増やさない）。形式違いの200は結果不明。
- 固定文言：400（`reason`／`count`／`days`／`body`／`operationId`）は項目別の文言（入力値は含めない）、403、409 `operationId`（別の内容で使用済み）、409 `pendingExists`（確認待ちがあります。以後この画面では再送不可）、429（操作が多すぎます）。いずれも入力は保持して直せる。
- 結果不明：通信断・5xx・不正な成功応答。サーバーで保存済みの可能性があるため成功と断定せず、入力を読み取り専用にして「送信結果を確認する」を出す。押すと**同じ operationId・同じ本文**で再送し、保存済みなら既存の依頼を200で返す（二重作成されない）。閉じると破棄し、その後は一覧の自動再取得で保存結果を確認できる。
- 確認待ちの重複防止：読み込み済みの一覧に確認待ちがあれば「確認待ちのリクエストがあります」を表示して送信を無効にし、submitを直接発火しても送らない。サーバーの `pendingExists`（確認待ちは1人1件）が最終判断で、一覧が古い場合もサーバーが拒否する。

### リンクの表示・コピー

- 「有効」の発行記録にだけ「リンクを表示」を置く。**押したときだけ** `GET /api/ui/invitations/{id}/link`（`no-store`・クエリなし）を呼ぶ。画面を開く・自動再取得・ページ送りでは呼ばない（読取予算＝IP 180回/分を増やさない）。
- 応答は `{token}` の1項目だけを受け付け、形式（Base64Url）を再検査してから、**クライアントで** `location.origin + '/#/register?invite=' + encodeURIComponent(token)` を組み立てる（フラグメントなのでサーバーログ・Refererに出ない）。
- 表示：記録カード内の読取専用入力欄（受付QRの受付リンクと同じ扱い）。URLは `value` プロパティだけで、DOM属性・アンカー・クエリ・`localStorage`／`sessionStorage`・console・`window.name` には残さない。「コピー」は `navigator.clipboard.writeText`、無い・失敗する環境では選択して手動コピーを案内し、コピーできたと表示しない。「閉じる」で表示を消してフォーカスを「リンクを表示」へ戻す。他の画面へ移る・再読込・pagehide・別の利用者・リンクが有効でなくなった再描画でも破棄する。リンク表示中（フォーカスがパネル内）は一覧の自動再取得を止めて消さない。
- 固定文言：409（失効・期限切れ・人数上限＝区別しない）「このリンクは使えません」、404「見つかりません」、422「取り出せないため表示できません」、429、その他は「表示できませんでした」。409／404は一覧を取り直して状態を更新する。トークン形式でない200・余分な項目のある200は表示しない。

### mockとの差分・仮判断

- 固定mockの発行済みリンクは常時表示のアンカー（モック内の模擬保存）。製品では秘密を一覧へ載せない契約のため、クリックで表示する方式に変えた（コピー・閉じるの操作はmockに存在しない製品側の追加）。
- 通知（管理者への受信箱通知）はWP25のため、画面に「管理者への通知は未接続です」と明記した。管理者の判断UIはPR⑥。
- 確認待ちの重複防止をクライアントでも行う（mockは制限なし）。これはサーバーの `pendingExists` と同じ規則の先回りで、仕様の変更ではない。

### 検証

- 静的：`scripts/authentication-source-checks.py` のWP23 PR⑤ブロック（通信先は依頼POST1本とリンクGET1本・管理者APIを呼ばない・端末保存／console／DOM属性へ秘密を出さない・二重送信防止・結果不明の再送・文書の追随）、`scripts/browser-ci-checks.py`（専用stepの個別上限）。
- 実ブラウザー：`scripts/invitation-write-browser.cjs`（`SEM_FOCUSED_INVITATION_WRITE`。実製品ホスト・合成DB・仮想認証器。acceptance-browser-events の専用stepで1回）。入力検査、400／429／403／409／500の固定文言、通信断→同じ操作番号での再送で依頼・監査が1件のまま、`pendingExists`（本物のサーバー応答）、許可済みリンクの取得は押したときだけ・URLの形・コピー（実クリップボード）とAPI無し環境のフォールバック、閉じる／画面移動／再読込での破棄、トークンの非残存（DOM・URL・端末保存・console・通信先URL）、409／404／422／429／500／形式違い／本物の失効後の409の固定文言。管理者による許可・失効は、合成の利用者を一時的に管理者にして製品APIを呼んで用意するだけで、管理者UIの検査ではない。
- 既存の `invitation-browser.cjs`（本人の参照・入力）は、合成の確認待ちがある状態のため送信が無効のままで期待値は同じ。検査ラベルだけ「確認待ち中の送信境界」へ更新した。
- **未検査**：実機・実volume・公開環境・人の受入、管理者UI（PR⑥で別に検査）、受信箱通知（WP25）、招待を使った登録の完了（別検査）。

## 管理者の招待管理UI（WP23 PR⑥）

`#/invitations/manage`（全体管理者）と `#/admin/users` の台帳を、書込みAPI（PR②③）とリンク表示API（PR④）へ接続した。**UIだけの変更**（`ProductUI/invitation-administration-view.js`・`ProductUI/authentication.js`、PR⑤のコメント1か所と案内文だけ `invitation-view.js`。Runtime・Storage・migration・`Program.cs`・固定mock（`wwwroot`）は変更なし。新しいJSファイルも作らない）。本人側（依頼送信・本人のリンク表示）はPR⑤のまま。

### 判断・直接発行・緊急失効

- 入口：既存の「詳細を確認・許可／拒否」「招待リンクを直接発行」「緊急失効」→ 採用中央モーダル（DOM・文言・必須／任意はmockのまま）。確定ボタン（判断を確定／直接発行／確認して即時失効）は、入力を開く直前の再取得（既存）が済めば有効。
- クライアント検査（サーバーが最終判断）：目的・失効理由は改行を許し前後の空白を除いて1〜500字（UTF-16）、コメントは0〜500字、いずれもLF以外の制御／書式文字・孤立サロゲートは不可。人数1〜5・日数1〜7の整数（小数・0・範囲外は送らない）。違反はAPIを呼ばず固定文言を `#modal-error` に出して該当欄へフォーカスする。
- 送信：`/api/auth/csrf` のトークンで `POST /api/ui/administration/invitations/requests/{id}/decision`（`{operationId, decision, comment}`）、`.../direct`（`{operationId, purpose, count, days}`）、`.../{id}/revoke`（`{operationId, reason}`）。`operationId` は拒否された送信ごとの新しいGUID。送信中はボタンと入力（選択を含む）を固定し、最初のawaitより前にbusyにして再入しない。
- 成功：200で、送った内容と一致する形の応答（判断＝依頼ID・判断・許可なら人数どおりの `invitation`／拒否なら `null`、直接発行＝`limit`＝送った人数・`uses:0`、失効＝招待ID・`Disabled`）だけを成功とする。ダイアログを閉じ、**一覧を1回だけ再取得**して案内（通知は未接続の注記つき）を出す。直接発行のあとだけ先頭ページへ戻す。許可・直接発行で出た有効リンクは「発行された招待リンク」（`#/invitations/manage`）と台帳（`#/admin/users`）にそのまま出る。形式違いの200は結果不明。
- 固定文言：400（項目別）、403、409 `operationId`（別の内容で使用済み）、409 `requestInvalid`／`requesterInactive`（許可できない。ダイアログは開いたままで、拒否へ切り替えて送れる）、429、結果不明。**409 `requestDecided`（他の管理者が先に判断）・409 `alreadyRevoked`・404** は、ダイアログを閉じて最新を再取得し、「ほかの管理者が先に判断しました」「すでに失効しています」「対象が見つかりませんでした」と案内する（先の判断・失効は上書きしない）。
- 結果不明（通信断・5xx・形式違いの200）：入力と選択を読み取り専用にし、「結果を確認する」を出す。押すと**同じ operationId・同じ本文**で再送し、処理済みなら既存の結果を200で返す（二重に許可・発行・失効されない）。閉じると破棄する。
- **緊急失効は新規登録だけを止める**。モーダルとトーストに「登録済みのユーザーには影響しません」と明記する（mockの文言どおり）。既存ユーザー・セッション・SecurityStampは変わらない（PR③）。

### リンクの表示（台帳・発行された招待リンク）

- 「有効」で発行方式が明らか（直接発行・依頼の許可）な記録にだけ「リンクを表示」を置く（台帳の「リンク」列・発行カード）。**押したときだけ** `GET /api/ui/administration/invitations/{id}/link`（`no-store`・クエリなし）を呼ぶ。画面を開く・自動再取得・ページ送り・書込みの成功では呼ばない。旧記録（発行方式が不明）には出さない。
- 応答は `{token}` の1項目・Base64Urlの形式検査のあと、**クライアントで** `location.origin + '/#/register?invite=' + encodeURIComponent(token)` を組み立てる。読取専用の入力欄の `value` プロパティだけ（DOM属性・アンカー・クエリ・端末保存・console・`window.name` に残さない）。コピー（クリップボードAPIが無い・失敗する環境では選択して手動コピーを案内）・閉じる（フォーカスは「リンクを表示」へ）。他の画面へ移る・再読込・pagehide・別の利用者・有効でなくなった再描画・401で破棄する。台帳ではパネルを表の上に置く。
- 固定文言：409「このリンクは使えません」、404、422「取り出せないため表示できません」、429、その他。409／404は一覧を取り直す。形式違い・余分な項目のある200は表示しない。

### 読取予算・自動再取得

- 追加するGETは「リンクを表示」のクリックだけ。ページ読込・自動再取得（7.5秒・5〜10秒の範囲）の間隔と回数は変えない。書込みの成功・409／404のあとの再取得は1回だけ。リンク表示中（フォーカスがパネル内）は既存どおり自動再取得で消さない。

### mockとの差分・仮判断

- 固定mockの台帳はリンクを常時アンカーで表示し、失効はlocalStorageへ模擬保存する。製品は秘密を一覧へ載せない契約のため、クリックで表示する方式に変え（コピー・閉じるはmockに無い製品側の追加）、保存はAPIの200だけを成功とする。mockの `localStorage` の失効保管庫は使わない。
- 受信箱通知・メールはWP25のため、依頼者・管理者への通知は書かず、画面に「通知は未接続です」の注記を残す（判断・直接発行のモーダルと成功の案内）。
- 自己判断（自分の依頼の許可）はサーバーが許す（PR②）ため、UIでも止めない。許可できない依頼（`requestInvalid`／`requesterInactive`）は拒否へ切り替えて送れる。
- 判断モーダルの選択の既定は mock どおり「許可してリンクを発行」。確定ボタンを押す（またはフォームをsubmitする）まで何も送らない。

### 検証

- 静的：`scripts/authentication-source-checks.py` のWP23 PR⑥ブロック（POSTは判断・直接発行・失効の3本だけ・リンクGETは管理者APIの1本・端末保存／console／DOM属性へ秘密を出さない・二重送信防止・結果不明の再送・成功は形式検査済みの200だけ・「未接続」案内の更新・アダプタの接続・文書の追随）、`scripts/browser-ci-checks.py`（専用stepの個別上限）。
- 実ブラウザー：`scripts/invitation-admin-write-browser.cjs`（`SEM_FOCUSED_INVITATION_ADMIN_WRITE`。実製品ホスト・合成DB・仮想認証器。本人側のPR⑤の検査とは時間と読取予算・書込みの流量を分けるため別ファイルにし、acceptance-browser-events の専用stepで1回）。判断（拒否＋コメント・許可でリンク1つ・コメント500字／501字・各エラー・同時の二重submitで送信1回・結果不明の再送で二重発行なし・他の管理者が先に判断した本物の409・404）、直接発行（入力検査・人数1〜5／日数1〜7の境界・各エラー・形式違いの200・結果不明の再送）、緊急失効（成功・結果不明の再送・既失効の本物の409・失効で変わるのは招待と監査だけ（全テーブル指紋）・失効後も既存ユーザーのセッションは有効・失効リンクの表示は本物の409）、リンク表示（取得はクリック時だけ・URLの形・コピー・閉じる・画面移動／再読込での破棄・自動再取得で消えない・409／404／422／429／500・形式違いの200・本物の422・台帳での表示・トークンの非残存）。既存の `invitation-administration-browser.cjs`（合成のadmin DTOと最終mockの比較）は、確定ボタンが有効になり確定の未接続表示が無くなったため、その期待を更新した（不正入力はクライアント検査で止まりPOST0、のまま）。
- **未検査**：実機・実volume・公開環境・人の受入、受信箱通知（WP25）、**招待を使った新規登録の完了と、失効後の登録開始の拒否の実ブラウザー確認**（検査ホストはメール未設定で登録開始が常に503になるため。サーバー側は `tests/Sem.EventAdmin.Checks/InvitationRevokeChecks.cs` が実際の `JoinService` で確認する）。「既存ユーザーのセッションが有効」は、このホストで使える唯一の合成利用者（操作する管理者本人）のセッションと、利用者・SecurityStamp・失効済みセッション等の不変で確認しており、別の登録済み利用者のセッションを使った確認ではない。

## 受信箱通知（WP25 PR①）

WP23から繰り延べた「招待依頼の受信」と「判断結果」を、業務確定と同じ `BEGIN IMMEDIATE` のトランザクション内で `Messages` へ書く。**サーバーのみ**（migrationなし・外部送信なし・UI変更なし・`Program.cs`・`wwwroot` は変更しない）。書込み口は `src/Sem.Web/Runtime/InboxNotifications.cs` だけで、Runtime全体で `Messages` へ行を追加するのはこのファイルのみ（静的検査で固定）。

- 冪等：`Messages.Id = "ntf:" + SHA256hex(種別|業務ID|宛先)[..60]`（64字以内・決定的）。同じIdが既にあれば追加しない。宛先が200件を超えると例外で全体を巻き戻す。時刻は `TimeProvider` 由来のUnix秒（`MessageReader` と同じ単位）。
- 依頼の受信（`InvitationRequested`・業務ID＝依頼ID）：依頼1行と監査を書いた後、同じTx内で、その時点の全体管理者（`IsAdmin`・有効・メール確認済み、依頼者本人を除く）へ1件ずつ。件名「招待リンクの依頼が届きました」、本文は固定文言で招待管理画面での確認を案内する。理由・人数・メール・トークンは含めない。冪等再送・`pendingExists`・入力エラー・401/403/429では書かない。
- 判断結果（`InvitationDecided`・業務ID＝依頼ID）：Pending条件付きUPDATEの行数が1だったときだけ、同じTx内で依頼者へ1件。許可と見送りで件名を分け、本文は固定文言で `#/invitations` を案内する。コメント・トークン・リンクは含めない。依頼者が無効・メール未確認でも判断自体は成功させ、その依頼者を通知の対象外にするだけ。直接発行と緊急失効は通知しない（変更なし）。
- 失敗：`Messages` の書込みが失敗すると500で全体を巻き戻し（依頼・招待・監査も残らない）、同じ操作番号で送り直せる。
- 検査：`tests/Sem.EventAdmin.Checks`（`InvitationRequestChecks`・`InvitationIssueChecks`）。宛先（有効な全体管理者だけ）・固定文言・本人だけが `MessageReader` で読めて未読数が増える・再送／409／400／429／500／20並列で増えない／判断の同時実行で1件だけ。静的検査は `scripts/authentication-source-checks.py` のWP25 PR①ブロック。
- 未実施：ブラウザー・実機・公開環境・人の受入。UIの「通知は未接続です」の文言はWP25 PR②で更新した（下の節）。受信箱の画面表示・Push送信は後続。

## 通知文言の更新（WP25 PR②・UIのみ）

PR①でサーバーが受信箱へ通知するようになったため、`invitation-view.js`（依頼画面・入力モーダル）と `invitation-administration-view.js`（管理画面・判断／直接発行モーダル・成功の案内・サービス管理の案内）の「通知は未接続です」を実挙動に合わせた。**UIの文言だけ**の変更（サーバー・migration・`Program.cs`・`wwwroot` は変更なし、新規JSなし）。

- 依頼の送信：「管理者の受信箱へ通知します（Push・メールは送らず、既読・到達は確認しません）」。
- 判断（許可・拒否）：モーダルと成功の案内で「依頼者の受信箱へ結果を通知します（Push・メールは送らず、既読・到達は確認しません）」。
- 直接発行：サーバーは通知を作らないため「直接発行では通知を作成しません（Push・メールも送りません）」と述べる。緊急失効は従来どおり通知の注記なし。
- 成功表示を偽らない：述べるのは「受信箱へ通知する」ことだけ。Push・メール・既読・到達は保証せず、依頼者が無効などで通知が書かれない場合もあるため「届く」とは断定しない。Push・メール通知は別のWP25のPR。
- 検査：`scripts/authentication-source-checks.py`（旧文言の不在と新文言の件数）、`scripts/invitation-write-browser.cjs`・`scripts/invitation-admin-write-browser.cjs`（新文言を肯定的に確認）。

## 2026-12-28 文言の更新

招待リクエストの通知は、管理者向け通知（通知設定の「管理者向け通知の設定」）で、受信箱のほか各管理者の設定に応じてPush・メールでも届く。このため、リクエスト送信側の案内を「管理者の受信箱へ通知します（Push・メールは送らず…）」から「管理者へ通知します（受信箱のほか、各管理者の通知設定に応じてPush・メールでも届きます。既読・到達は確認しません）」に改めた。判断結果の依頼者への通知は、従来どおり受信箱だけ。
