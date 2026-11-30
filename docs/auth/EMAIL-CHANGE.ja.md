# メールアドレス変更（WP04 PR①：サーバー側API＋合成検査）

要件の正本はNotionの要件・整合性・テスト観点。ここには実装の契約と未接続範囲だけを置く。旧実装（保全版 `812b2784…` の `EmailChangeService`／`EmailChangeEndpoints`）はコードを戻さず設計だけ参考にした。

## 位置づけ

- `Sem.Authentication` に置き、`MapSemNativeAuthentication()`（実認証モードだけで呼ばれる）から登録される。**demoには存在しない。** 製品の `Program.cs` は変更していない。
- **画面・ProductUI・mockの接続はこのPRに含めない（PR②）。** 固定mock（`wwwroot/`）は変更しない。
- 新しいmigrationは作らない。既存テーブル `EmailChangeOperations`・`EmailChangeRateStates`・`AspNetUsers`・`PasskeyAdditions`・`PasskeyDeletionProofs`・`RevokedAuthSessions` だけを使う（Sem.Storageのモデル・DbContextは変更していない）。`EmailChangeMails`（旧アウトボックス）は使わない。
- 通常セッション（Application）だけが入口。`AuthenticationSession.ValidAsync` で**毎回**、有効・メール確認済み・SecurityStamp一致・失効していないことをDBで確認する（`AccountPasskeyEndpoints.SessionAsync` を共有）。招待登録用Cookie（別スキーム）や将来の復旧スキームでは入れない＝**復旧トークンではメールを変更できない。**

## エンドポイント

すべて `/api/account/email/{action}`。境界検査は招待登録・パスキー操作と共通の `JsonPostBoundary`（POST限定・クエリ禁止・Content-Type・圧縮拒否・本文上限・UTF-8/JSON厳格・余分/重複項目拒否・Origin完全一致・`X-CSRF-TOKEN`＋Antiforgery）。IP別のレート制限ポリシー `sem-account-email` に加え、ユーザー別の上限を認証後に数える。

> UIの注意（PR②）：CSRFトークンはログイン中の利用者へ束縛される。ログイン後に `/api/auth/csrf` を取り直す。確定（`confirm`）後は現在のセッションが失効するので、画面は「新しいアドレスでログインし直してください」と案内する（ログインはメールでoptionsを作るため、新しいアドレスを入力する）。

| 操作 | 入力 | 出力 | 内容 |
|---|---|---|---|
| `GET state` | なし | `{change:{id,stage,expiresAt}\|null}` | 有効な手続きだけ。`stage` は `reauthentication`／`email`。セッション・stamp・旧アドレスが不一致、期限切れ、取消・完了・無効化は `null`。 |
| `POST begin` | `{email}`（4KiB） | `{id,options,expiresAt}` | メール送信が使えなければ（`DisabledEmailSender`・`MailSettings`未登録）DBを変えず**503**。形式不正・現アドレスと同じは**400**。同じIMMEDIATEトランザクションで旧行を削除し、新しいIdで保存（`UserId`が一意のため）。**新アドレスの存否は見ない。** challenge期限・手続き期限は今＋5分。 |
| `POST reauth` | `{id,credential}`（64KiB） | `{change,mailAccepted}` | challengeを条件付きUPDATEで一回限り消費→`IPasskeyReauthentication`でassertion検証（本人一致・UV）。失敗は `EmailChangeRateStates.PasskeyFailures` に記録し手続きを取り消す。成功時に `ReauthenticatedAt` を記録し、**確認期限を「今＋15分」にこの1回だけ固定**。コミット後に新アドレスへ確認リンク `<公開Origin>/#/account/email?change=<token>` を送る（`Request.Host` は使わない）。 |
| `POST resend` | `{id}` | 同上 | 確認前だけ。回数・最短間隔の上限。**期限は変えない。** 旧トークンを無効にして新トークンを送る。 |
| `POST confirm` | `{token}` | `{message}` | **利用者のボタン操作でだけ呼ぶ**（リンクを開いただけで消費しない＝プリフェッチで失効しない）。下記の原子的更新。 |
| `POST cancel` | `{id}` | `{message}` | 本人かつ同じセッションのときだけ。一致しなければ404（存在を教えない）。 |

