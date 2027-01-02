# 初回設定のWeb化（DB・鍵の作成と初期管理者の作成。設計）

新規インストールの初回設定（DB・Data Protection鍵の作成と、初期管理者＝特権アカウントの作成）を、運用者コマンドではなくWebから行えるようにするための**設計書**。このPRは文書だけで、コード・migration・`wwwroot`・`mock-manifest.json`・`Program.cs` は変更しない。要件の正本はNotion「要件・整合性・テスト観点」。現行の手順は [INIT-STORAGE](INIT-STORAGE.ja.md)・[INIT-STORAGE-DEPLOY](INIT-STORAGE-DEPLOY.ja.md)・[PRIVILEGED-SETUP](PRIVILEGED-SETUP.ja.md)、メール送信設定との関係は [MAIL-SETTINGS-WEB-DESIGN](../runtime/MAIL-SETTINGS-WEB-DESIGN.ja.md)、メンテナンスホストは [MIGRATION-AUTOMATION-DESIGN](../runtime/MIGRATION-AUTOMATION-DESIGN.ja.md)・[MIGRATION-WEB-CONNECTION](../runtime/MIGRATION-WEB-CONNECTION.ja.md)。

タグ：【事実】＝リポジトリで確認した内容（根拠のファイル行つき）／【推測】＝未確認の見込み／【判断】＝本書の提案（利用者の確認待ちは末尾の QSETUPx）。

利用者の決定（QSETUP、2026-12-12。変更しない）：
- **範囲はB**：管理者の作成だけでなく、DB・鍵の作成もWebで行う。
- **確認方法はA**：サーバー側（起動時のDockerログ）に出る**一回限りのコード**をWebへ入力して、初回設定を始める権限を確かめる。
- **公開Webで秘密値を受けて管理者を作る旧方式（`BootstrapSecret`）は採らない**（認証の迂回経路になるため。[PRIVILEGED-SETUP](PRIVILEGED-SETUP.ja.md) 冒頭）。**配置設定の秘密値をWebへ入力する案も採らない**（DB・鍵・保全先のパスや公開Originは従来どおり環境変数で与え、Webでは入力しない）。

## 1. 現状

### 1.1 運用者コマンド（CLI）

- 【事実】新規インストールは `--host-operator init-storage --check`（前提検査のみ・leaseも取らない）→ `--confirm`（DB・鍵1本・保全先を作る）の2段（[INIT-STORAGE](INIT-STORAGE.ja.md)「実行方法」、`src/Sem.Hosting/HostOperator.InitStorage.cs`）。利用者・`SiteStates` は作らない。
- 【事実】初期化は作業領域 `.sem-init-<id>/` で作り、製品と同じ `ProductStorage.OpenAsync` で検証してから**鍵→DBの順**に上書きなしで移す。**DBの配置が確定点**で、確定前の失敗は今回作ったものだけを巻き戻す。中断残骸の自動清掃はしない（`ProductStorageInitializer.cs` 冒頭の要約、[INIT-STORAGE](INIT-STORAGE.ja.md)「安全設計」）。
- 【事実】既にDBがあれば `database-present`、鍵があれば `keys-present`、作業領域の残存は `staging-present` などで拒否し、何も作らない（`ProductStorageInitializer.cs:156-204`）。
- 【事実】特権アカウントの作成は `--host-operator setup-privileged --email … --display-name … --confirm`。`Bootstrap=1`・未有効・鍵なしの利用者と `SiteStates.PendingAdminId`、ハッシュだけの確認トークンを1つのBEGIN IMMEDIATEトランザクションで作り、`already-initialized`／`admin-exists`／`pending-exists` で二重作成を拒否する（[PRIVILEGED-SETUP](PRIVILEGED-SETUP.ja.md)「作成の内容」「一回限りの保証」、`HostOperator.cs:81-83`）。
- 【事実】メール送信設定が無い配置では `--link-to-terminal` で、確認リンクを**標準出力が対話端末のときだけ**1回表示する（`HostOperator.cs:58`）。行IDの接頭辞 `pst:`（リンク）／`pstg:`（確認後の限定セッション）で区別し、端末表示から始めた限定セッションでだけメール送信設定の初回設定を許す（`PrivilegedSetupService.cs:42,94`、`PrivilegedSetupOperator.cs:69,90-95`）。
- 【事実】公開API `/api/setup/{status,confirm,passkey-options,complete}` は発行済みトークンを**消費するだけ**で、作成・発行の操作は無い。`complete` で `Initialized=1`・全体管理者になる（[PRIVILEGED-SETUP](PRIVILEGED-SETUP.ja.md)「公開API」）。パスキー登録は標準Identity・UV必須。

### 1.2 ストレージ未初期化のときの起動

- 【事実】実認証モードの起動は、まずmigrationの起動判定（`MaintenanceHost.RunStartupAsync`、`Program.cs:31`）を通る。判定は読み取り専用の `MigrationApplier.AssessAsync` で、DBファイルが無ければ `refused`／`database-missing`（`MigrationApplier.cs:151-152`）。
- 【事実】`database-missing`・`symlink`・`unsupported-platform` は「配置の誤り」として `Rejected` になり（`MigrationStartup.cs:36,45-51`）、標準エラーへ `SEM_PRODUCT_STARTUP_REJECTED` を1行出して終了コード1で終わる（`MaintenanceHost.cs:93`）。lease保持中（別プロセスが実行中）も `busy` で同じく拒否。
- 【事実】判定を通っても `ProductStorage.OpenAsync` がDB・鍵ディレクトリ・保全先の存在を要求し、無ければ同じく `SEM_PRODUCT_STARTUP_REJECTED`（`ProductStorage.cs:63`、`Program.cs:33-35`）。**アプリはDBを新規作成しない**（[INIT-STORAGE](INIT-STORAGE.ja.md)「目的と範囲」）。
- 【事実】したがって現在、未初期化の配置でコンテナを起動すると**Webは一切応答せずにプロセスが終わる**。拒否の理由（`database-missing` など）は出力に出ない。
- 【推測】sem-cd 配下でこの状態になると、再起動ポリシーによっては起動→拒否を繰り返す（`scripts/cd/updater.py` の `stop_failed` は再起動ポリシーによるループを前提にしている。`updater.py:519`）。

