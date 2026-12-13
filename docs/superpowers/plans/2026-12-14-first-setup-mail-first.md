# 初回設定でメール設定を先に行う Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** メールが届くことを受信者が確認してから特権管理者を作り、管理画面・端末リンクの初期設定では「保存＝確認メール送信」「受信確認＝有効化」を1操作ずつにする。

**Architecture:** Task 1 は `ProductUI/mail-settings-view.js` だけで既存API（draft→test-send、verify→state→activate）を続けて呼ぶ。Task 2 は初期化待ちホストに③のAPI（メモリだけの `FirstSetupMail`）と、④で検証済みのメール設定を `PrivilegedSetupOperator.IssueAsync` の同じ BEGIN IMMEDIATE で有効化する一括保存を足す（段階語と画面は変えない）。Task 3 で段階語 `mail`／`mail-sent-verify` を出して画面を新しい順にし、④で確認済みを必須にして `psw:` の新規発行と `handoff` を消す。

**Tech Stack:** .NET 10（ASP.NET Core 最小ホスト・Data Protection・Antiforgery・EF Core/SQLite・MailKit）、素のJS（`ProductUI`）、Python 3（静的検査）、Playwright 1.56.1（`*-browser.cjs`）。

**Spec:** `docs/auth/FIRST-SETUP-MAIL-FIRST-DESIGN.ja.md`（差分の元：`docs/auth/FIRST-SETUP-WEB-DESIGN.ja.md`、`docs/runtime/MAIL-SETTINGS-WEB-DESIGN.ja.md`）

## Global Constraints

- 1タスク＝1PR＝1ブランチ（`claude/<トピック>`）。main へ直接 push しない。ドラフト解除→自動マージ（必須CI 6ジョブ全成功）。順序は Task 1→2→3。
- **各PRのマージ後の main は単独で出荷できること**（main は自動配置）。Task 2 の時点では `GET /api/first-setup/state` の段階語・応答・画面を一切変えない（現行の `first-setup-view.js` は知らない段階語で「状態を確認できませんでした」になるため）。新しい段階語は Task 3 で画面と同時に出す。
- DB の構造は変えない（migration なし）。`src/Sem.Web/wwwroot/`・`mock-manifest.json` は変えない。画面は `ProductUI/` だけ。適用済み migration・`*.Designer.cs`・`ApplicationDbContextModelSnapshot.cs` は読まない・変えない。
- CLI 経路（`setup-privileged`・`--link-to-terminal`）の順番は変えない。`/api/admin/mail-settings/*` のサーバー側は変えない（Task 1 は画面だけ）。
- テスト送信の上限：管理画面は現行どおり（利用者ごと1時間5回・IP別1時間10回。`MailSettingsOptions`）。③は1分1回・1プロセス10回。
- ③のトークン：256bit（Base64url 43字）・一回限り・30分・再保存で前のリンクは無効。リンクは `<公開Origin>/#mail-verify=<token>`。限定セッション（無操作15分・絶対60分）が終われば③の保持内容をすべて捨てる。
- ③の保持はメモリだけ：入力値（パスワードは製品の鍵で保護した BLOB だけ。`AuthenticationPipeline.ProtectionApplicationName`・`SEM_AUTH_KEYS_DIRECTORY`・自動生成なし・purpose `SEM.MailSettings.v1`）、トークンの SHA-256、期限、確認済みの印。平文パスワードは送信の間だけ持ち、保持しない。
- ログは固定語だけ：`SEM_SETUP_MAIL result=<accepted|address-rejected|connect-failed|tls-failed|auth-failed|rejected|timeout>`・`SEM_SETUP_MAIL_VERIFIED`。ホスト・ユーザー名・パスワード・アドレス・トークンを応答・ログ・例外・監査に出さない。`/health/ready` は `setup-pending` のまま。
- 応答・コード・コメント・docs・commit は日本語（識別子・固定語・外部エラー原文は英語）。commit 末尾に指定の `Co-Authored-By`／`Claude-Session` 行、PR 本文末尾に指定の行。
- 検証は合成データ・偽SMTP・一時ディレクトリだけ（実DB・鍵・volume・docker・実SMTP・実メールに触れない）。出力は `set -o pipefail; <コマンド> 2>&1 | tail -n 80`。ブラウザー検査は Playwright 1.56.1 を `/tmp/sem-browser` に入れ `NODE_PATH=/tmp/sem-browser/node_modules`。実機（実SMTP・実メール・パスキー）は未実施として報告し、2026-12-13 の V4・V8 は流用しない。
- 各PRの前後に Notion 台帳と「SEM 開発ダッシュボード」を更新する（実施／未実施・ローカル／CI／実機を混ぜない）。

## Review Focus

1. **確認メールを別の端末・メールアプリのブラウザーで開く**（最も起きやすい）：開いた側は `busy-elsewhere` で「初期設定を始めたブラウザーでこのリンクを開いてください」と出し、トークンを消費せず、元のタブは `mail-sent-verify` のまま（Task 3 の `first-setup-browser.cjs`「別ブラウザーで確認リンク」、Task 2 の `VerifyNeedsSession`）。
2. **メールの到着を待つ間の無操作**：確認待ちの画面が状態を読み続け、15分の無操作で切れないこと。絶対60分で切れたら③の内容が消え、コードからやり直しになること（Task 2 の `PollKeepsSession`・`SessionEndClearsMail`、Task 3 の画面の定期読取）。
3. **保存し直した後に古いメールのリンクを開く**：400 `verification` で「新しい確認メールのリンクを開いてください」と出し、確認済みにならないこと（Task 2 の `ResaveInvalidatesLink`、Task 3 の画面の文言）。
4. **③と④の間にコンテナが再起動（sem-cd の更新など）**：DB にメール設定の行は無く、新しいコードの後は③からやり直しになること（Task 2 の `RestartLosesMail`、Task 3 で `state` が `mail` になる表明を追加）。
5. **管理画面で受信確認の後のパスキー再認証を取り消す**：候補は `Verified` のまま残り、「この候補を有効にする」で30分以内にやり直せること（Task 1 の `mail-settings-browser.cjs`「確認後の再認証の取消」）。

---

### Task 1: 保存で即送信・確認で反映（`mail-settings-view.js`）

サーバー（`Sem.Authentication`）は変えない。対象は `#/admin/mail` と、端末リンク経路の `#/account/setup`（`setup-view.js` が `ctx.setup=true` で同じビューを埋め込む）。

**Files:**
- Modify: `src/Sem.Web/ProductUI/mail-settings-view.js`
- Modify: `scripts/mail-settings-browser.cjs`（補助 `saveDraft`／`sendTest`／`verifyViaLink` と 4〜8・10・11・15節）
- Modify: `scripts/authentication-source-checks.py`（2480〜2500行の `_ms_view` の表明に連鎖の表明を足す）
- Modify: `docs/ui/MAIL-SETTINGS-CONNECTION.ja.md`、`docs/runtime/MAIL-SETTINGS-WEB-DESIGN.ja.md`（画面の流れ・10章④⑤）、`docs/auth/FIRST-SETUP-MAIL-FIRST-DESIGN.ja.md`（状態行に「Task 1 実装済み」だけ）

