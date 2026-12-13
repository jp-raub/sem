# 保留時の Web（保留画面と実行API）の接続

migration 自動適用の設計 [MIGRATION-AUTOMATION-DESIGN](MIGRATION-AUTOMATION-DESIGN.ja.md) の 4章・5.1⑤の実装の契約。承認済みの判断は QMIG7（確認語だけでパスキー再認証なし）、QMIG8（失敗後の Web 再実行は2回まで）、QMIG9（保留画面は管理者だけの1画面。文言は PR で承認を得る）、QMIG10（`SEM_BACKUP_DIRECTORY` がなければ Web 実行不可）。

## 1. 置き場所

| 場所 | 役割 |
|---|---|
| `src/Sem.Web/Runtime/MaintenanceAdmin.cs` | メンテナンスホストの中だけで動く、保留画面・状態API・実行API・W2 の管理者確認 |
| `src/Sem.Web/Runtime/MaintenanceAdmin.Code.cs` | 起動ログの一回限りコードの経路（コード・限定セッション・2つの POST。7章）。部品は `FirstSetupGate.cs` を共用 |
| `src/Sem.Web/Runtime/MaintenanceHost.cs` | 起動統合（③）のメンテナンスホスト。Linux では `MaintenanceAdmin` を組み込み、Web 実行の成功で同じプロセスの通常起動へ進む |
| `src/Sem.Hosting/MigrationWeb.cs` | 判定（Web から実行できるか・未適用一覧の digest）と、適用コアの Web 経路（`MigrationTrigger.Web`）。Web の経路はここだけ |
| `src/Sem.Web/ProductUI/migration-view.html`・`migration-view.js` | 保留画面（採用mockに無い画面なので `wwwroot` ではなく ProductUI）。通常ホストでは配らない |
| `src/Sem.Web/ProductUI/maintenance.html`・`maintenance-view.js` | 起動ログのコードの入力欄（サインイン前の画面と、保留画面内の入力欄の動き。7章）。通常ホストでは配らない |

## 2. 表示（誰に何を）

| 利用者 | 画面（GET・HEAD の画面） | API |
|---|---|---|
| 未ログイン・一般・担当管理者・停止・メール未確認・失効・SecurityStamp 不一致（コードの経路がある保留中の公開OriginのHTTPS） | 汎用メンテナンス画面と同じ文＋コードの入力欄（503。scriptは `/assets/maintenance-view.js` だけ。保留の有無・理由・migration名を出さない） | 本文なしの 404（存在を示さない） |
| 平文HTTP・Host 不一致、コードの経路なし（`SEM_SETUP_WEB=disabled`・生存を始める前） | 汎用メンテナンス画面（503。scriptなし） | 本文なしの 404 |
| 特権管理者（`Bootstrap`）・全体管理者（`IsAdmin`） | 保留画面（503・`Retry-After`・CSP `default-src 'none'; script-src 'self'; connect-src 'self'`・no-store） | 下記 |
| 適用中で、実行者ではないが本人を確認できる要求（コードのセッション、またはこのプロセスで適用前にDBと照合した管理者の Cookie） | 固定文「別の操作を処理中です。時間をおいて再読み込みしてください。」（503・scriptなし）。コードの送信は 409 `busy` で同じ固定文 | 503 `{"reason":"maintenance"}` |
| 適用中（DB が入れ替わるので読まない）で、それ以外のログイン Cookie 付き要求 | 汎用メンテナンス画面（コードの経路があれば入力欄つき） | 503 `{"reason":"maintenance"}` |

W2（設計 4.2）：ログイン Cookie（`__Host-SEM-Auth`）を製品と同じ Data Protection 鍵（`DisableAutomaticKeyGeneration`。鍵は作らない）で検証し、`AspNetUsers` の `Enabled`・`EmailConfirmed`・`SecurityStamp`・`IsAdmin`・`Bootstrap` と `RevokedAuthSessions` を列名を固定した読み取り専用 SQL で照合する。既存の認証パイプライン・EF の DB・業務の部品は読み込まない。HTTPS で、Host が公開 Origin と一致する要求だけ（信頼プロキシの `X-Forwarded-*` は従来どおり）。

