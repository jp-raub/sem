# メールなしログインの設計（設計のみ・未実装）

## 位置づけ

要件F02・T04の「利用済み端末でメール入力なしにログインを試行できるようにする」を、現行の標準パスキー基盤（[NATIVE-FOUNDATION](NATIVE-FOUNDATION.ja.md)・[PRODUCT-CONNECTION](PRODUCT-CONNECTION.ja.md)）の上でどう実現するかを決めるための設計書。**この文書はコードを変更しない。実装・検証はまだ行っていない。** [IMPLEMENTATION-MAP](../ui/IMPLEMENTATION-MAP.ja.md) の順6「既存端末のメール入力なしログインは後続要求として実装し、現在のデモで満たしたとしない」に対応する。CLAUDE.mdの「対象外（後続）」に当たるため、着手の時期は利用者が判断する（[判断が要る点](#6-利用者の判断が要る点)）。

表記：**【事実】**＝このリポジトリのコード・.NET 10.0.15の参照アセンブリ／XML文書で確認した。**【推測】**＝標準仕様やライブラリの一般的な挙動からの見込みで、合成環境または実機で未確認。**【未確認】**＝実機・実ブラウザーでしか確かめられない。

## 1. 現状の事実

### 1.1 ログイン経路（メール指定のみ）

| 項目 | 内容 | 根拠 |
|---|---|---|
| 操作 | `/api/auth/{action}` の `login-options`・`login`・`logout` の3つだけ。メールなしの操作は無い。 | `src/Sem.Authentication/ApplicationLoginEndpoints.cs:49-57` |
| 入力 | `login-options` は `{"email"}`、`login` は `{"credential"}` の単一プロパティだけを受け付ける（余分・重複は400）。 | 同 `:180-182`、`:253-266` |
| options | `FindByEmailAsync` → `Enabled && EmailConfirmed` でなければ `ValidationException`（400・共通本文）。該当すれば `SignInManager.MakePasskeyRequestOptionsAsync(owner)` で**そのユーザーの鍵だけを `allowCredentials` に並べた**optionsを返す。 | 同 `:184-203` |
| 一回限りの消費 | 標準optionsの `challenge` のハッシュを、ランダムなHttpOnly Cookie（`__Host-SEM-LoginAttempt`）と結び付けてプロセス内に保持。容量4096件・5分・一回限り。満杯なら429。 | `src/Sem.Authentication/LoginAttemptStore.cs:9-32`、`ApplicationLoginEndpoints.cs:192-198` |
| 署名検証 | `clientDataJSON` からchallengeを読み、上記を消費してから `SignInManager.PasskeySignInAsync(credential)`。暗号検証は標準基盤だけが行う。 | `ApplicationLoginEndpoints.cs:205-225`、`LoginAttemptStore.cs:33-39` |
| セッション | 成功後に `Enabled && EmailConfirmed` を再確認し、独自のsession claim付きで `SignInWithClaimsAsync`。以後の要求は毎回 Enabled・EmailConfirmed・SecurityStamp・失効表を確認する。 | `ApplicationLoginEndpoints.cs:226-236`、`AuthenticationSession.cs:33-44`、`AuthenticationPipeline.cs:99-108` |
| HTTP境界 | POST限定・query禁止・本文4KiB／64KiB・JSON厳格・Origin完全一致・CSRF。**ログインAPIは `JsonPostBoundary` を使わず独自実装のまま**（同等の検査を持つ）。 | `ApplicationLoginEndpoints.cs:35-157`、`JsonPostBoundary.cs:10-17` |
| 流量 | `LoginPolicy`＝IP別毎分60要求・待ち行列なし。`/api/auth/csrf` と `/api/auth/{action}` が同じ区画を共有する。 | `AuthenticationPipeline.cs:119-123`、`:206-216` |
| エラー | 例外は一律「ログインできませんでした。ページを再読み込みしてお試しください。」（400／401）。 | `AuthenticationPipeline.cs:211-215` |

### 1.2 パスキー登録時の設定

| 項目 | 内容 | 根拠 |
|---|---|---|
| RP・UV | `IdentityPasskeyOptions` は `ServerDomain=RelyingPartyId`、`UserVerificationRequirement="required"` の2つだけを設定。 | `AuthenticationPipeline.cs:89-92` |
| residentKey | **（Q14で変更済み）現在は `ResidentKeyRequirement="required"`。以下の「設定していない＝既定の `"preferred"`」は変更前の調査時点の記述**。変更前は.NET 10の既定値 `"preferred"`。XML文書は「新規作成時だけに効き、サーバー側では強制しない」と明記。 | 同上、`/opt/dotnet/packs/Microsoft.AspNetCore.App.Ref/10.0.15/ref/net10.0/Microsoft.AspNetCore.Identity.xml`（`IdentityPasskeyOptions.ResidentKeyRequirement`） |
| UV要件の範囲 | `UserVerificationRequirement` は作成と要求（assertion）の両方に効く（XML文書）。標準実装はUVフラグが無いassertionを拒否する（実装内の文言 “User verification is required, but the authenticator data flags did not have the 'UserVerified' flag.”）。 | 同XML、`Microsoft.AspNetCore.Identity.dll` の文字列 |
| user entity | 登録時の `PasskeyUserEntity` は `Id=ユーザーID`（＝`userHandle` になる）、`Name=UserName ?? Email`、`DisplayName=表示名`。`UserName` はメールアドレスと同じ値で作成される。 | `AccountPasskeyService.cs:304`、`ApplicationJoinEndpoints.cs:193`、`PasskeyRecoveryCompletionEndpoints.cs:171`、`PrivilegedSetupEndpoints.cs:169`、`JoinService.cs:154`、`src/Sem.Hosting/PrivilegedSetupOperator.cs:61,71` |
| discoverableかどうかの記録 | 保存モデル（標準 `UserPasskeyInfo`）に「discoverableか」の項目は無い。登録時に `credProps` 拡張も要求していない。**サーバーは既存の鍵がdiscoverableかを知る手段を持たない。** | `Microsoft.Extensions.Identity.Stores` のXML（`UserPasskeyInfo` の項目一覧）、コード内に `credProps` の参照なし |
| 鍵の一意性 | 同じcredential IDは別ユーザーへ登録できない（標準の “The credential is already registered for a user.” と、各登録経路の重複検査）。 | `AccountPasskeyService.cs:358`、`JoinService.cs`・`PrivilegedSetupService.cs:123` 等 |
| 自動検査の仮想認証器 | 既存のブラウザー検査はすべて `hasResidentKey:true`。**discoverableでない鍵の挙動は自動検査で一度も確かめていない。** | `scripts/authentication-native-browser.cjs:41`、`scripts/product-authentication-browser.cjs:27`、`scripts/account-passkey-browser.cjs:64` |

### 1.3 標準基盤（.NET 10）で「メールなし」がどこまでできるか

- **【事実】** `SignInManager.MakePasskeyRequestOptionsAsync(TUser? user)` と `IPasskeyHandler.MakeRequestOptionsAsync(TUser? user, …)` の引数は**null許容**（.NET 10.0.15の参照アセンブリをリフレクションで確認）。nullなら特定ユーザーの `allowCredentials` を持たないoptionsになる。
- **【事実】** 標準実装はassertion時に、credential IDからのユーザー解決（`UserManager.FindByPasskeyIdAsync`）と `userHandle` の照合を持つ（実装内の文言 “The authenticator response was missing a user handle.”、“The provided user handle '…' does not match the credential's user handle '…'”、“The provided credential does not belong to the specified user.”）。
- **【推測】** したがって `MakePasskeyRequestOptionsAsync(null)` → `PasskeySignInAsync(credential)` の組み合わせで、**署名・challenge・Origin・RP・UV・userHandle照合をすべて標準基盤に任せたまま**、credential IDからアカウントを解決できる。暗号処理の独自実装は要らない。合成環境（仮想認証器）での確認はPR①の完了条件にする。
- **【推測】** 標準実装はassertionの状態（options・対象ユーザー）をIdentityの一時Cookieへ保存する（DLL内に `PasskeyState`・`Identity.TwoFactorUserId` の文字列がある）。同じブラウザーで2つのoptionsを並行発行すると後の方で上書きされ、先の方は失敗する＝安全側に倒れる。

### 1.4 ログイン画面（固定mockと製品UI）

- **【事実】** 採用mockのログイン画面（`src/Sem.Web/wwwroot/account-notifications.js` の `loginPage`）は「メールアドレス」1欄＋「パスキーでログイン（デモ）」＋「パスキーを利用できない場合」。**メールなしログインのボタン・リンク・説明は固定mockに無い。** メール欄は `autocomplete="username webauthn"` を持つ（conditional UIの自動入力候補を出すための属性）。旧デモ `wwwroot/app.js:29` はパスコード方式で、採用対象ではない。
- **【事実】** 製品UI（`src/Sem.Web/ProductUI/authentication.js:38`）はmockと同じDOM・CSSを製品側JSで描画し、メール欄は「必須」表示・`autocomplete="username webauthn"`。`supported()` は `isSecureContext` と `PublicKeyCredential.parseRequestOptionsFromJSON` の有無だけを見る（`:9`）。`navigator.credentials.get` は明示ボタン経由の通常要求だけで、`mediation:'conditional'` は使っていない（`:44-51`）。
- **【事実】** 「パスキーを利用できない場合」の説明（`:31`）は「メールだけではログインできません」等を述べ、メールなしログインには触れていない。

### 1.5 アカウント存在の漏えい（現状）

> **更新（Q15）**：メール指定経路の漏えいは [LOGIN-OPTIONS-NO-ENUMERATION](LOGIN-OPTIONS-NO-ENUMERATION.ja.md) で解消した（下の記述は設計時点の事実）。§6の7は「抑える」で確定。

- **【事実】** `login-options` は、存在しない／無効なメールなら400、有効なら200と**そのユーザーのcredential IDの一覧**を返す（`ApplicationLoginEndpoints.cs:187-200`）。[NATIVE-FOUNDATION](NATIVE-FOUNDATION.ja.md) も「optionsの成功有無や時間差からアカウント存在を完全に隠す保証ではない」と記している。メール指定経路は**現在すでに**存在を推測させうる。
- **【事実】** 本人セッションDTOはID・表示名・管理フラグだけで、メール・鍵は返さない（`AuthenticationPipeline.cs:267-273`）。

### 1.6 失効まわり（現状）

- **【事実】** 管理者起点・ホスト緊急の復旧は、ユーザーを停止してSecurityStampを更新し、その人の鍵をすべて削除する（`PasskeyRecoveryService.cs:266-274`、`PasskeyRecoveryCompletionService.cs:149-156`）。
- **【事実】** アカウント管理での個別の鍵削除は行を消すだけで、SecurityStampは変えない（`AccountPasskeyService.cs:466-467`）。削除済みの鍵では新規ログインできないが、その鍵で作った既存セッションは残る（メール指定経路でも同じ。本設計の範囲外）。

## 2. 要件の解釈と非目標

### 解釈

| 要件 | 解釈 |
|---|---|
| 利用済み端末でメール入力なしに**試行**できる | 「その端末（または同期・近接で使える認証器）に、このRPのdiscoverableなパスキーがある」ときに、メールを打たずにパスキー認証を始められる。**成功を約束しない**＝鍵が無い・非discoverable・非対応なら従来経路へ案内する。 |
| 使えるパスキーからアカウントを解決し、必ず本人認証 | アカウントは認証器が返したcredential ID＋`userHandle` から**サーバーが**解決する。UV必須の署名検証が通ったときだけセッションを出す。 |
| 履歴だけの認証省略をしない | 「前回この端末でログインした」ことを理由に、assertionを省略したりセッションを延長・自動発行したりしない。 |
| メール平文のブラウザー保存による代用をしない | localStorage／Cookie／IndexedDB等にメールアドレスを保存して自動入力する方式は採らない。（認証器自身が `user.name` としてメールを保持し、アカウント選択に表示するのはWebAuthnの通常動作で、サイトのブラウザー保存ではない。§1.2） |
| 鍵なし・取消・非対応・複数アカウント・既存キー互換 | §3・§4で個別に扱う。 |
| メール指定の従来経路を残す | `login-options`（email）＋`login` は変更しない。メールなしは**追加**の経路。 |
| すべての既存端末で即利用可能とは断定しない | 既存の鍵がdiscoverableかはサーバーが知らない（§1.2）。画面・文書・報告で「既存端末ですぐ使える」と書かない。 |
| 暗号検証を独自実装しない／UV必須 | §1.3の標準API（null user）だけを使う。`UserVerificationRequirement="required"` を維持する。 |
| アカウント存在漏えいを抑える | メールなし経路は**ユーザーに依存しないoptions**を返す＝options段階で漏えいしない。失敗応答は共通化する（§4.1）。 |

### 非目標（この設計で扱わない）

- 新しい認証要素（パスワード・メールリンクだけのログイン・SMS）。
- 「ログイン状態を保持する」等のセッション延長、端末記憶による認証省略。
- メール指定経路の存在漏えいの全面的な解消（§6の判断点として挙げるだけ）。
- 複数プロセス・複数replicaでのchallenge共有（現行と同じくプロセス内。[NATIVE-FOUNDATION](NATIVE-FOUNDATION.ja.md) の段階境界のまま）。
- 実DB・実鍵・実volume・公開実認証での確認（利用者作業）。
- 固定mock（`wwwroot/` の171資産）の変更。

## 3. 方式案

いずれの案もサーバー側は共通の**案S**を前提にする。

### 案S（共通のサーバー側）：ユーザーに依存しないoptions＋標準のuserHandle解決

- 新しい操作 `POST /api/auth/passkey-options`（仮称）。本文は空オブジェクト `{}` だけ（余分な項目は400）。HTTP境界は `login-options` と同じ（Origin・CSRF・JSON厳格・4KiB）。
- `MakePasskeyRequestOptionsAsync(null)` で `allowCredentials` が空のoptionsを作り、challengeを `LoginAttemptStore` に登録して返す。**どのユーザーも検索しないので、応答はアカウントの有無に依存しない。**
- 署名の送信は既存の `login` をそのまま使う（`{credential}`・challenge消費→`PasskeySignInAsync`→Enabled/EmailConfirmed再確認→session claim）。標準実装がcredential IDからユーザーを解決し、`userHandle` の欠落・不一致を拒否する（§1.3）。
- 失敗はすべて既存と同じ共通本文。credential不明・署名不正・無効化済み・UV無しを応答で区別しない（診断ログは固定語の分類だけ。credential ID・userHandle・メールは記録しない）。
- 流量・容量は§4.2のとおり、メール指定経路と分ける。

### 案A：conditional UI（メール欄の自動入力候補）※固定mockのDOMのまま

- ログイン画面の表示時に、`PublicKeyCredential.isConditionalMediationAvailable()` が真なら案Sのoptionsを取得し、`navigator.credentials.get({mediation:'conditional', publicKey, signal})` を待機させる。既存のメール欄（`autocomplete="username webauthn"`）にパスキー候補が出て、選ぶとUV→署名→`login`。
- 利用者がメールを入力して「パスキーでログイン」を押したら、待機中のconditional要求を `AbortController` で中断してから従来経路を実行する（1画面で同時に1要求だけ）。
- **長所**：固定mockのDOM・文言を変えずに載る（属性は既にある）。鍵が無い端末では何も表示されないだけで、従来経路の邪魔をしない＝「鍵なし」「非対応」を自然に扱える。
- **短所**：候補が出るか・どう見えるかはブラウザー・OS・パスワード管理ソフト次第【未確認】。利用者が「メールなしで入れる」ことに気づきにくい。待機中もchallengeを1件占有する（§4.2）。

### 案B：明示ボタン（モーダル要求）※固定mockに置き場所が無い

- 「メールアドレスを入力せずにパスキーでログイン」等のボタンを押したら、案Sのoptionsで通常（モーダル）の `navigator.credentials.get` を呼ぶ。端末内の鍵・同期済みの鍵・近接端末（QR）を含むブラウザーの選択画面が出る【推測】。
- **長所**：利用者の操作で始まるので分かりやすい。conditional UI非対応のブラウザーでも動く見込み【推測】。
- **短所**：**固定mockにボタンの置き場所が無い**。製品側JSでボタンを足すことはwwwrootの171資産を変えないが、「採用mockが正」の方針から利用者の承認が要る。鍵が無い端末では「パスキーが見つからない」系のブラウザー表示になり、利用者を戸惑わせうる。

### 案C：サイト側の補助ヒント（不採用を推奨）

- 「この端末で以前ログインした」ことを示す、**個人情報を含まない**目印（例：ブール値）をブラウザーに保存し、ある端末だけ案Bのボタンを強調・案Aを自動開始する。
- **推奨しない理由**：(1) 目印は端末の鍵の有無を保証しない（鍵の削除・復旧・同期の変化を知らない）。(2) 要件の「履歴だけの〜」に近づき、誤解を招く。(3) CLAUDE.mdの「localStorageを製品の実動作へ流用しない」に抵触しうる。(4) 案A・Bは目印なしで成立する。採る場合も**認証の可否・省略には一切使わず、表示の順序だけ**に限る（§6）。

### 既存の鍵がdiscoverableでない場合の扱い

- **【事実】** サーバーは既存の鍵がdiscoverableかを知らない（§1.2）。登録時の既定は `residentKey:"preferred"`。
- **【推測】** 多くのプラットフォーム認証器・同期パスキーは "preferred" でdiscoverableに作るが、記憶領域の小さい一部のセキュリティキー等は非discoverableで作りうる。旧main・旧DBから引き継いだ鍵の作成条件も、ここでは確認できない。
- 非discoverableの鍵は、`allowCredentials` が空の要求では**認証器から見つからない**（WebAuthnの仕様上）。案Aでは候補に出ないだけ、案Bでは「見つからない」系の表示になる【未確認：表示はブラウザー次第】。
- 扱い（推奨）：
  1. **従来経路を常に同じ画面に残す**（要件）。メールなしで見つからなければメール指定で入れる。
  2. 断定しない案内文：「この端末のパスキーによっては、メールアドレスの入力が必要です」程度。どの鍵が非対応かは表示しない（分からないため）。
  3. 再登録の促し（任意・判断点）：メール指定でログインできた人へ、アカウント管理の既存の「パスキーの追加」（メール確認つき・メール送信が使える配置のみ）を案内する。**自動で促すかは判断点。** サーバーは非discoverableかを判定できないので、「メール指定でログインした」ことだけを根拠に全員へ出すことになる。
  4. 新規登録の設定（Q14で "required" に確定）：`ResidentKeyRequirement` を `"required"` にすると、以後の登録はdiscoverableに限られる。代わりに、discoverableを作れない認証器では**登録自体が失敗する**【推測】。招待登録・追加・復旧・特権初期設定の4経路すべてに効く。
  5. `credProps` 拡張で登録時にdiscoverableかを受け取って記録する案は、標準の保存モデルに項目が無いため新しい表とmigrationが要る（CLAUDE.md 4）。表示の出し分け以外に効果が乏しいので、推奨しない。

## 4. 脅威と扱い

### 4.1 アカウント列挙

| 経路 | 扱い |
|---|---|
| メールなし options | ユーザー検索をしないため、応答（状態・本文・長さ）がアカウントの有無に依存しない。容量満杯時の429だけは全員共通。 |
| メールなし login | 失敗は共通本文。credential不明（標準のユーザー解決で失敗）と署名不正の**処理時間の差**は残りうる【推測】。ただし、試すには有効なcredential IDが要り、それは本人の認証器か、既存のメール指定optionsの `allowCredentials` からしか得られない。credential IDを知っても秘密鍵なしにはログインできない。 |
| メール指定経路 | 現状の漏えい（§1.5）は**変わらない**。メールなし経路を足しても悪化はしない。解消（未登録メールにも見かけ上のoptionsを返す等）は別判断（§6）。 |
| Signal API | `PublicKeyCredential.signalUnknownCredential` 等で、削除済みの鍵を認証器の候補から消せる【未確認：対応ブラウザーは限られる】。使うには「このcredentialは不明」とクライアントへ伝える必要があり、その情報を得るのは**その鍵を持つ端末だけ**なので、列挙の悪化は小さい。採否は判断点。 |

### 4.2 流量・容量

- **【事実】** `LoginAttemptStore` はプロセス内・容量4096件・5分。メール指定経路では「有効なメールを知っている」ことがoptions発行の前提だった。
- メールなし options は**誰でも条件なしに**発行できるため、容量を埋める攻撃がメール指定経路より容易になる。案Aは画面を開くだけで1件占有する。
- 推奨：
  - メールなし用の試行台帳を**メール指定と別の容量**にする（同じクラスの別インスタンス、または区分つき）。満杯でもメール指定経路は止まらない。
  - 流量の区画を分ける（例：`sem-native-login-discoverable`、IP別。値は実装PRで決め、検査で固定）。`/api/auth/csrf` と共有している現行の `LoginPolicy`（毎分60）を食い合わない。
  - 案Aは「表示ごとに即発行」ではなく、メール欄にフォーカスが来たとき・可視のときに限って発行し、期限（5分）を過ぎたら再取得する。タブを開いたままの放置で台帳を占有し続けない。
  - 待機中のconditional要求は、画面遷移・ログイン成功・従来経路の開始で必ず中断する。

### 4.3 失効・SecurityStamp・無効化

- メールなしでもセッション発行は既存 `login` の同じ処理を通る（§3案S）。**SecurityStamp・独自session claim・失効表・毎要求の再確認は変わらない。**
- 復旧で鍵を全削除＋stamp更新された人：古い鍵はcredential IDが見つからず失敗（共通本文）。新しい鍵では入れる。
- 無効化（`Enabled=false`）・未確認：標準の事前確認（`ActiveUserConfirmation`、`AuthenticationPipeline.cs:276-279`）と、成功後の再確認（`ApplicationLoginEndpoints.cs:226-231`）で拒否される。
- 個別削除済みの鍵：新規ログインは失敗する。既存セッションが残る点は現行と同じ（§1.6）。変えるなら別PR・別判断。
- 認証器側に削除済みの鍵が残り、候補に出続ける（取消）：選んでも失敗するだけ。案内文は「このパスキーは使えません。別のパスキーかメールアドレスでお試しください」程度にとどめ、理由（削除・復旧・別アカウント）は出さない。

### 4.4 複数アカウント

- 同じ端末に、このRPの別アカウントの鍵が複数あれば、ブラウザー／OSのアカウント選択に `user.name`（メール）・表示名が並ぶ【推測：表示はブラウザー次第】。選ばれたcredentialのIDと `userHandle` から一意に解決される（credential IDは全体で一意、§1.2）。
- ログイン中に別アカウントで入り直すには、現行どおりログアウトが先。ログイン画面はログイン中には出ない。
- 共用端末では、選択画面に他人のメールが見える【推測】。これは認証器の表示で、サイトは制御できない。案内文で触れるかは判断点。

### 4.5 その他

- **userHandle**：標準実装が欠落・不一致を拒否する（§1.3）。独自に照合を重ねない（重複実装は差異の原因になる）。検査では「userHandleを改変した送信」「別ユーザーのuserHandle」を拒否することを確かめる。
- **再送・並行**：既存の一回限り消費（`LoginAttemptStore`）と標準の状態Cookieがそのまま効く。メール指定とメールなしのoptionsを同じブラウザーで交互に取った場合、後勝ち・先は失敗（§1.3）を検査で固定する。
- **demo配置**：実認証の明示モードだけで有効になる（`MapSemNativeAuthentication`）。既定のdemoには経路を出さず、模擬の「メールなし成功」表示も作らない。
- **ログ**：credential ID・userHandle・メール・Cookie値を記録しない。既存の `SEM_LOGIN_BOUNDARY` と同じ固定語の段階・理由だけ。

## 5. 推奨案・PR分割・検査方針

### 推奨

**案S＋案A（conditional UI）を先に実装し、案B（明示ボタン）は利用者の承認があれば追加する。案Cは採らない。**

- 案Aは固定mockのDOM・文言を変えずに載り、鍵が無い・非discoverable・非対応のときに何も起きない＝従来経路を妨げない。要件の「試行できる」「断定しない」に最も素直。
- 気づきにくさは、既存の案内文（「パスキーを利用できない場合」）の文面の更新で補う（文面変更は判断点）。
- 【確定・Q14】`ResidentKeyRequirement` は `"required"` にした（discoverableを作れない認証器は登録できなくなってよい。メールなしログインを確実にするため）。再登録の促しは出さない。既存の鍵は影響を受けない（[SERVER](EMAILLESS-LOGIN-SERVER.ja.md)）。

### PR分割（1PR＝1接続の目安）

| PR | 内容 | 主な検査 |
|---|---|---|
| ① サーバー：メールなしoptions | `passkey-options` 操作、別容量の試行台帳、別の流量区画、共通の失敗本文、診断の固定語。`login` は変更しない（必要なら試行台帳の区分だけ）。文書（本書の更新・[NATIVE-FOUNDATION](NATIVE-FOUNDATION.ja.md) の契約欄）。 | `Sem.Authentication.Checks`（境界：GET・query・本文・余分項目・CSRF・Origin、容量満杯でもメール指定は発行できる、応答がユーザー有無に依存しない）。`authentication-native-browser.cjs` に仮想認証器での「`allowCredentials` 空→署名→セッション」「userHandle改変の拒否」「削除済み鍵の拒否」「無効化ユーザーの拒否」「再送の拒否」「交互発行の後勝ち」を追加。 |
| ② 製品UI：conditional UI（実施：[画面接続](../ui/EMAILLESS-LOGIN-CONNECTION.ja.md)。集中実行の区画ではなく既存の `product-authentication-browser.cjs` の末尾に追加） | `ProductUI/authentication.js` のlogin画面で `isConditionalMediationAvailable` 判定→待機→`login`、従来経路の開始時に中断、遷移時の中断、期限切れの再取得、失敗時の共通文言。DOMは既存のまま（wwwroot不変）。接続文書 `docs/ui/` を追加。 | `product-authentication-browser.cjs` に集中実行の区画（例：`SEM_FOCUSED_EMAILLESS_LOGIN`）。非対応環境で従来経路だけが動くこと、従来経路の回帰。 |
| ③（判断後）明示ボタン | 案B。製品側JSでボタンを追加（mock外の追加として承認が必要）。 | ②と同じ区画に追加。 |
| ④（判断後）登録設定・再登録の促し・Signal API | `ResidentKeyRequirement`、案内、`signalUnknownCredential` 等。4登録経路への影響を個別に確認。 | 各登録経路の既存ブラウザー検査（招待・追加・復旧・特権初期設定）の回帰。 |

### 自動検査で確かめられること／確かめられないこと

| 観点 | 自動（合成HTTPS・CDP仮想認証器） | 物理認証器・実ブラウザー（人の受入） |
|---|---|---|
| 既存鍵（discoverable）でのメールなしログイン | 可能【推測】：`hasResidentKey:true` の仮想認証器で、`allowCredentials` 空の通常（モーダル）要求は実行できる見込み。 | 各OS・ブラウザーの実プラットフォーム認証器・同期パスキー。 |
| 非discoverableの既存鍵 | 一部可能【推測】：`hasResidentKey:false` の仮想認証器で登録し、メールなしでは見つからず、メール指定では入れることを確認できる見込み。 | 実在のセキュリティキーでの作成結果（discoverableになるか）は実機でしか分からない。 |
| userHandle（欠落・改変・他人） | 可能：送信JSONの改変で標準の拒否を確認。 | 不要。 |
| 複数アカウント | 一部可能：1つの仮想認証器に2ユーザーの鍵を登録できる。**選択画面の操作はCDPで再現できない可能性が高い**【推測】。 | 選択画面の表示・選択。 |
| 鍵なし／取消（削除・復旧後） | 可能：鍵を持たない仮想認証器・削除後の鍵で失敗と共通文言を確認。 | 認証器側に残った鍵の表示。 |
| 非対応 | 可能：`isConditionalMediationAvailable` を持たない状態をスタブして、従来経路だけになることを確認。 | 古いブラウザー・WebView。 |
| conditional UI（案A）の自動入力候補 | **確かめられない可能性が高い**【推測】：ヘッドレスChromiumで自動入力の候補表示と選択を操作できるかは未確認。PR②では、待機の開始・中断・期限切れの再取得・`login` への送信までを、`navigator.credentials.get` の呼び出し引数の検査等で確かめ、候補の表示そのものは実機へ回す。 | 候補の表示・選択・UV。 |
| 失効後と従来経路 | 可能：復旧・無効化・stamp更新後の拒否、従来経路の回帰。 | 不要。 |
| 近接端末（QR）・同期 | 不可。 | 実機。 |

報告では、合成HTTPS＋仮想認証器の結果と、実機・実ブラウザー・公開応答の確認を分けて書く。仮想認証器で通ったことを「既存端末で使える」根拠にしない。

## 6. 利用者の判断が要る点

1. **着手の時期**：CLAUDE.mdではメールなしログインは「後続」。WP順のどこで実装するか。
2. **UIの方式**：推奨は案A（conditional UI、mockのDOMのまま）。案B（明示ボタン）を**固定mockに無い要素として製品側JSへ追加**してよいか。
3. **案内文の変更**：「パスキーを利用できない場合」・ログイン画面の補足文に、メールなしログインと「端末によってはメール入力が必要」を書き足してよいか（製品側JSの文面。wwwrootは変えない）。メール欄の「必須」表示をそのままにするか。
4. **案C（端末の目印）**：採らない推奨でよいか。採る場合も表示の順序だけに限る。
5. **新規登録の `ResidentKeyRequirement`**（Q14で "required" に確定済み。以下は判断時の選択肢）："preferred" のまま（推奨）か、"required" にして非discoverableの登録を拒否するか。
6. **再登録の促し**：メール指定でログインした人へ、パスキー追加（メール確認つき）を案内するか。出す場合の頻度・文面。
7. **メール指定経路の存在漏えい**：現状（未登録メールは400、登録済みはcredential ID一覧つきの200）を、この機会に別PRで抑えるか（見かけ上のoptionsを返す等）。メールなしログインの要件とは独立。
8. **Signal API**：削除済みの鍵を認証器の候補から消す `signalUnknownCredential` 等を使うか（ブラウザー対応は限定的、§4.1）。
9. **個別の鍵削除時のセッション**：削除した鍵で作った既存セッションを失効させるか（現行は残る、§1.6）。メールなしに限らない。
10. **共用端末への注意書き**：アカウント選択に他人のメールが見えうる点を案内するか。
11. **物理認証器の受入範囲**：どのOS・ブラウザー・認証器（同期パスキー／セキュリティキー／近接端末）で人の受入を行うか。