エラー応答は固定文だけで、入力値・トークン・宛先・credential・例外本文を含めない（400は理由を区別しない）。診断ヘッダー `X-SEM-EmailChange-Diagnostic` と診断ログ（`SEM_EMAIL_CHANGE_BOUNDARY`／`SEM_EMAIL_CHANGE_MAIL`）は段階と理由の固定語だけを記録する。

## 状態遷移

```
（なし）--begin-->      Pending（再認証待ち）  stage=reauthentication, ExpiresAt=今+5分
Pending --reauth-->     Pending（確認待ち）    stage=email, ExpiresAt=再認証+15分（以後固定）
確認待ち --resend-->    同じ状態（トークンだけ入替。ExpiresAt不変）
確認待ち --confirm-->   Completed
Pending --cancel-->     Cancelled
Pending --検証失敗/失敗上限--> Cancelled／Invalidated
```

期限切れ・SecurityStamp変更・旧アドレスの変更・セッション失効のどれでも、その手続きは使えなくなり、**最初からやり直す**（`begin` が旧行を入れ替える）。

## 保存（平文なし）

| 項目 | 保存 |
|---|---|
| challenge | `Hash("email-change-reauth-challenge:"+challenge)` |
| 確認トークン | 32バイト乱数のbase64url。DBには `Hash("email-change-token:"+token)` だけ（パスキー追加の `passkey-add-email:`・招待登録の `join-email:`／`join-enroll:` と用途で分離＝互いのトークンは通らない） |
| 旧アドレス | `Hash("email-change-original:"+NormalizedEmail)`（各段階で現在のアドレスと照合し、変更を検知） |
| 変更先の照合用 | `TargetEmailHash = Hash("email-change-target:"+UserId+":"+正規化アドレス)`。全ユーザー横断で一意なため、**本人IDを混ぜて**他人の変更先の存在が一意制約違反として漏れないようにした |
| 変更先の復元用 | `ProtectedTargetEmail`＝DataProtection（`SEM.EmailChange.Target.v1`）。完了・取消・無効化で `""`、`TargetEmailHash` を `NULL` にする |
| 本人・セッション | `SessionHash`・`SecurityStamp` に束縛 |

## アカウント存在を漏らさない

`begin` は新アドレスの存否を見ない。`reauth`（と `resend`）のIMMEDIATEトランザクション内で、他ユーザーの `NormalizedEmail` と `NormalizedUserName` の**両方**を確認する。使用中でも**応答（HTTP・項目・段階・`mailAccepted`）は同じ**にし、宛先へはリンク無しの「このアドレスへは変更できません」通知だけを送る（この場合 `TokenHash` は `NULL` で確認できない）。`mailAccepted` は実際の送信結果をそのまま返し、偽らない。通知も送信回数の上限に数える（空き・使用中で上限の挙動を変えない）。

## confirm の原子的更新（1つのIMMEDIATEトランザクション）

1. `EmailChangeOperations` を条件付きUPDATE（Id・TokenHash・Pending・期限・SessionHash・SecurityStamp・RowVersion）で `Completed` にし、トークン・challenge・変更先を消す。1行でなければ全体拒否。
2. 他ユーザーとの重複を再確認（確認までの間に使われた場合）。
3. `AspNetUsers` を `WHERE Id AND SecurityStamp AND NormalizedEmail=旧` で更新：`UserName`／`NormalizedUserName`／`Email`／`NormalizedEmail`、`EmailConfirmed=1`、新しい `SecurityStamp`・`ConcurrencyStamp`。**内部ユーザーIDは変えない。** `UserNameIndex` の一意制約違反は全体を巻き戻し、理由を区別しない拒否として返す。
4. 本人の未完了の `PasskeyAdditions` を `Cancelled` にし、`EmailTokenHash`／`CreationChallengeHash` を `NULL`。
5. 本人の未消費の `PasskeyDeletionProofs` を消費済みにする。
6. `RevokedAuthSessions` に現在のセッションを追加（stamp更新と合わせて**全セッションが失効**＝ログインし直し）。

