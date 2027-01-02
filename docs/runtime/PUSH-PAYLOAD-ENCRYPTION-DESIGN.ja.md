# Web Push の本文の暗号化（RFC 8291・aes128gcm）の設計書（T71）

対象：T71「Web Push の本文の暗号化」。端末別テスト通知（T40 PR-2・PR-4）が「テスト通知に本文を載せる」（Q63=B。`docs/runtime/DEVICE-PUSH-DESIGN.ja.md` 付録A）ため、その前提になる。

この文書は設計だけを扱う。コード・migration・検査・固定mock（`wwwroot/`）は変更していない。

- 土台：`origin/main` の `23e6b9a`（2026-12-18 時点）。
- 「事実」は読んだファイルと行番号を示す。「推測」「提案」「判断」は、そうと書く。RFC の数値・手順は**この文書を書いた時点で RFC 本文を開いて照合していない**（記憶に基づく）。実装PRの最初に RFC 本文と突き合わせる。特に自信の低いものは「要確認」と書く。
- 実Pushサービス・実端末・実DB・鍵・Data Protection の鍵束には触れていない。検査・ビルドは実行していない（文書だけの変更）。

---

## 0. 要点（先に結論）

1. **外部ライブラリは足さない（推奨）。** .NET 10 の標準ライブラリ（`ECDiffieHellman`・`HKDF`・`AesGcm`・`RandomNumberGenerator`）で RFC 8291（aes128gcm）を実装する。手順は短く、RFC 8291 付録A のテストベクターで結果をバイト単位で照合できる。既存の `HttpPushSender`（VAPID・SSRF対策・タイムアウト）をそのまま使える。
2. **暗号化は純粋関数の新ファイル**（例：`Runtime/Delivery/PushPayloadEncryption.cs`）に置き、`HttpPushSender` は「本文があれば暗号化した本文と `Content-Encoding: aes128gcm` を付ける」だけを足す。`IPushSender` のメソッドは増やさず、`PushTarget` に**省略可能な本文**を足す（5.1節）。本文のない既存の通知（任意・開催／準備・開始）は今と同じ空本文のまま変わらない。
3. **本文を載せるのは端末別テスト通知だけ**。既存の通知へ広げるかは別判断（Q73）。
4. 本文は**サーバーが固定文から作る短い JSON**（件名・本文。個人情報・イベント名・利用者名・URL を載せない）。暗号化後の全体を 4096 オクテット以内に収め、アプリ側の上限は平文 1024 バイトとする（4章）。
5. 購読の鍵（p256dh・auth）は今は**送信のためには一度も復号されていない**（事実。比較のためだけに復号）。復号は `PushDeviceService` の1か所に新しいメソッドとして置き、テスト送信の1回分だけメモリに持つ（3.5節）。
6. Service Worker（`ProductUI/push-worker.js`）は「本文があり、形が正しければそれを表示、それ以外は今の固定文」に変える。古い Service Worker が残る端末では、しばらく固定文が出る（5.3節・Q71）。
7. 検査は **RFC 8291 付録A のテストベクターの照合を最優先**、次に検査内の復号器での往復、次に既存の偽Pushサービス（loopback の `HttpListener`）で要求の形を確認する。実Pushサービス・実端末での表示は実機（ユーザー作業）。
8. PR は3本（暗号化の部品と検査 → 送信器と Service Worker → T40 PR-2 で使う）。T40 PR-2・PR-4 はこの後。

---

## 1. 目的とスコープ

### 1.1 目的

Web Push の要求本文に、端末だけが読める形で短い文言を載せられるようにする。最初の利用者は端末別テスト通知（T40）で、端末に「テスト通知です」と表示させる（Q63=B）。

### 1.2 スコープ

| 項目 | 今回 |
|---|---|
| RFC 8291（Message Encryption for Web Push）＋ RFC 8188（aes128gcm）の暗号化（送信側のみ） | 入れる |
| `HttpPushSender` で暗号化した本文を送る（VAPID・TTL・Urgency は既存のまま） | 入れる |
| Service Worker が本文を読み、検査して表示する | 入れる |
| 購読の鍵（p256dh・auth）を送信のために復号する経路（1か所） | 入れる |
| 端末別テスト通知（T40 PR-2）で本文を載せる | 入れる（PR-T3。T40 PR-2 と同じPRでもよい。8章） |

### 1.3 非スコープ

- 既存の通知（任意通知・開催／準備通知・本人の開始通知）に本文を載せること。今は固定文のまま。広げるかは別判断（Q73）。
- 旧方式 `aesgcm`（draft の Content-Encoding。`Crypto-Key`・`Encryption` ヘッダーを使うもの）。実装しない（判断：現行の Chrome・Firefox・Safari は aes128gcm に対応している。推測・要確認。`PushManager.supportedContentEncodings` で確かめられる）。
- 受信側（ブラウザー）の復号。ブラウザーが行う。検査の中でだけ受信側の手順を書く（6章）。
- `Topic` ヘッダーによる未配達通知の置き換え（3.3節で扱いだけ決める。今回は付けない）。
- 通知のクリックで開くURLの出し分け（`notificationclick` は今と同じく `/` を開く）。
- 実Pushサービス・実端末での確認（ユーザー作業。6.4節）。
- Notion の要件・台帳・ダッシュボードの更新（親の作業）。

---

## 2. 現状（確認した事実）

### 2.1 送信器

| 事実 | 根拠 |
|---|---|
| `IPushSender.SendAsync(PushTarget, ct)` の1メソッドだけ。結果は `Accepted`／`NotConfigured`／`Transient`／`Permanent`／`Gone` | `src/Sem.Web/Runtime/Delivery/IPushSender.cs:4-16`・`:39-42` |
| `PushTarget` は `Endpoint`・`TtlSeconds`（0〜86400）・`Urgency`（`very-low`／`low`／`normal`／`high`）だけ。`ToString()` は `PushTarget(redacted)`。コメントに「payloadは持たない（暗号化は実装しない。受け取ったService Workerは固定文言を表示する）」 | `IPushSender.cs:20-36` |
| `DisabledPushSender` は常に `NotConfigured` | `IPushSender.cs:44-49` |
| `HttpPushSender` は**空本文**（`new ByteArrayContent([])`）の POST。ヘッダーは `Authorization: vapid t=<JWT>, k=<公開鍵>`・`TTL`・`Urgency` だけ。応答本文は読まない | `HttpPushSender.cs:100-118` |
| リダイレクト不追従・プロキシ／Cookie不使用・接続5秒・全体10秒。endpoint は送信直前に登録時と同じ規則で再検証し、接続先アドレスも内部アドレスを拒否（SSRF） | `HttpPushSender.cs:5-38`・`:55-87`・`:102-103` |
| 応答の分類：2xx＝Accepted、404／410＝Gone、408／429／5xx＝Transient、それ以外（413 を含む）＝Permanent | `HttpPushSender.cs:120-127` |
| VAPID：P-256 の秘密鍵ファイル（PKCS#8 PEM）・件名・公開鍵の3つが揃い、秘密鍵から導出した公開鍵が設定と一致するときだけ署名器を作る。失敗は `NotConfigured`。JWT は ES256・exp＝1時間 | `src/Sem.Web/Runtime/Delivery/PushVapid.cs:7-78` |
| DI は実認証モードだけ。VAPID 設定があれば `HttpPushSender`、無ければ `DisabledPushSender` | `PushDeliveryServiceCollectionExtensions.cs:6-22` |
| 送信器の呼び出しは、任意通知のワーカー（`NotificationWorker.cs:116`）と開催／準備／開始のワーカー（`NotificationWorker.Scheduled.cs:78`）の2か所で、どちらも `new PushTarget(verdict.Endpoint!, ttl)`（本文なし） | grep |

### 2.2 購読の保存と鍵の保護

