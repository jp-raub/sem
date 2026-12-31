# イベント単位ロールバックの実行（T57 PR③）：詳細設計の追補

**状態：設計案（未実装）。** この文書だけを追加した。コード・migration・`model-provenance.json`・`migration-classes.json`・workflow・固定mockは変更していない。実DB・鍵・volume・実バックアップ領域には触れていない。

正本は [イベント単位のバックアップとロールバック：設計案](EVENT-BACKUP-ROLLBACK-DESIGN.ja.md)（以下「正本」）。この文書は正本の6・7・8・9・10・11・13・14章のうち **PR③（ロールバックの実行）** を、実装者が迷わない粒度へ詳しくしたもの。正本と食い違う箇所は、この文書の該当節に「正本を上書き」と書いた。

凡例：**【確定】**＝利用者の回答。**【事実】**＝コードで確認した内容（ファイル:行）。**【案】**＝この追補の提案。**【私の判断】**＝要件の範囲内で設計者が決めたこと（覆せる）。**【未確認】**＝確かめていないこと。**【推測】**＝根拠はあるが確かめていないこと。

## 0. 確定した回答（正本15章の推奨を上書きする）

| # | 回答【確定】 | PR③への影響 |
|---|---|---|
| Q24 | **A**：受付・QR・当日進行は戻さない | 【事実】PR①の分類どおり（`src/Sem.Hosting/EventSnapshotCatalog.cs:30,42-43`）。PR③で変更なし |
| Q25 | **A**：手動スナップショットは作成から180日・件数上限なし | 【事実】PR②で実装済み（`EventSnapshotStore.cs:141-153`）。直前の退避（prerb）も同じ180日にする【私の判断】（4.3） |
| Q26 | **B**：任意通知Pushの全体スイッチがOFFでも、ロールバックの知らせのPushは**強制で送る**。通知に「オプトアウトを無視して送っている」旨を明記する | 実装はPR⑤。PR③では保存に必要な項目だけ先に決める（8章） |
| Q27 | **A**：migration前のスナップショットは戻せない（一覧に理由） | 【事実】一覧の `restorable`・プレビューの `incompatible` は実装済み（`EventSnapshotService.cs:105-106`、`EventRollbackPreview.cs:41-42`）。実行でも同じ判定をトランザクション内でもう一度行う（4.2） |
| Q28 | **B**：ロールバック実行のたびに**パスキーの再認証（UV必須）**を求める | 3章（最も慎重に設計） |

## 1. PR①②の実装から確かめた事実

| 項目 | 内容 | 根拠 |
|---|---|---|
| スナップショットID | **32桁**の小文字16進＝`sha256(ディレクトリ名 + "|" + eventId)` の先頭32桁。**正本10.1の「length=64」を上書き**（列の長さは32） | `src/Sem.Hosting/EventSnapshotStore.cs:22-23`、`EventSnapshotService.cs:65` |
| 一覧・検索の対象 | `event-auto-*`／`event-manual-*` だけ。`event-prerb-*` の名前形式・種類はまだ無い | `EventSnapshotStore.cs:61,82,110`、`BackupRunner.cs:31-32` |
| `SnapshotMeta` の列 | `Schema, EventId, Kind, CreatedAt, SourceName, Migrations, RowCounts, ActorId, Reason`。**`StateFingerprint` 列は無い**（正本4.3と違う） | `EventSnapshotWriter.cs:193` |
| 手動取得 | `backup.lock` を取り、`WriteManualAsync`（稼働中DBを読み取り専用で ATTACH）→検証→`verified.json`→180日の保持 | `EventSnapshotStore.cs:141-154`、`EventSnapshotWriter.cs:99-141` |
| ロック | `BackupRunner.TryLock` は `internal`（Sem.Hosting 内からだけ呼べる） | `BackupRunner.cs:123` |
| プレビュー | 接続の `main`＝**スナップショット**、`src`＝**稼働中DB（読み取り専用ATTACH）**。1つの読み取りトランザクションで比べる。何も書かない | `EventRollbackPreview.cs:33-40` |
| 指紋 | `previewFingerprint = sha256(snapshotId \n StateFingerprint \n (userId|change|changeHash)… \n counts)`（64桁）。利用者の `key = sha256(previewFingerprint|userId)` の先頭32桁、`changeHash` は64桁 | `EventRollbackPreview.cs:54,59-62,67` |
| 状態の指紋 | `StateFingerprint` は `src` スキーマ固定で書かれている（`pragma_table_info($t,'src')`、`src."<表>"`） | `EventRollbackPreview.cs:146-177` |
| 対象表の条件 | `EventQuestionAnswers` の条件に **`src."EventQuestions"` が直書き**されている | `EventSnapshotCatalog.cs:22` |
| 権限 | 通常セッション・有効・メール確認済み・SecurityStamp一致・失効なし、かつ全体管理者または担当管理者。外れたら同じ `NotFound` | `EventSnapshotService.cs:89-99` |
| HTTP境界 | 順序：本文（`JsonPostBoundary`）→セッション（401／403）→利用者別流量（429）→権限（404）→入力（400）。本文上限 2KiB。IP別は `EventCreationEndpoints.Policy` | `EventSnapshotEndpoints.cs:18,37-46,102-117` |
| 流量の設定 | `EventSnapshotReadUserPermitLimit=30`、`EventSnapshotManualUserPermitLimit=5`、`EventRollbackPreviewUserPermitLimit=6`、窓1分 | `src/Sem.Web/Runtime/EventCreationEndpoints.cs:90-97` |
| 監査ラベル | `EventSnapshotTaken` は `EventAuditReader.ActionLabels` に**まだ無い**（「その他の操作」と表示される） | `EventAuditReader.cs:25-` を grep |

## 2. 全体の流れ（PR③の範囲）

```
画面（PR④）                     サーバー
1. プレビュー取得  ───────────▶ POST /api/ui/events/{id}/rollback-previews   （PR②・既存）
2. 1人ずつチェック・理由入力（画面だけ）
3. 実行を押す：operationId を生成
4. 再認証のoptions ───────────▶ POST /api/ui/events/{id}/rollback-reauth-options （新設）
                                {operationId, snapshotId, previewFingerprint}
                 ◀─────────── {options（本人の鍵だけ・UV必須）, expiresAt}
5. navigator.credentials.get（パスキー・UV）
6. 実行            ───────────▶ POST /api/ui/events/{id}/rollbacks          （新設）
                                {operationId, snapshotId, previewFingerprint, reason, checks[], credential}
                 ◀─────────── 200 {state:"completed", rollback:{…, notification:{state:"not-connected"}}}
```

## 3. パスキー再認証（Q28=B）

### 3.1 既存で再利用できるもの【事実】

| 部品 | 内容 | 根拠 |
|---|---|---|
| `IPasskeyReauthentication` | `CreateOptionsAsync(user)`＝本人の登録済み鍵だけを許可したUV必須のoptions。`VerifyAsync(credentialJson)`＝標準Identityの `PerformPasskeyAssertionAsync`（challenge・Origin・RP・署名・UVの検証）→成功時に署名カウンターを `AddOrUpdatePasskeyAsync` で保存。**セッションは発行しない**（`PasskeySignInAsync` を使わない）。結果は `(Succeeded, UserId, UserVerified, CredentialId)` | `src/Sem.Authentication/PasskeyReauthentication.cs:13-35` |
| DI既定 | `IdentityPasskeyReauthentication`（Scoped） | `AuthenticationPipeline.cs:50` |
| UV必須の設定 | `IdentityPasskeyOptions.UserVerificationRequirement = "required"`、`ResidentKeyRequirement = "required"` | `AuthenticationPipeline.cs:94-100` |
| challengeの取り出し | `AccountPasskeyService.ChallengeOf(optionsJson)`・`TryReadChallenge(credential, out challenge)`（`internal`。Sem.Web には `InternalsVisibleTo` がある） | `AccountPasskeyService.cs:107-118`、`Sem.Authentication.csproj`（`InternalsVisibleTo Include="Sem.Web"`） |
| **最も近い前例**：メール送信設定の再認証 | `reauth-options`（用途 `draft`／`activate`／`rollback`）で options を発行し、challenge を**用途・セッションに束縛したハッシュ**として `EmailTickets` に保存（接頭辞 `msr:`・5分・未使用の上限10件・期限切れ／使用済みは発行時に掃除）。実行要求の本文に `credential`（assertion JSON）を同梱し、`ConsumeReauthAsync` が **①ハッシュ一致・未使用・期限内の行を条件付きUPDATEで `Used=1`（1行だけ）→②`VerifyAsync`→③`Succeeded && UserVerified && UserId == session.UserId`**。どこで外れても理由を区別せず `reauthentication`（400） | `MailSettingsService.cs:66-68,82,174-205`、`MailSettingsEndpoints.cs:22,160-164,241-244,359-378` |
| 冪等の前例 | 同じ `operationId` の再送は**再認証を消費する前に**照合し、保存済みの結果を返す | `MailSettingsService.cs:219-222,413-415` |
| セッション | `AccountPasskeySession(UserId, SessionHash, Stamp)`。Sem.Web からは `ProfileEditEndpoints.Session(c)`（通常セッション以外は401／403） | `AccountPasskeyService.cs:17`、`ProfileEditEndpoints.cs:67-74` |
| 検査用の固定結果 | `FixedReauth`（発行したchallengeだけを成功にし、`NotUserVerified`・`WrongUser` を切り替えられる）。製品assemblyには置かない | `tests/Sem.MailSettings.Checks/Harness.cs:28-46,152` |
| 標準Identityでの検査 | ソフトウェア認証器 `SoftAuthenticator`（ES256、UVフラグを切り替えられる）と、`IUserPasskeyStore.AddOrUpdatePasskeyAsync` で合成の鍵を直接登録する検査ホスト | `tests/Sem.Authentication.Checks/EmaillessLogin.cs:330-357,444-474,517-518` |
| ブラウザーでの前例 | 仮想認証器（`WebAuthn.addVirtualAuthenticator`、`setUserVerified`）で再認証を通す検査 | `scripts/account-passkey-browser.cjs:64,78`、`scripts/mail-settings-browser.cjs`（`reauth-options` を使用） |