**Interfaces:**
- Consumes: 既存API `/api/admin/mail-settings/{state,reauth-options,draft,test-send,verify,activate}`（応答の形は変わらない）
- Produces（画面のDOM。検査が使う）：
  - `#mail-save` の文言：管理＝`保存して確認メールを送る（パスキーで確認）`、初期設定＝`保存して確認メールを送る`
  - `#mail-test-send` の文言：`確認メールを再送（<伏せた宛先> 宛）`（id は変えない。Draft の候補にだけ出る現行の条件のまま）
  - `#mail-verify` の文言：管理＝`受信を確認して有効にする（パスキーで確認）`、初期設定＝`受信を確認して有効にする`
  - 関数 `saveAndSend()`（旧 `saveDraft()`）、`confirmAndActivate()`（旧 `verify()`）。`testSend()`・`activate()` は残す（再送・手動の有効化）
  - `uncertain.kind` に `'draft'` が来たら再送後に test-send へ、`'verify'` が来たら再送後に activate へ続ける

- [ ] **Step 1: ブラウザー検査を新しい流れへ書き換える（失敗する状態にする）**

`scripts/mail-settings-browser.cjs`：
- 補助 `saveDraft(c, v)` を `saveAndSend(c, v)` に：`#mail-save` を押し、`waitStatus(c, 'ok', '確認メールを送りました')`。`sendTest` は「再送」の検査だけで使う。
- 4・5節：`check(apiPosts('draft').length === before.d + 1 && apiPosts('test-send').length === before.t + 1, '保存1回で draft→test-send を1回ずつ（再認証は保存の1回だけ）')`、`check(posts.filter(x => x.path.endsWith('/reauth-options')).length === before.r + 1, '保存と送信で再認証は1回')`、`dblclick('#mail-save')` でも draft・test-send は各1回。
- 6〜7節を統合：`#mail-verify` を押すと verify→state→reauth-options(activate)→activate の順（`posts` の path の順序で表明）、`await waitStatus(admin, 'ok', '設定を切り替えました')`、`#mail-current` の `data-state === 'active'`。他の管理者の確認は従来どおり拒否。
- 新しい小節「確認後の再認証の取消」：仮想認証器を外して（または `navigator.credentials.get` を `NotAllowedError` で失敗させて）`#mail-verify` → 候補 `data-state === 'verified'`・`#mail-activate` が有効・通知に「受信は確認済みです」、続けて `#mail-activate` で切り替わる。
- 新しい小節「切替の競合」：verify の直後に別の管理者が巻き戻して epoch を進め（`page.route` で activate の前に1回だけ）、activate は 409 `expectedEpoch` → 「設定は他の操作で更新されています」・候補は `verified` のまま。
- 10節：送信失敗（`address-rejected`）の後、候補は `draft`・`#mail-test-send`（再送）が出る・`#mail-activate` は無効。
- 新しい小節「再送の上限」：`page.route('**/test-send', … 429 …)` の注入で「テスト送信の上限（1時間に5回）に達しました」。
- 11節：draft の通信断→`#mail-retry` で同じ `operationId` の draft を再送し、続けて test-send が1回だけ走る。
- 15節（初期設定）：`#mail-save` で保存と送信、リンクから `#mail-verify` で確認と有効化（再認証なし）、続けて次の段階（最初のキー登録）へ進む。

- [ ] **Step 2: 失敗を確かめる**

Run: `set -o pipefail; dotnet publish src/Sem.Web -c Release -o /tmp/sem 2>&1 | tail -n 3; dotnet publish tests/Sem.Authentication.Fixture -c Release -o /tmp/sem-auth-fixture 2>&1 | tail -n 3; NODE_PATH=/tmp/sem-browser/node_modules SEM_PRODUCT_DLL=/tmp/sem/Sem.Web.dll SEM_AUTH_FIXTURE_DLL=/tmp/sem-auth-fixture/Sem.Authentication.Fixture.dll SEM_FOCUSED_MAIL_SETTINGS=1 node scripts/product-authentication-browser.cjs 2>&1 | tail -n 20`
Expected: FAIL（`状態表示に「確認メールを送りました」(ok)が出ません`）

- [ ] **Step 3: `mail-settings-view.js` を実装する**

- `saveAndSend()`：入力検査と `reauthenticate('draft')` は現行の `saveDraft` のまま。`finishDraft` が成功したら同じ `run` の中で `S.candidate.revision.id` に対して test-send を送り、`finishTest` で結果を出す（成功の通知 `確認メールを送りました。受信したメールのリンクを開き、「受信を確認して有効にする」を押してください。`、失敗は既存の `TEST[code]` に `候補は保存しました。「確認メールを再送」で送り直せます。` を続ける）。保存が失敗したら送らない。
- test-send の 429：`explain` に `what === 'test-send' && r.status === 429` の分岐を足し `テスト送信の上限（1時間に5回）に達しました。しばらく待ってから「確認メールを再送」を押してください。`。
- `confirmAndActivate()`：verify が 200 で形が正しければ `loadState(false)`→`S.candidate?.revision.id === sent.revision && activatable(S.candidate)` のときだけ `reauthenticate('activate')`→activate（`expectedEpoch: S.epoch`）→`finishSwitch`。verify の失敗は現行の扱い。再認証の取消・失敗・activate の 409 は `finishSwitch`／`run` の既存の扱いに任せ、取消のときの通知は `受信は確認済みです。「この候補を有効にする」から確認後30分以内に有効にできます。`（`e.name === 'NotAllowedError'` の場合だけ `confirmAndActivate` の中で置き換える）。
- `resend()`：`op.kind === 'draft'` は `finishDraft` の後に test-send を続ける、`'verify'` は成功後に `confirmAndActivate` と同じ後半を続ける。
- 文言の変更は Interfaces の3つと、`paintCandidate` の説明文（「保存すると確認メールを送ります」）だけ。巻き戻しは変えない。

- [ ] **Step 4: 静的検査の表明を足す**

`scripts/authentication-source-checks.py` の `_ms_view` の節に：`'function saveAndSend()' in _ms_view and 'function confirmAndActivate()' in _ms_view`、`saveAndSend` 本体で `'draft'` の送信が `'test-send'` より前、`confirmAndActivate` 本体で `'verify'`→`loadState(`→`reauthenticate('activate'`→`'activate'` の順、既存の `"call('verify'" not in _ms_view.split('function verify()')[0]` は `function confirmAndActivate()` に置き換える。

- [ ] **Step 5: 通ることを確かめる**

Run: Step 2 と同じコマンド
Expected: `メール送信設定UI集中HTTPS N検査: 成功`

Run: `set -o pipefail; for s in test-scope-checks browser-ci-checks mock-checks ui-inventory-checks authentication-source-checks; do python3 scripts/$s.py; done 2>&1 | tail -n 20`
Expected: 全て終了コード0

- [ ] **Step 6: 文書と Commit**

`MAIL-SETTINGS-CONNECTION.ja.md` に新しい流れ（保存＝送信、確認＝有効化、取消時は Verified で残る）と検証の区分を書く。

```bash
git add src/Sem.Web/ProductUI/mail-settings-view.js scripts/mail-settings-browser.cjs scripts/authentication-source-checks.py docs/ui/MAIL-SETTINGS-CONNECTION.ja.md docs/runtime/MAIL-SETTINGS-WEB-DESIGN.ja.md docs/auth/FIRST-SETUP-MAIL-FIRST-DESIGN.ja.md
git commit -m "メール送信設定：保存で確認メールを送り、受信確認で有効にする（初回設定のメール先行 PR①）"
```

