# 招待登録API（WP02 PR①：ドメイン層＋API）

要件の正本はNotionの要件・整合性・テスト観点。ここには実装の契約と未接続範囲だけを置く。旧実装（保全版 `812b2784…` の `ApplicationJoinService`）はコードを戻さず設計だけ参考にした。

## 位置づけ

- `Sem.Authentication` に置き、`MapSemNativeAuthentication()`（実認証モードだけで呼ばれる）から登録される。demoでは存在しない。製品の `Program.cs` は変更していない。
- **画面・ProductUI・mockの接続はこのPRに含めない（PR②）。** 固定mockは変更しない。
- 新しいmigrationは作らない。既存テーブル（`AspNetUsers`・`Invitations`・`EmailTickets`・`UserProfiles`・パスキー）だけを使う。

## エンドポイント

すべて `/api/join/*`。境界検査はログインと同等（クエリ禁止、JSON/UTF-8厳格、余分・重複項目拒否、圧縮拒否、Origin完全一致、`X-CSRF-TOKEN`＋Antiforgery、IP別レート制限 `sem-join`）。通常セッション中の利用者は403。

| 操作 | 本文上限 | 内容 |
|---|---|---|
| `POST start` `{invite,name,reading,email}` | 4KiB | 招待を確認し、登録途中ユーザーを作成または再利用して確認メールを送る。**人数は消費しない。** |
| `POST confirm` `{token}` | 4KiB | 利用者のボタン操作でだけ呼ぶ。確認トークンを一回限りで消費し、登録用Cookieを発行する。 |
| `GET status` | なし | 表示名・段階（`passkey-pending`）・期限だけを返す。 |
| `POST passkey-options` `{}` | 4KiB | 標準Identityでパスキー作成optionsを作る。challengeは一回限り・5分。 |
| `POST complete` `{credential}` | 64KiB | 標準Identityでattestationを検証し、有効化・人数消費・パスキー保存を1トランザクションで行う。通常セッションを発行する。 |

### startの応答は常に同一

新規・登録途中の再開・登録済みアドレス・再送抑制のいずれも、`202`と同じ本文（「受け付けました。届かない場合は時間をおいて再試行」）を返す。成功を断定せず、アカウントの存在を漏らさない。

- 招待が使えない（失効・満員・無効・緊急失効・不明）／入力不正は`400`。アカウントの有無とは無関係な判定。
- メール送信が未設定（`ISemEmailSender` が未登録または `DisabledEmailSender`）なら、DBを変えず`503`。配置全体の状態でありアカウント存在の手がかりにならない。
- 登録済み（有効・メール確認済み）のアドレスには、新しいアカウントを作らず「登録済みのアドレスで登録が試みられた」旨の通知メール（リンク無し）だけを送る。同一利用者への通知は暫定1時間に1通。
- 停止中・初期管理者・パスキー保有など、登録途中でも登録済みでもない行は何も変えず送らない。
- 確認リンクは設定済みの公開Origin＋`/#/account/enrollment?token=…`。`Request.Host`は使わない。メール送信はコミット後で、失敗しても取り消さない（Message-IDは`join-verify`＋チケットID）。

## 状態遷移

```
（なし）--start-->  登録途中（Enabled=0, EmailConfirmed=0, パスキー0件, 非Bootstrap）
登録途中 --start(再)-->  同じ行を再利用（表示名・招待を更新、旧チケット・旧登録用セッションを失効、SecurityStamp更新）
登録途中 --confirm-->    登録用セッション行（EmailTicket, join-enroll）を追加。まだ無効のまま
登録用セッション --complete--> 有効（Enabled=1, EmailConfirmed=1, Uses+1, パスキー1件）
```

