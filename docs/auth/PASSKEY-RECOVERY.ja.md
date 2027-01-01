# パスキー復旧（WP05 PR①：管理者が始める復旧／PR②：本人が完了するサーバー側API＋合成検査）

要件の正本はNotionの要件・整合性・テスト観点。ここには実装の契約・暫定値・未実装範囲・仮判断だけを置く。旧実装（保全版 `812b2784…` の `PasskeyRecoveryService`／`PasskeyRecoveryEndpoints`）はコードを戻さず設計だけ参考にした。

## このPRの範囲

- 含む：管理者が対象利用者の復旧を**始める**・リンクを**再送**する・**取り消す**・状況を**読む**サーバー側API（`Sem.Authentication`）と、合成検査（`tests/Sem.PasskeyRecovery.Checks`）。
- 含まない（後続PR）：
  - ~~PR② 本人側の完了API~~ ＝ **実装済み**（下の「PR②：本人が復旧を完了する」）。
  - **PR③** ホスト運用者限定の特権初期設定（Bootstrap）と緊急復旧（`HostEmergency`）。特権初期設定は **PR③a として実装済み**（[PRIVILEGED-SETUP.ja.md](PRIVILEGED-SETUP.ja.md)）。緊急復旧は PR③b。
  - **PR④** 画面（`#/admin/users`）とProductUI。固定mock（`wwwroot/`）は変更しない。本人側の復旧画面は **PR④a として接続済み**（末尾の「PR④a」）。管理者の復旧開始画面は **PR④b として接続済み**（末尾の「PR④b」）、特権初期設定の画面は④c（未接続）。
- `MapSemNativeAuthentication()`（実認証モードだけで呼ばれる）から登録される。**demoには存在しない。** 製品の `Program.cs`・`Sem.Hosting` は変更していない。
- 新しいmigrationは作らない。既存テーブル `PasskeyRecoveryOperations`・`PasskeyRecoveryAdminChallenges`・`PasskeyRecoveryRateStates`・`PasskeyRecoveryAudits`・`PasskeyAdditions`・`PasskeyDeletionProofs`・`EmailChangeOperations`・`PushDevices`・`AspNetUserPasskeys`・`AspNetUsers` だけを使う（`Sem.Storage` のモデル・DbContextは変更していない）。`PasskeyRecoveryMails`（送信worker用）は使わず、コミット後に**直接送信**する。汎用の `Audits` にも書かない（`PasskeyRecoveryAudits` を使う）。
- 通常セッション（Application）だけが入口。`AuthenticationSession.ValidAsync` で**毎回**、有効・メール確認済み・SecurityStamp一致・失効していないことをDBで確認する（`AccountPasskeyEndpoints.SessionAsync` を共有）。招待登録用Cookie・将来の復旧スキームでは入れない。

## 認可

- 呼び出し者は毎回DBで **`IsAdmin`（全体管理者）かつ有効・メール確認済み・stamp一致** を確認する。イベント限定の管理者（`EventAdmins` のみ）・一般利用者は**403**、未認証・失効セッションは**401**。
- 復旧の対象は次を**すべて**満たす場合だけ。満たさなければ**理由を区別しない同一の拒否（400・同一本文）**で、対象の存否・資格を漏らさない。
  - 存在する／**自分自身ではない**／**`Bootstrap=0`**（特権アカウントは運用者の手順だけで復旧する＝PR③）／メール確認済み。
  - 進行中の復旧（`Pending` で期限内・`HostPrepared`・`EmailConfirmed`）が無い。
  - 有効（`Enabled=1`）であること。**または**、この復旧が停止した管理者起点の行（`DisabledForRecovery=1`・`RecoveryMode=Administrator`）が取消・期限切れ・無効化で終わっていること（再開始。後述）。管理者などが別の理由で停止した利用者（`DisabledForRecovery=0`）やホスト運用者起点の行は対象外。

## エンドポイント

すべて `/api/admin/recovery/{action}`。境界検査は他フローと共通の `JsonPostBoundary`（POST限定・クエリ禁止・Content-Type・圧縮拒否・本文上限・UTF-8/JSON厳格・余分/重複項目拒否・Origin完全一致・`X-CSRF-TOKEN`＋Antiforgery）。IP別のレート制限ポリシー `sem-admin-recovery` に加え、ユーザー別の上限を認証後に数える。