---

### Task 2: 初期化待ちホストの③のAPIと④の一括保存（画面は使わない）

既存の画面・段階語・`/api/first-setup/admin` の応答は変えない。③で確認済みのときだけ、④がその設定を同じトランザクションで有効化する。確認済みでなければ現行どおり（環境変数・DB の有効設定でメール、無ければ `handoff`）。

**Files:**
- Create: `src/Sem.Authentication/Mail/SetupMailProbe.cs`（`SetupMailInput`・`SetupMailProbeHooks`・`SetupMailProbe`）
- Modify: `src/Sem.Authentication/MailSettingsEndpoints.cs`（`MailSettingsRules.ParseFirstSetup` を足す）
- Modify: `src/Sem.Hosting/PrivilegedSetupOperator.cs`（`SetupMailActivation`・`IssueAsync` の引数）
- Modify: `src/Sem.Hosting/FirstSetupStartup.cs`（`CreateMailProtector`・`CreateAdminAsync` の引数）
- Create: `src/Sem.Web/Runtime/FirstSetupMail.cs`
- Modify: `src/Sem.Web/Runtime/FirstSetupGate.cs`（`SessionEnded`）
- Modify: `src/Sem.Web/Runtime/FirstSetupHost.cs`（2経路・本文上限の引数・`mailProbe`）
- Modify: `src/Sem.Web/Runtime/FirstSetupStorage.cs`（コンストラクター・④へ渡す・成功で `Clear`）
- Create: `tests/Sem.Hosting.Checks/FakeSmtpServer.cs`（`tests/Sem.MailSettings.Checks/FakeSmtpServer.cs` の写し）
- Create: `tests/Sem.Hosting.Checks/FirstSetupMailChecks.cs`
- Modify: `tests/Sem.Hosting.Checks/Program.cs`（133行の後に `await FirstSetupMailChecks.RunAsync();`）
- Modify: `tests/Sem.Hosting.Checks/Sem.Hosting.Checks.csproj`（`FirstSetupMail.cs` のリンク）
- Modify: `tests/Sem.Hosting.Checks/FirstSetupCodeChecks.cs`（`SessionEnded` の検査）
- Modify: `tests/Sem.Hosting.Checks/FirstSetupAdminChecks.cs`・`FirstSetupStorageChecks.cs`（`FirstSetupStorage` のコンストラクターを直接使う箇所があれば引数を足すだけ）
- Modify: `scripts/authentication-source-checks.py`（2292行付近の初回設定の節）
- Modify: `docs/auth/FIRST-SETUP-MAIL-FIRST-DESIGN.ja.md`（状態行に「Task 2 実装済み」だけ）

**Interfaces:**
- Consumes: なし（Task 1 とは独立）
- Produces:
  - `public sealed record SetupMailInput(string Host, int Port, MailSecurity Security, string? Username, string? Password, string FromAddress, string FromDisplayName, string Recipient)`（`ToString()` は `"SetupMailInput(redacted)"`）
  - `public static (string OperationId, SetupMailInput Input) MailSettingsRules.ParseFirstSetup(JsonElement root)`：項目はちょうど `operationId, host, port, security, username, password, fromAddress, fromDisplayName, recipient`。`operationId` は `^[0-9a-f]{32}$`（違えば `MailSettingsInputException("operationId")`）。他は `ParseDraft` と同じ規則（`port` は数値・587/465/2525、IPリテラル拒否、パスワードは前後の空白を保つ）。**ユーザー名ありでパスワード空は `password`**（引き継ぐ有効設定が無い）。`recipient` は `ConfiguredEmailSender.ValidAddress`・254字以下（違えば `recipient`）。
  - `public sealed class SetupMailProbeHooks { bool AllowLoopback; bool Plaintext; Func<int,int>? PortMap; Func<string, CancellationToken, Task<IPAddress[]>>? Resolve; }`（全て `init`。`Plaintext` は `SecureSocketOptions.None` に写す）
  - `public static class SetupMailProbe { public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15); public static Task<string> SendAsync(SetupMailInput input, OutgoingEmail mail, SetupMailProbeHooks? test, CancellationToken ct); }`（`MailProbe.SendAsync` に `MailProbeTarget` と `MailProbeOverride` を作って渡し、`MailProbe.Code(result)` を返す）
  - `public sealed record SetupMailActivation(string Host, int Port, MailSecurity Security, string? Username, byte[]? ProtectedPassword, string FromAddress, string FromDisplayName)`（`ToString()` は redacted。`Sem.Hosting` 名前空間）
  - `PrivilegedSetupOperator.IssueAsync(string email, string displayName, bool reissue, CancellationToken ct, bool terminal = false, bool web = false, SetupMailActivation? mail = null)`
  - `public IDataProtector FirstSetupStartup.CreateMailProtector()`（`DataProtectionProvider.Create(new DirectoryInfo(product.Authentication.KeysDirectory), b => b.SetApplicationName(AuthenticationPipeline.ProtectionApplicationName).DisableAutomaticKeyGeneration()).CreateProtector(ConfiguredEmailSender.ProtectionPurpose)`。呼ぶたびに作る＝②で作った鍵をそのまま読む）
  - `FirstSetupStartup.CreateAdminAsync(string email, string displayName, TextWriter log, CancellationToken ct = default, SetupMailActivation? mail = null)`
  - `internal sealed class FirstSetupMail(FirstSetupStartup startup, TextWriter log, SetupMailProbeHooks? probe = null)`：
    - `public const int SendLimit = 10; public static readonly TimeSpan SendInterval = TimeSpan.FromMinutes(1), TokenLifetime = TimeSpan.FromMinutes(30);`
    - `public Task<FirstSetupStorage.Reply> SaveAndSendAsync(string operationId, SetupMailInput input, CancellationToken ct)`
    - `public FirstSetupStorage.Reply Verify(string token)`
    - `public SetupMailActivation? Verified { get; }`、`public string Stage { get; }`（`"mail"`／`"mail-sent-verify"`／`"verified"`）、`public void Clear()`
  - `FirstSetupGate.SessionEnded`（`public Action? SessionEnded { get; set; }`。セッションが無操作・絶対期限で終わったとき、ロックの外で1回呼ぶ）
  - `FirstSetupHost.MailRoute = "/api/first-setup/mail"`、`MailVerifyRoute = "/api/first-setup/mail/verify"`、`MailBodyLimit = 8 * 1024`
  - `FirstSetupHost.RunStartupAsync(..., CancellationToken stop = default, Action<WebApplication, SessionPost>? routes = null, SetupMailProbeHooks? mailProbe = null)`
  - `FirstSetupStorage(FirstSetupStartup startup, FirstSetupStage stage, IDisposable? lease, TextWriter log, FirstSetupMail mail)`、`public bool AcceptsMail { get; }`（`phase == Phase.Admin`）
  - HTTP（どちらも検証済み限定セッション・Origin・CSRF・JSON限定）：
    - `POST /api/first-setup/mail`：成功 200 `{"stage":"mail-sent-verify","result":"accepted"}`、送信失敗 200 `{"stage":"mail","result":"<結果コード>"}`、入力 400 `{"code":"invalid-input","field":"<項目>"}`、形（余分・欠落・重複）400 `{"code":"input"}`、送信の間隔・回数 429 `{"code":"rate-limited"}`、段階B以外・④実行中 409 `{"code":"state"}`／`{"code":"busy"}`、送信中の別要求 409 `{"code":"busy"}`、鍵を読めない 503 `{"reason":"maintenance"}`（何も保持しない）
    - `POST /api/first-setup/mail/verify`：`{"token":…}`。成功 200 `{"stage":"admin"}`、無効・期限切れ・使用済み・送信前 400 `{"code":"verification"}`