### 1.3 メンテナンスホスト（流用できる部品）

- 【事実】未適用migrationがあるときだけ立てる最小のWebホスト。通常のサービス登録（認証・業務API・ワーカー）をせず、`/api/**` は 503 `{"reason":"maintenance"}`、`/health/ready` は 503 `{"status":"migration-*"}`（`MaintenanceHost.cs` 冒頭）。
- 【事実】保留・失敗の間は **lease（`sem.runtime.lock`）を持ったまま生存**し、運用者コマンドは `busy` になる（`MaintenanceHost.cs:70,74`）。Webからの適用の間だけleaseを手放して適用コアに渡し、成功したら**同じプロセスで通常起動へ進む**（`MaintenanceAdmin.cs:159,387`、`MaintenanceHost.cs` の `Applied`）。
- 【事実】`MaintenanceAdmin` は信頼プロキシ1段だけの `X-Forwarded-*`（`MaintenanceAdmin.cs:93`）、HTTPSかつHostが公開Originと一致する要求だけを扱う（`:164-165`）、本文上限・Content-Type・Origin完全一致（403）→流量→`X-CSRF-TOKEN`＋Antiforgery の順の境界検査（`:322-331`）を持つ。
- 【事実】sem-cd の更新器は `/health/ready` の503本文の固定語のうち `migration-applying`／`migration-held`／`migration-failed`／`migration-refused` だけを読み、それ以外の503は失敗として扱う（`updater.py:42-53`）。【PR⑥で更新】`setup-pending`／`setup-applying`／`setup-failed` も読む（9章）。

## 2. 目的と非目的

目的：
- 実認証モード（`SEM_APPLICATION_MODE=authenticated`）で、**空の配置**から「DB・鍵・保全先の作成→初期管理者（メール確認＋UV必須のパスキー）の作成→通常起動」までをブラウザーで完了できる。
- 開始の権限は、**起動ログにだけ出る一回限りのコード**を知っていることで確かめる（ログを読める者＝コンテナの運用者）。
- 既に初期化済みの配置では、Web経路が**存在しない**（ルートが無い・ホストが立たない）。

非目的：
- 配置設定（DB・鍵・保全先のパス、公開Origin、信頼プロキシ）のWeb入力。従来どおり環境変数で与える（利用者の決定）。
- demo配置での初回設定（demoは保存を持たない）。
- 実volume・実DB・実鍵での自動検証（ユーザー作業）。
- 中断残骸（`staging-present`）の自動清掃（現行方針どおり手動。[INIT-STORAGE](INIT-STORAGE.ja.md)「中断された場合の手動確認」）。
- バックアップからの復元（既存の `restore-backup` 系）。

## 3. 起動判定と状態遷移

### 3.1 起動判定（読み取り専用。何も作らない）

【判断】実認証モードの起動時、既存のmigration判定の**前後に**次の判定を足す。どれも読み取り専用で、DB・鍵・保全先へ書かない。

| 配置の状態 | 判定 | 起動 |
|---|---|---|
| DBが無く、`init-storage --check` と同じ前提検査が `ready-to-initialize` | 段階A（DB・鍵から） | **初期化待ちホスト** |
| DBが無く、前提検査が拒否（`keys-present`・`staging-present`・`data-not-empty`・`unsafe-permissions`・`root-not-allowed` など） | 配置の誤り | 従来どおり拒否。【判断】標準エラーへ `SEM_SETUP_UNAVAILABLE reason=<語>` を1行加える（理由語は [INIT-STORAGE](INIT-STORAGE.ja.md) の拒否語。パスは出さない） |
| DBがあり、migration判定が `up-to-date` で、`SiteStates.Initialized=0`・全体管理者なし・特権アカウントなし | 段階B（管理者から） | **初期化待ちホスト** |
| 同上だが、特権アカウントが待機中（`PendingAdminId` あり） | 3.4 の再開規則 | 再開規則に従う |
| `Initialized=1`、または全体管理者がいる | 初期化済み | 通常起動（初期化待ちホストは**決して**立てない） |
| lease保持中（`busy`）・リンク・migrationの未適用 | 既存の判定 | 既存どおり（拒否、またはメンテナンスホスト） |

- 【判断】段階Bの判定は `MaintenanceAdmin` と同じく、**列名を固定した読み取り専用SQL**（`SiteStates`・`AspNetUsers` の `IsAdmin`・`Bootstrap`、`EmailTickets` の `Id` 接頭辞・期限）で行い、EFのモデルを読み込まない。
- 【判断】判定から初期化待ちホストの lease 取得までの間の変化（TOCTOU）は、lease取得後に同じ判定をやり直して吸収する（`init-storage` と同じ作法）。

### 3.2 状態遷移

```
            起動判定（3.1）
   段階A ──┐        ┌── 段階B（DBあり・管理者不在）
           ▼        ▼
     ① 未初期化：コード待ち（lease保持・コードをログへ）
           │ コード一致（一回限り）
           ▼
     ② 検証済み限定セッション（ブラウザー1つだけ・メモリ上）
           │ 「DB・鍵を作成」（段階Aだけ）
           ▼
     ③ DB・鍵の作成（ProductStorageInitializer。lease→作業領域→検証→鍵→DB＝確定点）
           │ 成功                         │ 確定前の失敗：巻き戻し済みなら②へ戻る（再試行2回まで）
           ▼                              │ 巻き戻し不完全・確定後の検証失敗：⑥へ
     ③' メール設定の確認（保存して確認メール→同じブラウザーでリンクを開き受信確認。FIRST-SETUP-MAIL-FIRST-DESIGN 4章）
           │ 確認済み（T31 段1以降は飛ばせる配置は無い。常に③を通る）
           ▼
     ④ 初期管理者の作成（PrivilegedSetupOperator。確認したメール設定と1トランザクション）
           │ 成功（確認メール送信）
           ▼
     ⑤ 初期化待ちホストを止め、同じプロセスで通常起動へ（メンテナンスホストの Applied と同じ経路）
           │ 以後は既存の /api/setup/*（確認→パスキー登録→complete で Initialized=1）
           ▼
         通常運用

     ⑥ 停止状態（setup-failed）：Web からは何もしない。運用者が CLI・手動手順で確認して再起動
```