| 操作 | 入力 | 出力 | 内容 |
|---|---|---|---|
| `GET state` | なし | `{operations:[{id,targetId,mode,status,createdAt,expiresAt,emailConfirmed}]}` | 最小投影（最新100件）。トークン・ハッシュ・メール・理由は返さない。期限切れの `Pending` は `Expired` と表示。 |
| `POST begin` | `{targetId,reason}`（4KiB） | `{challengeId,options,expiresAt}` | 理由はtrim後3〜500文字（CHECK制約と一致、コードポイント数）。管理者**本人のキーだけ**を許可したassertion options（UV必須）を返し、challengeを `PasskeyRecoveryAdminChallenges` に保存（セッション・コンテキスト＝対象と理由・challengeのハッシュ、期限5分）。メール送信が使えない配置（`DisabledEmailSender`・`MailSettings`未登録）なら**503**でDB不変。 |
| `POST start` | `{challengeId,targetId,reason,credential,confirm:true}`（64KiB） | `{operation,mailAccepted}` | challengeを条件付きUPDATEで一回限り消費→assertion検証（本人一致・UV）→**1つのBEGIN IMMEDIATEトランザクション**で下記の失効と復旧行・監査を確定→コミット後に復旧リンクを直接送信。`confirm` は真偽値の `true` だけ。 |
| `POST resend-begin` | `{operationId}` | `{challengeId,options,expiresAt}` | 再送用の再認証の開始。復旧中の対象は有効でなく `begin` を使えないため、操作Idに束縛した別のchallengeを発行する（`Pending`・期限内・管理者起点だけ）。 |
| `POST resend` | `{operationId,challengeId,credential}`（64KiB） | `{operation,mailAccepted}` | 管理者の再認証をやり直したうえで、**トークンだけ**を入れ替える（旧リンクは無効）。**期限は延ばさない。** 送信回数・最短間隔の上限。監査 `RecoveryMailResent`。 |
| `POST cancel` | `{operationId}` | `{message}` | 全体管理者が `Pending` の管理者起点の復旧を取り消す。 |

> `start`／`resend-begin` は設計メモの `begin/start/resend/cancel/state` に対して、**`start` が `targetId`・`reason` を再送する**（コンテキストの取り違えを検査するため）点と、**`resend-begin` を追加した**点が違う。

エラー応答は固定文だけで、入力値・トークン・宛先・credential・対象の有無・例外本文を含めない。診断ヘッダー `X-SEM-PasskeyRecovery-Diagnostic` と診断ログ（`SEM_PASSKEY_RECOVERY_BOUNDARY`／`SEM_PASSKEY_RECOVERY_MAIL`）は段階と理由の固定語だけを記録する。

## 開始（start）で失効・変更するもの

すべて1つのIMMEDIATEトランザクション。1つでも条件（行数）に合わなければ全体を巻き戻し、メールも送らない。

1. `AspNetUsers`：`Enabled=0`、新しい `SecurityStamp`／`ConcurrencyStamp`（読んだstampの一致を条件に更新）。**`EmailConfirmed=1` のまま**（保存済みメールを保持）。ID・役割（`IsAdmin` 等）・表示名・メール・業務データ（プロフィール等）は保持する。
2. `AspNetUserPasskeys`：対象者の鍵を**すべて削除**（鍵を無効にする列が無く、残すと完了後に旧キーが再び使えるため）。
3. `PasskeyAdditions` の進行中を取消（トークン・challengeを消去）、`PasskeyDeletionProofs` の未消費を消費済み、`EmailChangeOperations` の `Pending` を `Invalidated`（保護済みアドレス・トークン・challengeを消去）。`EmailChangeService` と同じ流儀。
4. `PushDevices`：対象者の分を削除（旧ユーザーへのPush紐付けの失効）。
5. `PasskeyRecoveryOperations`：利用者ごとに1行。`Pending`、`DisabledForRecovery=1`、`EmailHash`（`passkey-recovery-original:`＋正規化メールのSHA-256）、`TokenHash`（`passkey-recovery-email:`＋32バイト乱数base64urlのSHA-256）、期限＝今＋15分、`ActorType=Administrator`、理由、管理者ID。
6. `PasskeyRecoveryRateStates`：対象ごとの送信回数（`Purpose=Recovery`）。
7. `PasskeyRecoveryAudits`：`RecoveryStarted`（操作者＝管理者、`AdminId`＝`ActorId`、`BackupId` なし）。トークン・資格情報・stampは記録しない。

### 既存セッションの扱い（`RevokedAuthSessions` は使わない）

`RevokedAuthSessions` はセッション単位（Cookieのセッション値のハッシュ）で、サーバーは対象者の全セッションのハッシュを持たない。そのため、対象のセッションの失効は **stamp更新と `Enabled=0` に任せる**（`ValidAsync` が毎回 `Enabled`・stampを確認するため、旧Cookieは次の要求で401になる）。検査では旧セッションのCookieが通常API・パスキー・メール変更で401になることを確かめている。

### 復旧中のアカウントが入れない場所

`Enabled=0` により、ログイン（`ActiveUserConfirmation`）・通常API（`ValidAsync`）・パスキー追加・メール変更・復旧API・招待登録（登録途中ユーザーの再利用は「無効・メール未確認・鍵なし」だけで、復旧中はメール確認済みのため何も作らない）のどれにも入れない。復旧中は旧キーが無い。

## 開始の同時実行・再開始・進行中

- 利用者ごとに1行の一意索引と `BEGIN IMMEDIATE` の直列化で、**同じ対象への同時開始の成功は1件だけ**（最初のトランザクションが対象を停止するため、後続は対象の資格を満たさず拒否される）。
- **進行中（`Pending` で期限内など）の復旧がある対象は拒否する（既存の `Pending` を入れ替えない）。** 管理者は `resend`／`cancel` を使う。
- **再開始**：取消・期限切れ・無効化で終わった管理者起点の行だけ、同じ行を更新して再開始できる（行の `Id` を保ち、既存の監査の参照を壊さない。新しいトークン・新しい期限・`RowVersion` 加算）。対象は停止したままなので、この経路が無いと永久に停止のまま詰む。再開始でも送信上限（対象ごと3回/時）を超えられない。