| 事実 | 根拠 |
|---|---|
| `PushDevice` の列は `Id`・`UserId`・`Endpoint`・`P256dh`・`Auth`・`SecurityStamp`・`SessionHash` | `src/Sem.Storage/Models/Runtime/Models.cs:18` |
| 入力検査：p256dh は base64url（パディング無し・正規形）で 65 バイト・先頭 0x04・P-256 上の有効な点。auth は base64url で 16 バイト | `src/Sem.Web/Runtime/PushDeviceRules.cs:11-15`・`:20`・`:36-48` |
| p256dh・auth は目的別 Data Protection（用途名 `Sem.Push.Subscription.v1`）で暗号化して保存。endpoint は平文（一意索引） | `src/Sem.Web/Runtime/PushDeviceService.cs:19-32`・`:150-154` |
| 復号は**比較のためだけ**（`Compare`。固定時間比較・両鍵を評価・復号できなければ `Invalid`） | `PushDeviceService.cs:49-59`・`:73-75`・`:124`・`:192` |
| 同じ endpoint で鍵が違う登録は 409 `binding`（endpoint だけでの移管を拒否）。鍵が一致して利用者・セッションが違うときは新しい Id で作り直す | `PushDeviceService.cs:19-27` |
| ワーカーの「束縛の指紋」は `Id`・`Endpoint`・`SecurityStamp`・`SessionHash` から作り、**鍵を含まない**。配信表は鍵を複製しない | `src/Sem.Web/Runtime/Delivery/ManualPushPlanner.cs:12`・`:21-22` |
| `Sem.Web` の中で送信のために p256dh・auth を復号する箇所は**無い**（`Unprotect` の呼び出しは `PushDeviceService.Compare` だけ） | grep（`P256dh`・`Unprotect`） |

推測：上の「同じ endpoint で鍵の差し替えを拒否する」「鍵が変わると行が作り直される」ため、1つの端末行の鍵は行の寿命の間は変わらない。送信時に読んだ鍵が古い、という競合は起きない（実装PRで `PushDeviceService` を読み直して確かめる）。

### 2.3 Service Worker

| 事実 | 根拠 |
|---|---|
| 製品側の Service Worker は `src/Sem.Web/ProductUI/push-worker.js`（11行）。`push` で `showNotification('SEM', {body:'SEMからの通知があります', tag:'sem-push'})`、`notificationclick` で `/` を開く。`event.data` は読まない | `push-worker.js:1-11` |
| 配信は `GET /push-worker`（実認証モードだけ・認証不要・`Content-Type: text/javascript; charset=utf-8`・`nosniff`・`Service-Worker-Allowed: /sem-push/`・`Cache-Control: no-cache`）。`wwwroot/` の固定mockではない | `src/Sem.Web/Runtime/PushEndpoints.cs:15`・`:29`・`:34-42`、`docs/ui/PUSH-DEVICE-CONNECTION.ja.md:180-184` |
| 登録は `notification-view.js` の `enable()` の中だけ（`serviceWorker.register('/push-worker',{scope:'/sem-push/'})`）。`/sem-push/` の下に画面は無い | `src/Sem.Web/ProductUI/notification-view.js:117`、静的検査 `scripts/authentication-source-checks.py:1926-1932` |
| 静的検査は Service Worker に `event.data`・`payload`（コメント除く）・`fetch`・`caches`・`importScripts`・`console.` などが無いことを確かめている | `authentication-source-checks.py:1920-1924`、`tests/Sem.Push.Checks/PushChecks.Worker.cs:23-26` |

### 2.4 検査が今あること（この設計で変える箇所）

| 検査 | 行 | 内容 | 変更 |
|---|---|---|---|
| `scripts/authentication-source-checks.py` | 2080 | `HttpPushSender.cs` に `new ByteArrayContent([])` がある | PR-T2 で「本文なしの経路として残る」形に書き換える |
|  | 2081 | `HttpPushSender.cs` に `Aes`・`HKDF`・`ECDiffieHellman`・`Encrypt` が無い（「暗号化（payload）は実装しない」） | PR-T2 で外す。代わりに暗号の語は新ファイルだけにあることを確かめる |
|  | 2087・2089 | 外部HTTP送信は `HttpPushSender.cs` だけ・`IPushSender` の実装も同じ | 守る（暗号化ファイルは HTTP を持たない） |
|  | 1920-1924 | Service Worker に `event.data`・`payload` が無い | PR-T2 で `event.data` の禁止を外し、許す読み方を限定する（5.3節） |
| `tests/Sem.Push.Checks/PushChecks.Worker.cs` | 16・23-26 | 配信本文が `push-worker.js` と一致・`event.data` を含まない | PR-T2 で同じく更新 |
| `tests/Sem.Notification.Checks/HttpSenderChecks.cs` | 116 | 偽Pushサービスが受けた本文が0バイト・`Content-Encoding` が無い | 本文なしの経路の検査として残す。本文ありの検査を足す |

### 2.5 読んでいないもの（推測で補ったところ）

- Notion の要件（F11・N01・D04 など）・台帳の T71 の行・ダッシュボードの質問データ。この文書は `DEVICE-PUSH-DESIGN.ja.md` 1章に引用された範囲だけに頼っている。
- RFC 8291・8188・8030・8292 の本文（この環境で開いていない。記憶に基づく。3章の「要確認」）。
- .NET 10 の API の細部（`ECDiffieHellman.DeriveRawSecretAgreement` の有無・`AesGcm` のコンストラクタ）。.NET 8 以降にあるはず（推測・要確認）。
- 本番イメージ（`mcr.microsoft.com/dotnet/aspnet:10.0`、`deploy/Dockerfile:16`）の OpenSSL で `AesGcm.IsSupported` が真になること（推測：Debian 系の公式イメージは OpenSSL 3 を含むので真。要確認）。
- 各Pushサービス（FCM・Mozilla autopush・Apple）の本文上限の実際の値と、超えたときの応答（413 のはず。推測）。
- 各ブラウザーが Service Worker の更新を確かめる時機（5.3節。仕様の記憶に基づく推測）。

---

## 3. 方式

### 3.1 標準ライブラリで作るか、外部ライブラリを足すか

| 案 | 内容 | 評価 |
|---|---|---|
| **A（推奨）** | .NET 10 の標準ライブラリで RFC 8291 を実装（新ファイル1つ・100行程度の見込み） | 依存を増やさない。既存の `HttpPushSender`（SSRF対策・タイムアウト・応答本文を読まない・静的検査で「外部HTTPは1か所」）をそのまま使える。手順は決まった計算で、RFC 付録A のベクターでバイト一致を確かめられる |
| B | NuGet の Web Push ライブラリ（例：`WebPush`、`Lib.Net.Http.WebPush`）を足す | 送信まで含むものは独自に `HttpClient` を持ち、既存の SSRF 対策・「外部HTTPは `HttpPushSender` だけ」の静的検査（`authentication-source-checks.py:2087`）と重なる。暗号化だけを借りる場合も、依存の追加（推測：古い版は BouncyCastle に依存していた。要確認）とサプライチェーンの確認が要る。VAPID は既に自前で持っている |
| C | 暗号化だけ外部、送信は自前 | B の依存の問題が残り、利点（実装量の削減）は小さい |

**判断：A。** 理由は、(1) 実装量が小さい、(2) RFC のベクターで正しさを機械的に示せる、(3) 既存の送信経路と静的検査の前提を崩さない、(4) 依存の追加は別途の確認が要る。A で付録A のベクターに一致しない状態が2回続いた場合だけ、B（暗号化部分を参考にする・または採用する）を検討する（運用方針の「2回失敗で止める」に合わせる）。

### 3.2 暗号化の手順（RFC 8291 §3・RFC 8188 §2）

記号：`ua_public`＝購読の p256dh（65バイト・非圧縮点）、`auth_secret`＝購読の auth（16バイト）、`as_private`／`as_public`＝送信ごとに作る使い捨ての P-256 鍵（`as_public` は65バイトの非圧縮点）、`salt`＝送信ごとの乱数16バイト。