## 3. API

| API | 内容 |
|---|---|
| `GET /api/maintenance/migrations` | `{state, reason, blocked, codeEntry, runnable, attempts, attemptLimit, pending:[{id,class}], pendingDigest, confirmWord, last, run}`。値は固定語・ID・時刻・`pre-migrate-*` 名だけ（パス・例外本文・利用者情報なし）。`codeEntry`＝この識別（管理者）では越えられないが、起動ログのコードなら越えられる（画面がコードの入力欄を出す） |
| `GET /api/maintenance/csrf` | `{token}`（Cookie `__Host-SEM-CSRF`、ヘッダー `X-CSRF-TOKEN`） |
| `POST /api/maintenance/migrations/runs` | 本文 `{operationId, pendingDigest, confirm}`。受付後すぐ 202 `{runId, state:"queued"}`。適用はバックグラウンドで適用コア（`trigger=web`） |

実行の検査の順：本文上限（1KiB・413）→ Content-Type（415）→ 圧縮の拒否（415）→ Origin 完全一致（403 `origin`）→ 管理者（以外は 404）→ 流量（429）→ `X-CSRF-TOKEN`＋Antiforgery（400 `csrf`）→ 厳格 JSON（400 `input`）→ 同じ `operationId` の再送（200。同じ `runId`。二重に実行しない）→ 実行中（409 `busy`）→ 状態（409 `state`＝拒否・最新、`attempts`＝上限超過、`blocked`＝人が Web から越えられない保留・`authSafe=false`）→ 未適用一覧のずれ（409 `stale`）→ 確認語（400 `confirm`）→ 202。

- 確認語は「`<未適用件数>件を適用する`」（NFKC で正規化して比較。QMIG7：パスキー再認証はしない）。
- `pendingDigest`＝`SHA-256("sem-migration-pending-v1\n" + 未適用IDを改行で連結)`。
- 失敗後の Web 再実行は2回まで（状態ファイルの `attempts` が3以上で 409 `attempts`。QMIG8）。越えたら運用者コマンド（`apply-migrations --confirm`）で適用する。
- `SEM_BACKUP_DIRECTORY` がない（`backup-not-configured`）・バックアップ先を使えない・`pre-migrate-*` の上限・空き容量などの人が Web から越えられない理由は実行欄を出さず、固定の運用者コマンドの案内だけ（QMIG10）。
- 流量は管理者ごと1分あたり 読取120・CSRF 60・書込20。
- CLI・自動・日次バックアップが DB を使用中なら、実行の結果は `busy` で保留のまま（DB は変えない）。

成功（`applied`）：応答を返し終えるまで少し待ってからメンテナンスホストを止め、同じプロセスで通常起動（起動時検証を含む）へ進む。画面は `run.state=applied`、または API が無くなった後に `/health/ready` が 200 になったことで成功を表示し、［再読み込み］で通常の画面へ移る。実行を追跡していない画面が 404 を受けたとき（コードの期限切れ・再起動）は読み直して、サーバーが返す画面（コードの入力欄など）へ戻る。追跡中でも、`/health/ready` が 503 で `migration-applying` 以外（再起動による中断など）なら読み直す。失敗：再判定して保留へ戻る（lease を取り直せなければ従来どおり起動拒否）。

同じ画面・API は、起動ログの一回限りコードのセッションでも使える（7章）。コードのセッションでは、実行の検査の「管理者」がこのセッション、流量の単位が `maintenance-code` になる。

## 4. 保留画面の文言（QMIG9。承認を求める提案）