## 取消（cancel）の意味

取り消しても**失効済みの旧キーは戻らず、アカウントは停止のまま**（`Enabled=0`）。取消は `Cancelled` ＋トークン消去だけで、アカウントを再有効化しない。再有効化は**本人の復旧完了（PR②）だけ**。取消後も管理者は再開始できる。

> 取消は、復旧用の監査表（`PasskeyRecoveryAudits`。`Action` のCHECKに取消が無い）ではなく、**操作の履歴（`Audits`）へ `PasskeyRecoveryCancelled` として1行**、取消の更新と同じトランザクションで書く（2026-12-31 QRQ20＝A。migrationなし）。行には復旧の操作ID（`EntityId=recovery:<操作ID>`）と対象の利用者IDだけを持ち、パスキー・トークン・メール・復旧の理由は入れない。画面（サービス管理の履歴）では「ユーザー管理／アカウント」の「パスキー復旧の取り消し」として出る。取消の事実は復旧行の状態（`Cancelled`・`RowVersion`）も残す。

## 暫定値（正本で未確定。`PasskeyRecoveryOptions` に集約）

| 項目 | 暫定値 |
|---|---|
| 管理者の再認証challenge | 5分・一回限り |
| 復旧リンクの期限 | 開始から15分（再送で延びない） |
| 管理者の再認証失敗 | 窓15分で5回。到達で窓の間、その管理者の復旧操作を止める（管理者別。`PasskeyRecoveryRateStates` の `Purpose=AdminProof`） |
| 送信（開始・再送） | 対象ごとに1時間3回、最短間隔60秒（`Purpose=Recovery`） |
| IP別／ユーザー別の操作回数 | 1分30回／1分20回 |

他フロー（`EmailChangeOptions`・`PasskeyAdditionOptions`・`JoinOptions`）とは意図的に共有しない。確定時は `PasskeyRecoveryOptions` だけを変える。

## 通知の限界

- 復旧リンクのメールは保存済みアドレスへ**直接送信**（コミット後）。配送失敗でも確定は取り消さず、`mailAccepted=false` を返し、管理者が `resend` で届け直す。送信worker・再送の自動化は無い。
- 「復旧が開始された」通知は復旧リンクのメール自体で兼ねる（文面に開始した事実を含める）。**管理者の名前・理由・ID・stampは本文に出さない。** 別アドレスへの通知・旧アドレスへの通知は無い。
- リンクは設定済みOrigin（`AuthenticationSettings.PublicOrigin`）から `<Origin>/#/account/recovery?token=…` を作る。要求のHostヘッダー・転送ヘッダーは使わない。Message-IDは `SemMessageId.For("passkey-recovery", 操作Id:RowVersion)`（再開始で変わる）。
- メール送信が使えない配置では復旧を始めない（503・DB不変）。

## 検査について

`tests/Sem.PasskeyRecovery.Checks` は合成データ（`example.invalid`）・一時SQLite・loopbackだけで、偽の時計（`TimeProvider`）を使う。**パスキーの暗号検証（署名・challenge・Origin・RP）は固定結果の差し替え境界（`IPasskeyReauthentication`）で代替している。** 管理者の再認証（assertion）の実暗号検証は、PR④aのブラウザー検査（仮想認証器・CDP）で `begin`→`start` を実際に呼んで確認した（末尾の「PR④a」）。 標準Identityを呼ぶ実装が既定であること、製品assemblyに固定実装が無いことだけを検査している。

## 仮判断の記録（正本で未確定。後続PRで確定・見直す）

- **運用者の認可**：ホスト運用者の操作（PR③）の認可は「アプリ停止＋volume権限」だけとする（アプリの認証を伴わない運用者の手順）。
- **特権初期設定の監査**：コマンド出力（運用者の端末）とする。アプリのDBの監査行は作らない。
- **緊急復旧の対象**：特権アカウント（`Bootstrap=1`）と、残り1人の全体管理者。本PRの管理者起点の復旧はこれらを対象外にする。
- **`#/admin/users`**：閲覧専用の表と復旧モーダルだけ（PR④）。
- **メール**：直接送信（送信workerなし）。`PasskeyRecoveryMails` は使わない。
- **取消の監査**：操作の履歴（`Audits`）へ `PasskeyRecoveryCancelled` を1行書く（上記。QRQ20＝A）。
- **開始・完了の監査（2027-01-01）**：開始（管理者の操作）は `PasskeyRecoveryStarted`、完了（本人の操作）は `PasskeyRecoveryCompleted` を、それぞれ復旧用の監査表への記録と同じトランザクションで操作の履歴（`Audits`）へ1行書く。取消と同じく、対象の利用者IDと復旧の操作IDだけを持ち、理由・メール・トークン・資格情報は入れない（復旧用の監査表には従来どおり理由を残す）。migrationなし。
- **進行中の復旧への開始**：入れ替えず拒否。再開始は取消・期限切れ・無効化後の同じ行だけ。

---

# PR②：本人が復旧を完了する（メール確認と新しいキーの登録）

