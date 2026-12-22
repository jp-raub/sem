# ホスト運用者限定の特権初期設定（WP05 PR③a：運用者コマンド＋発行済みトークンを消費するだけの公開API）

要件の正本はNotionの要件・整合性・テスト観点。ここには実装の契約・暫定値・未実装範囲・仮判断だけを置く。旧実装（保全版 `812b2784…`）は公開HTTPで `BootstrapSecret` を受けて初期管理者を作る方式だったが、**公開の認証迂回経路になるため採用しない**（設計の参考にとどめ、コードは戻していない）。

## このPRの範囲

- 含む：
  - **運用者コマンド** `--host-operator setup-privileged …`（`Sem.Hosting`）：特権アカウント（`Bootstrap=1`）の作成と確認トークンの発行・確認メールの送信。**HTTPの経路ではない。**
  - **公開API** `/api/setup/{status,confirm,passkey-options,complete}`（`Sem.Authentication`）：運用者が発行した確認トークンを**消費するだけ**。作成・発行の経路ではない。
  - 合成検査 `tests/Sem.PrivilegedSetup.Checks`。
- 含まない（後続PR）：
  - **PR③b** 緊急復旧（`HostEmergency`／`HostPrepared`）。実装済み：[PASSKEY-RECOVERY.ja.md](PASSKEY-RECOVERY.ja.md) の末尾の節。
  - **PR④** 画面（`#/account/setup` の確認ボタン・キー登録）とProductUI。`wwwroot/` は変更しない。
- 新しいmigrationは作らない。`Sem.Storage` のモデル・DbContextも変更していない。既存の `SiteStates`・`EmailTickets`・`AspNetUsers`・`AspNetUserPasskeys` だけを使う。
- 変更した既存コード：`src/Sem.Web/Program.cs`（`--host-operator` の分岐1つだけ）、`src/Sem.Hosting/ProductStorage.cs`（保全スナップショットIDを返す `SnapshotId` を追加）、`src/Sem.Authentication/JoinService.cs`（`ValidEmail` を `public`）、`AuthenticationPipeline.cs`（公開APIの登録）。

## 運用者の手順

1. **アプリを停止する。** `ProductStorage.OpenAsync` は起動中のアプリが持つ `StorageLease` が取れないと失敗するため、アプリを動かしたままでは実行できない（`reason=storage-not-ready`）。
2. 本番と同じ環境変数（`SEM_APPLICATION_MODE=authenticated`・DB・鍵・保全先・公開Origin・メール送信設定）を設定して実行する。

   ```
   dotnet Sem.Web.dll --host-operator setup-privileged --email <メール> --display-name <表示名> --confirm
   ```

   - コマンドは**検証済み保全スナップショット**（`verified.json` を含む）を作ってから変更する。出力には**スナップショットのID（ディレクトリ名だけ。パスではない）**と利用者IDだけを出す。
   - Webホストへは決して進まず、終了コードで終わる。
3. 指定したアドレスへ確認メールが届く。リンクは `<設定済みOrigin>/#/account/setup?token=…`（要求のHostは使わない）。**リンクの有効期間は1時間**。
4. アプリを起動し、受信者がリンクを開く→（PR④の画面で）確認ボタン→最初のパスキーを登録する。完了すると全体管理者になる。**ログインCookieは発行されない**ため、新しいキーで通常どおりログインする。

### メール送信設定がまだ無い配置（`--link-to-terminal`。MAIL-SETTINGS-WEB-DESIGN 10章⑤・QMAIL1 案A）

確認メールを送れない配置（DBの有効設定が無い。環境変数 `SEM_MAIL_*` は読まれない）では、通常の実行は `mail-not-configured` で拒否される。このときだけ、確認リンクを**運用者の端末へ1回だけ表示**して始められる。

```
dotnet Sem.Web.dll --host-operator setup-privileged --email <メール> --display-name <表示名> --confirm --link-to-terminal
```

