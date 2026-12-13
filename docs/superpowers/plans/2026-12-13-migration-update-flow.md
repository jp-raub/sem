# 更新時の migration の流れの見直し Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 更新で DB の変更があっても、追加系は自動で適用し、人の判断が要るときは起動ログのコードで Web から完結させ、`sem-cd` も自動で再開する。

**Architecture:** 静的検査（`scripts/migration_class_lib.py`）を許可一覧方式にして新しい migration の `auto` を検査が許す場合に限る。メンテナンスホスト（`MaintenanceHost`／`MaintenanceAdmin`）に `FirstSetupGate` を共用したコードのセッションを足し、DB を読まずに確かめて既存の保留画面・実行API へ通す。`sem-cd` は `migration-failed` を保留扱いにし、稼働中のイメージが候補と一致して ready なら自分で `blocked` を解く。適用前バックアップは検証後に新しい3件だけ残す。

**Tech Stack:** .NET 10（ASP.NET Core 最小ホスト・Data Protection・Antiforgery）、Python 3（静的検査・`sem-cd`）、Playwright 1.56.1（`*-browser.cjs`）。

**Spec:** `docs/runtime/MIGRATION-UPDATE-FLOW-REDESIGN.ja.md`（差分の元：`docs/runtime/MIGRATION-AUTOMATION-DESIGN.ja.md`、`docs/runtime/MIGRATION-WEB-CONNECTION.ja.md`）

## Global Constraints

- 1タスク＝1PR＝1ブランチ（`claude/<トピック>`）。main へ直接 push しない。ドラフト解除→自動マージ（必須CI 6ジョブ全成功）。
- **Task 5（適用前バックアップの保持）は、`class: "auto"` の migration を台帳へ初めて登録する前にマージする。** Task 1 の静的検査がこれを強制する（auto が1件でもあれば `BackupRetention.ApplyPreMigrate(` の存在を要求）。
- `src/Sem.Web/wwwroot/` は変更しない。新しい画面・JS は `src/Sem.Web/ProductUI/` だけに置く。
- 適用済み migration・`model-provenance.json`・`*.Designer.cs`・`ApplicationDbContextModelSnapshot.cs` を変更しない（読まない）。既存49件の `class` は `manual` のまま。
- 適用コアの自動適用条件（元の設計 A1〜A7）、適用の段階・バックアップの作成・復元の仕組みは変えない。旧イメージへの自動巻き戻しはしない。
- コードのログ行は `SEM_MAINTENANCE_CODE code=XXXX-XXXX-XXXX-XXXX generation=<n> expiresInMinutes=30`（受理 `SEM_MAINTENANCE_CODE_ACCEPTED generation=<n>`、失効 `SEM_MAINTENANCE_CODE_INVALIDATED generation=<n> reason=<expired|attempts|session-ended>`）。形式・期限・試行制限・再発行制限・セッション期限（無操作15分・絶対60分）は `FirstSetupGate` の既定値をそのまま使う。
- 監査の `ActorId` は固定 `maintenance-code`。Web 実行の条件（Origin 完全一致・CSRF・確認語・`pendingDigest`・試行2回・単一実行器）は現行のまま。
- `interrupted` と `ledger-mismatch` はコードのセッションでも CLI だけ。`SEM_SETUP_WEB=disabled` ではコードの経路を一切出さない。
- 応答・ログに秘密値・パス・例外本文・利用者情報を出さない。コードの平文はログの1行だけ。検証は合成データだけ（実DB・鍵・volume・docker・実機に触れない。`docker_updater_checks.py` は CI〔`cd-image.yml`〕だけ）。
- commit・PR・docs・コメントは日本語（識別子・固定語・外部エラー原文は英語のまま）。commit の末尾に指定の `Co-Authored-By`／`Claude-Session` 行、PR 本文の末尾に指定の行を付ける。
- 出力は `set -o pipefail; <コマンド> 2>&1 | tail -n 80` で末尾だけ読む。ブラウザー検査は Playwright 1.56.1 を `/tmp/sem-browser` に入れ `NODE_PATH=/tmp/sem-browser/node_modules` で実行する。
- 各PRの前後に Notion 台帳と「SEM 開発ダッシュボード」を更新する（実施／未実施・ローカル／CI／実機を混ぜない）。

## Review Focus

1. 信頼プロキシ越しの試行制限：NPM 経由で複数の端末がコードを誤っても、IP 別の制限（15分5回）が `X-Forwarded-For` の実際の接続元ごとに数えられ、他の端末を巻き込まないこと（Task 2 の `CodeRateLimitPerForwardedIp`）。
2. ログからの写し間違い：小文字・空白・ハイフン抜け・前後の改行付きで貼ったコードが受理されること（Task 2 の `CodeAcceptsNormalizedInput`）。
3. コンテナ再起動後の古い Cookie：再起動前のコードのセッション Cookie を持つブラウザーは、エラーではなくコード入力画面に戻り、新しいコードで入れること（Task 2 の `CodeSessionDoesNotSurviveRestart`、Task 3 の画面側）。
4. `sem-cd` の tick が適用中・一時的な 503 に当たったとき：`migration-applying` や接続失敗では何も書き換えず、次の tick で再判定すること（Task 4 の `test_resume_waits_while_applying_or_unreachable`）。
5. コードのセッションで適用した直後：画面が「適用しました」を出してから通常の画面へ移り、404 の誤表示やコード画面への逆戻りをしないこと（Task 3 の `migration-startup-browser.cjs` 6節）。

---

### Task 1: 分類の方針（許可一覧の静的検査・手順書・文書）

実行時のコード（`src/`）は変えない。

**Files:**
- Modify: `scripts/migration_class_lib.py`
- Modify: `scripts/storage-source-checks.py`（113〜122行の台帳検査、169行の要約文）
- Modify: `.claude/skills/sem-migration/SKILL.md`（手順 3a）
- Modify: `docs/storage/FOUNDATION.ja.md`（136〜148行の分類台帳の記述）
- Modify: `docs/runtime/MIGRATION-UPDATE-FLOW-REDESIGN.ja.md`（状態行に「Task 1 実装済み」を追記するだけ）

**Interfaces:**
- Produces（`scripts/migration_class_lib.py`）:
  - `FROZEN_MANUAL_LAST = '20261209172009_AddMailSettings'`（これ以前の ID は `manual` 固定）
  - `KNOWN_OPS: set[str]` ＝ `set(OP_KIND) | {'AddColumn', 'Sql', 'AddCheckConstraint', 'DropCheckConstraint'}`
  - `analyze_up(up_source, down_source='') -> dict`（返す鍵は現行と同じ `kinds`／`rebuildTables`／`authSafe`／`authTables`／`banned`）
  - `classify(analysis: dict) -> str`（`'auto'`／`'manual'`）
  - `check_policy(entries: list[dict]) -> list[str]`（空なら合格）
- Consumes: なし

- [ ] **Step 1: 失敗する負例を `selftest()` に足す**

