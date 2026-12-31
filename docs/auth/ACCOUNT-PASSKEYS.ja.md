# アカウントのパスキー追加・削除（WP03 PR①：サーバー側API＋合成検査）

要件の正本はNotionの要件・整合性・テスト観点。ここには実装の契約と未接続範囲だけを置く。旧実装（保全版 `812b2784…` の `PasskeyAdditionService`／`AccountPasskeyService`）はコードを戻さず設計だけ参考にした。

## 位置づけ

- `Sem.Authentication` に置き、`MapSemNativeAuthentication()`（実認証モードだけで呼ばれる）から登録される。**demoには存在しない。** 製品の `Program.cs` は変更していない。
- **画面・ProductUI・mockの接続はこのPRに含めない（PR②）。** 固定mock（`wwwroot/`）は変更しない。
- 新しいmigrationは作らない。既存テーブル `PasskeyAdditions`・`PasskeyDeletionProofs`・`AspNetUserPasskeys` だけを使う（Sem.Storageのモデル・DbContextは変更していない）。
- 通常セッション（Application）だけが入口。`AuthenticationSession.ValidAsync` で**毎回**、有効・メール確認済み・SecurityStamp一致・失効していないことをDBで確認する。招待登録用Cookie（別スキーム）や将来の復旧スキームでは入れない＝**復旧トークンではパスキーを追加できない。**

## エンドポイント

すべて `/api/account/passkeys/{action}`。境界検査は招待登録と共通の `JsonPostBoundary`（POST限定・クエリ禁止・Content-Type・圧縮拒否・本文上限・UTF-8/JSON厳格・余分/重複項目拒否・Origin完全一致・`X-CSRF-TOKEN`＋Antiforgery）。IP別のレート制限ポリシー `sem-account-passkey` に加え、ユーザー別の上限を認証後に数える（ミドルウェアは認証より前に評価されるため）。

> UIの注意（PR②）：CSRFトークンはログイン中の利用者へ束縛される。ログイン前に取得したトークンは使えないので、ログイン後に `/api/auth/csrf` を取り直す。

| 操作 | 入力 | 本文上限 | 内容 |
|---|---|---|---|
| `GET state` | なし | - | `{keys:[{ref,name,createdAt}], addition:{id,stage,expiresAt,registrationUntil}\|null}`。Credential IDは出さず、`ref = Hash("passkey-ref:"+userId+":"+base64url(credentialId))`（ユーザー別・不透明）を返す。`stage`は `reauthentication`／`email`／`registration`。 |
| `POST add-begin` | `{}` | 4KiB | メール送信が使えなければ（`DisabledEmailSender`・`MailSettings`未登録）DBを変えず**503**。同じセッションの未完了の追加を取り消し、**本人の鍵だけ**を許可したassertion optionsを返す（challenge期限5分）。 |
| `POST add-reauth` | `{id,credential}` | 64KiB | challengeを条件付きUPDATEで一回限り消費→assertion検証（本人一致・UV）→全体期限を `now+15分` に固定し、メールトークンのハッシュを保存してコミット→送信。リンクは設定済みOrigin＋`/#/account/passkeys?addition=…`（`Request.Host`は使わない）。検証に失敗した追加は取り消す。 |
| `POST add-resend` | `{id}` | 4KiB | メール確認前だけ。旧トークンを無効にして新トークンを送る。**Expiresは変えない。** 回数・間隔に上限。 |
| `POST add-confirm` | `{token}` | 4KiB | **利用者のボタン操作でだけ呼ぶ**（リンクを開いただけで消費しない＝メールのプリフェッチで失効しない）。トークンのハッシュ・本人・セッション・未確認・期限内を条件に1行だけ更新し、トークンを消費。`RegistrationUntil = min(Expires, 確認+5分)`。 |
| `POST add-options` | `{}` | 4KiB | `RegistrationUntil` が未来のときだけ作成optionsを出し、`CreationChallengeHash` を保存する。 |
| `POST add-complete` | `{credential,name}` | 64KiB | 名前を検査→attestation検証（UV・UserEntity一致）→IMMEDIATEトランザクションで「challenge消費＋`CompletedAt`の条件付きUPDATE（1行）」→stamp・メール再確認→既存Credential IDとの衝突拒否→名前付きで鍵を保存→コミット→追加の通知メール（リンク無し）。送信失敗でも業務は取り消さない。 |
| `POST add-cancel` | `{id}` | 4KiB | 本人とセッションが一致するときだけ取り消す。一致しなければ404（存在を教えない）。 |
| `POST delete-begin` | `{ref}` | 4KiB | 削除用の証明行（`CredentialHash`・`ChallengeHash`・5分）と、**本人の任意の鍵**でのassertion optionsを返す。削除する鍵そのものの再認証は要求しない＝紛失した鍵も消せる。他人のref・存在しないref・不正なrefは一律**404**（同一本文）。 |
| `POST delete-complete` | `{proofId,credential}` | 64KiB | assertion検証（本人一致・UV）→IMMEDIATEトランザクションで証明を消費し、`DELETE … WHERE UserId=@u AND CredentialId=@c AND (SELECT COUNT(*) … WHERE UserId=@u)>1`。0行なら**409**（最後の鍵は削除不可。証明の消費は確定する）→コミット→削除の通知メール。 |

エラー応答は固定文だけで、入力値・トークン・宛先・credential・例外本文を含めない。診断ヘッダー `X-SEM-AccountPasskey-Diagnostic` と診断ログ（`SEM_ACCOUNT_PASSKEY_BOUNDARY`）は段階と理由の固定語だけを記録する。

## 状態遷移（追加）