| 状態 | 保持するもの | `/health/ready`（503の固定語） |
|---|---|---|
| ① コード待ち | コードのハッシュ・期限・失敗回数（**メモリのみ**） | `setup-pending` |
| ② 検証済み | セッションIDのハッシュ・CSRF・期限（メモリのみ） | `setup-pending` |
| ③ 作成中 | 実行中の印（メモリ）・作業領域（ディスク） | `setup-applying` |
| ④ 管理者作成中 | — | `setup-applying` |
| ⑥ 停止状態 | 失敗の段階語（メモリ） | `setup-failed` |

### 3.3 DB・鍵の作成（③）の順序と巻き戻し

1. 【判断】初期化待ちホストは起動時に `data`（DBの親ディレクトリ）が無ければ0700で作り、**leaseを持ったまま待つ**（`init-storage` の前提は「空の `keys/` と `sem.runtime.lock` だけ」を許すので、待機自体は前提を壊さない）。保持中は CLI の `init-storage`・`setup-privileged` が `busy`／`storage-not-ready` になる。
2. 【判断】作成の直前に lease を手放し、既存の `ProductStorageInitializer.InitializeAsync`（CLIと同じ関数。`checkOnly=false`）を呼ぶ。これは自分で lease を取り直し、前提検査をやり直してから作業領域で作る。メンテナンスホストの「Web適用の間だけ手放す」と同じ作法（1.3）。手放した瞬間にCLIが先に lease を取った場合は `busy` で何も作らず、画面に「別の初期化が実行中です」を出して②へ戻る（CLIの初期化が確定すれば、次の判定で `database-present`）。
3. 結果の扱い（`StorageInitOutcome`）：
   - `Initialized`：lease を持ち直し、④へ。
   - `Rejected`（`database-present` など）：何も作っていない。②へ戻して理由語を表示。`database-present` なら初期化待ちを終える（再起動で段階Bか通常起動）。
   - `Failed` かつ `rollback=complete`：確定前に巻き戻し済み。②へ戻り、Webからの再試行を**2回まで**許す（QMIG8 と同じ上限。QSETUP7）。
   - `Failed` かつ `rollback=incomplete`、または `Partial`（確定後の検証・後片付けの失敗）：⑥停止状態。Webからは再試行させない（残骸の扱いは人の判断。[INIT-STORAGE](INIT-STORAGE.ja.md) の手動確認）。
4. 出力は既存の固定語だけ（段階名・件数・スナップショットID）。パス・例外本文は画面・ログへ出さない。
5. 【実装（PR④）】`database-present` は「起動拒否→再起動」ではなく、初期化待ちホストを止めて**同じプロセスで次の起動判定**（migration判定→段階Bか通常起動）へ進む（再起動ループ・sem-cd の失敗扱いを避けるため。段階Bでは新しいコードを出す）。作成後に lease を持ち直せないときだけ従来どおり拒否する。

### 3.4 途中でプロセスが落ちた場合の再開・破棄

| 落ちた時点 | 次の起動で | 理由 |
|---|---|---|
| ①・②（コード・セッション） | 新しいコードで①からやり直し | 全てメモリ上。何も残らない |
| ③の確定前（作業領域が残る） | `staging-present` で拒否（`SEM_SETUP_UNAVAILABLE reason=staging-present`） | 現行どおり自動清掃しない。手動確認→再起動で段階A |
| ③の確定後・④の前 | 段階B（新しいコードで④から） | DBはあるが管理者がいない |
| ③'の確認後・④の前（再起動・セッション切れ） | 段階B（新しいコードで③'から） | メール設定はメモリだけに持つ |
| 旧版が残した `psw:` の待機中 | 段階B（**再発行**として④をやり直す） | 【判断】`psw:` はもう発行しないが、`psw:` だけが残る待機中は「再開待ち」と判定する。再発行は `--reissue` と同じく同じ利用者行を更新し、旧トークンを無効化・SecurityStampを更新する |
| 確認後（`pstg:` が有効）・complete 前 | 通常起動 | 限定Cookie（製品の鍵で保護・DBに行あり）で既存の `#/account/setup` から続けられる |
| CLIで作った待機中（`pst:` が有効・確認メールのリンクが有効） | 通常起動 | 運用者の端末・メールにリンクがあり、Webは関与しない |
| 待機中の期限切れ（どの経路でも） | 段階B（再発行） | 端末・メールのリンクは使えない。CLIの `--reissue` も引き続き使える |
| complete 済み（`Initialized=1`） | 通常起動。初期化待ちホストは立たない | — |

- 【実装（メール先行 PR③）】④は確認メールの行（CLI のメールと同じ接頭辞なし）だけを作る。`psw:` は発行しない（`PrivilegedSetupOperator` は端末表示と Web の併用を拒否する）。送信に失敗したらその行を無効（`Used`）にし、再試行・次の起動は段階Bの再発行になる。Web からの再発行は、`psw:` 以外の有効なリンク・グラントがあれば `pending-exists` で拒否する（起動判定と同じ条件をトランザクション内でも確かめる）。
- 【判断】「既に初期化済み」の拒否は二重にする：起動判定（3.1）で立てない、かつ④のトランザクション内で既存の `already-initialized`／`admin-exists`／`pending-exists`（再発行以外）を返す。③では既存の `database-present`。Web経路のAPIは通常ホストに登録しない（通常起動後は404）。

