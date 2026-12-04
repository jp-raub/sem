# 招待管理者の参照と未送信入力UI

## 採用範囲

要件の正本はNotion「要件・整合性・テスト観点」F03・U05／U06。固定mock `9cf8b031258fa1c9afe9668f54e61f002c4bce17` の全ラッパー適用後を基準にする。171資産は変更せず、実認証モードのProductUIへ接続する。

- `#/invitations/manage`：全体管理者には全体の依頼、Pendingだけの判断入口、直接発行入口を表示する。一般／イベント限定管理者の既存本人参照は維持する。
- `#/admin/users`：採用位置の招待リンク一覧を9列・横スクロール可能なtable-wrapへ接続する。ユーザー・権限・プリセット・テーマの管理は未接続と明記する。
- 判断・直接発行・緊急失効：採用native dialog、短いラベル・必須／任意、理由500文字、人数1〜5・日数1〜7・既定1、選択・入力・取消・起点フォーカス復帰を接続する。

**確定保存・通知・秘密リンク表示は未接続**。入力が有効でもsubmitは無効で、フォームsubmitを直接発火しても保存・成功表示・自動閉鎖へ進まない。緊急失効の業務上の即時性は説明するが、この段階で実行したようには見せない。キャンセル／×／Escape／背景は未送信入力を破棄する。

## 認可と参照契約

GET `/api/ui/administration/invitations` と `/page/{page}`。現在のセッション・stamp・失効と、DBの `Users.IsAdmin` を同じSQLite read snapshotで確認する。ServiceAdmin claimやクライアントのisAdminだけでは許可しない。匿名／無効認証401、現DB非管理者403。不正ページ・query・body400、非GET405。既存180読取／分・no-storeを維持する。

依頼と発行記録をそれぞれ100件、Created／ID降順、101件目は続き判定だけへ使用する。発行台帳の行は秘密コードではなくopaque IDで対応させ、TokenHash・ProtectedTokenをSELECTしない。メール、セキュリティstamp、秘密キーや受信者一覧も返さない。明示Direct／Requestまたは実在する関連依頼を方式に使い、旧方式・欠損人物／日時／上限は不明とする。旧記録の発行者を現在の管理者から補完しない。

入力を開く直前にも同じ現在権限と当該ページを再取得し、判断済み・失効済みの対象は操作入力へ移さない。対象がページから消えた場合も同様。取得失敗・別人DTO・未知／秘密列混入・権限喪失では古い全体記録を消し、正常0件や操作完了へ変換しない。モーダル閉鎖後の遅延応答を再生しない。

## 検証の区別

- 専用.NET回帰：合成DBの実管理者、現権限剥奪、偽claim、多重claim、stamp・session・失効、最小列、100件ページング、欠損記録、DB／WAL不変。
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