### 3.2 既存の制約・食い違い【事実】

1. **`IPasskeyReauthentication` は `src/Sem.Authentication/` の外で参照できない**。`scripts/authentication-source-checks.py:83,145` が `src` 全体を走査し、それ以外の場所にこの名前があると失敗する。→ ロールバック用の再認証の処理は **Sem.Authentication に置き**、Sem.Web（`EventSnapshotService` 側）はそれを呼ぶだけにする。
2. `IdentityPasskeyReauthentication.VerifyAsync` は成功時に `UserManager.AddOrUpdatePasskeyAsync` で **DBへ書く**（`PasskeyReauthentication.cs:32`）。→ ロールバックの `BEGIN IMMEDIATE`（別接続）を開く**前に**再認証を終えること。逆順にすると同じプロセス内で書込みロックを待ち合う。
3. 正本の6.1は再認証を含まない（Q5は「求めない」推奨だった）。**Q28=Bで上書き**。
4. 依頼文の流れ（options→検証→**トークン発行**→実行で消費）と、既存の前例（options→**実行要求に credential を同梱**して消費・検証）は段数が違う。3.3で前例に合わせる判断をした。
5. 【推測】標準Identityはassertionの状態（options・対象ユーザー）を一時Cookieに保存する（`docs/auth/EMAILLESS-LOGIN-DESIGN.ja.md:42`）。同じブラウザーで別のoptions（例：メール設定の再認証）を取ると後勝ちになり、先のoptionsでの検証は失敗する＝安全側。

### 3.3 方式の選択【私の判断】

**一段方式（前例どおり）**：options の challenge 自体を「一度きり・短時間・対象に束縛したトークン」として扱い、実行要求の本文に `credential` を同梱して、実行の直前に消費・検証する。別のトークンは発行しない。

| 観点 | 一段（採用） | 二段（検証→別トークン発行→実行で消費） |
|---|---|---|
| 新しい秘密値 | 無し（challengeはハッシュだけ保存。前例と同じ） | 持ち歩くbearerトークンが増える（漏れたら期限内は使える） |
| 束縛 | challengeのハッシュに 用途・セッション・イベント・snapshotId・previewFingerprint・operationId を入れる（3.5） | トークン側に同じ束縛を持たせる必要 |
| 検証と実行の間隔 | 同じ要求の中（数百ms） | 往復1回ぶん空く |
| `409 changed` のとき | 再プレビュー→新しい指紋で再認証し直し | トークンは指紋に束縛されるので同じく使えない＝利点なし |
| 前例・検査資産 | `MailSettingsService` と `FixedReauth` をそのまま流用 | 新規 |

### 3.4 新設するもの【案】

**Sem.Authentication に1クラス（新設）**：`BoundActionReauthentication`（Scoped。`AuthenticationPipeline` で登録）と専用の調整値 `BoundActionReauthenticationOptions`（他フローと共有しない。前例：`authentication-source-checks.py:141`）。

```csharp
// 公開面（案）。値は応答・ログ・例外へ出さない。
public enum BoundReauthStatus { Ok, Rejected, Throttled }
public sealed class BoundActionReauthentication(ApplicationDbContext db, IPasskeyReauthentication reauthentication,
    TimeProvider clock, IOptions<BoundActionReauthenticationOptions> options)
{
    // 本人の鍵だけ・UV必須の options を作り、challenge を束縛ハッシュとして EmailTickets に保存（Id 接頭辞 "arq:"）。
    public Task<(BoundReauthStatus Status, string? OptionsJson, DateTimeOffset ExpiresAt)> IssueAsync(
        AccountPasskeySession s, string purpose, string binding, CancellationToken ct);
    // credential から challenge を読む→束縛ハッシュ一致・未使用・期限内・本人の行を条件付きUPDATEで Used=1（1行のときだけ続行）
    // →VerifyAsync→Succeeded && UserVerified && UserId == s.UserId。どこで外れても false（理由は区別しない）。
    public Task<bool> ConsumeAsync(AccountPasskeySession s, string purpose, string binding, string credential, CancellationToken ct);
}
public sealed class BoundActionReauthenticationOptions
{
    public TimeSpan ChallengeLifetime { get; set; } = TimeSpan.FromMinutes(5);
    public int MaxOutstandingChallenges { get; set; } = 5;   // 利用者ごと・用途を問わず
}
```

- `purpose` は固定語（PR③では `"event-rollback"` だけを受け付ける。他は `ArgumentException`）。
- 束縛ハッシュ：`AuthenticationSession.Hash("bound-reauth:" + JSON配列[purpose, s.SessionHash, binding, challenge])`。区切り文字の衝突を避けるため**JSON配列で直列化**してからハッシュする（イベントIDは任意文字列のため）。
- `IssueAsync` は本人が有効・メール確認済み・stamp一致であることを確かめてから発行（前例：`AccountPasskeyService.LoadOwnerAsync`）。発行は BEGIN IMMEDIATE の中で「この利用者の `arq:` の期限切れ・使用済みを削除→未使用の件数が上限なら `Throttled`→追加」（前例：`MailSettingsService.cs:179-190`）。
- **保存：新しい表は作らない**。既存の `EmailTickets`（`Id, UserId, Hash, Expires, Used`、`Hash` は一意索引。`Models/Runtime/Models.cs:12`、`ApplicationDbContext.cs:569`）に、接頭辞 `arq:` の行として置く。`EmailTickets` は PR①の分類で対象外（`EventSnapshotCatalog.cs:48`）なのでロールバックで戻らない。→ **再認証のためのmigrationは不要**。
- 管理権限（担当・全体管理者）の判定はこのクラスでは行わない。呼び出し側（Sem.Web）が発行前・消費前・トランザクション内で行う。

**Sem.Web 側**：`EventSnapshotService` に `RollbackReauthOptionsAsync` と `RollbackAsync` を足し（または同じ名前空間の `EventRollbackService` を新設）、束縛 `binding` を作る：

```
binding = sha256hex( JSON配列["event-rollback/v1", eventId, snapshotId, previewFingerprint, operationId] )
```

操作者は `purpose` と `SessionHash`・`UserId` 側で束縛される（3.6-2）。

### 3.5 再認証の options API【案】

`POST /api/ui/events/{id}/rollback-reauth-options`

- 本文：`{ "operationId": GUID(36字), "snapshotId": 32桁16進, "previewFingerprint": 64桁16進 }`（ちょうどこの3項目。余分・重複・欠落・型違いは400 `body`／項目名の固定コード）。
- 順序：クエリ文字列→400／`JsonPostBoundary.ReadAsync`（POST・上限2KiB・Content-Type・Origin完全一致・X-CSRF-TOKEN＋Antiforgery）→セッション（401／403）→利用者別流量 `event-rollback-reauth`（429）→**権限（404）**→入力（400）→実行APIの有効化設定（4.11。無効なら404）→`BackupSettings` 未登録なら 503 `disabled`→再認証の失敗ロック（3.7。429 `reauth-locked`）→`IssueAsync`。
- 200：`{ options: <navigator.credentials.get に渡すJSON>, expiresAt }`。no-store。options の `allowCredentials` は**操作者本人の鍵だけ**（前例と同じ。他人の鍵IDは出ない）。
- スナップショットの存在・指紋の一致はここでは確かめない（実行で確かめる）。束縛に入っているので、別の対象には使えない。

### 3.6 消費と検証（実行APIの中）【案】

実行API（4.2）の手順7で `ConsumeAsync(s, "event-rollback", binding, credential)` を呼ぶ。`binding` は**URLのイベントIDと本文の値から作り直す**ので、次のすり替えはハッシュが合わず通らない。

| 脅威 | 対策 | 確かめる検査（7章） |
|---|---|---|
| 1. リプレイ（同じassertionの再送） | 条件付きUPDATE `Used=0 → 1` が1行のときだけ続行。2回目は0行で拒否。標準Identity側もchallenge状態を照合 | R-3 |
| 2. 他操作への流用 | 束縛に 用途・セッション・イベントID・snapshotId・previewFingerprint・operationId を含む。メール設定の `msr:` とは用途・接頭辞・ハッシュの前置きが違う | R-4〜R-7 |
| 3. 他人のパスキー | options は本人の鍵だけを許可。検証後に `verified.UserId == s.UserId` を要求 | R-9 |
| 4. UVなし | 標準設定の `required` に加え `verified.UserVerified` を要求 | R-8 |
| 5. 別セッション・盗まれたassertion | 束縛に `SessionHash` を含む。セッションが失効・stamp変更なら入口で401 | R-10 |
| 6. 並行（同じcredentialの同時2要求） | 1つだけが消費に成功。もう一方は 400 `reauthentication`。画面は同じ `operationId` で結果を取り直せる（4.8の冪等） | R-11 |
| 7. 期限切れ | `Expires > now`（5分）。偽の時計で検査 | R-12 |
| 8. 総当たり・連続失敗 | 3.7の失敗ロック＋利用者別流量 | R-13 |
| 9. 消費後に実行が失敗 | 再認証は使い切り（再利用させない）。`changed`・`busy` 等なら再プレビュー・再認証からやり直す | R-14 |
| 10. 秘密値の漏えい | `credential`・challenge・束縛・ハッシュ・理由を応答・ログ・監査・例外本文へ出さない。`ToString()` を伏せた入力型（前例：`MailSettingsDraftInput`） | R-15 |

