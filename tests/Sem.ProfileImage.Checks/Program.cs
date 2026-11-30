using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;

// WP06 PR②：プロフィール画像の保存・削除API。合成データ・一時SQLite・loopback HTTPS・偽の時計。実HTTP経路（境界→通常セッション→変換→保存→読取API）を通す。
// 画像は全てコードで作った合成画像（単色の帯・乱数）。実写真は使わない。
var checks = 0;
void Check(bool value, string label) { if (!value) throw new Exception("検査失敗: " + label); checks++; }
const string Image = "/api/ui/profile/image", Editor = "/api/ui/profile/editor", Text = "/api/ui/profile/text";
const string Sentinel = "SENTINEL-PROFILE-IMAGE-7c1e";

// 製品側のImageMagickポリシー（読み：JPEG・PNG・GIF・WebP／書き：PNG）を、検査用の読み取りより前に有効にする。
ProfileImageProcessor.Inspect(Fixtures.JpegWide);

await using var h = await Harness.StartAsync();

async Task<(byte[] Data, int W, int H, long Ver)?> Row(string id) => await h.Db(async d =>
{
    var r = await d.ProfileImages.AsNoTracking().SingleOrDefaultAsync(x => x.UserId == id);
    return r is null ? ((byte[], int, int, long)?)null : (r.Data, r.Width, r.Height, r.RowVersion);
});
async Task<string> Snapshot(string id)
{
    var r = await Row(id);
    return r is null ? "none" : Convert.ToBase64String(r.Value.Data) + "|" + r.Value.W + "|" + r.Value.H + "|" + r.Value.Ver;
}
async Task<long> TextVersion(string id) => await h.Db(d => d.UserProfiles.AsNoTracking().Where(p => p.UserId == id).Select(p => p.RowVersion).SingleAsync());
async Task<long> EditorImageVersion(Client c) => (await c.Get(Editor)).Json().GetProperty("imageVersion").GetInt64();
int op = 0;
string Op() => "op-" + (++op);
async Task<Client.Raw> Up(Client c, byte[] image, long? version, string? ct = "application/octet-stream") => await c.Upload(image, version, ct, Op());
async Task<Client.Raw> Del(Client c, long? version) => await c.Delete(version, Op());
string Code(Client.Raw r) => r.Json().TryGetProperty("code", out var c) ? c.GetString()! : "";
bool OnlyEssential(byte[] png) => Imaging.ChunkTypes(png).All(t => t is "IHDR" or "PLTE" or "tRNS" or "IDAT" or "IEND");

// ---- 認証：未認証・限定Cookie・失効 --------------------------------------------------------------------
var alice = await h.SeedUser("alice");
var bob = await h.SeedUser("bob");
var tiny = Imaging.Solid(8, 8, 200, 30, 30);
var anon = h.NewClient();
Check((await Up(anon, tiny, 0)).Code == 401, "未認証のアップロードは401");
Check((await Del(anon, 0)).Code == 401, "未認証の削除は401");
foreach (var kind in new[] { "enrollment", "recovery", "setup" })
{
    var limited = h.NewClient();
    Check((await limited.Get($"/test/limited-cookie/{kind}/{alice.Id}")).Code == 200, "限定Cookie準備 " + kind);
    limited.ResetCsrf();
    Check((await Up(limited, tiny, 0)).Code == 403, "限定Cookie(" + kind + ")のアップロードは403");
    Check((await Del(limited, 0)).Code == 403, "限定Cookie(" + kind + ")の削除は403");
}
var carolSeed = await h.SeedUser("carol");
var (carol, carolSession) = await h.Login(carolSeed);
var first = await Up(carol, tiny, 0); Check(first.Code == 200, "通常セッションはアップロードできる " + first.Code + first.Text);
await h.Db(async d => { d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = AuthenticationSession.Hash(carolSession), UserId = carolSeed.Id, RevokedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
var carolBefore = await Snapshot(carolSeed.Id);
carol.ResetCsrf(); // トークンはログイン中の利用者へ束縛される。失効後は取り直す
var rv1 = await Up(carol, Imaging.Solid(8, 8, 1, 2, 3), 1); var rv2 = await Del(carol, 1);
Check(rv1.Code == 401 && rv2.Code == 401 && carolBefore == await Snapshot(carolSeed.Id), "失効後はアップロードも削除も401で何も変えない");
var dave = await h.SeedUser("dave"); var (daveClient, _) = await h.Login(dave);
await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == dave.Id); u.SecurityStamp = "changed"; await d.SaveChangesAsync(); });
Check((await Up(daveClient, tiny, 0)).Code == 401 && await Row(dave.Id) is null, "SecurityStamp変更後は保存を拒否し何も作らない");
var erin = await h.SeedUser("erin"); var (erinClient, _) = await h.Login(erin);
await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == erin.Id); u.Enabled = false; await d.SaveChangesAsync(); });
Check((await Up(erinClient, tiny, 0)).Code == 401, "無効化された利用者は拒否");

// ---- 編集用取得：imageVersion ---------------------------------------------------------------------------
var (a, _) = await h.Login(alice);
var (b, _) = await h.Login(bob);
var ed = await a.Get(Editor);
Check(ed.Code == 200 && ed.Json().GetProperty("imageVersion").GetInt64() == 0 && ed.Json().GetProperty("textVersion").GetInt64() == 1, "画像が無ければimageVersionは0（文面の版とは別）");
Check((await b.Get($"/api/ui/profiles/{alice.Id}")).Code == 200 && !(await b.Get($"/api/ui/profiles/{alice.Id}")).Body.Contains("imageVersion", StringComparison.OrdinalIgnoreCase), "他人向けの読取DTOに画像の版は出ない");

