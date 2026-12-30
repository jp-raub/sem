namespace Sem.Authentication;

/// <summary>粗い端末の分類（種類・ブラウザー・OS）。User-Agent の生の文字列は残さず、この分類だけを保存・表示する。</summary>
public readonly record struct DeviceInfo(string DeviceClass, string Browser, string Os);

/// <summary>
/// User-Agent から、端末の種類（pc・smartphone・tablet・other）・ブラウザー・OSの粗い分類を返す。
/// 同じ分類の端末は区別できない（端末の識別子・IPアドレスを残さないための前提）。判定できないものは「その他」。
/// </summary>
public static class DeviceClassifier
{
    public const string Other = "その他";

    public static DeviceInfo Classify(string? userAgent)
    {
        var ua = userAgent is { Length: > 0 and <= 1024 } ? userAgent : "";
        string os =
            ua.Contains("iPhone", StringComparison.Ordinal) || ua.Contains("iPad", StringComparison.Ordinal) || ua.Contains("iPod", StringComparison.Ordinal) ? "iOS" :
            ua.Contains("Android", StringComparison.Ordinal) ? "Android" :
            ua.Contains("CrOS", StringComparison.Ordinal) ? "ChromeOS" :
            ua.Contains("Windows", StringComparison.Ordinal) ? "Windows" :
            ua.Contains("Macintosh", StringComparison.Ordinal) || ua.Contains("Mac OS X", StringComparison.Ordinal) ? "macOS" :
            ua.Contains("Linux", StringComparison.Ordinal) || ua.Contains("X11", StringComparison.Ordinal) ? "Linux" : Other;
        string browser =
            ua.Contains("Edg/", StringComparison.Ordinal) || ua.Contains("EdgA/", StringComparison.Ordinal) || ua.Contains("EdgiOS/", StringComparison.Ordinal) ? "Edge" :
            ua.Contains("OPR/", StringComparison.Ordinal) || ua.Contains("Opera", StringComparison.Ordinal) ? "Opera" :
            ua.Contains("Firefox/", StringComparison.Ordinal) || ua.Contains("FxiOS/", StringComparison.Ordinal) ? "Firefox" :
            ua.Contains("Chrome/", StringComparison.Ordinal) || ua.Contains("CriOS/", StringComparison.Ordinal) ? "Chrome" :
            ua.Contains("Safari/", StringComparison.Ordinal) ? "Safari" : Other;
        string kind =
            ua.Contains("iPad", StringComparison.Ordinal) ? "tablet" :
            ua.Contains("iPhone", StringComparison.Ordinal) || ua.Contains("iPod", StringComparison.Ordinal) ? "smartphone" :
            os == "Android" ? (ua.Contains("Mobile", StringComparison.Ordinal) ? "smartphone" : "tablet") :
            os is "Windows" or "macOS" or "Linux" or "ChromeOS" ? "pc" : "other";
        return new(kind, browser, os);
    }
}