### 3.7 失敗時の流量制限【私の判断】

- 利用者別の窓（既存の `AccountPasskeyUserLimiter`、窓1分）：options `event-rollback-reauth` は **10回／分**、実行 `event-rollback-run` は **3回／分**。
- 再認証の失敗（`ConsumeAsync` が false の全部）を利用者ごとに数え、**15分に5回**で、その後15分は options・実行とも 429 `reauth-locked`（残り回数・解除時刻は返さない）。メモリ上・有界の固定窓（前例の型：`MailSettingsLimiter`、`MailSettingsService.cs:515-520`）。再起動で消えてよい（上限が緩むだけ）。
- IP別は既存の `EventCreationEndpoints.Policy`。
- 調整値は `EventAdminOptions` に足す：`EventRollbackReauthUserPermitLimit=10`、`EventRollbackRunUserPermitLimit=3`、`EventRollbackReauthFailureLimit=5`、`EventRollbackReauthFailureWindow=15分`。**検査ハーネスの緩い上限の一覧**（`tests/Sem.EventAdmin.Checks/Harness.cs` の `Configure<EventAdminOptions>`）にも足すこと。

### 3.8 再認証の未確認

- 【未確認】`UserManager.AddOrUpdatePasskeyAsync` が SecurityStamp を変えないこと。変えるなら再認証直後の権限の再確認（stamp一致）が必ず失敗する。既存のメール設定・パスキー追加も「検証→stamp一致の確認」の順で、仮想認証器のブラウザー検査（`account-passkey-browser.cjs`・`mail-settings-browser.cjs`）が通っている【推測：変えない】。③aの標準Identity検査（R-16）で確かめる。
- 【未確認】パスキーを1本も持たない管理者（例：特権の初期設定直後）。options の `allowCredentials` が空になり、どの鍵で応答しても `UserId` 不一致で拒否される＝実行できない（安全側）。画面の文言はPR④。

## 4. ロールバックの実行 `POST /api/ui/events/{id}/rollbacks`

### 4.1 本文と入力検査【案】

```json
{
  "operationId": "GUID 36字（小文字・D形式・空GUID不可）",
  "snapshotId": "32桁の小文字16進",
  "previewFingerprint": "64桁の小文字16進",
  "reason": "前後空白を除いて1〜200コードポイント",
  "checks": [ { "key": "32桁16進", "changeHash": "64桁16進" } ],
  "credential": "navigator.credentials.get の結果のJSON文字列（1〜50,000字）"
}
```

- ちょうどこの6項目（余分・重複・欠落・型違いは400 `body`）。`reason` は PR②と同じ検査（`SiteSettingsEditRules.Clean`、`EnumerateRunes` で1〜200。`EventSnapshotService.cs:43-58`）。
- `checks`：配列、要素はちょうど `{key, changeHash}`、形式違いは400 `checks`、`key` の重複は400 `checks`、要素数は **最大2000**（超えたら400 `checks`）【私の判断】。影響ユーザーが2000人を超えるイベントは実行できない（409 `too-many-users`）。
- `credential`：文字列・1〜50,000字（前例：`MailSettingsRules.MaxCredentialLength`）。中身の形式検査は `ConsumeAsync` に任せる（失敗は400 `reauthentication`）。
- 本文上限：**512 KiB**（2000件×約120バイト＋credential）【私の判断】。新しい定数 `EventSnapshotEndpoints.RollbackBodyLimit`。

### 4.2 処理の順序【案】

番号の順に行い、外れたらその場で返す（それより後は何もしない）。

| # | 段階 | 失敗時 |
|---|---|---|
| 1 | クエリ文字列なし／`JsonPostBoundary.ReadAsync`（CSRF・Origin・上限512KiB・厳格JSON） | 400 |
| 2 | 通常セッション | 401／限定Cookieは403 |
| 3 | 利用者別流量 `event-rollback-run` | 429 |
| 4 | **権限**（`AuthorizeAsync`。入力検査より先） | 404（非管理者・他イベントの担当・不明イベントは同じ本文） |
| 5 | 入力検査（4.1） | 400＋固定コード |
| 6 | 実行APIの有効化（4.11）／`BackupSettings` | 404／503 `disabled` |
| 7 | **冪等の事前照合**（4.8）：同じ操作者・同じ `operationId` の記録があれば、同じ内容なら保存済みの結果（`replayed:true`）、違えば409 `operationId`。**ここでは再認証を消費しない** | 200（再送）／409 |
| 8 | 失敗ロック（3.7） | 429 `reauth-locked` |
| 9 | **再認証の消費・検証**（3.6）。成功してから先へ進む（ファイル作成・ロックの取得は再認証の後だけ） | 400 `reauthentication`（失敗を数える） |
| 10 | スナップショットを探す（`event-auto/manual/prerb` のどれか。別イベント・不明は null） | 404（4の本文と同じ） |
| 11 | `backup.lock` を取る（終わりまで保持。保持が元のファイルを消せず、他のロールバック・手動取得・日次と直列になる） | 409 `busy` |
| 12 | `verified.json` の sha256 照合（`VerifyFile`） | 500 `verify` |
| 13 | 対象の表の形の一致（Q27を改訂。migration一覧の完全一致は見ない。保管の列がすべて稼働中にあり、主キーが同じで、稼働中にだけある列は省略できる〔NULL可・既定値あり〕こと。戻すときは共通の列だけを書き、増えた列は現在の値・既定値のままにする） | 409 `incompatible`（「取ったあとに保存の形が変わったため戻せません」） |
| 13a | 古い版で取った保管：取ったあとに増えた設定の表（`EventSnapshotCatalog.MayBeAbsent`＝今は `EventCheckinItems`）が保管に無ければ、その表に触れず今のまま残して戻せる。参加登録・キャンセル待ちなどの表が無い保管は戻さない | 409 `incompatible` |
| 14 | **読み取りだけの事前照合**：既存の `EventRollbackPreview.Compute` で指紋を作り直し、本文の `previewFingerprint` と比べる【私の判断。正本6.1に追加】。不一致なら退避ファイルを作らずに返す（無駄な prerb を減らす） | 409 `changed` |
| 15 | **直前の退避**（4.3）を作り検証する | 500＋段階の固定語（`space`／`copy`／`verify`／`mark`／`remnant-limit`） |
| 16 | 専用接続を開き、対象スナップショットを `snap`、退避を `pre` として**読み取り専用でATTACH**（トランザクションの外。SQLiteはトランザクション中のATTACHを拒む） | 500 `failed` |
| 17 | `BEGIN IMMEDIATE`（4.4） | 409 `busy`（`SQLITE_BUSY` が5秒続いた場合） |
| 17-1 | 権限の再確認（4と同じ条件をSQLで） | 404 |
| 17-2 | 冪等の再照合（7と同じ。同じ `operationId` の同時要求） | 200（再送）／409 |
| 17-3 | 影響一覧を `main`（稼働中）と `snap` から**作り直し**、`previewFingerprint` 一致 | 409 `changed` |
| 17-4 | `StateFingerprint(pre) == StateFingerprint(main)`（退避が今の状態そのものであること） | 409 `changed` |
| 17-5 | 影響ユーザー数 ≤ 2000 | 409 `too-many-users` |
| 17-6 | `checks` の `key` 集合が影響一覧の全員と過不足なく一致し、各 `changeHash` が一致（正本7.3） | 400 `checks` |
| 17-7 | `PRAGMA defer_foreign_keys = ON` | — |
| 17-8 | 表ごとの置き換え（4.6）と版（4.7） | 409 `conflict`（一意・CHECK違反） |
| 17-9 | `EventRollbackOperations`・`EventRollbackAffectedUsers`・`Audits` を挿入（5章・6.1） | 500 `failed` |
| 17-10 | `PRAGMA foreign_key_check` が空 | 409 `conflict` |
| 17-11 | `COMMIT` | 409 `conflict`（FK）／500 `failed` |
| 18 | `DETACH`、接続を閉じる。ロック中に prerb の保持（180日）を適用し、ロックを放す | 失敗しても今回の成功は取り消さない |
| 19 | 応答（4.10） | — |

17-3〜17-6 のどれで外れても、トランザクションは `ROLLBACK`、DBは何も変わらない。退避ファイル（15）は残り、一覧に「直前の退避」として出る（保持で消える）【正本6.1-5-3どおり】。

### 4.3 直前の退避 `event-prerb-*`（Sem.Hosting の追加）【案】