```python
# 許可一覧：知らない操作は manual（現行は見落とす）
for up in ['migrationBuilder.RenameIndex(name: "IX_A", table: "T", newName: "IX_B");',
           'migrationBuilder.AlterTable(name: "T").Annotation("x", 1);',
           'migrationBuilder.EnsureSchema(name: "s");']:
    a = analyze_up(up)
    assert 'unlisted-op' in a['kinds'] and a['banned'] and classify(a) == 'manual', (up, a)
# 既存の表への一意 index は manual、同じ migration で作る表への一意 index と非一意 index は auto
uq_existing = 'migrationBuilder.CreateIndex(name: "IX", table: "T", column: "X", unique: true);'
a = analyze_up(uq_existing)
assert a['kinds'] == ['create-index'] and a['banned'] and classify(a) == 'manual', a
uq_created = ('migrationBuilder.CreateTable(name: "N", columns: table => new { }, constraints: table => { });'
              'migrationBuilder.CreateIndex(name: "IX", table: "N", column: "X", unique: true);')
assert classify(analyze_up(uq_created)) == 'auto'
assert classify(analyze_up('migrationBuilder.CreateIndex(name: "IX", table: "T", column: "X");')) == 'auto'
assert classify(analyze_up(ok_up)) == 'auto'
assert classify(analyze_up(auth_up)) == 'manual'
assert classify(analyze_up('')) == 'manual'  # kinds が空なら auto にしない
# 方針：凍結済みは manual、以後の auto は classify が auto のときだけ（manual はいつでも可）、autoCandidate は凍結済みだけ
frozen = {'id': FROZEN_MANUAL_LAST, 'class': 'auto'}
assert any('manual' in e for e in check_policy_with([frozen], {FROZEN_MANUAL_LAST: analyze_up(ok_up)}))
careful = {'id': '20991231000000_X', 'class': 'manual'}
assert check_policy_with([careful], {careful['id']: analyze_up(ok_up)}) == []
unsafe = {'id': '20991231000000_X', 'class': 'auto'}
assert any('検査結果' in e for e in check_policy_with([unsafe], {unsafe['id']: analyze_up(auth_up)}))
later_ok = {'id': '20991231000000_X', 'class': 'auto'}
assert check_policy_with([later_ok], {later_ok['id']: analyze_up(ok_up)}) == []
assert any('autoCandidate' in e for e in check_policy_with([dict(later_ok, autoCandidate=True)], {later_ok['id']: analyze_up(ok_up)}))
```

`check_policy_with(entries, analyses)` は selftest 用の内部関数（解析結果を引数で受ける版）。`check_policy(entries)` は `analyze_file(id)` を渡してこれを呼ぶ。

- [ ] **Step 2: 失敗を確かめる**

Run: `python3 scripts/migration_class_lib.py`
Expected: `NameError: name 'classify' is not defined`（または AssertionError）

- [ ] **Step 3: `analyze_up`・`classify`・`check_policy` を実装する**

- `analyze_up`：`ops` のうち `KNOWN_OPS` にないものがあれば `kinds` に `'unlisted-op'`、`banned` に `'<Op>(未許可の操作)'`。`CreateIndex` で `unique:\s*true` かつ `table` が同じ Up の `CreateTable` の名前でないものは `banned` に `'CreateIndex(unique・既存の表)'`（**`kinds` は変えない**。既存49件の `kinds` 宣言と一致させたまま検査を強めるため）。
- `classify`：`kinds` が空でなく `set(kinds) <= AUTO_KINDS` かつ `banned` が空かつ `authSafe` のときだけ `'auto'`。
- `check_entry` の auto 側の判定は `classify(analysis) != 'auto'` なら失敗、に置き換える（文言は現行の「禁止操作」「許可外」を残す）。
- `check_policy_with`：ID が `FROZEN_MANUAL_LAST` 以下で `class != 'manual'` → `'<id>: 既存分（〜AddMailSettings）は manual のまま'`。より後で `class == 'auto'` かつ `classify(a) != 'auto'` → `'<id>: class が検査結果（manual）と不一致'`（`manual` はいつでも可）。より後で `autoCandidate` を持つ → `'<id>: autoCandidate は既存分の記録だけ'`。
- `__main__`：表示する `class` を `classify(a)` にし、標準エラーの注記を「class は静的検査の結果。auto と書けるのはこれが auto のときだけ」に変える。

- [ ] **Step 4: 通ることを確かめる**

Run: `python3 scripts/migration_class_lib.py`
Expected: `migration分類の検査部品: セルフテスト合格`

- [ ] **Step 5: `scripts/storage-source-checks.py` を方針の検査へ置き換える**

120〜122行（全件 manual・`autoCandidate` 6件）を次の意味に置き換える：`assert not mcl.check_policy(ledger['migrations'])`、凍結済みの `autoCandidate` は従来どおり `AddNotificationPreferences` 以降の6件（記録として残す。`len(candidates) == 6` の表明は凍結済みの範囲に限定）、`auto` が1件でもあれば `'ApplyPreMigrate(' in (root/'src/Sem.Hosting/BackupRetention.cs').read_text()`（Task 5 前の auto 登録を止める）。169行の要約文の「全件manual」を「既存49件manual・以後の auto は検査が許す場合だけ」に変える。

- [ ] **Step 6: 手順書と文書を合わせる**

`.claude/skills/sem-migration/SKILL.md` の 3a：「`class` は既定 manual、auto はレビュー承認時だけ」を「`python3 scripts/migration_class_lib.py <ID>` が auto を出す場合だけ `auto` と書ける。慎重を期して `manual` にするのは可（許可一覧＝表の追加・NULL可／既定値ありの列追加・index〔既存の表への一意 index を除く〕・CHECK の追加／拡大だけ auto）。auto が初めて出るのは Task 5（適用前バックアップの保持）のマージ後に限る」に。`docs/storage/FOUNDATION.ja.md` の分類台帳の段落を同じ方針へ。

- [ ] **Step 7: 検査を通す**

Run: `set -o pipefail; python3 scripts/storage-source-checks.py 2>&1 | tail -n 20; for s in test-scope-checks browser-ci-checks mock-checks ui-inventory-checks authentication-source-checks; do python3 scripts/$s.py; done 2>&1 | tail -n 40`
Expected: 全て終了コード0、`保存基盤: … 既存49件manual・以後の auto は検査が許す場合だけ …`

- [ ] **Step 8: Commit**

```bash
git add scripts/migration_class_lib.py scripts/storage-source-checks.py .claude/skills/sem-migration/SKILL.md docs/storage/FOUNDATION.ja.md docs/runtime/MIGRATION-UPDATE-FLOW-REDESIGN.ja.md
git commit -m "migration分類：許可一覧の静的検査へ変え、以後の auto を検査が許す場合に限る（更新の流れの見直し PR①）"
```

---

### Task 2: メンテナンスホストのコード認証とAPI

**Files:**
- Modify: `src/Sem.Web/Runtime/FirstSetupGate.cs`（ログ行の名前を引数に）
- Create: `src/Sem.Web/Runtime/MaintenanceAdmin.Code.cs`（`MaintenanceAdmin` の partial：コード・セッション・API）
- Modify: `src/Sem.Web/Runtime/MaintenanceAdmin.cs`（`partial`、コンストラクター、`CheckAsync`・`Blocked`・`Body`・`Accept`）
- Modify: `src/Sem.Web/Runtime/MaintenanceHost.cs`（`RunStartupAsync` の引数、`StartCode()` の呼び出し）
- Modify: `src/Sem.Web/Program.cs`（`SEM_SETUP_WEB` を渡す）
- Modify: `src/Sem.Hosting/MigrationWeb.cs`（`LedgerMatched`・`CodeActorId`）
- Modify: `src/Sem.Hosting/MigrationApplier.cs`（`KnownMigrationIds()` の公開だけ）
- Modify: `src/Sem.Web/ProductUI/migration-view.js`（`BLOCKED['cli-only']` の文言1行）
- Modify: `tests/Sem.Hosting.Checks/Sem.Hosting.Checks.csproj`（`MaintenanceAdmin.Code.cs` のリンク）
- Modify: `tests/Sem.Hosting.Checks/FirstSetupCodeChecks.cs`（行の名前の検査）
- Modify: `tests/Sem.Hosting.Checks/MigrationWebChecks.cs`（`StartWeb`／`Send` の引数）
- Create: `tests/Sem.Hosting.Checks/MigrationWebCodeChecks.cs`
- Modify: `tests/Sem.Hosting.Checks/MigrationApplierChecks.cs`（`RunAsync` に `await WebCode();`）
- Modify: `scripts/migration-startup-browser.cjs`（保留・拒否の標準エラーの表明）
- Modify: `scripts/authentication-source-checks.py`（新しい表明）
- Modify: `docs/runtime/MIGRATION-WEB-CONNECTION.ja.md`

