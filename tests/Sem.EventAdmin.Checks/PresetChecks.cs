#pragma warning disable EF1002 // 表名は固定の検査用（利用者入力を含まない）
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static Checks;

/// <summary>全体管理者によるパートのプリセット管理API（POST /api/ui/part-presets。WP11 PR①）の検査。読取は既存の作成用 editor を再利用する。実HTTP経路・合成DB・偽の時計。</summary>
static class PresetChecks
{
    const string Save = "/api/ui/part-presets", Editor = "/api/ui/event-creation/editor", Create = "/api/ui/events";
    const string Sentinel = "SENTINEL-PRESET-SAVE-5b1c";

    static string Code(Resp r) => r.Json().TryGetProperty("code", out var c) ? c.GetString()! : "";

    static async Task<Dictionary<string, long>> Counts(Harness h) => await h.Db(async d =>
    {
        var names = await d.Database.SqlQueryRaw<string>("SELECT name AS Value FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name <> '__EFMigrationsHistory' ORDER BY name").ToListAsync();
        var result = new Dictionary<string, long>();
        foreach (var n in names) result[n] = await d.Database.SqlQueryRaw<long>($"SELECT COUNT(*) AS Value FROM \"{n}\"").SingleAsync();
        return result;
    });
    static string Diff(Dictionary<string, long> a, Dictionary<string, long> b) =>
        string.Join(",", a.Keys.Where(k => k is not ("AspNetUsers" or "RevokedAuthSessions") && a[k] != b[k]).OrderBy(k => k).Select(k => $"{k}:{b[k] - a[k]:+0;-0}"));