- 名前：`BackupNames.EventPrerb = ^event-prerb-[0-9]{8}T[0-9]{9}-[0-9a-f]{32}\z`（手動と同じ形）。既存の `IsBackupName`・`IsRestorableName`・`CountRemnants` には**含めない**（全体の一覧・復元・残骸の数に影響させない。PR①と同じ方針）。
- 書き出し：`EventSnapshotWriter.WriteManualAsync` を `kind`（`manual`／`prerb`）引数つきに一般化するか、`WritePreRollbackAsync` を足す。`SnapshotMeta.Kind="prerb"`、`ActorId`＝操作者、`Reason`＝ロールバックの理由（全体の復元でDBが戻っても理由がファイルに残るため。正本4.3）。`verified.json` の `kind="event-prerb"`。
- **ロックは呼び出し側（実行）が保持したまま**書く（`TakeManualAsync` は自分でロックを取るので使わない）。新しい `EventRollbackRunner`（Sem.Hosting。`TryLock` が `internal` のため）に「ロック→検証→事前照合→退避→トランザクション（コールバック）→保持」をまとめる。
- 一覧・検索：`EventSnapshotStore.List`／`Find`／`Read` が `EventPrerb` も対象にし、`Read` の種類の検査を `auto|manual|prerb` に広げる（名前形式と `Kind` の対応も確かめる）。一覧の `kind` に `"prerb"` が加わる。理由は手動と同じく表示する【私の判断】。
- 保持：`BackupRetention.ApplyEventPrerb`（作成から180日・最新1件は残す。`ApplyEventManual` と同じ規則）、残骸の数は `CountEventRemnants(root, BackupNames.EventPrerb)` で別枠（上限3）。
- 退避の対象を選んで実行すれば、ロールバックを元に戻せる（同じ手順・同じ確認・同じ再認証）。

### 4.4 接続とトランザクション【案】

- EFの `DbContext` の接続は使わず、**専用の `SqliteConnection`** を開く：`DataSource = new Uri(liveDb).AbsoluteUri`（file: URI。ATTACH の `?mode=ro` を有効にするため。前例：`EventSnapshotWriter.cs:161-169`）、`Mode=ReadWrite`、`ForeignKeys=true`、`DefaultTimeout=5`、`Pooling=false`。`liveDb` は `EventSnapshotService.LiveDb()`（`EventSnapshotService.cs:101`）。
- 【未確認】EFの既定の接続文字列（`Data Source=<path>`）では URI が有効でない可能性があり、その接続で `ATTACH 'file:…?mode=ro'` を実行すると URI がファイル名として扱われる危険がある。**専用接続を必須**とする理由。
- トランザクション内のSQLは全て**パラメーター付き**。表名・列名は `EventSnapshotCatalog.Included` と `pragma_table_info` から得たものだけを `"…"` で囲んで使い、入力値を文字列連結しない。
- 監査・操作記録の挿入も同じ接続・同じトランザクションの生SQLで行う（EFの別接続を混ぜない）【私の判断】。

### 4.5 プレビュー計算の再利用（Sem.Hosting のリファクタ）【案】

- `EventRollbackPreview` の本体を、**接続・トランザクション・2つのスキーマ名を受け取る形**に分ける：`ComputeOn(SqliteConnection c, SqliteTransaction tx, string liveSchema, string snapSchema, string snapshotId, string eventId)`。既存の `Compute(entry, liveDb, eventId)` は `liveSchema="src"`, `snapSchema="main"` で呼ぶ薄い入口として残す（PR②の結果を変えない）。
- `StateFingerprint(c, tx, schema, eventId)` も同様にスキーマ名を引数にする（`pre` と `main` の両方で使う）。
- `EventSnapshotCatalog` の `Where` の `src.` 直書き（`:22`）を、スキーマを差し替えられる形（例：`WhereFor(string schema)`）にする。`EventSnapshotWriter`（`:189`）は `WhereFor("src")` を使う。
- **同じ状態から、プレビュー経路と実行経路で `previewFingerprint`・`key`・`changeHash` が一字一句同じになること**を検査で固定する（7章 E-2）。

### 4.6 表ごとの置き換え規則【案】

正本6.2を具体化する。列の一覧は `pragma_table_info('<表>','main')` から取り、`snap` 側の列一覧（名前・順序）が完全一致することを確かめてから使う（migration一致を確かめていても念のため。違えば500 `failed`）。

| 順 | 表 | 規則 |
|---|---|---|
| 1 | `SessionEvents` | 主キーで1行を **UPDATE**（全列を `snap` の値に。`RowVersion` は4.7）。`REPLACE`・削除→挿入はしない（`Phases`・`EventAdmins`・`EventHeaderImages` が Cascade：`ApplicationDbContext.cs:436,453,561`） |
| 2 | `Phases` | ①このイベントの現在の行を全て `IsActive=0` に（有効フェーズの一意索引 `:454` を先に外す）②`snap` の行を UPSERT（`INSERT … ON CONFLICT("Id") DO UPDATE SET 全列=excluded`）③`snap` に無い行は `DeletedAt=現在時刻(ISO)`, `IsActive=0`（物理削除しない。`RegistrationOperations` が (EventId, PhaseId) で Restrict 参照：`:503`。CHECK `CK_Phases_Active`：`:450`） |
| 3 | `EventPartDefinitions` | ①`snap` に無い行を先に論理削除（名前の一意索引は `DeletedAt IS NULL` だけ：`:468`）②UPSERT |
| 4 | `Songs` | 余剰を論理削除→UPSERT（`TimeParts`・`SongParts` が参照：`:538,555`） |
| 5 | `TimeParts` | 余剰を論理削除→UPSERT。**注意**：`SongId` の一意索引は論理削除の行も含む（`:539`）。衝突したら 409 `conflict` で全体を巻き戻す（起きうるかは【未確認】。検査 E-9 で確かめ、起きうるなら別PRで規則を足す）【私の判断】 |
| 6 | `SongParts` | UPSERT＋余剰は**物理削除**（参照するFKが無い） |
| 7 | `EventShorteningPolicies` | 全置換（このイベントの行を削除→`snap` を挿入）。`TimeParts` へ Restrict（`:532`）だが TimeParts は論理削除なので満たす |
| 8 | `EventQuestions` | 余剰を論理削除→UPSERT（`EventQuestionAnswers` が Restrict：`:477`） |
| 9 | `EventQuestionAnswers` | このイベントの設問の分を全置換 |
| 10 | `EventSpectators` | 全置換 |
| 11 | `EventParticipantStates` | 全置換（版は4.7） |
| 12 | `EventComments` | 全置換 |
| 13 | `EventPushRules` | 全置換（版は4.7）。**`ArmedAt`／`ArmedProgressVersion` は戻さない**：戻した行が `Enabled=1` なら `ArmedAt=現在時刻`・`ArmedProgressVersion=現在の進行の RowVersion（行が無ければ0）`、`Enabled=0` なら両方NULL【私の判断。正本を上書き】。進行（`EventProgressStates`）はQ24で戻らないため、古い「有効化した時点の進行の版」を戻すと、有効化前の過去の進行が送信対象になりうる（モデルの注記「Explicit arming alone does not … make historical dormant entries sendable」`Models/Core/EventPushRules.cs`、有効化の記録の仕方 `EventPushRuleService.cs:121,130`）。【未確認】送信側の判定の詳細は実装時に `NotificationWorker` の該当箇所で確かめる |
| 14 | `EventHeaderImages` | 全置換 |
| 15 | `EventThemePreferences` | 全置換（版は4.7）。`ThemeId` は `ThemeCatalogEntries` へ Restrict（`:626-627`）。スナップショット後にテーマが消えていればFK違反→409 `conflict` |

- 表ごとの件数（挿入・更新・論理削除・物理削除）を数え、`ResultJson` に入れる（利用者IDは入れない）。
- 利用者表への FK（`SongParts.AssignedUserId` など）は、利用者が削除されない（正本2章の grep）ので満たされる。停止中の利用者の行も戻す（正本6.4）。

### 4.7 版（RowVersion／Version）【案】

正本6.3の「`max(現在, スナップショット) + 1`」を、SQLで次のように実現する。

- `BEGIN IMMEDIATE` の直後（置き換えの前）に、対象5表（`SessionEvents.RowVersion`、`SongParts.RowVersion`、`EventParticipantStates.RowVersion`、`EventPushRules.Version`、`EventThemePreferences.RowVersion`）の**現在の版**を一時表（`CREATE TEMP TABLE rb_versions(tbl, key, v)`。トランザクション内で作れる）に退避する。
- 置き換え後、各行の版を `max(coalesce(退避した現在の版, 0), snapの版) + 1` に更新する。CHECKの下限（`SongParts >= 0`・`EventPushRules > 0`・`EventThemePreferences >= 0` 等：`:292,491,631`）は常に満たす。
- 結果：ロールバック前に開いていた画面からの保存は、既存の版不一致（409）で弾かれる（ABA防止）。
- 残る危険：物理削除されていた行（例：空き枠の `SongParts`。削除は未割当の枠だけ：`EventTimetableEditService.cs:647`）を戻すと、`snap+1` が過去の値と重なりうる。未割当の枠の保存は `AssignedUserId IS NULL` 条件付きなので実害は小さい【推測】。

### 4.8 冪等（operationId）【案】