## このPRの範囲

- 含む：本人が復旧リンクのトークンを**一回限り**確認し（`confirm`）、短期の限定セッションで新しいキーを登録して（`passkey-options`→`complete`）アカウントを再有効化するサーバー側API（`Sem.Authentication`）と、合成検査（`tests/Sem.PasskeyRecovery.Complete.Checks`）。
- 含まない（後続PR）：**PR③** ホスト運用者限定の特権初期設定（Bootstrap）と緊急復旧（`HostEmergency`）。**HostPrepared 状態の行・`RecoveryMode=HostEmergency` の行はこのPRでは拒否した**（PR③bで扱う。末尾の節）。**PR④** 画面（復旧リンクを開く画面・`#/admin/users`）とProductUI。
- `MapSemNativeAuthentication()`（実認証モードだけ）から登録される。**demoには存在しない。** `Program.cs`・`Sem.Hosting`・`Sem.Storage`（モデル・DbContext・migration）・`wwwroot/` は変更していない。既存の `PasskeyRecoveryOperations`・`PasskeyRecoveryRateStates`・`PasskeyRecoveryAudits`・`AspNetUsers`・`AspNetUserPasskeys` だけを使う。

## エンドポイント

すべて `/api/recovery/{action}`。境界検査は共通の `JsonPostBoundary`（POST限定・クエリ禁止・Content-Type・圧縮拒否・本文上限・UTF-8/JSON厳格・余分/重複項目拒否・Origin完全一致・`X-CSRF-TOKEN`＋Antiforgery。`status` だけGET）。IP別のレート制限ポリシー `sem-recovery` に加え、復旧操作別の上限を限定Cookieの確認後に数える。

| 操作 | 入力 | 出力 | 内容 |
|---|---|---|---|
| `POST confirm` | `{token}`（4KiB） | `{message,displayName,stage,expiresAt}` ＋限定Cookie | 復旧リンクのトークンを**条件付きUPDATEで一回限り**消費し、`Pending`→`EmailConfirmed`。**利用者のボタン操作でだけ呼ぶ**（リンクを開いただけ・`status` では消費しない）。 |
| `GET status` | なし | `{displayName,stage,expiresAt}` | 限定Cookie必須。トークン・ハッシュ・メール・IDは返さない。Cookieが無い・失効は匿名と区別できない同一の401。 |
| `POST passkey-options` | `{}` | 作成options（UV必須・除外credentialなし） | グラントが有効なときだけ。`CreationChallengeHash` を保存（最新の1件だけ有効）し、`EnrollmentAttemptStore`（一回限り・5分）の登録試行Cookieも発行。 |
| `POST complete` | `{credential}`（64KiB） | `{message}` | 標準Identity（`IPasskeyEnrollment`）で検証（UV・UserEntity.Id一致）→1つのIMMEDIATEトランザクションで確定。**ログインCookieは発行しない。** |

### 限定セッション（`SEM.Recovery`）

- 別スキームのCookie `__Host-SEM-Recovery`（Strict・Secure・HttpOnly・非永続・延長なし）。claim＝userId・操作Id・nonce・stamp。**既定スキーム（Application）ではない**ため、業務API・`/api/auth/session`・パスキー追加・メール変更・招待登録・管理者の復旧APIには入れない（検査で固定）。実際の有効期限は操作行（`GrantExpiresAt`）が決め、毎回DBで確認する（Cookieの期限とは独立）。
- **通常セッション中の利用者・登録用Cookie（`SEM.Enrollment`）を持つ要求は、復旧APIを使えない（403。トークンは消費しない）。**

### 状態遷移

`Pending`（PR①：管理者が開始）→ `confirm` → `EmailConfirmed` → `complete` → `Completed`。`Pending`／`EmailConfirmed` は、期限切れ・本人側の失敗の上限・管理者の取消・再開始で `Expired`／`Cancelled`／`Invalidated` になりうる。`HostPrepared`（ホスト運用者起点）は PR③b で扱う（末尾の節）。

- **confirm**（1トランザクション）：`TokenHash` 一致・`Pending`・期限内・`DisabledForRecovery=1`・`RecoveryMode=Administrator` の行を条件付きUPDATE。同じトランザクションで、現在のユーザーが**停止中・メール確認済み・非Bootstrap・SecurityStampが開始時の記録と一致・保存済みメール（`EmailHash`）が開始時と同じ**であることを再照合する（メール変更・stamp更新があれば拒否）。`TokenHash` を消し、`GrantHash`（`passkey-recovery-grant:`＋nonce）・`GrantExpiresAt`・`EmailVerifiedAt` を保存。監査 `RecoveryEmailConfirmed` を同じトランザクションで。
- **complete**（1つの `BEGIN IMMEDIATE`。どれか1つでも0行・衝突なら全体を巻き戻す）：①challenge（`CreationChallengeHash`）とグラントの条件付き一回限りの消費と操作の `Completed` 化（トークン・グラント・challengeのハッシュを消去、`DisabledForRecovery=0`）②既存のCredential IDとの衝突・旧キーの残存は拒否（他人のキーを付け替えない）③ `Enabled=1`（`Enabled=0 AND EmailConfirmed AND SecurityStamp=…` の条件付きUPDATE、新しいstamp。メールは保存済みのまま）④新しいキーを標準ストア経由で保存（名前は固定の「復旧後のパスキー」）⑤本人側の失敗記録の消去⑥監査 `RecoveryCompleted`。成功後（コミット後）に完了通知を**直接送信**（下記）。
- 成功時は限定Cookieを削除するだけで、**ログインCookieは発行しない**（利用者は新しいキーで通常どおりログインする）。ID・役割・表示名・メール・業務データは保持され、旧キーは使えない。