// ---- 各形式の保存→読取APIで同じバイト（PNG・512px以下・1MiB以下） ------------------------------------------
async Task<byte[]> ReadBack(Client viewer, string ownerId, byte[] expectedStored, string label)
{
    var r = await viewer.GetRaw($"/api/ui/profiles/{ownerId}/image");
    Check(r.Code == 200 && r.ContentType == "image/png" && r.Body.AsSpan().SequenceEqual(expectedStored), label + "：読取APIが保存した同じバイトを配信");
    Check(r.Body.AsSpan(0, 8).SequenceEqual(Imaging.PngSignature) && r.Body.Length <= 1048576 && Imaging.PngSize(r.Body).W is >= 1 and <= 512 && Imaging.PngSize(r.Body).H is >= 1 and <= 512, label + "：PNG・512px以下・1MiB以下");
    Check(OnlyEssential(r.Body), label + "：補助チャンク（日時・テキスト・色空間等）が無い");
    return r.Body;
}
long av = 0;
var formats = new (string Name, byte[] Bytes, string ContentType, int Expected)[]
{
    ("PNG", Imaging.Png(300, 100, (x, _) => x < 100 ? ((byte)255, (byte)0, (byte)0, (byte)255) : x < 200 ? ((byte)0, (byte)255, (byte)0, (byte)255) : ((byte)0, (byte)0, (byte)255, (byte)255)), "image/png", 100),
    ("JPEG", Fixtures.JpegWide, "image/jpeg", 100),
    ("GIF", Fixtures.GifWide, "image/gif", 100),
    ("WebP（可逆）", Fixtures.WebpLosslessWide, "image/webp", 100),
    ("WebP（非可逆）", Fixtures.WebpLossyWide, "application/octet-stream", 100),
};
foreach (var f in formats)
{
    var r = await Up(a, f.Bytes, av, f.ContentType);
    Check(r.Code == 200, f.Name + "の保存は200 " + r.Code + r.Text);
    var j = r.Json(); av++;
    Check(j.GetProperty("imageVersion").GetInt64() == av && j.GetProperty("width").GetInt32() == f.Expected && j.GetProperty("height").GetInt32() == f.Expected, f.Name + "：版+1・中央の正方形（300x100→100x100）");
    var stored = (await Row(alice.Id))!.Value;
    Check(stored.Ver == av && stored.W == f.Expected && stored.H == f.Expected, f.Name + "：保存した寸法と版");
    var served = await ReadBack(a, alice.Id, stored.Data, f.Name);
    Check((await ReadBack(b, alice.Id, stored.Data, f.Name + "（他の利用者から）")).Length == served.Length, f.Name + "：他の利用者にも配信される");
    Check(Imaging.Near(Imaging.Pixel(served, 50, 50), (0, 255, 0)) && Imaging.Near(Imaging.Pixel(served, 2, 2), (0, 255, 0)) && Imaging.Near(Imaging.Pixel(served, 97, 97), (0, 255, 0)), f.Name + "：中央の色（緑）で、赤・青の両端は切り出されている");
    Check((await EditorImageVersion(a)) == av, f.Name + "：編集用取得のimageVersionが一致");
}

// ---- 中央の正方形切り出し・縮小・拡大しない ------------------------------------------------------------------
var tall = await Up(a, Fixtures.JpegTall, av); av++;
var tallBytes = (await Row(alice.Id))!.Value.Data;
Check(tall.Code == 200 && tall.Json().GetProperty("width").GetInt32() == 100 && tall.Json().GetProperty("height").GetInt32() == 100 && Imaging.Near(Imaging.Pixel(tallBytes, 50, 50), (0, 255, 0)) && Imaging.Near(Imaging.Pixel(tallBytes, 50, 3), (0, 255, 0)), "縦長（100x300）も中央の正方形（緑）");
var big = await Up(a, Fixtures.JpegBig, av); av++;
var bigBytes = (await Row(alice.Id))!.Value.Data;
Check(big.Code == 200 && big.Json().GetProperty("width").GetInt32() == 512 && big.Json().GetProperty("height").GetInt32() == 512 && Imaging.PngSize(bigBytes) == (512, 512), "大きい画像（1200x800）は中央の800x800を512x512へ縮小");
Check(Imaging.Near(Imaging.Pixel(bigBytes, 256, 256), (0, 255, 0)) && Imaging.Near(Imaging.Pixel(bigBytes, 20, 256), (255, 0, 0)) && Imaging.Near(Imaging.Pixel(bigBytes, 492, 256), (0, 0, 255)), "縮小後の色配置：切り出し幅800の左端は赤（200〜400）・中央は緑・右端は青（800〜1000）");
var small = await Up(a, Imaging.Png(40, 30, (x, y) => ((byte)(x * 6), (byte)(y * 8), (byte)10, (byte)255)), av); av++;
Check(small.Code == 200 && small.Json().GetProperty("width").GetInt32() == 30 && small.Json().GetProperty("height").GetInt32() == 30, "小さい画像（40x30）は拡大せず短辺の正方形（30x30）のまま");
var exact = await Up(a, Imaging.Solid(512, 512, 10, 20, 30), av); av++;
Check(exact.Code == 200 && exact.Json().GetProperty("width").GetInt32() == 512 && exact.Json().GetProperty("height").GetInt32() == 512, "512x512はそのまま");
var wideBig = await Up(a, Imaging.Png(2000, 700, (x, _) => x < 650 ? ((byte)255, (byte)0, (byte)0, (byte)255) : x < 1350 ? ((byte)0, (byte)0, (byte)255, (byte)255) : ((byte)255, (byte)0, (byte)0, (byte)255)), av); av++;
var wideBytes = (await Row(alice.Id))!.Value.Data;
Check(wideBig.Code == 200 && Imaging.PngSize(wideBytes) == (512, 512) && Imaging.Near(Imaging.Pixel(wideBytes, 256, 256), (0, 0, 255)) && Imaging.Near(Imaging.Pixel(wideBytes, 8, 8), (0, 0, 255)), "2000x700のPNGは中央700x700（青）を512x512へ");
var heavy = await Up(a, Imaging.Solid(4000, 3000, 12, 140, 90), av); av++;
Check(heavy.Code == 200 && Imaging.PngSize((await Row(alice.Id))!.Value.Data) == (512, 512), "1200万画素（4000x3000）も上限内なら変換できる");