| 場所 | 文言 |
|---|---|
| 見出し | データベースの更新が保留されています |
| 説明 | 新しい版に必要なデータベースの更新が、自動では適用されませんでした。利用者にはメンテナンス中と表示しています。この画面は、管理者と、起動ログのコードを確認したブラウザーにだけ表示しています。 |
| 実行欄 | 実行すると、まず適用前バックアップを作り、作業コピーで適用と検証をしてからデータベースを入れ替えます。途中で失敗してもデータベースは適用前のまま残ります（自動で元の版へは戻しません）。／確認のため「N件を適用する」と入力してください／［適用を実行］ |
| 実行前の注意 | 実行前に、適用前バックアップが作られることと、バックアップ先の空き容量を確認してください。 |
| 適用中 | 更新を適用しています。この画面を閉じても処理は続きます。（段階：適用前バックアップの作成→作業コピーの準備→作業コピーへの適用→検証→入れ替え→起動時の検証） |
| 成功 | データベースの更新を適用しました。通常の画面を開くには再読み込みしてください。／適用前バックアップ：<名前>／［再読み込み］ |
| 失敗 | 更新を適用できませんでした。データベースは適用前のままです（自動で元の版へは戻しません）。（段階：<段階>）／適用前バックアップ：<名前>／元の版へ戻すときは、サーバーの運用者が前の版のイメージで restore-backup を実行し、適用前バックアップを復元します。原因を確認してから、もう一度実行することもできます。 |
| 巻き戻しの失敗 | 自動で元に戻せませんでした。サーバーの運用者の確認が必要です。 |
| Web から越えられない理由 | この理由はWebからは解消できません。サーバーの運用者が環境を整えてから、運用者コマンドで適用してください。／サーバーの運用者が、アプリを停止してから運用者コマンド apply-migrations を実行してください（--check で確認し、--confirm で適用します）。 |
| 再実行の上限 | Webからの再実行の上限（失敗後2回）に達しました。原因を確認してから、運用者コマンドで適用してください。 |
| 認証に関わる更新 | ログインに使う情報を変更する更新が含まれるため、Webからは実行できません。 |
| コードでは実行できない（`cli-only`） | 中断した更新（適用の記録を読めない・作業領域が残っている場合を含みます）、または更新の一覧の不一致があるため、Webからは実行できません。（続けて運用者コマンドの案内） |
| コードの入力を案内（`codeEntry`） | ログインに使う情報を変更する更新が含まれるため、管理者のログインだけでは実行できません。サーバーの起動ログのコードを確認すると実行できます。／起動ログのコードで実行する（下の入力欄） |
| 適用中の実行者でない本人 | 別の操作を処理中です。時間をおいて再読み込みしてください。 |
| サインイン前の画面 | メンテナンス中です／しばらくお待ちください。時間をおいて再読み込みしてください。／管理者の方／サーバーの起動ログに出ている SEM_MAINTENANCE_CODE のコードを入力してください／［確認する］［新しいコードを発行］ |
| コードの結果 | コードを入力してください。／コードが違うか、期限切れです。／試行回数が多すぎます。しばらく待ってからお試しください。／確認できませんでした。／新しいコードを発行しました（有効なコードやセッションがある間は発行されません）。サーバーの起動ログを確認してください。 |
| 拒否 | この状態では更新を適用できません。新しい版のイメージへ戻すか、サーバーの運用者が状況を確認してください（自動で元の版へは戻しません）。 |
| 確認語の不一致 | 確認の文字列が一致しません。表示どおりに入力してください。 |
| 一覧のずれ | 未適用の更新の一覧が変わりました。内容を確認してから、もう一度実行してください。 |

保留の理由・未適用の分類（自動適用可／手動で確認／分類なし）は固定語の日本語表記で出す（`migration-view.js` の `REASON`・`CLASS`）。

## 5. 画面の作り

- 表示は `textContent` だけ（HTML として解釈しない）。応答の形を厳格に確かめ、想定外は「想定外の応答でした」。端末ストレージ・外部通信なし。
- 二重送信の防止：送信中は実行ボタンを無効にし、結果の分からない送信（通信失敗）は同じ `operationId` で送り直す。
- 支援技術：状態は `role="status"`、入力の誤りは `role="alert"`、進行中の段階に `aria-current="step"`。不一致は入力欄へ、成功は［再読み込み］へ、失敗後は入力欄（実行できないときは見出し）へフォーカス。
- 起動直後（判定の準備中）は「状態を確認できませんでした」を出して読み直す。適用中は2秒おきに読み直す。
- 保留の固定語が出てから画面の準備が終わるまでの汎用画面には `Refresh: 3` を付け、その間に開いた（読み直した）ブラウザーも入力欄・保留画面へ進めるようにする（`migration-applying` の間は付けない）。
- 幅 320〜1440 と明暗で横はみ出しなし。