### 拒否の同一化

`confirm` の失敗（誤り・期限切れ・使用済み・再送で無効になった旧リンク・別操作・他フロー（招待登録・パスキー追加・メール変更）のトークン・ホスト運用者起点・取消済み・メール変更・stamp更新）は、**状態コードも本文も同一の固定文**（400）で、アカウントの存在・状態を漏らさない。トークンは用途接頭辞付きSHA-256で他フローと取り違えない。

## 暫定値（正本で未確定。`PasskeyRecoveryOptions` に集約。他フローと共有しない）

| 項目 | 暫定値 |
|---|---|
| グラント（確認後の新しいキー登録の猶予） | **確認から5分と、復旧リンクの全体期限（開始から15分）の早い方**。延長しない |
| 本人側の失敗の上限 | 窓15分で5回（`Purpose=RecoveryUser`。confirm段階は `EmailFailures`・complete段階は `ProofFailures`）。到達で操作を `Expired`（トークン・グラント・challengeを消去）。**アカウントは無効のまま**で、管理者が再開始する。確認に成功した時点で本人側の失敗記録を消す |
| IP別／復旧操作別の操作回数 | 1分30回／1分20回（`sem-recovery`、操作別は `AccountPasskeyUserLimiter`） |
| 作成challenge | 5分・一回限り（`EnrollmentAttemptStore`）かつ DB の `CreationChallengeHash` |

## 完了通知

- コミット後に、保存済みアドレス**だけ**へ「復旧が完了しキーが変更された」通知を直接送信する（リンク無し。管理者の名前・理由・ID・stampは本文に出さない）。Message-IDは `SemMessageId.For("passkey-recovery-completed", 操作Id)`。配送失敗・例外でも確定は取り消さず、結果の種別だけをログに記録する（宛先・本文・トークンは出さない）。送信workerは無い。
- 別のメールアドレスで完了することはできない（復旧は保存済みの同一メールの再確認だけ。`confirm`・`complete` は余分な項目として受け付けない）。メール変更APIが復旧トークンで使えないままであることも変わらない。

## 限界・仮判断（PR②）

- **監査のActor**：`PasskeyRecoveryAudits` のCHECKが「管理者」か「ホスト運用者」だけを許すため、本人の `RecoveryEmailConfirmed`／`RecoveryCompleted` は**この復旧を始めた管理者（`AdminId`）の操作の続き**として記録し、対象（`TargetUserId`）が本人。migrationを作らない方針のためで、利用者自身をActorにするには後続で新migrationが必要。
- **トークンの総当たり**：トークンが誤っているだけ（操作を特定できない）の失敗は永続して数えない（IP別のレート制限だけ）。256bit乱数の総当たりは現実的でない。トークンで操作を特定できた失敗（メール変更・stamp更新・complete段階の失敗）は操作別に数えて上限でExpiredにする。
- **登録試行Cookie**：`__Host-SEM-EnrollmentAttempt`・`EnrollmentAttemptStore`（メモリ上）は招待登録と共用する（プロセス再起動で消える。上限は緩和側だけ）。一回限りの正はDBの条件付きUPDATE（`CreationChallengeHash`・`GrantHash`）。
- **暗号検証**：`IPasskeyEnrollment`（既定は標準Identity）に委ねる。**検査は固定結果の差し替え境界で代替している。** 実暗号検証（署名・challenge・Origin・RP）と実キーでのログインは、PR④aの仮想認証器（CDP）のブラウザー検査で確認した（末尾の「PR④a」）。
- 未実施（このPR時点）：画面（復旧リンクを開く画面・管理画面）・ProductUI（PR④）、特権初期設定・緊急復旧・HostPrepared（PR③）、実ブラウザー・実メール・実機の確認。本人側の画面は④aで接続済み。

---

# PR③b：ホスト運用者限定の緊急復旧（運用者コマンド＋本人完了APIの HostPrepared 対応）

要件の正本はNotion。ここには契約・暫定値・仮判断・未実装範囲だけを置く。旧実装の2段階方式（準備→本人確認で実行）を設計の参考にし、コードは戻していない。

## このPRの範囲

- 含む：
  - **運用者コマンド** `--host-operator emergency-recovery --target-user-id <id> --reason <理由> --confirm-target <id> [--reissue]`（`Sem.Hosting`：`HostOperator.Emergency.cs`・`HostEmergencyOperator.cs`）。`PasskeyRecoveryOperations` に `HostEmergency`／`HostPrepared` の行と監査 `RecoveryHostPrepared` を作り、保存済みアドレスへ復旧リンクを送る。**HTTPの経路ではない。** `Program.cs` は変更していない（PR③aの `--host-operator` 分岐のまま）。
  - **本人完了API（PR②）の HostPrepared 対応**（`PasskeyRecoveryCompletionService`）：`confirm` が運用者の発行したトークンを一回限り消費し、**同じトランザクションで**失効を行う。以降の `status`／`passkey-options`／`complete` は管理者起点と同じ。公開APIに準備・発行の操作は無い（未知の操作は404）。
  - 合成検査 `tests/Sem.HostEmergency.Checks`。