## 4. 脅威モデル

前提：初期化待ちホストは**公開インターネットに露出している**（リバースプロキシ経由で公開Originに出ている）。攻撃者の目標は「正規の運用者より先に初期管理者を作る」こと。守る資産は、初期管理者の座（以後の全権限）と、作られるDB・鍵。

| 脅威 | 対策【判断】 |
|---|---|
| 第三者が先に管理者を作る | 初期化待ちホストの**全ての作成操作は検証済み限定セッションが必要**。セッションはコード一致でだけ発行し、同時に1つだけ。コードは起動ログにだけ出る（HTTP応答・画面には出さない） |
| コードの総当たり | 4.1 のエントロピー（80bit）＋IP別・全体の失敗回数制限。全体の上限で必ずコードを失効させる |
| ログ経由の漏えい | 4.2。コードは短寿命・一回限り・使用後は無意味。使用・失効をログへ固定語で残し、運用者が「自分の入力ではない使用」に気付ける |
| 正規の運用者の締め出し（DoS） | 失敗上限でコードを失効させても、再発行（4.1）と再起動で新しいコードを得られる。CLI経路は常に残る（5章） |
| 同時リクエストの競合 | 4.4。状態遷移は1つのゲートで直列化し、コードの消費・セッション発行・作成開始を条件付きで1回だけにする |
| 偽装IP・プロキシ | 4.5。信頼プロキシ1段だけの `X-Forwarded-For`。IP別制限は補助で、全体制限を正とする |
| CSRF・他サイトからの操作 | 4.6。Origin完全一致・JSON限定・SameSite=Strict・セッション束縛のCSRFトークン |
| 平文HTTP・Host偽装 | HTTPSかつHostが `SEM_AUTH_ORIGIN` と一致する要求だけを扱う（`MaintenanceAdmin` と同じ）。直接の `http://…:8080` はヘルス確認以外 404 |
| 初期化済み配置での悪用 | 3.1・3.4。初期化済みならホストが立たず、ルートも無い |
| 情報の露出（未初期化であること） | 画面・APIは段階語だけを出す。パス・理由の詳細・残り試行回数・コードの有無の区別は出さない。【推測】「未初期化のSEMがある」こと自体は隠せない（QSETUP4） |

### 4.1 コード

- 【判断】形式：Crockford Base32（`0-9A-Z` から `I L O U` を除く32字）で16字＝**80bit**、表示は `XXXX-XXXX-XXXX-XXXX`。入力は大文字小文字・ハイフン・空白を無視し、`O→0`・`I/L→1` へ正規化する（読み違いを減らす）。乱数は `RandomNumberGenerator`。
- 【判断】**起動ごとに再生成**（プロセスの外へ保存しない）。プロセス内の世代番号 `generation` を持つ。
- 【判断】**有効期限30分**（ログを見てブラウザーで入力するまでの時間）。期限後は自動では出し直さず、画面の「新しいコードを発行」（未認証で押せる）か再起動で次の世代を出す。発行は全体で1分に1回・1プロセスで20回まで（ログの溢れを防ぐ。超えたら再起動が必要）。
- 【判断】**一回限り**：一致した時点で失効し、セッションを発行する。セッションが有効な間は新しいコードを発行しない（画面は「別のブラウザーで初期設定中です」だけを出す）。セッションの期限切れ・明示の終了の後だけ再発行できる。
- 【判断】**試行回数制限**：失敗はIP別に15分で5回まで（超えると429）、全体で1世代あたり50回まで（超えるとその世代を失効し、ログへ `SEM_SETUP_CODE_INVALIDATED reason=attempts`）。80bitに対し全体50回なので、推測で当たる確率は無視できる（約 4×10⁻²³）。
- 【判断】比較：保持するのは正規化したコードの SHA-256 だけ（平文はログへ書いた直後にメモリから消す）。入力も同じ正規化→SHA-256 にして `CryptographicOperations.FixedTimeEquals` で比べる。長さ・形式の誤りも同じ経路・同じ応答（400 `invalid-code`）にし、誤り・期限切れ・使用済み・失効を区別しない。

### 4.2 ログへ出す文言とログの扱い

起動ログ（標準エラー。`docker logs` に出る）へ出す行は固定語だけ【判断】：

| 行 | 出す時点 |
|---|---|
| `SEM_SETUP_WAITING stage=storage｜admin` | 初期化待ちホストの開始（コードなし） |
| `SEM_SETUP_CODE code=XXXX-XXXX-XXXX-XXXX generation=<n> expiresInMinutes=30` | コードの発行。**コードを含む唯一の行** |
| `SEM_SETUP_CODE_ACCEPTED generation=<n>` | コード一致・セッション発行 |
| `SEM_SETUP_CODE_INVALIDATED generation=<n> reason=expired｜attempts｜session-ended` | 失効 |
| `SEM_SETUP_STORAGE result=initialized migrations=<件数> snapshot=<ID>` ／ `result=failed stage=<段階> rollback=complete｜incomplete` | ③の結果 |
| `SEM_SETUP_MAIL result=<結果コード>` ／ `SEM_SETUP_MAIL_VERIFIED` | ③'の送信結果と受信確認（ホスト・アドレス・トークンは出さない） |
| `SEM_SETUP_ADMIN result=pending mail=sent｜failed` | ④の結果（メール・表示名・利用者IDは出さない） |
| `SEM_SETUP_DONE` | ⑤通常起動へ移る |

