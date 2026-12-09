# 保留時の Web（保留画面と実行API）の接続

migration 自動適用の設計 [MIGRATION-AUTOMATION-DESIGN](MIGRATION-AUTOMATION-DESIGN.ja.md) の 4章・5.1⑤の実装の契約。承認済みの判断は QMIG7（確認語だけでパスキー再認証なし）、QMIG8（失敗後の Web 再実行は2回まで）、QMIG9（保留画面は管理者だけの1画面。文言は PR で承認を得る）、QMIG10（`SEM_BACKUP_DIRECTORY` がなければ Web 実行不可）。

## 1. 置き場所

| 場所 | 役割 |
|---|---|
| `src/Sem.Web/Runtime/MaintenanceAdmin.cs` | メンテナンスホストの中だけで動く、保留画面・状態API・実行API・W2 の管理者確認 |
| `src/Sem.Web/Runtime/MaintenanceHost.cs` | 起動統合（③）のメンテナンスホスト。Linux では `MaintenanceAdmin` を組み込み、Web 実行の成功で同じプロセスの通常起動へ進む |
| `src/Sem.Hosting/MigrationWeb.cs` | 判定（Web から実行できるか・未適用一覧の digest）と、適用コアの Web 経路（`MigrationTrigger.Web`）。Web の経路はここだけ |
| `src/Sem.Web/ProductUI/migration-view.html`・`migration-view.js` | 保留画面（採用mockに無い画面なので `wwwroot` ではなく ProductUI）。通常ホストでは配らない |

## 2. 表示（誰に何を）

| 利用者 | 画面（GET・HEAD の画面） | API |
|---|---|---|
| 未ログイン・一般・担当管理者・停止・メール未確認・失効・SecurityStamp 不一致・平文HTTP・Host 不一致 | 汎用メンテナンス画面（503。scriptなし。保留の有無・理由・migration名を出さない） | 本文なしの 404（存在を示さない） |
| 特権管理者（`Bootstrap`）・全体管理者（`IsAdmin`） | 保留画面（503・`Retry-After`・CSP `default-src 'none'; script-src 'self'; connect-src 'self'`・no-store） | 下記 |
| 適用中（DB が入れ替わるので読まない）で、実行を受け付けた本人以外の Cookie 付き要求 | 汎用メンテナンス画面 | 503 `{"reason":"maintenance"}` |

W2（設計 4.2）：ログイン Cookie（`__Host-SEM-Auth`）を製品と同じ Data Protection 鍵（`DisableAutomaticKeyGeneration`。鍵は作らない）で検証し、`AspNetUsers` の `Enabled`・`EmailConfirmed`・`SecurityStamp`・`IsAdmin`・`Bootstrap` と `RevokedAuthSessions` を列名を固定した読み取り専用 SQL で照合する。既存の認証パイプライン・EF の DB・業務の部品は読み込まない。HTTPS で、Host が公開 Origin と一致する要求だけ（信頼プロキシの `X-Forwarded-*` は従来どおり）。

## 3. API

| API | 内容 |
|---|---|
| `GET /api/maintenance/migrations` | `{state, reason, blocked, runnable, attempts, attemptLimit, pending:[{id,class}], pendingDigest, confirmWord, last, run}`。値は固定語・ID・時刻・`pre-migrate-*` 名だけ（パス・例外本文・利用者情報なし） |
| `GET /api/maintenance/csrf` | `{token}`（Cookie `__Host-SEM-CSRF`、ヘッダー `X-CSRF-TOKEN`） |
| `POST /api/maintenance/migrations/runs` | 本文 `{operationId, pendingDigest, confirm}`。受付後すぐ 202 `{runId, state:"queued"}`。適用はバックグラウンドで適用コア（`trigger=web`） |

実行の検査の順：本文上限（1KiB・413）→ Content-Type（415）→ 圧縮の拒否（415）→ Origin 完全一致（403 `origin`）→ 管理者（以外は 404）→ 流量（429）→ `X-CSRF-TOKEN`＋Antiforgery（400 `csrf`）→ 厳格 JSON（400 `input`）→ 同じ `operationId` の再送（200。同じ `runId`。二重に実行しない）→ 実行中（409 `busy`）→ 状態（409 `state`＝拒否・最新、`attempts`＝上限超過、`blocked`＝人が Web から越えられない保留・`authSafe=false`）→ 未適用一覧のずれ（409 `stale`）→ 確認語（400 `confirm`）→ 202。

- 確認語は「`<未適用件数>件を適用する`」（NFKC で正規化して比較。QMIG7：パスキー再認証はしない）。
- `pendingDigest`＝`SHA-256("sem-migration-pending-v1\n" + 未適用IDを改行で連結)`。
- 失敗後の Web 再実行は2回まで（状態ファイルの `attempts` が3以上で 409 `attempts`。QMIG8）。越えたら運用者コマンド（`apply-migrations --confirm`）で適用する。
- `SEM_BACKUP_DIRECTORY` がない（`backup-not-configured`）・バックアップ先を使えない・`pre-migrate-*` の上限・空き容量などの人が Web から越えられない理由は実行欄を出さず、固定の運用者コマンドの案内だけ（QMIG10）。
- 流量は管理者ごと1分あたり 読取120・CSRF 60・書込20。
- CLI・自動・日次バックアップが DB を使用中なら、実行の結果は `busy` で保留のまま（DB は変えない）。

成功（`applied`）：応答を返し終えるまで少し待ってからメンテナンスホストを止め、同じプロセスで通常起動（起動時検証を含む）へ進む。画面は `run.state=applied`、または API が無くなった後に `/health/ready` が 200 になったことで成功を表示する。失敗：再判定して保留へ戻る（lease を取り直せなければ従来どおり起動拒否）。