- 含まない：画面・ProductUI（PR④。`wwwroot/` は変更しない）。新しいmigrationは作らず、`Sem.Storage` のモデル・DbContext・適用済みmigrationも変更していない。
- 変更した既存コード：`PasskeyRecoveryCompletionService.cs`（ホスト起点の分岐の追加。管理者起点の条件・挙動は変えない）、`AuthenticationPipeline.cs`（`HostEmergencyRecoveryOptions` の登録）、`ProductStorage.cs`（保全スナップショットの識別子 `BackupId` の追加）、`HostOperator.cs`（コマンド名の追加と分岐）。新規：`HostEmergencyRecovery.cs`（定数・純関数・暫定値だけ）。

## 運用者の手順

1. アプリを停止する（`StorageLease` が取れないと `reason=storage-not-ready`）。
2. 本番と同じ環境変数（実認証モード・DB・鍵・保全先・公開Origin・メール送信設定）で実行する。

   ```
   dotnet Sem.Web.dll --host-operator emergency-recovery --target-user-id <id> --reason "<理由>" --confirm-target <id>
   ```

   対象IDは**二度**入力する（取り違え防止）。入力検査を通ったときだけ**検証済み保全スナップショット**（`verified.json`）を作り、その**SHA-256（64桁）を `BackupId`** として復旧行・監査に記録する。
3. 対象の保存済みアドレスへ復旧リンク（`<設定済みOrigin>/#/account/recovery?token=…`。要求のHostは使わない。**有効1時間**）が届く。送信に失敗したときは終了コード2（`next=reissue`）で、`--reissue` で届け直す。
4. アプリを起動し、受信者がリンクを開く→（PR④の画面で）確認ボタン→新しいパスキーを登録する。

### 確認の時点で初めてアカウントが失効する理由

運用者が実行しただけでは、アカウントに**何も起きない**（旧キー・`Enabled`・stamp・セッション・パスキー追加・メール変更・Pushはそのまま）。メールを受け取れる本人が確認ボタンを押した時点で、`confirm` が1つのBEGIN IMMEDIATEトランザクションで次を行う：トークンの一回限り消費／現在のstamp・保存済みメールの再照合／旧キー全削除／`Enabled=0`＋新stamp（メール確認済みは保持）／パスキー追加の取消・削除証明の消費・メール変更のInvalidated／Push削除／`DisabledForRecovery=1`・`EmailConfirmed`状態・グラント（確認+10分と全体期限の早い方）／監査 `RecoveryHostReset`・`RecoveryEmailConfirmed`（`ActorType=HostOperator`・`BackupId`）。**1つでも失敗すれば全体を巻き戻す**（旧キー・`Enabled`・stampは元のまま、トークンも未消費）。これにより、受信者がリンクを開けない・誤操作・メール乗っ取りの前にアカウントを止めてしまう事故を避ける。`IsAdmin`・`Bootstrap`・役割・ID・業務データは変更しない（復旧はキーの再登録だけ）。

### 結果コード・拒否コード

出力・例外・ログにメール・トークン・パス・理由を出さない（検査で固定）。終了コードはPR③aと同じ（0=成功／2=準備済みだが送信失敗／1=拒否・失敗）。成功は `SEM_HOST_OPERATOR_OK command=emergency-recovery result=prepared｜reissued mail=sent userId=… operation=… snapshot=… backup=…`。

| `reason=` | 条件 |
|---|---|
| `usage` | 引数の誤り（未知・重複・値の欠落・対象／理由なし） |
| `configuration`／`demo` | 配置値の不正／デモ配置（デモでは動かない） |
| `confirm-required`／`confirm-mismatch` | `--confirm-target` が無い／対象IDと一致しない |
| `invalid-input` | 理由がtrim後3〜500文字でない・制御文字を含む／対象IDが1〜128文字でない |
| `mail-not-configured` | メール送信設定が無い |
| `storage-not-ready` | DB・鍵・保全先の不備、未適用migration、保全数上限、アプリ起動中（lease） |
| `target-not-found` | 対象が存在しない |
| `target-not-eligible` | 対象の資格を満たさない（下記） |
| `pending-exists` | 進行中の緊急復旧がある（期限切れ・停止中・Expiredを含む。`--reissue` を要求） |
| `no-pending` | `--reissue` だが進行中の緊急復旧が無い |
| `admin-recovery-in-progress` | 管理者起点の復旧が進行中（`--reissue` でも置き換えない） |

## 対象の資格（仮判断）