- 出さないもの：IPアドレス、メールアドレス、表示名、セッションID、確認トークン、パス、例外本文、入力された誤りコード。
- 【判断】**`docker logs` を読める者＝コンテナを操作できる者**（dockerグループはホストのroot相当）。これは現行の「アプリ停止＋volumeを操作できる運用者」（[PRIVILEGED-SETUP](PRIVILEGED-SETUP.ja.md)「仮判断」）と同じ信頼境界とみなす。
- 【判断】**ログ集約への漏えい**：ログが外部の集約サービス・共有ダッシュボードへ転送される配置では、それを読める者もコードを使えてしまう。対策は (1) 30分・一回限り・使用後は無意味、(2) 使用が `SEM_SETUP_CODE_ACCEPTED` で残る、(3) 運用者が自分で入力したのに「別のブラウザーで初期設定中」と出たら、**コンテナを停止し、volumeの中身を捨てて最初からやり直す**（新規インストールなので失うデータは無い）手順を配置文書に書く。転送の有無は配置側で確認する（実機確認項目）。既存の `--link-to-terminal` が「ログに残る実行では使わない」としているのと違い、本経路は**ログに出ることを前提にした上で短寿命・一回限りで受ける**設計である点を明記する。
- 【判断】ログを読めない配置（ログを捨てる設定）では、Web経路は使えず CLI を使う。

### 4.3 検証済み限定セッション

- 【判断】Cookie `__Host-SEM-FirstSetup`（Secure・HttpOnly・SameSite=Strict・Path=/・非永続）。値は256bitの乱数で、サーバーはSHA-256だけをメモリに持つ。**Data Protection の鍵はまだ無い**ので、Cookieの保護・Antiforgeryには**プロセス内の一時鍵**（`EphemeralDataProtectionProvider`。ディスクへ書かない）を使う。プロセスが落ちればセッションも消える（3.4）。
- 【判断】期限：無操作15分・発行から60分の早い方。延長は無操作の期限だけ。期限切れで②→①へ戻り、コードの再発行が可能になる。
- 【判断】セッションは同時に1つ。2つ目のコード一致は起こらない（コードは一回限り）。
- 【判断】このセッションは初期化待ちホストの中だけで有効で、通常ホストの認証（`__Host-SEM-Auth`・`__Host-SEM-Setup`）とは別物。通常起動へ移ると無効になる。

### 4.4 同時リクエスト

- 【判断】状態（①〜⑥）・コード・セッション・失敗回数は1つのロックで守り、遷移は「期待する状態なら次へ」の比較で1回だけ行う。コード検証の成功は最初の1件だけで、同時に正しいコードを送っても2件目は `invalid-code`。
- 【判断】③④の開始は `operationId` 付きで、実行中に来た同じ `operationId` は同じ結果を返し、別の `operationId` は409 `busy`。二重クリック・再送で2回作らない。
- 【事実】③④の最終的な一回限りは既存の仕組みが保証する：初期化の `database-present`（DBの上書きなし）と、特権アカウント作成の BEGIN IMMEDIATE＋存在確認（[PRIVILEGED-SETUP](PRIVILEGED-SETUP.ja.md)「一回限りの保証」）。CLIとの同時実行は lease で排他される。

### 4.5 リバースプロキシ配下のIP

- 【判断】`SEM_AUTH_TRUSTED_PROXIES` があるときだけ、そのIP・CIDR範囲から来た要求の `X-Forwarded-For`・`X-Forwarded-Proto` を1段だけ信頼する（`ForwardLimit=1`。製品と `MaintenanceAdmin` が共通の `TrustedProxyList.Apply` を使う）。それ以外は接続元IP。
- 【判断】信頼プロキシ未設定でプロキシ配下にある場合、全要求が同じIPに見え、IP別制限が全体制限と同じになる（正規の運用者も巻き込まれる）。これは安全側の失敗とし、配置文書で `SEM_AUTH_TRUSTED_PROXIES` の設定を求める。**IP別制限は補助で、総当たりへの守りは全体制限とエントロピーで成り立たせる**。
- 【判断】IPはメモリ上の流量計算にだけ使い、ログ・応答へ出さない。

### 4.6 CSRF・Origin

- 【判断】全てのPOSTは `MaintenanceAdmin` と同じ順の境界検査：本文上限（1KiB）・`Content-Type: application/json`・圧縮拒否→**Origin完全一致**（`SEM_AUTH_ORIGIN`。不一致は403）→流量→（セッション必須の操作は）`X-CSRF-TOKEN`＋Antiforgery（一時鍵）→厳格JSON（未知・重複項目拒否）。
- 【判断】コード入力（セッション前）はCSRFトークンを持てないため、Origin完全一致・JSON限定（他サイトのフォーム送信を不可能にする）・SameSite=Strict で守る。コード入力を他サイトから強制されても、攻撃者はコードを知らないので得るものは無い。
- 【判断】画面のCSPは `default-src 'none'; script-src 'self'; connect-src 'self'; style-src 'unsafe-inline'; img-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'`（保留画面と同じ）、`Referrer-Policy: no-referrer`、`Cache-Control: no-store`。

## 5. 秘密値の扱い

- 【判断】コード：メモリのみ（ハッシュだけ保持）。出すのは起動ログの1行だけ。API応答・画面・監査・Notion・PR・台帳・検査の出力には出さない。検査では合成のコードを使い、ログ・応答に**出ないこと**を検査で固定する（ログの1行を除く）。
- 【判断】セッションID・CSRFトークン：メモリのみ（ハッシュ）。Cookie・ヘッダー以外へ出さない。
- 【判断】Webで受け取る入力は**特権アカウントのメールアドレス・表示名**（`setup-privileged` の `--email`・`--display-name` と同じ検証：`JoinService.ValidEmail`、表示名1〜60字・制御文字なし）と、**メール送信設定と確認メールの送り先**（③'。[FIRST-SETUP-MAIL-FIRST-DESIGN](FIRST-SETUP-MAIL-FIRST-DESIGN.ja.md) 4章。保持はメモリだけ・パスワードは製品の鍵で保護）。DB・鍵のパス、公開Originは受け取らない。メールアドレスはログ・応答に出さない（応答は固定語だけで、値を返さない）。
- 【判断】④の応答はトークンを返さない（確認トークンはメールの中だけ）。③'の確認トークンはリンク `<公開Origin>/#mail-verify=<token>` で届き、画面はURLから消してからメモリに持つ。
- 【事実】パスキーは既存の `IPasskeyEnrollment`（標準Identity・UV必須）で登録する。本設計で緩めない。