## 6. 検証

| 区分 | 内容 | 状態 |
|---|---|---|
| ローカル | `dotnet run --project tests/Sem.Hosting.Checks -c Release`（`MigrationWebChecks.cs`：権限〔未ログイン・一般・停止・失効・Stamp不一致・平文HTTP・Host不一致は404〕、POST の境界〔413・415・403 origin・429・400 csrf／input／confirm〕、202・同じ operationId の再送 200、実行中の busy、適用中は DB を読まない 503、検証の失敗→ failed → 再実行→成功→同じプロセスで通常へ、attempts 上限、バックアップ先なし＝blocked、authSafe=false、ダウングレード＝state、backup.lock 保持＝busy で保留へ、受け付けなかった要求は何も変えない、出力に秘密・パスなし） | 実施（合成DB・合成鍵・合成Cookie） |
| ローカル | `SEM_FOCUSED_MIGRATION_WEB=1 node scripts/migration-web-browser.cjs`（合成ホスト：保留画面→確認語の不一致は送らない→二重押しで1回→進捗→検証で失敗を注入→固定語・適用前バックアップ名→再実行→成功→再読み込みで通常の画面。未ログイン・一般は汎用画面と API 404。実製品ホスト：同じ合成配置で保留画面。幅320〜1440×明暗・外部通信0） | 実施（root：製品は `backup-unavailable` の案内まで。非root〔`nobody`〕：製品で実行→成功→同じプロセスで通常起動まで） |
| ローカル | `scripts/migration-startup-browser.cjs`（管理者向け API は未ログインに 404・Origin なしの実行は 403）、`authentication-source-checks.py`・`storage-source-checks.py`・`browser-ci-checks.py`・`mock-checks.py` | 実施 |
| CI | `main-integration.yml` の `acceptance-browser-focused` に専用 step（上限3分） | 未実施（PR の CI で確認する） |
| 実機・実DB・実volume・公開HTTPS・人の受入（文言の承認を含む） | — | 未実施 |

## 7. 起動ログの一回限りコードの経路

設計は [MIGRATION-UPDATE-FLOW-REDESIGN](MIGRATION-UPDATE-FLOW-REDESIGN.ja.md) の4章。ログインしていなくても、サーバーの起動ログを読める人が保留画面と実行APIを使える。

画面の流れ：汎用の文＋入力欄（`maintenance.html`）→ コードを `POST /api/maintenance/code` → 204 なら読み直し → 保留画面（`migration-view.html`）→ 確認語で実行 → 成功の表示 →［再読み込み］で通常の画面。管理者がログイン済みで `codeEntry` が真のときは、保留画面の中の同じ入力欄から進む（読み直すとコードの識別が選ばれ、CSRF トークンは実行のたびに取り直す）。

### 7.1 コードとセッション

- メンテナンスホストが `held`・`failed`・`refused` で生存を始めたときに、`SEM_MAINTENANCE_CODE code=XXXX-XXXX-XXXX-XXXX generation=<n> expiresInMinutes=30` を1行出す（受理 `SEM_MAINTENANCE_CODE_ACCEPTED`、失効 `SEM_MAINTENANCE_CODE_INVALIDATED … reason=<expired|attempts|session-ended>`）。起動時の判定・自動適用の間は出さない。
- 形式・期限（30分）・試行制限（接続元ごとに15分5回・1世代50回）・再発行の制限・セッションの期限（無操作15分・絶対60分）は初回設定と同じ部品（`FirstSetupGate`）。接続元は信頼プロキシ1段の `X-Forwarded-For` を適用した後。
- セッションはプロセス内にだけ持つ（コンテナの再起動で消える）。Cookie `__Host-SEM-Maintenance`（Secure・HttpOnly・SameSite=Strict）は製品の鍵で守る。鍵を読めなければ 503 で、コードは消費しない（CLI だけ）。
- `SEM_SETUP_WEB=disabled` の配置では、コードの行を出さず、下記の POST は 404。