// ---- EXIFの回転とメタデータ除去 ---------------------------------------------------------------------------
var exif = await Up(a, Fixtures.JpegExifRotate, av); av++;
var exifBytes = (await Row(alice.Id))!.Value.Data;
Check(exif.Code == 200 && Imaging.PngSize(exifBytes) == (100, 100), "EXIF回転つき（200x100・Orientation=6）は回転後の中央正方形（100x100）");
Check(Imaging.Near(Imaging.Pixel(exifBytes, 50, 20), (255, 0, 0)) && Imaging.Near(Imaging.Pixel(exifBytes, 80, 20), (255, 0, 0)) && Imaging.Near(Imaging.Pixel(exifBytes, 50, 80), (0, 0, 255)) && Imaging.Near(Imaging.Pixel(exifBytes, 20, 80), (0, 0, 255)), "EXIFの回転を適用してから切り出す（上が赤・下が青。回転しなければ左が赤・右が青になる）");
Check(OnlyEssential(exifBytes) && !Imaging.Contains(exifBytes, "SENTINEL") && !Imaging.Contains(exifBytes, "Exif") && !Imaging.Contains(exifBytes, "tEXt") && !Imaging.Contains(exifBytes, "eXIf"), "出力にEXIF・テキスト・コメントが無い");
var withText = Imaging.Png(32, 32, (x, y) => ((byte)(x * 8), (byte)(y * 8), (byte)50, (byte)255), false,
    ("tEXt", Encoding.ASCII.GetBytes("Comment\0" + Sentinel)), ("eXIf", Encoding.ASCII.GetBytes("MM\0*" + Sentinel)), ("tIME", [0x07, 0xEA, 1, 1, 0, 0, 0]));
var textUp = await Up(a, withText, av); av++;
var textBytes = (await Row(alice.Id))!.Value.Data;
Check(textUp.Code == 200 && OnlyEssential(textBytes) && !Imaging.Contains(textBytes, Sentinel) && !textUp.Text.Contains(Sentinel), "PNGのtEXt・eXIf・tIMEチャンクは出力に残らない");