- [ ] **Step 1: ゲートの通知の検査を書く（`FirstSetupCodeChecks.cs`）**

```csharp
var ended = 0; var clock = new ManualClock(T0); var g = new FirstSetupGate(clock, new StringWriter()); g.SessionEnded = () => ended++;
g.Start(); /* ログのコードで Verify → session */ clock.Advance(FirstSetupGate.SessionIdle); g.Access(session);
Check(ended == 1, "無操作で終わったら SessionEnded を1回");
/* 新しいコード→新しいセッション。10分ごとに Access して60分 */ Check(ended == 2, "絶対期限でも1回");
g.Access(null); Check(ended == 2, "終わった後の読取では呼ばない");
```

- [ ] **Step 2: ③④の検査を書く（`FirstSetupMailChecks.cs`、`static class FirstSetupMailChecks` の `public static async Task RunAsync()`）**

`FirstSetupAdminChecks` と同じ合成配置・`Run`（`ManualClock` を `FirstSetupStartup(..., clock)` へ）で、`RunStartupAsync(..., mailProbe: new SetupMailProbeHooks { AllowLoopback = true, Plaintext = true, PortMap = _ => smtp.Port, Resolve = (h, _) => … })`。`smtp-a.example.invalid` は `127.0.0.1`、`internal.example.invalid` は `10.0.0.1` に解決する表。偽SMTPは `accept`・`authfail`。④の送信は `MailFactory`（記録用）。各 `Check` の条件とラベル：

| 名前 | 条件 |
|---|---|
| `MailBoundary` | 平文HTTPは 404、Origin 不一致 403 `origin`、セッションなし 403 `session`、CSRF なし 400 `csrf`、本文 8KiB 超 413、`port:"587"` は 400 `invalid-input` `field=port`、`host:"192.0.2.1"` は `field=host`、余分な項目は 400 `input`、`operationId` が GUID 形式は `field=operationId`。1KiB を超え 8KiB 以下の本文（長いパスワード）は受け付ける |
| `MailStageA` | 段階A（②の前）は 409 `state`、②の後は受け付ける |
| `MailSaveSends` | accepted：200 `{"stage":"mail-sent-verify","result":"accepted"}`、偽SMTPに1通・宛先は `recipient`・認証のユーザー名とパスワード（前後の空白を含む）が入力どおり、本文に `https://localhost:19876/#mail-verify=` ＋43字が1つ、ログ `SEM_SETUP_MAIL result=accepted` が1行、`GET state` は `{"stage":"admin"}` のまま、DB の `MailSettingsRevisions`・`MailSettingsState` は0行 |
| `MailDoubleSubmit` | 同時に2件（別 operationId）は1件が 409 `busy`、送信は1通。同じ operationId の再送は同じ応答で送信を増やさない |
| `MailProbeFailure` | `authfail` は 200 `{"stage":"mail","result":"auth-failed"}`・ログ `result=auth-failed`。`internal.example.invalid` は `address-rejected`・偽SMTPへの接続0 |
| `MailSendLimit` | 1分以内の2回目は 429 `rate-limited`（送信しない・ログなし）。時計を1分ずつ進めて合計10回送った後の11回目も 429 |
| `MailKeysUnreadable` | 鍵ディレクトリの鍵ファイルを退避した配置：503 `{"reason":"maintenance"}`・送信0・`Stage == "mail"` |
| `VerifyToken` | 誤りは 400 `verification`、正しいトークンは 200 `{"stage":"admin"}`・ログ `SEM_SETUP_MAIL_VERIFIED`、同じトークンの2回目は 400 |
| `VerifyExpired` | 30分進めると 400 `verification` |
| `ResaveInvalidatesLink` | 2回送った後、1回目のトークンは 400、2回目は 200。確認済みの後に保存し直すと確認済みの印が消える |
| `VerifyNeedsSession` | 別のブラウザー（セッションなし）の verify は 403 `session` で、その後も元のセッションでトークンが使える |
| `PollKeepsSession` | 送信後、10分ごとに `GET state` を5回（計50分）→ verify 200 |
| `SessionEndClearsMail` | 絶対60分でセッション終了→新しいコードのセッションで旧トークンは 400、`FirstSetupMail.Stage == "mail"` |
| `AdminBundle` | 確認済みで④：200 `{"stage":"mail-sent","mail":"sent"}`、`MailSettingsRevisions` は1行（`State=Verified`・`CreatedBy==VerifiedBy==` 作成した利用者・`CreatedAt==VerifiedAt`・入力どおりの値）、`ProtectedPassword` を製品の鍵で復号すると入力のパスワード、`MailSettingsState`（`Active`＝その改訂・`Previous` null・`Epoch=1`・`ChangedBy` 同）、`Audits` に `Action="mail-settings.activated"` で `Detail` に値が無い、確認トークンは `psw:` でない、④のメールは `MailFactory` に1通、③の内容は消える |
| `AdminBundleExisting` | 前の試行の有効設定（`Epoch=1`）と迷子の `Draft` 改訂を合成で置いた配置：`Epoch=2`、旧有効と迷子の Draft は `Superseded`、`Previous` null |
| `AdminBundleRollback` | `CREATE TRIGGER fail_mail BEFORE INSERT ON MailSettingsState …RAISE(ABORT…)`（既存の状態行なし）で④は 500 `failed`、利用者・`SiteStates`・`EmailTickets`・`MailSettingsRevisions` は0行。トリガーを消して④を再試行すると 200（③の内容は残っている） |
| `AdminMailFailedKeepsMail` | `MailFactory` を失敗にした④は 502 `mail-failed`、DB の有効設定は残る、もう一度の④（送信成功）は同じ利用者行の再発行で 200 |
| `AdminWithoutMailUnchanged` | ③をしていない配置の④は現行どおり（メール未設定は `handoff`、`SEM_MAIL_*` ありは `mail-sent`）。`MailSettings*` は0行 |
| `RestartLosesMail` | 確認済みの後にホストを止めて同じ配置で再起動：`MailSettings*` は0行、新しいセッションの `FirstSetupMail.Stage == "mail"` |
| `MailNoLeak` | 全応答・ログ（コード行を除く）にホスト名・ユーザー名・パスワード・宛先・トークン・`Exception`・番兵のパスが無い。ログの `SEM_` 行は既知の固定語の正規表現だけ |

- [ ] **Step 3: 失敗を確かめる**

Run: `set -o pipefail; dotnet build tests/Sem.Hosting.Checks -c Release 2>&1 | tail -n 30`
Expected: コンパイルエラー（`SetupMailProbeHooks`・`FirstSetupHost.MailRoute`・`FirstSetupGate.SessionEnded` が無い）

