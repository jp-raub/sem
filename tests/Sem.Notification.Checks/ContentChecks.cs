using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Web.Data;
using Sem.Web.Runtime;
using Sem.Web.Runtime.PushDelivery;
using static Checks;

/// <summary>
/// 既存の通知（任意通知・開催通知）の本文（T71 PR③b）。端末行へ実際に Data Protection で保護した購読の鍵を入れ、偽の送信器が受け取った <see cref="PushTarget.Content"/> を送信の中で調べる
/// （鍵が復号されて本人の端末の鍵になっている・平文は種類別の固定文でイベント名・Id・endpointを含まない・送信後に配列が消える・復号できない行は本文なしで送る）。合成データ・偽の送信器だけ。
/// </summary>
static class ContentChecks
{
    public static async Task RunAsync()
    {
        KindsAsync();
        await ManualAsync();
        await OpeningAsync();
        await UndecryptableAsync();
    }

    sealed record Seen(string Kind, string Title, string Body, string Json, byte[] Plaintext, byte[] P256dh, byte[] Auth, bool KeysMatch);

    // 端末行の鍵を、検査の受信者の鍵に差し替える（実際の保護。用途名は本番と同じ）。
    static async Task<(byte[] P256dh, byte[] Auth)> ProtectKeys(Env e, string deviceId)
    {
        using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var q = ecdh.ExportParameters(false).Q;
        var p256dh = new byte[65]; p256dh[0] = 4; q.X!.CopyTo(p256dh, 1); q.Y!.CopyTo(p256dh, 33);
        var auth = RandomNumberGenerator.GetBytes(16);
        var protector = e.Provider.GetRequiredService<IDataProtectionProvider>().CreateProtector(PushDeviceService.ProtectorPurpose);
        var pp = protector.Protect(Base64Url.EncodeToString(p256dh)); var pa = protector.Protect(Base64Url.EncodeToString(auth));
        await e.Db(async d => { var row = await d.PushDevices.SingleAsync(x => x.Id == deviceId); row.P256dh = pp; row.Auth = pa; await d.SaveChangesAsync(); });
        return (p256dh, auth);
    }

    static (List<Seen> Seen, List<byte[]> Arrays) Capture(Env e, byte[] p256dh, byte[] auth)
    {
        var seen = new List<Seen>(); var arrays = new List<byte[]>();
        e.Sender.Inspect = t =>
        {
            if (t.Content is not { } c) { seen.Add(new("", "", "", "", [], [], [], false)); return; }
            var json = System.Text.Encoding.UTF8.GetString(c.Plaintext);
            using var doc = JsonDocument.Parse(json); var r = doc.RootElement;
            seen.Add(new(r.GetProperty("kind").GetString()!, r.GetProperty("title").GetString()!, r.GetProperty("body").GetString()!, json, c.Plaintext, c.P256dh, c.Auth, c.P256dh.SequenceEqual(p256dh) && c.Auth.SequenceEqual(auth)));
            arrays.AddRange([c.Plaintext, c.P256dh, c.Auth]);
        };
        return (seen, arrays);
    }

    static void KindsAsync()
    {
        foreach (var kind in new[] { "manual", "rollback", "opening", "preparation", "start" })
        {
            var b = PushMessageContent.ForKind(kind);
            Check(b is { Length: > 0 and <= 1024 }, "固定文：" + kind + " は1〜1024バイト");
            using var doc = JsonDocument.Parse(b!);
            var r = doc.RootElement;
            Check(r.GetProperty("v").GetInt32() == 1 && r.GetProperty("kind").GetString() == kind && r.GetProperty("title").GetString() == "SEM" && r.GetProperty("body").GetString()!.Length is > 0 and <= 120, "固定文：" + kind + " は v=1・kind一致・title=SEM・本文120文字以内");
        }
        // 件名は運用者が決めたサービス名。40文字（コードポイント）を超える分は「…」
        string TitleOf(byte[] b) { using var doc = JsonDocument.Parse(b); return doc.RootElement.GetProperty("title").GetString()!; }
        Check(TitleOf(PushMessageContent.ForKind("manual", "合成サービス")!) == "合成サービス" && TitleOf(PushMessageContent.ForKind("admin:x", "合成サービス")!) == "合成サービス" && TitleOf(PushMessageContent.Test("合成サービス")) == "合成サービス", "件名はサービス名");
        Check(TitleOf(PushMessageContent.ForKind("manual", new string('あ', 40))!) == new string('あ', 40) && TitleOf(PushMessageContent.ForKind("manual", new string('あ', 60))!) == new string('あ', 39) + "…", "件名は40文字まで。長いサービス名は末尾を「…」にする");
        Check(PushMessageContent.ForKind("x") is null && PushMessageContent.ForKind(null) is null && PushMessageContent.ForKind("test") is null, "未知の種類（test を含む）は本文なし");
    }

