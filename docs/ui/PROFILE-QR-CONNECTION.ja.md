# プロフィールQR接続（WP07 PR①：サーバー側API）

## 範囲

要件正本の「プロフィールQR（24時間・再発行で旧リンク失効）」のうち、**サーバー側APIと合成検査だけ**を実装する段階。画面（ProductUI）の接続はPR②で、このPRは固定mockの171資産・ProductUI・Migrations・保存モデル（77モデル／43 migration）・`Program.cs`を変更しない。既存表 `ProfileQrCredentials`（利用者ごと1行）だけを使い、新しいmigrationは作らない。

**受付QR（WP19）とは別機能**で、接頭辞（`profile-qr:` と受付側）・表（`ProfileQrCredentials` と `EventParticipantQrs` 等）・期限を共用しない。受付QRの検証・スキャン・出席記録はこの段階に含めない。

実認証モード（`MapSemProfiles`／`AddSemProfileEdit` の登録経由）だけにあり、既定のdemo配置には存在しない。

## エンドポイント

| 経路 | 対象 | 概要 |
|---|---|---|
| `GET /api/ui/profile/qr` | 本人（通常セッション） | `{issued, issuedAt, expiresAt, expired, version}`。**トークンもハッシュも返さない** |
| `POST /api/ui/profile/qr` | 本人（通常セッション） | 入力 `{expectedVersion}`。発行・再発行。応答 `{version, issuedAt, expiresAt, url, qrSvg}` |
| `POST /api/ui/profile-qr/resolve` | 未ログイン可 | 入力 `{token}`（本文だけ）。最小公開DTOを返す |

本人側は常に通常セッションの本人の行だけを対象とし、IDを受け取らない（余分な項目は400）。限定Cookie（登録用・復旧用・初期設定用）は403、未認証・失効・SecurityStamp変更・無効化は401。クエリ文字列は全経路で400。応答は `Cache-Control: no-store`・`Referrer-Policy: no-referrer`（認証パイプラインの全体設定）。

## トークン・保存・期限

- トークン：`Base64Url(乱数32バイト)`＝43文字。DBへは `SHA-256("profile-qr:" + token)` の16進64文字（`TokenHash`、一意）だけを保存する。**平文は保存せず、ログ・Audits・例外・状態取得の応答に出さない**。平文が現れるのは発行応答の1回（`url` と、その `url` から作る `qrSvg` のモジュール）だけ。
- 時刻：`TimeProvider`。`IssuedAt`／`ExpiresAt` は固定幅の `yyyy-MM-dd'T'HH:mm:ss.fff'Z'`（UTC、文字列の辞書順が時刻順）。`ExpiresAt = IssuedAt + 24時間`。有効条件は `ExpiresAt > now`（**ちょうど期限は無効**）。
- 発行（BEGIN IMMEDIATEの1トランザクション）：通常セッション再確認 → 版照合（行なし＝0。不一致は409 `{currentVersion}`）→ 行が無ければ追加（版1）、あれば `RowVersion == expectedVersion` の条件付きUPDATEでハッシュ・時刻を置換して版+1（行数1を確認）→ **同じトランザクションで `Audits` へ記録**。どれか1つでも失敗すれば全体を巻き戻す。
- 再発行：同じ行のハッシュを置換するので**旧トークンは即失効**（期限内でも）。冪等再送は無い（平文を持たないので同じトークンを返せない）。二重クリック・同時再発行・古い画面は版競合409になり、成功は1件だけ。再読み込み（GET）で現在の版を取り直してから再発行する。
- 監査：`Audits` に `Action='ProfileQRLinkIssued'`、`ActorId`＝`EntityId`＝本人ID、`At`＝Unix秒（既存の他の時刻列と同じ）。トークン・ハッシュ・期限は書かない。

## QR画像

`qrSvg` はサーバー側で生成するSVG文字列（NuGet `Net.Codecrete.QrCodeGenerator` 3.2.1、MIT、依存なし。`dotnet list package --vulnerable --include-transitive` で脆弱性なし）。誤り訂正は Quartile（M以上）、余白4モジュール、色は固定（白地・黒モジュール）、白背景の矩形と黒モジュールの1本の `path` だけの固定構造。`<script>`・リンク属性・イベント属性・外部参照を含まない。ライブラリの利用は `ProfileQr*.cs` だけ（静的検査で固定）。クライアント側でQR生成ライブラリを読み込まない。

`url` は `{公開オリジン}/#/profile-qr?token=<token>`。**公開オリジンは配置設定（`AuthenticationSettings.PublicOrigin`）から取り**、要求のHostヘッダーは使わない（メール変更・招待・復旧のリンクと同じ方針）。トークンは**フラグメント**に置くので、ページ取得時にサーバー・アクセスログ・Referrerへ送られない（画面はPR②でフラグメントを読み、本文のPOSTで解決する）。