- [ ] **Step 4: `Sem.Authentication` の窓口を作る**

`SetupMailProbe.cs` と `MailSettingsRules.ParseFirstSetup` を Interfaces のとおりに。`ParseFirstSetup` は既存の private の `Exactly`／`Text`／`ValidHost` を使う。

- [ ] **Step 5: `PrivilegedSetupOperator.IssueAsync` に一括保存を足す**

既存の `SaveChangesAsync` の後、`CommitAsync` の前で、`mail` が null でなければ同じトランザクションで：①有効・直前・それ以外の `Draft`／`Verified` の改訂を全て `Superseded`（`RowVersion+1`）、②新しい改訂（`State="Verified"`、`CreatedAt=VerifiedAt=now`、`CreatedBy=VerifiedBy=user.Id`、`RowVersion=1`、`Security` は `SslOnConnect`→1）、③`MailSettingsState`（無ければ `Epoch=1` で追加、あれば `Epoch+1`）を `ActiveRevisionId`＝新改訂・`PreviousRevisionId=null`・`ChangedAt=now`・`ChangedBy=user.Id`、④`Audit { ActorId=user.Id, Action=MailSettingsService.ActivatedAction, EntityId=revision.Id, At=now, Detail="初回設定の切替：変更項目=<旧有効改訂と違う項目名。無ければ全項目>" }`、⑤2回目の `SaveChangesAsync`。例外は既存の `catch` で全体を巻き戻す。

- [ ] **Step 6: `FirstSetupStartup` を変える**

`CreateMailProtector()` を足す。`CreateAdminAsync(..., SetupMailActivation? mail = null)`：`var ready = mail is not null || product.Mail is not null || await HostOperator.MailMaybeConfiguredAsync(product, ct);` を現行の `mail` 変数の代わりにし、`IssueAsync(..., terminal: !ready, web: true, mail)`（2か所）。送信はコミット後に現行の `OperatorMailAsync`（DB の有効設定＝今書いた設定を読む）。

- [ ] **Step 7: `FirstSetupGate.SessionEnded` を実装する**

`Expire` がセッションを終えたかを返し、`Access`・`Verify`・`Renew` がロックを出た後に `SessionEnded?.Invoke()`。

- [ ] **Step 8: `FirstSetupMail` を実装する**

- `SaveAndSendAsync`：ロック内で「送信中なら 409 busy」「同じ operationId の直前の結果があれば返す」「`SendInterval`・`SendLimit`（`startup.Clock`）を超えれば 429」を判定して送信中にする。ロックの外で `startup.CreateMailProtector().Protect(UTF8(password))`（例外は 503 maintenance として何も変えず送信中を解く）→トークン（32バイトの乱数の Base64url）→`OutgoingEmail(SemMessageId.For("first-setup-mail", <トークンの SHA-256 の16進>), recipient, "SEM 初期設定：メール送信の確認", <固定文＋リンク＋「30分以内に1回だけ有効」「心当たりがなければ破棄」>)` を `SetupMailProbe.SendAsync`。結果をロック内で反映：accepted なら入力（保護済みパスワード）・トークンのハッシュ・期限を保持し確認済みの印を消す、失敗なら入力だけ保持してトークンを捨てる。いずれも `SEM_SETUP_MAIL result=<code>` を1行。送信の回数は送信を試みた回数で数える。
- `Verify`：保持中のハッシュと `FixedTimeEquals`、期限内なら確認済みにしてハッシュを消し `SEM_SETUP_MAIL_VERIFIED`。
- `Verified`：確認済みのときだけ `SetupMailActivation` を返す。`Clear()`：保持を全て消す（保護済みパスワードの配列は `ZeroMemory`）。

- [ ] **Step 9: `FirstSetupHost`・`FirstSetupStorage` を配線する**

- `RunStartupAsync`：`var mail = new FirstSetupMail(startup, error, mailProbe); gate.SessionEnded = mail.Clear;`、`new FirstSetupStorage(startup, stage, lease, error, mail)`、`Build(..., mail)`。
- `PreconditionsAsync(HttpContext c, AuthenticationSettings settings, int limit = BodyLimit)`、`ReadBodyAsync(HttpRequest request, int limit, CancellationToken ct)`。`sessionPost` と同じ境界で本文を `JsonDocument` のまま返すローカル関数 `SessionDocumentAsync(HttpContext c, int limit)` を `Build` の中に作る（`MaxDepth = 2`）。
- `MapPost(MailRoute)`：`SessionDocumentAsync(c, MailBodyLimit)`→`storage.AcceptsMail` でなければ 409（④実行中は `busy`、それ以外は `state`）→`MailSettingsRules.ParseFirstSetup`（`MailSettingsInputException` は `field=e.Code`、`body` は `input`）→`mail.SaveAndSendAsync(...).WaitAsync(c.RequestAborted)`。
- `MapPost(MailVerifyRoute)`：`sessionPost(c, ["token"])`→`mail.Verify`。
- `FirstSetupStorage.ExecuteAdminAsync`：開始時に `var activation = mail.Verified;` を取り `startup.CreateAdminAsync(email, displayName, log, CancellationToken.None, activation)`、`MailSent` なら `mail.Clear()`。`AcceptsMail` を足す。

- [ ] **Step 10: 既存の検査・静的検査を合わせる**

- `Sem.Hosting.Checks.csproj` の FirstSetup の `ItemGroup` に `<Compile Include="../../src/Sem.Web/Runtime/FirstSetupMail.cs" Link="Linked/FirstSetupMail.cs" />`。
- `scripts/authentication-source-checks.py` の初回設定の節：`_fsh` に `'"/api/first-setup/mail"'`・`'MailBodyLimit = 8 * 1024'`・`'MailSettingsRules.ParseFirstSetup'`・`'gate.SessionEnded'`、`FirstSetupMail.cs` に `'SEM_SETUP_MAIL result='`・`'SEM_SETUP_MAIL_VERIFIED'`・`'CreateMailProtector()'`・`'FixedTimeEquals'` があり `'.Message'`・`'Console.'`・`'ILogger'`・`'PrivilegedSetup'` が無い、`FirstSetupStartup.cs` に `'DisableAutomaticKeyGeneration()'`・`'ConfiguredEmailSender.ProtectionPurpose'`、`setup_operator` に `'PreviousRevisionId = null'`・`'MailSettingsService.ActivatedAction'`、`'FirstSetupMailChecks.RunAsync' in tests/Sem.Hosting.Checks/Program.cs`、`SetupMailProbeHooks` は `src/Sem.Web` では `FirstSetupHost.cs`・`FirstSetupMail.cs` 以外に現れない（製品は渡さない）。

- [ ] **Step 11: 通ることを確かめる**

Run: `set -o pipefail; dotnet run --project tests/Sem.Hosting.Checks -c Release 2>&1 | tail -n 40`
Expected: 終了コード0、`FirstSetupMailChecks` の成功行

Run: `set -o pipefail; dotnet run --project tests/Sem.MailSettings.Checks -c Release 2>&1 | tail -n 5; dotnet run --project tests/Sem.PrivilegedSetup.Checks -c Release 2>&1 | tail -n 5; python3 scripts/authentication-source-checks.py 2>&1 | tail -n 3; python3 scripts/storage-source-checks.py 2>&1 | tail -n 3`
Expected: 全て終了コード0（既存の管理画面・CLI・ホスト運用者の挙動は不変）