// ---- 拒否：形式・壊れた画像・寸法 ------------------------------------------------------------------------
async Task RejectImage(string label, byte[] bytes, int status, string code, string contentType = "application/octet-stream")
{
    var before = await Snapshot(alice.Id);
    var r = await Up(a, bytes, av, contentType);
    Check(r.Code == status && (code == "" || Code(r) == code), $"{label}は{status}{(code == "" ? "" : "（" + code + "）")}で拒否（実際 {r.Code} {Code(r)}）");
    Check(before == await Snapshot(alice.Id) && !r.Text.Contains(Sentinel), label + "は何も保存せず、入力内容を返さない");
}
var textBytesHead = Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"10\" height=\"10\"><script>alert('" + Sentinel + "')</script></svg>");
await RejectImage("SVG", textBytesHead, 415, "format", "image/svg+xml");
await RejectImage("SVG（octet-stream）", textBytesHead, 415, "format");
await RejectImage("BMP", Imaging.Pad("BM"u8.ToArray(), 80), 415, "format", "image/bmp");
await RejectImage("TIFF（リトルエンディアン）", Imaging.Pad([0x49, 0x49, 0x2A, 0x00, 8, 0, 0, 0], 80), 415, "format", "image/tiff");
await RejectImage("TIFF（ビッグエンディアン）", Imaging.Pad([0x4D, 0x4D, 0x00, 0x2A, 0, 0, 0, 8], 80), 415, "format");
await RejectImage("PDF", Encoding.ASCII.GetBytes("%PDF-1.4\n1 0 obj<</Type/Catalog>>endobj\ntrailer<</Root 1 0 R>>\n%%EOF"), 415, "format");
await RejectImage("HEIC", Imaging.Pad([0, 0, 0, 24, .. "ftypheic"u8.ToArray()], 64), 415, "format", "image/heic");
await RejectImage("動画（MP4）", Imaging.Pad([0, 0, 0, 24, .. "ftypisom"u8.ToArray()], 64), 415, "format");
await RejectImage("拡張子偽装（PNGの名前のテキスト）", Encoding.UTF8.GetBytes("これはPNGではありません。" + Sentinel), 415, "format", "image/png");
await RejectImage("不明な形式（乱数風のバイト列）", Enumerable.Range(0, 300).Select(i => (byte)(i * 37 + 11)).ToArray(), 415, "format");
await RejectImage("11バイト（短すぎる）", Imaging.PngSignature.Concat(new byte[] { 0, 0, 0 }).ToArray(), 400, "decode");
await RejectImage("PNGシグネチャだけ（IHDR無し）", Imaging.Pad(Imaging.PngSignature, 40), 400, "decode");
var pngFull = Imaging.Png(64, 64, (x, y) => ((byte)(x * 4), (byte)(y * 4), (byte)99, (byte)255));
await RejectImage("途中で切れたPNG", pngFull[..(pngFull.Length / 2)], 400, "decode");
await RejectImage("途中で切れたJPEG", Fixtures.JpegBig[..(Fixtures.JpegBig.Length / 3)], 400, "decode");
await RejectImage("途中で切れたGIF", Fixtures.GifWide[..(Fixtures.GifWide.Length / 2)], 400, "decode");
await RejectImage("途中で切れたWebP", Fixtures.WebpLosslessWide[..(Fixtures.WebpLosslessWide.Length - 12)], 400, "decode");
var corrupted = (byte[])pngFull.Clone(); for (var i = 60; i < 80; i++) corrupted[i] ^= 0x5A;
await RejectImage("IDATを壊したPNG", corrupted, 400, "decode");
await RejectImage("ピクセル数爆弾（PNGヘッダー100000x100000）", Imaging.PngHeaderOnly(100000, 100000), 400, "dimensions");
await RejectImage("ピクセル数爆弾（PNGヘッダー65535x65535）", Imaging.PngHeaderOnly(65535, 65535), 400, "dimensions");
await RejectImage("一辺が上限超（12001x1）", Imaging.PngHeaderOnly(12001, 1), 400, "dimensions");
await RejectImage("画素数が上限超（5000x5000＝25M）", Imaging.PngHeaderOnly(5000, 5000), 400, "dimensions");
await RejectImage("寸法0", Imaging.PngHeaderOnly(0, 10), 400, "dimensions");
await RejectImage("JPEGのSOFを30000x30000に偽装", Imaging.PatchJpegSize(Fixtures.JpegWide, 30000, 30000), 400, "dimensions");
await RejectImage("巨大な論理画面のGIF（20000x20000）", Imaging.PatchGifScreen(Fixtures.GifWide, 20000, 20000), 400, "dimensions");
await RejectImage("先頭フレームだけ巨大なGIF（論理画面10x10・フレーム20000x20000）", Imaging.GifHugeFrame(20000, 20000), 400, "dimensions");
await RejectImage("WebP（可逆）の寸法を16000x16000に偽装", Imaging.PatchWebpLosslessSize(Fixtures.WebpLosslessWide, 16000, 16000), 400, "dimensions");
var animated = await Up(a, Fixtures.GifAnimated, av); av++;
var animatedBytes = (await Row(alice.Id))!.Value.Data;
Check(animated.Code == 200 && Imaging.PngSize(animatedBytes) == (30, 30) && Imaging.Near(Imaging.Pixel(animatedBytes, 15, 15), (255, 0, 0)), "アニメーションGIFは先頭フレーム（赤）だけを使う");

// ---- 出力が1MiBを超える場合 ----------------------------------------------------------------------------------
var noise = Imaging.Noise(512, 512);
Check(noise.Length > 1048576 && noise.Length < 10 * 1048576, "（前提）乱数のRGBA 512x512は1MiBを超える入力");
var noiseUp = await Up(a, noise, av); av++;
var noiseBytes = (await Row(alice.Id))!.Value.Data;
Check(noiseUp.Code == 200 && noiseBytes.Length <= 1048576 && Imaging.PngSize(noiseBytes) == (512, 512) && OnlyEssential(noiseBytes), "出力が1MiBを超えるときは圧縮条件を強めて再試行し、1MiB以下で保存する");
await ReadBack(a, alice.Id, noiseBytes, "乱数画像");
await using (var strict = await Harness.StartAsync(o => o.MaxOutputBytes = 1500))
{
    var (sc, _) = await strict.Login(await strict.SeedUser("strict"));
    var rejected = await sc.Upload(Imaging.Noise(128, 128), 0, "image/png", "strict-op");
    Check(rejected.Code == 400 && Code(rejected) == "output" && await strict.Db(d => d.ProfileImages.CountAsync()) == 0, "再試行しても上限を超えるときは400（output）で何も保存しない");
}

