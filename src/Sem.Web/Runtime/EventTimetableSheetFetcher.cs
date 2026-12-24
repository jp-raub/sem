using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Sem.Web.Runtime.PushDelivery;
namespace Sem.Web.Runtime;

/// <summary>公開Spreadsheet取込（T42）の取得結果。内容の値は持たない（CSVの本文だけ。失敗は固定の理由語）。</summary>
public sealed record SheetFetchResult(string? Csv, string? Reason)
{
    public const string NotPublic = "notPublic", TooLarge = "tooLarge", Unreachable = "unreachable", NotCsv = "notCsv", Disabled = "disabled";
    public static SheetFetchResult Ok(string csv) => new(csv, null);
    public static SheetFetchResult Fail(string reason) => new(null, reason);
}

/// <summary>公開Spreadsheetを取得する窓口。本番は <see cref="HttpPublicSheetFetcher"/> だけ。検査用の別実装は tests 内にだけ置く。</summary>
public interface IPublicSheetFetcher
{
    Task<SheetFetchResult> FetchAsync(string spreadsheetId, string? gid, CancellationToken ct);
}

/// <summary>
/// 利用者が入力したURLの検査（SSRF対策の第1段）。https・docs.google.com の完全一致・ポート既定・userinfoなし・
/// <c>/spreadsheets/d/{id}</c> 形式のIDだけを受け、取得先URLは利用者の文字列ではなく <b>IDとgidだけから</b> 組み立てる。
/// </summary>
public static partial class PublicSheetUrl
{
    public const int UrlMax = 2000;
    [GeneratedRegex(@"^/spreadsheets/d/([A-Za-z0-9_-]{20,100})(/[A-Za-z0-9_.~-]*)?$")] private static partial Regex PathPattern();
    [GeneratedRegex(@"^[0-9]{1,12}$")] private static partial Regex GidPattern();

