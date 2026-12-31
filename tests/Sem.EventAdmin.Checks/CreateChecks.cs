#pragma warning disable EF1002 // 表名は固定の検査用（利用者入力を含まない）
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static Checks;

/// <summary>全体管理者のイベント作成API（POST /api/ui/events、GET /api/ui/event-creation/editor）の検査。</summary>
static class CreateChecks
{
    const string Create = "/api/ui/events", Editor = "/api/ui/event-creation/editor";
    const string Sentinel = "SENTINEL-EVENT-CREATE-7d2a";

    static string Code(Resp r) => r.Json().TryGetProperty("code", out var c) ? c.GetString()! : "";

    // 全表の行数（作成が意図した表だけを増やすこと、失敗で何も増えないことの確認に使う）。
    static async Task<Dictionary<string, long>> Counts(Harness h) => await h.Db(async d =>
    {
        var names = await d.Database.SqlQueryRaw<string>("SELECT name AS Value FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name <> '__EFMigrationsHistory' ORDER BY name").ToListAsync();
        var result = new Dictionary<string, long>();
        foreach (var n in names) result[n] = await d.Database.SqlQueryRaw<long>($"SELECT COUNT(*) AS Value FROM \"{n}\"").SingleAsync();
        return result;
    });
    static string Diff(Dictionary<string, long> a, Dictionary<string, long> b) =>
        string.Join(",", a.Keys.Where(k => k is not ("AspNetUsers" or "RevokedAuthSessions" or "EventNotificationSettings") && a[k] != b[k]).OrderBy(k => k).Select(k => $"{k}:{b[k] - a[k]:+0;-0}"));

    static async Task<long> PresetVersion(Harness h) => await h.Db(d => d.PartPresetStates.AsNoTracking().Select(x => x.RowVersion).SingleAsync());

    static Dictionary<string, object?> Body(long version, Action<Dictionary<string, object?>>? change = null)
    {
        var body = new Dictionary<string, object?>
        {
            ["operationId"] = Guid.NewGuid().ToString(), ["title"] = "合成イベント", ["scheduledDate"] = "2026-12-20T19:00:00+09:00", ["opensAt"] = "2026-12-20T18:30:00+09:00",
            ["location"] = "合成スタジオ", ["presetVersion"] = version, ["presetIds"] = new[] { "preset-vo", "preset-gt" },
            ["addedParts"] = new[] { new Dictionary<string, string> { ["name"] = "Sax", ["category"] = "Play" } }
        };
        change?.Invoke(body);
        return body;
    }