## 4. 保留画面の文言（QMIG9。承認を求める提案）

| 場所 | 文言 |
|---|---|
| 見出し | データベースの更新が保留されています |
| 説明 | 新しい版に必要なデータベースの更新が、自動では適用されませんでした。利用者にはメンテナンス中と表示しています。この画面は特権管理者と全体管理者にだけ表示しています。 |
| 実行欄 | 実行すると、まず適用前バックアップを作り、作業コピーで適用と検証をしてからデータベースを入れ替えます。途中で失敗してもデータベースは適用前のまま残ります（自動で元の版へは戻しません）。／確認のため「N件を適用する」と入力してください／［適用を実行］ |
| 実行前の注意 | 実行前に、適用前バックアップが作られることと、バックアップ先の空き容量を確認してください。 |
| 適用中 | 更新を適用しています。この画面を閉じても処理は続きます。（段階：適用前バックアップの作成→作業コピーの準備→作業コピーへの適用→検証→入れ替え→起動時の検証） |
| 成功 | データベースの更新を適用しました。通常の画面を開くには再読み込みしてください。／適用前バックアップ：<名前>／［再読み込み］ |
| 失敗 | 更新を適用できませんでした。データベースは適用前のままです（自動で元の版へは戻しません）。（段階：<段階>）／適用前バックアップ：<名前>／元の版へ戻すときは、サーバーの運用者が前の版のイメージで restore-backup を実行し、適用前バックアップを復元します。原因を確認してから、もう一度実行することもできます。 |
| 巻き戻しの失敗 | 自動で元に戻せませんでした。サーバーの運用者の確認が必要です。 |
| Web から越えられない理由 | この理由はWebからは解消できません。サーバーの運用者が環境を整えてから、運用者コマンドで適用してください。／サーバーの運用者が、アプリを停止してから運用者コマンド apply-migrations を実行してください（--check で確認し、--confirm で適用します）。 |
| 再実行の上限 | Webからの再実行の上限（失敗後2回）に達しました。原因を確認してから、運用者コマンドで適用してください。 |
| 認証に関わる更新 | ログインに使う情報を変更する更新が含まれるため、Webからは実行できません。 |
| 拒否 | この状態では更新を適用できません。新しい版のイメージへ戻すか、サーバーの運用者が状況を確認してください（自動で元の版へは戻しません）。 |
| 確認語の不一致 | 確認の文字列が一致しません。表示どおりに入力してください。 |
| 一覧のずれ | 未適用の更新の一覧が変わりました。内容を確認してから、もう一度実行してください。 |

保留の理由・未適用の分類（自動適用可／手動で確認／分類なし）は固定語の日本語表記で出す（`migration-view.js` の `REASON`・`CLASS`）。

## 5. 画面の作り

- 表示は `textContent` だけ（HTML として解釈しない）。応答の形を厳格に確かめ、想定外は「想定外の応答でした」。端末ストレージ・外部通信なし。
- 二重送信の防止：送信中は実行ボタンを無効にし、結果の分からない送信（通信失敗）は同じ `operationId` で送り直す。
- 支援技術：状態は `role="status"`、入力の誤りは `role="alert"`、進行中の段階に `aria-current="step"`。不一致は入力欄へ、成功は［再読み込み］へ、失敗後は入力欄（実行できないときは見出し）へフォーカス。
- 起動直後（判定の準備中）は「状態を確認できませんでした」を出して読み直す。適用中は2秒おきに読み直す。
- 幅 320〜1440 と明暗で横はみ出しなし。

## 6. 検証

| 区分 | 内容 | 状態 |
|---|---|---|
| ローカル | `dotnet run --project tests/Sem.Hosting.Checks -c Release`（`MigrationWebChecks.cs`：権限〔未ログイン・一般・停止・失効・Stamp不一致・平文HTTP・Host不一致は404〕、POST の境界〔413・415・403 origin・429・400 csrf／input／confirm〕、202・同じ operationId の再送 200、実行中の busy、適用中は DB を読まない 503、検証の失敗→ failed → 再実行→成功→同じプロセスで通常へ、attempts 上限、バックアップ先なし＝blocked、authSafe=false、ダウングレード＝state、backup.lock 保持＝busy で保留へ、受け付けなかった要求は何も変えない、出力に秘密・パスなし） | 実施（合成DB・合成鍵・合成Cookie） |
| ローカル | `SEM_FOCUSED_MIGRATION_WEB=1 node scripts/migration-web-browser.cjs`（合成ホスト：保留画面→確認語の不一致は送らない→二重押しで1回→進捗→検証で失敗を注入→固定語・適用前バックアップ名→再実行→成功→再読み込みで通常の画面。未ログイン・一般は汎用画面と API 404。実製品ホスト：同じ合成配置で保留画面。幅320〜1440×明暗・外部通信0） | 実施（root：製品は `backup-unavailable` の案内まで。非root〔`nobody`〕：製品で実行→成功→同じプロセスで通常起動まで） |
| ローカル | `scripts/migration-startup-browser.cjs`（管理者向け API は未ログインに 404・Origin なしの実行は 403）、`authentication-source-checks.py`・`storage-source-checks.py`・`browser-ci-checks.py`・`mock-checks.py` | 実施 |
| CI | `main-integration.yml` の `acceptance-browser-focused` に専用 step（上限3分） | 未実施（PR の CI で確認する） |
| 実機・実DB・実volume・公開HTTPS・人の受入（文言の承認を含む） | — | 未実施 |