**Interfaces:**
- Produces:
  - `internal sealed class FirstSetupGate(TimeProvider clock, TextWriter log, string lineName = "SEM_SETUP_CODE")`（`lineName` が `^SEM_[A-Z_]+\z` でなければ `ArgumentException`。出力は `lineName + " code=…"`、`lineName + "_ACCEPTED …"`、`lineName + "_INVALIDATED …"`）
  - `public sealed record MigrationWebAssessment(string Decision, string? Reason, IReadOnlyList<(string Id, string Class)> Pending, bool AuthSafe, string PendingDigest, bool LedgerMatched)`
  - `MigrationWeb.CodeActorId = "maintenance-code"`
  - `internal static string[] MigrationApplier.KnownMigrationIds()`
  - `internal sealed partial class MaintenanceAdmin(MigrationStartup startup, MaintenanceHost.State state, TextWriter? codeLog)`（`codeLog` が null＝コードの経路なし）
  - `MaintenanceAdmin.CodeRoute = "/api/maintenance/code"`、`RenewCodeRoute = "/api/maintenance/code/renew"`、`CodeCookie = "__Host-SEM-Maintenance"`、`CodeLineName = "SEM_MAINTENANCE_CODE"`
  - `public void MaintenanceAdmin.StartCode()`（`codeLog` があり `ready` のときだけ `gate.Start()`。2回目以降は何もしない）
  - `sealed record Admin(string UserId, string SessionHash, bool ByCode = false)`
  - `public static Task<bool> MaintenanceHost.RunStartupAsync(string[] args, MigrationStartup startup, Func<string?, object> version, TextWriter error, CancellationToken stop = default, bool maintenanceCode = false)`
  - Blocked の新しい固定語 `cli-only`（409 の `code` は既存どおり `blocked`）
- Consumes: なし

- [ ] **Step 1: ゲートの行の名前の検査を書く（`FirstSetupCodeChecks.cs`）**

```csharp
var mlog = new StringWriter(); var mg = new FirstSetupGate(new ManualClock(T0), mlog, "SEM_MAINTENANCE_CODE"); mg.Start();
Check(Regex.IsMatch(Lines(mlog)[0], "^SEM_MAINTENANCE_CODE code=[0-9A-HJKMNP-TV-Z]{4}(-[0-9A-HJKMNP-TV-Z]{4}){3} generation=1 expiresInMinutes=30$") && !mlog.ToString().Contains("SEM_SETUP_CODE"), "行の名前を引数にできる");
// 受理・失効の行も同じ名前（expired・session-ended を ManualClock で進めて確かめる）
Check(Lines(mlog).Contains("SEM_MAINTENANCE_CODE_INVALIDATED generation=1 reason=expired"), "失効の行も同じ名前");
var threw = false; try { new FirstSetupGate(new ManualClock(T0), new StringWriter(), "bad name"); } catch (ArgumentException) { threw = true; }
Check(threw, "形式外の行の名前は拒否");
```

- [ ] **Step 2: コードの HTTP 検査を書く（`MigrationWebCodeChecks.cs`、`static partial class MigrationApplierChecks` の `static async Task WebCode()`）**

`StartWeb(MigrationStartup startup, string admin, bool code = false, TextWriter? log = null)`、`WebHostRun.Send(..., string forwardedFor = "127.0.0.1", string? codeCookie = null)` に拡張し、ログは `TextWriter.Synchronized(new StringWriter())` で受ける。各 `Check` の条件とラベル：

| 名前 | 条件 |
|---|---|
| `CodeLine` | 保留で起動：ログに `SEM_MIGRATION_HELD …` の後に `SEM_MAINTENANCE_CODE code=… generation=1 expiresInMinutes=30` が1行だけ。`SEM_SETUP_CODE` なし |
| `CodeBoundary` | `POST /api/maintenance/code`：平文 HTTP は 404、Origin 不一致は 403 `origin`、誤りは 400 `invalid-code`、本文 1KiB 超は 413 |
| `CodeRateLimitPerForwardedIp` | `X-Forwarded-For: 203.0.113.1` で6回目の誤りは 429 `rate-limited`、同時に `203.0.113.2` の誤りは 400 |
| `CodeAcceptsNormalizedInput` | ログのコードを小文字化・ハイフン除去・前後に空白と `\n` を付けて送る→204、`Set-Cookie` が `__Host-SEM-Maintenance=` で `secure; samesite=strict; httponly` |
| `CodeOneTime` | 同じコードの2回目は 400 `invalid-code`。Cookie なしの状態取得は従来どおり 404 |
| `CodeSessionStatus` | コードの Cookie で `GET /api/maintenance/migrations` 200（`state=held`・`reason=manual`・`pending` 1件）、`GET /api/maintenance/csrf` 200 |
| `CodeCsrfBound` | コードのセッションの CSRF トークンを管理者 Cookie の要求に付けると 400 `csrf`、逆も 400 `csrf` |
| `CodeRun` | 確認語・digest 付きの実行 202→`applied`、通常へ進む（`RunStartupAsync` が true）、監査 `ActorId='maintenance-code'` かつ `Detail LIKE '%trigger=web'` |
| `CodeAuthUnsafe` | 台帳の最後を `AuthSafe=false`（`class=manual`）にした配置：管理者 Cookie は `blocked=auth-unsafe`、コードのセッションは `blocked` 空・`runnable=true`・実行 202→`applied` |
| `CodeInterrupted` | 状態ファイルを `state=applying` で置いた配置：コードのセッションは `blocked=cli-only`・実行は 409 `blocked` |
| `CodeLedgerMismatch` | 台帳から1件除いた `LedgerOverride`：コードのセッションは `blocked=cli-only`・実行は 409 `blocked` |
| `CodeRefused` | ダウングレードの配置：コードのセッションで `state=refused`・`reason=downgrade`・`blocked=refused`・`runnable=false` |
| `CodeDisabled` | `code: false`：ログに `SEM_MAINTENANCE_CODE` なし、`POST /api/maintenance/code` は 404 |
| `CodeKeysUnreadable` | 鍵ディレクトリを空にした配置：`POST` は 503 `{"reason":"maintenance"}`、ログに `_ACCEPTED` なし（コードを消費しない） |
| `CodeSessionDoesNotSurviveRestart` | 停止→同じ配置で再起動：古いコードの Cookie で状態取得は 404、新しいログ行の `generation=1` のコードは前回と異なる |
| `CodeApplyingOnlyRunner` | 適用中（`StageHook` で遅らせる）：実行したコードのセッションは 200 で進捗、管理者 Cookie は 503 `maintenance` |
| `CodeNoLeak` | 全応答本文と、コード行以外のログにコード文字列・配置パス・`Exception` がない |

- [ ] **Step 3: 失敗を確かめる**

Run: `set -o pipefail; dotnet build tests/Sem.Hosting.Checks -c Release 2>&1 | tail -n 30`
Expected: コンパイルエラー（`FirstSetupGate` の3引数・`StartWeb` の `code` 引数・`MaintenanceAdmin.CodeRoute` が無い）

- [ ] **Step 4: `FirstSetupGate` の行の名前を引数にする**