## 公開解決（resolve）

- 入力は本文 `{token}` だけ。URL・クエリにトークンを置かない（クエリは400）。JSON POST境界（Origin完全一致＋CSRF＋JSON＋本文1KiB上限）を通す。未ログインでは既存の `/api/auth/csrf` でCSRFトークンを取れる。
- 判定：ハッシュ一致 かつ `ExpiresAt > now` かつ 対象ユーザーが **Enabled かつ EmailConfirmed**。
- **無効・期限切れ・停止中・メール未確認・形式不正（43文字のBase64Url以外）・存在しない、はすべて同じ404・同じ本文**（`{"error":"このQRは使用できません。"}`）。無効の理由を区別できない。
- **閲覧しても期限を延長しない**。読み取り専用（読取snapshotだけ。`Audits`・資格情報行を書かない）。
- 公開DTO：`displayName`・`reading`・`callName`・`social`（`EventLocationLink.IsSafe` を通ったものだけ）・`answers`（**有効な**プロフィール設問と回答。`ProfileReader` と同じ公開ルールを `ProfilePublicProjection` として共有）・`expiresAt`。
- 返さない：ユーザーID・メール・画像・登録履歴・招待・版・認証情報・停止中設問・ハッシュ・絵文字アイコン。
- タイミング：形式が正しいトークンは、有効・無効を問わず同じ問い合わせ列（資格情報の検索→ユーザー確認→公開文面の投影）を実行し、最後に判定だけで分ける。形式不正は即404（形式は公開情報で、有効トークンの存在を示さない）。DB負荷の揺らぎ以上の厳密な定数時間は保証しない（トークンは256bitで、時間差から推測できる情報は無い）。

## 流量制限（暫定値。`ProfileQrOptions`）

- 発行：IP別 20回／10分、ユーザー別 5回／10分（厳しめ）。
- 状態取得：IP別 60回／分。
- resolve：IP別の固定窓 30回／分。有効・無効を問わず数え、超過は429（本文でトークンの状態を示さない）。

## 検査

`dotnet run --project tests/Sem.ProfileEdit.Checks -c Release`（既存Harnessへ統合。`tests/Sem.ProfileEdit.Checks/QrChecks.cs`）：未認証401・限定Cookie403・失効／stamp変更後の拒否、他人の状態に触れない（ID・クエリ・余分な項目）、GET応答にトークン・ハッシュが無い、発行応答のurl形式（フラグメント・43文字）とqrSvgの形式、DBには接頭辞付きSHA-256だけ（DBファイルのバイト列にも平文が無い）、24時間の境界（1ms前は有効・ちょうどは無効）、再発行で旧トークン404・新トークン200、版競合409・行なし期待版0・不一致の期待版は409・同時再発行5ラウンド（成功1件）、CSRF・Origin・クエリ・不正JSON・本文上限・Content-Type、流量制限（発行のIP別・ユーザー別、resolveのIP別）、resolveの最小性・SNSの不正URL除外・停止中設問除外、停止中・メール未確認の404、無効の全パターンで404本文が完全一致、閲覧で行が不変、`Audits` に `ProfileQRLinkIssued` が1件ずつ（トークン・ハッシュ無し）、ログにトークン・ハッシュ・公開値が出ない。`scripts/authentication-source-checks.py` に静的検査（明示認証モードだけで登録・demoに存在しない・IDを受け取らない・Hostを使わない・resolveがDBを書かない・Auditsとログへ平文を渡さない・QRライブラリは `ProfileQr*.cs` だけ）を追加した。

## 仮判断の記録

- **未ログイン最小公開**：QRを受け取った人はログインしていなくても、最小のDTO（表示名・読み・対面呼称・安全なSNS・有効な設問と回答）だけを見られる。要件の確定ではなく仮判断で、範囲の拡大・縮小はPR②までに確認する。
- **平文は再表示しない**：平文を保存しないので、画面を閉じたら同じQRを再表示できない。必要なら再発行（旧リンクは失効）。
- **フラグメント方式**：`/#/profile-qr?token=…`。サーバーへ送られない。
- **QRはサーバー側SVG**（`Net.Codecrete.QrCodeGenerator`）：クライアントへQR生成コードを足さない。
- **画像は公開しない**：公開DTOに画像・画像の有無を含めない。
- 流量制限の数値、公開DTOの項目（アイコンを含めない）は暫定。

## 未接続範囲

- 画面（プロフィール管理のQR発行・再発行・表示・コピー、`#/profile-qr` の閲覧画面）：**PR②**。このPRではProductUI・mockを変更せず、画面から呼ばれない。
- 受付QR（イベントの出席確認）：WP19。別の表・接頭辞・期限。
- 実機・実メール・実volumeでの確認、公開環境での実認証有効化は含めない。