```
ecdh_secret = ECDH(as_private, ua_public)                      # 32バイト（共有点のX座標）
# RFC 8291 の鍵の結合
PRK_key   = HKDF-Extract(salt = auth_secret, IKM = ecdh_secret) # = HMAC-SHA-256(auth_secret, ecdh_secret)
key_info  = "WebPush: info" || 0x00 || ua_public || as_public  # 14 + 65 + 65 = 144バイト
IKM       = HKDF-Expand(PRK_key, key_info, 32)
# RFC 8188（aes128gcm）
PRK       = HKDF-Extract(salt = salt, IKM = IKM)
CEK       = HKDF-Expand(PRK, "Content-Encoding: aes128gcm" || 0x00, 16)
NONCE     = HKDF-Expand(PRK, "Content-Encoding: nonce" || 0x00, 12)   # 1レコードだけなので SEQ=0、XOR は不要
record    = AES-128-GCM(CEK, NONCE, plaintext || 0x02 || 0x00 * pad)  # 末尾に16バイトの認証タグ。0x02＝最後のレコードの区切り
body      = salt(16) || rs(4・ビッグエンディアン) || idlen(1)=65 || keyid(65)=as_public || record
```

- 見出し（header）は 16＋4＋1＋65＝**86バイト**。
- RFC 8291 は**1レコードだけ**で送ることを求め、`rs` は「平文＋区切り1＋パディング＋タグ16」より大きくすることを求める（RFC 8291 §4。記憶。要確認）。本書は `rs = 4096` に固定する（付録A のベクターも 4096 のはず。要確認）。
- `keyid` には `as_public` を入れる（RFC 8291 §4）。`Crypto-Key` ヘッダーは使わない（それは旧方式 `aesgcm`）。
- 区切り：RFC 8188 で、最後のレコードは `0x02`、それ以外は `0x01`。1レコードなので常に `0x02`。パディングは区切りの後ろの `0x00` の並び。
- HKDF の `Expand` の出力長が 32 以下なので、実体は `HMAC-SHA-256(PRK, info || 0x01)` の先頭を切り出すのと同じ（RFC 8291 §3.4 の疑似コードはこの書き方。記憶）。

.NET 10 の部品（推測・要確認の印のあるものは実装PRで最初に確かめる）：

| 手順 | API |
|---|---|
| 使い捨て鍵 | `ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256)`（送信ごとに作って `Dispose`） |
| 相手の公開鍵の取込み | `ECDiffieHellman.Create(new ECParameters{ Curve = nistP256, Q = {X, Y} })` の `PublicKey`（`PushDeviceRules.IsValidP256Point` と同じ形） |
| 共有秘密（生の X 座標） | `ECDiffieHellman.DeriveRawSecretAgreement(ECDiffieHellmanPublicKey)`（.NET 8 で追加。**要確認**）。`DeriveKeyMaterial`／`DeriveKeyFromHash` はハッシュ後の値を返すので使わない |
| HKDF | `System.Security.Cryptography.HKDF.Extract`／`HKDF.Expand`（`HashAlgorithmName.SHA256`。スパン版） |
| AES-128-GCM | `new AesGcm(cek, tagSizeInBytes: 16)` の `Encrypt(nonce, plaintext, ciphertext, tag)`。`AesGcm.IsSupported` が偽なら暗号化しない（5.1節で `NotConfigured` 扱い） |
| salt | `RandomNumberGenerator.Fill`（16バイト） |
| base64url | `System.Buffers.Text.Base64Url`（既存コードと同じ） |

部品の形（提案）：

```
public static class PushPayloadEncryption
{
    public const int RecordSize = 4096, HeaderLength = 86, TagLength = 16, MaxBodyLength = 4096;
    public const int MaxPlaintextLength = MaxBodyLength - HeaderLength - TagLength - 1; // = 3993
    // 本番：使い捨て鍵と salt をここで作る
    public static byte[] Encrypt(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> uaPublic, ReadOnlySpan<byte> authSecret, int padLength);
    // 決定的な版（付録Aのベクター照合用）。鍵と salt を外から渡す
    public static byte[] Encrypt(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> uaPublic, ReadOnlySpan<byte> authSecret, ECDiffieHellman asKey, ReadOnlySpan<byte> salt, int padLength);
}
```

- `Sem.Web` には `InternalsVisibleTo` が無い（事実：grep）。決定的な版は `public` にするしかない。本番のコードから決定的な版を呼ばないことを静的検査で確かめる（`HttpPushSender` の `IPushEndpointPolicy` の検査用構成と同じ流儀。`authentication-source-checks.py:2089`）。
- 中間値（`ecdh_secret`・`PRK_key`・`IKM`・`PRK`・`CEK`・`NONCE`）は `stackalloc` か使い終わりに `CryptographicOperations.ZeroMemory` で消す（提案。GC の複製までは防げない）。
- 例外：入力の長さ違い・点が不正なら `ArgumentException`／`CryptographicException`。呼び出し側（`HttpPushSender`）がそれを `Permanent` に変える（5.1節）。

### 3.3 HTTP ヘッダー

| ヘッダー | 本文あり | 本文なし（既存） | 根拠・判断 |
|---|---|---|---|
| `Authorization: vapid t=…, k=…` | 既存のまま | 既存のまま | RFC 8292。暗号化と独立 |
| `TTL` | 既存のまま（テスト通知は 60 秒。`DEVICE-PUSH-DESIGN.ja.md` 4.4節） | 既存のまま | RFC 8030 §5.2（必須ヘッダー） |
| `Urgency` | 既存のまま（テスト通知は `normal`） | 既存のまま | RFC 8030 §5.3 |
| `Content-Encoding` | `aes128gcm` | 付けない | RFC 8291 §4・RFC 8188 |
| `Content-Type` | `application/octet-stream` | 付けない（`ByteArrayContent([])` は既定で付けない。推測） | RFC 8291 は値を必須にしていない（記憶。要確認）。多くの実装の慣行に合わせる |
| `Content-Length` | 暗号文の長さ（`ByteArrayContent` が付ける） | `0` | — |
| `Topic` | **付けない** | 付けない | RFC 8030 §5.4（Pushサービスに保留中の同じ Topic の通知を置き換えさせる。値は base64url の文字で32文字以下。記憶・要確認）。テスト通知は押すたびに届くべきで、置き換えは不要。表示の置き換えは Service Worker の `tag` で足りる |
| `Crypto-Key`・`Encryption` | 付けない | 付けない | 旧方式 `aesgcm` のもの |

### 3.4 パディングとレコードサイズ

- `rs` は 4096 に固定（3.2節）。
- パディング：平文＋区切りの長さを **64 の倍数に切り上げる**分だけ `0x00` を足す（提案。最大 63 バイト。上限内に収まる範囲で）。理由：テスト通知の文言は固定なので長さから漏れる情報はほぼ無いが、将来ほかの通知へ広げたとき（Q73）に種類が長さで推測されにくくなる。付録A のベクターの照合では `padLength = 0` を渡す。
- 上限の確認は暗号化の前に行い、超えるなら暗号化しない（4.3節）。

### 3.5 購読の鍵の扱い（既存の保護と、復号する箇所の最小化）

既存の保護（事実。2.2節）：p256dh・auth は目的別 Data Protection で暗号化して保存、比較だけで復号、応答・監査・ログへ出さない。配信表は鍵を複製しない。

追加する復号（提案）：