3か所のハードコード（`Issue` の `head`、`Verify` の `_ACCEPTED`、`Invalidate`／`Expire` の `_INVALIDATED`）を `lineName` から作る。既定値 `"SEM_SETUP_CODE"` で既存の呼び出し（`FirstSetupHost.cs` 91行、検査）は変えない。

- [ ] **Step 5: `MigrationWeb`／`MigrationApplier` に台帳一致を足す**

`MigrationApplier.KnownMigrationIds()` は既存の `KnownMigrations()` を返すだけ。`MigrationWeb.AssessAsync` は読み込んだ台帳の ID 列が `KnownMigrationIds()` と順序まで一致するかを `LedgerMatched` に入れる（読めなければ false）。

- [ ] **Step 6: `MaintenanceAdmin.Code.cs` を実装する**

- `FirstSetupGate? gate`（`codeLog` があるときだけ `new FirstSetupGate(TimeProvider.System, codeLog, CodeLineName)`）。
- `MapCode(WebApplication app)` を `Map` の末尾から呼ぶ。`POST CodeRoute`：公開Originの HTTPS でなければ／`gate` が null／`ready` でなければ 404 → 本文上限・Content-Type・圧縮拒否・Origin 完全一致（403）・クエリ（400）・厳格JSON `{"code"}` → **先に `protector.Protect("probe")` を試し、例外なら 503 maintenance（コードを消費しない）** → `gate.Verify(code, client, out session)`：Accepted は 204＋Cookie（`protector.Protect(session)`、Secure・HttpOnly・SameSite=Strict・Path=/）、RateLimited は 429 `rate-limited`、他は 400 `invalid-code`。`client` は `UseForwardedHeaders` 後の `RemoteIpAddress`（IPv4射影は IPv4 へ）。`POST RenewCodeRoute`：同じ境界で `{}`、`gate.Renew()`、常に 202。
- 本文読取・JSON 検査は `MaintenanceAdmin.cs` の既存 `JsonContentType`／`ReadBodyAsync` を使う。
- `protector` は `IDataProtectionProvider.CreateProtector("Sem.Maintenance.CodeSession")`（製品の鍵。`AddServices` の既存登録をそのまま使う）。
- `(Access, Admin?) CheckCode(HttpContext c)`：`SameOrigin` かつ `CodeCookie` がちょうど1つで、`Unprotect` でき（`CryptographicException` は None）、`gate.Access(session) == Verified` なら `Access.Admin` と `new Admin(MigrationWeb.CodeActorId, AuthenticationSession.Hash(session), ByCode: true)`。このとき `c.User` に、認証済み `ClaimsIdentity`（認証種別 `"MaintenanceCode"`、`ClaimTypes.NameIdentifier`＝`"maintenance-code:" + SessionHash`）を入れる（Antiforgery をこのセッションに束縛するため）。DB は読まない。
- `StartCode()`：`MaintenanceHost` が `admin.Hold(lease, lifetime)` の直後に呼ぶ。

- [ ] **Step 7: `MaintenanceAdmin.cs` を変える**

- クラスを `partial` にし、コンストラクターへ `TextWriter? codeLog` を足す。
- `CheckAsync`：最初に `CheckCode(c)` を試し、Admin ならそれを返す（適用中の分岐も同じ：`run.ActorId == "maintenance-code"` かつ `SessionHash` 一致だけ通す）。それ以外は現行どおり。
- `string? Blocked(MigrationWebAssessment? a, MigrationStatusSummary? s, string status, bool byCode)`：現行の順で、`!a.AuthSafe` の判定の直前に `if (byCode && a.Reason is "interrupted" or "ledger-mismatch") return "cli-only";`、`!a.AuthSafe` は `byCode && a.LedgerMatched` のときだけ越える。
- `Body(Admin admin)`／`Accept(...)` は `admin.ByCode` を `Blocked` へ渡す。応答の鍵は増やさない（`migration-view.js` の厳格な鍵検査を変えないため）。

- [ ] **Step 8: `MaintenanceHost`・`Program.cs` を配線する**

`RunStartupAsync(..., CancellationToken stop = default, bool maintenanceCode = false)`、`new MaintenanceAdmin(startup, state, maintenanceCode ? error : null)`、`admin.Hold(lease, lifetime); admin.StartCode();`。`Program.cs`：try の前に `var setupWebDisabled = true;`、try の中で `setupWebDisabled = product is null || FirstSetupStartup.LoadDisabled(Environment.GetEnvironmentVariable);` を計算して `new FirstSetupStartup(product, setupWebDisabled)` に渡し、`MaintenanceHost.RunStartupAsync(args, new MigrationStartup(product, backup), p => RuntimeBuildInfo.Current.Payload(p), Console.Error, maintenanceCode: !setupWebDisabled)`（`authentication-source-checks.py` 2302行の部分一致を保つ）。検査ホスト（`MigrationStartupHost.cs`・`MigrationWebHost.cs`）は既定の false のまま。

- [ ] **Step 9: `migration-view.js` に文言を足す**

`BLOCKED['cli-only'] = '中断した更新、または更新の一覧の不一致があるため、Webからは実行できません。'`（`CLI` の案内は既存の分岐で続けて出る）。

- [ ] **Step 10: 既存の表明を合わせる**

- `tests/Sem.Hosting.Checks/Sem.Hosting.Checks.csproj` 6行の `ItemGroup` に `<Compile Include="../../src/Sem.Web/Runtime/MaintenanceAdmin.Code.cs" Link="Linked/MaintenanceAdmin.Code.cs" />`。
- `scripts/migration-startup-browser.cjs`：保留（2節）の `lines(host.err).join('|')===…` を「1行目が `SEM_MIGRATION_HELD reason=…`、2行目が `/^SEM_MAINTENANCE_CODE code=[0-9A-Z-]{19} generation=1 expiresInMinutes=30$/`、計2行」へ。拒否（3節）も同様（`SEM_MIGRATION_REFUSED reason=downgrade` の後にコード行）。2つ目の起動・DBなし・自動適用の表明は変えない（自動適用中はコードを出さない）。
- `scripts/authentication-source-checks.py`：`_mad` の読込に `MaintenanceAdmin.Code.cs` を連結した文字列 `_madc` を足し、`'CheckCode('`・`'"SEM_MAINTENANCE_CODE"'`・`'"maintenance-code"'`・`'"cli-only"'`・`'Sem.Maintenance.CodeSession'` を要求、`_madc` に `'Sqlite'` が CheckCode の本体に無いこと（DB を読まない）、`'await WebCode();' in MigrationApplierChecks.cs`、`'SEM_MAINTENANCE_CODE' in migration-startup-browser.cjs`、`'maintenanceCode: !setupWebDisabled' in program`。

- [ ] **Step 11: 通ることを確かめる**

Run: `set -o pipefail; dotnet run --project tests/Sem.Hosting.Checks -c Release 2>&1 | tail -n 40`
Expected: 終了コード0、失敗なし（`WebCode` の各ラベルを含む）

Run: `set -o pipefail; python3 scripts/authentication-source-checks.py 2>&1 | tail -n 5; python3 scripts/storage-source-checks.py 2>&1 | tail -n 3`
Expected: 終了コード0

Run: `set -o pipefail; dotnet publish src/Sem.Web -c Release -o /tmp/sem 2>&1 | tail -n 3; dotnet publish tests/Sem.Hosting.Checks -c Release -o /tmp/sem-hosting-checks 2>&1 | tail -n 3; NODE_PATH=/tmp/sem-browser/node_modules SEM_PRODUCT_DLL=/tmp/sem/Sem.Web.dll SEM_HOSTING_CHECKS_DLL=/tmp/sem-hosting-checks/Sem.Hosting.Checks.dll node scripts/migration-startup-browser.cjs 2>&1 | tail -n 20`
Expected: `migration起動統合の集中検査 N検査: 成功`