- 記録のID：`Id = "erb:" + sha256hex(JSON配列[操作者ID, eventId, operationId])`（68字）。`Audits.Id` も同じ値（接頭辞 `erb:` は既存の `esn:`・`msa:` 等と重ならない）。
- 要求の正規形のハッシュ：`RequestHash = sha256hex(JSON配列[snapshotId, previewFingerprint, reason, checks を key の昇順に並べた [key, changeHash] の配列])`。`credential` は含めない（毎回変わるため）。
- 照合：同じ `Id` の行があり、`ActorId` が操作者で `RequestHash` が一致 → 保存済みの `ResultJson` から応答を作り `replayed:true`（再認証は求めない・消費しない。前例どおり）。一致しない → 409 `operationId`。
- 照合は4.2の7（事前）と17-2（トランザクション内）の2回。トランザクション内の照合で、同時に届いた同じ要求の二重実行を防ぐ。

### 4.9 失敗時の巻き戻し【案】

- 17の途中のどの失敗（例外・一意／CHECK違反・FK違反・検査の不一致）も `ROLLBACK` し、DBは実行前と一致する（検査 E-10 で全表の指紋を比べる）。
- `SqliteException` の制約違反（`SQLITE_CONSTRAINT`）は 409 `conflict`、それ以外は500 `failed`。**例外本文・SQL・パス・表名・値は応答・ログへ出さない**。
- `ROLLBACK` の後も `DETACH`・接続のクローズ・ロックの解放は `finally` で必ず行う。
- 要求の中断（`RequestAborted`）：17以降は中断を無視して最後まで行う（`CancellationToken.None`。前例：`EventSnapshotService.cs:158,169`）。半端に止めない。

### 4.10 応答【案】

200（成功・再送とも同じ形）：

```json
{
  "state": "completed",
  "replayed": false,
  "rollback": {
    "operationId": "…（本文の値）",
    "at": 1781000000,
    "snapshot": { "snapshotId": "…32桁", "kind": "auto|manual|prerb", "at": 1780900000 },
    "preRollback": { "snapshotId": "…32桁", "at": 1781000000 },
    "affectedUsers": 3,
    "counts": { "users": 3, "answersChangedUsers": 1, "commentsAdded": 0, "commentsRemoved": 2, "commentsChanged": 0, "songsAdded": 0, "songsRemoved": 1 },
    "notification": { "state": "not-connected" }
  }
}
```

- `notification.state` は PR③では**常に `"not-connected"`**（影響0人でも同じ）。画面（PR④）は「お知らせは未接続のため送られていません」と表示し、送信済みに見せない。PR⑤で `"queued"`／`"not-required"` を足す。
- エラーは `{error: 固定文, code: 固定語}`：400 `body`／`operationId`／`snapshotId`／`previewFingerprint`／`reason`／`checks`／`credential`／`reauthentication`、401、403、404、409 `busy`／`operationId`／`changed`／`incompatible`／`conflict`／`too-many-users`、429 `throttled`／`reauth-locked`、503 `disabled`／`unavailable`、500 `failed`／`space`／`copy`／`verify`／`mark`／`remnant-limit`。応答は no-store。

### 4.11 通知が無い期間の扱い【私の判断】

R6（知らせの強制送信）はPR⑤まで満たせない。PR③〜⑤の間に本番でロールバックできてしまうと「戻したが知らせない」状態が生じるため、`EventAdminOptions.EventRollbackExecuteEnabled`（**既定 false**）を足し、false の間は `rollback-reauth-options` と `rollbacks` が**イベント不明と同じ404**を返す（存在を出さない）。検査ハーネスだけが true にする。PR⑤で既定を true にする（その時点で画面PR④も統合）。正本14章の「④は⑤の後」に加えた安全弁。

## 5. 新しい保存モデル（migration）

**migrationは1本**（`AddEventRollbackOperations`）。表の追加だけで、既存の表・列・行・索引・CHECK・FKは変えない。再認証の保存は `EmailTickets` を使うので表を足さない（3.4）。

### 5.1 `EventRollbackOperations`（実行1回＝1行）【案】

| 列 | 型 | 制約 |
|---|---|---|
| `Id` | TEXT PK | `length("Id")=68 AND substr("Id",1,4)='erb:'` |
| `EventId` | TEXT NOT NULL | FK `SessionEvents(Id)` Restrict |
| `ActorId` | TEXT NOT NULL | FK `AspNetUsers(Id)` Restrict |
| `RequestHash` | TEXT NOT NULL | `length=64` |
| `SnapshotId` | TEXT NOT NULL | `length=32`（**正本10.1の64を上書き**） |
| `SnapshotKind` | TEXT NOT NULL | `IN ('auto','manual','prerb')` |
| `SnapshotAt` | INTEGER NOT NULL | `>= 0`（UNIX秒） |
| `PreRollbackSnapshotId` | TEXT NOT NULL | `length=32` |
| `PreRollbackAt` | INTEGER NOT NULL | `>= 0` |
| `PreviewFingerprint` | TEXT NOT NULL | `length=64` |
| `Reason` | TEXT NOT NULL | `length("Reason") BETWEEN 1 AND 200`（SQLiteの `length` は文字数。サービス側で前後空白除去・制御文字拒否済み） |
| `AffectedUsers` | INTEGER NOT NULL | `>= 0` |
| `NotificationState` | TEXT NOT NULL 既定 `'Unconnected'` | `IN ('Unconnected','Queued','NotRequired')`（PR⑤の値まで先に入れる。SQLiteではCHECKの変更が表の作り直しになるため） |
| `AcceptedAt` | INTEGER NOT NULL | `>= 0` |
| `ResultJson` | TEXT NOT NULL | `json_valid("ResultJson") AND length("ResultJson") <= 16384`（前例：`CK_RegistrationOperations_Result`、`ApplicationDbContext.cs:506`）。表ごとの件数と counts だけ（利用者ID・名前・理由は入れない） |

索引：`IX_EventRollbackOperations_EventId_AcceptedAt`（履歴の表示用）、`IX_EventRollbackOperations_ActorId`（FK）。

### 5.2 `EventRollbackAffectedUsers`（参加登録が変わった人）【案】

PR⑤の宛先と、結果画面の「人ごとの通知状況」に使う。**PR③で作る**のは、実行時点の影響一覧（トランザクション内で作り直したもの）をここでしか確定できないため。

| 列 | 型 | 制約 |
|---|---|---|
| `OperationId` | TEXT NOT NULL | FK `EventRollbackOperations(Id)` Restrict。PK の一部 |
| `UserId` | TEXT NOT NULL | FK `AspNetUsers(Id)` Restrict。PK の一部 |
| `Change` | TEXT NOT NULL | `IN ('added','removed','changed')` |
| `UserStatus` | TEXT NOT NULL | `IN ('active','disabled')`（実行時点の `Enabled`。コミットできた時点で利用者は存在する＝`missing` は入らない） |
| `ChangeHash` | TEXT NOT NULL | `length=64` |
| `NoticeState` | TEXT NOT NULL 既定 `'Pending'` | `IN ('Pending','Skipped','Queued')`。PR③では「有効かつメール確認済み」→`Pending`、それ以外→`Skipped`。PR⑤が `Queued` にする |

PK：`(OperationId, UserId)`。索引：`IX_EventRollbackAffectedUsers_UserId`（FK）。

保持：両表とも削除しない（操作記録。`RegistrationOperations` と同じく保持日数削除の対象外【事実】`NotificationWorker.Retention.cs:12`）。利用者IDとイベントの結びつきという個人情報を含むので、DB・バックアップと同じ扱い。

### 5.3 既存コードへの追加

- `EventSnapshotCatalog.Excluded` に2表を足す（理由：「ロールバックの操作記録。戻すと冪等キーと履歴が壊れる」）。足さないと分類の網羅検査（`Unclassified`）が落ちる。
- モデルは既存の `Models/Core/CoreModels.cs` に2クラスを足す（前例：`AddMailSettings` が同じファイルへ足した）。新しいモデルファイルを作ると `model-provenance.json` の `entries` に項目が要る。
- `BackupRestorer.Adjust`：PR③では変更不要（送信待ちを持たない）。PR⑤で送信表を足すときに取消を足す。

### 5.4 `/sem-migration` の手順（この環境で実行できる形）【案】

禁止（`.claude/skills/sem-migration/SKILL.md`）：適用済みmigration・`model-provenance.json` の既存の由来を変えない。`*.Designer.cs`・`ApplicationDbContextModelSnapshot.cs` は**読まない・手で編集しない**（生成物。差分は `git diff --numstat` と `grep` の該当行だけで確かめる）。実DBへ適用しない。

1. **環境**【事実】`~/.dotnet/tools/dotnet-ef` は 10.0.16。`DOTNET_ROOT` が無いと起動できない（この環境で `DOTNET_ROOT=$HOME/.dotnet ~/.dotnet/tools/dotnet-ef --version` が `10.0.16` を返すことを確認した）。
   ```sh
   export DOTNET_ROOT=$HOME/.dotnet PATH=$HOME/.dotnet:$HOME/.dotnet/tools:$PATH
   ```