| 項目 | 設計 |
|---|---|
| 置き場所 | `PushDeviceService` に新しい読取メソッド（例：`OpenKeysAsync(userId, deviceId)` か、テスト送信の Tx の中で行を読んだ直後に呼ぶ `TryOpenKeys(row)`）。用途名 `ProtectorPurpose` を知っているのはこのクラスだけのまま |
| 戻り値 | 新しい型 `PushSubscriptionKeys`（`byte[] P256dh`（65）・`byte[] Auth`（16）。`ToString()` は `PushSubscriptionKeys(redacted)`）。base64url の復号と長さ・点の検査（`PushDeviceRules` の既存関数）をここで行う |
| 失敗 | 復号できない（鍵束の喪失・旧形式）・長さ違い・点が不正 → `null`。呼び出し側は送らずに `failed`（Permanent 相当）を返し、端末行は**消さない**（判断：鍵束の問題は端末の失効と区別できない。利用者は解除→再有効化で直せる。既存の `Compare` の `Invalid` は登録時に置き換える扱いで、送信時に消す前例は無い） |
| 持つ時間 | テスト送信の1回分（Tx の中で読み、Tx の外で `SendAsync` に渡し、終わったら `ZeroMemory`）。フィールド・キャッシュ・配信表には置かない |
| 呼び出し元 | 最初は端末別テスト通知のサービスだけ。ワーカーからは呼ばない（Q73 で広げるまで） |
| 静的検査 | `ProtectorPurpose` の `Unprotect` が `PushDeviceService.cs` だけにあること、`PushSubscriptionKeys` を使うファイルの許可一覧（テスト送信のサービス・`IPushSender.cs`・`HttpPushSender.cs`・暗号化ファイル）を足す |

注意（事実＋推測）：`IDataProtector.Unprotect(string)` は `string` を返す（拡張メソッド）。`string` は消去できないので、base64url の文字列が GC されるまでメモリに残る（推測。.NET の仕様上避けにくい。`Unprotect(byte[])` を使うには保存形式の変更が要るので、今回はしない）。

---

## 4. 本文の中身の方針

### 4.1 形式（提案）

UTF-8 の JSON 1つ。

```json
{ "v": 1, "kind": "test", "title": "SEM", "body": "テスト通知です。この端末で通知を受け取れます。" }
```

| 項目 | 規則 |
|---|---|
| `v` | 形式の版。`1` だけ。Service Worker は `1` 以外を無視して固定文を出す |
| `kind` | 固定語。今回は `test` だけ。Service Worker は表示の `tag` を決めるのに使う（`test`→`sem-push-test`、それ以外→`sem-push`） |
| `title` | 1〜40文字。当初は固定の `SEM`。2027-01-02 からサービス名（[サービス名の接続](../ui/SERVICE-NAME-CONNECTION.ja.md)。本文なしのときの固定文も「お知らせ／新しい通知があります」へ変更） |
| `body` | 1〜120文字。今回は固定の文（上の例。文言は T40 PR-4 で確定） |

- **サーバーのコードに書いた固定文からだけ作る**。利用者の入力・イベント名・利用者名・メールアドレス・日時を入れない（今回）。
- 本文の組み立ては専用の小さな型（例：`PushMessageContent.Test()`）に閉じ、任意の文字列を受け取る公開の入口を作らない（今回）。広げるとき（Q73）に入口を設計し直す。
- `kind` で文言を Service Worker 側に持たせる案（文字列を送らない）との比較は Q70。

### 4.2 載せないもの

- 個人情報（氏名・メール・電話）・秘密値（トークン・鍵・パスワード・招待コード）・内部Id（利用者Id・端末Id・イベントId）・endpoint。
- **URL**。`notificationclick` は今と同じく `/` を開く（Service Worker に固定）。本文に URL を入れると、Service Worker が任意の先を開く入口になるため入れない（判断）。将来入れる場合は「同一オリジンの許可したパスだけ」を Service Worker で検査する（Q73 の時に設計）。
- HTML。Service Worker は `showNotification` に文字列として渡すだけ（通知はプレーンテキストで表示される。推測）。

### 4.3 長さの上限と余白

| 値 | 数 | 根拠 |
|---|---|---|
| Pushサービスが受け付けるべき本文の最小上限 | 4096 オクテット（暗号化後の全体） | RFC 8030 §7.2（記憶。条文の文言は要確認） |
| 見出し | 86 | 3.2節 |
| 区切り＋タグ | 1＋16 | 3.2節 |
| 平文の理論上限 | 4096−86−16−1＝**3993** | RFC 8291 §4 にもこの数が書かれているはず（要確認） |
| **アプリの上限（提案）** | 平文 **1024 バイト**（UTF-8）、パディング込みでも 1088 以下 | 理論上限の約4分の1。Pushサービスごとの差（推測）・将来の項目追加・パディングの余白を見込む |

- 上限を超える本文は**暗号化も送信もしない**。今回は固定文だけなので超えることは無いが、型の生成時に検査し、超えたらプログラムの誤り（`ArgumentException`）とする。検査で境界（1024・1025 バイト）を確かめる。
- Pushサービスが 413 を返した場合は既存の分類で `Permanent`（端末行は消さない）。

---

## 5. 変更点

### 5.1 送信側（`IPushSender`・`PushTarget`・`HttpPushSender`）

| 案 | 内容 | 評価 |
|---|---|---|
| **A（推奨）** | `IPushSender` は変えない。`PushTarget` に省略可能な `Content`（本文の平文バイト列と、相手の `PushSubscriptionKeys`）を足す新しいコンストラクタを足す。`HttpPushSender` は `Content` があれば暗号化して送る | 既存の呼び出し（ワーカー2か所）・`DisabledPushSender`・検査の偽送信器（`tests/Sem.Notification.Checks`・`tests/Sem.EventAdmin.Checks` の4ファイル）を変えずに済む。本文の有無が1つの値にまとまる |
| B | `IPushSender` に `SendWithPayloadAsync` を足す | 実装と偽送信器のすべてに追加が要る。既定実装（default interface method）で逃げると、偽送信器が本文を見落とす |
| C | 別の `IPushPayloadSender` を作る | 送信経路が2つになり、「外部HTTPは1か所」の前提の説明が複雑になる |

A の詳細（提案）：

- `PushTarget(string endpoint, int ttlSeconds, string urgency, PushContent content)`。`PushContent` は `Plaintext`（≦1024 バイト）と `Keys`（`PushSubscriptionKeys`）を持ち、`ToString()` は伏せ字。既存の2引数・3引数のコンストラクタはそのまま（`Content = null`）。
- `HttpPushSender.SendAsync`：
  1. 既存どおり署名器・endpoint の規則を確認。
  2. `Content` があれば `AesGcm.IsSupported` を確認（偽なら `NotConfigured`。成功にしない）→ `PushPayloadEncryption.Encrypt` → `ByteArrayContent(暗号文)`、`Content-Encoding: aes128gcm`、`Content-Type: application/octet-stream`。暗号化の例外（鍵の形の誤り）は `Permanent`。
  3. `Content` が無ければ既存どおり空本文（ヘッダーも今と同じ）。
  4. 応答の分類・`Gone` の扱い・タイムアウト・応答本文を読まないことは**変えない**。
- 暗号化は送信の**再試行ごとにやり直す**（salt・使い捨て鍵を再利用しない）。テスト通知は再試行しない（`DEVICE-PUSH-DESIGN.ja.md` 4.4節）ので、1押下＝1暗号化。
- 失敗・404／410 の扱いは既存と同じ（`Gone`→端末行を Id と endpoint の一致で削除し `PushDeviceGone`、`Permanent` は残す。`DEVICE-PUSH-DESIGN.ja.md` 4.4節の手順6）。

### 5.2 テスト送信（T40 PR-2）での使い方

`DEVICE-PUSH-DESIGN.ja.md` 4.4節の手順を次のように変える（提案）：

- 手順3（BEGIN IMMEDIATE の中）で、端末行を読んだ後に `PushDeviceService` の新メソッドで鍵を復号する。失敗なら監査の `Detail` を `テスト送信：結果=failed` にして送らない（4.4節の `failed`）。
- 手順4 を `SendAsync(new PushTarget(endpoint, 60, "normal", PushContent.Test(keys)))` にする。
- 応答 `accepted` の画面の文言を「端末に『テスト通知です』と表示されれば成功です。『SEMからの通知があります』と表示された場合も受信は成功です（その端末の通知の仕組みが古い版のため）」に変える（Q71）。