| API | 内容 |
|---|---|
| `POST /api/maintenance/code` | `{code}`。204＋Cookie／400 `invalid-code`／429 `rate-limited`／409 `busy`（適用中に、本人を確認できる実行者でない人の送信。コードは確かめない）／503（鍵を読めない） |
| `POST /api/maintenance/code/renew` | `{}`。常に 202（有効なコードやセッションがある間などは発行しない。区別しない） |

検査の順：HTTPS・公開Origin の Host・経路が有効（以外は 404）→ 本文上限（413）→ Content-Type・圧縮（415）→ Origin 完全一致（403）→ クエリ（400）→ 厳格 JSON（400 `input`）。

### 7.2 セッションでできること

- 確認は DB を読まない。`GET /api/maintenance/migrations`・`GET /api/maintenance/csrf`・`POST …/runs` と保留画面を使える。CSRF トークンはこのセッションに束縛する（管理者 Cookie のトークンとは互いに使えない）。
- 管理者のログイン Cookie とコードのセッションの両方が有効な要求は、いまの判定で止められていない方の識別を使う（どちらも止まる・どちらも止まらないときは Cookie）。`authSafe=false` はコードのセッション（監査は `maintenance-code`）、中断などは Cookie になる。CSRF の発行・状態・実行は同じ選び方を通る。片方だけ有効ならそれを使う。適用中は、実行を受け付けた方にだけ進捗を見せる。
- 判定が変わって選ばれる識別が替わると、前に得た CSRF トークンは 400 `csrf` になる（取り直せば通る）。
- 同じ名前のコードの Cookie が2つ以上ある要求は、セッションなしにする。
- 未適用分が認証の表に触れる（`authSafe=false`）場合も、台帳がこの版と一致していれば実行できる。中断（`interrupted`）・台帳の不一致（`ledger-mismatch`）・状態の読取不能（`status-unreadable`）・作業領域の残り（`staging-present`）は `blocked=cli-only`（後の2つは中断した適用を隠しうるため）。拒否・バックアップ先なし・試行上限などは管理者 Cookie と同じ。
- 実行の条件（Origin・CSRF・確認語・`pendingDigest`・試行2回・単一実行器）は同じ。適用中は、実行を受け付けたコードのセッションにだけ進捗を見せる（成功の直後、ホストが止まるまでの間も、本人は `run.state=applied` を読める。Cookie の経路も同じ）。監査の `ActorId` は固定の `maintenance-code`。

### 7.3 検証

| 区分 | 内容 | 状態 |
|---|---|---|
| ローカル | `tests/Sem.Hosting.Checks`（`MigrationWebCodeChecks.cs`：画面の配信・`codeEntry`・ログの行・境界・接続元ごとの試行制限・入力の正規化・一回限り・CSRF の束縛・実行・`authSafe=false`・中断・状態の読取不能・作業領域の残り・台帳の不一致・両方の Cookie・重複した Cookie・成功直後の結果・拒否・無効化・鍵なし・再起動・適用中・出力にコードなし／`FirstSetupCodeChecks.cs`：行の名前） | 実施（合成DB・合成鍵・文書用アドレス） |
| ローカル | `scripts/migration-startup-browser.cjs` 6節（実製品ホスト・合成HTTPS：入力欄→誤り→再発行→コード→保留画面→再起動後は入力欄へ→実行→成功→通常の画面。`SEM_SETUP_WEB=disabled` は入力欄なし）、`SEM_FOCUSED_MIGRATION_WEB=1 node scripts/migration-web-browser.cjs` 1b（合成ホスト・`authSafe=false`：管理者の保留画面→コード→適用） | 実施（合成DB・合成鍵・合成HTTPS。非root） |
| CI | `main-integration.yml` の同じ検査と `migration-startup-browser.cjs`・`migration-web-browser.cjs` | 未実施（PR の CI で確認する） |
| 実機・実DB・公開HTTPS・人の受入（`cli-only` の文言の承認を含む） | — | 未実施 |