2. **モデル**：`CoreModels.cs` に `EventRollbackOperation`・`EventRollbackAffectedUser` を足し、`ApplicationDbContext` に `DbSet` と `OnModelCreating`（PK・FK Restrict・CHECK・索引・既定値）を足す。CHECK名は `CK_EventRollbackOperations_*`／`CK_EventRollbackAffectedUsers_*`。
3. **一時の設計時プロジェクト**（リポジトリの外。前例：`docs/storage/FOUNDATION.ja.md:155`「Identity スキーマ Version3 を渡す一時の設計時ファクトリー（リポジトリには入れない）」）：
   ```sh
   S=<セッションのscratchpad>/sem-ef-design
   dotnet new console -o "$S" -n SemEfDesign
   dotnet add "$S" reference /home/riscurred/dev/sem/src/Sem.Storage/Sem.Storage.csproj
   dotnet add "$S" package Microsoft.EntityFrameworkCore.Design --version 10.0.16
   ```
   `"$S"/DesignFactory.cs`（案。【未確認】前例のファイルはリポジトリに残っていないため、この形での生成は実装時に確かめる）：
   ```csharp
   using Microsoft.AspNetCore.Identity;
   using Microsoft.EntityFrameworkCore;
   using Microsoft.EntityFrameworkCore.Design;
   using Microsoft.Extensions.DependencyInjection;
   using Sem.Web.Data;
   public sealed class DesignFactory : IDesignTimeDbContextFactory<ApplicationDbContext>
   {
       public ApplicationDbContext CreateDbContext(string[] args)
       {
           var services = new ServiceCollection();
           services.Configure<IdentityOptions>(o => o.Stores.SchemaVersion = IdentitySchemaVersions.Version3); // 製品と同じ（AuthenticationPipeline.cs:91）
           var options = new DbContextOptionsBuilder<ApplicationDbContext>()
               .UseSqlite("Data Source=" + Path.Combine(Path.GetTempPath(), "sem-ef-design-unused.db")) // 生成では開かない
               .UseApplicationServiceProvider(services.BuildServiceProvider()).Options;
           return new ApplicationDbContext(options);
       }
   }
   ```
4. **生成**（リポジトリのルートで）：
   ```sh
   set -o pipefail; dotnet ef migrations add AddEventRollbackOperations \
     --project src/Sem.Storage --startup-project "$S" --context ApplicationDbContext \
     --output-dir Data/Migrations 2>&1 | tail -n 40
   ```
   生成後の確認：①新しい `<ID>_AddEventRollbackOperations.cs` の `Up()` が `CreateTable` 2つと `CreateIndex` だけで、`DropTable`・`AlterColumn`・`Sql(`・`AspNet*` の変更が無い（`grep`）②`git diff --numstat src/Sem.Storage/Data/Migrations/ApplicationDbContextModelSnapshot.cs` の削除行数が0か極小（追加だけ）③既存のmigrationファイルが1つも変わっていない（`git status`）④`sem-ef-design-unused.db` が作られていない。Identity の passkey 表が snapshot から消えていたら Version3 が効いていない＝やり直す。
5. **`model-provenance.json`**（前例：PR #413 の差分）：
   - `entries` の `Models/Core/CoreModels.cs`：`models` に2クラス名を足し、`outputSha256` を更新。
   - `unchangedFiles`：`Data/ApplicationDbContext.cs`・`ApplicationDbContextModelSnapshot.cs` の `sha256` を更新し、新しい `.cs`・`.Designer.cs` の2項目を末尾に足す。
   - `migrationIds` の末尾に新IDを足す。
   - `postBaselineChanges` の末尾に `{migration, reason, added[], changedModelFiles: ["Models/Core/CoreModels.cs","Data/ApplicationDbContext.cs"], appliedMigrationsUnchanged: true}` を足す（理由：T57 PR③、表の追加だけ）。
6. **`src/Sem.Hosting/migration-classes.json`**：`python3 scripts/migration_class_lib.py <ID>` の出力（`kinds`・`rebuildTables`・`authSafe`・`sha256`）で末尾に項目を足す。区分は10章Q-Aの回答に従う（推奨 `manual`）。
7. **`scripts/storage-source-checks.py` の固定数**【事実：現行の値】：
   - `:21` `len(models) == 81` → **83**
   - `:26` `len(v['unchangedFiles']) == 105` → **107**
   - `:30` `len(ids) == 50` → **51**
   - 末尾からの位置 `ids[-k]` を全て1つずらす：`:44`（`ids[-6]`→`-7`、注記「後続のmigrationが6件」）、`:50,52`（`-5`→`-6`）、`:59,61`（`-4`→`-5`）、`:74,76`（`-3`→`-4`）、`:89,91`（`-2`→`-3`）
   - 新しいmigrationの検査ブロックを足す（表名・CHECK名・`ReferentialAction.Restrict`・`principalTable`、`Cascade`／`DropTable`／`AlterColumn`／`Sql(`／`AspNet` の不在、`Down()` の `DropTable` 2つ）
   - `:173` の完了メッセージの件数（81→83、50→51、105→107、台帳50→51）
8. **`tests/Sem.Storage.Checks/Program.cs`**：migration件数 `50`→`51`（全箇所。前例：PR #413 で7か所）、過去のmigrationの更新検査が「以後の追加」として新しい2表・索引・FKを除外するようにする（前例：`MailKeys`・`NotMail`・`NotMailFk`）、新しい専用の検査（直前の `AddDailyDigestHour` まで当てた合成DBを最新へ更新し、増えたのが2表と索引だけ・既存の表の行とFKが不変・各CHECKが範囲外を拒否・FKがRestrict）。
9. **`docs/storage/FOUNDATION.ja.md`** に節を足す（有効migration 51件、生成方法、検査、実DBへの適用は未実施）。
10. 検証：`python3 scripts/storage-source-checks.py`、`dotnet run --project tests/Sem.Storage.Checks -c Release`、`dotnet run --project tests/Sem.Hosting.Checks -c Release`（分類の網羅）、`/sem-verify` の保存基盤の一覧。

## 6. 監査・権限・CSRF・流量

### 6.1 監査【案】

- `Action = "EventRolledBack"`（定数は `EventSnapshotService.RolledBackAction`）、`Id`＝4.8の `erb:…`、`EntityId`＝イベントID、`ActorId`＝操作者、`At`＝実行時刻。**実行と同じコミット**。
- `Detail`（1〜1000字のCHECK）＝「ロールバック：<JSTの日時>（自動｜手動｜直前の退避）の時点へ；参加登録の変更 <N> 人」。**理由・名前・メール・内部ID・snapshotId・秘密値は書かない**（正本8章の「理由＝○○」を**上書き**。PR②の `EventSnapshotTaken` が理由を書かない前例：`EventSnapshotService.cs:76,83`）。理由の全文は `EventRollbackOperations.Reason` と退避ファイルの `SnapshotMeta.Reason` だけ。
- 表示：`EventAuditReader.ActionLabels` に `EventRolledBack`→「イベントのロールバック」と、PR②で漏れている `EventSnapshotTaken`→「スナップショットの取得」を足す（T56のイベント監査とT63の全体監査の両方に出る）。
- 再認証の失敗は監査に書かない（状態を変えないため。流量のメモリ上の計数だけ）【私の判断】。

### 6.2 権限【案】

- options・実行とも、入口で `AuthorizeAsync`（全体管理者または当該イベントの担当管理者。通常セッション・有効・メール確認済み・stamp一致・失効なし）。外れたら**同じ本文の404**（非管理者・他イベントの担当・存在しないイベント・別イベントの snapshotId・実行APIが無効）。未ログイン401、限定Cookie 403。
- 実行のトランザクション内（17-1）で同じ条件を再確認（途中で担当を外された・停止された場合は404で何も変えない）。

### 6.3 CSRF・流量・ログ【案】

- CSRF：両APIとも `JsonPostBoundary.ReadAsync`（POST限定・Content-Type・Origin完全一致・X-CSRF-TOKEN＋Antiforgery・厳格JSON）。
- 流量：3.7。IP別は `EventCreationEndpoints.Policy`。
- ログ：例外本文・SQL・パス・credential・challenge・理由・内部IDを出さない。出すなら固定語の段階だけ（前例：`MailSettingsEndpoints` の `SEM_MAIL_SETTINGS_BOUNDARY action stage reason`）。

## 7. 検証計画

### 7.1 .NET の検査（合成データ・一時SQLite・偽の時計・一時ディレクトリ・実HTTPS経路）【案】

再認証は2段で確かめる。**HTTP経路**は `tests/Sem.EventAdmin.Checks` に `EventRollbackChecks.cs` を足し、ハーネスの `services` 引数（`Harness.cs:65,89`）で検査用の固定結果 `FixedReauth`（`Sem.MailSettings.Checks` の型を写す。製品には置かない）を登録する。**標準Identityの暗号検証**は `tests/Sem.Authentication.Checks` に `BoundActionReauthentication` の検査を足し、既存の `SoftAuthenticator` と合成の鍵登録（`EmaillessLogin.cs:330-357,517-518`）で行う。

再認証（R）：

| ID | 観点 |
|---|---|
| R-1 | options：本人の鍵だけ・`userVerification=required`・no-store・未使用上限で429 |
| R-2 | 正しい options＋credential で実行が成功し、`EmailTickets` の該当行が `Used=1` |
| R-3 | 同じ credential の再送（別 operationId）は400 `reauthentication`、DB不変 |
| R-4〜R-7 | 束縛違い：別イベント・別 snapshotId・別 previewFingerprint・別 operationId で発行したoptionsでは400 |
| R-8 | `NotUserVerified` で400（固定結果）。標準Identity＋ソフトウェア認証器でUVビットなしが拒否（R-16と同じ検査ホスト） |
| R-9 | `WrongUser`（他人の鍵）で400 |
| R-10 | 別セッション（同じ利用者の別ログイン）で発行したoptionsでは400 |
| R-11 | 同じ credential の同時2要求で、成功は1つだけ |
| R-12 | 偽の時計で5分経過後は400 |
| R-13 | 失敗5回で429 `reauth-locked`（optionsも）、15分後に解除 |
| R-14 | 再認証成功の後に `changed` になった場合、同じ credential は使えない |
| R-15 | 応答・捕捉したログに credential・challenge・理由・ハッシュ・利用者ID・メールが出ない（番兵文字列） |
| R-16 | 標準Identity：ソフトウェア認証器の正しい署名で成功、署名改ざん・UVなし・他人の鍵・使用済みchallengeで失敗、SecurityStampが変わらない（3.8の未確認の確認） |
| R-17 | DI既定の `IPasskeyReauthentication` が標準Identity実装のまま（既存検査の維持）、`authentication-source-checks.py` が通る（境界がSem.Authenticationだけ） |

