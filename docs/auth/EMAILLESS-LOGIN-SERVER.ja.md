# メールなしログイン：サーバー（PR①）

## 位置づけ

要件F02・T04「利用済み端末でメール入力なしにログインを試行できるようにする」の**サーバー側だけ**。設計は PR #316（`docs/auth/EMAILLESS-LOGIN-DESIGN.ja.md`、案S）に従う。UI（製品JS・conditional UI・明示ボタン）はPR②以降で（conditional UIは [画面接続](../ui/EMAILLESS-LOGIN-CONNECTION.ja.md)）、このPRでは**ユーザーから使える画面はまだ無い**（固定mock・`ProductUI` は不変）。実認証の明示モードだけで有効（`MapSemNativeAuthentication`）。既定のdemoには経路が無い。

## 追加した契約

- `POST /api/auth/passkey-options`：本文は空のオブジェクト `{}` だけ（余分な項目・配列・文字列・重複・不正JSONは固定400）。HTTP境界は `login-options` と同じ（POST限定・query禁止・JSON厳格・4KiB・Origin完全一致・標準CSRF）。入力は読み取らず応答へ返さない。
- `SignInManager.MakePasskeyRequestOptionsAsync(null)` で `allowCredentials` が空のoptionsを作る。**ユーザーを検索しないので、応答（状態・項目・長さ）はアカウントの有無に依存しない**。応答は no-store。
- 署名の送信は既存の `login` をそのまま使う（`{credential}`）。credential IDからのユーザー解決と `userHandle` の欠落・不一致の拒否は標準基盤が行う。独自の暗号検証・照合は足していない。失効・SecurityStamp・無効化・メール未確認の確認も既存の処理のまま。
- 失敗は既存と同じ固定本文（credential不明・userHandle欠落／不一致・署名不正・UVなし・Origin／RP不一致・無効化・削除済み・再送を応答で区別しない）。診断（`SEM_LOGIN_BOUNDARY`）は固定語の段階・理由だけ（`action=passkey-options stage=options-issued reason=discoverable`／`options-rejected reason=capacity`）。credential ID・userHandle・メール・Cookie値・challengeはログへ出さない。時刻は `TimeProvider` だけ。
- メール指定（`login-options`→`login`）の流量・容量・失敗本文は変えていない。応答の形だけ、宛先の有無・状態に依存しないよう変更した（[LOGIN-OPTIONS-NO-ENUMERATION](LOGIN-OPTIONS-NO-ENUMERATION.ja.md)）。

## 容量と流量（メール指定と区画を分ける）

メールなしoptionsは誰でも条件なしに発行できるため、台帳（`LoginAttemptStore`）を埋める攻撃を想定する。値は**暫定**（確定時は定数／`DiscoverableLoginOptions` だけを変える）。

| 区画 | 内容 | 値（暫定） |
|---|---|---|
| メール指定の同時保留 | 従来どおり | 4096件・5分・一回限り（変更なし） |
| メールなしの同時保留（総量） | メール指定と別に数える。満杯でもメール指定は発行できる（逆も同じ） | 2048件 |
| メールなしの同時保留（IP別） | 接続元IPのハッシュで数える | 8件 |
| 置き換え | 同じブラウザーが直前のメールなし試行のCookieを提示すると、その試行を置き換える（開いたままの画面が枠を占有し続けない）。別IPのトークン・メール指定のトークンは追い出せない | — |
| 流量 | `sem-native-login-discoverable`：IP別・待ち行列なし。`/api/auth/csrf`・`login`・`login-options` の区画（`sem-native-login`、毎分60）とは数えない | 毎分20回 |

満杯・上限超過は固定の429（本文は固定）。複数replicaでは台帳が共有されない制約は従来と同じ（[NATIVE-FOUNDATION](NATIVE-FOUNDATION.ja.md)）。

## 仮決定（利用者の判断待ちを仮に置いたもの）