// ---- 版・競合・再送・同時保存 ----------------------------------------------------------------------------------
var gina = await h.SeedUser("gina"); var (g, _) = await h.Login(gina);
var red = Imaging.Solid(40, 40, 255, 0, 0); var blue = Imaging.Solid(40, 40, 0, 0, 255);
var g1 = await Up(g, red, null); // ヘッダー無し＝0
Check(g1.Code == 200 && g1.Json().GetProperty("imageVersion").GetInt64() == 1 && (await Row(gina.Id))!.Value.Ver == 1, "行が無い利用者は期待版0（ヘッダー無し）で行を作る（版1）");
var gStored = (await Row(gina.Id))!.Value.Data;
var replay = await Up(g, red, 0);
Check(replay.Code == 200 && replay.Text == g1.Text && (await Row(gina.Id))!.Value.Ver == 1 && (await Row(gina.Id))!.Value.Data.AsSpan().SequenceEqual(gStored), "同じ画像の再送（期待版+1・保存済みとバイト一致）は200で同じ結果。版は進まない");
var diff = await Up(g, blue, 0);
Check(diff.Code == 409 && diff.Json().GetProperty("currentVersion").GetInt64() == 1 && (await Row(gina.Id))!.Value.Data.AsSpan().SequenceEqual(gStored) && !diff.Text.Contains("blue"), "別の画像の同じ期待版は409（currentVersion）で何も変えない");
var g2 = await Up(g, blue, 1);
Check(g2.Code == 200 && g2.Json().GetProperty("imageVersion").GetInt64() == 2, "正しい期待版で更新（版+1）");
Check((await Up(g, red, 0)).Code == 409 && (await Up(g, red, 5)).Code == 409, "期待版が古い・先の版は409");
Check((await Up(g, blue, 1)).Code == 200 && (await Row(gina.Id))!.Value.Ver == 2, "更新の再送（期待版+1・一致）は200");
// 同時保存（複数ラウンド）：別々の画像を同じ期待版で4並列
var hana = await h.SeedUser("hana"); var (hc, _) = await h.Login(hana);
long hv = 0;
await hc.Csrf();
for (var round = 0; round < 5; round++)
{
    var images = Enumerable.Range(0, 4).Select(i => Imaging.Solid(24, 24, (byte)(round * 40 + i * 9), (byte)(i * 50), 77)).ToArray();
    var results = await Task.WhenAll(images.Select(img => hc.Upload(img, hv, "image/png", Op())));
    var ok = results.Where(r => r.Code == 200).ToArray(); var conflicts = results.Where(r => r.Code == 409).ToArray();
    Check(ok.Length == 1 && conflicts.Length == 3, $"同時保存（{round + 1}回目）は成功1件・他は409（成功{ok.Length}／409 {conflicts.Length}／他 {results.Length - ok.Length - conflicts.Length}）");
    Check(conflicts.All(c => c.Json().GetProperty("currentVersion").GetInt64() == hv + 1), "409はcurrentVersionを返す");
    hv++;
    var now = (await Row(hana.Id))!.Value;
    Check(now.Ver == hv && ok[0].Json().GetProperty("imageVersion").GetInt64() == hv, "勝った保存だけが反映され版は1だけ進む");
}

// ---- 削除 --------------------------------------------------------------------------------------------------------
var iris = await h.SeedUser("iris"); var (ic, _) = await h.Login(iris);
Check((await Del(ic, null)).Code == 200 && (await Del(ic, 0)).Json().GetProperty("imageVersion").GetInt64() == 0 && await Row(iris.Id) is null, "画像が無い（版0）ときの削除は冪等に200（何も作らない）");
Check((await Del(ic, 3)).Code == 409 && (await Del(ic, 3)).Json().GetProperty("currentVersion").GetInt64() == 0, "行が無いときに期待版0以外の削除は409");
Check((await Up(ic, red, 0)).Code == 200, "（前提）画像を保存");
var irisBefore = await Snapshot(iris.Id);
Check((await Del(ic, 0)).Code == 409 && irisBefore == await Snapshot(iris.Id), "版不一致の削除は409で画像はそのまま");
var deleted = await Del(ic, 1);
var tomb = (await Row(iris.Id))!.Value;
Check(deleted.Code == 200 && deleted.Json().GetProperty("imageVersion").GetInt64() == 2 && tomb.Data.Length == 0 && tomb.W == 0 && tomb.H == 0 && tomb.Ver == 2, "削除は空のデータ・寸法0にして版を+1（行は残して版を戻さない）");
Check((await ic.GetRaw($"/api/ui/profiles/{iris.Id}/image")).Code == 404 && (await ic.Get($"/api/ui/profiles/{iris.Id}")).Json().GetProperty("hasImage").GetBoolean() == false, "削除後は読取APIで画像が配信されず、画像有無もfalse");
Check((await EditorImageVersion(ic)) == 2, "削除後の編集用取得のimageVersionは2");
Check((await Del(ic, 1)).Code == 200 && (await Row(iris.Id))!.Value.Ver == 2, "削除の再送（期待版+1・既に空）は200で版は進まない");
Check((await Del(ic, 2)).Code == 200 && (await Row(iris.Id))!.Value.Ver == 2, "削除済みに対する現在版での削除は冪等に200（版は進まない）");
Check((await Up(ic, blue, 0)).Code == 409 && (await Row(iris.Id))!.Value.Data.Length == 0, "削除後に古い版（0）でのアップロードは409（版が0へ戻らない）");
Check((await Up(ic, blue, 2)).Code == 200 && (await Row(iris.Id))!.Value.Ver == 3, "削除後に現在版で再アップロードできる（版3）");