### 5.3 Service Worker（`src/Sem.Web/ProductUI/push-worker.js`）

製品側の配布物は `ProductUI/push-worker.js`（事実。2.3節）。`wwwroot/` は変更しない。

変更後の動き（提案）：

```
push:
  既定 = { title:'SEM', body:'SEMからの通知があります', tag:'sem-push' }
  event.data があれば try { m = event.data.json() } catch { m = null }
  m が { v:1, kind:'test'|…, title:1〜40文字の文字列, body:1〜120文字の文字列 } の形のときだけ
    title・body を差し替え、tag は kind で決める（test→'sem-push-test'）
  それ以外（本文なし・JSONでない・形が違う・長すぎる）は既定で表示
  showNotification(title, { body, tag })   ← 必ず1つ表示する（userVisibleOnly）
notificationclick: 今と同じ（'/' を開く）
```

- `event.data` 以外の禁止（`fetch`・`caches`・`importScripts`・保存・`console.`・`postMessage`・`skipWaiting` など）は**そのまま**。静的検査は「`event.data` の使用は `event.data.json()` の1か所だけ」に変える。
- `icon`・`data`・`actions`・`requireInteraction` は今回使わない。
- `tag` を分けるのは、テスト通知が本物の通知の表示を置き換えないため（判断）。

**古い Service Worker の残り（推測・要確認）**：

- `/sem-push/` の下に画面が無いので、画面の移動では更新確認が起きない。更新確認が起きるのは `register()` を呼んだとき（`enable()`）と、`push` などの機能イベントで前回の確認から24時間を超えていたとき（Service Worker 仕様の soft update。記憶）。
- よって配布直後は、テスト通知を受けた**その回は古い Service Worker が処理し、固定文が出る**ことがある。次の回からは新しい版になる見込み。
- 対応は Q71。

### 5.4 その他の影響（推定）

| ファイル | 変更 |
|---|---|
| `src/Sem.Web/Runtime/Delivery/PushPayloadEncryption.cs`（新） | 3.2節 |
| `src/Sem.Web/Runtime/Delivery/IPushSender.cs` | `PushTarget` の新コンストラクタ・`PushContent`・コメントの「payloadは持たない」の書き換え |
| `src/Sem.Web/Runtime/Delivery/HttpPushSender.cs` | 本文ありの分岐（5.1節） |
| `src/Sem.Web/Runtime/PushDeviceService.cs` | 鍵の復号メソッドと `PushSubscriptionKeys`（3.5節） |
| `src/Sem.Web/ProductUI/push-worker.js` | 5.3節 |
| `scripts/authentication-source-checks.py` | 2.4節の行 |
| `tests/Sem.Notification.Checks/`（新ファイル `PushPayloadEncryptionChecks.cs`・`HttpSenderChecks.cs`） | 6章 |
| `tests/Sem.Push.Checks/PushChecks.Worker.cs` | Service Worker の禁止語の更新 |
| `docs/ui/PUSH-DELIVERY-CONNECTION.ja.md`・`docs/ui/PUSH-DEVICE-CONNECTION.ja.md`（184行・227行）・`docs/ui/IMPLEMENTATION-MAP.ja.md` | 「payloadなし」の記述を「本文は端末別テスト通知だけ」に更新 |

migration は**要らない**（保存する列は増えない）。`Program.cs`・`wwwroot/` は変更しない。

---

## 6. 検査方針

### 6.1 最優先：RFC 8291 付録A のテストベクター（`Sem.Notification.Checks`。CI で動く）

- 付録A の入力（平文・`ua_public`・`auth_secret`・`as_private`／`as_public`・`salt`・`rs`）を**RFC 本文から写して**検査コードに置き、決定的な版の `Encrypt` の出力が付録A の最終メッセージと**バイト単位で一致**することを確かめる。値は本書には書かない（記憶からの転記の誤りを避けるため）。
- 付録A に中間値（`ecdh_secret`・`PRK_key`・`IKM`・`PRK`・`CEK`・`NONCE`）が載っていれば（載っているはず。要確認）、それぞれも照合する。どこで食い違ったかが分かる。
- 付録A の `as_private` から導いた `as_public` が付録A の値と一致することも確かめる（鍵の取込みの誤りの切り分け）。
- これが通るまで、送信器の変更（PR-T2）に進まない。

### 6.2 往復・境界（同じ検査プロジェクト）

- 検査の中に受信側の復号（RFC 8291 の手順を受信側から行う。`ua_private` を検査で作る）を置き、本番の `Encrypt`（乱数版）の出力を復号して平文に戻ることを確かめる。
- 毎回 salt と `as_public` が違うこと（同じ入力を2回暗号化して見出しの先頭16バイトと keyid が異なる）。
- 見出しの形：先頭16バイト＝salt、次の4バイト＝4096（ビッグエンディアン）、次の1バイト＝65、次の65バイトが `0x04` で始まる。全体長＝86＋平文＋1＋パディング＋16。
- パディング：64 の倍数への切り上げ、区切りが `0x02`、パディングが全部 `0x00`。
- 上限：平文 1024 バイトは通り、1025 は `ArgumentException`。
- 不正な `ua_public`（65バイトでない・先頭が 0x04 でない・曲線上にない）・`auth` が16バイトでない → 例外。
- 復号器でタグを1ビット変えると失敗する（改ざん検知の確認）。

### 6.3 偽の Push サービス（既存の loopback `HttpListener`。`HttpSenderChecks.cs:13-49`）

- 本文ありの `PushTarget` で送ると、受けた要求に `Content-Encoding: aes128gcm`・`Content-Type: application/octet-stream`・正しい `Content-Length`・既存の `Authorization`・`TTL`・`Urgency` があり、`Topic`・`Crypto-Key` が無い。受けた本文を検査の復号器で戻すと元の平文。
- 本文なしの `PushTarget` は今と同じ（本文0・`Content-Encoding` なし。既存の116行の検査を残す）。
- 応答 201／404／410／413／429／500 の分類が既存と同じ。
- `AesGcm` が使えない場合の `NotConfigured` は、環境で再現できないので、分岐をコードの静的検査で確かめる（判断）。
- 例外・戻り値・`ToString` に endpoint・鍵・平文・暗号文が出ない。

### 6.4 Service Worker

- `.NET`（`PushChecks.Worker.cs`）と静的検査：禁止語（`event.data` の扱いを除く）を保つ・`event.data.json()` は try の中・固定文の既定が残る。
- ブラウザー検査（`scripts/push-browser.cjs`）：Service Worker の `push` を合成の `PushEvent` で起こせるか（推測：Playwright／CDP からは直接は難しい。難しければ `push-worker.js` の判定部分だけを純粋関数として切り出し、Node で入力の組合せ〔本文なし・JSONでない・`v` 違い・長すぎる・正しい〕を確かめる）。実装PRで方法を決める。
- 実Pushサービス経由で Service Worker が復号された本文を受けることは CI では確かめられない（ブラウザーの復号はブラウザーの中。ここが実機の確認対象）。

### 6.5 実機（ユーザー作業。`verifications` に載せる案）

T40 PR-4 のマージ後、`DEVICE-PUSH-DESIGN.ja.md` 6.2節の V12 の手順3・4 の期待する状態を「端末に『テスト通知です』が表示される（初回だけ『SEMからの通知があります』でも可。2回目以降は『テスト通知です』）」に変える。Android の Chrome・iPhone のホーム画面のSEM・Firefox（あれば）で確かめる。回答の書式は V12 と同じ（端末の種類と、表示された文言が「テスト通知です／SEMからの通知があります／表示なし」のどれか）。

報告では、CI（ベクター・往復・偽サービス）と実機（実Pushサービス・実ブラウザーの復号と表示）を分けて書く。