    static async Task ManualAsync()
    {
        await using var e = await Env.StartAsync();
        var a = await e.SeedAttendee("a");
        var (p, au) = await ProtectKeys(e, a.DeviceId);
        var (seen, arrays) = Capture(e, p, au);
        await e.Send("合成の通知", body: "合成の本文SECRET");
        await e.NewWorker().RunOnceAsync(CancellationToken.None);
        var s = seen.Single();
        Check(s.Kind == "manual" && s.KeysMatch && s.Title == "SEM", "任意通知：本文あり・kind=manual・購読の鍵は本人の端末の鍵（保護した値を復号したもの）");
        Check(!s.Json.Contains("合成の通知") && !s.Json.Contains("SECRET") && !s.Json.Contains(a.Endpoint) && !s.Json.Contains(a.User.Id) && !s.Json.Contains(a.DeviceId) && !s.Json.Contains("http"), "任意通知：本文に件名・本文・endpoint・利用者Id・端末Id・URLが入らない");
        Check((await e.OnlyDelivery()).State == "Accepted" && arrays.Count == 3 && arrays.All(x => x.All(b => b == 0)), "送信後に平文・鍵の配列が消去され、配信は通常どおり Accepted");
        Check(await e.Db(d => d.PushDevices.CountAsync(x => x.Id == a.DeviceId)) == 1, "端末行は残る");
    }

    static async Task OpeningAsync()
    {
        var (e, a, _) = await SchedulerChecks.PendingOne("evc"); await using var _e = e;
        var (p, au) = await ProtectKeys(e, a.DeviceId);
        var (seen, arrays) = Capture(e, p, au);
        SchedulerChecks.At(e, "07:01:01"); await SchedulerChecks.Run(e);
        var s = seen.Single();
        Check(s.Kind == "opening" && s.KeysMatch, "開催通知：本文あり・kind=opening・鍵は本人の端末の鍵");
        Check(!s.Json.Contains("evc") && !s.Json.Contains(a.Endpoint) && !s.Json.Contains(a.User.Id) && !s.Json.Contains("http"), "開催通知：本文にイベントId・endpoint・利用者Id・URLが入らない");
        Check((await SchedulerChecks.Deliveries(e)).Single().Status == "Accepted" && arrays.All(x => x.All(b => b == 0)), "開催通知：送信後に配列が消去され Accepted");
    }

    static async Task UndecryptableAsync()
    {
        await using var e = await Env.StartAsync();
        var a = await e.SeedAttendee("a"); // 端末行の鍵は "x"／"y"（保護されていない値）＝復号できない
        var (seen, _) = Capture(e, [], []);
        await e.Send();
        await e.NewWorker().RunOnceAsync(CancellationToken.None);
        Check(seen.Count == 1 && seen[0].Kind == "" && e.Sender.Count == 1, "復号できない鍵の端末行：本文なしで送る（通知を落とさない）");
        Check((await e.OnlyDelivery()).State == "Accepted" && await e.Db(d => d.PushDevices.CountAsync(x => x.Id == a.DeviceId)) == 1, "復号できなくても配信は Accepted・端末行は消さない");
    }
}