### 5.1 メールの確認の順番（[FIRST-SETUP-MAIL-FIRST-DESIGN](FIRST-SETUP-MAIL-FIRST-DESIGN.ja.md) 4章で変更。実装済み）

- 【判断】メールが届くことを確かめてから管理者を作る。③'でメール設定を入力して確認メールを送り、同じブラウザーでリンクを開いて受信を確認する。未確認の④は409 `mail-required`。
- 【判断】③'を飛ばせる配置は無い（T31 段1で環境変数 `SEM_MAIL_*` を読まなくなったため、常に③を通る）。以前は `SEM_MAIL_*` があり DB に有効設定が無い配置だけ飛ばせた。④は確認メールを送る（`mail=sent`）。**特権アカウントのメールの所有確認**は確認リンクで行われる。
- 【判断】メールなしでブラウザーへトークンを渡す経路（`mail=browser`・`handoff`）は削除した。Web経路にはSMTPが要る。画面で設定できない場合は CLI を使う（`SEM_MAIL_*`、または `setup-privileged --link-to-terminal` の後のメール送信設定。パスキー登録の前にメールの到達確認が必須なので、CLI でもSMTPは要る）。
- 【判断】どちらの場合も「メール確認＋パスキー登録」を経て初めて `Initialized=1` になる。

## 6. 既存CLIとの関係

- 【判断】**CLIは残す**（`init-storage`・`setup-privileged`・`--link-to-terminal`・`--reissue`・緊急復旧）。実機での復旧手段であり、ログを読めない配置・Web経路を無効にした配置の唯一の経路。
- 【判断】排他は既存の lease（`sem.runtime.lock`）だけで行う：初期化待ちホストは待機中ずっと lease を持つため、待機中のCLIは `busy`／`storage-not-ready` で拒否される。CLIを使うときは、従来どおりアプリ（初期化待ちホスト）を止めてから実行する。CLIが先に動いていれば、初期化待ちホストは起動判定で `busy`→従来どおり拒否。
- 【判断】③の lease を手放す一瞬にCLIが割り込んだ場合も、両者が同じ `ProductStorageInitializer` を使うため二重作成は起きない（3.3）。
- 【判断】Web経路の無効化：配置で `SEM_SETUP_WEB=disabled`（秘密でない設定値）を与えると、未初期化でも初期化待ちホストを立てず従来どおり拒否する（QSETUP1）。
- 【判断】CLIの出力・拒否語は変えない。[INIT-STORAGE-DEPLOY](INIT-STORAGE-DEPLOY.ja.md) に「Webで初期化する手順」を並べて追記し、CLIの手順は「Webを使わない場合・復旧」として残す。

## 7. 画面（UIの方針）

- 【事実】採用mock（`wwwroot` の171資産、`mock-manifest.json`）に初回設定の画面は無い。メンテナンス画面も `MaintenanceHost.Page`（C#の固定文）と `ProductUI/migration-view.*` で作り、mockを変えていない（[MIGRATION-WEB-CONNECTION](../runtime/MIGRATION-WEB-CONNECTION.ja.md) 1章）。
- 【判断】CLAUDE.md 規則1に従い、**`wwwroot/` と `mock-manifest.json` は変更しない**。初期化待ちホスト専用の `ProductUI/first-setup.html`・`first-setup-view.js` を置き、**初期化待ちホストだけが配る**（通常ホスト・demoでは404）。見た目は保留画面と同じ最小の文書（固定のインラインstyle、ライト／ダーク）。mockの既存画面の要素・文言は一切使い回さない（存在しない機能の追加にあたるため、文言は本書の案を実装PRで承認を得る）。
- 【判断】通常起動へ移った後は、確認メールのリンク（`#/account/setup`。`setup-view.js`）から既存の画面だけを使う。

画面の最小構成と文言案（`data-state` で区別し、未完了を成功表示にしない）：

| 段階（`data-state`） | 表示 |
|---|---|
| `code`（①） | 見出し「SEM の初期設定」。本文「このサーバーはまだ初期設定されていません。サーバーの起動ログ（`docker logs`）に表示された初期設定コードを入力してください。」入力欄「初期設定コード」（`autocomplete=one-time-code`）。ボタン「確認する」。補足「コードは30分で無効になります。無効になった場合は『新しいコードを発行』を押し、起動ログの新しいコードを使ってください。」ボタン「新しいコードを発行」 |
| `busy-elsewhere`（②を他が保持） | 「別のブラウザーで初期設定が進行中です。心当たりがない場合は、サーバーを停止して管理者に連絡してください。」 |
| `storage`（②段階A） | 「コードを確認しました。データベースと暗号鍵を作成します。」説明「作成先はサーバーの設定で決まっています。この画面では変更できません。」ボタン「作成する」 |
| `mail`（③'入力） | SMTPの項目と確認メールの送り先。ボタン「保存して確認メールを送る」。失敗は結果コードの日本語と次の操作 |
| `mail-sent-verify`（③'確認待ち） | 「<宛先>に確認メールを送りました。届いたメールのリンクをこのブラウザーで開いてください（30分以内）。」ボタン「確認メールを再送」「入力をやり直す」 |
| `mail-confirm`（リンクを開いたタブ） | ボタン「受信を確認して設定する」 |
| `admin`（③'の確認後。③'を飛ばす配置は②の直後） | 「最初の管理者を登録します。」入力「メールアドレス」（③'の送り先が初期値）「表示名」。ボタン「登録を始める」「メール設定をやり直す」 |
| `applying`（③④） | 「作成しています。画面を閉じずにお待ちください。」 |
| `mail-sent`（④・メールあり） | 「確認メールを送りました。届いたメールのリンクを開き、最初のパスキーを登録してください。」 |
| `handoff`（通常起動を待つ） | 「サーバーを通常の状態で起動し直しています…」 |
| `failed`（③の確定前失敗） | 「作成に失敗しました（段階：<固定語>）。作りかけのものは取り消しました。もう一度試せます（残り<n>回）。」 |
| `stopped`（⑥） | 「作成を完了できませんでした。サーバーの運用者がログの `SEM_SETUP_STORAGE` の行を確認してください。」 |
| `invalid` | 入力誤り：「コードが正しくないか、有効期限が切れています。」／流量：「試行回数が多すぎます。しばらくしてからやり直してください。」 |

