using System.ComponentModel.DataAnnotations;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
namespace Sem.Authentication;

/// <summary>
/// 状態を変えるJSON POSTの共通境界（招待登録・アカウントのパスキー操作で共有）。
/// POST限定・本文上限・Content-Type・圧縮拒否・Origin完全一致・X-CSRF-TOKEN＋Antiforgery・UTF-8/JSON厳格を、
/// この順序で検査する。ログインAPIは独自の実装のまま（このクラスへ移していない）。
/// 拒否した場合は応答を書き込み済みで null を返す。例外（JsonException・AntiforgeryValidationException）は呼び出し側の写像に任せる。
/// 診断（<paramref name="diagnose"/>）には段階と理由の固定語だけを渡し、メール・トークン・Cookie・credentialを含めない。
/// </summary>
internal static class JsonPostBoundary
{
    public const string InvalidInput = "入力内容を確認してください。";
    static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static async Task<JsonDocument?> ReadAsync(HttpContext context, AuthenticationSettings settings, IAntiforgery antiforgery,
        int bodyLimit, Action<string, string> diagnose, Func<Task<bool>>? afterAntiforgery = null)
    {
        if (!HttpMethods.IsPost(context.Request.Method))
        {
            context.Response.Headers.Allow = "POST";
            await WriteError(context, StatusCodes.Status405MethodNotAllowed, "この操作ではPOSTを使用してください。");
            return null;
        }
        if (context.Request.ContentLength is long contentLength && contentLength > bodyLimit)
        {
            await WriteError(context, StatusCodes.Status413PayloadTooLarge, "リクエスト本文が大きすぎます。");
            return null;
        }
        if (!HasJsonContentType(context.Request.ContentType))
        {
            await WriteError(context, StatusCodes.Status415UnsupportedMediaType, "application/jsonで送信してください。");
            return null;
        }
        var contentEncoding = context.Request.Headers["Content-Encoding"];
        if (contentEncoding.Count > 1 || contentEncoding.Count == 1 &&
            !string.Equals(contentEncoding[0]?.Trim(), "identity", StringComparison.OrdinalIgnoreCase))
        {
            await WriteError(context, StatusCodes.Status415UnsupportedMediaType, "圧縮されたリクエスト本文は使用できません。");
            return null;
        }
        if (!string.Equals(context.Request.Headers.Origin.ToString(), settings.PublicOrigin, StringComparison.Ordinal))
        {
            var origins = context.Request.Headers.Origin;
            diagnose("origin-rejected", origins.Count == 0 ? "missing" : origins.Count != 1 ? "multiple" : origins[0] == "null" ? "opaque" : "mismatch");
            await WriteError(context, StatusCodes.Status403Forbidden, "この送信元からの操作は許可されていません。");
            return null;
        }
        if (!context.Request.Headers.TryGetValue("X-CSRF-TOKEN", out var csrfValues) || csrfValues.Count != 1 || string.IsNullOrWhiteSpace(csrfValues[0]))
        {
            diagnose("csrf-rejected", "header-missing-or-invalid");
            await WriteError(context, StatusCodes.Status400BadRequest, "ページを再読み込みしてください。");
            return null;
        }
        // CSRF検証より前に本文サイズを制限する。
        var sizeFeature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (sizeFeature is { IsReadOnly: false }) sizeFeature.MaxRequestBodySize = bodyLimit;
        try { await antiforgery.ValidateRequestAsync(context); }
        catch (AntiforgeryValidationException) { diagnose("csrf-rejected", "validation-failed"); throw; }
        if (afterAntiforgery is not null && !await afterAntiforgery()) return null;
        diagnose("request-boundary-passed", "origin-and-csrf-valid");

        byte[] bytes;
        try { bytes = await ReadBoundedBodyAsync(context.Request, bodyLimit, context.RequestAborted); }
        catch (BodyTooLargeException)
        {
            await WriteError(context, StatusCodes.Status413PayloadTooLarge, "リクエスト本文が大きすぎます。");
            return null;
        }
        catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            await WriteError(context, StatusCodes.Status413PayloadTooLarge, "リクエスト本文が大きすぎます。");
            return null;
        }
        string json;
        try { json = StrictUtf8.GetString(bytes); }
        catch (DecoderFallbackException) { throw new JsonException(); }
        if (json.Length > 0 && json[0] == '\uFEFF') throw new JsonException();
        return JsonDocument.Parse(json, new JsonDocumentOptions
        {
            AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow, MaxDepth = 4
        });
    }

    // 期待するプロパティだけを、文字列として、重複なく受け取る。空文字・制御文字は意味検査へ回さず拒否。
    public static string[] ReadStrings(JsonElement root, string[] names, int[] maxLengths, bool allowEmpty = false)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new ValidationException(InvalidInput);
        var properties = root.EnumerateObject().ToArray();
        if (properties.Length != names.Length || properties.Select(p => p.Name).Distinct().Count() != names.Length)
            throw new ValidationException(InvalidInput);
        var values = new string[names.Length];
        for (var i = 0; i < names.Length; i++)
        {
            var property = properties.SingleOrDefault(p => p.Name == names[i]);
            if (property.Value.ValueKind != JsonValueKind.String) throw new ValidationException(InvalidInput);
            var value = property.Value.GetString()?.Trim();
            if (value is null || (!allowEmpty && value.Length == 0) || value.Length > maxLengths[i] || value.Any(char.IsControl))
                throw new ValidationException(InvalidInput);
            values[i] = value;
        }
        return values;
    }

    public static async Task WriteError(HttpContext context, int status, string message)
    {
        context.Response.StatusCode = status;
        await context.Response.WriteAsJsonAsync(new { error = message }, context.RequestAborted);
    }

    static bool HasJsonContentType(string? value)
    {
        if (!MediaTypeHeaderValue.TryParse(value, out var mediaType) ||
            !string.Equals(mediaType.MediaType, "application/json", StringComparison.OrdinalIgnoreCase)) return false;
        var parameters = mediaType.Parameters.ToArray();
        return parameters.Length == 0 || parameters.Length == 1 &&
            string.Equals(parameters[0].Name, "charset", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(parameters[0].Value?.Trim('"'), "utf-8", StringComparison.OrdinalIgnoreCase);
    }

    static async Task<byte[]> ReadBoundedBodyAsync(HttpRequest request, int maxBytes, CancellationToken ct)
    {
        using var output = new MemoryStream(Math.Min(maxBytes, 4096));
        var buffer = new byte[Math.Min(maxBytes + 1, 4096)];
        while (true)
        {
            var remaining = maxBytes + 1 - checked((int)output.Length);
            if (remaining <= 0) throw new BodyTooLargeException();
            var read = await request.Body.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining)), ct);
            if (read == 0) break;
            output.Write(buffer, 0, read);
            if (output.Length > maxBytes) throw new BodyTooLargeException();
        }
        return output.ToArray();
    }

    sealed class BodyTooLargeException : Exception { }
}
