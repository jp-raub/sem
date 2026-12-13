using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Sem.Web.Runtime;

/// <summary>コード検証の結果（設計 4.1・8章）。応答は Accepted＝204、Invalid＝400 <c>invalid-code</c>、RateLimited＝429 <c>rate-limited</c>。</summary>
internal enum FirstSetupVerify { Accepted, Invalid, RateLimited }

/// <summary>セッションから見た状態（設計 8章の段階語の元）。Code＝セッション前、BusyElsewhere＝他のブラウザーがセッションを保持、Verified＝この要求のセッションが有効。</summary>
internal enum FirstSetupAccess { Code, BusyElsewhere, Verified }

/// <summary>
/// 初回設定のWeb化 PR②（docs/auth/FIRST-SETUP-WEB-DESIGN.ja.md 4.1〜4.4・5章）：一回限りのコードと検証済み限定セッションの状態。
/// <list type="bullet">
/// <item>コード：Crockford Base32（<c>0-9A-Z</c> から <c>I L O U</c> を除く32字）16字＝80bit を <see cref="RandomNumberGenerator"/> で起動ごとに生成し、
/// 標準エラーへ <c>SEM_SETUP_CODE code=XXXX-XXXX-XXXX-XXXX generation=&lt;n&gt; expiresInMinutes=30</c> の1行だけ出す（コードを含む唯一の出力）。
/// 平文は文字配列で組み立て、書いた直後に消す。メモリに残すのは正規化したコードの SHA-256 だけ。</item>
/// <item>照合：入力を同じ正規化（大文字化・ハイフン／空白の除去・<c>O→0</c>・<c>I/L→1</c>）→SHA-256 にして <see cref="CryptographicOperations.FixedTimeEquals"/>。
/// 長さ・形式の誤り・期限切れ・使用済み・失効を区別せず同じ結果（Invalid）。一致した時点で失効（一回限り）し、セッションを1つだけ発行する。</item>
/// <item>試行制限：失敗はIP別に15分で5回まで（超えると RateLimited）、全体で1世代50回まで（達したら世代を失効し <c>SEM_SETUP_CODE_INVALIDATED reason=attempts</c>）。
/// 失敗を数えるのは有効なコードがある間だけ（無い間は当たり得ないので記録しない。IP表の大きさを世代の上限で抑える）。</item>
/// <item>期限：コード30分。再発行は有効なコードもセッションも無いときだけ、1分に1回・1プロセス20回（起動時の発行を含む）まで。</item>
/// <item>セッション：値は256bitの乱数で、SHA-256 だけを持つ。無操作15分・発行から60分の早い方で終わり（<c>reason=session-ended</c>）、その後だけ再発行できる。</item>
/// </list>
/// 全ての状態は1つのロックで守り、遷移は一度だけ行う（同時に正しいコードを送っても成功は1件）。時計は注入する（検査は偽の時計）。
/// ログへ出すのは固定語・世代番号だけで、IP・セッション・入力値は出さない。
/// 行の名前（<c>lineName</c>。既定は <c>SEM_SETUP_CODE</c>）は引数：メンテナンスホストは同じ部品を <c>SEM_MAINTENANCE_CODE</c> で使う。
/// </summary>
internal sealed class FirstSetupGate(TimeProvider clock, TextWriter log, string lineName = "SEM_SETUP_CODE")
{
    // ログ行の名前は固定語の形だけ（値の混入を許さない）。
    readonly string line = Regex.IsMatch(lineName, "^SEM_[A-Z_]+\\z", RegexOptions.CultureInvariant) ? lineName : throw new ArgumentException("lineName", nameof(lineName));
    public const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    public const int CodeLength = 16;
    public const int IssueLimit = 20, PerIpFailureLimit = 5, GenerationFailureLimit = 50;
    public static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(30), IssueInterval = TimeSpan.FromMinutes(1), IpWindow = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan SessionIdle = TimeSpan.FromMinutes(15), SessionAbsolute = TimeSpan.FromMinutes(60);
    const int InputLimit = 64; // 正規化前の入力の上限（本文は別に1KiBで切る）。超えても同じ経路・同じ結果

    readonly object gate = new();
    readonly Dictionary<string, List<DateTimeOffset>> failures = new(StringComparer.Ordinal);
    int generation, issued, generationFailures;
    DateTimeOffset lastIssued;
    byte[]? codeHash; // 有効なコードのハッシュ（無い＝期限切れ・使用済み・失効）
    DateTimeOffset codeExpires;
    byte[]? sessionHash;
    DateTimeOffset sessionCreated, sessionSeen;

    public int Generation { get { lock (gate) return generation; } }

    /// <summary>限定セッションが無操作・絶対期限で終わったときに呼ぶ（ロックの外で1回）。期限に気付くのは次の操作（状態の読取・照合・発行）のとき。</summary>
    public Action? SessionEnded { get; set; }

    /// <summary>起動時の最初の発行。</summary>
    public void Start() { lock (gate) Issue(clock.GetUtcNow()); }

    /// <summary>要求のセッション値（Cookie から復号したもの。無ければ null）から見た状態。有効なら無操作の期限を延ばす。</summary>
    public FirstSetupAccess Access(string? session)
    {
        var ended = false;
        try { lock (gate) {
            var now = clock.GetUtcNow();
            ended = Expire(now);
            if (sessionHash is null) return FirstSetupAccess.Code;
            if (session is not null && Matches(session)) { sessionSeen = now; return FirstSetupAccess.Verified; }
            return FirstSetupAccess.BusyElsewhere;
        } } finally { if (ended) SessionEnded?.Invoke(); }
    }