---

## 7. セキュリティ・プライバシー

| 観点 | 設計 |
|---|---|
| 鍵を出さない | p256dh・auth・使い捨て鍵・共有秘密・CEK・NONCE を、ログ・監査・応答・例外・`ToString`・保存列へ出さない。新しい型は `ToString()` を伏せ字にする。新しいファイルでも `ILogger`・`Console`・`Debug.Write` を使わない（既存の静的検査の禁止語を新ファイルにも当てる） |
| 本文を出さない | 平文・暗号文をログ・監査に書かない。監査の `Detail` は既存どおり結果の固定語だけ（`DEVICE-PUSH-DESIGN.ja.md` 4.4節） |
| salt と使い捨て鍵 | 送信ごと（再試行ごと）に新しく作る。キャッシュ・静的フィールドに置かない。決定的な版は検査だけが呼ぶ（静的検査で本番コードからの呼び出しが無いことを確かめる） |
| 中間値の消去 | 使い終わった配列は `CryptographicOperations.ZeroMemory`（できる範囲。`Unprotect` が返す文字列は消せない。3.5節） |
| 鍵の復号の範囲 | `PushDeviceService` の1か所。呼び出し元は端末別テスト通知だけ。本人の自分の端末（`UserId == s.UserId`）の行だけ |
| サイズ | 平文 1024 バイト以下・暗号化後 4096 以下を送信前に確かめる。Service Worker も表示前に長さを確かめる |
| 本文の中身 | サーバーの固定文だけ。個人情報・URL・Id を載せない（4.2節） |
| Pushサービスから見える情報 | 暗号化しても、Pushサービスには送信の時刻・本文の長さ・TTL・Urgency・endpoint が見える（事実：RFC 8291 の範囲外）。長さはパディングで丸める（3.4節） |
| 送信経路 | 既存の `HttpPushSender` だけ（SSRF対策・証明書検証を外さない・リダイレクト不追従・応答本文を読まない）。暗号化のファイルは HTTP を持たない |
| VAPID 鍵 | 変更しない。暗号化と VAPID 署名は独立（暗号化の使い捨て鍵と VAPID 鍵を混ぜない） |
| Service Worker | `event.data` は `json()` だけ。内容を保存・送信しない。形が違えば固定文（失敗で通知を出さない状態にしない） |

---

## 8. PR分割案（1接続＝1PR）

| PR | 内容 | 主なファイル | 検査観点 |
|---|---|---|---|
| PR-T1 | 暗号化の部品だけ（呼び出し元なし・UIなし・migrationなし） | `PushPayloadEncryption.cs`（新）・`tests/Sem.Notification.Checks/PushPayloadEncryptionChecks.cs`（新）・`authentication-source-checks.py`（新ファイルの禁止語・HTTPを持たない・決定的な版の呼び出し元が tests だけ） | 6.1節（付録A のベクター一致・中間値）・6.2節（往復・乱数・見出し・パディング・上限・不正な鍵・改ざん） |
| PR-T2 | 送信器と Service Worker（呼び出し元はまだ無い。既存の通知は変わらない） | `IPushSender.cs`（`PushContent`）・`HttpPushSender.cs`・`PushDeviceService.cs`（鍵の復号メソッドと `PushSubscriptionKeys`）・`push-worker.js`・`authentication-source-checks.py`（2.4節の行）・`HttpSenderChecks.cs`・`PushChecks.Worker.cs`・`PUSH-DELIVERY-CONNECTION.ja.md`・`PUSH-DEVICE-CONNECTION.ja.md` | 6.3節・6.4節。既存のワーカーの検査（`Sem.Notification.Checks` 全体）が変わらず通ること＝本文なしの経路が不変 |
| PR-T3 | T40 PR-2（テスト送信API）で本文を載せる | `DEVICE-PUSH-DESIGN.ja.md` 5章の PR-2 の範囲＋5.2節 | T40 PR-2 の観点に加え、偽送信器が受けた `PushTarget` に `Content` があり、鍵が本人の端末の行のものであること・復号失敗で送らず `failed`・端末行は残ること |

- PR-T3 は T40 PR-2 と**同じPR**にするのが自然（推奨。テスト送信のサービスを2回に分けて書く理由が無い）。
- T40 PR-4（画面）はこの後。V12 の文言の更新（6.5節）は T40 PR-4 のマージ後に `verifications` へ。
- 失敗が2回続いた場合（特に PR-T1 のベクター不一致）は止めて通知する。

---

## 9. 未確認事項と、ユーザー判断が要る点

### 9.1 未確認事項（実装PRの最初に確かめる。ユーザー判断は不要）

| 項目 | 確かめ方 |
|---|---|
| RFC 8291 §3.4 の手順・§4 の「1レコード」「`rs` の条件」「3993」、付録A の値 | RFC 本文を開いて照合（PR-T1） |
| RFC 8030 §7.2 の 4096 の文言、§5.4 の Topic の条件 | RFC 本文 |
| `ECDiffieHellman.DeriveRawSecretAgreement` が .NET 10 にあること | ビルド（PR-T1） |
| 本番イメージで `AesGcm.IsSupported` が真 | CI のコンテナ検査、または起動時に偽なら `NotConfigured` として成功を偽装しない（設計に含めた） |
| `ByteArrayContent([])` が `Content-Type` を付けないこと | 既存の偽サービスの検査で見る |
| Service Worker の更新確認の時機（ブラウザーごと） | 実機（V12 の観察）。Q71 の答えで扱いが決まる |
| 合成の `PushEvent` をブラウザー検査で起こせるか | PR-T2 で試し、難しければ判定部分を純粋関数として Node で検査 |
| Notion の要件（F11・N01・D04）に本文の暗号化について別の制約が書かれていないか | 親が確認（この文書では読んでいない） |

### 9.2 ユーザー判断が要る点（質問番号は仮。ダッシュボードで重複を確かめて振り直す）

- **Q70 本文に文言そのものを載せるか、種類の符号だけにするか**
  - A（推奨）：サーバーが固定文から作った `title`・`body` を載せる（4.1節）。Service Worker は形と長さを確かめて表示する。文言を変えるのにサーバーの変更だけで済み、古い Service Worker の問題（Q71）が文言の変更のたびには起きない
  - B：`kind`（例：`test`）だけを載せ、文言は Service Worker に持たせる。本文に文字列が一切乗らない（最も保守的）が、文言の変更や種類の追加のたびに Service Worker の更新が要り、Q71 の遅れがそのたびに起きる
- **Q71 古い Service Worker が残る端末への対応**
  - A：画面の案内だけ（「『SEMからの通知があります』と表示された場合も受信は成功」）。コードは足さない
  - B（推奨）：A に加え、このブラウザーでテスト通知のボタンを押したときに、送信の前に `registration.update()` を1回呼ぶ（`/push-worker` を1回読み直す。このブラウザーへのテストは最初から新しい文言になる。他の端末は A の案内で補う）。`notification-view.js` の静的検査（`serviceWorker` の呼び出しを `enable()` に限る規則）に、この1か所の例外を足す
  - C：画面を開くたびに `registration.update()` を呼ぶ（読取が増える。既存の「画面に入ったときと操作の直後だけ読む」方針から外れる。推奨しない）
- **Q72 テスト通知の表示の置き換え（`tag`）**
  - A（推奨）：テストは別の `tag`（`sem-push-test`）。テストを送っても、表示中の本物の通知は消えない
  - B：今と同じ `sem-push`（テストが本物の通知の表示を置き換える。`DEVICE-PUSH-DESIGN.ja.md` 4.5節の今の前提）
- **Q73 既存の通知（任意・開催／準備・開始）へ本文を広げるか**
  - A（推奨）：今回は広げない。端末別テスト通知の実機確認（V12）が済んでから、通知ごとに「何を載せてよいか（イベント名は載せるか等）」を別の設計で決める
  - B：今回のPRで、既存の通知にも固定の種類別の文（例：「開催のお知らせがあります」）だけを載せる（ワーカーで鍵の復号が要るようになり、復号の箇所と配信表の扱いの設計が増える）