Run: `set -o pipefail; dotnet publish src/Sem.Web -c Release -o /tmp/sem 2>&1 | tail -n 3; NODE_PATH=/tmp/sem-browser/node_modules SEM_PRODUCT_DLL=/tmp/sem/Sem.Web.dll SEM_FOCUSED_FIRST_SETUP=1 node scripts/first-setup-browser.cjs 2>&1 | tail -n 5`
Expected: `初回設定の画面の集中検査 N検査: 成功`（画面と段階語が変わっていないこと）

- [ ] **Step 12: Commit**

```bash
git add src/Sem.Authentication/Mail/SetupMailProbe.cs src/Sem.Authentication/MailSettingsEndpoints.cs src/Sem.Hosting/PrivilegedSetupOperator.cs src/Sem.Hosting/FirstSetupStartup.cs src/Sem.Web/Runtime/FirstSetupMail.cs src/Sem.Web/Runtime/FirstSetupGate.cs src/Sem.Web/Runtime/FirstSetupHost.cs src/Sem.Web/Runtime/FirstSetupStorage.cs tests/Sem.Hosting.Checks scripts/authentication-source-checks.py docs/auth/FIRST-SETUP-MAIL-FIRST-DESIGN.ja.md
git commit -m "初期化待ちホスト：メール設定の保存・確認のAPIと、管理者作成での一括有効化を足す（画面は未使用。初回設定のメール先行 PR②）"
```

---

### Task 3: 初回設定の画面を新しい順にし、④で確認済みを必須にする

**Files:**
- Modify: `src/Sem.Hosting/FirstSetupStartup.cs`（`MailStepRequired`・`Browser` の削除・`mail-required`）
- Modify: `src/Sem.Hosting/PrivilegedSetupOperator.cs`（`psw:` の発行を削除）
- Modify: `src/Sem.Web/Runtime/FirstSetupStorage.cs`（段階語・`HandOff`／トークンの削除・`mail-required`）
- Modify: `src/Sem.Web/Runtime/FirstSetupHost.cs`（冒頭の説明のコメントだけ）
- Modify: `src/Sem.Web/ProductUI/first-setup.html`、`src/Sem.Web/ProductUI/first-setup-view.js`
- Create: `tests/Sem.Hosting.Checks/FirstSetupMailHost.cs`（集中検査用の合成ホスト）
- Modify: `tests/Sem.Hosting.Checks/Program.cs`（`--first-setup-mail-host` の分岐）
- Modify: `tests/Sem.Hosting.Checks/FirstSetupAdminChecks.cs`、`FirstSetupStorageChecks.cs`、`FirstSetupMailChecks.cs`
- Modify: `tests/Sem.PrivilegedSetup.Checks/Program.cs`（16節）
- Modify: `scripts/first-setup-browser.cjs`、`scripts/browser-ci-checks.py`（`test_first_setup_screen_stage_bounded`）、`.github/workflows/main-integration.yml`（「初回設定の画面」の step）、`scripts/authentication-source-checks.py`（196行・2295〜2297行）
- Modify: `docs/auth/FIRST-SETUP-WEB-DESIGN.ja.md`、`docs/runtime/MAIL-SETTINGS-WEB-DESIGN.ja.md`（QMAIL4 の例外）、`docs/auth/INIT-STORAGE-DEPLOY.ja.md`（Web経路：SMTP が要る・`handoff` なし）、`docs/auth/FIRST-SETUP-MAIL-FIRST-DESIGN.ja.md`（状態を「実装済み」に）

**Interfaces:**
- Consumes: Task 2 の `FirstSetupMail`（`Stage`・`Verified`・`Clear`）、`CreateAdminAsync(..., SetupMailActivation? mail)`、`IssueAsync(..., mail)`、2つの経路
- Produces:
  - `public bool FirstSetupStartup.MailStepRequired()`：`product.Mail is null` か、DB に `MailSettingsState.ActiveRevisionId IS NOT NULL` の行がある（読み取り専用SQL・読めなければ true）
  - `FirstSetupAdminOutcome` から `Browser` を削除。`CreateAdminAsync` は `mail is null && MailStepRequired()` なら `Rejected("mail-required")`、`IssueAsync(..., terminal: false, web: true, mail)`
  - `IssueAsync` は `terminal && web` なら `ArgumentException`（`psw:` を作らない）。`web` は再発行の規則（`psw:` 以外の有効なリンク・グラントがあれば `PendingExists`）にだけ使う
  - `GET /api/first-setup/state` の段階 B：`MailStepRequired() && mail.Verified is null` なら `mail.Stage`（`"mail"`／`"mail-sent-verify"`）、それ以外は `"admin"`。`POST /storage` の成功も同じ段階語を返す
  - `POST /api/first-setup/admin`：未確認で 409 `{"code":"mail-required"}`。`handoff`・`mail=browser`・`token` の応答とログは無くなる
  - 画面の区画：`mail`（`#fs-mail-form`：`#fs-mail-host`・`#fs-mail-port`〔587/465/2525〕・`#fs-mail-security`〔starttls/ssl〕・`#fs-mail-username`・`#fs-mail-password`〔`autocomplete="new-password"`〕・`#fs-mail-from`・`#fs-mail-from-name`・`#fs-mail-recipient`、送信ボタン `保存して確認メールを送る`）、`mail-sent-verify`（`確認メールを再送`・`入力をやり直す`）、`mail-confirm`（`受信を確認して設定する`）。`handoff` 区画は「通常起動を待つ」表示だけに残し、`#fs-handoff-go` は削除
  - 合成ホスト：`Sem.Hosting.Checks.dll --first-setup-mail-host <stage-a|env-mail>`（`SEM_FIRST_SETUP_MAIL_DIRECTORY` に合成領域。受信したメールの本文を `<dir>/mail-<n>.txt`〔0600〕へ、④のメールを `<dir>/admin-mail.txt` へ書く）

- [ ] **Step 1: ホストの検査を新しい順へ書き換える（失敗させる）**

- `FirstSetupAdminChecks.cs`：`StageABrowser` を `StageAMailRequired` に（②の後 `state` は `{"stage":"mail"}`、④は 409 `{"code":"mail-required"}`・利用者0行）。`Concurrency`・`AlreadyAdmin`・`AlreadyInitialized` は `NewStageB(..., mail: true)`（環境変数あり・DB の有効設定なし＝③を飛ばす配置）に変え、`Concurrency` の表明を「両方 200 `mail-sent`・作成1回」に。`NoLeak` の `tokenBodies.Length >= 2` を削除。
- `FirstSetupStorageChecks.cs`：メールなしの配置の 197・203・277・379・437行の期待値を `{"stage":"mail"}` に。
- `FirstSetupMailChecks.cs`：`AdminWithoutMailUnchanged` を `EnvSkipOnlyWithoutDbActive` に置き換え（`SEM_MAIL_*` ありで DB の有効設定なし→②の後 `admin`・④は環境変数で送る。同じ配置で DB に有効設定を合成で置く→`state` は `mail`・④は 409 `mail-required`）。段階語の表明を足す：送信後 `mail-sent-verify`、確認後 `admin`、`mail-failed` の後も `admin`（確認済みが残る）、再起動後 `mail`（Review Focus 4）。
- `tests/Sem.PrivilegedSetup.Checks/Program.cs` 16節：`Web(..., terminal: true)` の発行をやめ、`psw:` の行を合成で直接置く（`Id="psw:"+Guid`・`Hash=TokenHash(token)`・15分・`PendingUntil`＝＋60分）。公開API の確認が `mail-pending` になること、`IssueAsync(..., terminal: false, web: true)` の再発行の規則は従来の表明のまま。`IssueAsync(terminal: true, web: true)` が `ArgumentException` を投げる表明を足す。