- トークンは平文保存せず、SHA-256大文字16進で保存する。用途接頭辞（`join-email:`／`join-enroll:`）で分離し、取り違えを拒否する。
- 登録用Cookie `__Host-SEM-Enrollment` は別の認証スキーム（`SEM.Enrollment`）。Strict・Secure・HttpOnly・非永続・延長なし。claimはuserId・nonce・stamp。既定スキーム（Application）からは見えず、業務APIに入れない。status／options／completeの中で、行・ユーザー状態・stampを**毎回**DBで確認する。招待の使用可否（期限・満員・無効・失効）もstatus／optionsでは毎回確認するが、completeの入口では省く（下記）。
- 招待は開始時・確認時・完了直前に確認する（期限・満員・無効・緊急失効）。既に登録済みのユーザーには影響しない。
- `complete` は1つの `BEGIN IMMEDIATE` トランザクションで、①登録用セッションの条件付き消費 ②ユーザーの条件付き有効化（`Enabled=0`の行だけ、stamp更新）③招待の条件付き`Uses+1`（`Uses<Limit`ほか）④パスキーとプロフィール行の保存を行い、**どれか1つでも0行・失敗なら全体をロールバック**する。容量1の招待へ2人が同時に完了しても成功は1人だけ。
- **completeの拒否応答**：入口のセッション検証（`ValidateAsync(..., checkInvitation:false)`）は招待の満員・期限・失効を見ない。stamp・nonce・ユーザー状態の不一致は従来どおり`401`。招待が満員・期限切れ・失効の場合の最終判定はトランザクション内（再確認と`Uses`の条件付きUPDATE）だけで行い、**到着順によらず`400`（一様な拒否）**になる。以前は勝者のコミット後に敗者が入口で満員を見ると`401`、前なら`400`と分かれていた。
- 読み方（reading）は完了まで保持する場所が他に無いため、`start`で`UserProfiles`へ置き、`complete`で確定する（新規テーブルを作らない）。
- パスキーはUV必須（`IdentityPasskeyOptions.UserVerificationRequirement=required`、完了時にも`IsUserVerified`を確認）。`PasskeyAttestationResult.UserEntity.Id`が登録用セッションのユーザーと一致しなければ拒否する。

## 暫定値（正本で未確定。確定したら `JoinOptions` だけを変える）

| 値 | 暫定 |
|---|---|
| 確認トークンの有効期間 | 1時間（旧実装踏襲） |
| 登録用セッションの有効期間 | 20分（旧実装踏襲、延長なし） |
| 同一ユーザーの有効な確認チケット上限 | 1時間に3件。超える開始は同一応答のまま送信しない |
| 登録済みアドレスへの通知間隔 | 同一利用者へ1時間に1通（メモリ上） |
| レート制限（IP別） | startは10分に10回、他は1分に60回 |

## 検査

`dotnet run --project tests/Sem.Join.Checks -c Release`（合成データ・一時SQLite・loopback HTTPS・記録用メール送信器）。

**パスキーの暗号検証（署名・challenge・Origin・RP）はこの検査では代替している。** 検証部分を `IPasskeyEnrollment` に分け、既定は標準Identityを呼ぶ `IdentityPasskeyEnrollment`（DI既定であることを検査）、検査ホストだけが固定結果の実装へ差し替える。実暗号検証は後続PR②のブラウザー検査（CDP仮想認証器）で確認する。

## 未接続・後続

- **PR②**：ProductUIの招待登録画面（mock接続）、確認ボタン、パスキー登録の`navigator.credentials.create`、CDP仮想認証器による実暗号のブラウザー検査、製品ホストでのend-to-end。
- 実SMTP・実メール到達の確認はユーザー作業（本PRは記録用送信器のみ）。
- 通知メール間隔・レート制限はプロセス内で保持する。複数replica構成にする場合は共有ストアが別途必要。
- 招待登録とアカウントのパスキー操作のPOST境界は `JsonPostBoundary` に共通化した（WP03 PR①）。`ApplicationLoginEndpoints` の境界検査コードはログインを変更しない方針のため重複したまま。統合は別途。