    // 表の全行・全列の指紋（ADOで SELECT * を読み、列の値を連結する。列が増えても漏れない）。
    static async Task<string> Fp(Harness h, string table, string where = "1=1") => await h.Db(async d =>
    {
        var connection = d.Database.GetDbConnection();
        await connection.OpenAsync();
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT * FROM \"{table}\" WHERE {where} ORDER BY rowid";
            await using var reader = await command.ExecuteReaderAsync();
            var text = new StringBuilder();
            while (await reader.ReadAsync())
            {
                for (var i = 0; i < reader.FieldCount; i++) text.Append(reader.GetName(i)).Append('=').Append(reader.IsDBNull(i) ? "<null>" : reader.IsDBNull(i) ? "" : Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture)).Append('|');
                text.Append('\n');
            }
            return text.ToString();
        }
        finally { await connection.CloseAsync(); }
    });
    static async Task<string> EventFp(Harness h) => string.Join("\n--\n", await Fp(h, "SessionEvents"), await Fp(h, "EventPartDefinitions"), await Fp(h, "SongParts"), await Fp(h, "Songs"), await Fp(h, "Phases"));
    static async Task<string> PresetFp(Harness h) => await Fp(h, "PartPresets") + "\n--\n" + await Fp(h, "PartPresetStates");

    static Dictionary<string, object?> P(string? id, string name, string category = "Play") => new() { ["id"] = id, ["name"] = name, ["category"] = category };
    static Dictionary<string, object?> Req(long version, IEnumerable<object> presets, string? op = null) => new() { ["operationId"] = op ?? Guid.NewGuid().ToString(), ["version"] = version, ["presets"] = presets.ToArray() };

    record Cur(long Version, (string Id, string Name, string Category)[] Presets)
    {
        public string Names => string.Join(",", Presets.Select(p => p.Name));
        public string IdOf(string name) => Presets.Single(p => p.Name == name).Id;
        /// <summary>現在の並びのまま（Id付き）。</summary>
        public List<object> Same() => Presets.Select(p => (object)P(p.Id, p.Name, p.Category)).ToList();
    }
    static Cur Read(JsonElement j) => new(j.GetProperty("version").GetInt64(), j.GetProperty("presets").EnumerateArray().Select(p => (p.GetProperty("id").GetString()!, p.GetProperty("name").GetString()!, p.GetProperty("category").GetString()!)).ToArray());
    static async Task<Cur> Now(Client a) => Read((await a.Get(Editor)).Json());

    public static async Task RunAsync(Harness h)
    {
        var admin = await h.SeedUser("pr-admin", admin: true);
        var general = await h.SeedUser("pr-general");
        var manager = await h.SeedUser("pr-manager");
        var anon = h.NewClient();
        var (a, _) = await h.Login(admin);
        var start = await Now(a);
        var v0 = start.Version;
        Check(start.Names == "Vo,Cho,Gt,Ba,Dr,Key", "（前提）初期のプリセットは6件");

        // ---- 既存イベント（既存枠）を用意：全プリセットのコピー＋曲＋割当済みの枠。以後、これらの全列が不変であること。 -------------------------------
        var created = await a.Post(Create, new Dictionary<string, object?>
        {
            ["operationId"] = Guid.NewGuid().ToString(), ["title"] = "既存イベント", ["scheduledDate"] = "2026-12-20T19:00:00+09:00", ["opensAt"] = null, ["location"] = "合成会場",
            ["presetVersion"] = v0, ["presetIds"] = start.Presets.Select(p => p.Id).ToArray(), ["addedParts"] = new[] { new Dictionary<string, string> { ["name"] = "Sax", ["category"] = "Play" } }
        });
        Check(created.Code == 200, "（前提）既存イベントの作成");
        var eventId = created.Json().GetProperty("id").GetString()!;
        await h.Db(async d =>
        {
            var def = await d.EventPartDefinitions.AsNoTracking().FirstAsync(x => x.EventId == eventId && x.SourcePresetId == start.IdOf("Vo"));
            d.Songs.Add(new Song { Id = "pr-song", EventId = eventId, Title = "合成曲", Artist = "合成", SortOrder = 0 });
            await d.SaveChangesAsync();
            d.SongParts.Add(new SongPart { Id = "pr-sp", EventId = eventId, SongId = "pr-song", PartDefinitionId = def.Id, AssignedUserId = general.Id, PhaseId = eventId + ":hidden", RowVersion = 3 });
            d.SongParts.Add(new SongPart { Id = "pr-sp-free", EventId = eventId, SongId = "pr-song", PartDefinitionId = def.Id, RowVersion = 0 });
            await d.SaveChangesAsync();
        });
        var eventsFp = await EventFp(h);
        var defsFp = await Fp(h, "EventPartDefinitions", $"EventId='{eventId}'");
        var v1 = (await Now(a)).Version;

        // ---- 認証：未認証・限定Cookie・失効・停止・権限 ------------------------------------------------------
        var before = await Counts(h); var presetsBefore = await PresetFp(h);
        Check((await anon.Post(Save, Req(v1, start.Same()))).Code == 401, "未認証の保存は401");
        foreach (var kind in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            Check((await limited.Get($"/test/limited-cookie/{kind}/{admin.Id}")).Code == 200, "限定Cookie準備 " + kind);
            limited.ResetCsrf();
            Check((await limited.Post(Save, Req(v1, start.Same()))).Code == 403, "限定Cookie(" + kind + ")の保存は403（全体管理者のIDでも）");
        }
        var revokedSeed = await h.SeedUser("pr-revoked", admin: true);
        var (revoked, revokedSession) = await h.Login(revokedSeed);
        Check((await revoked.Get(Editor)).Code == 200, "（前提）通常セッションの全体管理者");
        await h.Db(async d => { d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = Sem.Authentication.AuthenticationSession.Hash(revokedSession), UserId = revokedSeed.Id, RevokedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
        Check((await revoked.Post(Save, Req(v1, [P(null, "X")]))).Code == 401, "失効後の保存は401");
        var stamped = await h.SeedUser("pr-stamp", admin: true); var (stampedClient, _) = await h.Login(stamped);
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == stamped.Id); u.SecurityStamp = "changed"; await d.SaveChangesAsync(); });
        Check((await stampedClient.Post(Save, Req(v1, [P(null, "X")]))).Code == 401, "SecurityStamp変更後は401");
        var disabled = await h.SeedUser("pr-disabled", admin: true); var (disabledClient, _) = await h.Login(disabled);
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == disabled.Id); u.Enabled = false; await d.SaveChangesAsync(); });
        Check((await disabledClient.Post(Save, Req(v1, [P(null, "X")]))).Code == 401, "停止中の全体管理者は401");
        var demoted = await h.SeedUser("pr-demoted", admin: true); var (demotedClient, _) = await h.Login(demoted);
        Check((await demotedClient.Get(Editor)).Code == 200, "（前提）全体管理者");
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == demoted.Id); u.IsAdmin = false; await d.SaveChangesAsync(); });
        Check((await demotedClient.Post(Save, Req(v1, [P(null, "X")]))).Code == 403, "権限が外れた後は（古いclaimがあっても）403＝毎回DBで確認する");
        var (g, _) = await h.Login(general);
        Check((await g.Post(Save, Req(v1, [P(null, "X")]))).Code == 403, "一般利用者は403");
        Check((await g.Post(Save, Req(v1, [P(null, "<bad>")]))).Code == 403 && (await g.Send(HttpMethod.Post, Save, "{}")).Code == 403, "一般利用者へ入力検査の結果（400）を返さず403");
        await h.Db(async d => { d.EventAdmins.Add(new EventAdmin { EventId = eventId, UserId = manager.Id, GrantedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
        var (mgr, _) = await h.Login(manager);
        Check((await mgr.Post(Save, Req(v1, [P(null, "X")]))).Code == 403, "担当管理者も403");
        await h.Db(async d => { d.EventAdmins.RemoveRange(d.EventAdmins.Where(x => x.UserId == manager.Id)); await d.SaveChangesAsync(); });
        Check(Diff(before, await Counts(h)) == "" && presetsBefore == await PresetFp(h), "拒否された要求では何も書かない");

        // ---- 変更なしの保存（冪等）：版を上げず200、監査も書かない ------------------------------------------------
        var cur = await Now(a);
        var cn = await Counts(h);
        var noop = await a.Post(Save, Req(cur.Version, cur.Same()));
        Check(noop.Code == 200 && noop.Json().EnumerateObject().Select(p => p.Name).Order().SequenceEqual(["presets", "version"]), "変更なしの保存は200で{version,presets}");
        Check(Read(noop.Json()).Version == cur.Version && Read(noop.Json()).Names == cur.Names && Diff(cn, await Counts(h)) == "" && presetsBefore == await PresetFp(h), "変更なし：版・行・監査とも不変");
        Check((await Now(a)).Version == cur.Version, "変更なし：読取の版も不変");
        Check((await a.Http.PostAsync(Save, null)).Headers.CacheControl?.NoStore == true, "保存応答はno-store（拒否応答も）");

        // ---- 追加（Idはサーバー生成・末尾） ----------------------------------------------------------------------
        var add = await a.Post(Save, Req(cur.Version, [.. cur.Same(), P(null, "  Violin  ", "Play")]));
        var addCur = Read(add.Json());
        Check(add.Code == 200 && addCur.Version == cur.Version + 1 && addCur.Names == "Vo,Cho,Gt,Ba,Dr,Key,Violin", "追加は版+1・末尾へ追加・名前はtrim");
        var violin = addCur.IdOf("Violin");
        Check(Guid.TryParse(violin, out _) && !cur.Presets.Any(p => p.Id == violin), "新規のIdはサーバー生成のGUID");
        Check((await Now(a)).Names == addCur.Names, "読取（既存のeditor）に反映");
        await h.Db(async d =>
        {
            var row = await d.PartPresets.AsNoTracking().SingleAsync(x => x.Id == violin);
            Check(row is { Name: "Violin", NormalizedName: "VIOLIN", Category: "Play", SortOrder: 6, DeletedAt: null }, "保存行（正規化名・分類・表示順）");
            var audits = await d.Audits.AsNoTracking().Where(x => x.Id.StartsWith("evs:")).ToListAsync();
            Check(audits.Count == 1 && audits[0].Action == "PartPresetUpdated" && audits[0].EntityId == violin && audits[0].ActorId == admin.Id && audits[0].At == h.Clock.Now.ToUnixTimeSeconds(), "監査 PartPresetUpdated（EntityId＝プリセットId）");
            Check(audits[0].Id.Length == 4 + 32 + 1 + 32 && !audits[0].Id.Contains("Violin"), "監査IDは冪等キー（69字・名前を含まない）");
            Check(AuditState.Parse(audits[0].AfterState)?.Any(k => k.Value == "Violin") == true, "演奏パートのプリセットの監査に操作後の状態データが残る");
        });

        // ---- 改名・分類変更（大文字小文字だけの改名も可） ---------------------------------------------------------
        cur = addCur;
        var rename = await a.Post(Save, Req(cur.Version, cur.Presets.Select(p => (object)(p.Name switch { "Violin" => P(p.Id, "Fiddle", "Sing"), "Vo" => P(p.Id, "VO", p.Category), _ => P(p.Id, p.Name, p.Category) })).ToList()));
        var renameCur = Read(rename.Json());
        Check(rename.Code == 200 && renameCur.Version == cur.Version + 1 && renameCur.Names == "VO,Cho,Gt,Ba,Dr,Key,Fiddle" && renameCur.Presets.Last().Category == "Sing", "改名・分類変更・大文字小文字だけの改名");
        Check(renameCur.Presets.Select(p => p.Id).SequenceEqual(cur.Presets.Select(p => p.Id)), "改名でIdは変わらない");
        Check(await h.Db(async d => await d.Audits.AsNoTracking().CountAsync(x => x.Id.StartsWith("evs:") && x.Action == "PartPresetUpdated" && (x.EntityId == violin || x.EntityId == cur.IdOf("Vo")))) == 3, "改名2件＋追加1件の監査（Updated）");

        // ---- 並び替え：配列の順＝表示順。PartPresetMoved は1行・EntityId=site ---------------------------------------------
        cur = renameCur;
        var reversed = cur.Presets.Reverse().Select(p => (object)P(p.Id, p.Name, p.Category)).ToList();
        var ca = await Counts(h);
        var reorder = await a.Post(Save, Req(cur.Version, reversed));
        var reorderCur = Read(reorder.Json());
        Check(reorder.Code == 200 && reorderCur.Version == cur.Version + 1 && reorderCur.Names == "Fiddle,Key,Dr,Ba,Gt,Cho,VO" && (await Now(a)).Names == reorderCur.Names, "並び替えは配列の順が表示順で、読取へ反映");
        Check(Diff(ca, await Counts(h)) == "Audits:+1", "並び替えで増えた表は Audits だけ（1行）");
        Check(await h.Db(d => d.Audits.AsNoTracking().AnyAsync(x => x.Id.StartsWith("evs:") && x.Action == "PartPresetMoved" && x.EntityId == "site")), "監査 PartPresetMoved（EntityId＝site）");
        Check(await h.Db(async d => (await d.PartPresets.AsNoTracking().Where(x => x.DeletedAt == null).OrderBy(x => x.SortOrder).Select(x => x.Name).ToListAsync()).SequenceEqual(["Fiddle", "Key", "Dr", "Ba", "Gt", "Cho", "VO"])), "SortOrder が表示順に書き直される");

        // ---- 名前の入替え（A↔B）・循環・連鎖・削除後の同名再追加（一時名処理） --------------------------------------------
        cur = reorderCur;
        Dictionary<string, string> Map(Cur c) => c.Presets.ToDictionary(p => p.Id, p => p.Name);
        List<object> WithNames(Cur c, Dictionary<string, string> names, string? category = null) => c.Presets.Select(p => (object)P(p.Id, names.GetValueOrDefault(p.Id, p.Name), category ?? p.Category)).ToList();
        var swap = Map(cur); var (idFiddle, idKey) = (cur.IdOf("Fiddle"), cur.IdOf("Key")); swap[idFiddle] = "Key"; swap[idKey] = "Fiddle";
        var swapped = await a.Post(Save, Req(cur.Version, WithNames(cur, swap)));
        var swappedCur = Read(swapped.Json());
        Check(swapped.Code == 200 && swappedCur.Names == "Key,Fiddle,Dr,Ba,Gt,Cho,VO" && swappedCur.IdOf("Key") == idFiddle, "名前の入替え（A↔B）が一時違反なしで成功（Idは動かない）");
        Check(await h.Db(async d => !await d.PartPresets.AnyAsync(x => x.NormalizedName.StartsWith("~tmp:"))), "一時名は残らない");
        cur = swappedCur;
        var ids3 = new[] { cur.IdOf("Dr"), cur.IdOf("Ba"), cur.IdOf("Gt") };
        var cycle = Map(cur); cycle[ids3[0]] = "Ba"; cycle[ids3[1]] = "Gt"; cycle[ids3[2]] = "Dr"; // 3循環
        var cycled = await a.Post(Save, Req(cur.Version, WithNames(cur, cycle)));
        Check(cycled.Code == 200 && Read(cycled.Json()).Presets.Where(p => ids3.Contains(p.Id)).Select(p => p.Name).SequenceEqual(["Ba", "Gt", "Dr"]), "3つの循環改名が成功");
        cur = Read(cycled.Json());
        var chain = Map(cur); // 連鎖：Dr(Ba)→新名、Gt(Gt)→Ba、Ba(…)→Gt の玉突き（他の行が持つ名前へ移る）
        var (idA, idB) = (cur.Presets.Single(p => p.Id == ids3[0]).Id, cur.Presets.Single(p => p.Id == ids3[1]).Id);
        chain[idA] = "Ba-new"; chain[idB] = cur.Presets.Single(p => p.Id == ids3[0]).Name;
        var chained = await a.Post(Save, Req(cur.Version, WithNames(cur, chain)));
        Check(chained.Code == 200 && Read(chained.Json()).Presets.Single(p => p.Id == idA).Name == "Ba-new" && Read(chained.Json()).Presets.Single(p => p.Id == idB).Name == cur.Presets.Single(p => p.Id == ids3[0]).Name, "改名の連鎖（玉突き）が成功");
        cur = Read(chained.Json());
        // 削除してから同名を追加（同じ保存）。論理削除された行は残り、新しい行が同名で有効になる。
        var oldKey = cur.IdOf("Key");
        var recreate = await a.Post(Save, Req(cur.Version, cur.Presets.Where(p => p.Id != oldKey).Select(p => (object)P(p.Id, p.Name, p.Category)).Append(P(null, "key", "Sing")).ToList()));
        var recreateCur = Read(recreate.Json());
        Check(recreate.Code == 200 && recreateCur.Names.EndsWith(",key") && recreateCur.Presets.All(p => p.Id != oldKey), "削除と同名（大文字小文字違い）の追加を同じ保存で行える");
        await h.Db(async d =>
        {
            var old = await d.PartPresets.AsNoTracking().SingleAsync(x => x.Id == oldKey);
            Check(old.DeletedAt == h.Clock.Now.ToString("yyyy-MM-ddTHH:mm:ss.fffZ") && old.Name == "Key" && old.NormalizedName == "KEY", "旧行は物理削除されず DeletedAt が付く（名前・正規化名はそのまま）");
            Check(await d.PartPresets.CountAsync(x => x.NormalizedName == "KEY") == 2 && await d.PartPresets.CountAsync(x => x.NormalizedName == "KEY" && x.DeletedAt == null) == 1, "同名の有効行は1件だけ（部分一意索引）");
            Check(await d.Audits.AsNoTracking().AnyAsync(x => x.Id.StartsWith("evs:") && x.Action == "PartPresetDeleted" && x.EntityId == oldKey), "監査 PartPresetDeleted");
        });
        cur = recreateCur;
        // 入替えと削除・追加・並び替えを同時に（複数行の監査）。
        var ci = await Counts(h);
        var auditIdsBefore = await h.Db(d => d.Audits.AsNoTracking().Select(x => x.Id).ToListAsync());
        var all = cur.Presets.ToList();
        var delId = all[2].Id; var swapA = all[0].Id; var swapB = all[1].Id;
        var combined = all.Where(p => p.Id != delId).Select(p => (object)(p.Id == swapA ? P(p.Id, all[1].Name, p.Category) : p.Id == swapB ? P(p.Id, all[0].Name, p.Category) : P(p.Id, p.Name, p.Category))).Reverse().Append(P(null, all[2].Name, "Sing")).ToList();
        var combo = await a.Post(Save, Req(cur.Version, combined));
        Check(combo.Code == 200 && Read(combo.Json()).Version == cur.Version + 1, "入替え＋削除＋同名の再追加＋並び替えを1回で保存（版は+1だけ）");
        Check(Diff(ci, await Counts(h)) == "Audits:+5,PartPresets:+1", "監査は変更ごとの複数行（改名2・追加1・削除1・並び替え1＝5行）、プリセット行は追加の1件だけ増える");
        await h.Db(async d =>
        {
            var rows = await d.Audits.AsNoTracking().Where(x => !auditIdsBefore.Contains(x.Id)).ToListAsync();
            Check(rows.Count == 5 && rows.Count(x => x.Action == "PartPresetUpdated") == 3 && rows.Count(x => x.Action == "PartPresetDeleted") == 1 && rows.Count(x => x.Action == "PartPresetMoved") == 1, "監査の内訳：Updated3（改名2・追加1）・Deleted1・Moved1");
            var first = rows.Single(x => !x.Id.Contains('#'));
            Check(first.Detail is { } fd && fd.StartsWith("プリセット 追加1・改名2・削除1；並べ替え；改名：") && fd.Contains(" → ") && !fd.Contains(Sentinel) && rows.Where(x => x.Id.Contains('#')).All(x => x.Detail is null), "先頭の監査行にだけ件数・並べ替え・改名の旧→新を書く（追加・削除した名称は書かない）");
            Check(rows.Count(x => x.Id.Contains('#')) == 4 && rows.Select(x => x.Id.Split('#')[0]).Distinct().Count() == 1, "同じ保存の監査は同じ冪等キーで、先頭以外に #n が付く");
        });
        cur = Read(combo.Json());

        // ---- 入力検査（400・項目別コード・入力値を返さない・何も書かない） ------------------------------------------------
        var cv = await Counts(h); var pv = await PresetFp(h);
        async Task Bad(string code, string label, IEnumerable<object> presets, Action<Dictionary<string, object?>>? change = null)
        {
            var body = Req(cur.Version, presets); change?.Invoke(body);
            var r = await a.Post(Save, body);
            Check(r.Code == 400 && Code(r) == code && !r.Body.Contains(Sentinel), $"{label}は400（{code}）[{r.Code} {r.Body}]");
        }
        foreach (var (label, name) in new (string, object?)[] { ("空の名前", ""), ("空白だけの名前", "   "), ("41字の名前", new string('a', 41)), ("改行を含む名前", "a\nb"), ("タブを含む名前", "a\tb"), ("制御文字の名前", "a\u0000b"), ("数値の名前", 5), ("nullの名前", null), ("全角41字", new string('あ', 41)) })
            await Bad("name", label, [P(null, "ok"), new Dictionary<string, object?> { ["id"] = null, ["name"] = name, ["category"] = "Play" }]);
        foreach (var ch in new[] { "<", ">", "&", "\"", "'", "|", "\r" })
            await Bad("name", "名前の禁止文字 " + (ch == "\r" ? "CR" : ch), [P(null, "a" + ch + "b")]);
        var lone = await a.Send(HttpMethod.Post, Save, JsonSerializer.Serialize(Req(cur.Version, [P(null, "LONESURROGATE")])).Replace("LONESURROGATE", "a\\ud800b"));
        Check(lone.Code == 400 && !lone.Body.Contains("ud800"), "孤立サロゲートの名前は400");
        foreach (var (label, category) in new (string, object?)[] { ("不明な分類", "Vocal"), ("小文字の分類", "play"), ("空の分類", ""), ("数値の分類", 1), ("nullの分類", null) })
            await Bad("category", label, [new Dictionary<string, object?> { ["id"] = null, ["name"] = "ok", ["category"] = category }]);
        await Bad("duplicate", "大文字小文字違いの重複", [P(null, "Sax"), P(null, "sAX")]);
        await Bad("duplicate", "既存と同名（大文字小文字違い）の新規", [.. cur.Same(), P(null, cur.Presets[0].Name.ToLowerInvariant() + (cur.Presets[0].Name.ToLowerInvariant() == cur.Presets[0].Name ? "" : ""))]);
        await Bad("duplicate", "前後の空白だけ違う重複", [P(null, "Sax"), P(null, " Sax ")]);
        await Bad("presetId", "不明なId", [P("preset-zzz", "x")]);
        await Bad("presetId", "Idの重複", [P(cur.Presets[0].Id, "x"), P(cur.Presets[0].Id, "y")]);
        await Bad("presetId", "数値のId", [new Dictionary<string, object?> { ["id"] = 5, ["name"] = "x", ["category"] = "Play" }]);
        await Bad("presetId", "空のId", [P("", "x")]);
        await Bad("presetId", "65字のId", [P(new string('a', 65), "x")]);
        await Bad("count", "51件", Enumerable.Range(0, 51).Select(i => (object)P(null, "P" + i)));
        await Bad("operationId", "operationIdが形式違い", [P(null, "x")], b => b["operationId"] = "abc");
        await Bad("operationId", "operationIdがゼロGUID", [P(null, "x")], b => b["operationId"] = Guid.Empty.ToString());
        await Bad("operationId", "operationIdがnull", [P(null, "x")], b => b["operationId"] = null);
        foreach (var (label, value) in new (string, object?)[] { ("負", -1), ("小数", 1.5), ("文字列", "0"), ("null", null), ("巨大", long.MaxValue) })
            await Bad("version", "version " + label, [P(null, "x")], b => b["version"] = value);
        await Bad("body", "presetsが配列でない", [], b => b["presets"] = "x");
        await Bad("body", "presetsの要素がオブジェクトでない", [], b => b["presets"] = new object[] { "x" });
        await Bad("body", "要素の余分な項目", [], b => b["presets"] = new object[] { new Dictionary<string, object?> { ["id"] = null, ["name"] = "x", ["category"] = "Play", ["sortOrder"] = 1 } });
        await Bad("body", "要素の項目欠落（id）", [], b => b["presets"] = new object[] { new Dictionary<string, object?> { ["name"] = "x", ["category"] = "Play" } });
        await Bad("body", "要素の項目欠落（category）", [], b => b["presets"] = new object[] { new Dictionary<string, object?> { ["id"] = null, ["name"] = "x" } });
        await Bad("body", "余分な項目 deleted", [P(null, "x")], b => b["deleted"] = Array.Empty<string>());
        foreach (var key in new[] { "operationId", "version", "presets" }) await Bad("body", "欠落した項目 " + key, [P(null, "x")], b => b.Remove(key));
        var dupBody = JsonSerializer.Serialize(Req(cur.Version, [P(null, "x")])).Replace("\"presets\"", "\"version\":1,\"presets\"");
        Check((await a.Send(HttpMethod.Post, Save, dupBody)).Code == 400, "重複した項目は400");
        var dupItem = JsonSerializer.Serialize(Req(cur.Version, [P(null, "x")])).Replace("\"name\"", "\"name\":\"y\",\"name\"");
        Check((await a.Send(HttpMethod.Post, Save, dupItem)).Code == 400, "要素内の重複した項目は400");
        Check((await a.Send(HttpMethod.Post, Save, "[]")).Code == 400 && (await a.Send(HttpMethod.Post, Save, "{")).Code == 400, "配列ルート・不正JSONは400");
        Check(Diff(cv, await Counts(h)) == "" && pv == await PresetFp(h), "拒否された入力では全表が不変（版も不変）");
        // 400の優先：版の不一致（409）が先で、入力のうち保存済みとの突き合わせ（不明なId）は版照合の後。
        var staleUnknown = await a.Post(Save, Req(cur.Version + 100, [P("preset-zzz", "x")]));
        Check(staleUnknown.Code == 409 && Code(staleUnknown) == "presetVersion", "版の不一致（409）は保存済みとの突き合わせ（400 presetId）より先");

        // ---- 境界値：40字・50件・0件 ----------------------------------------------------------------------------------
        var longName = new string('あ', 40);
        var okLong = await a.Post(Save, Req(cur.Version, [.. cur.Same(), P(null, longName)]));
        Check(okLong.Code == 200 && Read(okLong.Json()).Presets.Last().Name == longName, "名前は40字まで保存できる");
        cur = Read(okLong.Json());
        // 50件（既存を残して新規で埋める）。51件目は count。
        var fill = cur.Same(); for (var i = 0; fill.Count < 50; i++) fill.Add(P(null, "F" + i));
        var fifty = await a.Post(Save, Req(cur.Version, fill));
        Check(fifty.Code == 200 && Read(fifty.Json()).Presets.Length == 50, "有効なプリセットは50件まで保存できる");
        cur = Read(fifty.Json());
        var over = await a.Post(Save, Req(cur.Version, [.. cur.Same(), P(null, "OVER")]));
        Check(over.Code == 400 && Code(over) == "count", "50件の状態へ1件の追加（合計51）は400（count）");
        var swapAt50 = await a.Post(Save, Req(cur.Version, cur.Same().Skip(1).Append(P(null, "NEW")).ToList()));
        Check(swapAt50.Code == 200 && Read(swapAt50.Json()).Presets.Length == 50, "50件のとき1件を削除して1件を追加（合計50）は保存できる（削除済みは数えない）");
        cur = Read(swapAt50.Json());
        // 0件を許可：全削除→追加で復帰。
        var rowsBeforeEmpty = await h.Db(d => d.PartPresets.CountAsync());
        var empty = await a.Post(Save, Req(cur.Version, []));
        Check(empty.Code == 200 && Read(empty.Json()).Presets.Length == 0 && (await Now(a)).Presets.Length == 0, "0件の保存を許可（全て論理削除）");
        Check(await h.Db(async d => await d.PartPresets.CountAsync(x => x.DeletedAt == null) == 0 && await d.PartPresets.CountAsync() == rowsBeforeEmpty), "全削除後も行は物理削除されない");
        var restore = await a.Post(Save, Req((await Now(a)).Version, [P(null, "Vo", "Sing"), P(null, "Gt", "Play"), P(null, "Dr", "Play")]));
        cur = Read(restore.Json());
        Check(restore.Code == 200 && cur.Names == "Vo,Gt,Dr", "全削除の後、削除済みと同名のプリセットを新しく追加できる");
        var deletedIdOfVo = await h.Db(d => d.PartPresets.AsNoTracking().Where(x => x.NormalizedName == "VO" && x.DeletedAt != null).Select(x => x.Id).FirstAsync());
        var gone = await a.Post(Save, Req(cur.Version, [P(deletedIdOfVo, "Vo")]));
        Check(gone.Code == 400 && Code(gone) == "presetId", "削除済みのIdは400（復活させない）");

        // ---- 版 ------------------------------------------------------------------------------------------------
        var vcur = await Now(a);
        var stale = await a.Post(Save, Req(vcur.Version - 1, vcur.Same()));
        Check(stale.Code == 409 && Code(stale) == "presetVersion" && stale.Json().GetProperty("currentVersion").GetInt64() == vcur.Version && !stale.Body.Contains("Vo"), "版が古ければ409（code=presetVersion・現在の版つき・入力値を返さない）");
        Check((await a.Post(Save, Req(vcur.Version + 1, vcur.Same()))).Code == 409, "先の版も409");
        Check((await a.Post(Save, Req(vcur.Version - 1, [P(null, "new")]))).Code == 409 && (await Now(a)).Version == vcur.Version, "409では何も変わらない");
        var bump = await a.Post(Save, Req(vcur.Version, [.. vcur.Same(), P(null, "Bump")]));
        Check(bump.Code == 200 && Read(bump.Json()).Version == vcur.Version + 1, "変更があれば版は+1");
        Check(Read((await a.Post(Save, Req(vcur.Version + 1, Read(bump.Json()).Same()))).Json()).Version == vcur.Version + 1, "変更なしなら版は据え置き");
        var staleNoop = await a.Post(Save, Req(vcur.Version, vcur.Same()));
        Check(staleNoop.Code == 409, "変更なしの保存でも、版が古ければ409");

        // ---- 冪等性 ---------------------------------------------------------------------------------------
        cur = await Now(a);
        var op = Guid.NewGuid().ToString();
        var idemBody = Req(cur.Version, [.. cur.Same(), P(null, "Idem")], op);
        var cj = await Counts(h);
        var first = await a.Post(Save, idemBody);
        var after1 = await Counts(h);
        var replay = await a.Post(Save, idemBody);
        Check(first.Code == 200 && replay.Code == 200 && Read(replay.Json()).Names == Read(first.Json()).Names && Read(replay.Json()).Version == Read(first.Json()).Version, "同じ要求の再送は200で同じ結果（版も増えない）");
        Check(Diff(after1, await Counts(h)) == "" && Diff(cj, after1) == "Audits:+1,PartPresets:+1", "再送では何も増えない（1件だけ追加される）");
        var changedBody = Req(cur.Version, [.. cur.Same(), P(null, "Idem2")], op);
        var conflict = await a.Post(Save, changedBody);
        Check(conflict.Code == 409 && Code(conflict) == "operationId" && !conflict.Body.Contains("Idem2"), "同じoperationIdで内容が違えば409（code=operationId）");
        var orderOnly = Req(cur.Version, cur.Same().Append(P(null, "Idem")).Reverse().ToList(), op);
        Check((await a.Post(Save, orderOnly)).Code == 409, "同じoperationIdで並びだけ違っても別の内容（409）");
        Check(Diff(after1, await Counts(h)) == "", "409では何も増えない");
        var admin2 = await h.SeedUser("pr-admin2", admin: true); var (a2, _) = await h.Login(admin2);
        var otherActor = await a2.Post(Save, idemBody);
        Check(otherActor.Code == 409 && Code(otherActor) == "presetVersion", "別の全体管理者の同じoperationIdは別の操作（版が古いので409 presetVersion）");
        // 二重送信（同時）：同じ要求は1回だけ反映される。
        cur = await Now(a);
        var twin = Req(cur.Version, [.. cur.Same(), P(null, "Twin")]);
        var cd = await Counts(h);
        var twins = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => a.Post(Save, twin)));
        Check(twins.All(r => r.Code == 200) && twins.Select(r => Read(r.Json()).Names).Distinct().Count() == 1, "同時の二重送信は全て200で同じ結果");
        Check(Diff(cd, await Counts(h)) == "Audits:+1,PartPresets:+1" && (await Now(a)).Version == cur.Version + 1, "同時の二重送信で反映されるのは1回だけ");

        // ---- 同時保存：同じ版からは成功が1件だけ（複数ラウンド） ----------------------------------------------------------
        for (var round = 0; round < 4; round++)
        {
            cur = await Now(a);
            var rounds = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => a.Post(Save, Req(cur.Version, [.. cur.Same().Take(cur.Presets.Length - 1), P(null, $"R{round}-{i}")]))));
            Check(rounds.Count(r => r.Code == 200) == 1 && rounds.Count(r => r.Code == 409 && Code(r) == "presetVersion") == 5, $"同時保存（{round + 1}回目）：同じ版からの成功は1件だけ、他は409（500にならない）" + string.Join(",", rounds.Select(r => r.Code + Code(r))));
            var after = await Now(a);
            Check(after.Version == cur.Version + 1 && after.Presets.Length == cur.Presets.Length, "同時保存の後、版は+1・件数は保たれる");
        }
        // 同時の入替え：一時名処理の下でも制約違反（500）にならない。
        cur = await Now(a);
        var (s1, s2) = (cur.Presets[0], cur.Presets[1]);
        var swapReq = Req(cur.Version, cur.Same().Select(x => { var d = (Dictionary<string, object?>)x; return (object)(d["id"] as string == s1.Id ? P(s1.Id, s2.Name, s1.Category) : d["id"] as string == s2.Id ? P(s2.Id, s1.Name, s2.Category) : d); }).ToList());
        var swaps = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => a.Post(Save, new Dictionary<string, object?>(swapReq) { ["operationId"] = Guid.NewGuid().ToString() })));
        Check(swaps.Count(r => r.Code == 200) == 1 && swaps.Count(r => r.Code == 409) == 3, "同時の入替えも成功は1件だけ");

        // ---- ロールバック（トリガー注入）：プリセットも版も監査も変わらない ----------------------------------------------------
        foreach (var (trigger, ddl) in new[]
        {
            ("fail_audit", "CREATE TRIGGER fail_audit BEFORE INSERT ON Audits BEGIN SELECT RAISE(ABORT,'synthetic-failure'); END;"),
            ("fail_preset_update", "CREATE TRIGGER fail_preset_update BEFORE UPDATE ON PartPresets BEGIN SELECT RAISE(ABORT,'synthetic-failure'); END;"),
            ("fail_preset_insert", "CREATE TRIGGER fail_preset_insert BEFORE INSERT ON PartPresets BEGIN SELECT RAISE(ABORT,'synthetic-failure'); END;"),
            ("fail_state", "CREATE TRIGGER fail_state BEFORE UPDATE ON PartPresetStates BEGIN SELECT RAISE(ABORT,'synthetic-failure'); END;")
        })
        {
            cur = await Now(a);
            var rb = await Counts(h); var rbFp = await PresetFp(h); var rbEvents = await EventFp(h);
            await h.Db(d => d.Database.ExecuteSqlRawAsync(ddl));
            var rbOp = Guid.NewGuid().ToString();
            // 削除・改名・並び替え・追加を全て含む（途中まで反映された後で失敗させる）。
            var body = Req(cur.Version, cur.Same().Skip(1).Select(x => { var d = (Dictionary<string, object?>)x; return (object)P((string?)d["id"], Sentinel.Substring(0, 8) + d["name"], (string)d["category"]!); }).Reverse().Append(P(null, "RB-" + trigger)).ToList(), rbOp);
            var failed = await a.Post(Save, body);
            Check(failed.Code == 500 && Diff(rb, await Counts(h)) == "" && rbFp == await PresetFp(h) && rbEvents == await EventFp(h), $"{trigger}：途中失敗は500で全表が不変（プリセット・版・監査とも巻き戻る）");
            Check(!failed.Body.Contains("synthetic-failure") && !failed.Body.Contains("RB-"), "失敗の応答に例外本文・入力値を出さない");
            await h.Db(d => d.Database.ExecuteSqlRawAsync($"DROP TRIGGER {trigger};"));
            var again = await a.Post(Save, body);
            Check(again.Code == 200 && Read(again.Json()).Version == cur.Version + 1, "失敗は記録を残さず、同じoperationIdで再試行できる");
        }

        // ---- 既存イベントの定義・枠は全列で変わらない／コピー済みの定義へ波及しない ------------------------------------------------
        Check(eventsFp == await EventFp(h), "既存イベントの SessionEvents・EventPartDefinitions・SongParts・Songs・Phases は全列で不変（RowVersion含む）");
        Check(await h.Db(async d => await d.EventPartDefinitions.AsNoTracking().CountAsync(x => x.EventId == eventId && x.DeletedAt == null) == 7 && (await d.EventPartDefinitions.AsNoTracking().Where(x => x.EventId == eventId).Select(x => x.Name).ToListAsync()).Contains("Vo")), "改名・削除したプリセットのコピー（イベント内の定義）は元の名前のまま残る");
        Check(await h.Db(async d => await d.SongParts.AsNoTracking().AnyAsync(x => x.Id == "pr-sp" && x.AssignedUserId == general.Id && x.RowVersion == 3)), "割当済みの枠は変わらない");

        // ---- 保存後の作成：新しいプリセットがコピーされる／古い版は409 ---------------------------------------------------------
        cur = await Now(a);
        var target = cur.Presets.First();
        var oldVersion = cur.Version;
        var renamed = await a.Post(Save, Req(cur.Version, cur.Presets.Select(p => (object)P(p.Id, p.Id == target.Id ? "Renamed" : p.Name, p.Category)).ToList()));
        Check(renamed.Code == 200, "（前提）改名して保存");
        var staleCreate = await a.Post(Create, new Dictionary<string, object?>
        {
            ["operationId"] = Guid.NewGuid().ToString(), ["title"] = "古い版", ["scheduledDate"] = "2026-12-21T19:00:00+09:00", ["opensAt"] = null, ["location"] = "",
            ["presetVersion"] = oldVersion, ["presetIds"] = new[] { target.Id }, ["addedParts"] = Array.Empty<object>()
        });
        Check(staleCreate.Code == 409 && Code(staleCreate) == "presetVersion", "保存前の版でのイベント作成は409（開いたままのモーダルは開き直し）");
        var fresh = Read(renamed.Json());
        var okCreate = await a.Post(Create, new Dictionary<string, object?>
        {
            ["operationId"] = Guid.NewGuid().ToString(), ["title"] = "新しい版", ["scheduledDate"] = "2026-12-21T19:00:00+09:00", ["opensAt"] = null, ["location"] = "",
            ["presetVersion"] = fresh.Version, ["presetIds"] = new[] { target.Id }, ["addedParts"] = Array.Empty<object>()
        });
        var newEvent = okCreate.Json().GetProperty("id").GetString()!;
        Check(okCreate.Code == 200 && await h.Db(d => d.EventPartDefinitions.AsNoTracking().AnyAsync(x => x.EventId == newEvent && x.Name == "Renamed" && x.NormalizedName == "RENAMED" && x.SourcePresetId == target.Id)), "保存後の新規イベントは新しい名前でコピーされる");
        Check(defsFp == await Fp(h, "EventPartDefinitions", $"EventId='{eventId}'"), "新規イベントの作成後も、既存イベントの定義は全列で不変");

        // ---- 監査に名前が入らない／Actionは3種／ID形式 ---------------------------------------------------------------------
        var sentinelSave = await a.Post(Save, Req(fresh.Version, [.. fresh.Same(), P(null, Sentinel)]));
        Check(sentinelSave.Code == 200, "（前提）名前つきの保存");
        await h.Db(async d =>
        {
            var audits = await d.Audits.AsNoTracking().Where(x => x.Id.StartsWith("evs:")).ToListAsync();
            Check(audits.Count > 20 && audits.All(x => x.Action is "PartPresetUpdated" or "PartPresetMoved" or "PartPresetDeleted"), "プリセット保存の監査はこの3種のActionだけ");
            Check(audits.All(x => x.ActorId.Length > 0 && (x.EntityId == "site" ? x.Action == "PartPresetMoved" : Guid.TryParse(x.EntityId, out _) || x.EntityId.StartsWith("preset-"))), "EntityIdはプリセットIdまたは site");
            var names = await d.PartPresets.AsNoTracking().Select(x => x.Name).Distinct().ToListAsync();
            var leaked = audits.SelectMany(x => names.Where(n => n.Length >= 4 && (x.Id.Contains(n) || x.EntityId.Contains(n) || x.ActorId.Contains(n) || x.Action.Contains(n))).Select(n => n + "@" + x.Action)).Take(3).ToList();
            Check(leaked.Count == 0, "監査へプリセット名を書かない " + string.Join(",", leaked));
            Check(audits.Where(x => x.Id.Contains('#')).All(x => x.Id.Length > 69) && audits.All(x => x.Id.Length >= 69), "複数行は接尾辞 #n（先頭行は69字）");
        });
        Check(!h.Logs.Text.Contains(Sentinel) && !h.Logs.Text.Contains("Boundary"), "ログへ入力値を出さない");
        Check(!sentinelSave.Body.Contains("synthetic") && (await a.Post(Save, Req(fresh.Version, [P(null, Sentinel + "|")]))).Body.Contains(Sentinel) == false, "拒否の応答に入力値を出さない");

        // ---- 境界：CSRF・Origin・クエリ・本文上限・Content-Type・method ----------------------------------------------------------
        cur = await Now(a);
        var cb = await Counts(h); var pb = await PresetFp(h);
        string Json() => JsonSerializer.Serialize(Req(cur.Version, [.. cur.Same(), P(null, "Boundary")]));
        Check((await a.Send(HttpMethod.Post, Save, Json(), csrfHeader: false)).Code == 400, "CSRFヘッダー無しは400");
        Check((await a.Send(HttpMethod.Post, Save, Json(), csrfOverride: "bad-token")).Code == 400, "不正なCSRFトークンは400");
        Check((await a.Send(HttpMethod.Post, Save, Json(), origin: "https://evil.invalid")).Code == 403, "別Originは403");
        Check((await a.Send(HttpMethod.Post, Save, Json(), sendOrigin: false)).Code == 403, "Origin無しは403");
        Check((await a.Send(HttpMethod.Post, Save + "?x=1", Json())).Code == 400, "クエリ文字列は400");
        Check((await a.Send(HttpMethod.Post, Save, Json(), contentType: "text/plain")).Code == 415, "Content-Typeがjsonでなければ415");
        Check((await a.Send(HttpMethod.Post, Save, new string('x', PartPresetEditEndpoints.BodyLimit + 1))).Code == 413, "本文上限（32KB）超は413");
        Check((await a.Send(HttpMethod.Get, Save, sendOrigin: false, csrfHeader: false)).Code == 405 && (await a.Send(HttpMethod.Put, Save, Json())).Code == 405 && (await a.Send(HttpMethod.Delete, Save, sendOrigin: true)).Code == 405, "POST以外は405");
        Check(Diff(cb, await Counts(h)) == "" && pb == await PresetFp(h), "境界で拒否された要求は何も書かない");

        // ---- ルート：EventPartDefinitions を書く入口が無い／プリセット保存の入口は1つだけ ------------------------------------------------
        var routes = ((IEndpointRouteBuilder)h.App).DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()
            .Select(e => (Pattern: e.RoutePattern.RawText ?? "", Methods: string.Join(",", e.Metadata.OfType<HttpMethodMetadata>().SelectMany(m => m.HttpMethods)))).ToList();
        var writers = routes.Where(r => r.Methods.Contains("POST") || r.Methods.Contains("PUT") || r.Methods.Contains("PATCH") || r.Methods.Contains("DELETE")).Select(r => r.Pattern).Where(p => p.StartsWith("/api/ui/")).ToList();
        Check(!writers.Any(p => p.Contains("part", StringComparison.OrdinalIgnoreCase) && p != Save && !p.Contains("/part-exception-requests", StringComparison.Ordinal) || p.Contains("definition", StringComparison.OrdinalIgnoreCase)), "パート・定義を書く書込みルートは /api/ui/part-presets だけ（兼務の例外の申請は枠・定義を書かない。イベント内の定義を書換えるルートは無い）");
        Check(routes.Count(r => r.Pattern == Save) == 1 && routes.Single(r => r.Pattern == Save).Methods == "POST", "プリセット保存は POST 1本だけ（読取は既存の作成用 editor を再利用）");
        Check(routes.Count(r => r.Pattern == Editor) == 1, "既存の作成用 editor は1本のまま");
        // 読取は既存の応答キーのまま。
        var editorJson = (await a.Get(Editor)).Json();
        Check(editorJson.EnumerateObject().Select(p => p.Name).Order().SequenceEqual(["presets", "version"]) && editorJson.GetProperty("presets").EnumerateArray().All(p => p.EnumerateObject().Select(x => x.Name).Order().SequenceEqual(["category", "id", "name"])), "editor の応答キー集合は変更しない");
    }

    // ---- 流量制限（ユーザー別・IP別） ----------------------------------------------------------------------------
    public static async Task RunLimitsAsync()
    {
        await using (var limited = await Harness.StartAsync(o => o.PartPresetSaveUserPermitLimit = 3))
        {
            var (c, _) = await limited.Login(await limited.SeedUser("pr-limit", admin: true));
            var codes = new List<int>();
            for (var i = 0; i < 5; i++) { var cur = await Now(c); codes.Add((await c.Post(Save, Req(cur.Version, cur.Same()))).Code); }
            Check(codes.Take(3).All(x => x == 200) && codes.Skip(3).All(x => x == 429), "ユーザー別の保存の流量制限（4回目から429）");
            Check((await c.Get(Editor)).Code == 200, "保存の制限は編集用読取を巻き込まない");
        }
        await using (var limited = await Harness.StartAsync(o => o.IpPermitLimit = 3))
        {
            var (c, _) = await limited.Login(await limited.SeedUser("pr-iplimit", admin: true));
            var cur = await Now(c); // 1回目（IP別の枠を使う）
            var codes = new List<int>();
            for (var i = 0; i < 3; i++) codes.Add((await c.Post(Save, Req(cur.Version, cur.Same()))).Code);
            Check(codes.Take(2).All(x => x == 200) && codes.Skip(2).All(x => x == 429), "IP別の流量制限（枠を超えると429）");
        }
    }
}