- [ ] **Step 2: 失敗を確かめる**

Run: `set -o pipefail; dotnet run --project tests/Sem.Hosting.Checks -c Release 2>&1 | tail -n 20`
Expected: FAIL（`first-setup-storage: 段階Aで作成：200 {"stage":"mail"}` など）

- [ ] **Step 3: サーバーを実装する**

- `FirstSetupStartup`：`MailStepRequired()`、`CreateAdminAsync` の `mail-required` と `Browser` 分岐の削除（`FirstSetupAdminResult.Token` も削除）。`WebTicketPrefix` と `AdminMissing` の `psw:` の再開規則は残す。
- `PrivilegedSetupOperator`：ticket の `Id` を `terminal ? TerminalTicketPrefix + Guid : Guid` に戻し、`terminal && web` は `ArgumentException`。
- `FirstSetupStorage`：`Phase.HandOff`・`BrowserBody`・`token` を削除。`State()`・`StartAsync` の成功応答の `admin` を「`startup.MailStepRequired() && mail.Verified is null ? mail.Stage : "admin"`」に。`StartAdminAsync` はロック内で同じ条件なら 409 `mail-required`（作成しない・ログなし）。`Ready` から `HandOff` を外す。
- `FirstSetupHost`：冒頭の説明（`handoff`）を新しい段階語と2経路に直す。

- [ ] **Step 4: 画面を実装する（`first-setup.html`・`first-setup-view.js`）**

- `PANELS` に `mail`・`mail-sent-verify`・`mail-confirm`。`refresh` の分岐に `mail`→`mail` 区画、`mail-sent-verify`→`mail-confirm`（URL から受け取ったトークンがあるとき）か `mail-sent-verify`。
- 読込時：`location.hash` が `^#mail-verify=([A-Za-z0-9_-]{43})$` なら値をメモリへ移し、`history.replaceState(null, '', location.pathname)` で URL から消してから `refresh`。`busy-elsewhere` ならその区画に「初期設定を始めたブラウザーでこのリンクを開いてください。」を足し、トークンは送らない。`code` なら「確認の期限が切れました。コードの入力からやり直してください。」。
- `mail` の送信：入力値＋`recipient`＋`operationId: hex32()` を `post('/api/first-setup/mail', …)`（`port` は `Number`）。200 `accepted`→`mail-sent-verify`（`<宛先>に確認メールを送りました。届いたメールのリンクをこのブラウザーで開いてください（30分以内）。`）、200 失敗の結果→`mail` のまま結果コードの日本語（`mail-settings-view.js` の `TEST` と同じ文言をこのファイルに持つ。宛先の説明は「入力した送り先」に直す）、400 `invalid-input`→`field` の入力欄に `aria-invalid`、429→`送信は1分に1回までです。少し待ってから送ってください。`、409 `state`／`busy`→`refresh`。パスワード欄は④へ進むまで残す（再送に使う）。
- `確認メールを再送`：同じ入力を新しい `operationId` で送る。`入力をやり直す`：`mail` 区画へ戻す（入力は残す）。
- `受信を確認して設定する`：`post('/api/first-setup/mail/verify', { token })`。200→トークンを消して `refresh`（④へ）、400→`このリンクは使えません（期限切れ・使用済み、または新しい確認メールを送った後の古いリンクです）。新しい確認メールのリンクを開いてください。`。
- 定期読取：`mail`・`mail-sent-verify`・`admin` の間は `GET state` を `mail-sent-verify` で5秒、他は60秒ごとに読む（段階が変わったときだけ描き直す。入力とフォーカスを保つ）。
- ④：`#fs-email` の初期値は、このタブで③に入れた `recipient`（メモリ）。案内文を「このアドレスに確認メールを送ります。メールのリンクから最初のパスキーを登録します。」に。409 `mail-required`→`refresh`。`ADMIN_ERRORS` に `mail-required: 'メール送信の確認が済んでいません。メール設定からやり直してください。'`。`admin` 区画に `メール設定をやり直す`（`mail` 区画を表示するだけ）。
- `handoff(tokenValue)` 関数・`done?.stage === 'handoff'` の分岐・`#fs-handoff-go` を削除。

- [ ] **Step 5: 集中検査を書き換える**

- `tests/Sem.Hosting.Checks/FirstSetupMailHost.cs`：`MigrationStartupHost` と同じ作法で、合成の空の一時配置（`stage-a`）か、`SEM_MAIL_*` 相当を `ProductSettings.Mail` に入れた段階Bの配置（`env-mail`）に、`FakeSmtpServer("accept")`・`SetupMailProbeHooks`（`smtp.example.invalid`→loopback）・`MailFactory`（ファイルへ書く記録用）で `FirstSetupHost.RunStartupAsync` を `ASPNETCORE_URLS` の上流ポートで起動し、真で戻れば終了コード0で終わる。
- `scripts/first-setup-browser.cjs`：
  - 実製品ホストの部（従来の①②と画面の配布・CSP・`busy-elsewhere`・漏えいの検査は残す）：②の後 `data-state === 'mail'`、`localhost` を入れた送信は `address-rejected` の表示で `mail` のまま、④へは進めない（`/api/first-setup/admin` を直接送ると 409 `mail-required`）。その後ホストを止める（従来の `#setup-confirm` への引き継ぎの部は削除）。
  - 合成ホストの部（`SEM_HOSTING_CHECKS_DLL --first-setup-mail-host stage-a`）：コード→作成→③の送信（二重クリックで POST 1回）→`mail-sent-verify`→`mail-1.txt` のリンクを**別のブラウザー**で開く（「初期設定を始めたブラウザーで」の案内・トークンは URL から消える・状態は不変）→同じブラウザーの新しいタブで開く（URL から消える→`受信を確認して設定する`→`SEM_SETUP_MAIL_VERIFIED`）→元のタブは定期読取で `admin` へ、`#fs-email` の初期値は③の宛先→表示名を入れて登録→`mail-sent`→`SEM_SETUP_DONE`・終了コード0、`admin-mail.txt` のリンクは `/#/account/setup?token=`（`mode=terminal` なし）。再送の小節：再送の後の古いリンクは 400 の文言。
  - 合成ホストの部（`env-mail`）：②を飛ばした段階Bで `admin` が直接出る。
  - 4幅（320・390・768・1440）×明暗で新しい区画が横にはみ出さない。コード・パスワード・宛先・トークンが console・URL・端末ストレージに残らない。