- [ ] **Step 12: 文書と Commit**

`docs/runtime/MIGRATION-WEB-CONNECTION.ja.md` に、コードの経路（2つの POST・Cookie・`cli-only`・`ActorId=maintenance-code`・`SEM_SETUP_WEB=disabled`）と検証の区分（ローカル／CI／実機未実施）を足す。

```bash
git add src/Sem.Web/Runtime/FirstSetupGate.cs src/Sem.Web/Runtime/MaintenanceAdmin.cs src/Sem.Web/Runtime/MaintenanceAdmin.Code.cs src/Sem.Web/Runtime/MaintenanceHost.cs src/Sem.Web/Program.cs src/Sem.Hosting/MigrationWeb.cs src/Sem.Hosting/MigrationApplier.cs src/Sem.Web/ProductUI/migration-view.js tests/Sem.Hosting.Checks scripts/migration-startup-browser.cjs scripts/authentication-source-checks.py docs/runtime/MIGRATION-WEB-CONNECTION.ja.md
git commit -m "メンテナンスホスト：起動ログの一回限りコードで保留画面のAPIへ入れるようにする（更新の流れの見直し PR②）"
```

---

### Task 3: 保留画面のコード入力

**Files:**
- Create: `src/Sem.Web/ProductUI/maintenance.html`
- Create: `src/Sem.Web/ProductUI/maintenance-view.js`
- Modify: `src/Sem.Web/Runtime/MaintenanceAdmin.Code.cs`（`TryCodeScreenAsync`）
- Modify: `src/Sem.Web/Runtime/MaintenanceHost.cs`（フォールバックで呼ぶ）
- Modify: `src/Sem.Web/ProductUI/migration-view.html`（対象者の説明文）
- Modify: `src/Sem.Web/ProductUI/migration-view.js`（非追跡時の 404 は再読み込み）
- Modify: `tests/Sem.Hosting.Checks/Sem.Hosting.Checks.csproj`（11行の `None Include` に2ファイル）
- Modify: `tests/Sem.Hosting.Checks/MigrationWebCodeChecks.cs`（画面の配信）
- Modify: `scripts/migration-startup-browser.cjs`（6節：HTTPS のコード入力）
- Modify: `scripts/migration-web-browser.cjs`（製品ホストの未ログイン・一般の表明）
- Modify: `scripts/authentication-source-checks.py`（491行の JS 一覧と新しい表明）
- Modify: `docs/runtime/MIGRATION-WEB-CONNECTION.ja.md`

**Interfaces:**
- Consumes: Task 2 の `MaintenanceAdmin.CodeRoute`／`RenewCodeRoute`／`CodeCookie`、`CheckCode`、`ContentSecurityPolicy`
- Produces:
  - `MaintenanceAdmin.CodeScriptRoute = "/assets/maintenance-view.js"`
  - `public async Task<bool> MaintenanceAdmin.TryCodeScreenAsync(HttpContext c)`（コードの経路があり `ready`・公開Originの HTTPS・ファイルありのとき、`maintenance.html`〔503・Retry-After〕または `maintenance-view.js`〔200〕を `ContentSecurityPolicy` 付きで返して true）
  - 画面の要素 ID：`#mc-code`（`input`、`autocomplete="one-time-code"`）、`#mc-submit`、`#mc-renew`、`#mc-error`（`role="alert"`）、`#mc-live`（`role="status"`）

- [ ] **Step 1: 画面の配信の検査を `MigrationWebCodeChecks.cs` に足す**

| 名前 | 条件 |
|---|---|
| `CodePageServed` | コード有効・保留：HTTPS の `GET /`（Cookie なし・一般の Cookie）は 503、本文に `<script src="/assets/maintenance-view.js"></script>` と `autocomplete="one-time-code"`、`/migration\|保留\|manual\|backup\|\d{14}_/i` に一致しない、CSP は `MaintenanceAdmin.ContentSecurityPolicy` |
| `CodeScriptServed` | `GET /assets/maintenance-view.js` は 200 `text/javascript` |
| `CodePageGenericWhenOff` | 平文 HTTP・別の Host・コード無効は `MaintenanceHost.Page`（既存の 181〜183行の表明はコード無効の起動なので変えない） |
| `CodeSessionGetsHeldScreen` | コードの Cookie の `GET /` は `migration-view.html`（`データベースの更新が保留されています`） |

- [ ] **Step 2: 失敗を確かめる**

Run: `set -o pipefail; dotnet run --project tests/Sem.Hosting.Checks -c Release 2>&1 | tail -n 20`
Expected: FAIL（`CodePageServed`：本文が汎用画面）

- [ ] **Step 3: 画面とスクリプトを作る**

- `maintenance.html`：汎用画面と同じ見た目で `h1`「メンテナンス中です」と同じ文、その下に「管理者の方」の見出し、「サーバーの起動ログに出ている SEM_MAINTENANCE_CODE のコードを入力してください」、`#mc-code`、`#mc-submit`「確認する」、`#mc-renew`「新しいコードを発行」、`#mc-live`、`#mc-error`。`<script src="/assets/maintenance-view.js"></script>` 以外のスクリプト・外部参照なし、`prefers-color-scheme:dark`、幅320で横スクロールなし。`migration` という語を含めない。
- `maintenance-view.js`：`fetch` は同じ出所だけ、`textContent` だけで描く、`localStorage`／`sessionStorage`／`console.`／`innerHTML` を使わない。送信は `POST /api/maintenance/code`（`Content-Type: application/json`、`{"code": 入力値}`）：204 → `location.reload()`、400 →「コードが違うか、期限切れです」、429 →「試行回数が多すぎます。しばらく待ってから…」、その他 →「確認できませんでした」。発行は `POST /api/maintenance/code/renew` `{}`：202 →「新しいコードを発行しました（有効なコードやセッションがある間は発行されません）」。送信中は二重送信しない。
- `TryCodeScreenAsync` を `MaintenanceHost` のフォールバックで `admin.TryScreenAsync(c)` が偽のときに呼ぶ（`MaintenanceHost.cs` に `<script` の文字列を入れない）。
- `migration-view.html`：「この画面は特権管理者と全体管理者にだけ表示しています。」→「この画面は、管理者と、起動ログのコードを確認したブラウザーにだけ表示しています。」
- `migration-view.js`：追跡中でない 404（191行）は `location.reload()`（セッション終了→コード画面へ戻る）。

- [ ] **Step 4: 通ることを確かめる**

Run: `set -o pipefail; dotnet run --project tests/Sem.Hosting.Checks -c Release 2>&1 | tail -n 20`
Expected: 終了コード0

- [ ] **Step 5: `migration-startup-browser.cjs` に 6節「保留（コード）」を足す**

`first-setup-browser.cjs` 78〜80行と同じ方法で自己署名の HTTPS 中継を `https://localhost:19878` → `127.0.0.1:19876`（`x-forwarded-proto: https`、`x-forwarded-for` は `x-test-client` ヘッダーの値）に立て、`productEnv(dir)` に `SEM_AUTH_ORIGIN:'https://localhost:19878'`・`SEM_AUTH_TRUSTED_PROXIES:'127.0.0.1'` を重ねた `layout('code','prior')` の実製品ホストで：