    public static async Task RunAsync(Harness h)
    {
        var v0 = await PresetVersion(h);
        var admin = await h.SeedUser("admin", admin: true);
        var general = await h.SeedUser("general");
        var manager = await h.SeedUser("manager");
        var anon = h.NewClient();

        // ---- 認証：未認証・限定Cookie・失効・停止・権限 ------------------------------------------------------
        var before = await Counts(h);
        Check((await anon.Get(Editor)).Code == 401, "未認証の編集用読取は401");
        Check((await anon.Post(Create, Body(v0))).Code == 401, "未認証の作成は401");
        foreach (var kind in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            Check((await limited.Get($"/test/limited-cookie/{kind}/{admin.Id}")).Code == 200, "限定Cookie準備 " + kind);
            limited.ResetCsrf();
            Check((await limited.Post(Create, Body(v0))).Code == 403, "限定Cookie(" + kind + ")の作成は403（全体管理者のIDでも）");
            Check((await limited.Get(Editor)).Code == 403, "限定Cookie(" + kind + ")の編集用読取は403");
        }
        var revokedSeed = await h.SeedUser("revoked", admin: true);
        var (revoked, revokedSession) = await h.Login(revokedSeed);
        Check((await revoked.Get(Editor)).Code == 200, "（前提）通常セッションの全体管理者は編集用読取できる");
        await h.Db(async d => { d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = Sem.Authentication.AuthenticationSession.Hash(revokedSession), UserId = revokedSeed.Id, RevokedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
        Check((await revoked.Post(Create, Body(v0))).Code == 401 && (await revoked.Get(Editor)).Code == 401, "失効後の作成・編集用読取は401");
        var stamped = await h.SeedUser("stamp", admin: true); var (stampedClient, _) = await h.Login(stamped);
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == stamped.Id); u.SecurityStamp = "changed"; await d.SaveChangesAsync(); });
        Check((await stampedClient.Post(Create, Body(v0))).Code == 401, "SecurityStamp変更後は401");
        var disabled = await h.SeedUser("disabled", admin: true); var (disabledClient, _) = await h.Login(disabled);
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == disabled.Id); u.Enabled = false; await d.SaveChangesAsync(); });
        Check((await disabledClient.Post(Create, Body(v0))).Code == 401 && (await disabledClient.Get(Editor)).Code == 401, "停止中の全体管理者は401");
        var demoted = await h.SeedUser("demoted", admin: true); var (demotedClient, _) = await h.Login(demoted);
        Check((await demotedClient.Get(Editor)).Code == 200, "（前提）全体管理者");
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == demoted.Id); u.IsAdmin = false; await d.SaveChangesAsync(); });
        Check((await demotedClient.Post(Create, Body(v0))).Code == 403 && (await demotedClient.Get(Editor)).Code == 403, "権限が外れた後は（古いclaimがあっても）403＝毎回DBで確認する");
        var (g, _) = await h.Login(general);
        Check((await g.Post(Create, Body(v0))).Code == 403 && (await g.Get(Editor)).Code == 403, "一般利用者は403");
        Check((await g.Post(Create, Body(v0, b => b["title"] = ""))).Code == 403, "一般利用者へ入力検査の結果（400）を返さず403");
        Check(Diff(before, await Counts(h)) == "", "拒否された要求では何も書かない");

        // ---- 編集用読取 ----------------------------------------------------------------------------------
        var (a, _) = await h.Login(admin);
        var ed = await a.Get(Editor);
        Check(ed.Code == 200 && ed.Json().EnumerateObject().Select(p => p.Name).Order().SequenceEqual(["presets", "version"]), "編集用読取は版とプリセットだけ");
        Check(ed.Json().GetProperty("version").GetInt64() == v0, "版はプリセットの版");
        var presets = ed.Json().GetProperty("presets").EnumerateArray().ToArray();
        Check(presets.Select(p => p.GetProperty("name").GetString()).SequenceEqual(["Vo", "Cho", "Gt", "Ba", "Dr", "Key"]) && presets.All(p => p.EnumerateObject().Select(x => x.Name).Order().SequenceEqual(["category", "id", "name"])), "有効なプリセットを表示順で返す");
        Check((await a.Http.GetAsync(Editor)).Headers.CacheControl?.NoStore == true, "編集用読取はno-store");
        Check((await a.Get(Editor + "?x=1")).Code == 400 && (await a.Post(Editor, new { })).Code == 405, "編集用読取はクエリ拒否・POST拒否");
        Check((await a.Send(HttpMethod.Get, Editor, "{}", sendOrigin: false, csrfHeader: false)).Code == 400, "編集用読取は本文を拒否");

        // ---- 正常系 --------------------------------------------------------------------------------------
        var c0 = await Counts(h);
        var op = Guid.NewGuid().ToString();
        var created = await a.Post(Create, Body(v0, b => { b["operationId"] = op; b["title"] = "  春のセッション  "; b["presetIds"] = new[] { "preset-gt", "preset-vo" }; }));
        Check(created.Code == 200 && created.Json().EnumerateObject().Select(p => p.Name).SequenceEqual(["id"]), "作成は200で{id}だけを返す");
        var id = created.Json().GetProperty("id").GetString()!;
        Check(Guid.TryParse(id, out _), "イベントIDはサーバーが生成したGUID");
        Check(Diff(c0, await Counts(h)) == "Audits:+1,EventPartDefinitions:+3,EventPhaseNotices:+1,Phases:+2,SessionEvents:+1", "増えた表は SessionEvents／Phases／EventPartDefinitions／EventPhaseNotices／Audits だけ");
        // 通知の既定のコピー（T65）：作成時点で有効・メール確認済みの全員へ、そのイベントの「あなたへの通知」の行を同じ保存で足す（無効・メール未確認の人には作らない）。他のイベントの行は増やさない。
        var copiedTo = await h.Db(d => d.Set<EventNotificationSetting>().AsNoTracking().Where(x => x.EventId == id).Select(x => x.UserId).ToListAsync());
        var eligible = await h.Db(d => d.Users.AsNoTracking().Where(u => u.Enabled && u.EmailConfirmed).Select(u => u.Id).ToListAsync());
        Check(copiedTo.Count > 0 && copiedTo.Order().SequenceEqual(eligible.Order()) && await h.Db(d => d.Set<EventNotificationSetting>().CountAsync()) == copiedTo.Count, "作成時に、有効・メール確認済みの全員分の行を作る（他のイベント・他の人の行は増えない）");
        Check(await h.Db(d => d.Set<EventNotificationSetting>().AsNoTracking().Where(x => x.EventId == id).AllAsync(x => x.Version == 1 && x.CopiedFromDefaultAt == x.ChangedAt && x.PushOpening && x.PushPreparation && !x.PushPartStart && !x.MailOpening && !x.MailPreparation && !x.MailPartStart)), "既定の行がない人には組込みの既定（Push＝開催・曲準備ON／メール＝すべてOFF）、Version 1・コピー時刻＝変更時刻");
        await h.Db(async d =>
        {
            var e = await d.SessionEvents.AsNoTracking().Include(x => x.Phases).SingleAsync(x => x.Id == id);
            Check(e.Title == "春のセッション" && e.Location == "合成スタジオ", "題名はtrimして保存");
            Check(e.ScheduledDate == "2026-12-20T10:00:00.000Z" && e.OpensAt == "2026-12-20T09:30:00.000Z", "日時は固定幅のUTCで保存");
            Check(e.PhaseKind == "Hidden" && !e.ManualPhaseOverride && e.ImportHistoryKnown && !e.HasEverRegistrationPhase && e.RowVersion == 1 && e.CreatedAt == "2026-10-26T00:00:00.000Z", "初期状態（非表示キャッシュ・自動判定・取込履歴既知・版1・作成時刻）");
            Check(e.Phases.Count == 2 && e.Phases.Single(p => p.Kind == "Hidden") is { IsActive: true, Name: "非表示", MaxPicks: 0, ActivateAt: null, DeactivateAt: null, DeletedAt: null } &&
                  e.Phases.Single(p => p.Kind == "View") is { IsActive: false, Name: "閲覧", MaxPicks: 0, DeletedAt: null }, "Phases は非表示（有効）と閲覧だけ");
            var defs = await d.EventPartDefinitions.AsNoTracking().Where(x => x.EventId == id).OrderBy(x => x.SortOrder).ToListAsync();
            Check(defs.Select(x => (x.Name, x.NormalizedName, x.Category, x.SourcePresetId, x.SortOrder)).SequenceEqual([("Vo", "VO", "Sing", "preset-vo", 0), ("Gt", "GT", "Play", "preset-gt", 1), ("Sax", "SAX", "Play", null, 2)]) && defs.All(x => x.DeletedAt is null), "パート定義はプリセットのコピー（表示順）＋追加パート");
            var audit = await d.Audits.AsNoTracking().SingleAsync();
            Check(audit.Action == "EventCreated" && audit.ActorId == admin.Id && audit.EntityId == id && audit.At == h.Clock.Now.ToUnixTimeSeconds(), "監査は作成者・作成の事実・イベントID・時刻");
            Check(audit.BeforeState is null && AuditState.Parse(audit.AfterState)?.Any(k => k.Key == "イベント名") == true, "イベント作成の監査に操作後の状態データが残る（操作前は無し）");
            Check(audit.Id.StartsWith("evc:") && audit.Id.Length == 4 + 32 + 1 + 32 && !audit.Id.Contains(op) && !audit.Id.Contains("春"), "監査IDは冪等キー（operationId・題名をそのまま含まない・69字）");
            Check(!string.Join("|", audit.Id, audit.ActorId, audit.Action, audit.EntityId).Contains("春のセッション") && !string.Join("|", audit.Id, audit.ActorId, audit.Action, audit.EntityId).Contains("合成スタジオ"), "監査へ題名・場所を書かない");
            Check(await d.EventAdmins.CountAsync() == 0 && await d.EventThemePreferences.CountAsync() == 0 && await d.EventHeaderImages.CountAsync() == 0, "担当管理者・テーマ行・ヘッダー画像は作らない");
        });

        // 既存の読取API（一覧・詳細・概要）へ現れる。開催前は非公開（全体管理者だけが見える）。
        var list = (await a.Get(Create)).Json().GetProperty("events").EnumerateArray().ToArray();
        var item = list.Single(x => x.GetProperty("id").GetString() == id);
        Check(item.GetProperty("title").GetString() == "春のセッション" && item.GetProperty("location").GetString() == "合成スタジオ" && item.GetProperty("phaseKind").GetString() == "Hidden" &&
              item.GetProperty("phaseName").GetString() == "非公開" && item.GetProperty("scheduledDate").GetString()!.StartsWith("2026-12-20T10:00:00"), "全体管理者の一覧へ非公開で現れる");
        Check(item.GetProperty("totalSlots").GetInt32() == 0 && item.GetProperty("freeSlots").GetInt32() == 0 && item.GetProperty("ownSlots").GetInt32() == 0, "枠は0");
        var detail = await a.Get(Create + "/" + id);
        Check(detail.Code == 200 && detail.Json().GetProperty("id").GetString() == id && detail.Json().GetProperty("title").GetString() == "春のセッション", "詳細読取APIへ現れる");
        var overview = await a.Get(Create + "/" + id + "/overview/editor");
        Check(overview.Code == 200 && overview.Json().GetProperty("eventId").GetString() == id && overview.Json().GetProperty("opensAt").GetString()!.StartsWith("2026-12-20T09:30:00"), "概要の編集用読取へ現れる（開場日時つき）");
        Check(!(await g.Get(Create)).Json().GetProperty("events").EnumerateArray().Any(x => x.GetProperty("id").GetString() == id) && (await g.Get(Create + "/" + id)).Code == 404, "一般利用者には開催前は見えない");
        var (mgr, _) = await h.Login(manager);
        await h.Db(async d => { d.EventAdmins.Add(new EventAdmin { EventId = id, UserId = manager.Id, GrantedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
        Check((await mgr.Get(Create)).Json().GetProperty("events").EnumerateArray().Any(x => x.GetProperty("id").GetString() == id), "（前提）担当者には見える");
        Check((await mgr.Post(Create, Body(v0))).Code == 403 && (await mgr.Get(Editor)).Code == 403, "イベント管理者（担当）も作成は403");
        await h.Db(async d => { d.EventAdmins.RemoveRange(d.EventAdmins); await d.SaveChangesAsync(); });

        // 過去の開始日時での作成は許可（自動判定で閲覧になる）。開場日時なし・同時刻・パート0件も可。
        var past = await a.Post(Create, Body(v0, b => { b["scheduledDate"] = "2026-10-01T10:00:00Z"; b["opensAt"] = "2026-10-01T10:00:00Z"; b["presetIds"] = Array.Empty<string>(); b["addedParts"] = Array.Empty<object>(); }));
        Check(past.Code == 200, "過去の開始日時・開場＝開始・パート0件でも作成できる");
        var pastId = past.Json().GetProperty("id").GetString()!;
        var pastItem = (await g.Get(Create)).Json().GetProperty("events").EnumerateArray().SingleOrDefault(x => x.GetProperty("id").GetString() == pastId);
        Check(pastItem.ValueKind == JsonValueKind.Object && pastItem.GetProperty("phaseKind").GetString() == "View", "過去日時は自動判定で閲覧となり一般利用者にも見える（docsに記録した挙動）");
        Check((await a.Post(Create, Body(v0, b => b["opensAt"] = null))).Code == 200, "開場日時なし（null）で作成できる");
        var dupOne = await a.Post(Create, Body(v0, b => b["title"] = "同名"));
        var dupTwo = await a.Post(Create, Body(v0, b => b["title"] = "同名"));
        Check(dupOne.Code == 200 && dupTwo.Code == 200 && dupOne.Json().GetProperty("id").GetString() != dupTwo.Json().GetProperty("id").GetString(), "題名・場所の重複は許し、別IDで作る");
        Check((await a.Post(Create, Body(v0, b => { b["presetIds"] = new[] { "preset-gt" }; b["addedParts"] = new[] { new Dictionary<string, string> { ["name"] = "vo", ["category"] = "Sing" } }; }))).Code == 200, "選ばなかったプリセットと同名のパートは追加できる");
        var fifty = Enumerable.Range(1, 50).Select(i => new Dictionary<string, string> { ["name"] = "P" + i, ["category"] = i % 2 == 0 ? "Sing" : "Play" }).ToArray();
        var big = await a.Post(Create, Body(v0, b => { b["presetIds"] = Array.Empty<string>(); b["addedParts"] = fifty; }));
        Check(big.Code == 200 && await h.Db(d => d.EventPartDefinitions.CountAsync(x => x.EventId == big.Json().GetProperty("id").GetString())) == 50, "パート50件までは作成できる");

        // ---- 入力検査（400・項目別コード・入力値を返さない・何も書かない） ----------------------------------------------
        var cv = await Counts(h);
        async Task Bad(string code, string label, Action<Dictionary<string, object?>> change)
        {
            var r = await a.Post(Create, Body(v0, change));
            Check(r.Code == 400 && Code(r) == code && !r.Body.Contains(Sentinel), $"{label}は400（{code}）[{r.Code} {r.Body}]");
        }
        foreach (var (label, value) in new (string, object?)[] { ("空の題名", ""), ("空白だけの題名", "   "), ("201字の題名", new string('あ', 201)), ("改行を含む題名", "a\nb"), ("制御文字の題名", "a\u0000b"), ("数値の題名", 5), ("nullの題名", null) })
            await Bad("title", label, b => b["title"] = value);
        foreach (var (label, value) in new (string, object?)[] { ("201字の場所", new string('x', 201)), ("改行の場所", "a\r\nb"), ("配列の場所", new[] { "x" }) })
            await Bad("location", label, b => b["location"] = value);
        var lone = await a.Send(HttpMethod.Post, Create, JsonSerializer.Serialize(Body(v0, b => b["title"] = "LONESURROGATE")).Replace("LONESURROGATE", "a\\ud800b"));
        Check(lone.Code == 400 && !lone.Body.Contains("ud800"), "孤立サロゲートの題名は400");
        var emptyPlace = await a.Post(Create, Body(v0, b => b["location"] = "   "));
        var emptyPlaceId = emptyPlace.Code == 200 ? emptyPlace.Json().GetProperty("id").GetString() : "";
        Check(emptyPlace.Code == 200 && await h.Db(d => d.SessionEvents.AsNoTracking().Where(e => e.Id == emptyPlaceId).Select(e => e.Location).SingleAsync()) == "", "場所は空でも作成できる（採用mockの作成モーダルに場所の入力欄が無い。trim後の空文字を保存）");
        Check((await a.Post(Create, Body(v0, b => { b["title"] = new string('あ', 200); b["location"] = " " + new string('x', 200) + " "; }))).Code == 200, "題名・場所は200字（trim後）まで作成できる");
        foreach (var (label, value) in new (string, object?)[] { ("offset無しの日時", "2026-12-20T19:00:00"), ("日付だけ", "2026-12-20"), ("1999年", "1999-12-31T23:59:59Z"), ("2101年", "2101-01-01T00:00:00Z"), ("存在しない月", "2026-13-01T00:00:00Z"), ("存在しない日", "2026-02-30T00:00:00Z"), ("文字列でない", 20261220), ("null", null), ("空", ""), ("スペース区切り", "2026-12-20 19:00:00+09:00"), ("範囲外offset", "2026-12-20T19:00:00+99:00"), ("UTCで2000年より前", "2000-01-01T00:00:00+09:00") })
            await Bad("scheduledDate", label, b => b["scheduledDate"] = value);
        Check((await a.Post(Create, Body(v0, b => { b["scheduledDate"] = "2000-01-01T00:00:00Z"; b["opensAt"] = null; }))).Code == 200 && (await a.Post(Create, Body(v0, b => { b["scheduledDate"] = "2100-12-31T23:59:59Z"; b["opensAt"] = null; }))).Code == 200, "2000年1月1日0時（UTC）と2100年12月31日までは作成できる");
        foreach (var (label, value) in new (string, object?)[] { ("開始より後", "2026-12-20T10:00:01Z"), ("offset無し", "2026-12-20T09:00:00"), ("空文字", ""), ("数値", 1) })
            await Bad("opensAt", label, b => { b["scheduledDate"] = "2026-12-20T10:00:00Z"; b["opensAt"] = value; });
        foreach (var (label, value) in new (string, object?)[] { ("形式違い", "abc"), ("空", ""), ("ゼロGUID", Guid.Empty.ToString()), ("波括弧付き", "{" + Guid.NewGuid() + "}"), ("ハイフン無し", Guid.NewGuid().ToString("N")), ("数値", 7), ("null", null) })
            await Bad("operationId", "operationId " + label, b => b["operationId"] = value);
        foreach (var (label, value) in new (string, object?)[] { ("負", -1), ("小数", 1.5), ("文字列", "0"), ("null", null), ("巨大", long.MaxValue) })
            await Bad("presetVersion", "presetVersion " + label, b => b["presetVersion"] = value);
        await Bad("presetIds", "不明なプリセット", b => b["presetIds"] = new[] { "preset-zzz" });
        await Bad("presetIds", "プリセットの重複指定", b => b["presetIds"] = new[] { "preset-vo", "preset-vo" });
        await Bad("presetIds", "配列でないプリセット", b => b["presetIds"] = "preset-vo");
        await Bad("presetIds", "数値のプリセットID", b => b["presetIds"] = new object[] { 1 });
        await Bad("presetIds", "51件のプリセット", b => b["presetIds"] = Enumerable.Range(0, 51).Select(i => "preset-" + i).ToArray());
        await Bad("addedParts", "プリセットと同名（大文字小文字違い）の追加", b => b["addedParts"] = new[] { new Dictionary<string, string> { ["name"] = "vO", ["category"] = "Sing" } });
        await Bad("addedParts", "追加パート同士の重複（正規化後）", b => b["addedParts"] = new[] { new Dictionary<string, string> { ["name"] = "Sax", ["category"] = "Play" }, new Dictionary<string, string> { ["name"] = "SAX", ["category"] = "Sing" } });
        await Bad("addedParts", "分類がSing／Playでない", b => b["addedParts"] = new[] { new Dictionary<string, string> { ["name"] = "Sax", ["category"] = "Vocal" } });
        await Bad("addedParts", "小文字の分類", b => b["addedParts"] = new[] { new Dictionary<string, string> { ["name"] = "Sax", ["category"] = "play" } });
        await Bad("addedParts", "空のパート名", b => b["addedParts"] = new[] { new Dictionary<string, string> { ["name"] = "  ", ["category"] = "Play" } });
        await Bad("addedParts", "41字のパート名", b => b["addedParts"] = new[] { new Dictionary<string, string> { ["name"] = new string('a', 41), ["category"] = "Play" } });
        foreach (var ch in new[] { "<", ">", "&", "\"", "'", "|", "\n" })
            await Bad("addedParts", "パート名の禁止文字 " + (ch == "\n" ? "改行" : ch), b => b["addedParts"] = new[] { new Dictionary<string, string> { ["name"] = "a" + ch + "b", ["category"] = "Play" } });
        await Bad("addedParts", "追加パートの余分な項目", b => b["addedParts"] = new[] { new Dictionary<string, object> { ["name"] = "Sax", ["category"] = "Play", ["id"] = "x" } });
        await Bad("addedParts", "追加パートの項目欠落", b => b["addedParts"] = new[] { new Dictionary<string, object> { ["name"] = "Sax" } });
        await Bad("addedParts", "追加パートが配列でない", b => b["addedParts"] = "Sax");
        await Bad("addedParts", "プリセット＋追加の合計が51件", b => { b["presetIds"] = new[] { "preset-vo" }; b["addedParts"] = fifty; });
        await Bad("addedParts", "追加パート51件", b => { b["presetIds"] = Array.Empty<string>(); b["addedParts"] = fifty.Append(new Dictionary<string, string> { ["name"] = "P51", ["category"] = "Play" }).ToArray(); });
        await Bad("body", "余分な項目 id", b => b["id"] = Guid.NewGuid().ToString());
        await Bad("body", "余分な項目 eventId", b => b["eventId"] = Guid.NewGuid().ToString());
        await Bad("body", "余分な項目 admins", b => b["admins"] = new[] { admin.Id });
        foreach (var key in new[] { "operationId", "title", "scheduledDate", "opensAt", "location", "presetVersion", "presetIds", "addedParts" })
            await Bad("body", "欠落した項目 " + key, b => b.Remove(key));
        var dupBody = JsonSerializer.Serialize(Body(v0)).Replace("\"location\"", "\"title\":\"dup\",\"location\"");
        Check((await a.Send(HttpMethod.Post, Create, dupBody)).Code == 400, "重複した項目は400");
        Check((await a.Send(HttpMethod.Post, Create, "[]")).Code == 400 && (await a.Send(HttpMethod.Post, Create, "{")).Code == 400, "配列ルート・不正JSONは400");

        // ---- 全拒否の後に何も増えていないこと（拒否だけの区間を作って確認） --------------------------------------------
        var rejectedBefore = await Counts(h);
        foreach (var bad in new Action<Dictionary<string, object?>>[] { b => b["title"] = "", b => b["presetIds"] = new[] { "preset-zzz" }, b => b["addedParts"] = new[] { new Dictionary<string, string> { ["name"] = "a|b", ["category"] = "Play" } }, b => b["scheduledDate"] = "1999-01-01T00:00:00Z" })
            Check((await a.Post(Create, Body(v0, bad))).Code == 400, "（前提）拒否される入力");
        Check(Diff(rejectedBefore, await Counts(h)) == "", "拒否された入力では全表が不変");

        // ---- プリセットの版・削除済みプリセット ----------------------------------------------------------------------
        await h.Db(async d => { var s = await d.PartPresetStates.SingleAsync(); s.RowVersion = 5; await d.SaveChangesAsync(); });
        var stale = await a.Post(Create, Body(v0));
        Check(stale.Code == 409 && Code(stale) == "presetVersion" && !stale.Body.Contains("合成イベント"), "presetVersion不一致は409（code=presetVersion・入力値は返さない）");
        Check((await a.Get(Editor)).Json().GetProperty("version").GetInt64() == 5, "編集用読取は新しい版");
        Check((await a.Post(Create, Body(5))).Code == 200, "新しい版なら作成できる");
        Check((await a.Post(Create, Body(6))).Code == 409, "先の版も409");
        await h.Db(d => d.Database.ExecuteSqlRawAsync("UPDATE PartPresets SET DeletedAt='2026-10-26T00:00:00Z' WHERE Id='preset-gt'"));
        var gone = await a.Post(Create, Body(5));
        Check(gone.Code == 400 && Code(gone) == "presetIds", "削除済みのプリセットは400");
        Check(!(await a.Get(Editor)).Body.Contains("preset-gt"), "編集用読取に削除済みプリセットを出さない");
        await h.Db(d => d.Database.ExecuteSqlRawAsync("UPDATE PartPresets SET DeletedAt=NULL WHERE Id='preset-gt'"));
        await h.Db(async d => { var s = await d.PartPresetStates.SingleAsync(); s.RowVersion = v0; await d.SaveChangesAsync(); });

        // ---- 冪等性 ---------------------------------------------------------------------------------------
        var ci = await Counts(h);
        var opKey = Guid.NewGuid().ToString();
        var idem = Body(v0, b => { b["operationId"] = opKey; b["title"] = "冪等"; });
        var first = await a.Post(Create, idem);
        var firstId = first.Json().GetProperty("id").GetString();
        var replay = await a.Post(Create, idem);
        Check(first.Code == 200 && replay.Code == 200 && replay.Json().GetProperty("id").GetString() == firstId, "同じ要求の再送は200で同じID");
        Check(Diff(ci, await Counts(h)) == "Audits:+1,EventPartDefinitions:+3,EventPhaseNotices:+1,Phases:+2,SessionEvents:+1", "再送では何も増えない（1件だけ作られる）");
        var upper = await a.Post(Create, idem.ToDictionary(x => x.Key, x => x.Key == "operationId" ? opKey.ToUpperInvariant() : x.Value));
        Check(upper.Code == 200 && upper.Json().GetProperty("id").GetString() == firstId, "operationIdの大文字小文字違いも同じ操作");
        var reordered = await a.Post(Create, idem.ToDictionary(x => x.Key, x => x.Key == "presetIds" ? new[] { "preset-gt", "preset-vo" } : x.Value));
        Check(reordered.Code == 200 && reordered.Json().GetProperty("id").GetString() == firstId, "プリセットの並びだけ違う再送も同じ操作（集合として扱う）");
        var changed = await a.Post(Create, idem.ToDictionary(x => x.Key, x => x.Key == "title" ? "別の題名" : x.Value));
        Check(changed.Code == 409 && Code(changed) == "operationId" && !changed.Body.Contains("別の題名"), "同じoperationIdで内容が違えば409（code=operationId）");
        foreach (var (key, value) in new (string, object?)[] { ("location", "別の場所"), ("scheduledDate", "2026-12-21T19:00:00+09:00"), ("opensAt", null), ("presetIds", new[] { "preset-vo" }), ("addedParts", Array.Empty<object>()) })
            Check((await a.Post(Create, idem.ToDictionary(x => x.Key, x => x.Key == key ? value : x.Value))).Code == 409, "operationId再利用で " + key + " が違えば409");
        Check(Diff(ci, await Counts(h)) == "Audits:+1,EventPartDefinitions:+3,EventPhaseNotices:+1,Phases:+2,SessionEvents:+1", "409では何も増えない");
        await h.Db(async d => { var s = await d.PartPresetStates.SingleAsync(); s.RowVersion = 9; await d.SaveChangesAsync(); });
        var afterBump = await a.Post(Create, idem);
        Check(afterBump.Code == 200 && afterBump.Json().GetProperty("id").GetString() == firstId, "プリセットが更新された後の再送も、作成済みなら元のIDを返す（409にしない）");
        await h.Db(async d => { var s = await d.PartPresetStates.SingleAsync(); s.RowVersion = v0; await d.SaveChangesAsync(); });
        var adminTwo = await h.SeedUser("admin2", admin: true); var (a2, _) = await h.Login(adminTwo);
        var other = await a2.Post(Create, idem);
        Check(other.Code == 200 && other.Json().GetProperty("id").GetString() != firstId, "別の全体管理者の同じoperationIdは別の操作（操作者ごとに区別）");

        // 二重送信（同時）：同じoperationIdの同時要求は1件だけ作る。
        var cd = await Counts(h);
        var twin = Body(v0, b => b["title"] = "二重送信");
        var twins = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => a.Post(Create, twin)));
        Check(twins.All(r => r.Code == 200) && twins.Select(r => r.Json().GetProperty("id").GetString()).Distinct().Count() == 1, "同時の二重送信は全て200で同じID");
        Check(Diff(cd, await Counts(h)) == "Audits:+1,EventPartDefinitions:+3,EventPhaseNotices:+1,Phases:+2,SessionEvents:+1", "同時の二重送信で作られるのは1件だけ");

        // 同時作成：別operationIdは別イベント。制約違反（500）にならない。
        for (var round = 0; round < 4; round++)
        {
            var cr = await Counts(h);
            var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => a.Post(Create, Body(v0, b => b["title"] = $"同時{round}-{i}"))));
            Check(results.All(r => r.Code == 200) && results.Select(r => r.Json().GetProperty("id").GetString()).Distinct().Count() == 6, $"同時作成（{round + 1}回目）は6件とも成功し別ID");
            Check(Diff(cr, await Counts(h)) == "Audits:+6,EventPartDefinitions:+18,EventPhaseNotices:+6,Phases:+12,SessionEvents:+6", "同時作成の行数");
        }
        Check(await h.Db(async d => await d.Phases.CountAsync(p => p.IsActive && p.DeletedAt == null) == await d.SessionEvents.CountAsync()), "全イベントで有効フェーズはちょうど1つ（一意索引に違反しない）");
        Check(await h.Db(async d => await d.SessionEvents.AsNoTracking().Select(e => e.Id).Distinct().CountAsync() == await d.SessionEvents.CountAsync()), "イベントIDは重複しない");

        // ---- IDをクライアントが指定できない／IDOR ---------------------------------------------------------------
        var clientId = Guid.NewGuid().ToString();
        var idempt = await a.Post(Create, Body(v0, b => b["id"] = clientId));
        Check(idempt.Code == 400 && !await h.Db(d => d.SessionEvents.AnyAsync(e => e.Id == clientId)), "クライアントが指定したIDでは作らない");
        Check((await a.Send(HttpMethod.Post, Create + "/" + clientId, JsonSerializer.Serialize(Body(v0)))).Code is 404 or 405, "IDを経路へ置く入口は無い");
        Check((await a.Send(HttpMethod.Put, Create, JsonSerializer.Serialize(Body(v0)))).Code == 405, "PUTは405");

        // ---- ロールバック（トリガー注入） -----------------------------------------------------------------------
        foreach (var (table, trigger) in new[] { ("Audits", "fail_audit"), ("EventPartDefinitions", "fail_part"), ("Phases", "fail_phase"), ("EventNotificationSettings", "fail_setting"), ("EventPhaseNotices", "fail_phasenotice") })
        {
            var rb = await Counts(h);
            await h.Db(d => d.Database.ExecuteSqlRawAsync($"CREATE TRIGGER {trigger} BEFORE INSERT ON {table} BEGIN SELECT RAISE(ABORT,'synthetic-failure'); END;"));
            var rbOp = Guid.NewGuid().ToString();
            var failed = await a.Post(Create, Body(v0, b => { b["operationId"] = rbOp; b["title"] = Sentinel; }));
            Check(failed.Code == 500 && Diff(rb, await Counts(h)) == "" && rb["EventNotificationSettings"] == (await Counts(h))["EventNotificationSettings"], $"{table}への書込み失敗は500で全表が不変（全体を巻き戻す）");
            Check(!failed.Body.Contains("synthetic-failure") && !failed.Body.Contains(Sentinel), "失敗の応答に例外本文・入力値を出さない");
            await h.Db(d => d.Database.ExecuteSqlRawAsync($"DROP TRIGGER {trigger};"));
            var after = await a.Post(Create, Body(v0, b => { b["operationId"] = rbOp; b["title"] = Sentinel; }));
            Check(after.Code == 200 && Diff(rb, await Counts(h)) == "Audits:+1,EventPartDefinitions:+3,EventPhaseNotices:+1,Phases:+2,SessionEvents:+1", "失敗は記録を残さず、同じoperationIdで作り直せる（二重にならない）");
        }

        // ---- 境界：CSRF・Origin・クエリ・本文上限・Content-Type --------------------------------------------------
        var cb = await Counts(h);
        string Json() => JsonSerializer.Serialize(Body(v0));
        Check((await a.Send(HttpMethod.Post, Create, Json(), csrfHeader: false)).Code == 400, "CSRFヘッダー無しは400");
        Check((await a.Send(HttpMethod.Post, Create, Json(), csrfOverride: "bad-token")).Code == 400, "不正なCSRFトークンは400");
        Check((await a.Send(HttpMethod.Post, Create, Json(), origin: "https://evil.invalid")).Code == 403, "別Originは403");
        Check((await a.Send(HttpMethod.Post, Create, Json(), sendOrigin: false)).Code == 403, "Origin無しは403");
        Check((await a.Send(HttpMethod.Post, Create + "?x=1", Json())).Code == 400, "クエリ文字列は400");
        Check((await a.Send(HttpMethod.Post, Create, Json(), contentType: "text/plain")).Code == 415, "Content-Typeがjsonでなければ415");
        Check((await a.Send(HttpMethod.Post, Create, new string('x', EventCreationEndpoints.BodyLimit + 1))).Code == 413, "本文上限超は413");
        Check(Diff(cb, await Counts(h)) == "", "境界で拒否された要求は何も書かない");
        Check((await a.Http.PostAsync(Create, null)).Headers.CacheControl?.NoStore == true, "作成応答はno-store（拒否応答も）");
        var okResp = await a.Send(HttpMethod.Post, Create, Json());
        Check(okResp.Code == 200 && okResp.Json().EnumerateObject().Select(p => p.Name).SequenceEqual(["id"]), "（前提）境界検査後も通常の経路は生きている");

        // ---- ログ・応答に入力値を出さない ------------------------------------------------------------------------
        var sentinelOk = await a.Post(Create, Body(v0, b => { b["title"] = Sentinel; b["location"] = Sentinel + "-place"; }));
        var sentinelBad = await a.Post(Create, Body(v0, b => { b["title"] = Sentinel; b["scheduledDate"] = Sentinel; }));
        var sentinelPart = await a.Post(Create, Body(v0, b => b["addedParts"] = new[] { new Dictionary<string, string> { ["name"] = Sentinel + "|", ["category"] = "Play" } }));
        Check(sentinelOk.Code == 200 && sentinelBad.Code == 400 && sentinelPart.Code == 400, "（前提）成功・拒否");
        Check(!sentinelOk.Body.Contains(Sentinel) && !sentinelBad.Body.Contains(Sentinel) && !sentinelPart.Body.Contains(Sentinel), "応答に入力値を出さない");
        Check(!h.Logs.Text.Contains(Sentinel) && !h.Logs.Text.Contains("春のセッション") && !h.Logs.Text.Contains(op), "ログへ入力値・operationIdを出さない");
        Check(!await h.Db(d => d.Audits.AnyAsync(x => x.Id.Contains(Sentinel) || x.EntityId.Contains(Sentinel) || x.Action.Contains(Sentinel))), "監査へ入力値を書かない");
        Check(await h.Db(d => d.Audits.AllAsync(x => x.Action == "EventCreated" && x.Id.StartsWith("evc:"))), "監査はすべてEventCreated（冪等キー付き）");
        var createDetails = await h.Db(d => d.Audits.AsNoTracking().Select(x => x.Detail).ToListAsync());
        Check(createDetails.All(t => t is not null && t.StartsWith("イベント作成：") && t.Length <= "イベント作成：".Length + 41) && createDetails.Contains("イベント作成：" + Sentinel) && !createDetails.Any(t => t!.Contains("-place")), "Detailは「イベント作成：タイトル」だけ（40字まで。場所・日付・パートは書かない）");
    }

    // ---- 流量制限（ユーザー別・IP別・編集用読取） ---------------------------------------------------------------
    public static async Task RunLimitsAsync()
    {
        await using (var limited = await Harness.StartAsync(o => o.CreateUserPermitLimit = 3))
        {
            var v = await PresetVersion(limited);
            var (lc, _) = await limited.Login(await limited.SeedUser("limit", admin: true));
            var codes = new List<int>();
            for (var i = 0; i < 5; i++) codes.Add((await lc.Post(Create, Body(v))).Code);
            Check(codes.Take(3).All(c => c == 200) && codes.Skip(3).All(c => c == 429), "ユーザー別の作成の流量制限（4回目から429）");
            Check((await lc.Get(Editor)).Code == 200, "作成の制限は編集用読取を巻き込まない");
        }
        await using (var limited = await Harness.StartAsync(o => o.IpPermitLimit = 2))
        {
            var v = await PresetVersion(limited);
            var (lc, _) = await limited.Login(await limited.SeedUser("iplimit", admin: true));
            var codes = new List<int>();
            for (var i = 0; i < 4; i++) codes.Add((await lc.Post(Create, Body(v))).Code);
            Check(codes.Take(2).All(c => c == 200) && codes.Skip(2).All(c => c == 429), "IP別の流量制限（3回目から429）");
        }
        await using (var limited = await Harness.StartAsync(o => o.EditorUserPermitLimit = 2))
        {
            var (lc, _) = await limited.Login(await limited.SeedUser("editorlimit", admin: true));
            var codes = new List<int>();
            for (var i = 0; i < 4; i++) codes.Add((await lc.Get(Editor)).Code);
            Check(codes.Take(2).All(c => c == 200) && codes.Skip(2).All(c => c == 429), "ユーザー別の編集用読取の流量制限（3回目から429）");
        }
    }
}