// ---- 文面と画像の版は独立 ---------------------------------------------------------------------------------------
var jun = await h.SeedUser("jun"); var (jc, _) = await h.Login(jun);
Check((await Up(jc, red, 0)).Code == 200 && (await Up(jc, blue, 1)).Code == 200, "（前提）画像を2回保存");
var tv = await TextVersion(jun.Id);
Check(tv == 1 && (await EditorImageVersion(jc)) == 2 && (await jc.Get(Editor)).Json().GetProperty("textVersion").GetInt64() == 1, "画像の保存は文面の版を変えない");
var textBody = new { operationId = "t-1", expectedVersion = 1, displayName = "文面だけ", reading = "", callName = "", icon = "", social = Array.Empty<object>(), answers = Array.Empty<object>() };
var textSave = await jc.Post(Text, textBody);
Check(textSave.Code == 200 && textSave.Json().GetProperty("version").GetInt64() == 2 && (await EditorImageVersion(jc)) == 2 && (await Row(jun.Id))!.Value.Ver == 2, "文面の保存は画像の版・画像を変えない");
var junImage = await Snapshot(jun.Id);
Check((await Del(jc, 2)).Code == 200 && await TextVersion(jun.Id) == 2 && (await jc.Get(Editor)).Json().GetProperty("textVersion").GetInt64() == 2, "画像の削除も文面の版を変えない");
Check((await Up(jc, red, 3)).Code == 200 && (await jc.Get(Editor)).Json().GetProperty("textVersion").GetInt64() == 2 && junImage != await Snapshot(jun.Id), "画像の版（3）と文面の版（2）が独立して進む");
Check((await jc.Post(Text, new { operationId = "t-2", expectedVersion = 2, displayName = "文面だけ2", reading = "", callName = "", icon = "", social = Array.Empty<object>(), answers = Array.Empty<object>() })).Code == 200, "画像の更新の後も文面は期待どおりの版で保存できる");

// ---- IDOR：他人の画像は触れない --------------------------------------------------------------------------------------
var bobBefore = await Snapshot(bob.Id);
var idorQuery = await a.SendRaw(HttpMethod.Post, Image + "?userId=" + bob.Id, tiny, "image/png", av, "op-idor");
Check(idorQuery.Code == 400 && bobBefore == await Snapshot(bob.Id), "クエリでuserIdを渡すと400");
var idorHeader = await a.SendRaw(HttpMethod.Post, Image, tiny, "image/png", av, "op-idor2", tweak: r => r.Headers.TryAddWithoutValidation("X-Sem-User-Id", bob.Id));
Check(bobBefore == await Snapshot(bob.Id), "ヘッダーでIDを渡しても他人の行は不変");
Check((await a.SendRaw(HttpMethod.Delete, $"{Image}/{bob.Id}", null, null, 0, "op-idor3")).Code is 404 or 405, "パスにIDを含む経路は存在しない");
Check((await a.SendRaw(HttpMethod.Delete, Image + "?userId=" + bob.Id, null, null, 0, "op-idor4")).Code == 400 && bobBefore == await Snapshot(bob.Id), "削除でもクエリのIDは400");
var own = await Up(b, Imaging.Solid(16, 16, 9, 99, 199), 0);
var aliceNow = await Snapshot(alice.Id);
Check(own.Code == 200 && (await Row(bob.Id))!.Value.Ver == 1 && aliceNow == await Snapshot(alice.Id), "保存は本人の行だけに作用し、他人（alice）の行は不変");
Check((await Del(b, 1)).Code == 200 && aliceNow == await Snapshot(alice.Id), "削除も本人の行だけ（aliceは不変）");