```js
check(r.status()===503&&await page.locator('h1').innerText()==='メンテナンス中です'&&await page.locator('#mc-code').count()===1,'コード：誰にでも同じメンテナンス画面と入力欄');
check(!/migration|保留|manual|held|\d{14}_/i.test(await page.content()),'コード：確認前は状態・理由・一覧を出さない');
// 誤り→#mc-error にコードの誤り、正しいコード（host.err の最後の SEM_MAINTENANCE_CODE 行）を小文字で→保留画面
check((await page.locator('h1').innerText())==='データベースの更新が保留されています','コード：確認後は保留画面');
// 別の context（Cookie なし）は入力欄だけ
// heldReason==='manual'：確認語を入れて実行→「データベースの更新を適用しました」→ /health/ready 200 mock-ui-ready・status(dir).trigger==='web'
// root（backup-unavailable）：実行欄なし・apply-migrations の案内
```

続けて `SEM_SETUP_WEB:'disabled'` の同じ配置で：標準エラーに `SEM_MAINTENANCE_CODE` がなく、HTTPS の画面は `#mc-code` なし・`script` なし。各画面で幅320／390／768／1440 × 明暗の横スクロールなし、例外・外部通信0、`noLeak`。

- [ ] **Step 6: `migration-web-browser.cjs` の製品ホストの表明を合わせる**

`generic(dir, who, label, applying=false, codePage=false)` に引数を足し、`codePage` のときは「h1 がメンテナンス中です・`#mc-code` が1つ・`script` が1つ・`/migration|保留|manual|backup|\d{14}_/i` に一致しない」を表明する。138行の `'製品・未ログイン'`・`'製品・一般'` だけ `codePage=true`（合成ホストは `maintenanceCode` 既定 false なので従来どおり）。

- [ ] **Step 7: 静的な表明を合わせる**

`scripts/authentication-source-checks.py`：491行の一覧に `'maintenance-view.js'` を足し、注記へ「更新の流れの見直し PR③の maintenance-view.js は通常ホストでは配らず、MaintenanceAdmin がコードの経路のある保留中だけ配る」を足す。`'maintenance-view' not in program`。`maintenance-view.js` に `innerHTML`／`outerHTML`／`insertAdjacentHTML`／`document.write`／`eval(`／`new Function`／`localStorage`／`sessionStorage`／`http://`／`https://`／`console.` がなく、`textContent` と `'/api/maintenance/code'` があること。`maintenance.html` に `role="status"`・`role="alert"`・`autocomplete="one-time-code"`・`<script src="/assets/maintenance-view.js"></script>`・`prefers-color-scheme:dark` があり、`migration` と `http`（`http-equiv` 除く）がないこと。2303行の `migration-startup-browser.cjs` の語に `'#mc-code'` を足す。

- [ ] **Step 8: 通ることを確かめる**

Run: `set -o pipefail; python3 scripts/authentication-source-checks.py 2>&1 | tail -n 5; for s in test-scope-checks browser-ci-checks mock-checks ui-inventory-checks; do python3 scripts/$s.py; done 2>&1 | tail -n 20`
Expected: 終了コード0

Run: `set -o pipefail; dotnet publish src/Sem.Web -c Release -o /tmp/sem 2>&1 | tail -n 3; dotnet publish tests/Sem.Hosting.Checks -c Release -o /tmp/sem-hosting-checks 2>&1 | tail -n 3; export NODE_PATH=/tmp/sem-browser/node_modules SEM_PRODUCT_DLL=/tmp/sem/Sem.Web.dll SEM_HOSTING_CHECKS_DLL=/tmp/sem-hosting-checks/Sem.Hosting.Checks.dll; node scripts/migration-startup-browser.cjs 2>&1 | tail -n 10; SEM_FOCUSED_MIGRATION_WEB=1 node scripts/migration-web-browser.cjs 2>&1 | tail -n 10`
Expected: 両方「成功」

- [ ] **Step 9: 文書と Commit**

`docs/runtime/MIGRATION-WEB-CONNECTION.ja.md` に画面の流れ（汎用＋入力欄→コード→保留画面）と検証区分（ローカル・CI の合成HTTPS。実機 V1 は未実施）を足す。

```bash
git add src/Sem.Web/ProductUI/maintenance.html src/Sem.Web/ProductUI/maintenance-view.js src/Sem.Web/ProductUI/migration-view.html src/Sem.Web/ProductUI/migration-view.js src/Sem.Web/Runtime/MaintenanceAdmin.Code.cs src/Sem.Web/Runtime/MaintenanceHost.cs tests/Sem.Hosting.Checks scripts/migration-startup-browser.cjs scripts/migration-web-browser.cjs scripts/authentication-source-checks.py docs/runtime/MIGRATION-WEB-CONNECTION.ja.md
git commit -m "保留画面：ログインなしでコードを入力して保留画面へ進めるようにする（更新の流れの見直し PR③）"
```

---

### Task 4: `sem-cd` の失敗時の扱いと自動再開

**Files:**
- Modify: `scripts/cd/updater.py`
- Modify: `scripts/cd/updater_checks.py`
- Modify: `scripts/cd/docker_updater_checks.py`（CI〔`cd-image.yml`〕だけで実行。ローカルでは走らせない）
- Modify: `docs/runtime/DAILY-BACKUP-DEPLOY.ja.md`（7.3 の表 162・188〜199行、`/opt/sem-cd` の差し替え手順）
- Modify: `docs/runtime/MIGRATION-UPDATE-FLOW-REDESIGN.ja.md`（状態行）

**Interfaces:**
- Produces（`scripts/cd/updater.py`）:
  - `MIGRATION_FAILED = 'migration-failed'`（`Docker.healthy` の戻り値。保留と同じ扱い）
  - `Docker.candidate_ready(self, commit: str, image: str) -> bool`
  - `Updater.resume_if_ready(self, state: dict) -> bool`
- Consumes: なし

- [ ] **Step 1: 失敗する検査を `updater_checks.py` に書く**

`Engine` に `self.ready = False` と `def candidate_ready(self, commit, image): self.call('candidate_ready'); return self.ready` を足し、`from updater import … MIGRATION_FAILED` を足す。

```python
def held_state(self, **kw):
    c = good()
    s = dict(paused=False, blocked=True, phase='migration-held', candidate_commit=c['commit'], candidate_image=c['image'],
             current_commit='a'*40, current_image='ghcr.io/jp-raub/sem@sha256:' + 'b'*64)
    s.update(kw); atomic_json(self.updater.path, s); return c

def test_resume_when_candidate_running_and_ready(self):
    c = self.held_state(); self.engine.ready = True
    self.updater.tick()
    s = self.updater.state()
    self.assertEqual((s['phase'], s['blocked'], s['current_commit'], s['current_image']), ('ready', False, c['commit'], c['image']))
    self.assertNotIn('pull', self.engine.calls); self.assertEqual(self.source.reads, 0)

def test_resume_negatives_leave_state_untouched(self):
    for label, kw, ready in [('not ready', {}, False), ('paused', {'paused': True}, True),
                             ('setup-pending', {'phase': 'setup-pending'}, True), ('failed-after-start', {'phase': 'failed-after-start'}, True),
                             ('interrupted', {'phase': 'interrupted'}, True), ('no candidate', {'candidate_image': None}, True),
                             ('bad digest', {'candidate_image': 'sem:latest'}, True)]:
        with self.subTest(label):
            self.held_state(**kw); self.engine.ready = ready; before = self.updater.path.read_bytes()
            self.updater.tick()
            self.assertEqual(self.updater.path.read_bytes(), before)

def test_resume_docker_error_is_silent(self):
    self.held_state(); self.engine.fail = 'candidate_ready'; before = self.updater.path.read_bytes()
    self.updater.tick(); self.assertEqual(self.updater.path.read_bytes(), before)

def test_migration_failed_is_held_not_stopped(self):
    self.setUp_new_state(); self.engine.healthy_result = MIGRATION_FAILED
    self.updater.tick(); s = self.updater.state()
    self.assertEqual((s['phase'], s['blocked']), ('migration-held', True))
    self.assertNotIn('stop_failed', self.engine.calls); self.assertIn('failed', s['message'])
```