    public static bool TryParse(string input, out string id, out string? gid)
    {
        id = ""; gid = null;
        if (input.Length is 0 or > UrlMax || input.Any(char.IsControl) || input != input.Trim()) return false;
        if (!Uri.TryCreate(input, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttps || !string.Equals(uri.Host, "docs.google.com", StringComparison.OrdinalIgnoreCase) || !uri.IsDefaultPort || uri.UserInfo.Length != 0) return false;
        var m = PathPattern().Match(uri.AbsolutePath);
        if (!m.Success) return false;
        id = m.Groups[1].Value;
        // gid は # か ? のどちらかに gid=数字 で付く（共有リンクの形）。複数あれば不正。
        var found = new List<string>();
        foreach (var part in (uri.Fragment.TrimStart('#') + "&" + uri.Query.TrimStart('?')).Split('&', StringSplitOptions.RemoveEmptyEntries))
            if (part.StartsWith("gid=", StringComparison.Ordinal)) found.Add(part[4..]);
        if (found.Count > 1 || found.Count == 1 && !GidPattern().IsMatch(found[0])) return false;
        gid = found.Count == 1 ? found[0] : null;
        return true;
    }
}

/// <summary>
/// 本番の取得。取得先は <c>https://docs.google.com/spreadsheets/d/{id}/export?format=csv</c> の固定形から始め、リダイレクトは許可ホスト（docs.google.com・*.googleusercontent.com。https・既定ポート）へ最大3回だけ手動で追う
/// （ログイン画面など他への3xx＝公開されていない）。接続先アドレスは接続時に検査する（<see cref="ProductionPushEndpointPolicy"/> と同じ規則）。
/// 応答は 200・text/csv・1MiB以下・UTF-8だけ。本文・URL・IDは例外・戻り値へ出さない。タイムアウト付き・プロキシ／Cookie不使用。
/// </summary>
public sealed class HttpPublicSheetFetcher : IPublicSheetFetcher, IDisposable
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);
    readonly HttpClient http;
    readonly IPushEndpointPolicy policy;

    public HttpPublicSheetFetcher() : this(ProductionPushEndpointPolicy.Instance, DefaultTimeout) { }
    public HttpPublicSheetFetcher(IPushEndpointPolicy policy, TimeSpan timeout)
    {
        this.policy = policy;
        http = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseProxy = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2), ConnectCallback = ConnectAsync
        }, disposeHandler: true) { Timeout = timeout, MaxResponseContentBufferSize = EventTimetableImportRules.CsvBytesMax + 1 };
    }

    /// <summary>検査用：応答の扱い（状態・種類・サイズ・文字コード）を、通信なしの偽ハンドラーで確かめる。本番のDI登録は引数なしだけを使う。</summary>
    public HttpPublicSheetFetcher(HttpMessageHandler handler, TimeSpan timeout)
    {
        policy = ProductionPushEndpointPolicy.Instance;
        http = new HttpClient(handler, disposeHandler: true) { Timeout = timeout, MaxResponseContentBufferSize = EventTimetableImportRules.CsvBytesMax + 1 };
    }

    async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var host = context.DnsEndPoint.Host;
        var addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, ct);
        if (addresses.Length == 0 || addresses.Any(a => !policy.AllowsAddress(a))) throw new SheetAddressBlockedException();
        Exception? last = null;
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try { await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), ct); return new NetworkStream(socket, ownsSocket: true); }
            catch (SocketException e) { socket.Dispose(); last = e; }
            catch { socket.Dispose(); throw; }
        }
        throw last ?? new SocketException();
    }

    /// <summary>検査用：取得先の組立（IDとgidだけから作る）。<c>export?format=csv</c> は別ホスト（*.googleusercontent.com）へリダイレクトすることがあるため、下の <see cref="RedirectAllowed"/> の範囲で手動で追う。</summary>
    public static Uri BuildUri(string id, string? gid) =>
        new($"https://docs.google.com/spreadsheets/d/{id}/export?format=csv" + (gid is null ? "" : "&gid=" + gid));

    public const int RedirectsMax = 3;

    /// <summary>リダイレクト先として許す：https・既定ポート・userinfoなし・ホストが docs.google.com の完全一致、または googleusercontent.com 配下（ドット区切りの末尾一致）。ログイン画面（accounts.google.com）等は許さない＝公開されていない。</summary>
    public static bool RedirectAllowed(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0 && !uri.Host.Contains(':') && !IPAddress.TryParse(uri.Host, out _) &&
        (string.Equals(uri.Host, "docs.google.com", StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith(".googleusercontent.com", StringComparison.OrdinalIgnoreCase));

    public async Task<SheetFetchResult> FetchAsync(string id, string? gid, CancellationToken ct)
    {
        try
        {
            var current = BuildUri(id, gid);
            for (var hop = 0; ; hop++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, current);
                request.Headers.TryAddWithoutValidation("Accept", "text/csv");
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                var code = (int)response.StatusCode;
                if (code is 301 or 302 or 303 or 307 or 308)
                {
                    // 追うのは許可ホストだけ・最大3回。それ以外（ログイン画面など）は公開されていない扱い。接続のたびにアドレスも検査する。
                    var location = response.Headers.Location;
                    if (hop >= RedirectsMax || location is null) return SheetFetchResult.Fail(SheetFetchResult.NotPublic);
                    var next = location.IsAbsoluteUri ? location : new Uri(current, location);
                    if (!RedirectAllowed(next) || next.AbsolutePath.StartsWith("/accounts", StringComparison.Ordinal) || next.AbsolutePath.StartsWith("/ServiceLogin", StringComparison.Ordinal)) return SheetFetchResult.Fail(SheetFetchResult.NotPublic);
                    current = next;
                    continue;
                }
                if (code is >= 300 and <= 399 or 401 or 403 or 404) return SheetFetchResult.Fail(SheetFetchResult.NotPublic);
                if (code != 200) return SheetFetchResult.Fail(SheetFetchResult.Unreachable);
                var type = response.Content.Headers.ContentType?.MediaType;
                if (!string.Equals(type, "text/csv", StringComparison.OrdinalIgnoreCase)) return SheetFetchResult.Fail(SheetFetchResult.NotCsv);
                if (response.Content.Headers.ContentLength > EventTimetableImportRules.CsvBytesMax) return SheetFetchResult.Fail(SheetFetchResult.TooLarge);
                await using var stream = await response.Content.ReadAsStreamAsync(ct);
                var buffer = new byte[EventTimetableImportRules.CsvBytesMax + 1];
                var total = 0;
                while (total < buffer.Length)
                {
                    var n = await stream.ReadAsync(buffer.AsMemory(total), ct);
                    if (n == 0) break;
                    total += n;
                }
                if (total > EventTimetableImportRules.CsvBytesMax) return SheetFetchResult.Fail(SheetFetchResult.TooLarge);
                try { return SheetFetchResult.Ok(new UTF8Encoding(false, true).GetString(buffer, 0, total)); }
                catch (DecoderFallbackException) { return SheetFetchResult.Fail(SheetFetchResult.NotCsv); }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception e) when (e is OperationCanceledException or HttpRequestException or SheetAddressBlockedException or IOException) { return SheetFetchResult.Fail(SheetFetchResult.Unreachable); }
    }

    public void Dispose() => http.Dispose();
}

sealed class SheetAddressBlockedException : Exception { }
