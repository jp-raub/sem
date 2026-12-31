#pragma warning disable EF1002 // 表名は固定の検査用（利用者入力を含まない）
using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static Checks;

/// <summary>
/// イベントのヘッダー画像の保存・削除API（PUT／DELETE /api/ui/events/{id}/header）の検査。実HTTP経路・合成DB・合成画像（外部ファイルは使わない）。
/// 認可（非担当・不明は同じ404、入力検査より先）、境界（Origin・CSRF・Content-Type・Content-Length・10MiB）、形式・寸法・出力上限の拒否、
/// 変換結果（長辺1600px・縦横比・拡大なし・補助チャンク除去）、冪等、監査、書く表の限定、既存の読取API（GET）の結果、流量制限を確認する。
/// </summary>
static class HeaderImageChecks
{
    static string Path(string id) => $"/api/ui/events/{id}/header";
    static string Code(Resp r) => r.Json().TryGetProperty("code", out var c) ? c.GetString()! : "";
    static readonly byte[] Signature = [137, 80, 78, 71, 13, 10, 26, 10];
    const string Secret = "SENTINEL-HEADER-IMAGE-3e7a";

    static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(n => { var c = (uint)n; for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1; return c; }).ToArray();
    static uint Crc(ReadOnlySpan<byte> data) { var c = 0xFFFFFFFFu; foreach (var b in data) c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8); return c ^ 0xFFFFFFFFu; }
    static byte[] Chunk(string type, byte[] data)
    {
        var o = new byte[12 + data.Length];
        BinaryPrimitives.WriteUInt32BigEndian(o, (uint)data.Length);
        Encoding.ASCII.GetBytes(type, o.AsSpan(4, 4));
        data.CopyTo(o, 8);
        BinaryPrimitives.WriteUInt32BigEndian(o.AsSpan(8 + data.Length), Crc(o.AsSpan(4, 4 + data.Length)));
        return o;
    }
    static byte[] Ihdr(uint w, uint h) { var d = new byte[13]; BinaryPrimitives.WriteUInt32BigEndian(d, w); BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(4), h); d[8] = 8; d[9] = 2; return d; }

    /// <summary>RGBのPNG。<paramref name="text"/> があればIHDRの直後にtEXtチャンクを入れる（除去の確認用）。</summary>
    static byte[] Png(int w, int h, Func<int, int, (byte R, byte G, byte B)> px, string? text = null)
    {
        var raw = new byte[h * (1 + w * 3)];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++) { var (r, g, b) = px(x, y); var o = y * (1 + w * 3) + 1 + x * 3; raw[o] = r; raw[o + 1] = g; raw[o + 2] = b; }
        using var z = new MemoryStream();
        using (var zs = new ZLibStream(z, CompressionLevel.Fastest, true)) zs.Write(raw);
        using var output = new MemoryStream();
        output.Write(Signature); output.Write(Chunk("IHDR", Ihdr((uint)w, (uint)h)));
        if (text is not null) output.Write(Chunk("tEXt", Encoding.ASCII.GetBytes("Comment\0" + text)));
        output.Write(Chunk("IDAT", z.ToArray())); output.Write(Chunk("IEND", []));
        return output.ToArray();
    }
    static byte[] Noise(int w, int h) { var rng = new Random(7); var b = new byte[3]; return Png(w, h, (_, _) => { rng.NextBytes(b); return (b[0], b[1], b[2]); }); }
    static byte[] HeaderOnly(uint w, uint h)
    {
        using var o = new MemoryStream(); o.Write(Signature); o.Write(Chunk("IHDR", Ihdr(w, h))); o.Write(Chunk("IEND", [])); return o.ToArray();
    }
    static string[] ChunkTypes(byte[] png)
    {
        var types = new List<string>(); var offset = 8;
        while (offset + 12 <= png.Length) { var length = (int)BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(offset, 4)); types.Add(Encoding.ASCII.GetString(png, offset + 4, 4)); offset += 12 + length; }
        return types.ToArray();
    }
    static (int W, int H) Size(byte[] png) => ((int)BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(16, 4)), (int)BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(20, 4)));

    static async Task<string> CreateEvent(Client admin, string title)
    {
        var presets = (await admin.Get("/api/ui/event-creation/editor")).Json();
        var created = await admin.Post("/api/ui/events", new Dictionary<string, object?>
        {
            ["operationId"] = Guid.NewGuid().ToString(), ["title"] = title, ["scheduledDate"] = "2026-12-20T19:00:00+09:00", ["opensAt"] = null, ["location"] = "合成会場",
            ["presetVersion"] = presets.GetProperty("version").GetInt64(), ["presetIds"] = Array.Empty<string>(), ["addedParts"] = Array.Empty<object>()
        });
        Check(created.Code == 200, "（前提）イベントの作成 " + title);
        return created.Json().GetProperty("id").GetString()!;
    }

    static Task<byte[]?> Stored(Harness h, string id) => h.Db(d => d.EventHeaderImages.AsNoTracking().Where(x => x.EventId == id).Select(x => x.Data).SingleOrDefaultAsync());
    static Task<int> AuditCount(Harness h, string id, string action) => h.Db(d => d.Audits.AsNoTracking().CountAsync(a => a.EntityId == id && a.Action == action));

    public static async Task RunAsync()
    {
        var samples = MakeSamples(); // ポリシー適用前（最初の変換前）に作る
        await RunMainAsync();
        await RunFormatsAsync(samples);
        await RunOutputLimitAsync();
        await RunLimitsAsync();
    }

    static async Task RunMainAsync()
    {
        await using var h = await Harness.StartAsync();
        var admin = await RoleChecks.Admin(h, "hi-admin"); var manager = await h.SeedUser("hi-manager"); var other = await h.SeedUser("hi-other"); var general = await h.SeedUser("hi-general");
        var anon = h.NewClient();
        var (ca, _) = await h.Login(admin); var (cm, _) = await h.Login(manager); var (co, _) = await h.Login(other); var (cg, _) = await h.Login(general);
        var id = await CreateEvent(ca, "ヘッダー画像検査");
        var otherEvent = await CreateEvent(ca, "別イベント");
        await h.Db(async d =>
        {
            d.EventAdmins.Add(new EventAdmin { EventId = id, UserId = manager.Id, GrantedAt = "2026-10-26T00:00:00Z" });
            d.EventAdmins.Add(new EventAdmin { EventId = otherEvent, UserId = other.Id, GrantedAt = "2026-10-26T00:00:00Z" });
            await d.SaveChangesAsync();
        });
        var small = Png(64, 32, (x, y) => ((byte)(x * 3), (byte)(y * 6), 90));

        // ---- 認可：拒否では何も書かない。非担当・不明イベントは同じ404（本文・ヘッダーも同一）。入力検査（画像の中身）より先に拒否する --------------------------------
        var snapshot = await RoleChecks.All(h);
        Check((await anon.SendBytes(HttpMethod.Put, Path(id), small)).Code == 401 && (await anon.SendBytes(HttpMethod.Delete, Path(id), null)).Code == 401, "未認証はPUT・DELETEとも401");
        var limited = h.NewClient();
        Check((await limited.Get($"/test/limited-cookie/enrollment/{admin.Id}")).Code == 200, "（前提）限定Cookie");
        limited.ResetCsrf();
        Check((await limited.SendBytes(HttpMethod.Put, Path(id), small)).Code == 403, "限定Cookieは403");
        var unknown = await ca.SendBytes(HttpMethod.Put, Path("missing-event"), small);
        var mismatch = await co.SendBytes(HttpMethod.Put, Path(id), small);
        var general404 = await cg.SendBytes(HttpMethod.Put, Path(id), small);
        Check(unknown.Code == 404 && mismatch.Code == 404 && general404.Code == 404, "不明なイベント・別イベントの担当・一般利用者はPUTが404");
        Check(mismatch.Body == unknown.Body && mismatch.Body == general404.Body && mismatch.Headers == unknown.Headers && mismatch.Headers == general404.Headers, "404の本文・ヘッダーが同一（存在を区別させない）");
        Check((await co.SendBytes(HttpMethod.Put, Path(id), Encoding.ASCII.GetBytes("<svg xmlns='x'>not an image</svg>"))).Code == 404, "権限の無い利用者には、画像の中身の検査結果（415/400）を返さない");
        Check((await co.SendBytes(HttpMethod.Delete, Path(id), null)).Code == 404 && (await cg.SendBytes(HttpMethod.Delete, Path(id), null)).Code == 404, "非担当・一般のDELETEは404");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "認可の拒否では何も書かない");

        // ---- 境界：Origin・CSRF・Content-Type・クエリ・サイズ。拒否では何も書かない ---------------------------------------------------------------------------
        Check((await ca.SendBytes(HttpMethod.Put, Path(id), small, sendOrigin: false)).Code == 403, "Originが無いPUTは403");
        Check((await ca.SendBytes(HttpMethod.Put, Path(id), small, csrfHeader: false)).Code == 400, "CSRFトークンが無いPUTは400");
        Check((await ca.SendBytes(HttpMethod.Put, Path(id), small, "application/json")).Code == 415, "JSONのContent-TypeのPUTは415");
        Check((await ca.SendBytes(HttpMethod.Put, Path(id) + "?x=1", small)).Code == 400, "クエリ文字列は400");
        Check((await ca.SendBytes(HttpMethod.Delete, Path(id), small)).Code == 400, "本文つきのDELETEは400");
        Check((await ca.SendBytes(HttpMethod.Put, Path(id), new byte[10 * 1024 * 1024 + 1])).Code == 413, "10MiBを超える本文は413");
        Check((await ca.SendBytes(HttpMethod.Put, Path(id), new byte[3])).Code == 400, "極端に短い本文は400");

        // ---- 形式・寸法の拒否（変換前）。入力値・例外本文を応答へ含めない ---------------------------------------------------------------------------------------
        var svg = await ca.SendBytes(HttpMethod.Put, Path(id), Encoding.ASCII.GetBytes("<svg xmlns='http://www.w3.org/2000/svg'><script>" + Secret + "</script></svg>"));
        Check(svg.Code == 415 && Code(svg) == "format" && !svg.Body.Contains(Secret), "SVG（許可形式でない）は415 format");
        var truncated = await ca.SendBytes(HttpMethod.Put, Path(id), small[..40]);
        Check(truncated.Code == 400 && Code(truncated) is "decode", "途中で切れた画像は400 decode");
        var bomb = await ca.SendBytes(HttpMethod.Put, Path(id), HeaderOnly(20000, 20000));
        Check(bomb.Code == 400 && Code(bomb) == "dimensions", "寸法を偽った巨大画像（ピクセル爆弾）は変換せず400 dimensions");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "" && await Stored(h, id) is null, "境界・入力の拒否では何も書かない");

        // ---- 保存：長辺1600px・縦横比・メタデータ除去。書く表はEventHeaderImagesとAuditsだけ --------------------------------------------------------------------
        var versionBefore = await h.Db(d => d.SessionEvents.AsNoTracking().Where(x => x.Id == id).Select(x => x.RowVersion).SingleAsync());
        var before = await RoleChecks.All(h);
        var big = Png(3200, 1600, (x, y) => ((byte)(x / 13), (byte)(y / 7), 200), text: Secret);
        var saved = await ca.SendBytes(HttpMethod.Put, Path(id), big);
        Check(saved.Code == 200 && saved.Headers.Contains("no-store", StringComparison.OrdinalIgnoreCase), "全体管理者がPUTできる（no-store）");
        var body = saved.Json();
        Check(body.EnumerateObject().Select(x => x.Name).Order().SequenceEqual(["changed", "hasHeader", "height", "width"]) && body.GetProperty("hasHeader").GetBoolean() && body.GetProperty("changed").GetBoolean() &&
              body.GetProperty("width").GetInt32() == 1600 && body.GetProperty("height").GetInt32() == 800, "長辺1600px・縦横比を保った1600x800で保存");
        var stored = (await Stored(h, id))!;
        Check(stored.AsSpan(0, 8).SequenceEqual(Signature) && stored.Length <= 1024 * 1024 && Size(stored) == (1600, 800) &&
              ChunkTypes(stored).All(t => t is "IHDR" or "PLTE" or "tRNS" or "IDAT" or "IEND") && !Encoding.Latin1.GetString(stored).Contains(Secret), "保存はPNG・1MiB以下・必要なチャンクだけ（撮影情報・テキストを残さない）");
        Check(RoleChecks.Changed(before, await RoleChecks.All(h)) == "Audits,EventHeaderImages", "書く表はEventHeaderImagesとAuditsだけ（概要・配色・版は変えない）");
        Check(await h.Db(d => d.SessionEvents.AsNoTracking().Where(x => x.Id == id).Select(x => x.RowVersion).SingleAsync()) == versionBefore, "イベントの版（RowVersion）は変わらない");
        var audit = await h.Db(d => d.Audits.AsNoTracking().Where(a => a.EntityId == id && a.Action == EventHeaderImageService.SavedAction).ToListAsync());
        Check(audit.Count == 1 && audit[0].ActorId == admin.Id && audit[0].Detail == "ヘッダー画像を設定" && !(audit[0].Detail ?? "").Contains(Secret), "監査に設定を1件（画像のバイト・ファイル名を書かない）");
        Check(audit[0].BeforeState is not null && AuditState.Parse(audit[0].BeforeState)?.Any(k => k.Value == "なし") == true && AuditState.Parse(audit[0].AfterState)?.Any(k => k.Value == "あり") == true, "ヘッダー画像の監査に操作前（なし）・操作後（あり）の状態データが残る");
        var read = await ca.Get(Path(id));
        Check(read.Code == 200 && read.Headers.Contains("image/png"), $"既存の読取（GET）で画像を取得できる（{read.Code} {read.Headers.Replace("\n", " ")}）");
        Check((await ca.Get($"/api/ui/events/{id}/overview/editor")).Json().GetProperty("hasHeader").GetBoolean(), "概要の編集用読取のhasHeaderがtrue");

        // ---- 冪等：同じ画像の再送は書かず監査も増やさない。拡大しない・別画像で置換 ----------------------------------------------------------------------------
        before = await RoleChecks.All(h);
        var again = await ca.SendBytes(HttpMethod.Put, Path(id), big);
        Check(again.Code == 200 && !again.Json().GetProperty("changed").GetBoolean() && again.Json().GetProperty("width").GetInt32() == 1600, "同じ画像の再送は成功（changed=false）");
        Check(RoleChecks.Changed(before, await RoleChecks.All(h)) == "" && await AuditCount(h, id, EventHeaderImageService.SavedAction) == 1, "再送では何も書かない（監査も増えない）");
        var replaced = await cm.SendBytes(HttpMethod.Put, Path(id), small);
        Check(replaced.Code == 200 && replaced.Json().GetProperty("changed").GetBoolean() && replaced.Json().GetProperty("width").GetInt32() == 64 && replaced.Json().GetProperty("height").GetInt32() == 32, "担当管理者が別の画像へ置換できる（小さい画像は拡大しない）");
        Check(Size((await Stored(h, id))!) == (64, 32) && await AuditCount(h, id, EventHeaderImageService.SavedAction) == 2 &&
              await h.Db(d => d.Audits.AsNoTracking().AnyAsync(a => a.Action == EventHeaderImageService.SavedAction && a.Detail == "ヘッダー画像を変更" && a.ActorId == manager.Id)), "置換は監査「変更」に担当管理者で記録");
        Check(await Stored(h, otherEvent) is null && !(await ca.Get($"/api/ui/events/{otherEvent}/overview/editor")).Json().GetProperty("hasHeader").GetBoolean(), "別イベントの画像は変わらない");

        // ---- 削除：冪等・監査・読取が404へ ------------------------------------------------------------------------------------------------------------------
        var removed = await ca.SendBytes(HttpMethod.Delete, Path(id), null);
        Check(removed.Code == 200 && !removed.Json().GetProperty("hasHeader").GetBoolean() && removed.Json().GetProperty("changed").GetBoolean() && await Stored(h, id) is null, "DELETEで画像を削除できる");
        Check((await ca.Get(Path(id))).Code == 404 && !(await ca.Get($"/api/ui/events/{id}/overview/editor")).Json().GetProperty("hasHeader").GetBoolean(), "削除後は読取が404・hasHeaderがfalse");
        Check(await AuditCount(h, id, EventHeaderImageService.DeletedAction) == 1, "監査に削除を1件");
        before = await RoleChecks.All(h);
        var removedAgain = await ca.SendBytes(HttpMethod.Delete, Path(id), null);
        Check(removedAgain.Code == 200 && !removedAgain.Json().GetProperty("changed").GetBoolean() && RoleChecks.Changed(before, await RoleChecks.All(h)) == "", "画像が無いときの削除も成功（変更なし・何も書かない）");

        // ---- 監査画面に表示できる（操作名は日本語・分類は設定の変更） ------------------------------------------------------------------------------------------
        var auditView = await ca.Get($"/api/ui/events/{id}/audit");
        Check(auditView.Code == 200 && auditView.Body.Contains("ヘッダー画像の設定") && auditView.Body.Contains("ヘッダー画像の削除") && !auditView.Body.Contains(Secret), "イベント監査ログにヘッダー画像の操作が日本語で表示される");
    }


    /// <summary>実際の形式（EXIF回転つきJPEG・大きなJPEG・WebP・アニメーションGIF）の変換結果。ImageMagickで合成した画像だけを使う。</summary>
    static (byte[] exifJpeg, byte[] bigJpeg, byte[] overJpeg, byte[] webp, byte[] gif) MakeSamples()
    {
        // 画像はポリシー（xc等の生成コーダーを禁止）の適用前に作る。製品のポリシーは最初の変換前に適用される。
        byte[] exifJpeg, bigJpeg, overJpeg, webp, gif;
        using (var exif = new ImageMagick.MagickImage(ImageMagick.MagickColors.Red, 400, 200))
        {
            // EXIFのOrientation=6（時計回りに90度）のAPP1セグメントを、SOIの直後へ手で入れる（ビッグエンディアンのTIFF・IFD1項目）。
            byte[] app1 = [0xFF, 0xE1, 0x00, 0x22, (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0, 0, (byte)'M', (byte)'M', 0, 0x2A, 0, 0, 0, 8, 0, 1, 0x01, 0x12, 0, 3, 0, 0, 0, 1, 0, 6, 0, 0, 0, 0, 0, 0];
            var plain = exif.ToByteArray(ImageMagick.MagickFormat.Jpeg);
            exifJpeg = [.. plain[..2], .. app1, .. plain[2..]];
        }
        using (var big = new ImageMagick.MagickImage(ImageMagick.MagickColors.SteelBlue, 5200, 3900)) { big.Quality = 40; bigJpeg = big.ToByteArray(ImageMagick.MagickFormat.Jpeg); }
        using (var over = new ImageMagick.MagickImage(ImageMagick.MagickColors.White, 6000, 4000)) overJpeg = over.ToByteArray(ImageMagick.MagickFormat.Jpeg);
        using (var w = new ImageMagick.MagickImage(ImageMagick.MagickColors.Green, 800, 600)) webp = w.ToByteArray(ImageMagick.MagickFormat.WebP);
        using (var frames = new ImageMagick.MagickImageCollection())
        {
            frames.Add(new ImageMagick.MagickImage(ImageMagick.MagickColors.Red, 120, 80) { AnimationDelay = 10 });
            frames.Add(new ImageMagick.MagickImage(ImageMagick.MagickColors.Blue, 120, 80) { AnimationDelay = 10 });
            gif = frames.ToByteArray(ImageMagick.MagickFormat.Gif);
        }
        return (exifJpeg, bigJpeg, overJpeg, webp, gif);
    }

    static async Task RunFormatsAsync((byte[] exifJpeg, byte[] bigJpeg, byte[] overJpeg, byte[] webp, byte[] gif) samples)
    {
        var (exifJpeg, bigJpeg, overJpeg, webp, gif) = samples;
        System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(ProfileImageProcessor).TypeHandle);
        await using var h = await Harness.StartAsync();
        var admin = await RoleChecks.Admin(h, "hi-fmt-admin"); var (ca, _) = await h.Login(admin);
        var id = await CreateEvent(ca, "形式検査");
        async Task<(Resp R, byte[]? Data)> Put(byte[] bytes) { var r = await ca.SendBytes(HttpMethod.Put, Path(id), bytes); return (r, await Stored(h, id)); }

        // EXIFの向き（RightTop＝時計回りに90度）：400x200のJPEGは回転後の200x400で保存され、EXIFは残らない。
        using (var probe = new ImageMagick.MagickImage(exifJpeg)) Check(probe.Orientation == ImageMagick.Orientation.RightTop, "（前提）作ったJPEGにEXIFの向きが入っている（" + probe.Orientation + " exifマーカー=" + Encoding.Latin1.GetString(exifJpeg).Contains("Exif") + " profile=" + (probe.GetExifProfile() is { } pr ? string.Join(",", pr.Values.Select(v => v.Tag + "=" + v.GetValue())) : "なし") + "）");
        var e = await Put(exifJpeg);
        Check(e.R.Code == 200 && e.R.Json().GetProperty("width").GetInt32() == 200 && e.R.Json().GetProperty("height").GetInt32() == 400, "EXIFの回転が適用される（400x200→200x400）" + e.R.Code + e.R.Body);
        Check(e.Data is { } d1 && !Encoding.Latin1.GetString(d1).Contains("Exif") && ChunkTypes(d1).All(t => t is "IHDR" or "PLTE" or "tRNS" or "IDAT" or "IEND"), "EXIF・補助チャンクが残らない");
        // 大きなJPEG（5200x3900＝約2000万画素）：10MiB未満で、長辺1600pxへ縮小する。
        Check(bigJpeg.Length < 10 * 1024 * 1024, "（前提）大きなJPEGが10MiB未満");
        var b = await Put(bigJpeg);
        Check(b.R.Code == 200 && b.R.Json().GetProperty("width").GetInt32() == 1600 && b.R.Json().GetProperty("height").GetInt32() == 1200, "大きなJPEGは縦横比を保って1600x1200へ縮小（" + b.R.Code + " " + b.R.Body + "）");
        // 2400万画素（6000x4000）は展開がメモリ上限を超えるため400 dimensionsで拒否し、保存済みは変えない。
        var before = await Stored(h, id);
        var o = await ca.SendBytes(HttpMethod.Put, Path(id), overJpeg);
        Check(o.Code == 400 && Code(o) == "dimensions" && (await Stored(h, id))!.AsSpan().SequenceEqual(before), "2400万画素のJPEGは400 dimensions・保存済みは変わらない（" + o.Code + o.Body + "）");
        var wp = await Put(webp);
        Check(wp.R.Code == 200 && wp.R.Json().GetProperty("width").GetInt32() == 800 && wp.R.Json().GetProperty("height").GetInt32() == 600, "WebPを保存できる（800x600のまま）");
        // アニメーションGIF：先頭フレームだけ。
        var g = await Put(gif);
        Check(g.R.Code == 200 && g.Data is { } d && Size(d) == (120, 80), "アニメーションGIFを保存できる（120x80）");
        using var stored = new ImageMagick.MagickImage(g.Data!);
        var px = stored.GetPixels().GetPixel(10, 10).ToColor()!;
        Check(px.R > 200 && px.B < 60, "保存されたのは先頭フレーム（赤）");
    }

    /// <summary>出力が上限を超える画像は、色数・長辺を下げても収まらないとき400 output。何も書かない。</summary>
    static async Task RunOutputLimitAsync()
    {
        await using var h = await Harness.StartAsync(o => o.HeaderImageMaxOutputBytes = 2000);
        var admin = await RoleChecks.Admin(h, "hi-limit-admin"); var (ca, _) = await h.Login(admin);
        var id = await CreateEvent(ca, "出力上限");
        var snapshot = await RoleChecks.All(h);
        var r = await ca.SendBytes(HttpMethod.Put, Path(id), Noise(600, 400));
        Check(r.Code == 400 && Code(r) == "output" && await Stored(h, id) is null && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "出力が上限を超える画像は400 output・何も書かない");
        var ok = await ca.SendBytes(HttpMethod.Put, Path(id), Png(40, 20, (_, _) => (10, 20, 30)));
        Check(ok.Code == 200 && await Stored(h, id) is { Length: <= 2000 }, "上限内に収まる画像は保存できる");
    }

    static async Task RunLimitsAsync()
    {
        await using var h = await Harness.StartAsync(o => o.HeaderImageUserPermitLimit = 2);
        var admin = await RoleChecks.Admin(h, "hi-rate-admin"); var (ca, _) = await h.Login(admin);
        var id = await CreateEvent(ca, "流量制限");
        var tiny = Png(8, 8, (_, _) => (1, 2, 3));
        var codes = new List<int>();
        for (var i = 0; i < 3; i++) codes.Add((await ca.SendBytes(HttpMethod.Put, Path(id), tiny)).Code);
        Check(codes.SequenceEqual([200, 200, 429]), "ユーザー別の流量制限を超えると429（" + string.Join(",", codes) + "）");
    }
}