`Docker` 単位（`HealthChecks` と同じく `updater_module.run` と `Docker.probe` を差し替える）：

```python
def test_candidate_ready_requires_running_same_image_and_200(self): ...
    # container(): Running True・Image 'sha256:'+'1'*64、image inspect(candidate) の Id 一致・ラベル一致、probe (True, None) → True
    # 各1つずつ外す：Running False／Id 不一致／check_image の revision 不一致／probe (False,'migration-held') → False
def test_resume_waits_while_applying_or_unreachable(self):
    # probe が (False,'migration-applying') または OSError → candidate_ready は False（例外を外へ出さない）
```

既存の表明の更新：`test_migration_held_is_not_failure_and_not_auto_resolved` の2回目の tick は「`calls` に `pull`／`stop`／`activate` が増えない・phase は migration-held のまま」に変える（`candidate_ready` の呼び出しは増えてよい）。`test_failed_and_refused_are_failures` は `('migration-refused',)` だけにし、`'migration-failed'` は `MIGRATION_FAILED` が返ることの検査へ移す。

- [ ] **Step 2: 失敗を確かめる**

Run: `python3 scripts/cd/updater_checks.py 2>&1 | tail -n 20`
Expected: `ImportError: cannot import name 'MIGRATION_FAILED'`

- [ ] **Step 3: `updater.py` を実装する**

- `healthy`：`status == 'migration-failed'` は `MIGRATION_FAILED` を返す。`migration-refused`・`setup-failed` は従来どおり False。
- `execute`：`result in (MIGRATION_HELD, MIGRATION_FAILED)` なら `phase='migration-held', blocked=True, candidate_commit, candidate_image` を保存。message は保留 `'Migration held; apply via the maintenance screen (log code) or apply-migrations; sem-cd resumes automatically when ready'`、失敗 `'Migration failed without changing the database; retry via the maintenance screen or apply-migrations; sem-cd resumes automatically when ready'`。コンテナは止めない。
- `Docker.candidate_ready(commit, image)`：`self.container()`（1件・compose の同一性・/data の照合込み）が Running、`docker image inspect <image>` の `Id` が `container['Image']` と一致、その image が `check_image(image, {'commit': commit, 'image': image})` を通り、ネットワークの最初の IP へ `self.probe(address)` が `(True, None)` のときだけ True。`CDException`／`OSError`／`urllib.error.URLError`／`ValueError`／`KeyError` は False。
- `Updater.resume_if_ready(state)`：`state['blocked']` かつ `phase == 'migration-held'` かつ `SHA.fullmatch(candidate_commit)` かつ `DIGEST.fullmatch(candidate_image)` のときだけ `self.docker.candidate_ready(...)` を呼び、True なら `save(state, phase='ready', blocked=False, current_commit=candidate_commit, current_image=candidate_image, message='Migration completed; update resumed automatically')`。例外はすべて握り、状態を書かない。
- `tick`：`if state['paused']: return` → `if state['blocked']: self.resume_if_ready(state); return` の順（`blocked` の早期 return より前で再開を試す）。再開した tick では更新の確認へ進まない。

- [ ] **Step 4: 通ることを確かめる**

Run: `python3 scripts/cd/updater_checks.py 2>&1 | tail -n 5; python3 scripts/cd/observe_checks.py 2>&1 | tail -n 3; python3 scripts/cd/release_gate_checks.py 2>&1 | tail -n 3`
Expected: `OK`、終了コード0

- [ ] **Step 5: 実 Docker の検査（CI 用）を合わせる**

`docker_updater_checks.py` の「migration-held」節（135〜149行）：2回目の tick の表明を「合成アプリは ready なので自動再開する：`phase=='ready'`・`not blocked`・`current_image==` 候補」に変え、続けて `candidate_ready` を False に固定した `HeldHealth` の派生で「再開しない・バイト列不変」を表明する。最後の `print` の文言の「no auto-release」を「auto-resume only when the candidate is running and ready」に。**ローカルでは実行しない**（CI の `cd-image.yml` が `sudo` で実行）。

- [ ] **Step 6: 配置文書を更新する**

`DAILY-BACKUP-DEPLOY.ja.md` 7.3：表の `migration-failed` を `migration-held`（失敗からの待ち・原DB不変・コンテナは動いたまま）へ、復旧手順を「保留画面でコード（`docker logs` の `SEM_MAINTENANCE_CODE` 行）を入れて適用→`/health/ready` が 200 になれば次の tick（5分以内）で sem-cd が自動で `blocked` を解く。解けない場合（`setup-pending`・`failed-after-start`・`interrupted` など）は従来どおり `pause`→`acknowledge-failure`→`resume`」に。`/opt/sem-cd` の差し替え手順（利用者の作業。`install.sh` は再実行しない）：`sudo sem-cd pause` → `sudo install -o root -g root -m 0644 scripts/cd/updater.py /opt/sem-cd/updater.py` → `sudo sem-cd status` で読めることを確認 → `sudo sem-cd resume`。QMIG6 の記述を「この条件の範囲で自動再開」に改める。実機での自動再開の確認は未実施と明記する。

- [ ] **Step 7: Commit**

```bash
git add scripts/cd/updater.py scripts/cd/updater_checks.py scripts/cd/docker_updater_checks.py docs/runtime/DAILY-BACKUP-DEPLOY.ja.md docs/runtime/MIGRATION-UPDATE-FLOW-REDESIGN.ja.md
git commit -m "sem-cd：migration-failed を人の作業待ちにし、候補が稼働中で ready なら blocked を自動で解く（更新の流れの見直し PR④）"
```

---

### Task 5: 適用前バックアップの保持（新しい3件を残す）

**auto の migration を初めて台帳へ登録する前にマージする。**

**Files:**
- Modify: `src/Sem.Hosting/BackupRetention.cs`（`ApplyPreMigrate`、`Delete` の名前の照合を引数に）
- Modify: `src/Sem.Hosting/BackupRunner.cs`（`PreMigrateLimit`→`PreMigrateKeep`、`CreatePreMigrateAsync` の戻り値）
- Modify: `src/Sem.Hosting/MigrationApplier.cs`（`pre-migrate-limit` の保留を削除、保持の失敗の固定語）
- Modify: `src/Sem.Web/ProductUI/migration-view.js`（`'pre-migrate-limit'` の文言を削除）
- Modify: `tests/Sem.Hosting.Checks/BackupRetentionChecks.cs`
- Modify: `tests/Sem.Hosting.Checks/MigrationApplierChecks.cs`（`Holds()` 345〜347行）
- Modify: `scripts/authentication-source-checks.py`（2311・2312行）
- Modify: `docs/runtime/MIGRATION-APPLY-CORE.ja.md`（32・60行）、`docs/runtime/DAILY-BACKUP-DEPLOY.ja.md`（177行）、`docs/runtime/MIGRATION-AUTOMATION-DESIGN.ja.md`（330・338行の `pre-migrate-limit`）、`docs/runtime/MIGRATION-UPDATE-FLOW-REDESIGN.ja.md`（状態行）

**Interfaces:**
- Produces:
  - `public static RetentionResult BackupRetention.ApplyPreMigrate(string root, string newName, int keep, Action<string>? beforeDelete = null)`
  - `public const int BackupRunner.PreMigrateKeep = 3;`（`PreMigrateLimit` は削除）
  - `internal async Task<(BackupOutcome Outcome, RetentionResult? Retention)> BackupRunner.CreatePreMigrateAsync(string root, CancellationToken ct)`
  - 標準エラーの固定語 `SEM_BACKUP_RETENTION_FAILED kind=pre-migrate stage=<scan|delete>`