どこかで失敗したら全体を巻き戻す。2人が同じ新アドレスへ同時に `confirm` しても、成功は1人だけ（もう一方は誤りトークンと同一の拒否応答）。

## 通知の限界（アウトボックスを使わない）

確定のコミット後に、**旧アドレスへ**リンク無し・新アドレスを書かない通知メールを**直接送信**する（`SemMessageId.For("email-change-notice", 操作Id)`）。配送が失敗しても確定は取り消さない。アウトボックス（`EmailChangeMails`）は使わないため、**旧アドレスへの通知が一時的な配送失敗やプロセス停止で失われ、再送されないリスクがある**。確認メール（新アドレス宛）は `resend` で再送できる。通知の再送が必要になった場合はアウトボックスの採用を別途判断する。

## 暫定値（正本で未確定。確定したら `EmailChangeOptions` だけを変える）

`PasskeyAdditionOptions`・`JoinOptions` とは共有しない。

| 値 | 暫定 |
|---|---|
| 再認証challenge・開始から再認証までの猶予 | 5分（一回限り） |
| 再認証後の確認期限（再送で延びない） | 15分 |
| 失敗（再認証の検証失敗／確認トークンの誤り）の上限 | 15分の窓で5回。到達で手続きを `Invalidated`、窓の間は新しい試行（`begin`・`reauth`・`confirm`）も429。**ユーザー別に保存し、作り直し・取消でリセットしない** |
| 送信（確認・使用中の通知・再送）の上限 | 1時間で3回、最短60秒間隔（DB保存・作り直しでリセットしない） |
| レート制限 | IP別 1分60回（`sem-account-email`）、ユーザー別 1分30回（認証後・プロセス内） |

## 暗号検証の境界

assertionは既存の `IPasskeyReauthentication`（既定は標準Identityの `PerformPasskeyAssertionAsync`。`PasskeySignInAsync` は使わない＝セッションを発行しない）。UVは `IdentityPasskeyOptions.UserVerificationRequirement=required` に加えて結果の `IsUserVerified` も確認する。固定結果の実装は `tests/Sem.EmailChange.Checks` だけにあり、製品assemblyには無い（DI既定が標準Identity実装であることを検査）。

## 検査

`dotnet run --project tests/Sem.EmailChange.Checks -c Release`（合成データ・一時SQLite・loopback HTTPS・記録用メール送信器・偽の時計）。

**実暗号検証（署名・challenge・Origin・RP）はこの検査では固定結果の差し替え境界で代替している。実暗号検証はPR②の仮想認証器（CDP）で確認する。**

## 範囲外・未実装

- **監査（Audits）へは書かない**（WP14の後続）。旧アドレスへの通知メールが当面の利用者向け痕跡。
- 通知のアウトボックス・再送（上記）。
- ユーザー別のレート制限（1分あたり）はプロセス内で保持する。複数replica構成にする場合は共有ストアが別途必要。失敗・送信の上限はDBに保存する。
- 期限切れ・完了済みの `EmailChangeOperations` 行の掃除は未実装（次の `begin` で自分の行が入れ替わる）。
- 変更先として `UserName` が使われている場合の扱いは、`Email`／`UserName` どちらの一致も「使用中」とする（安全側）。無効・メール未確認のユーザーも使用中として扱う。

## PR②でやること

- ProductUIのアカウント画面（メール変更フォーム・再認証・確認待ち・再送・取消）をmockへ接続し、模擬の成功・localStorageを使わない。メールのリンク（`#/account/email?change=…`）は開いただけでは確認せず、**ボタン操作で `confirm`** を呼ぶ。確定後は「新しいアドレスでログインし直す」案内を出す。
- 標準のWebAuthn API（`navigator.credentials.get`）とCDP仮想認証器による実暗号のブラウザー検査、製品ホストでのend-to-end。
- 実SMTP・実メール到達の確認はユーザー作業。