```
（なし）--add-begin-->  開始（challenge 5分）                 stage=reauthentication, Expires=now+5分
開始 --add-reauth-->    再認証済み＝メール確認待ち             stage=email, Expires=再認証+15分（以後固定）
メール確認待ち --add-resend--> 同じ状態（トークンだけ入替。Expires不変）
メール確認待ち --add-confirm--> 確認済み                      stage=registration, RegistrationUntil=min(Expires, 確認+5分)
確認済み --add-options/add-complete--> 完了（CompletedAt）     鍵を1本追加し、通知メール
```

取消・期限切れ・SecurityStamp変更・メール変更・セッション失効のどれでも、その追加手続きは使えなくなり、**最初からやり直す**（`add-begin` が同じセッションの未完了行を取り消す）。メール変更は、追加の開始時のアドレスのハッシュ（`Email`列。平文では保存しない）と現在のアドレスを各段階で照合して検知する。

- メールトークン：32バイト乱数のbase64url。DBには `Hash("passkey-add-email:"+token)`（SHA-256大文字16進）だけを保存し、招待登録の `join-email:`／`join-enroll:` と用途で分離する（互いのトークンは通らない）。
- 状態遷移はすべて条件付きUPDATE（1行でなければ拒否）。複数の書込みを伴う操作は `BEGIN IMMEDIATE` で直列化する。
- 同じ(ユーザー,セッション)の有効な追加は1件（既存の部分一意索引）。

## 名前

`add-complete` の `name`：NFC正規化・前後空白除去・1〜60文字（mock 3段階目の `#passkey-name` maxlength 60に合わせた）。制御文字・書式文字（Cf＝ゼロ幅・双方向制御を含む）・行/段落区切り・私用領域・未割当・不正なサロゲートは拒否する。不正な名前ではchallengeを消費しない。

**名前変更（`rename`、2026-12-31追加）：** `POST /api/account/passkeys/rename`、本文は `{ref, name}`。`name` は上の規則（`NormalizeName`）で検査し、`ref` は一覧で返す不透明な参照。本人のパスキーだけを対象にし、他人の `ref`・存在しない `ref` は一律404。名前以外（Credential・作成日時）は変えず、再認証は求めない（名前は認証の根拠でないため）。完了の通知・メールは出さない。UIは、マイアカウントのパスキー一覧の行で「名前を変更」→入力→保存。

## 暫定値（正本で未確定。確定したら `PasskeyAdditionOptions` だけを変える）

`JoinOptions`・`LoginAttemptStore.Lifetime` とは共有しない。

| 値 | 暫定 |
|---|---|
| 追加手続き全体の期限（再認証から。再送で延びない） | 15分 |
| メール確認後に作成操作できる時間（全体期限を超えない） | 5分 |
| 再認証・削除のchallenge／証明の有効期間 | 5分（一回限り） |
| 確認メールの再送 | 1回の追加につき3回まで・最短60秒間隔（メモリ上・再起動で戻る） |
| レート制限 | IP別 1分60回（`sem-account-passkey`）、ユーザー別 1分30回（認証後） |

作成challengeの有効期間は `RegistrationUntil` に従う（確認+5分、全体期限が先ならそこまで）。`PasskeyAdditions` に専用の列が無いため。

## 暗号検証の境界

- 作成（attestation）は既存の `IPasskeyEnrollment` を再利用する。assertionは新設の `IPasskeyReauthentication`。既定は標準Identityの `PerformPasskeyAssertionAsync` を呼ぶ `IdentityPasskeyReauthentication`（成功時に署名カウンターを `AddOrUpdatePasskeyAsync` で更新する。`PasskeySignInAsync` は使わない＝セッションを発行しない）。UVは `IdentityPasskeyOptions.UserVerificationRequirement=required` に加えて結果の `IsUserVerified` も確認する。
- 固定結果の実装は `tests/Sem.AccountPasskey.Checks` だけにあり、製品assemblyには無い。DI既定が標準Identity実装であることを検査する。

## 検査

`dotnet run --project tests/Sem.AccountPasskey.Checks -c Release`（合成データ・一時SQLite・loopback HTTPS・記録用メール送信器・偽の時計）。

**実暗号検証（署名・challenge・Origin・RP）はこの検査では固定結果の差し替え境界で代替している。実暗号検証はPR②の仮想認証器（CDP）で確認する。**

## 範囲外・未実装

- **監査（Audits）へは書かない**（WP14の後続）。追加・削除の通知メールが当面の利用者向け痕跡。
- **鍵を削除しても既存セッションは失効しない**（SecurityStampも更新しない）。stamp更新の要否は要件未確認。
- 名前変更（上記）。
- 再送の回数・間隔、ユーザー別のレート制限はプロセス内で保持する。複数replica構成にする場合は共有ストアが別途必要。
- 期限切れ・取消済みの `PasskeyAdditions` 行の掃除は未実装（`PasskeyDeletionProofs` は同じユーザーの `delete-begin` 時に期限切れ行を削除する）。

## PR②でやること（実施済み：[画面接続と検証](../ui/ACCOUNT-PASSKEY-CONNECTION.ja.md)）

- ProductUIのアカウント画面（パスキー一覧・追加3段階・削除確認）をmockへ接続し、模擬の成功・localStorageを使わない。`state` の `ref` を削除に使う。メールのリンク（`#/account/passkeys?addition=…`）は開いただけでは確認せず、**ボタン操作で `add-confirm`** を呼ぶ。
- 標準のWebAuthn API（`navigator.credentials.get`／`create`）とCDP仮想認証器による実暗号のブラウザー検査、製品ホストでのend-to-end。
- 実SMTP・実メール到達の確認はユーザー作業。