- **標準出力が対話端末（TTY）のときだけ**表示する。パイプ・ファイルへのリダイレクト・ログ収集など、標準出力がリダイレクトされていれば、リンクを作らず表示もせず従来どおり `reason=mail-not-configured` で拒否する（何も作らない・保全も作らない）。
- コンテナでは、**ログに残らない実行方法に限る**：`docker run --rm -it --log-driver none …`（`-it` で端末を割り当て、`--log-driver none` でコンテナログに残さない）。`docker exec -it` は exec の出力をコンテナログへ記録しないが、アプリは停止している必要があるため、通常は `docker run --rm -it --log-driver none` で同じvolume・環境変数を付けて実行する。`-t` を付けた実行の出力を外部のログ収集が拾うかどうかはコマンドからは判定できないため、運用者が確認する（`-t` なしの `docker run`・CIのジョブ・`kubectl logs` に残る実行では使わない）。
- 出力（標準出力だけ。標準エラーは空）：`SEM_HOST_OPERATOR_OK command=setup-privileged result=created｜reissued mail=terminal userId=… snapshot=… expiresInMinutes=15`、リンク（`<設定済みOrigin>/#/account/setup?mode=terminal&token=…`）、案内の3行。メールは送らない。リンクを画面共有・チャット・ログへ貼り付けない。
- **リンクは15分・1回限り**（ハッシュだけを保存し、再表示はできない）。確認後の限定セッションは45分、初期設定全体は1時間。
- アプリを起動してリンクを開き、「初期設定を始める」→**メール送信設定**（SMTPの候補保存→初期設定中のアドレスへテスト送信→届いたメールのリンクを同じブラウザーで開いて確認→有効にする）→最初のパスキー登録、の順に進む。メール送信設定が有効になるまで、最初のパスキーは登録できない（`passkey-options`・`complete` は409）。
- 2回目の表示は、表示済みのリンク・確認後の限定セッションが有効な間は `reason=terminal-link-active` で拒否する。期限が切れたら `--reissue --link-to-terminal` で新しいリンクを1回表示できる（古いリンクは無効）。メール送信設定が既にある（DB・環境変数）なら `reason=mail-configured` で拒否し、通常の確認メールで進める。

### 結果コード（標準出力・標準エラーとも固定語だけ）

| 終了コード | 出力 | 意味 |
|---|---|---|
| 0 | `SEM_HOST_OPERATOR_OK command=… result=created｜reissued mail=sent userId=… snapshot=…` | 作成（または再発行）し、確認メールを送信器が受理した |
| 2 | `SEM_HOST_OPERATOR_PARTIAL … mail=failed … next=reissue` | **作成済みだが確認メールの送信に失敗**（成功と扱わない）。`--reissue` で再発行して届け直す |
| 1 | `SEM_HOST_OPERATOR_REJECTED reason=<コード>` | 拒否。何も作らない |
| 1 | `SEM_HOST_OPERATOR_FAILED stage=transaction｜unexpected …` | 失敗。トランザクションは全体を巻き戻している（`unexpected` は例外の型名だけを添える） |

出力・例外・ログに**メール・トークン・DB／鍵／保全のパス・SMTPの例外本文を出さない**（検査で固定）。

### 拒否コード（`reason=`）

| コード | 条件 |
|---|---|
| `usage` | コマンド名・引数の誤り（未知・重複・値の欠落） |
| `configuration` | 配置値の不正・不整合（`ProductSettings.Load` が拒否） |
| `demo` | デモ配置（`ProductSettings.Load` が null）。デモでは動かない |
| `confirm-required` | `--confirm` が無い |
| `invalid-input` | メール形式不正（`JoinService.ValidEmail`）・表示名が空／61文字以上／制御文字 |
| `mail-not-configured` | メール送信設定（DBの有効設定・環境変数）が無い（確認メールを送れない配置では作らない）。`--link-to-terminal` で標準出力が端末でないときも同じ |
| `mail-configured` | `--link-to-terminal` だが、メール送信設定が既にある（端末表示の例外は無効） |
| `terminal-link-active` | `--link-to-terminal` の再表示だが、表示済みのリンク・確認後の限定セッションがまだ有効 |
| `storage-not-ready` | DBが無い・未適用migrationがある・鍵が無い・保全数上限・**アプリ起動中（lease）** など `ProductStorage.OpenAsync` が拒否 |
| `already-initialized` | `SiteStates.Initialized=1` |
| `admin-exists` | 全体管理者（`IsAdmin=1`）が既にいる |
| `pending-exists` | 特権アカウント（`Bootstrap=1`）が既にいる／初期設定が進行中（期限切れでも。`--reissue` を要求） |
| `no-pending` | `--reissue` を付けたが進行中の初期設定が無い |
| `email-in-use` | 既存の利用者と同じメール（アカウントを昇格させない） |
| `inconsistent-state` | `--reissue` だが `SiteStates` の待機状態・Bootstrap利用者の状態が整合しない（安全側で拒否） |

## 作成の内容（1つのBEGIN IMMEDIATEトランザクション）