// ---- ロールバック（トリガー注入） ----------------------------------------------------------------------------------------
var kim = await h.SeedUser("kim"); var (kc, _) = await h.Login(kim);
Check((await Up(kc, red, 0)).Code == 200, "（前提）元の画像を保存");
var kimBefore = await Snapshot(kim.Id);
await h.Db(d => d.Database.ExecuteSqlRawAsync("CREATE TRIGGER fail_image_update BEFORE UPDATE ON ProfileImages BEGIN SELECT RAISE(ABORT,'synthetic-failure'); END;"));
var failedUpdate = await Up(kc, blue, 1);
Check(failedUpdate.Code == 500 && kimBefore == await Snapshot(kim.Id) && !failedUpdate.Text.Contains("synthetic-failure"), "更新の途中失敗で元の画像・寸法・版が残る（500・固定文）");
var failedDelete = await Del(kc, 1);
Check(failedDelete.Code == 500 && kimBefore == await Snapshot(kim.Id), "削除の途中失敗でも元の画像が残る");
await h.Db(d => d.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_image_update;"));
await h.Db(d => d.Database.ExecuteSqlRawAsync("CREATE TRIGGER fail_image_insert BEFORE INSERT ON ProfileImages BEGIN SELECT RAISE(ABORT,'synthetic-failure'); END;"));
var lee = await h.SeedUser("lee"); var (lc, _) = await h.Login(lee);
Check((await Up(lc, red, 0)).Code == 500 && await Row(lee.Id) is null, "新規作成の失敗では行が作られない");
await h.Db(d => d.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_image_insert;"));
Check((await Up(lc, red, 0)).Code == 200 && (await Up(kc, blue, 1)).Code == 200, "失敗後も同じ期待版で保存できる");

// ---- 境界：CSRF・Origin・クエリ・Content-Length・Content-Type・ヘッダー ---------------------------------------------------------
var cv = (await Row(alice.Id))!.Value.Ver; var cs = await Snapshot(alice.Id);
Check((await a.SendRaw(HttpMethod.Post, Image, tiny, version: cv, csrfHeader: false)).Code == 400, "CSRFヘッダー無しは400");
Check((await a.SendRaw(HttpMethod.Post, Image, tiny, version: cv, csrfOverride: "bad-token")).Code == 400, "不正なCSRFトークンは400");
Check((await a.SendRaw(HttpMethod.Post, Image, tiny, version: cv, origin: "https://evil.invalid")).Code == 403, "別Originは403");
Check((await a.SendRaw(HttpMethod.Post, Image, tiny, version: cv, sendOrigin: false)).Code == 403, "Origin無しは403");
Check((await a.SendRaw(HttpMethod.Delete, Image, null, null, cv, "o", csrfHeader: false)).Code == 400 && (await a.SendRaw(HttpMethod.Delete, Image, null, null, cv, "o", sendOrigin: false)).Code == 403, "削除でもCSRF・Originを検査する");
Check((await a.SendRaw(HttpMethod.Post, Image + "?x=1", tiny, version: cv)).Code == 400, "クエリ文字列は400");
Check((await a.SendRaw(HttpMethod.Post, Image, tiny, version: cv, chunked: true)).Code == 411, "Content-Length無し（chunked）は411");
Check((await a.SendRaw(HttpMethod.Post, Image, [], version: cv)).Code == 400, "空の本文は400");
foreach (var ct in new[] { "text/plain", "application/json", "multipart/form-data; boundary=x", "application/x-www-form-urlencoded", "image/*", "video/mp4", "application/octet-stream; charset=utf-8" })
    Check((await a.SendRaw(HttpMethod.Post, Image, tiny, ct, cv)).Code == 415, "Content-Type「" + ct + "」は415");
Check((await a.SendRaw(HttpMethod.Post, Image, tiny, null, cv)).Code == 415, "Content-Type無しは415");
Check((await a.SendRaw(HttpMethod.Post, Image, tiny, version: cv, tweak: r => r.Content!.Headers.ContentEncoding.Add("gzip"))).Code == 415, "圧縮された本文は415");
Check((await a.SendRaw(HttpMethod.Get, Image, null, null, null, null, sendOrigin: false, csrfHeader: false)).Code == 405 && (await a.SendRaw(HttpMethod.Put, Image, tiny, version: cv)).Code == 405, "POST・DELETE以外は405");
Check((await a.SendRaw(HttpMethod.Delete, Image, tiny, "image/png", cv, "o")).Code == 400, "削除に本文を付けると400");
// 上限：入力10MiB
var over = new byte[10 * 1024 * 1024 + 1];
Check((await a.SendRaw(HttpMethod.Post, Image, over, version: cv)).Code == 413, "入力10MiB超は413");
var limitBody = Imaging.Pad(Imaging.PngSignature, 10 * 1024 * 1024);
Check((await a.SendRaw(HttpMethod.Post, Image, limitBody, version: cv)).Code == 400, "ちょうど10MiBは本文として受け付け、画像として不正なら400（413ではない）");
// ヘッダー
foreach (var (label, bad) in new (string, string)[] { ("負の版", "-1"), ("小数の版", "1.5"), ("文字の版", "abc"), ("空の版", ""), ("巨大な版", "99999999999999999999"), ("2^53超", "9007199254740993") })
{
    var r = await a.SendRaw(HttpMethod.Post, Image, tiny, version: null, operation: "o", tweak: q => q.Headers.TryAddWithoutValidation("X-Sem-Expected-Image-Version", bad));
    Check(r.Code == 400 && Code(r) == "expectedVersion", label + "は400（expectedVersion）");
}
Check((await a.SendRaw(HttpMethod.Post, Image, tiny, version: cv, tweak: q => q.Headers.TryAddWithoutValidation("X-Sem-Expected-Image-Version", "1"))).Code == 400, "版ヘッダーの重複は400");
foreach (var bad in new[] { "", "a b", "a/b", new string('a', 65), "a;b", "a\"b" })
    Check((await a.SendRaw(HttpMethod.Post, Image, tiny, version: cv, operation: null, tweak: q => q.Headers.TryAddWithoutValidation("X-Sem-Operation-Id", bad))).Code == 400, "不正なX-Sem-Operation-Id「" + bad + "」は400");
Check((await a.SendRaw(HttpMethod.Post, Image, tiny, version: cv, operation: null)).Code == 400, "X-Sem-Operation-Id無しは400");
Check(cs == await Snapshot(alice.Id), "境界で拒否した要求は何も変えない");
Check((await a.SendRaw(HttpMethod.Post, Image, tiny, version: cv, operation: new string('a', 64))).Code == 200, "operationId 64字は許容（形式検査のみ・保存しない）");
Check((await a.SendRaw(HttpMethod.Post, Image, Imaging.Solid(8, 8, 1, 1, 1), version: cv + 1, operation: "A.b:c-d_e", contentType: "image/png")).Code == 200, "operationIdの許容文字・Content-Type image/png");

// ---- 同時変換数の上限（429）・流量制限 ----------------------------------------------------------------------------------
await using (var busy = await Harness.StartAsync(o => o.MaxConcurrentConversions = 1))
{
    var (bc, _) = await busy.Login(await busy.SeedUser("busy"));
    var gate = busy.App.Services.GetRequiredService<ProfileImageGate>();
    Check(gate.TryEnter(), "（前提）変換の空きを全て使う");
    var rejected = await bc.Upload(tiny, 0, "image/png", "busy-1");
    Check(rejected.Code == 429 && await busy.Db(d => d.ProfileImages.CountAsync()) == 0, "同時変換数の上限を超えると429で何も保存しない");
    Check((await bc.Upload(Imaging.PngHeaderOnly(100000, 100000), 0, "image/png", "busy-2")).Code == 400, "変換へ進まない拒否（寸法）は、ゲートが埋まっていても400");
    gate.Exit();
    Check((await bc.Upload(tiny, 0, "image/png", "busy-3")).Code == 200, "空きが戻れば保存できる");
    // 実際の並列：重めの変換を同時に投げ、429と200だけが返り、保存は最大1件ずつ整合する
    var heavyBytes = Imaging.Solid(4000, 3000, 1, 2, 3);
    var (hc2, _) = await busy.Login(await busy.SeedUser("busy2"));
    await hc2.Csrf();
    var rs = await Task.WhenAll(Enumerable.Range(0, 4).Select(i => hc2.Upload(heavyBytes, 0, "image/png", "busy-p" + i)));
    Check(rs.All(r => r.Code is 200 or 429) && rs.Any(r => r.Code == 200) && await busy.Db(d => d.ProfileImages.CountAsync(x => x.RowVersion > 0)) == 2, "並列の重い変換は200か429だけ（上限1のとき）");
}
await using (var limited = await Harness.StartAsync(o => o.UserPermitLimit = 3))
{
    var (lc2, _) = await limited.Login(await limited.SeedUser("limit"));
    var codes = new List<int>();
    for (var i = 0; i < 5; i++) codes.Add((await lc2.Upload(tiny, 0, "image/png", "l" + i)).Code);
    Check(codes.Take(3).All(c => c == 200) && codes.Skip(3).All(c => c == 429), "ユーザー別の流量制限（4回目から429）：" + string.Join(",", codes));
    Check((await lc2.Delete(1, "ld")).Code == 429, "削除も同じユーザー別の制限に数える");
}
await using (var ipLimited = await Harness.StartAsync(o => o.IpPermitLimit = 2))
{
    var (ic2, _) = await ipLimited.Login(await ipLimited.SeedUser("iplimit"));
    var codes = new List<int>();
    for (var i = 0; i < 4; i++) codes.Add((await ic2.Upload(tiny, 0, "image/png", "i" + i)).Code);
    Check(codes.Take(2).All(c => c is 200 or 409) && codes.Skip(2).All(c => c == 429), "IP別の流量制限（3回目から429）：" + string.Join(",", codes));
}

// ---- ログ・応答に画像バイト・ファイル名を出さない／Auditsへ書かない ----------------------------------------------------------------
var mia = await h.SeedUser("mia"); var (mc, _) = await h.Login(mia);
var sentinelPng = Imaging.Png(32, 32, (x, y) => ((byte)(x * 8), (byte)(y * 8), (byte)50, (byte)255), false, ("tEXt", Encoding.ASCII.GetBytes("Comment\0" + Sentinel)));
var sentinelResp = await mc.SendRaw(HttpMethod.Post, Image, sentinelPng, "image/png", 0, "sentinel-op", tweak: r => r.Content!.Headers.TryAddWithoutValidation("Content-Disposition", $"attachment; filename=\"{Sentinel}.png\""));
Check(sentinelResp.Code == 200 && !sentinelResp.Text.Contains(Sentinel), "（前提）ファイル名つきの保存は成功し、応答にファイル名・メタデータを出さない");
var sentinelStored = (await Row(mia.Id))!.Value.Data;
Check(!Imaging.Contains(sentinelStored, Sentinel) && !Imaging.Contains(sentinelStored, ".png"), "保存した画像にもファイル名・メタデータが無い");
var badSentinel = Encoding.UTF8.GetBytes(Sentinel + " not an image");
var badResp = await mc.SendRaw(HttpMethod.Post, Image, badSentinel, "image/png", 1, "sentinel-op2", tweak: r => r.Content!.Headers.TryAddWithoutValidation("Content-Disposition", $"attachment; filename=\"{Sentinel}.png\""));
var bombResp = await mc.SendRaw(HttpMethod.Post, Image, Imaging.PngHeaderOnly(100000, 100000), "image/png", 1, "sentinel-op3");
var conflictResp = await mc.SendRaw(HttpMethod.Post, Image, sentinelPng, "image/png", 0, "sentinel-op4");
Check(badResp.Code == 415 && !badResp.Text.Contains(Sentinel) && !bombResp.Text.Contains("100000") && !conflictResp.Text.Contains(Sentinel), "拒否・競合の応答に入力内容・寸法・ファイル名を出さない");
Check(!h.Logs.Text.Contains(Sentinel) && !h.Logs.Text.Contains(Convert.ToBase64String(sentinelPng)[..40]) && !h.Logs.Text.Contains("100000"), "ログへ画像バイト・ファイル名・寸法を出さない");
Check(h.Logs.Lines.Where(l => l.Contains("synthetic-failure")).All(l => l.Contains("DbCommand") || l.Contains("Microsoft.Data.Sqlite") || l.Contains("SQLite")), "（参考）注入した失敗の本文が出るのはEF・SQLiteの標準ログだけで、製品コードのログ呼び出しは無い");
Check(await h.Db(d => d.Audits.CountAsync()) == 0, "監査（Audits）へは書かない");

Console.WriteLine($"プロフィール画像の保存・削除API {checks}検査: 成功（合成データ・一時SQLiteのみ）");