- 【判断】画面は起動ログの内容（コード）を表示しない。エラーは固定語→日本語の写像で、サーバーの本文は表示しない。

## 8. HTTPの面（初期化待ちホスト）

| 経路 | 内容 |
|---|---|
| `GET /`・その他の画面GET | `first-setup.html`（503・`Retry-After`・no-store。CSPは4.6） |
| `GET /assets/first-setup-view.js` | 画面のscript |
| `GET /api/first-setup/state` | `{stage, retryLeft?}`。`stage`＝`code`／`busy-elsewhere`／`storage`／`mail`／`mail-sent-verify`／`admin`／`applying`／`mail-sent`／`failed`／`stopped`。セッション前は `code`／`busy-elsewhere` だけ |
| `GET /api/first-setup/csrf` | セッション必須。`{token}` |
| `POST /api/first-setup/code` | `{code}`。成功204＋Cookie、失敗400 `invalid-code`、429 `rate-limited` |
| `POST /api/first-setup/code/renew` | `{}`。常に202（発行したか・抑止したかを区別しない） |
| `POST /api/first-setup/storage` | セッション必須。`{operationId}`。段階Aだけ |
| `POST /api/first-setup/mail`・`/mail/verify` | セッション必須。③'の保存・送信と受信確認（[FIRST-SETUP-MAIL-FIRST-DESIGN](FIRST-SETUP-MAIL-FIRST-DESIGN.ja.md) 4.2） |
| `POST /api/first-setup/admin` | セッション必須。`{operationId, email, displayName, serviceName}`（`serviceName` は[サービス名](../ui/SERVICE-NAME-CONNECTION.ja.md)。外れたら400 `invalid-input`＋`field`）。成功は `{stage:"mail-sent", mail:"sent"}`、③'未確認は409 `mail-required` |
| `GET /health/live`・`/api/version` | 既存どおり |
| `GET /health/ready` | 503 `{"status":"setup-pending｜setup-applying｜setup-failed"}` |
| その他の `/api/**`・他メソッド | 503 `{"reason":"maintenance"}` |

- 【判断】`/api/first-setup/*` は**通常ホスト・メンテナンスホストには登録しない**。初期化済みの配置では到達不能（404）であることを検査で固定する。

## 9. 実装の分割案（1接続＝1PR目安）

| PR | 範囲 | 合成で検証すること | migration | 計画／実装 |
|---|---|---|---|---|
| ⓪ 本書 | 設計のみ | リンク・静的検査 | なし | — |
| ① 起動判定と最小ホスト | 3.1 の判定（段階A／B／再開／初期化済み、`SEM_SETUP_UNAVAILABLE`）、初期化待ちホストの骨組み（lease保持・汎用画面・`/health/ready`＝`setup-pending`・他は503）、`SEM_SETUP_WEB=disabled`。**作成操作なし** | `Sem.Hosting.Checks`：各配置状態での分岐、初期化済みで立たない、待機中のCLIが `busy`、拒否語にパスなし、demoで何もしない | なし | Opus／Sonnet |
| ② コードと限定セッション | 4.1〜4.6（生成・正規化・ハッシュ比較・期限・再発行・試行制限・一時鍵のCookie・CSRF・Origin・信頼プロキシ）、`/api/first-setup/{state,csrf,code,code/renew}`、ログの固定語 | 新規 `tests/Sem.FirstSetup.Checks`：一回限り、同時に正しいコード8件で成功1件、IP別・全体の上限と失効、期限（偽の時計）、Origin不一致403、CSRFなし400、`X-Forwarded-For` は信頼プロキシからだけ、応答・ログ（コード行以外）にコード・IPが無い | なし | Opus／Sonnet |
| ③ DB・鍵の作成 | 3.3（lease の受け渡し、`ProductStorageInitializer` の呼出し、結果の写像、再試行2回、⑥停止状態） | 一時ディレクトリの合成配置で：成功→段階Bへ、確定前の失敗注入（既存の `StorageInitHooks`）で巻き戻し→再試行、巻き戻し不完全・Partialで停止、割り込んだCLIとの排他、二重送信で1回 | なし | Opus／Sonnet |
| ④ 初期管理者と通常起動への移行 | 3.4・5章（`PrivilegedSetupOperator` の再利用、`psw:` 接頭辞と `confirm` での扱い、メールあり／なし、再発行、⑤の同じプロセスでの通常起動） | `Sem.FirstSetup.Checks`＋`Sem.PrivilegedSetup.Checks` の拡張：メールあり＝確認メール（記録用送信器）、メールなし＝トークンを1回だけ返す、`psw:` だけ残る待機中の再開、`pstg:` 有効なら通常起動、初期化済みで二重拒否、通常起動後に `/api/first-setup/*` が404 | なし（`EmailTickets` の接頭辞だけ）【推測】 | Opus／Sonnet |
| ⑤ 画面 | `ProductUI/first-setup.html`・`first-setup-view.js`、既存 `#/account/setup` への引き渡し | 集中ブラウザー検査 `scripts/first-setup-browser.cjs`（`SEM_FOCUSED_FIRST_SETUP`）：空配置→コード（合成ホストがログ行を検査へ渡す）→作成→管理者→〔メール送信設定〕→パスキー（仮想認証器）→ログイン、誤りコード・期限切れ・別ブラウザー、4幅×ライト／ダーク、DOM・URL・console にコードなし、`mock-checks.py` が不変 | なし | Sonnet |
| ⑥ sem-cd と配置文書 | `updater.py` が `setup-pending`／`setup-applying` を失敗にしない（`migration-held` と同じく人の判断を待つ）、`setup-failed` は失敗、[INIT-STORAGE-DEPLOY](INIT-STORAGE-DEPLOY.ja.md) にWeb手順・ログ集約の注意・攻撃を疑うときのやり直し手順 | `scripts/cd/updater_checks.py` の拡張 | なし | Sonnet |