1. 利用者を作る：`Bootstrap=1`・`IsAdmin=0`・`Enabled=0`・`EmailConfirmed=0`・`UserName`＝メール（小文字）・正規化列＝大文字。**鍵なし。**
2. `SiteStates`（`Id=1`）の `PendingAdminId`＝その利用者、`PendingUntil`＝今＋1時間。行が無ければ `Id=1`・`Name="SESSION ROOM"`（読み取り側の既定表示を変えない値）・`Initialized=0` で作る。
3. `EmailTickets` に `SHA-256("privileged-setup-email:"＋32バイト乱数base64url)`（大文字16進。**ハッシュだけ**）を追加（`Expires`＝`PendingUntil`）。

どれか1つでも失敗（制約・トリガー）すれば全体を巻き戻し、メールも送らない。**コミット後に**確認メールを直接送信する（送信workerなし）。送信の失敗はコミットを取り消さず、終了コード2で区別する。

## 一回限りの保証

- **進行中の再実行は拒否**（`pending-exists`）。置き換えるのは `--reissue` を明示したときだけ（下記）。**2人目の特権アカウントは作れない**（`Initialized`・`IsAdmin`／`Bootstrap` の存在確認＋IMMEDIATE。同時に4件実行しても成功は1件。複数ラウンドで検査）。
- `--reissue`：進行中の同じ利用者行を**更新**する（IDを保つ）。旧トークンを使用済みにし、新トークンを発行し、`PendingUntil` を更新し、**SecurityStampを更新して残る旧限定Cookieを失効**させる。メール・表示名の訂正もこの経路で行う（誤ったメールで進行中のまま詰まることを避ける）。他の利用者のメールへは変えられない。管理者・初期化済みなら拒否。
- 公開APIの `complete` は **1つのBEGIN IMMEDIATEトランザクション**で、①グラントの条件付き一回限り消費 ②既存Credential ID・既存の鍵との衝突の拒否 ③`UPDATE SiteStates SET Initialized=1, PendingAdminId=NULL, PendingUntil=0 WHERE Initialized=0 AND PendingAdminId=@u AND PendingUntil>@now` が**1行**であること ④他に管理者・特権アカウントがいないこと／`IsAdmin=1`・`Enabled=1`・`EmailConfirmed=1`・新stamp（`Bootstrap` は1のまま）の条件付きUPDATEが1行 ⑤最初のキーの保存。**1つでも0行・衝突なら全体を巻き戻す**（`Initialized` も元に戻る）。同時に完了しても成功は1件だけ。

## 公開API（`MapSemNativeAuthentication`内。実認証モードだけ・demoには存在しない）

| 操作 | 入力 | 内容 |
|---|---|---|
| `POST confirm` | `{token}`（4KiB） | 運用者が発行したトークンを**条件付きUPDATEで一回限り**消費（`Used=0`・期限内・ハッシュ一致）し、対象が「Bootstrap・未有効・未確認・鍵なし・待機中・他に管理者なし」であることを同じトランザクションで確認して、短期のグラント（`EmailTickets` の行）と限定Cookieを発行。**ボタン操作でだけ呼ぶ**。 |
| `GET status` | なし | 限定Cookie必須。表示名・段階・期限だけ（トークン・メール・ID・stampは返さない）。 |
| `POST passkey-options` | `{}` | `IPasskeyEnrollment`（標準Identity・UV必須・除外credentialなし）。challengeは一回限り・5分（メモリ上の `EnrollmentAttemptStore`。**DBへは保存しない**）。 |
| `POST complete` | `{credential}`（64KiB） | `IPasskeyEnrollment` で検証（UV・`UserEntity.Id` 一致）→上記の1トランザクション。**ログインCookieは発行しない**。 |