緊急復旧の対象は**有効でメール確認済みの保存済みメールを持つ全体管理者のうち、特権アカウント（`Bootstrap=1`）、または「使える全体管理者（`IsAdmin`・`Enabled`・メール確認済み）が1人だけ」のときのその管理者**。複数の使える全体管理者がいるとき、特権アカウントでない管理者は対象外（他の管理者が通常の復旧を使う）。一般ユーザー・無効・メール未確認・存在しない対象は拒否。確認後に停止したまま完了していない対象（`--reissue` での再開）は、特権アカウントか、他に使える全体管理者がいないときだけ続けられる。

## 再実行・再発行・既存の復旧（仮判断）

- 利用者ごとに復旧行は1行。進行中（HostPrepared・EmailConfirmed・Expired等、完了していないホスト起点の行）の再実行は拒否し、`--reissue` の明示でだけ**同じ行を更新**する（OperationIdを保つ。旧トークンは無効・期限・`BackupId`・理由を更新・監査 `RecoveryHostPrepared` を1件追加）。完了済み・取消済みの行は `--reissue` なしで新しい準備に使える。
- 管理者起点の復旧が進行中（Pending・EmailConfirmed）の対象は、`--reissue` でも置き換えない（安全側。先に取消・完了・期限切れにする）。
- 本人側の失敗が上限（5回）に達すると復旧行は `Expired`・アカウントは停止のまま。運用者が `--reissue` で再開する。
- 管理者の復旧API（PR①）は特権アカウントを対象にできず、`HostPrepared` を持つ対象は進行中として拒否する（変更なし）。

## 暫定値（正本で未確定。`HostEmergencyRecoveryOptions` に集約。他フローと共有しない）

| 項目 | 暫定値 |
|---|---|
| 復旧リンクの有効期間（`ExpiresAt`） | 1時間 |
| グラント（確認後の新しいキー登録の猶予） | 確認から10分と全体期限の早い方。延長しない |
| 本人側の失敗の上限・公開APIのレート制限 | PR②と同じ（`PasskeyRecoveryOptions`） |

## 検査

`dotnet run --project tests/Sem.HostEmergency.Checks -c Release`（CIの `main-integration` に追加）。合成データ・一時ディレクトリの合成DB／鍵・loopback・偽の時計。運用者コマンドは実際の `HostOperator.RunAsync` を通し、メール送信器だけ記録用に差し替える。運用者側の巻き戻し検査は、トリガー付きDBが保全コピーのschema照合で拒否されるため `HostEmergencyOperator` を直接呼ぶ。`confirm` のトリガー注入（途中失敗で全体を巻き戻す）・同時confirm／completeの複数ラウンド・Administrator行の既存挙動（`Sem.PasskeyRecovery.Checks`／`Complete.Checks` が無変更で成功）も含む。静的検査は `scripts/authentication-source-checks.py`（HostPrepared行の作成は運用者コマンドだけ、公開サービスは復旧行を作らない、`Request.Host` 不使用 等）。

このPRの検査は固定結果の境界（`IPasskeyEnrollment`）で代替している。**実暗号検証（署名・challenge・Origin・RP）とパスキーでの実ログインは、PR④aの仮想認証器のブラウザー検査で確認した**（末尾の「PR④a」）。

## 未実装・限界

- 画面（リンクを開く画面・確認ボタン・キー登録）・ProductUI：**PR④aで接続済み**（[ACCOUNT-RECOVERY-CONNECTION](../ui/ACCOUNT-RECOVERY-CONNECTION.ja.md)）。
- 運用者の認可は「アプリ停止＋volume権限」だけ（PR③aと同じ）。コマンド出力が運用者の記録で、DBの監査（`PasskeyRecoveryAudits`）が準備・失効・完了の記録。
- 確認時には「対象がまだ唯一の管理者か」を再判定しない（運用者が準備時に判断し、`BackupId` と理由が残る）。
- 運用者起点の完了通知（本人宛・リンクなし）はPR②と同じ。管理者宛の通知は無い。
- 実メール・実SMTP・実ブラウザー・実機の確認：未実施（ユーザー作業）。

---

# PR④a：本人側の復旧画面と仮想認証器による実暗号検証

## このPRの範囲

- 含む：固定mockの `#/account/recovery` へ本人側の完了API（PR②・PR③bの `HostPrepared` 対応）を接続する `ProductUI/recovery-view.js`、合成認証ホストの復旧用の合成利用者・検査専用操作、ブラウザー検査 `scripts/account-recovery-browser.cjs`。画面の接続範囲・状態・mockとの差分は [ACCOUNT-RECOVERY-CONNECTION](../ui/ACCOUNT-RECOVERY-CONNECTION.ja.md)。
- 含まない：管理者が復旧を開始する画面（④b）、特権初期設定の画面（④c）。`Sem.Authentication`・`Sem.Hosting`・`Sem.Storage`・migration・`wwwroot/` は変更していない（サーバー側の振る舞いは変えていない）。

## 仮想認証器（CDP）のブラウザー検査で確認できたこと

Chromiumの仮想認証器（ctap2/internal、UV可）で、標準Identityの実暗号検証を通して次を確認した（合成認証ホスト・合成データ・記録用メール送信器。実SMTP・実メール・実鍵は使わない）。

