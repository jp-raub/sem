using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static Checks;

/// <summary>担当管理者（または全体管理者）によるタイムテーブル取込のプレビューAPI（POST .../timetable/import/preview。WP21 PR①）の検査。実HTTP経路・合成DB・偽の時計。プレビューはDBへ書かない。</summary>
static class ImportChecks
{
    const string Sentinel = "SENTINEL-IMPORT-7d2e";
    const string Start = "2031-01-02T13:00:30.123+09:00";
    const string Header = "Kind,Title,Artist,Duration,Prep,Parts\n";

    static string Path(string id) => $"/api/ui/events/{id}/timetable/import/preview";
    static Task<Resp> Prev(Client c, string id, string csv) => c.Post(Path(id), new { csv });
    static string Code(Resp r) => r.Json().TryGetProperty("code", out var c) ? c.GetString()! : "";
    static string Reason(Resp r) => r.Json().TryGetProperty("reason", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString()! : "";
    static JsonElement[] Rows(Resp r) => r.Json().GetProperty("rows").EnumerateArray().ToArray();
    static string St(JsonElement row) => row.GetProperty("status").GetString()!;
    static string RowCode(JsonElement row) => row.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString()! : "";
    static string[] Statuses(Resp r) => Rows(r).Select(St).ToArray();
    static string[] Codes(Resp r) => Rows(r).Select(RowCode).ToArray();

    // 全テーブルの全行の内容ハッシュ（行の順序に依存しない）。プレビューがDBを1行も変えないことの検査に使う。
    static string DbHash(Harness h)
    {
        using var connection = new SqliteConnection($"Data Source={h.DbPath};Mode=ReadOnly;Pooling=False");
        connection.Open();
        var tables = new List<string>();
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name";
            using var r = cmd.ExecuteReader(); while (r.Read()) tables.Add(r.GetString(0));
        }
        var sb = new StringBuilder();
        foreach (var t in tables)
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = $"SELECT * FROM \"{t}\"";
            using var r = cmd.ExecuteReader();
            var lines = new List<string>();
            while (r.Read())
            {
                var cells = new string[r.FieldCount];
                for (var i = 0; i < r.FieldCount; i++) cells[i] = r.IsDBNull(i) ? "\u0001null" : r.GetValue(i) is byte[] b ? Convert.ToHexString(b) : Convert.ToString(r.GetValue(i), System.Globalization.CultureInfo.InvariantCulture)!;
                lines.Add(string.Join("\u001f", cells));
            }
            lines.Sort(StringComparer.Ordinal);
            sb.Append(t).Append('\u001e').Append(lines.Count).Append('\u001e').Append(string.Join("\u001e", lines)).Append('\n');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    // 既存：曲「既存曲／既存歌手」・進行「既存転換」。定義：Vo・Gt・Ba・Dr・Dup×2（同名）・Del（削除済み）。開始は未来（有効フェーズ＝Hidden）。
    static async Task Seed(Harness h, string id, Action<SessionEvent>? change = null, params Seed[] admins)
    {
        await h.Db(async d =>
        {
            var e = new SessionEvent
            {
                Id = id, Title = "合成の取込 " + id, Location = "合成会場", Icon = "🎵", Description = "合成", DescriptionFormat = "text", AnnouncementMessage = "合成",
                ScheduledDate = Start, PhaseKind = "Hidden", ManualPhaseOverride = false, ImportHistoryKnown = true, HasEverRegistrationPhase = false, CreatedAt = "2026-01-01T00:00:00.000Z", RowVersion = 3,
                DefaultPrepSeconds = 600,
                Phases =
                [
                    new EventPhase { Id = id + ":hidden", EventId = id, Kind = "Hidden", Name = "非表示", MaxPicks = 0, IsActive = true, SortOrder = 0 },
                    new EventPhase { Id = id + ":view", EventId = id, Kind = "View", Name = "閲覧", MaxPicks = 0, IsActive = false, SortOrder = 1 }
                ],
                Admins = admins.Select(a => new EventAdmin { EventId = id, UserId = a.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }).ToList()
            };
            change?.Invoke(e);
            d.SessionEvents.Add(e);
            await d.SaveChangesAsync();
            EventPartDefinition Def(string n, string name, int sort, bool deleted = false) =>
                new() { Id = id + ":" + n, EventId = id, Name = name, NormalizedName = name.ToUpperInvariant() + (n.StartsWith("dup") ? n : ""), Category = "Play", SortOrder = sort, DeletedAt = deleted ? "2026-02-01T00:00:00.000Z" : null };
            d.EventPartDefinitions.AddRange(Def("vo", "Vo", 0), Def("gt", "Gt", 1), Def("ba", "Ba", 2), Def("dr", "Dr", 3), Def("dup1", "Dup", 4), Def("dup2", "Dup", 5), Def("del", "Del", 6, true));
            await d.SaveChangesAsync();
            d.Songs.Add(new Song { Id = id + ":s1", EventId = id, Title = "既存曲", Artist = "既存歌手", PerformanceSeconds = 200, PrepSeconds = null, SortOrder = 0 });
            await d.SaveChangesAsync();
            d.TimeParts.AddRange(new TimePart { Id = id + ":p1", EventId = id, Kind = "Song", SongId = id + ":s1", SortOrder = 0 },
                new TimePart { Id = id + ":t1", EventId = id, Kind = "Transition", Name = "既存転換", DurationSeconds = 60, SortOrder = 1 });
            await d.SaveChangesAsync();
            d.SongParts.Add(new SongPart { Id = id + ":sp1", EventId = id, SongId = id + ":s1", PartDefinitionId = id + ":vo" });
            await d.SaveChangesAsync();
        });
    }

    static string Many(int n, string prefix = "曲") => string.Concat(Enumerable.Range(1, n).Select(i => $"Song,{prefix}{i},A,3:00,,Vo\n"));

    public static async Task RunAsync(Harness h)
    {
        var admin = await h.SeedUser("im-admin", admin: true);
        var manager = await h.SeedUser("im-manager");
        var other = await h.SeedUser("im-other");
        var general = await h.SeedUser("im-general");
        var assignee = await h.SeedUser("im-assignee");
        const string E1 = "im-e1", E2 = "im-e2";
        await Seed(h, E1, null, manager);
        await Seed(h, E2, null, other);
        var anon = h.NewClient();
        var (m, _) = await h.Login(manager);
        var (a, _) = await h.Login(admin);
        var (o, _) = await h.Login(other);
        var (g, _) = await h.Login(general);
        var logsBefore = h.Logs.Lines.Count;

        // ---- 認証・権限 ----------------------------------------------------------------------------------
        Check((await Prev(anon, E1, Header)).Code == 401, "未認証は401");
        foreach (var kind in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            Check((await limited.Get($"/test/limited-cookie/{kind}/{manager.Id}")).Code == 200, "限定Cookie準備 " + kind);
            limited.ResetCsrf();
            Check((await Prev(limited, E1, Header)).Code == 403, "限定Cookie(" + kind + ")は403（担当管理者のIDでも）");
        }
        var rvSeed = await h.SeedUser("im-revoked", admin: true); var (rv, rvSession) = await h.Login(rvSeed);
        Check((await Prev(rv, E1, Header + "Song,a,,1:00,,Vo\n")).Code == 200, "（前提）通常セッションの全体管理者は200");
        await h.Db(async d => { d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = Sem.Authentication.AuthenticationSession.Hash(rvSession), UserId = rvSeed.Id, RevokedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
        rv.ResetCsrf(); var rvr = await Prev(rv, E1, Header); Check(rvr.Code == 401, "失効後は401 実際 " + rvr.Code + rvr.Body);
        var stamp = await h.SeedUser("im-stamp", admin: true); var (stampClient, _) = await h.Login(stamp);
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == stamp.Id); u.SecurityStamp = "changed"; await d.SaveChangesAsync(); });
        Check((await Prev(stampClient, E1, Header)).Code == 401, "SecurityStamp変更後は401");
        var sus = await h.SeedUser("im-suspended-admin", admin: true); var (susClient, _) = await h.Login(sus);
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == sus.Id); u.Enabled = false; await d.SaveChangesAsync(); });
        Check((await Prev(susClient, E1, Header)).Code == 401, "停止中の全体管理者は401");
        var csvOk = Header + "Song,新曲,歌手,4:30,0:30,Vo|Gt\n";
        Check((await Prev(m, E1, csvOk)).Code == 200 && (await Prev(a, E1, csvOk)).Code == 200 && (await Prev(a, E2, csvOk)).Code == 200, "担当管理者・全体管理者は200（全体管理者は担当外のイベントでも）");
        await h.Db(async d => { d.EventAdmins.Remove(await d.EventAdmins.SingleAsync(x => x.EventId == E1 && x.UserId == manager.Id)); await d.SaveChangesAsync(); });
        var removed = await Prev(m, E1, csvOk);
        await h.Db(async d => { d.EventAdmins.Add(new EventAdmin { EventId = E1, UserId = manager.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }); await d.SaveChangesAsync(); });
        var nf = new[] { await Prev(o, E1, csvOk), await Prev(g, E1, csvOk), removed, await Prev(m, "im-unknown", csvOk), await Prev(o, E1, "{壊れた"), await Prev(g, E1, new string('x', 10)) };
        Check(nf.All(r => r.Code == 404) && nf.Select(r => r.Body).Distinct().Count() == 1 && nf.Select(r => r.Headers).Distinct().Count() == 1,
            "他イベントの管理者・一般利用者・権限の外れた管理者・不明IDは同じ404（本文・ヘッダーも同一。形式不正でも検査結果の400を返さない）");
        var nfInvalid = await o.Post(Path(E1), new { csv = 5 });
        Check(nfInvalid.Code == 404 && nfInvalid.Body == nf[0].Body, "権限の確認は入力検査（400）より先");
        Check(nf[0].Headers.Contains("no-store", StringComparison.OrdinalIgnoreCase) && (await Prev(m, E1, csvOk)).Headers.Contains("no-store", StringComparison.OrdinalIgnoreCase), "Cache-Control: no-store");

        // ---- 境界（CSRF・Origin・Content-Type・本文上限・クエリ） ----------------------------------------------
        var body = JsonSerializer.Serialize(new { csv = csvOk });
        Check((await m.Send(HttpMethod.Post, Path(E1), body, csrfHeader: false)).Code == 400, "CSRFトークンなしは400");
        Check((await m.Send(HttpMethod.Post, Path(E1), body, csrfOverride: "broken-token")).Code == 400, "CSRFトークン不正は400");
        Check((await m.Send(HttpMethod.Post, Path(E1), body, origin: "https://evil.example")).Code == 403 && (await m.Send(HttpMethod.Post, Path(E1), body, sendOrigin: false)).Code == 403, "Origin違い・なしは403");
        Check((await m.Send(HttpMethod.Post, Path(E1), body, contentType: "text/plain")).Code == 415, "Content-Type違いは415");
        Check((await m.Send(HttpMethod.Post, Path(E1) + "?x=1", body)).Code == 400, "クエリ文字列は400");
        Check((await m.Send(HttpMethod.Post, Path(E1), new string('x', EventTimetableImportEndpoints.BodyLimit + 1))).Code == 413, "本文2MiB超は413");
        Check((await m.Get(Path(E1))).Code is 404 or 405, "GETはプレビューAPIへ届かない（405または404）");
        foreach (var raw in new[] { "{", "[]", "null", "\"x\"", "{\"csv\":null}", "{\"csv\":5}", "{\"csv\":\"a\",\"x\":1}", "{}", "{\"csv\":\"a\",\"csv\":\"b\"}", "{\"CSV\":\"a\"}" })
        {
            var r = await m.Send(HttpMethod.Post, Path(E1), raw);
            Check(r.Code == 400 && Code(r) == "body", "本文の形式不正は400 body: " + raw);
        }

        // ここから先は、プレビュー以外の書込みを行わない（末尾で全テーブルの不変を確認する）
        var hash0 = DbHash(h);
        var audits0 = await h.Db(d => d.Audits.CountAsync());
        var logsBefore2 = h.Logs.Lines.Count;

        // ---- 書式 -------------------------------------------------------------------------------------------
        var f = await Prev(m, E1, "\uFEFFKind,Title,Artist,Duration,Prep,Parts\r\nSong,\"曲,カンマ\",\"歌\"\"手\"\"\",1:02:03,,Vo | Gt\r\nTransition,休憩,,10:00,,\r\n\r\nSong,\"別曲\",,0:01,0:00,Dr\r\n");
        var fr = Rows(f);
        Check(f.Code == 200 && fr.Length == 3 && Statuses(f).All(x => x == "add") && f.Json().GetProperty("applicable").GetBoolean(), "BOM・CRLF・引用符・空行・h:mm:ssを受理（空行は飛ばす）");
        var add0 = fr[0].GetProperty("add");
        Check(add0.GetProperty("title").GetString() == "曲,カンマ" && add0.GetProperty("artist").GetString() == "歌\"手\"" && add0.GetProperty("performanceSeconds").GetInt32() == 3723 &&
            add0.GetProperty("prepSeconds").ValueKind == JsonValueKind.Null && add0.GetProperty("parts").GetArrayLength() == 2 && add0.GetProperty("parts")[0].GetString() == E1 + ":vo", "引用符・カンマ・h:mm:ss・Prep空＝null・パートID");
        Check(fr[1].GetProperty("add").GetProperty("kind").GetString() == "Transition" && fr[1].GetProperty("add").GetProperty("durationSeconds").GetInt32() == 600 && fr[2].GetProperty("add").GetProperty("prepSeconds").GetInt32() == 0 &&
            fr[2].GetProperty("add").GetProperty("performanceSeconds").GetInt32() == 1, "進行の所要・Prep 0:00＝0（nullとは別）・演奏1秒");
        Check(fr.Select(r => r.GetProperty("line").GetInt32()).SequenceEqual([2, 3, 5]), "行番号は元の行（空行を数える）");
        Check(f.Json().GetProperty("summary").GetProperty("add").GetInt32() == 3 && f.Json().GetProperty("timetableVersion").GetString()!.Length == 64, "要約・版");
        var multi = await Prev(m, E1, Header + "Song,\"改行\nのある曲\",,1:00,,Vo\nSong,次の曲,,1:00,,Vo\n");
        Check(Codes(multi).SequenceEqual(["title", ""]) && Rows(multi)[1].GetProperty("line").GetInt32() == 4, "セル内改行は読めるが曲名の改行は拒否。次の行番号は物理行");
        Check(Statuses(await Prev(m, E1, Header + "Song,a,,4:30,,Vo\n")).SequenceEqual(["add"]) && Statuses(await Prev(m, E1, Header + "Song,a,,4:30,,Vo")).SequenceEqual(["add"]), "末尾の改行なしも可");
        var noParts = await Prev(m, E1, "Title,Duration,Kind\nb,3:00,Song\n");
        Check(Statuses(noParts).SequenceEqual(["error"]) && Codes(noParts).SequenceEqual(["parts"]), "列の順序は自由。曲は Parts 列がなければ parts エラー");
        var okSkip = await Prev(m, E1, "Title,Duration,Kind\nb,3:00,Transition\n");
        Check(Statuses(okSkip).SequenceEqual(["add"]), "進行は Title・Duration・Kind だけで足りる");
        Check(Statuses(await Prev(m, E1, Header + "Song,a,,4:30,,Vo\nSong,b,,4:30,,Vo\n")).Length == 2, "LFだけでも可");
        var formula = await Prev(m, E1, Header + "Song,=1+1,@x,3:00,,Vo\nTransition,+休憩,,0:00,,\n");
        Check(Statuses(formula).SequenceEqual(["add", "add"]) && Rows(formula)[0].GetProperty("add").GetProperty("title").GetString() == "=1+1" && Rows(formula)[0].GetProperty("add").GetProperty("artist").GetString() == "@x" &&
            Rows(formula)[1].GetProperty("add").GetProperty("durationSeconds").GetInt32() == 0, "先頭の = + - @ は書き換えない。進行の所要0:00は可");

        // ---- スキップ ---------------------------------------------------------------------------------------
        var sk = await Prev(m, E1, Header + "Song,既存曲,既存歌手,3:00,,Vo\nTransition,既存転換,,1:00,,\nSong,新規,x,3:00,,Vo\nSong,新規,x,5:00,,Gt\nSong,新規,y,3:00,,Vo\nTransition,新規,,1:00,,\nTransition,新規,,2:00,,\nSong,既存曲,別の歌手,3:00,,Vo\n");
        Check(Statuses(sk).SequenceEqual(["skip-existing", "skip-existing", "add", "skip-existing", "add", "add", "skip-existing", "add"]) && sk.Json().GetProperty("summary").GetProperty("skip").GetInt32() == 4,
            "既存重複・CSV内重複は skip-existing。曲は曲名＋アーティスト、進行は名前（曲と進行は別）");
        var sa = await Prev(m, E1, "Kind,Title,Artist,Duration,Prep,Parts,Assignee\nSong,担当あり,,3:00,,Vo,誰か\nSong,担当空,,3:00,,Vo,\nSong,担当あり2,,3:00,,Vo, \n");
        Check(Statuses(sa).SequenceEqual(["skip-assignee", "add", "add"]), "担当者列に値がある行は skip-assignee（空は通常）");
        foreach (var name in new[] { "Assigned", "UserId", "UserToken", "担当者", "assignedUserId" })
            Check(Statuses(await Prev(m, E1, $"Kind,Title,Duration,Parts,{name}\nSong,s,3:00,Vo,x\n")).SequenceEqual(["skip-assignee"]), "担当者系の列名 " + name);
        var sa2 = await Prev(m, E1, "Kind,Title,Duration,Parts,Assignee\nSong,s,bad,Vo,x\n");
        Check(Codes(sa2).SequenceEqual(["duration"]), "担当者列があっても Kind・Title・Duration の誤りは error");

        // ---- 行のエラー --------------------------------------------------------------------------------------
        var longTitle = new string('あ', 200);
        var er = await Prev(m, E1, Header +
            "Song,a\n" +                                   // columns
            "song,a,,3:00,,Vo\n" +                         // kind（大文字小文字区別）
            "Song, ,,3:00,,Vo\n" +                         // title
            $"Song,{new string('あ', 201)},,3:00,,Vo\n" +  // title 長すぎ
            $"Song,t,{new string('x', 201)},3:00,,Vo\n" +  // artist
            "Song,t,,0:00,,Vo\n" +                         // duration（曲は1秒以上）
            "Song,t,,3,,Vo\n" +                            // duration 書式
            "Song,t,,3:60,,Vo\n" +                         // duration 秒
            "Song,t,,24:00:01,,Vo\n" +                     // duration 上限
            "Song,t,,3:00,x,Vo\n" +                        // prep
            "Song,t,,3:00,24:00:01,Vo\n" +                 // prep 上限
            "Song,t,,3:00,,\n" +                           // parts なし
            "Song,t,,3:00,,Zz\n" +                         // parts 不明
            "Song,t,,3:00,,vo\n" +                         // parts 大文字小文字
            "Song,t,,3:00,,Vo|Vo\n" +                      // parts 重複
            "Song,t,,3:00,,Dup\n" +                        // parts 同名定義が複数
            "Song,t,,3:00,,Del\n" +                        // parts 削除済み定義
            "Song,t,,3:00,,Vo||\n" +                       // 空要素は無視（Voのみ）
            "Transition,t,,24:00:00,,\n" +                 // 進行は86400秒まで可
            "Transition,t2,,24:00:01,,\n" +                // 進行 上限超え
            $"Song,{longTitle},,24:00:00,24:00:00,Vo\n" +  // 上限ちょうど
            "Song,t3,,3:00,,Vo,extra\n");                  // columns（余り）
        Check(Codes(er).SequenceEqual(["columns", "kind", "title", "title", "artist", "duration", "duration", "duration", "duration", "prep", "prep", "parts", "parts", "parts", "parts", "parts", "parts", "", "", "duration", "", "columns"]) &&
            Statuses(er).Count(x => x == "error") == 19 && !er.Json().GetProperty("applicable").GetBoolean() && er.Json().GetProperty("summary").GetProperty("error").GetInt32() == 19,
            "行エラーの固定コード（columns・kind・title・artist・duration・prep・parts）と上限ちょうどの受理: " + string.Join(",", Codes(er)));
        Check(Rows(er)[0].GetProperty("kind").ValueKind == JsonValueKind.Null && Rows(er)[1].GetProperty("kind").ValueKind == JsonValueKind.Null && Rows(er)[5].GetProperty("kind").GetString() == "Song" &&
            Rows(er)[5].GetProperty("add").ValueKind == JsonValueKind.Null, "エラー行は add なし。kind は有効なときだけ");
        Check(Statuses(await Prev(m, E1, Header + "Song,a,,3:00,,Vo\nSong,b,,x,,Vo\n")).SequenceEqual(["add", "error"]) && !(await Prev(m, E1, Header + "Song,a,,3:00,,Vo\nSong,b,,x,,Vo\n")).Json().GetProperty("applicable").GetBoolean(), "エラーが1件でもあれば applicable=false（部分適用なし）");
        var empty = await Prev(m, E1, Header + "Song,既存曲,既存歌手,3:00,,Vo\n");
        Check(empty.Code == 200 && !empty.Json().GetProperty("applicable").GetBoolean() && empty.Json().GetProperty("summary").GetProperty("add").GetInt32() == 0, "追加が0件なら applicable=false");

        // ---- 形式（400）と上限 -----------------------------------------------------------------------------------
        async Task Bad(string csv, string code, string label)
        {
            var r = await Prev(m, E1, csv);
            Check(r.Code == 400 && Code(r) == code, $"{label}: 400 {code}（実際 {r.Code} {Code(r)}）");
        }
        await Bad("", "header", "空のCSV");
        await Bad("   \n\n", "header", "空白だけのCSV");
        await Bad(Header, "rows", "ヘッダーだけ");
        await Bad("Kind,Title\nSong,a\n", "header", "必須列（Duration）なし");
        await Bad("Title,Duration\nSong,a\n", "header", "必須列（Kind）なし");
        await Bad("Kind,Title,Duration,Title\nSong,a,1:00,b\n", "header", "列名の重複");
        await Bad("kind,title,duration\nSong,a,1:00\n", "header", "列名は大文字小文字を区別する");
        await Bad(Header + "Song,\"a,,3:00,,Vo\n", "csv", "引用符が閉じていない");
        await Bad(Header + "Song,a\"b,,3:00,,Vo\n", "csv", "セルの途中の引用符");
        await Bad(Header + "Song,\"a\"b,,3:00,,Vo\n", "csv", "閉じ引用符の直後の文字");
        await Bad(Header + "Song, \"a\",,3:00,,Vo\n", "csv", "空白の後の引用符");
        await Bad("Kind,Title,Duration\u0000\n", "encoding", "NUL");
        await Bad("Kind,Title,Duration\n" + "Song,\uFFFD,1:00\n", "encoding", "U+FFFD");
        var lone = await m.Send(HttpMethod.Post, Path(E1), "{\"csv\":\"Kind,Title,Duration\\nSong,\\ud800,1:00\\n\"}");
        Check(lone.Code == 400 && Code(lone) == "encoding", "孤立サロゲートは400 encoding");
        var loneLow = await m.Send(HttpMethod.Post, Path(E1), "{\"csv\":\"\\udc00\"}");
        Check(loneLow.Code == 400 && Code(loneLow) == "encoding", "孤立した下位サロゲートも400 encoding");
        var pair = await Prev(m, E1, Header + "Song,😀曲,,1:00,,Vo\n");
        Check(pair.Code == 200 && Rows(pair)[0].GetProperty("title").GetString() == "😀曲", "正しいサロゲートペアは受理");
        Check(Statuses(await Prev(m, E1, Header + "Song,タブ\tあり,,1:00,,Vo\n")).SequenceEqual(["error"]) && Codes(await Prev(m, E1, Header + "Song,タブ\tあり,,1:00,,Vo\n"))[0] == "title", "制御文字を含む曲名は title エラー");

        // 1MiB（UTF-8）の境界：ちょうどは受理、1バイト超は size
        var baseCsv = Header + "Song,a,,1:00,,Vo\n";
        var exact = baseCsv + new string('\n', 1024 * 1024 - Encoding.UTF8.GetByteCount(baseCsv));
        Check(Encoding.UTF8.GetByteCount(exact) == 1024 * 1024 && (await Prev(m, E1, exact)).Code == 200, "UTF-8で1MiBちょうどは受理");
        await Bad(exact + "\n", "size", "1MiB+1バイト");
        var wide = JsonSerializer.Serialize(new { csv = Header + new string('あ', 400_000) }, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        var wideR = await m.Send(HttpMethod.Post, Path(E1), wide);
        Check(wideR.Code == 400 && Code(wideR) == "size", "多バイト文字で1MiB超（文字数は未満）は400 size（実際 " + wideR.Code + "）");
        // 行数・列数・セル
        var r300 = await Prev(m, E1, Header + Many(297));
        Check(r300.Code == 200 && Statuses(r300).Length == 297 && r300.Json().GetProperty("applicable").GetBoolean(), "既存2行＋297行追加＝299行は applicable");
        var r300b = await Prev(m, E1, Header + Many(298));
        Check(r300b.Code == 200 && r300b.Json().GetProperty("applicable").GetBoolean(), "既存2行＋298行追加＝ちょうど300行は applicable");
        var r301 = await Prev(m, E1, Header + Many(299));
        Check(r301.Code == 200 && !r301.Json().GetProperty("applicable").GetBoolean() && r301.Json().GetProperty("summary").GetProperty("add").GetInt32() == 299 && Codes(r301).All(x => x == ""), "既存＋追加が301行なら applicable=false（行は読める）");
        var rows300 = await Prev(m, E1, Header + Many(300));
        Check(rows300.Code == 200 && Statuses(rows300).Length == 300 && !rows300.Json().GetProperty("applicable").GetBoolean(), "データ行300は読める（既存と合わせて300超なので applicable=false）");
        await Bad(Header + Many(301), "rows", "データ行301");
        await Bad(Header + new string('\n', 5000) + Many(301), "rows", "空行を挟んでもデータ行301");
        var cols20 = string.Join(",", Enumerable.Range(1, 16).Select(i => "C" + i));
        var c20 = await Prev(m, E1, $"Kind,Title,Duration,Parts,{cols20}\nSong,a,1:00,Vo,{string.Join(",", Enumerable.Repeat("x", 16))}\n");
        Check(c20.Code == 200 && Statuses(c20).SequenceEqual(["add"]), "20列は受理（未知の列は無視）");
        await Bad($"Kind,Title,Duration,Parts,{cols20},C17\nSong,a,1:00,Vo,{string.Join(",", Enumerable.Repeat("x", 17))}\n", "rows", "21列");
        var cell1000 = await Prev(m, E1, $"Kind,Title,Duration,Parts,Note\nSong,a,1:00,Vo,{new string('n', 1000)}\n");
        Check(cell1000.Code == 200 && Statuses(cell1000).SequenceEqual(["add"]), "セル1000字は受理");
        await Bad($"Kind,Title,Duration,Parts,Note\nSong,a,1:00,Vo,{new string('n', 1001)}\n", "rows", "セル1001字");
        await Bad($"Kind,Title,Duration,Parts,Note\nSong,a,1:00,Vo,\"{new string('n', 1001)}\"\n", "rows", "引用符つきのセル1001字");
        var t200 = await Prev(m, E1, Header + $"Song,{new string('あ', 200)},{new string('い', 200)},1:00,,Vo\n");
        Check(Statuses(t200).SequenceEqual(["add"]), "曲名200字・アーティスト200字は受理");

        // ---- パート対応（定義名の完全一致） ---------------------------------------------------------------------------
        var pt = await Prev(m, E1, Header + "Song,p1,,1:00,,Dr|Vo|Gt\nSong,p2,,1:00,,  Ba  \n");
        Check(Statuses(pt).SequenceEqual(["add", "add"]) && Rows(pt)[0].GetProperty("add").GetProperty("parts").EnumerateArray().Select(x => x.GetString()).SequenceEqual([E1 + ":dr", E1 + ":vo", E1 + ":gt"]) &&
            Rows(pt)[1].GetProperty("add").GetProperty("parts")[0].GetString() == E1 + ":ba", "パートは名前の完全一致（trim後）で定義IDへ。指定順を保つ");

        // ---- DBは変わらない・ログと監査に入力値が出ない ---------------------------------------------------------------
        var sent = await Prev(m, E1, Header + $"Song,{Sentinel},{Sentinel},bad,,{Sentinel}\nSong,{Sentinel}b,,3:00,x,Vo\n");
        var sentBad = await Prev(m, E1, Header + $"Song,\"{Sentinel}\n");
        var sentHeader = await Prev(m, E1, $"Kind,{Sentinel},{Sentinel}\nSong,1,2\n");
        var sentEnc = await Prev(m, E1, $"{Sentinel}\u0000");
        Check(sent.Code == 200 && sentBad.Code == 400 && sentHeader.Code == 400 && sentEnc.Code == 400 && !sentBad.Body.Contains(Sentinel) && !sentHeader.Body.Contains(Sentinel) && !sentEnc.Body.Contains(Sentinel), "エラー応答（400）に入力値を含めない");
        Check(!(await Prev(m, E1, Header + $"Song,{Sentinel},{Sentinel},bad,,Vo\n")).Json().GetProperty("rows")[0].GetRawText().Contains("bad"), "行エラーに入力値（不正な時間など）を含めない");
        Check(DbHash(h) == hash0, "プレビューの全呼出しの後も、全テーブルの全行が不変（Auditsを含む）");
        Check(await h.Db(d => d.Audits.CountAsync()) == audits0, "Auditsを書かない");
        var logText = string.Join("\n", h.Logs.Lines.Skip(logsBefore2));
        Check(!logText.Contains(Sentinel) && !logText.Contains("既存曲") && !logText.Contains("新曲"), "ログに入力値・CSVの内容が出ない");
    }

    // ---- 取込資格 ----------------------------------------------------------------------------------------------
    // 各条件ごとに、条件を満たさない状態では200、満たす状態では 409 importNotAllowed（reason）になること。応答に条件の詳細は含めない。
    public static async Task RunEligibilityAsync(Harness h)
    {
        var manager = await h.SeedUser("im2-manager");
        var admin = await h.SeedUser("im2-admin", admin: true);
        var user = await h.SeedUser("im2-user");
        var (m, _) = await h.Login(manager);
        var now = h.Clock.Now;
        await Seed(h, "im2-holder", null, manager); // ReceptionOperations の外部キー用（この行は他イベントの受付。検査対象のイベントには数えられない）
        string Iso(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);
        var csv = Header + "Song,eligible,,3:00,,Vo\n";
        var n = 0;
        string Next() => "im2-case-" + (n + 1);
        async Task<string> Case(Action<SessionEvent>? change, Func<ApplicationDbContext, string, Task>? after = null)
        {
            var id = "im2-case-" + (++n);
            await Seed(h, id, change, manager);
            if (after is not null) await h.Db(d => after(d, id));
            return id;
        }
        async Task Allowed(string id, string label)
        {
            var hash = DbHash(h); var r = await Prev(m, id, csv);
            Check(r.Code == 200 && Statuses(r).SequenceEqual(["add"]) && DbHash(h) == hash, "取込可: " + label + $"（実際 {r.Code} {Code(r)}）");
        }
        async Task Denied(string id, string reason, string label)
        {
            var hash = DbHash(h); var r = await Prev(m, id, csv);
            Check(r.Code == 409 && Code(r) == "importNotAllowed" && Reason(r) == reason && DbHash(h) == hash, $"取込不可（{reason}）: " + label + $"（実際 {r.Code} {Code(r)} {Reason(r)}）");
            Check(!r.Body.Contains("Custom") && !r.Body.Contains("Audit") && !r.Body.Contains("SongPart") && !r.Body.Contains(id), "409に条件の詳細・IDを含めない: " + label);
        }
        EventPhase Custom(string id, string name, int max, string? on, string? off, bool deleted = false, bool active = false) =>
            new() { Id = id + ":" + name, EventId = id, Kind = "Custom", Name = name, MaxPicks = max, ActivateAt = on, DeactivateAt = off, IsActive = active, SortOrder = 5, DeletedAt = deleted ? "2026-02-01T00:00:00.000Z" : null };

        await Allowed(await Case(null), "基準（Hidden・履歴なし）");

        // 履歴：ImportHistoryKnown・HasEverRegistrationPhase
        await Denied(await Case(e => e.ImportHistoryKnown = false), "history", "ImportHistoryKnown=false");
        await Denied(await Case(e => e.HasEverRegistrationPhase = true), "history", "HasEverRegistrationPhase=true");

        // 履歴：カスタムフェーズの有効化時刻（境界 ±1ms・削除済み・MaxPicks=0・期間）
        var k = Next();
        await Denied(await Case(e => e.Phases.Add(Custom(k, "c", 3, Iso(now), null))), "history", "ActivateAt＝現在（<= now）");
        k = Next();
        await Denied(await Case(e => e.Phases.Add(Custom(k, "c", 3, Iso(now.AddMilliseconds(-1)), null))), "history", "ActivateAt＝現在の1ms前");
        k = Next();
        await Allowed(await Case(e => e.Phases.Add(Custom(k, "c", 3, Iso(now.AddMilliseconds(1)), null))), "ActivateAt＝現在の1ms後（まだ有効化されていない）");
        k = Next();
        await Denied(await Case(e => e.Phases.Add(Custom(k, "c", 0, Iso(now.AddDays(-1)), Iso(now.AddDays(-1).AddMilliseconds(1))))), "history", "MaxPicks=0・終了済みでも有効化されたことがある");
        k = Next();
        await Denied(await Case(e => e.Phases.Add(Custom(k, "c", 3, Iso(now.AddDays(-2)), Iso(now.AddDays(-1)), deleted: true))), "history", "削除済みのカスタムフェーズ（終了済み）");
        k = Next();
        await Denied(await Case(e => e.Phases.Add(Custom(k, "c", 3, Iso(now.AddDays(-2)), null, deleted: true))), "history", "削除済みのカスタムフェーズ（終了なし）");
        k = Next();
        await Allowed(await Case(e => e.Phases.Add(Custom(k, "c", 3, Iso(now.AddDays(-2)), Iso(now.AddDays(-2)), deleted: true))), "削除済みで期間が不正（終了＝開始）なものは履歴に数えない");
        k = Next();
        await Allowed(await Case(e => e.Phases.Add(Custom(k, "c", 3, null, null))), "時刻の無いカスタムフェーズ");

        // 履歴：Audits の PhaseActivated（カスタムフェーズのIDだけ）
        k = Next();
        await Denied(await Case(e => e.Phases.Add(Custom(k, "c", 3, Iso(now.AddDays(5)), null)), async (d, id) =>
        { d.Audits.Add(new Audit { Id = "im2-audit-" + id, ActorId = manager.Id, Action = EventPhaseEditService.ActivatedAction, EntityId = id + ":c", At = 1 }); await d.SaveChangesAsync(); }), "history", "PhaseActivated の監査（カスタムフェーズ）");
        await Allowed(await Case(null, async (d, id) =>
        { d.Audits.Add(new Audit { Id = "im2-audit-" + id, ActorId = manager.Id, Action = EventPhaseEditService.ActivatedAction, EntityId = id + ":hidden", At = 1 }); await d.SaveChangesAsync(); }), "PhaseActivated の監査でもHiddenのIDは履歴に数えない");
        k = Next();
        await Allowed(await Case(e => e.Phases.Add(Custom(k, "c", 3, Iso(now.AddDays(5)), null)), async (d, id) =>
        { d.Audits.Add(new Audit { Id = "im2-audit-" + id, ActorId = manager.Id, Action = "PhaseEdited", EntityId = id + ":c", At = 1 }); await d.SaveChangesAsync(); }), "別の操作（PhaseEdited）の監査は履歴に数えない");

        // 履歴：登録・受付・参加者関連のテーブル（1件でも）
        async Task Table(string label, Func<ApplicationDbContext, string, Task> add)
        {
            var id = await Case(null);
            await Allowed(id, label + "（追加前）");
            try { await h.Db(async d => { await add(d, id); await d.SaveChangesAsync(); }); } catch (DbUpdateException ex) { throw new Exception("検査の準備失敗: " + label + " " + ex.InnerException?.Message); }
            await Denied(id, "history", label);
        }
        await Table("SongParts.AssignedUserId", async (d, id) => { var sp = await d.SongParts.SingleAsync(x => x.Id == id + ":sp1"); sp.AssignedUserId = user.Id; sp.PhaseId = id + ":view"; });
        await Table("EventSpectators", (d, id) => { d.EventSpectators.Add(new EventSpectator { EventId = id, UserId = user.Id, RegisteredAt = "2026-01-01T00:00:00.000Z", RegisteredBy = user.Id }); return Task.CompletedTask; });
        await Table("RegistrationOperations", (d, id) => { d.RegistrationOperations.Add(new RegistrationOperation { Id = "im2-op-" + id, EventId = id, ActorId = user.Id, SubjectId = user.Id, PhaseId = id + ":view", Kind = "Register", Reason = "", At = "2026-01-01T00:00:00.000Z", RequestHash = "h", ResultJson = "{}" }); return Task.CompletedTask; });
        await Table("EventParticipantStates", (d, id) => { d.EventParticipantStates.Add(new EventParticipantState { EventId = id, UserId = user.Id, RowVersion = 1 }); return Task.CompletedTask; });
        await Table("EventQuestionAnswers（設問経由）", (d, id) =>
        {
            d.EventQuestions.Add(new EventQuestion { Id = id + ":q1", EventId = id, Text = "合成の設問", Type = "YesNo", SortOrder = 0 });
            d.EventQuestionAnswers.Add(new EventQuestionAnswer { QuestionId = id + ":q1", UserId = user.Id, Value = "yes", UpdatedAt = "2026-01-01T00:00:00.000Z" });
            return Task.CompletedTask;
        });
        await Table("EventParticipantQrs", (d, id) => { d.EventParticipantQrs.Add(new EventParticipantQr { EventId = id, UserId = user.Id, RowVersion = 1, TokenHash = new string('a', 64), ProtectedToken = "pt" }); return Task.CompletedTask; });
        await Table("EventQrReads", (d, id) => { d.EventQrReads.Add(new EventQrRead { Id = "im2-read-" + id, EventId = id, UserId = user.Id, ActorId = manager.Id, TokenVersion = 1, At = "2026-01-01T00:00:00.000Z" }); return Task.CompletedTask; });
        await Table("EventQrOperations", (d, id) => { d.EventQrOperations.Add(new EventQrOperation { Id = "im2-qop-" + id, EventId = id, ActorId = manager.Id, Kind = "Issue", RequestHash = new string('b', 64), ResultJson = "{}" }); return Task.CompletedTask; });
        await Table("EventReceptions", (d, id) => { d.EventReceptions.Add(new EventReception { Id = "im2-rec-" + id, EventId = id, UserId = user.Id, At = "2026-01-01T00:00:00.000Z", ActorId = manager.Id }); return Task.CompletedTask; });
        await Table("EventReceptionStates", (d, id) => { d.EventReceptionStates.Add(new EventReceptionState { EventId = id, UserId = user.Id, RowVersion = 1 }); return Task.CompletedTask; });
        await Table("ReceptionOperations", (d, id) => { d.EventReceptions.Add(new EventReception { Id = "im2-rr-" + id, EventId = "im2-holder", UserId = user.Id, At = "2026-01-01T00:00:00.000Z", ActorId = manager.Id }); d.ReceptionOperations.Add(new ReceptionOperation { Id = "im2-rop-" + id, EventId = id, ActorId = manager.Id, RequestHash = new string('c', 64), ReceptionId = "im2-rr-" + id, Kind = "Complete", At = "2026-01-01T00:00:00.000Z" }); return Task.CompletedTask; });
        // 他イベントの行は数えない
        var mine = await Case(null); var theirs = await Case(null);
        await h.Db(async d => { d.EventSpectators.Add(new EventSpectator { EventId = theirs, UserId = user.Id, RegisteredAt = "2026-01-01T00:00:00.000Z", RegisteredBy = user.Id }); await d.SaveChangesAsync(); });
        await Allowed(mine, "他イベントの観覧者は数えない");

        // フェーズ：有効なフェーズが Hidden 以外なら phase（Hiddenへ戻せば可）
        await Denied(await Case(e => e.ScheduledDate = "2026-10-25T00:00:00.000Z"), "phase", "開始を過ぎて自動判定が View");
        await Denied(await Case(e => { e.ManualPhaseOverride = true; e.PhaseKind = "View"; e.Phases.Single(p => p.Kind == "Hidden").IsActive = false; e.Phases.Single(p => p.Kind == "View").IsActive = true; }), "phase", "手動でViewが有効");
        await Allowed(await Case(e => { e.ManualPhaseOverride = true; e.PhaseKind = "Hidden"; }), "手動でHiddenが有効");
        await Denied(await Case(e => { e.ManualPhaseOverride = true; e.Phases.Single(p => p.Kind == "Hidden").IsActive = false; }), "phase", "手動上書きで有効なフェーズが無い（判定不能）");
        await Denied(await Case(e => e.Phases.Remove(e.Phases.Single(p => p.Kind == "View"))), "phase", "有効フェーズを判定できない（Viewなし）");
        // 履歴が優先：開始後（View）でも履歴があれば history
        await Denied(await Case(e => { e.ScheduledDate = "2026-10-25T00:00:00.000Z"; e.HasEverRegistrationPhase = true; }), "history", "phase と history が重なれば history（永久不可を優先）");

        // 当日進行：最優先の409。履歴・フェーズの条件と重なっても progressStarted
        var ps = await Case(e => { e.ImportHistoryKnown = false; e.ScheduledDate = "2026-10-25T00:00:00.000Z"; });
        await h.Db(async d => { d.EventProgressStates.Add(new EventProgressState { EventId = ps, RowVersion = 1, SourceVersion = 1, PlanJson = "{}", CreatedAt = "2026-10-25T00:00:00.000Z" }); await d.SaveChangesAsync(); });
        var hashPs = DbHash(h); var rps = await Prev(m, ps, csv);
        Check(rps.Code == 409 && Code(rps) == "progressStarted" && Reason(rps) == "" && DbHash(h) == hashPs, "当日進行の開始（progressStarted）は履歴・フェーズより優先");
        var ps2 = await Case(null);
        await h.Db(async d => { d.EventProgressStates.Add(new EventProgressState { EventId = ps2, RowVersion = 1, SourceVersion = 1, PlanJson = "{}", CreatedAt = "2026-10-25T00:00:00.000Z" }); await d.SaveChangesAsync(); });
        var ps2r = await Prev(m, ps2, "壊れた\"");
        Check(ps2r.Code == 409 && Code(ps2r) == "progressStarted", "他に条件が無くても progressStarted。CSVの解析より先に判定");
        // 資格はCSVの解析より先（形式不正でも409）。size・encodingは資格より先（400）
        var hist = await Case(e => e.ImportHistoryKnown = false);
        Check((await Prev(m, hist, "壊れた\"")).Code == 409 && (await Prev(m, hist, "Kind,Title,Duration\u0000")).Code == 400 && (await Prev(m, hist, new string('x', 1024 * 1024 + 1))).Code == 400,
            "資格の409はCSVの解析（csv・header・rows）より先、size・encodingは資格より先");
        // 担当外は資格の判定より先に404
        var (u, _) = await h.Login(user);
        Check((await u.Post(Path(hist), new { csv })).Code == 404, "担当外は資格の409より先に404");
        var (a, _) = await h.Login(admin);
        Check((await Prev(a, hist, csv)).Code == 409 && (await Prev(a, "im2-case-1", csv)).Code == 200, "全体管理者にも同じ資格");
    }

    public static async Task RunLimitsAsync()
    {
        await using (var limited = await Harness.StartAsync(o => o.TimetableImportUserPermitLimit = 3))
        {
            var mgr = await limited.SeedUser("im-limit"); await Seed(limited, "lim-e", null, mgr);
            var (c, _) = await limited.Login(mgr);
            var codes = new List<int>();
            for (var i = 0; i < 5; i++) codes.Add((await Prev(c, "lim-e", Header + "Song,a,,1:00,,Vo\n")).Code);
            Check(codes.Take(3).All(x => x == 200) && codes.Skip(3).All(x => x == 429), "ユーザー別の取込プレビューの流量制限（4回目から429）");
            Check((await c.Get("/api/ui/events/lim-e/timetable/editor")).Code == 200, "取込の制限は編集用読取を巻き込まない");
        }
        await using (var limited = await Harness.StartAsync(o => o.IpPermitLimit = 2))
        {
            var mgr = await limited.SeedUser("im-iplimit"); await Seed(limited, "lim-e", null, mgr);
            var (c, _) = await limited.Login(mgr);
            var codes = new List<int>();
            for (var i = 0; i < 4; i++) codes.Add((await Prev(c, "lim-e", Header + "Song,a,,1:00,,Vo\n")).Code);
            Check(codes.Take(2).All(x => x == 200) && codes.Skip(2).All(x => x == 429), "IP別の取込プレビューの流量制限（3回目から429）");
        }
        Check(new EventAdminOptions().TimetableImportUserPermitLimit == 20, "ユーザー別の既定は20");
    }
}