- `.github/workflows/main-integration.yml` の「初回設定の画面」step：`SEM_HOSTING_CHECKS_DLL: /tmp/sem-hosting-checks/Sem.Hosting.Checks.dll` を足し、step 名の範囲の説明を新しい流れに直す（既存の `dotnet publish tests/Sem.Hosting.Checks` の step より後にあることを確かめる）。
- `scripts/browser-ci-checks.py` の `test_first_setup_screen_stage_bounded`：`SEM_HOSTING_CHECKS_DLL` を要求し、`index('dotnet publish tests/Sem.Hosting.Checks') < index('run: node scripts/first-setup-browser.cjs')` を足す（コメントの「合成ホストの発行物は使わない」を直す）。
- `scripts/authentication-source-checks.py`：2297行の要求語を `('SEM_FOCUSED_FIRST_SETUP','SEM_SETUP_CODE','busy-elsewhere','試行回数が多すぎます','SEM_SETUP_DONE','mail-verify=','SEM_SETUP_MAIL_VERIFIED','mail-required','--first-setup-mail-host')` に。2295行に `"'/api/first-setup/mail'"`・`"'/api/first-setup/mail/verify'"`・`'history.replaceState'` を足し、`'mode=terminal'` と `'token='` が `_fsj` に無いこと。196行の `psw:` の一致の表明は残し、`'WebTicketPrefix : '` のような発行の分岐が `setup_operator` に無いことを足す。

- [ ] **Step 6: 通ることを確かめる**

Run: `set -o pipefail; dotnet run --project tests/Sem.Hosting.Checks -c Release 2>&1 | tail -n 40; dotnet run --project tests/Sem.PrivilegedSetup.Checks -c Release 2>&1 | tail -n 5`
Expected: 終了コード0

Run: `set -o pipefail; for s in test-scope-checks browser-ci-checks mock-checks ui-inventory-checks authentication-source-checks storage-source-checks; do python3 scripts/$s.py; done 2>&1 | tail -n 20`
Expected: 全て終了コード0

Run: `set -o pipefail; dotnet publish src/Sem.Web -c Release -o /tmp/sem 2>&1 | tail -n 3; dotnet publish tests/Sem.Hosting.Checks -c Release -o /tmp/sem-hosting-checks 2>&1 | tail -n 3; NODE_PATH=/tmp/sem-browser/node_modules SEM_PRODUCT_DLL=/tmp/sem/Sem.Web.dll SEM_HOSTING_CHECKS_DLL=/tmp/sem-hosting-checks/Sem.Hosting.Checks.dll SEM_FOCUSED_FIRST_SETUP=1 node scripts/first-setup-browser.cjs 2>&1 | tail -n 10`
Expected: `初回設定の画面の集中検査 N検査: 成功`

Run（端末リンク経路が変わらないこと）：`set -o pipefail; dotnet publish tests/Sem.Authentication.Fixture -c Release -o /tmp/sem-auth-fixture 2>&1 | tail -n 3; NODE_PATH=/tmp/sem-browser/node_modules SEM_PRODUCT_DLL=/tmp/sem/Sem.Web.dll SEM_AUTH_FIXTURE_DLL=/tmp/sem-auth-fixture/Sem.Authentication.Fixture.dll SEM_FOCUSED_SETUP=1 node scripts/product-authentication-browser.cjs 2>&1 | tail -n 5`
Expected: `特権初期設定UI集中HTTPS N検査: 成功`

- [ ] **Step 7: 文書と Commit**

`FIRST-SETUP-WEB-DESIGN.ja.md`（3.2 の流れ・3.4 の `psw:` は発行しないが再開判定は残す・5.1・8章の HTTP の面）、`MAIL-SETTINGS-WEB-DESIGN.ja.md`（③のテスト送信は任意の宛先・1ブラウザー・固定文・1分1回／10回）、`INIT-STORAGE-DEPLOY.ja.md`（Web経路は SMTP の入力が要る・環境変数があり DB に有効設定が無いときだけ③を飛ばす）を直し、検証の区分（ローカル／CI／実機未実施）を書く。

```bash
git add src/Sem.Hosting/FirstSetupStartup.cs src/Sem.Hosting/PrivilegedSetupOperator.cs src/Sem.Web/Runtime/FirstSetupStorage.cs src/Sem.Web/Runtime/FirstSetupHost.cs src/Sem.Web/ProductUI/first-setup.html src/Sem.Web/ProductUI/first-setup-view.js tests/Sem.Hosting.Checks tests/Sem.PrivilegedSetup.Checks/Program.cs scripts/first-setup-browser.cjs scripts/browser-ci-checks.py scripts/authentication-source-checks.py .github/workflows/main-integration.yml docs/auth/FIRST-SETUP-WEB-DESIGN.ja.md docs/runtime/MAIL-SETTINGS-WEB-DESIGN.ja.md docs/auth/INIT-STORAGE-DEPLOY.ja.md docs/auth/FIRST-SETUP-MAIL-FIRST-DESIGN.ja.md
git commit -m "初回設定：メール送信の確認を管理者の登録より先にし、確認済みを必須にする（初回設定のメール先行 PR③）"
```

---

## 計画で決めたこと（設計に書かれていない点）

- **Task 2 では段階語を出さない**：現行の画面は知らない段階語で失敗表示になるため、`mail`／`mail-sent-verify` は Task 3 で画面と同時に出す。Task 2 の③は API だけで、未確認の④は現行どおり（`handoff` を含む）。
- **③で確認済みになってからの有効期限**は設けない（管理画面の「確認から30分」は持ち込まない）。限定セッションの絶対60分で消える。
- **④の初期値**：API は宛先を返さないので、③を送ったタブのメモリにある宛先だけを初期値にする。確認リンクを開いた新しいタブでは空欄。
- **再送**は③の保存のやり直し（同じ入力・新しい operationId）。経路は設計の2つだけにする。パスワード欄は④へ進むまで画面に残す。
- **④の一括保存は、有効・直前に加えて迷子の Draft／Verified も Superseded にする**（残すと管理画面に「候補」として出るため）。監査は `mail-settings.activated` を1行。
- **`psw:` の新規発行の削除**に合わせて `Sem.PrivilegedSetup.Checks` 16節は行を合成で置く形に変える。公開API の `psw:` の確認と起動時の再開判定は、更新前に発行済みの行のために残す。
- **ブラウザー検査**：実製品ホストは偽SMTPへ送れないので、③の成功から④までは `Sem.Hosting.Checks` の合成ホスト（`--first-setup-mail-host`）で確かめ、CI の step に `SEM_HOSTING_CHECKS_DLL` を足す。

## Self-Review

- 設計の対応：3章→Task 1、4.1〜4.4→Task 2（API・保持・鍵・トークン・セッション終了・一括保存・送信の制限・ログ）と Task 3（段階語・順番の強制・飛ばす条件・`handoff`／`psw:` の削除・画面・同じブラウザー）、5章の分割→各タスク、6章の検証→Task 2 の表と Task 3 の集中検査。
- 型と名前：`SetupMailInput`／`SetupMailProbeHooks`／`SetupMailActivation`／`FirstSetupMail`（`SaveAndSendAsync`・`Verify`・`Verified`・`Stage`・`Clear`）／`MailStepRequired()` は Task 2・3 で同じ綴り。応答の `Reply` は `FirstSetupStorage.Reply` を共用。
- Review Focus の5項目は、それぞれ Task 1〜3 の名前付きの検査へ割り当てた。