- Consumes: なし（Task 1 の静的検査が `ApplyPreMigrate(` の存在を見る）

- [ ] **Step 1: 失敗する検査を `BackupRetentionChecks.cs` に書く（`static async Task RetPreMigrate()`、`RetentionAsync()` から呼ぶ）**

| 名前 | 条件 |
|---|---|
| `KeepNewestThree` | 検証済みの `pre-migrate-*` を名前の時刻違いで5件＋今回1件：`ApplyPreMigrate(root, newest, 3)` の後、時刻の新しい3件（今回を含む）だけ残り `Result=="ok"`・`Deleted==3` |
| `OthersUntouched` | 同じ場所の `auto-*`・`manual-*`・`pre-restore-*`・`pre-migrate-x`（形式外）・未検証の `pre-migrate-*`・`pre-migrate-*` 名の通常ファイル・`pre-migrate-*` 名のシンボリックリンクは、件数・中身とも不変 |
| `UnverifiedNewDeletesNothing` | 今回分に `verified.json` がない（検証失敗）なら何も消さない |
| `ClockRewind` | 今回より新しい時刻の検証済み `pre-migrate-*` があれば `clock-rewind` で何も消さない |
| `DeleteFailureContinues` | `beforeDelete` が1件目で `IOException`：`Result=="delete-failed"`・`Failed==1`、他は削除済み |
| `LinkInside` | 中にリンクを含む古い `pre-migrate-*` は `Skipped` で残る |

`MigrationApplierChecks.cs` の `Holds()` 345〜347行を置き換える：検証済みの `pre-migrate-*`（`verified.json` に `files: []`）を3件置いた配置で CLI 適用 → `State=="applied"`、`PreMigrates(l).Length==3` かつ今回の `r.Backup` を含み最古の1件が無い、標準エラーに `SEM_BACKUP_RETENTION_FAILED` なし。加えて、最古の `pre-migrate-*` の中に権限 0500 の子ディレクトリ（中にファイル1つ）を置いて削除を失敗させた配置で、`applied` のまま標準エラーに `SEM_BACKUP_RETENTION_FAILED kind=pre-migrate stage=delete` が1行出ること（root では権限で失敗させられないので、この1件は root のとき飛ばして「未実施」と出す）。

- [ ] **Step 2: 失敗を確かめる**

Run: `set -o pipefail; dotnet build tests/Sem.Hosting.Checks -c Release 2>&1 | tail -n 20`
Expected: コンパイルエラー（`ApplyPreMigrate` が無い）

- [ ] **Step 3: `BackupRetention.ApplyPreMigrate` を実装する**

`Apply` と同じ手順（`StorageLease.RejectLinks(root)`、実ディレクトリかつ `IsVerified` の `BackupNames.PreMigrate` 一致だけを `Stamp` の降順で並べる、今回分が無ければ何もしない、今回より新しい時刻があれば `clock-rewind`、`Skip(Math.Max(1, keep))` を削除）。`Delete(string root, string name, Regex shape, Action<string>? beforeDelete)` へ変え、直前の再確認を `shape.IsMatch(name)` で行う（既存の `Apply` は `regex` を渡す）。

- [ ] **Step 4: 作成と適用を変える**

- `BackupRunner.CreatePreMigrateAsync`：件数による `pre-migrate-limit` を削除。`CreateSnapshotAsync` 成功後に `BackupRetention.ApplyPreMigrate(root, progress.Name!, PreMigrateKeep, RetentionDeleteHook)` を呼び、結果を返す（保持の例外・失敗は作成の成功を取り消さない）。容量の確認は従来どおり作成前。
- `MigrationApplier.AssessCoreAsync`：204〜205行の `pre-migrate-limit` の保留を削除。
- `MigrationApplier.ApplyAsync`：`var (pre, retention) = await Runner().CreatePreMigrateAsync(...)`、`StageFailed("pre-migrate-limit")` とその catch 分岐（446〜450行）を削除、`retention is { Failed: > 0 } or { Result: "scan-failed" }` なら `Line("SEM_BACKUP_RETENTION_FAILED kind=pre-migrate stage=" + (retention.Result == "scan-failed" ? "scan" : "delete"))` を書いて適用を続ける。
- `Overridable` の注記から「適用前バックアップの上限」を消す。`migration-view.js` 21行を削除。

- [ ] **Step 5: 通ることを確かめる**

Run: `set -o pipefail; dotnet run --project tests/Sem.Hosting.Checks -c Release 2>&1 | tail -n 30`
Expected: 終了コード0

- [ ] **Step 6: 静的な表明と文書を合わせる**

`authentication-source-checks.py` 2311行：`'PreMigrateLimit = 3' in _bkr` を `'PreMigrateKeep = 3' in _bkr and 'ApplyPreMigrate(root, progress.Name!' in _bkr` に、`'pre-migrate' not in BackupRetention.cs` を「`ApplyPreMigrate` の中だけが `BackupNames.PreMigrate` を使う」に（`Apply` の本体に `PreMigrate` が無いこと）。2312行の語 `'pre-migrate-limit'` を `'PreMigrateKeep'` に。2274行の順序の表明（`CreatePreMigrateAsync(` が先）は変えない。文書の `pre-migrate-limit`・「自動では消さない」「3件で保留」を「検証後に新しい3件を残して自動削除。4回以上前の適用直前には戻せない。残したいものは `pre-migrate-` 以外の名前で別の場所へ」に改める。

- [ ] **Step 7: 検査を通す**

Run: `set -o pipefail; python3 scripts/authentication-source-checks.py 2>&1 | tail -n 5; python3 scripts/storage-source-checks.py 2>&1 | tail -n 3; for p in Storage Authentication Hosting; do dotnet run --project tests/Sem.$p.Checks -c Release 2>&1 | tail -n 5; done`
Expected: すべて終了コード0

- [ ] **Step 8: Commit**

```bash
git add src/Sem.Hosting/BackupRetention.cs src/Sem.Hosting/BackupRunner.cs src/Sem.Hosting/MigrationApplier.cs src/Sem.Web/ProductUI/migration-view.js tests/Sem.Hosting.Checks scripts/authentication-source-checks.py docs/runtime
git commit -m "適用前バックアップ：検証後に新しい3件を残して自動で整理し、件数による保留をなくす（更新の流れの見直し PR⑤）"
```

---

## 自己レビューの結果

- 設計の網羅：3章（分類・許可一覧・既存49件）＝Task 1、3.1＝Task 5、4.1＝Task 3、4.2＝Task 2、5章＝Task 4、7章の否定例＝Task 2 の表と Task 4 の負例。実機 V1・実機の自動再開は対象外（未実施として文書へ書く）。
- 既存の静的検査で現行の挙動を固定しているもの：`storage-source-checks.py` 120〜122・169行（Task 1）、`authentication-source-checks.py` 491・2302・2303・2311・2312行（Task 2・3・5）、`FirstSetupCodeChecks.cs` の既定の行名（Task 2 で既定値のまま）、`MigrationWebChecks.cs` 181〜183行（コード無効の起動なので不変）、`migration-startup-browser.cjs` の標準エラー1行の表明（Task 2）と汎用画面の表明（平文 HTTP なので不変）、`migration-web-browser.cjs` 138行（Task 3）、`updater_checks.py` 234〜247・658〜660行（Task 4）、`docker_updater_checks.py` 135〜149行（Task 4、CI のみ）、`MigrationApplierChecks.cs` 345〜347行（Task 5）。`browser-ci-checks.py` は `run:` 行と env だけを見るので、CI の手順名は変えない。