### 9.2.1 確定した回答（2026-12-18、ユーザー）と範囲の拡大

- **Q70=A**（サーバーが作った固定文から `title`・`body` を載せる）、**Q71=B**（テスト通知のボタンで送信前に `registration.update()` を1回）、**Q72=A**（テストは別の `tag`＝`sem-push-test`）、**Q73=B**（既存の通知にも、固定の種類別の文だけを載せる）。
- **Q73=B による範囲の拡大**（実装は PR② 以降。PR① には含めない）：
  - 既存の通知（任意・開催／準備・開始）は、ワーカー（`NotificationWorker.cs`・`NotificationWorker.Scheduled.cs`）が `PushTarget` を作って送る。本文を載せるには、**ワーカーが送信のたびに購読の鍵（p256dh・auth）を復号する**必要がある（今は `PushDeviceService.Compare` の比較のためだけ。2.2節）。鍵の復号は「テスト送信の1か所」（3.5節）から、「ワーカーの送信経路」へ広がる。
  - 配信表（`ManualPushPlanner` の束縛の指紋）は鍵を複製しない設計のため、ワーカーは送信直前に端末行を読み直して復号するか、配信表に暗号化済みの鍵を持たせるかを決める必要がある（PR② の設計で決める。推測：読み直しが、鍵を配信表へ複製しない点で安全）。
  - 載せる文は固定の種類別（例：「開催のお知らせがあります」）だけで、イベント名・利用者名・URL は載せない。種類ごとの文言・Service Worker の `tag`・古い Service Worker への影響（Q71）は PR② で決める。
  - 8章のPR分割案への影響：PR-T2（送信器と Service Worker）に「ワーカーでの鍵の復号と、既存2か所の呼び出しへの本文の付与」が加わり大きくなるため、PR-T2 を「送信器と Service Worker（呼び出し元なし）」と「ワーカーへの接続（既存の通知に本文を付ける）」の2つに分ける案を推奨する。既存の通知は本文なしの経路から本文ありへ変わるので、`Sem.Notification.Checks` の既存検査（本文0バイトの確認）は、本文ありの期待へ更新する。
  - PR① は暗号化の部品だけで、上の変更を含まない（呼び出し元なし）。

---

## 10. 用語

| 用語 | 意味 |
|---|---|
| 本文（payload） | Web Push の HTTP 要求本文。今は0バイト |
| aes128gcm | RFC 8188 の Content-Encoding。RFC 8291 が Web Push の本文に使う |
| ua_public／auth_secret | 購読の p256dh／auth（ブラウザーが作る受信側の公開鍵と16バイトの秘密） |
| as_public／as_private | 送信側（アプリケーションサーバー）が送信ごとに作る使い捨ての P-256 鍵 |
| rs | レコードサイズ（見出しの4バイト） |
| 固定文 | 今の Service Worker が出す「SEMからの通知があります」 |

---

## 11. PR③b：既存の通知（任意・開催・準備・開始）へ本文を載せる設計（Q73=B）

PR①（部品）・PR②（送信器と Service Worker）・PR③a（端末別テスト）はマージ済み。ここは残りの PR③b の設計で、9.2.1節の「ワーカーでの鍵の復号と、既存の呼び出しへの本文の付与」を具体化する。コード・migration・mock は、この文書の更新では変えていない。

### 11.1 対象と、載せる文

送信器を呼ぶのは次の2か所で、どちらも今は `new PushTarget(endpoint, ttl)`（本文なし）。

| 経路 | 場所 | 種類の判定 | 載せる文（title は常に `SEM`） | `kind` |
|---|---|---|---|---|
| 任意通知（手動） | `NotificationWorker.cs` の `ProcessAsync` | 操作Idが `mrb:`（ロールバックの知らせ）か、それ以外 | 通常：「お知らせが届いています。」／ロールバック：「参加登録の変更のお知らせが届いています。」 | `manual`／`rollback` |
| 開催・準備・開始 | `NotificationWorker.Scheduled.cs` の `ProcessScheduledAsync`（行の `Kind`） | `OpeningReminder`／`SongPreparation`／`PartStart` | 「開催のお知らせが届いています。」「曲の準備のお知らせが届いています。」「曲の開始のお知らせが届いています。」 | `opening`／`preparation`／`start` |

- 文は `PushMessageContent` の固定の種類別メソッド（`Manual()`・`Rollback()`・`Opening()`・`Preparation()`・`Start()`）にだけ置く。任意の文字列を受け取る入口は作らない（4.1・4.2節のまま）。イベント名・曲名・利用者名・日時・URL・Id は載せない。
- 文言は仮。最終の言い回しは実装PRで確定し、実機（V12 の手順）で見て直せる（文字列の変更だけで済む）。
- 管理者向け日次ダイジェスト・登録解除メールなどのメールは対象外（Push ではない）。

### 11.2 鍵の復号の置き場所（9.2.1節の未決の解決）

案：(A) 配信表に暗号化済みの鍵を複製する／(B) 送信直前に端末行を読み直して復号する。**B を採る。** 配信表（`ManualNotificationPushDelivery`・`EventPushDelivery`）と束縛の指紋は鍵を含まない設計（2.2節）のまま、migration も要らない。

- 再確認（`VerifyAsync`・`VerifyScheduledAsync`）が既に端末行を読む（`Id`・`UserId`・`Endpoint`・`SecurityStamp`・`SessionHash`）。同じ読取で保護済みの `P256dh`・`Auth`（Data Protection の暗号文）も選び、`Verdict` に載せて返す。読取と送信の間の競合は起きない：束縛の指紋は鍵を含まないが、同じ endpoint で鍵が違う登録は 409 `binding` で拒否される（2.2節）ため、行の鍵は行の寿命の間は不変（鍵は endpoint と同じ行・同じ読取のもの）。
- 復号は `PushDeviceService` の1か所のまま（用途名 `ProtectorPurpose` を知るのはこのクラスだけ）。`OpenKeys(userId, row)` の本体を `internal static` の `OpenProtected(IDataProtectionProvider, userId, ownerUserId, p256dh, auth)` に出し、`OpenKeys` とワーカーの両方がそれを呼ぶ。ワーカーは `IDataProtectionProvider` をスコープから取得する（無ければ本文なしで送る）。
- 鍵と平文は**送信1回分だけ**持つ：`ProcessAsync` の中で `PushContent` を作り、`SendAsync` の後（成功・失敗・例外のどれでも）`finally` で `PushSubscriptionKeys.Clear()` と平文の `ZeroMemory` を行う。**`PushContent` を再試行や次の周期へ使い回さない**（再試行は行を再度 claim して最初から読み直す＝毎回新しい鍵・平文・salt・使い捨て鍵）。フィールド・キャッシュ・`Verdict` の生存を超える場所へ置かない。
- 並列（最大20）でも、`PushContent` は各送信の中の局所変数で、共有しない。

### 11.3 復号できないとき（判断）

復号に失敗（鍵束の喪失・旧形式・長さ違い・点が不正）、または `IDataProtectionProvider` が無いときは、**本文なしで送る**（従来の固定文「SEMからの通知があります」が出る）。理由：

- 本文は付加情報で、届くこと自体のほうが重要。鍵の問題で通知そのものを落とすと、利用者の損失が大きい（テスト送信は「送れるか」を確かめる目的なので `failed` にした。目的が違う）。
- 端末行は消さない・配信の状態を失敗にしない（3.5節と同じ）。成功を偽装しない点は変わらない：送信の結果は Pushサービスの応答どおりに記録する。
- 本文の有無は記録に残さない（ログ・監査・配信表へ新しい列・理由を増やさない。migration なし）。復号できない行が続くかは、実機の観察（V12）とテスト送信の `failed` で分かる。