    /// <summary>コードを照合する。成功なら <paramref name="session"/> に新しいセッション値（256bit の Base64url）を返す。</summary>
    public FirstSetupVerify Verify(string? input, string client, out string? session)
    {
        session = null;
        // 入力の正規化とハッシュは状態に依らず必ず行う（形式の誤りも同じ経路）。
        var candidate = SHA256.HashData(Encoding.ASCII.GetBytes(Normalize(input)));
        var ended = false;
        try { lock (gate) {
            var now = clock.GetUtcNow();
            ended = Expire(now);
            var list = Failures(client, now);
            if (list is { Count: >= PerIpFailureLimit }) return FirstSetupVerify.RateLimited;
            var expected = codeHash ?? new byte[candidate.Length];
            var equal = CryptographicOperations.FixedTimeEquals(candidate, expected);
            if (codeHash is not null && equal && sessionHash is null) {
                CryptographicOperations.ZeroMemory(codeHash); codeHash = null; // 一回限り
                var bytes = RandomNumberGenerator.GetBytes(32);
                session = Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                sessionHash = SHA256.HashData(bytes);
                CryptographicOperations.ZeroMemory(bytes);
                sessionCreated = sessionSeen = now;
                log.WriteLine(line + "_ACCEPTED generation=" + Num(generation));
                return FirstSetupVerify.Accepted;
            }
            if (codeHash is not null) {
                if (list is null) failures[client] = list = [];
                list.Add(now);
                if (++generationFailures >= GenerationFailureLimit) Invalidate("attempts");
            }
            return FirstSetupVerify.Invalid;
        } } finally { if (ended) SessionEnded?.Invoke(); }
    }

    /// <summary>
    /// 新しいコードの発行（未認証で押せる）。有効なコード・セッションがある間、1分以内の再発行、1プロセス20回を超える発行は黙って抑止する
    /// （呼び出し側は常に 202。発行したかどうかを応答で区別しない）。戻り値は検査用。
    /// </summary>
    public bool Renew()
    {
        var ended = false;
        try { lock (gate) {
            var now = clock.GetUtcNow();
            ended = Expire(now);
            if (codeHash is not null || sessionHash is not null || issued >= IssueLimit || now - lastIssued < IssueInterval) return false;
            Issue(now);
            return true;
        } } finally { if (ended) SessionEnded?.Invoke(); }
    }

    /// <summary>正規化（読み違いを減らす）。形式外でも例外にせず、そのままの文字列をハッシュの元にする。</summary>
    public static string Normalize(string? input)
    {
        if (input is null || input.Length > InputLimit) return "";
        var b = new StringBuilder(input.Length);
        foreach (var ch in input) {
            if (ch == '-' || char.IsWhiteSpace(ch)) continue;
            var u = char.ToUpperInvariant(ch);
            b.Append(u switch { 'O' => '0', 'I' or 'L' => '1', _ => u is >= '0' and <= '9' or >= 'A' and <= 'Z' ? u : '?' });
        }
        return b.ToString();
    }

    // ---- 内部（ロック内で呼ぶ） --------------------------------------------------------------------------------------

    void Issue(DateTimeOffset now)
    {
        generation++; issued++; generationFailures = 0; lastIssued = now; codeExpires = now + CodeLifetime;
        var code = RandomNumberGenerator.GetItems<char>(Alphabet, CodeLength);
        codeHash = SHA256.HashData(Encoding.ASCII.GetBytes(code));
        // コードを含む唯一の行。平文は文字配列で組み立て、書いた直後に消す（string を作らない）。
        var head = line + " code=";
        var tail = " generation=" + Num(generation) + " expiresInMinutes=" + Num((int)CodeLifetime.TotalMinutes);
        var text = new char[head.Length + CodeLength + 3 + tail.Length];
        head.CopyTo(text); var p = head.Length;
        for (var i = 0; i < CodeLength; i++) { if (i > 0 && i % 4 == 0) text[p++] = '-'; text[p++] = code[i]; }
        tail.CopyTo(text.AsSpan(p));
        log.WriteLine(text);
        Array.Clear(code); Array.Clear(text);
    }

    void Invalidate(string reason)
    {
        if (codeHash is not null) { CryptographicOperations.ZeroMemory(codeHash); codeHash = null; }
        log.WriteLine(line + "_INVALIDATED generation=" + Num(generation) + " reason=" + reason);
    }

    // 戻り値はこの呼び出しで限定セッションを終えたか（通知は呼び出し側がロックを出てから）。
    bool Expire(DateTimeOffset now)
    {
        if (codeHash is not null && now >= codeExpires) Invalidate("expired");
        if (sessionHash is not null && (now - sessionSeen >= SessionIdle || now - sessionCreated >= SessionAbsolute)) {
            CryptographicOperations.ZeroMemory(sessionHash); sessionHash = null;
            log.WriteLine(line + "_INVALIDATED generation=" + Num(generation) + " reason=session-ended");
            return true;
        }
        return false;
    }

    bool Matches(string session)
    {
        if (session.Length != 43) return false;
        byte[] bytes;
        try { bytes = Convert.FromBase64String(session.Replace('-', '+').Replace('_', '/') + "="); }
        catch (FormatException) { return false; }
        var hash = SHA256.HashData(bytes);
        return bytes.Length == 32 && CryptographicOperations.FixedTimeEquals(hash, sessionHash);
    }

    // IP別の失敗（15分の窓）。古い記録は捨てる。
    List<DateTimeOffset>? Failures(string client, DateTimeOffset now)
    {
        if (!failures.TryGetValue(client, out var list)) return null;
        list.RemoveAll(t => now - t >= IpWindow);
        if (list.Count == 0) { failures.Remove(client); return null; }
        return list;
    }

    static string Num(int n) => n.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