- 境界検査は共通の `JsonPostBoundary`（POST限定・クエリ禁止・Content-Type・圧縮拒否・本文上限・UTF-8/JSON厳格・余分/重複項目拒否・Origin完全一致・`X-CSRF-TOKEN`＋Antiforgery。`status` だけGET）。IP別のレート制限ポリシー `sem-setup`、特権アカウント別の上限は限定Cookie確認後に数える。
- `/api/setup/` に **`create`・`issue`・`start` などの作成・発行の操作は無い**（未知の操作は404）。運用者コマンドに対応するHTTPのルートも無い。`Sem.Authentication`（HTTP境界）は `Sem.Hosting`（運用者コマンド）を参照できないため、公開APIから運用者の処理を呼べない。
- 限定Cookie `__Host-SEM-Setup`（スキーム `SEM.Setup`）は別スキームで、Strict・Secure・HttpOnly・非永続・延長なし。claim＝userId・nonce・stamp。既定スキーム（Application）ではないため、業務API・`/api/auth/session`・パスキー追加・メール変更・招待登録・復旧には入れない。**通常セッション・登録用Cookie・復旧用Cookieを持つ要求は使えない（403。トークンは消費しない）。**
- `confirm` の失敗（誤り・期限切れ・使用済み・他用途のトークン（招待登録・復旧・パスキー追加・メール変更・グラント）の流用・状態の不一致）は**状態コードも本文も同一の固定文**（400）。トークンは用途接頭辞付きSHA-256で他フローと取り違えない。

### 完了前の利用不可

`Enabled=0`・`EmailConfirmed=0` のため、確認前・確認後（complete前）のどちらでも、通常ログイン（`CanSignIn`）・通常API（`AuthenticationSession.ValidAsync`）・パスキー追加・メール変更・招待登録・管理者の復旧には入れない（偽造した通常セッションでも401）。招待登録の `start` は「登録途中」判定が `Bootstrap=0` を要求するため特権アカウントを再利用せず、管理者の復旧は対象から `Bootstrap=1` を除く（PR①）。**確認前後の通常ログイン・通常API・パスキー追加・メール変更・招待登録（status）・管理者の復旧が入れないこと、管理者の復旧が特権アカウントを対象にできないことは検査で固定している。**

## 暫定値（正本で未確定。`PrivilegedSetupOptions` に集約。他フローと共有しない）

| 項目 | 暫定値 |
|---|---|
| 確認リンクの有効期間（`PendingUntil` も同値） | 1時間 |
| グラント（確認後の最初のキー登録の猶予） | **確認から10分と、確認リンクの全体期限の早い方**。延長しない |
| 端末表示のリンク（`--link-to-terminal`） | 15分（`PendingUntil` は表示から1時間） |
| 端末表示から確認した限定セッション（メール送信設定と最初のキー登録） | **確認から45分と、全体期限の早い方** |
| 公開APIのIP別／特権アカウント別の操作回数 | 1分30回／1分20回（`sem-setup`） |
| 確認の失敗の永続回数制限 | なし（IP別のレート制限だけ。256bit乱数の総当たりは現実的でない） |

## 検査

`dotnet run --project tests/Sem.PrivilegedSetup.Checks -c Release`。合成データ（`example.invalid`）・一時ディレクトリの合成DB／鍵・loopback・偽の時計（`TimeProvider`）だけ。運用者コマンドは実際の `HostOperator.RunAsync`（`ProductSettings`・`ProductStorage`・保全スナップショット・`StorageLease`）を通し、メール送信器だけ記録用に差し替える。

- 運用者コマンド：demo・引数・`--confirm`・状態・入力・メール設定・DBなし・アプリ起動中の拒否、正常系（利用者・SiteState・ハッシュだけのトークンを1トランザクションで）、再実行・再発行・期限切れ、メール送信失敗の区別、途中失敗の全体ロールバック、同時実行で1件、出力・例外にメール・トークン・パスが出ないこと、HTTPのルートに無いこと。
- 公開API：一連の流れ（コマンド→確認リンク→confirm→options→complete→`Initialized=1`・`IsAdmin=1`・`Enabled=1`・`EmailConfirmed=1`・`Bootstrap=1`）、一回限り（完了後の再完了・2人目の拒否、同時completeを複数ラウンドで1件）、トークンの再使用・期限切れ・他用途の流用の同一拒否、完了前に通常利用できないこと、限定Cookieで業務APIに入れないこと、**ログインCookieを発行しない**こと、別メールで完了できないこと、UVなし・UserEntity不一致・Credential ID衝突の拒否、途中失敗のロールバック、境界・レート制限、DB・応答・ログに秘密が無いこと、DI既定が標準Identity。
- **注意：** トリガーを足したDBは `SqliteStorageInitializer` の厳密なschema照合（保全コピー上でも）で拒否されるため、運用者側のロールバック検査は同じ1トランザクション（`PrivilegedSetupOperator`）を直接呼んで行う。
- **注意：** パスキーの暗号検証（署名・challenge・Origin・RP）は固定結果の差し替え境界（`IPasskeyEnrollment`）で代替している。標準Identityを呼ぶ実装が既定であることだけを検査している。**実暗号検証と、パスキーでの実ログインは、PR④の仮想認証器（CDP）のブラウザー検査で確認する。**