- 【実装（PR⑥）】`updater.py` は `setup-pending`／`setup-applying`＝`phase=setup-pending`（`blocked=true`・止めない・戻さない・自動では解かない）、`setup-failed`＝`failed-after-start`。手順は [INIT-STORAGE-DEPLOY](INIT-STORAGE-DEPLOY.ja.md)「Web経路」・[DAILY-BACKUP-DEPLOY](../runtime/DAILY-BACKUP-DEPLOY.ja.md) 7.4。実機は未実施。
- 【判断】各PRは前のPRがマージされてから着手する。①②の時点では作成操作が無いため、途中の状態で配置されても管理者を作られることは無い。
- 【判断】③④は `Sem.Hosting`（作成）と `Sem.Web`（HTTP）にまたがるが、**HTTP境界から運用者の処理を呼ぶ口は初期化待ちホストの中だけ**に置き、通常ホストの `Sem.Authentication` からは参照できない構造（[PRIVILEGED-SETUP](PRIVILEGED-SETUP.ja.md)「公開API」の分離）を保つ。

### 9.1 合成データだけでの検証

- 一時ディレクトリの合成配置（DB・鍵・保全先）、合成メール（`example.invalid`）、loopback、偽の時計（`TimeProvider`）、記録用の送信器・偽SMTP、仮想認証器（CDP）。実volume・実DB・実鍵・実メールは使わない。
- コードは検査ホストが標準エラーの `SEM_SETUP_CODE` 行から読む（製品と同じ経路）。検査の出力にはコードを出さない（照合の成否だけ）。
- 全検査で「ログ（コード行を除く）・応答・DOM・URL・console・DBファイルのバイト列に、コード・セッションID・トークン・メールアドレス・パスが無い」ことを固定する。

### 9.2 人の実機検証（ダッシュボードの verifications に載せる想定）

| 項目 | 確認すること |
|---|---|
| 実コンテナの起動ログ | 空のvolumeで起動し、`docker logs` に `SEM_SETUP_WAITING` と `SEM_SETUP_CODE` が出る。コード以外の秘密・パスが出ない |
| ログ集約の確認 | 配置のログが外部へ転送されるか、誰が読めるか（4.2）。転送される場合の扱いを決める |
| リバースプロキシ | 公開Origin経由でだけ画面が出る、`SEM_AUTH_TRUSTED_PROXIES` 設定時にIP別制限が利用者ごとに効く、直接の8080では画面が出ない |
| 一連の流れ（実機） | コード入力→DB・鍵の作成→管理者登録→（メール設定）→実メールの到達→実端末のパスキー（生体認証・UV）→ログイン |
| 再起動・中断 | ②で再起動すると新しいコードになる、③後の再起動で段階Bになる |
| sem-cd | 初期化待ちの間に更新が失敗扱い・巻き戻しにならない、完了後に `observed_running=true` |
| 初期化済み配置 | 既存のsem-dev等で初期化待ちホストが立たず、`/api/first-setup/*` が404 |

結果は台帳へ「実機・人の受入」として記録し、合成検査の結果と混ぜない。

## 10. 未決事項（実装前に利用者へ確認）

| 番号 | 質問 | 既定案 |
|---|---|---|
| QSETUP1 | 未初期化の実認証配置で、Web初期設定を自動で有効にするか | 自動で有効（追加の設定なし）。`SEM_SETUP_WEB=disabled` で無効化でき、その場合は従来どおり起動拒否＋CLI |
| QSETUP2 | コードの形式・期限・試行制限 | Base32 16字（80bit）・30分・IP別15分5回・全体1世代50回・再発行は1分1回／1プロセス20回 |
| QSETUP3 | コードをログ以外（例：`/data` 内の0600ファイル）にも出すか | 出さない（ログだけ。決定A） |
| QSETUP4 | 未初期化のとき `/` に初期設定画面を出すか、汎用メンテナンス画面を出して別の経路（例 `/setup`）に置くか | `/` に出す（隠しても総当たりへの守りにならず、運用者の手間が増えるため） |
| QSETUP5 | DBはあるが管理者がいない配置（段階B：CLIで `init-storage` だけ済ませた、③の後に落ちた）もWebで扱うか | 扱う（3.1・3.4） |
| QSETUP6 | メール送信設定がある配置でも、確認メールでなくブラウザー内のトークンで進めるか | 確認メールで進める（メールの所有確認を省かない）。メールなしの配置だけブラウザー内（その後のメール設定で到達確認） |
| QSETUP7 | DB・鍵の作成に失敗したとき、Webからの再試行を何回まで許すか | 2回（QMIG8 と同じ）。以降はCLI・手動確認 |
| QSETUP8 | sem-cd が初期化待ち（`setup-pending`）をどう扱うか | `migration-held` と同じく失敗にせず、巻き戻さない。`setup-failed` は失敗 |
| QSETUP9 | 自分の入力でない `SEM_SETUP_CODE_ACCEPTED` に気付いたときの手順を「volumeを捨ててやり直す」とするか | そうする（新規インストールで失うデータが無いため）。配置文書に明記 |
| QSETUP10 | 初期化待ちホストに存続時間の上限（例：24時間で終了）を設けるか | 設けない（コードは30分で失効し、再発行は上限つき。終了させると再起動の繰り返しになるため） |
| QSETUP11 | 限定セッションの期限 | 無操作15分・発行から60分 |