実行（E）：

| ID | 観点 |
|---|---|
| E-1 | 正常：戻した後の対象15表（論理削除の行を除く）がスナップショットと一致、対象外の表（操作記録・監査・EventAdmins・受付・QR・進行・EmailTickets）は不変、他イベントは不変、`foreign_key_check` が空 |
| E-2 | プレビュー経路と実行経路の `previewFingerprint`・`key`・`changeHash` が同じ状態で一致（4.5のリファクタの回帰） |
| E-3 | 直前の退避：`event-prerb-*` ができ、検証済み・中身が実行前の状態の指紋と一致、一覧に `kind:"prerb"` で出る、それを選んで戻すと元に戻る（往復で全表の指紋が一致） |
| E-4 | チェックの強制：不足・余分・重複・`changeHash` 違い・2001件で拒否し、DB不変 |
| E-5 | `changed`：プレビュー後に登録が変わると409（事前照合14で止まり、prerbが作られない）。トランザクション直前の変更（フックで差し込む）でも409、DB不変 |
| E-6 | 版：戻した5表の版が以前より大きい。ロールバック前の版での既存APIの保存が409 |
| E-7 | `EventPushRules`：戻した `Enabled=1` の行の `ArmedAt`・`ArmedProgressVersion` が実行時点の値 |
| E-8 | 冪等：同じ operationId・同じ内容の再送は `replayed:true`・再認証を消費しない・1回分しか変わらない。内容違いは409 `operationId` |
| E-9 | 一意索引の衝突（有効フェーズ・パート名・`TimeParts.SongId`）を合成で作り、409 `conflict`・DB不変 |
| E-10 | 途中失敗：各段階（置き換えの途中・監査の挿入・FK違反・テーマ削除済み）で例外／違反を注入し、DBの全表の指紋が実行前と一致、`EventRollbackOperations`・`Audits` が増えない |
| E-11 | 同時操作：実行中の別接続の登録が待たされてから成功（直列化）。`backup.lock` を他が持つと409 `busy` |
| E-12 | `incompatible`（保管にある列が稼働中に無い＝形の違うスナップショット。migrationが増えただけなら戻せる）・`verify`（改ざんしたファイル）・`disabled`（BackupSettingsなし） |
| E-13 | 権限：非管理者・他イベントの担当・不明イベント・別イベントの snapshotId・実行APIが無効、が同じ本文の404。限定Cookie 403、未ログイン401、CSRFなし400、権限が入力検査より先（非管理者に400を返さない） |
| E-14 | 監査：`EventRolledBack` の `Detail` に理由・名前・ID が無く、T56・T63の読取で日本語ラベル。`EventSnapshotTaken` のラベルも出る |
| E-15 | 応答：`notification.state = "not-connected"`、`EventRollbackOperations.NotificationState='Unconnected'`、`EventRollbackAffectedUsers` が影響一覧と一致し、停止中・未確認は `Skipped` |
| E-16 | 出力：応答・標準エラー・ログに パス・ディレクトリ名・メール・内部ID・理由・例外本文が出ない |
| E-17 | 分類の網羅（`Sem.Hosting.Checks`）：新しい2表が `Excluded` に分類済み |
| E-18 | 保存：`tests/Sem.Storage.Checks` の新migrationの検査（5.4-8） |

### 7.2 ローカル・CIでは確かめられないもの（実機）

| ID案 | 関連 | 期待する状態 | 回答の形 |
|---|---|---|---|
| V-T57-5 | 実パスキー（Q28） | 実機の管理者アカウントで、ロールバックの実行時に端末の生体認証／PINを求められ、拒否・キャンセルすると実行されない | 求められた／求められない、キャンセル時に実行されなかったか |
| V-T57-6 | 実パスキー（同期パスキー） | 別端末で同期されたパスキーでも再認証が通る | 端末の種類と結果 |

実メール・実Push（V-T57-2・3。正本13.3）はPR⑤の後。ブラウザー検査（仮想認証器で再認証を含む）はPR④。

## 8. Q26=B の通知（PR⑤で実装。PR③で決めておくこと）

【事実】任意通知のPushは、受付時に全体スイッチ（`ManualNotificationPushActivation`）がOFFなら何も作らず（`ManualPushPlanner.cs:38-44`）、**送信直前にも**スイッチと Epoch を再確認して抑止する（`NotificationWorker.cs:141-145`）。オプトアウトの無視は `PushMode=Forced` で既にある（`ManualPushPlanner.cs:48-54`）。

PR⑤への引き継ぎ【案】：

1. ロールバックの知らせは、受付時・送信直前の**両方**でスイッチを見ない経路が要る（今の任意通知の経路のままでは Q26=B を満たせない）。方式（任意通知の表に「スイッチ非依存」の印を足す／ロールバック専用のPush表を作る）はPR⑤で決める。VAPID未設定（`IPushSender` が無効）は越えられないので、「Push：送信できません（未設定）」と表示し成功に見せない。
2. Push・メール・受信箱の本文に、固定文で**「通知の設定でお知らせを受け取らない（オプトアウトの）設定にしていても、参加登録が変わったため、このお知らせは送っています」**を入れる。全体スイッチOFFのときも同じ文（理由を区別して書かない）【私の判断】。理由・操作者名は載せない（正本9.2）。
3. 管理者ごとの強制3回／24時間の制限は適用しない（正本9.2）。
4. 宛先は `EventRollbackAffectedUsers` の `NoticeState='Pending'` の行（PR③で確定済み）。送信時点で有効・メール確認済みを再確認する。
5. PR⑤は `EventRollbackOperations.NotificationState` を `Queued`／`NotRequired` に、`EventRollbackAffectedUsers.NoticeState` を `Queued` にする。PR⑤の送信表は `EventRollbackOperations(Id)` を FK で参照する（PR③の表に後から列を足さない）。
6. 4.11の `EventRollbackExecuteEnabled` の既定を true にするのはPR⑤（画面PR④と同時に統合）。

PR③で決める項目は5.1の `NotificationState` と5.2の表・`NoticeState` だけで、これ以上は先取りしない。

## 9. 実装者向けの手順とPRの分割

PR③をそのまま1本にすると、認証・保存・ファイル・トランザクションが混ざり大きすぎる。**3本に分ける**【私の判断】。

| PR | 内容 | migration | 依存 |
|---|---|---|---|
| **③a 再認証** | Sem.Authentication：`BoundActionReauthentication`＋`BoundActionReauthenticationOptions`（DI登録）。Sem.Web：`POST …/rollback-reauth-options`（`EventRollbackExecuteEnabled` が false なら404）、失敗ロック・流量の調整値。検査：R-1・R-12・R-13・R-15〜R-17（実行が無いので消費側は Sem.Authentication.Checks の検査用エンドポイント経由で確かめる）。`authentication-source-checks.py` に「`IPasskeyReauthentication` を新クラスが使う・`PasskeySignInAsync` を使わない・UV確認」を足す | **なし**（`EmailTickets` を再利用） | なし |
| **③b 保存モデル** | 5章のモデル・migration・provenance・分類台帳・`storage-source-checks.py`・`Sem.Storage.Checks`・FOUNDATION・`EventSnapshotCatalog.Excluded`。**どのコードも新表を読み書きしない**（前例：AddMailSettings ①） | **あり**（`AddEventRollbackOperations`） | なし（③aと並行可） |
| **③c 実行** | Sem.Hosting：`EventPrerb` の名前・書き出し・一覧・保持、プレビューのスキーマ引数化（4.5）、`EventRollbackRunner`（ロック・退避・トランザクション・置き換え・版）。Sem.Web：`POST …/rollbacks`、冪等、監査、ラベル。検査：R-2〜R-11・R-14、E-1〜E-17 | なし | ③a・③b |

各PRの手順（共通）：`claude/<トピック>` のブランチ→実装→対象の検査（`/sem-verify` の該当分＋上の検査）→PR（日本語・小さく）→必須CI全成功で自動マージ。③cの後に PR④（画面）、PR⑤（通知）。④は⑤の後に統合（正本14章）。

③c の実装順の目安：(1) `WhereFor`／`ComputeOn`／`StateFingerprint(schema)` のリファクタと E-2 →(2) prerb の名前・書き出し・一覧・保持と E-3 →(3) 置き換え規則と版（Sem.Hosting の単体検査を `Sem.Hosting.Checks` に）→(4) Sem.Web のサービス・エンドポイント・冪等・監査 →(5) 残りの E。

## 10. 利用者に確認が必要な点