- 新規登録の `ResidentKeyRequirement` は `"required"`（利用者判断 Q14 で確定。下記「新規登録のdiscoverable必須」）。
- 明示ボタン・端末の目印（localStorage）・Signal APIはこのPRに含めない（メール指定経路の存在漏えい対策は別PRで実施済み：[LOGIN-OPTIONS-NO-ENUMERATION](LOGIN-OPTIONS-NO-ENUMERATION.ja.md)）。
- 個別の鍵削除で既存セッションを失効させる変更は含めない（現行どおり。メールなしに限らない別判断）。

## 新規登録のdiscoverable必須（Q14・確定）

- `AuthenticationPipeline.cs` の標準 `IdentityPasskeyOptions` に `ResidentKeyRequirement = "required"` を追加した（`ServerDomain`・`UserVerificationRequirement="required"` と並ぶ3つ目）。登録optionsは `authenticatorSelection.residentKey="required"`・`requireResidentKey=true` になる。
- 新しい鍵を作る全経路（招待登録・アカウントのパスキー追加・復旧完了・特権初期設定）は、同じ `IPasskeyEnrollment` → 標準 `SignInManager.MakePasskeyCreationOptionsAsync` を通るため、この1設定が全経路に効く。独自実装・経路ごとの上書きは無い。ブラウザー側（`ProductUI` の登録JS）は `parseCreationOptionsFromJSON` へそのまま渡しており、`authenticatorSelection` を上書き・無視しない。
- discoverableな鍵を作れない認証器（記憶領域の小さい一部のセキュリティキー等）は、以後は登録できない（意図した仕様。メールなしログインを確実にするため）。
- **既存の鍵は影響を受けない**。設定は新規作成時だけに効き、既存の鍵の認証・メール指定ログインは従来どおり。再登録を促す案内は出さない。
- 検査：`tests/Sem.Authentication.Checks/Program.cs`（実標準基盤の登録optionsが `residentKey="required"`・`requireResidentKey=true`・UV必須）。各登録経路の合成ホストの検査（`Sem.Join`・`Sem.AccountPasskey`・`Sem.PasskeyRecovery.Complete`・`Sem.PrivilegedSetup`・`Sem.HostEmergency`）の模擬optionsも同じ形に揃えた。ブラウザー検査の仮想認証器はすべて `hasResidentKey:true`（discoverableを作れる）。

## 検査

- `tests/Sem.Authentication.Checks/EmaillessLogin.cs`（`dotnet run --project tests/Sem.Authentication.Checks -c Release` に含まれる）：実HTTPSの合成ホスト・標準Identity・テスト用のソフトウェア認証器（ES256）。署名・challenge・Origin・RP・UV・userHandleは**標準基盤が実際に検証する**。確認する点：
  - 空の `allowCredentials` のoptions→署名→`login`→セッション（標準基盤がcredential IDからユーザーを解決。.NET 10.0.15で通ることを確認）。
  - 複数アカウント（それぞれの鍵がそれぞれのユーザーになる）。
  - discoverable（userHandleあり）は通り、非discoverable相当（userHandle欠落・空）・他人の／改変したuserHandle・未登録の鍵・署名／authenticatorData改変・UVなし・Origin／RP／type違い・別challengeは拒否され、**応答は共通**。メール指定なら欠落したuserHandleでも従来どおり入れる（従来経路の不変）。
  - 削除済みの鍵・無効化・メール未確認の拒否、SecurityStamp変更後の既存セッション拒否、ログアウトの失効、復旧後の新しい鍵。
  - 再送・別ブラウザーへの転用の拒否、メール指定とメールなしの交互発行は後勝ち。
  - 境界（GET・query・非JSON・Origin・CSRF・余分／不正な本文・4KiB超）と入力の非反映、no-store。
  - 試行台帳の区画・総量・IP別・置き換え・期限、流量の区画（毎分20回・csrf／メール指定と独立）、ログに秘密を出さないこと。
- `scripts/authentication-source-checks.py`：配線・区画・ログ／時刻の静的検査。

**自動検査で確かめていないこと**（人の受入・実機）：ブラウザー／OSのアカウント選択・conditional UI・実在の認証器（同期パスキー・セキュリティキー・近接端末）・既存のブラウザー検査（CDP仮想認証器）への追加・公開応答。ソフトウェア認証器で通ったことを「既存端末で使える」根拠にしない。