暗号化の段階の失敗は送信器が結果で返す（`AesGcm` 不可＝`NotConfigured`＝試行を消費せず1分後に再試行し、期限が来れば Expired）。**暗号化の想定外の例外**（`PlatformNotSupportedException` など。PR③a の指摘）は、`HttpPushSender` で `Permanent`（本文付きで再試行しても直らない失敗）に変える：今は `ArgumentException`・`CryptographicException` だけを `Permanent` にしており、それ以外は呼び出し側の `catch (Exception)`＝`Transient` に落ち、5回再試行してから失敗になる。キャンセルは従来どおり通す。

### 11.4 Service Worker と静的検査

- `push-worker.js` の `readMessage` は `kind` の形（`^[a-z][a-z0-9-]{0,19}$`）だけを見るので、新しい `kind` は変更なしで表示される。`tag` は `test` 以外は `sem-push`（新しい通知が前の表示を置き換える。今の固定文と同じ）。**Service Worker は変えない**（変更が要るのは古い版の端末の遅れの扱いだけで、Q71=B で済んでいる。既存の通知は注意書きなしで、古い版なら固定文が出る）。
- 静的検査（`scripts/authentication-source-checks.py` 1910・2139・2148行付近）：鍵の型の使用者に `NotificationWorker.cs`・`NotificationWorker.Scheduled.cs`（復号の結果を持つため）を加える、`new PushContent(` の使用者にワーカー2か所を加える、`Unprotect` は `PushDeviceService.cs` だけ（ワーカーに `Unprotect`・`ProtectorPurpose`・`IDataProtector` の語を置かない。`IDataProtectionProvider` は受け渡しだけ）、送信器の呼び出し回数は各ワーカーで1、本文は `PushMessageContent` の固定メソッドだけ（`PushMessageContent.` の呼び出しの種類を列挙して固定）を確かめる。

### 11.5 検査

`Sem.Notification.Checks`（CI で動く）に、実際に Data Protection で保護した購読の鍵を持つ端末行と、受け取った `PushTarget` を記録する偽送信器を使って足す。既存の端末行（`P256dh = "x"`）は復号できない行として、本文なしの経路の検査を兼ねる。

- 任意通知・ロールバックの知らせ・開催・準備・開始の各送信で、`PushTarget.Content` があり、平文を受信側の復号（検査の復号器。6.2節）で戻すと期待の種類（`kind`）と固定文になる。**平文にイベント名・利用者名・Id・endpoint が含まれない**（種類ごとに合成データで確認）。
- 鍵が復号できない行（`"x"`）・他人の鍵ではなく壊れた暗号文・`IDataProtectionProvider` なし：`Content` が null で送られ、配信の状態は通常どおり Accepted（偽送信器の結果どおり）になる。端末行は残る。
- 送信ごとに新しい `PushContent`（同じ配信を再試行したとき、前回の鍵・平文の配列が消去済みで、新しい配列が使われる）。送信後に鍵の配列が全ゼロ。
- `HttpPushSender`：暗号化の想定外の例外を `Permanent` にする（検査用に暗号化を失敗させる経路。`AesGcm` 不可は環境で再現できないので、`PlatformNotSupportedException` を投げる注入点が要る場合は検査用のコンストラクターの引数で足す）。
- 本文なしの既存の検査（`HttpSenderChecks`・`WorkerChecks` ほか）は、そのまま通る。

### 11.6 実機・範囲外

- 実 Push サービス・実ブラウザーでの本文の表示は CI で確かめられない（6.4節）。既存の実機検証 V12 に、開催・準備・開始・任意通知の本文の確認を足す依頼を、完了後にコーディネーターへ伝える（作業スレッドはダッシュボードを書かない）。
- 本文の URL・クリック先の出し分け、通知ごとの `tag` の細分化、`kind` ごとのアイコンは扱わない。
- 失敗が2回続いたら止めて通知する（運用方針）。

### 11.7 PR分割

1本の PR（PR③b）にする：変更は「ワーカー2か所（読取と送信）・`PushDeviceService` の静的メソッド化・`PushMessageContent` の固定文・`HttpPushSender` の例外の分類・検査」で、migration・UI・Service Worker を含まず、1つの接続（既存の通知の本文）として小さい。

### 11.8 独立レビュー（別のサブエージェント）を受けた確定事項

実装前に、設計を実コードと突き合わせるレビューを受け、次を設計へ反映した。

1. **復号・本文の組み立ての想定外の例外**（高）：`OpenKeys` は `CryptographicException` だけを捕まえる。ワーカーは「鍵の復号〜`PushContent` の生成」を `catch (Exception)`（キャンセルを除く）で包み、失敗は `content = null`（本文なし）にして送る。例外を `ProcessAsync` の外へ出さない（出すと `Parallel.ForEachAsync` 全体が止まる）。
2. **`AesGcm` 不可**（中）：本文ありで送ると `NotConfigured` になり全通知が届かなくなる。ワーカーは `PushPayloadEncryption.IsSupported` が偽なら本文なしで送る（届くことを優先。テスト送信は従来どおり `NotConfigured`）。静的検査の `PushPayloadEncryption.` の使用者一覧にワーカーを加える。
3. **Permanent への変更は暗号化呼び出しの中だけ**（中）：`HttpPushSender` の既存の `catch` に `PlatformNotSupportedException` を型で足すだけにする（`catch (Exception)` にしない。キャンセル・`OutOfMemoryException` を飲まない）。11.5の「注入点」は不要（型の列挙だけの変更。検査は静的検査）。
4. **復号失敗が見えない**（中）：本文なしで送る判断は変えない。リスクとして明記する：鍵束を失った環境では全端末で本文が永久に出ず、固定文のまま Accepted になる。発見手段は端末別テスト送信（`failed`）と実機確認（V12）。ログ・監査・列は増やさない。検査で「本番と同じ DI 構成でワーカーのスコープから `IDataProtectionProvider` が解決できる」ことを確かめる。
5. **`Verdict`**（中）：`record` の自動 `ToString` に鍵の暗号文が出ないよう、鍵の暗号文は `ToString` を伏せ字にした別の小さな型（`SealedKeys`）に入れる。種類（`kind`）は再確認の中（任意通知は `recipient.OperationId` の `mrb:`、開催等は行の `Kind`）で決めて `Verdict.Message`（`manual`／`rollback`／`opening`／`preparation`／`start`、無ければ null）で返す。未知の `Kind` は本文なし。
6. **静的検査**（中）：`OpenKeys` の本体の検査（1904〜1905行）は、移した `OpenProtected` へ付け替える（`OpenKeys` は委譲だけ。`protection.CreateProtector(ProtectorPurpose)` と `.Unprotect(` 4回の期待は保つ）。ワーカー用の禁止語検査（`_all`。2125行付近）の対象に `NotificationWorker.Scheduled.cs`・`.Start.cs` を加える。送信呼び出し・`new PushTarget(` は各ファイルで1回。
7. **`tag` の置き換え**（中）：テスト以外は同じ `sem-push` のため、近接して届く別の通知は前の表示を置き換える（今の固定文でも同じだが、種類別の文だと前の内容が消える）。今回は Service Worker を変えず、種類別の `tag` は別判断として残す（実機の観察後）。
8. **検査**（低）：送信後に鍵・平文の配列は消去されるため、偽送信器は `SendAsync` の中で受信側の復号を行って結果を保存する。保護した鍵の端末行は `PushDeviceService.ProtectorPurpose` と Harness の `EphemeralDataProtectionProvider` で作る。「プロバイダーなし」は別のサービスコレクションで確かめる。
9. **文言の秘匿**（低）：ロック画面に「曲の開始」「参加登録の変更」の種類が出る。許容する（種類だけで、イベント名・人名は出さない）。
10. **消去の範囲**（低）：消せるのは配列だけ。`Unprotect` が返す `string` は GC まで残る（3.5節）。