- **管理者の再認証（assertion）**：管理者として実際にログインし、`/api/admin/recovery/begin`→`start` を実際に呼んで復旧を開始できる（管理者本人の鍵・UV必須のassertionをIdentityが検証）。
- **新しいキーの登録（attestation）**：`passkey-options`→`navigator.credentials.create`→`complete` で、署名・challenge・Origin・RP・UVを標準Identityが検証して保存する。UVなしの認証器では作成できず、optionsをUV不要へ書き換えて作ったUVなしの資格情報も `complete` が拒否する（状態は変わらない）。
- **復旧後の実ログイン**：`complete` はログインCookieを発行せず、新しいパスキーでの通常ログイン（assertionの署名検証）が成功する。同じ利用者ID・役割（全体管理者・特権アカウントを含む）・表示名・メール・業務データ（招待）を保持している。旧キーのassertionはサーバーが拒否する。
- **管理者起点**：開始で旧キー全削除・アカウント停止・旧セッション失効、確認前（リンクを開いただけ）はトークンを消費しない。**ホスト緊急復旧**：準備だけではアカウント・旧キー・既存セッションに何も起きず、確認ボタンで初めて旧キー全削除・無効化・既存セッション失効。
- 拒否の同一化（誤り・期限切れ・使用済み・他用途のトークン・メール変更・stamp更新・再発行された旧リンクで画面の表示が同一）、グラント切れ、別のメールアドレスを添えた完了の拒否、復旧中の利用者が通常画面・業務API・管理者API・他フローに入れないこと。

## 確認できていないこと

- **ホスト緊急復旧の開始の再現**：運用者コマンド（`--host-operator emergency-recovery`）はアプリ停止・StorageLease・保全スナップショット・SMTPを要し、ブラウザー検査から呼べない。検査では、コマンドが内部で呼ぶ `HostEmergencyOperator.IssueAsync` を合成ホスト（`tests/Sem.Authentication.Fixture`。検査専用）の操作から直接呼び、リンクを記録用送信器へ送った（`BackupId` は合成の固定値）。コマンド本体の出力・保全・SMTP送信は `Sem.HostEmergency.Checks` の範囲で、ブラウザーでは未確認。
- 実SMTPからの到達・実メールの受信、実機（実際の端末の認証器・OSのパスキーUI・同期パスキー）、人の受入。
- 全UIの完成ではない（特権初期設定の画面は未接続。管理者の復旧開始画面は次の「PR④b」で接続した）。

---

# PR④b：サービス管理のアカウント表と、管理者が復旧を始める画面

## このPRの範囲

- 含む：固定mockの `#/admin/users`「ユーザーアカウント」表（閲覧専用）と閲覧モーダル（プロフィール／権限／認証のリセット）へ、管理者が復旧を始める本章のAPI（`begin`→管理者の再認証→`start`、`state`、`resend-begin`→`resend`、`cancel`）を接続する `ProductUI/admin-users-view.js`、全体管理者だけが読める読み取り投影 `GET /api/ui/admin/users`（`src/Sem.Web/Runtime/AdminUsersReader.cs`）、合成認証ホストの合成利用者、`tests/Sem.AdminUsers.Checks`、ブラウザー検査 `scripts/admin-users-browser.cjs`。画面・投影・検証の詳細は [ADMIN-USERS-CONNECTION](../ui/ADMIN-USERS-CONNECTION.ja.md)。
- 含まない：プロフィールの編集（提供しない）・権限の変更（WP22）・アカウントの削除・サービス設定全般、特権初期設定の画面（④c）。復旧のサーバー側API（`Sem.Authentication`・`Sem.Hosting`）・`Sem.Storage`・migration・`wwwroot/` は変更していない（振る舞いは変えていない）。
- 復旧は下書き・保存／取消に触れない即時操作として画面に出す（取消・再読込で取り消さず、他の未保存設定を確定しない）。取り消しても旧キーは戻らずアカウントは停止のままであることを画面で明示する。
- 特権アカウント（`Bootstrap=1`）・自分自身・停止中（この復旧が停止した行の再開始を除く）・メール未確認の利用者は、画面で復旧の入口を無効にする。実際の可否は引き続きAPIがその時点で再確認し、満たさない場合は理由を区別しない同一の400を返す。

## 画面の仮判断

- **最終ログイン**：認証成功を記録する列がDBに無いため、読み取り投影は常に「不明」（`lastLoginAt=null`）を返す。記録列と記録処理は別途（新しいmigrationが必要）。
- 一覧の `canRecover` と状態は表示のための写しで、APIの判断を置き換えない。
- 取消の監査は、2026-12-31 に操作の履歴（`Audits`）へ書くよう改めた（上記）。画面は取消後の状態（`Cancelled`）を一覧と状態表示で示す。

## 検証

仮想認証器（CDP）で、管理者の再認証（assertion）を画面から実際に行い、開始→旧キー全削除・旧セッション失効→記録メール→状態→再送（期限が延びない）→取消→再開始、および本人側の画面（④a）での完了と新しいパスキーでのログインまでを確認した。**実SMTPからの到達、実機（端末の認証器・OSのパスキーUI・同期パスキー）、人の受入、運用者コマンド経由の特権アカウントの緊急復旧は未確認。全UIの完成ではない。**

新規インストールのDB・鍵の初期化（`init-storage`）は [INIT-STORAGE.ja.md](INIT-STORAGE.ja.md)。