## 新規インストールでDBが無い場合

- `ProductStorage.OpenAsync` は**DBファイル・鍵（1つ以上）・保全先が既にあり、全migrationが適用済み**であることを要求し、**DBを新規作成しない**（`Sem.Hosting.Checks` の「DBなしで新規作成しない」）。本コマンドは**初期化済みのDB（全migration適用済み・鍵あり）だけを対象にする**（無ければ `storage-not-ready` で拒否）。
- **解消：運用者コマンド `--host-operator init-storage`**（DB作成・既存migration適用・鍵1本・保全先の用意だけ。利用者は作らない）で新規インストールを初期化してから、本コマンドへ進む。手順・安全設計・中断時の確認は [INIT-STORAGE.ja.md](INIT-STORAGE.ja.md)。
- 副作用：コマンドを実行するたびに `startup-*` の保全が1つ増える（保全先の形式一致する `startup-*` は起動時に新しい16件へ整理される。形式外の項目は整理されず、32件に達すると拒否）。

## 仮判断の記録（正本で未確定。後続PRで確定・見直す）

- **運用者の認可**：アプリ停止＋DB・鍵のvolumeを操作できる権限だけ（追加の所有者UID照合などは作らない）。
- **進行中の再実行**：拒否。`--reissue` の明示で同じ利用者行を更新（旧トークンは無効）。期限切れの進行中も自動では置き換えない。
- **再発行でのメール訂正**：許す（進行中が誤ったメールで詰まるのを避けるため）。他の利用者のメールへは変えられない。
- **監査**：コマンド出力（運用者の端末）とする。`Audits`・`PasskeyRecoveryAudits` の行は作らない。
- **メール**：直接送信（送信workerなし）。送信失敗は終了コード2で区別し、作成済みの状態は残す。
- **確認の失敗**：永続の回数制限は持たない（IP別のレート制限だけ）。
- **`SiteStates` の行**：無ければ運用者コマンドが `Id=1` を作る（`Name="SESSION ROOM"`）。
- **challenge**：招待登録・復旧と同じメモリ上の `EnrollmentAttemptStore`（プロセス再起動で消える。一回限りの正はDBの条件付きUPDATE）。
- **通知**：特権アカウントの有効化（完了）通知メールは送らない（未実装）。

## 未実装・限界

- 緊急復旧（`HostEmergency`／`HostPrepared`）：PR③bで実装（[PASSKEY-RECOVERY.ja.md](PASSKEY-RECOVERY.ja.md)）。管理者起点の復旧（PR①②）は `Bootstrap=1` を対象外にしている。
- 画面（`#/account/setup` の確認リンクを開く画面・ProductUI）：**PR④cで接続した**（[PRIVILEGED-SETUP-CONNECTION](../ui/PRIVILEGED-SETUP-CONNECTION.ja.md)）。固定mockに専用画面は無いため、認証復旧・招待登録と同じ既存DOMだけで構成し、確認ボタン・最初のパスキー登録・完了後のログイン画面への誘導までを接続した。**初期設定の開始（作成・発行）は画面になく、運用者コマンドだけ。** 全UIの完成を意味しない。
- 仮想認証器（CDP）のブラウザー検査（`scripts/privileged-setup-browser.cjs`）で確認できたこと：標準Identityによる**実際のattestation検証**（署名・challenge・Origin・RP・UV。UVなし・UV不要へ書き換えた資格情報の拒否を含む）、完了後に**新しいパスキーで実際にログインできる（assertionの署名検証）**こと、ログインCookieが発行されないこと、全体管理者・`Bootstrap=1`・`Initialized=1` になること、完了前に通常利用できないこと、一回限り（完了後の同じリンク・2回目のcomplete・2人目の作成の拒否）、他用途・期限切れ・再発行後の旧リンクの同一拒否。
- 確認できていないこと：**運用者コマンド本体**（`--host-operator setup-privileged`。アプリ停止・StorageLease・保全スナップショット・SMTPが要るためブラウザー検査からは呼べず、検査は内部の `PrivilegedSetupOperator.IssueAsync` を合成認証ホストの検査専用操作から直接呼んでいる。コマンド本体の確認は `Sem.PrivilegedSetup.Checks` の範囲）、実メール・実SMTPからの到達、実機（実際の端末・生体認証・OS標準のパスキーUI・同期パスキー）、人の受入（ユーザー作業）。