| # | 質問 | 選択肢 | 推奨 |
|---|---|---|---|
| Q-A | 新しいmigration（表を2つ足すだけ）の**区分**をどうしますか？ | A：`manual`（これまでどおり。更新時に運用者が手動で適用する手順が要る）／B：`auto`（`migration_class_lib.py` が `auto` を出す場合だけ。起動時に適用前バックアップを取ってから自動で適用） | **A**。台帳の注記で「auto への変更は別承認」とされており（`migration-classes.json` の既存項目）、本番での最初の `auto` はこのPRに混ぜず、単独で確かめる方が安全。Bにすると更新の手間は減る |
| Q-B | **受付（チェックイン）済みの人の参加登録が消える**ロールバックをどう扱いますか？（Q24=Aで受付記録は戻らないため、「受付済みだが登録が無い」状態が生じうる） | A：実行できる（影響一覧に「受付済み」の印と件数を出し、管理者の確認に任せる）／B：受付済みの人の登録が消える場合は実行させない（409）／C：受付が1件でもあるイベントはロールバックさせない | **A**。当日の取り違え修正にも使えるようにしつつ、影響を見える化する。印の追加はプレビュー（PR②の応答）に項目を足すだけで、③cか④で行う |

## 11. 私の判断（確認不要・覆せる）

- 再認証は一段方式（challenge を束縛つきの使い切りトークンとして扱い、credential を実行要求に同梱）。別トークンは発行しない（3.3）。
- 再認証の保存は `EmailTickets`（接頭辞 `arq:`）を再利用し、表を足さない（3.4）。
- 束縛は 用途・セッション・イベントID・snapshotId・previewFingerprint・operationId。JSON配列で直列化してからハッシュ（3.4）。
- 失敗ロックは15分に5回、流量は options 10回／分・実行 3回／分（3.7）。
- 冪等の再送は再認証を求めない・消費しない（4.8。前例どおり）。
- 退避の前に読み取りだけの指紋照合を入れ、`changed` で無駄な退避を作らない（4.2-14）。
- `EventPushRules` の `ArmedAt`／`ArmedProgressVersion` は戻さず、実行時点で有効化したものとして記録し直す（4.6）。
- 監査の `Detail` に理由を書かない（6.1。正本8章を上書き）。再認証の失敗は監査しない。
- prerb の保持は手動と同じ180日、一覧で理由を手動と同じく表示（4.3）。
- 影響ユーザー2000人を上限、本文512KiB（4.1）。
- 通知が無い期間は実行APIを既定で無効（404）にする（4.11）。
- `EventRollbackAffectedUsers` を③で作り、`NotificationState`／`NoticeState` の値はPR⑤の分まで先にCHECKへ入れる（5章）。
- PRを③a・③b・③cの3本に分ける（9章）。

## 12. 未確認の事柄

- `AddOrUpdatePasskeyAsync` が SecurityStamp を変えないこと（3.8。R-16で確かめる）。
- EFの既定接続で file: URI の ATTACH が使えるか（使わない設計にした。4.4）。
- 一時の設計時ファクトリーの具体の形での `dotnet ef migrations add` の成功（5.4-3。前例は文書の記述だけ）。
- `TimeParts.SongId` の一意索引の衝突が実際に起こりうるか（4.6、E-9）。
- `EventPushRules` の有効化の値を送信側がどう使うかの詳細（4.6）。
- 退避の書き出しとロールバックのトランザクションが、稼働中の書込みを待たせる長さ（実装で計測）。
- 要件正本（Notion）のT57の記述。この文書は依頼文の確定回答・正本・リポジトリのコードだけを根拠にした。

## 13. 未実施の区別

この文書は設計の追補である。実装・.NETの検査・ブラウザー検査・CI・実機・実パスキー・実メール・実Push・実バックアップ領域・人の受入は**すべて未実施**。この文書を書くために実行したのは、ファイルの読取・`grep`・`git log`／`git show`（既存PRの差分の確認）と `dotnet-ef --version` の確認だけ。

## 14. 読んだ主なファイル

- `CLAUDE.md`、`.claude/skills/sem-migration/SKILL.md`、`.claude/skills/sem-verify/SKILL.md`（1-40行）
- `docs/runtime/EVENT-BACKUP-ROLLBACK-DESIGN.ja.md`（全文）、`docs/storage/FOUNDATION.ja.md`（grep と PR #413 の差分）、`docs/auth/EMAILLESS-LOGIN-DESIGN.ja.md`・`ACCOUNT-PASSKEYS.ja.md`・`EMAIL-CHANGE.ja.md`（grep）
- `src/Sem.Hosting/EventSnapshotCatalog.cs`、`EventSnapshotStore.cs`、`EventSnapshotWriter.cs`、`EventRollbackPreview.cs`（全文）、`BackupRunner.cs`・`BackupRetention.cs`（grep）、`ProductStorage.cs`（20-22行）
- `src/Sem.Web/Runtime/EventSnapshotEndpoints.cs`、`EventSnapshotService.cs`（全文）、`ProfileEditEndpoints.cs`（67-80行）、`EventCreationEndpoints.cs`（grep）、`EventAuditReader.cs`（20-30行）、`EventPushRuleService.cs`（grep）、`Delivery/ManualPushPlanner.cs`（1-80行）、`Delivery/NotificationWorker.cs`（grep）
- `src/Sem.Authentication/PasskeyReauthentication.cs`（全文）、`MailSettingsService.cs`（1-240・395-520行）、`MailSettingsEndpoints.cs`（1-330・359-378行）、`AccountPasskeyService.cs`（17-118・140-235行）、`AccountPasskeyEndpoints.cs`（grep）、`AccountPasskeyThrottle.cs`（37-50行）、`AuthenticationPipeline.cs`（1-120行）、`Sem.Authentication.csproj`
- `src/Sem.Storage/Data/ApplicationDbContext.cs`（FK・索引・CHECK の grep と 560-575行）、`Models/Runtime/Models.cs`（12行）、`Models/Core/EventPushRules.cs`、`Sem.Storage.csproj`
- `scripts/storage-source-checks.py`（全文）、`scripts/authentication-source-checks.py`（grep・78-86・140-147行）、`scripts/migration_class_lib.py`（grep）、`src/Sem.Hosting/migration-classes.json`（末尾2件）、`src/Sem.Storage/model-provenance.json`（構造と末尾）
- `tests/Sem.EventAdmin.Checks/Harness.cs`（55-175行）、`EventSnapshotChecks.cs`（1-60行）、`tests/Sem.MailSettings.Checks/Harness.cs`（25-60・149-178行）、`tests/Sem.Authentication.Checks/EmaillessLogin.cs`（grep・320-345行）、`scripts/account-passkey-browser.cjs`（grep）
- 読んでいないもの：`*.Designer.cs`、`ApplicationDbContextModelSnapshot.cs`、`wwwroot/qa/`、`wwwroot/*.md`

## 15. PR⑤の実装メモ（強制通知。設計からの具体化・食い違い）

【事実】実装したこと：実行トランザクションの `SAVEPOINT` の中で、受信箱（`Messages`）・強制Push（任意通知の表 `ManualNotificationOperation`／`Recipient`／`PushPreparation`／`PushDelivery` を、操作Id `mrb:` ＋ 64桁で再利用）・メール配信行（新表 `EventRollbackMails`）を作る。宛先は `EventRollbackAffectedUsers.NoticeState = 'Pending'`（実行時点で有効かつメール確認済み）の人だけで、積めたら `Queued`、`Pending` が0人なら操作記録を `NotRequired`。知らせの作成だけが失敗したら `SAVEPOINT` へ戻し、実行は成功のまま `Unconnected`／`Pending` を残す（応答の `notification.state` は `not-connected`）。実行が失敗すれば知らせも残らない。

- 強制Push：`ManualPushPlanner.AdmitRollbackAsync`（全体スイッチ・Epoch・Admission を見ない）と、`NotificationWorker` の送信直前の再確認での `mrb:` 判定だけを足した。任意通知（`AdmitAsync`・従来の再確認）の規則は変えていない。任意通知の履歴・強制回数の制限（24時間に3回）には `mrb:` の操作を数えない。
- 【私の判断】メール配信行は宛先・本文・件名を保存せず、送信時点の確認済みアドレスへ、固定文＋イベント名＋実行の日時（日本時間）＋オプトアウトを無視している旨だけで組み立てる。設計9.2の「現在の登録（曲・パート）」の列挙・「スナップショットの時刻」は本文に入れていない（個人の登録内容を保存・複製しないため。イベントのページで確認できる旨だけ案内する）。
- 【私の判断】メール・Pushは、送信時点で利用者が有効かつメール確認済みで、イベントが利用者に見える（`NotificationReader.IsVisible`）ことも再確認する。見えないイベントの名前は送らない。
- 【食い違い・制約】設計8章の「Pushの通知本文にオプトアウト無視の明記」：既存のPush送信はペイロードなし（`push-worker.js` の固定文「SEMからの通知があります」）のため、Push自体の表示には載せられない。明記は受信箱の本文とメール本文に入れた。Push本文への明記にはペイロード暗号化の追加が要る（未実施・別判断）。
- 【食い違い】設計10.2の `Change`・`ProtectedPayload` 列は持たない（本文を保存しないため）。代わりに `ChangedAt`（本文の日時）を持つ。
- 【私の判断】受信箱・Push・メールは1つの `SAVEPOINT` にまとめた（どれかが失敗したら全部積まない）。個別の失敗状態を持つ列が無い（`NotificationState` は `Unconnected`／`Queued`／`NotRequired` だけ）ため。
- `EventRollbackExecuteEnabled` の既定は false のまま（有効化・画面PR④との同時統合は運用の判断）。

