using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Hosting;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static Checks;

/// <summary>
/// ロールバックの実行（T57 PR③c：POST /api/ui/events/{id}/rollbacks。設計 EVENT-ROLLBACK-EXECUTE-DESIGN 4・6・7章）の検査。
/// 実HTTP経路・合成データ・一時SQLite・偽の時計・一時ディレクトリ・検査用の固定再認証（発行したchallengeだけを成功にする）だけ（実DB・実鍵・実volumeには触れない）。
/// 標準Identityの暗号検証（署名・UV・他人の鍵）は tests/Sem.Authentication.Checks（BoundActionReauthChecks）で確かめる。通知はPR⑤で、ここでは「未接続」の明示だけを確かめる。
/// </summary>
static partial class EventRollbackChecks
{
    const string E1 = "rb-e1", E2 = "rb-e2", E3 = "rb-e3";
    const string Sentinel = "SENTINEL-ROLLBACK-REASON-7c1f";
    static readonly List<string> Bodies = [];
    static string Op() => Guid.NewGuid().ToString();
    static string Code(Resp r) => r.Json().TryGetProperty("code", out var c) ? c.GetString()! : "";
    static string[] Keys(JsonElement e) => e.EnumerateObject().Select(x => x.Name).Order(StringComparer.Ordinal).ToArray();
    static string RbRoute(string id) => $"/api/ui/events/{id}/rollbacks";
    static string ReauthRoute(string id) => $"/api/ui/events/{id}/rollback-reauth-options";
    static string SnapRoute(string id) => $"/api/ui/events/{id}/snapshots";
    static string PreviewRoute(string id) => $"/api/ui/events/{id}/rollback-previews";

    // 対象15表の仕様（検査側の写し）。Soft＝論理削除列あり（余剰は DeletedAt が入る）／それ以外の余剰は物理削除。
    static readonly (string T, string[] K, string? V, bool Soft)[] Tables =
    [
        ("SessionEvents", ["Id"], "RowVersion", false), ("Phases", ["Id"], null, true), ("EventPartDefinitions", ["Id"], null, true), ("Songs", ["Id"], null, true), ("TimeParts", ["Id"], null, true),
        ("SongParts", ["Id"], "RowVersion", false), ("EventShorteningPolicies", ["EventId", "PartId", "Scope"], null, false), ("EventQuestions", ["Id"], null, true),
        ("EventQuestionAnswers", ["QuestionId", "UserId"], null, false), ("EventSpectators", ["EventId", "UserId"], null, false), ("EventParticipantStates", ["EventId", "UserId"], "RowVersion", false),
        ("EventComments", ["Id"], null, false), ("EventPushRules", ["EventId", "Kind"], "Version", false), ("EventHeaderImages", ["EventId"], null, false), ("EventThemePreferences", ["EventId"], "RowVersion", false),
    ];
    static readonly string[] AllowedChanged = [.. Tables.Select(t => t.T), "EventRollbackOperations", "EventRollbackAffectedUsers", "Audits", "EmailTickets",
        "EventRollbackMails", "Messages", "ManualNotificationOperations", "ManualNotificationRecipients", "ManualNotificationPushPreparations", "ManualNotificationPushDeliveries"]; // 知らせ（T57 PR⑤）。同じトランザクションで作る

    sealed record Pv(string SnapshotId, string Fingerprint, (string Key, string Hash)[] Checks, string[] Users);

    sealed class Ctx
    {
        public Harness H = null!; public string Root = "";
        public RollbackFixedReauthState State = null!; public EventRollbackStageHook Hook = null!;
        public Seed Admin = null!, Manager = null!, Other = null!, General = null!;
        public Seed[] U = [];
        public Dictionary<string, string> KeyIds = [];
        public Client Ca = null!, Cm = null!, Co = null!, Cg = null!;
        public string ThemeId = "";
    }

    // ---- SQL・状態の読み書き ---------------------------------------------------------------------------------------------------------------------
    static async Task Sql(Harness h, params string[] statements)
    {
        foreach (var sql in statements) await Exec(h, sql);
    }

    static async Task Exec(Harness h, string sql, params (string Name, object? Value)[] ps) => await h.Db(async d =>
    {
        var connection = d.Database.GetDbConnection(); await connection.OpenAsync();
        try
        {
            using var cmd = connection.CreateCommand(); cmd.CommandText = sql;
            foreach (var (n, v) in ps) { var p = cmd.CreateParameter(); p.ParameterName = n; p.Value = v ?? DBNull.Value; cmd.Parameters.Add(p); }
            await cmd.ExecuteNonQueryAsync();
        }
        finally { await connection.CloseAsync(); }
    });

    static string Cell(object v) => v switch { DBNull => "NULL", long l => "I" + l, double d => "R" + d.ToString("R", CultureInfo.InvariantCulture), string s => "T" + s, byte[] b => "B" + Convert.ToHexString(SHA256.HashData(b)), _ => throw new Exception("想定外の型") };

    // path のDBから、対象表の行を 表→主キー→列→値 で読む。eventScoped なら稼働中DB（そのイベントの行だけ）、でなければスナップショット（全行）。
    static Dictionary<string, Dictionary<string, Dictionary<string, string>>> Load(string path, string? eventId)
    {
        var result = new Dictionary<string, Dictionary<string, Dictionary<string, string>>>(StringComparer.Ordinal);
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        c.Open();
        foreach (var (t, keys, _, _) in Tables)
        {
            var where = eventId is null ? "1" : EventSnapshotCatalog.Included.Single(x => x.Name == t).WhereFor("main");
            using var cmd = c.CreateCommand(); cmd.CommandText = $"SELECT * FROM main.\"{t}\" WHERE {where}";
            if (eventId is not null) cmd.Parameters.AddWithValue("$e", eventId);
            using var r = cmd.ExecuteReader();
            var rows = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
            while (r.Read())
            {
                var row = new Dictionary<string, string>(StringComparer.Ordinal);
                for (var i = 0; i < r.FieldCount; i++) row[r.GetName(i)] = r.IsDBNull(i) ? "NULL" : Cell(r.GetValue(i));
                rows[string.Join("|", keys.Select(k => row[k]))] = row;
            }
            result[t] = rows;
        }
        return result;
    }

    static string Canon(Dictionary<string, Dictionary<string, Dictionary<string, string>>> state) =>
        string.Join("\n", state.OrderBy(t => t.Key, StringComparer.Ordinal).SelectMany(t => t.Value.OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => t.Key + ":" + string.Join(",", r.Value.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => c.Key + "=" + c.Value)))));

    // 戻した後の稼働中DBが、スナップショットと一致していること（E-1）。版・EventPushRules の ArmedAt/ArmedProgressVersion は戻さないので除く。
    // スナップショットの行は全て同じ値で存在し、余剰の行は 論理削除（DeletedAt あり）か物理削除（なし）。版は max(戻す前, スナップショット)+1。
    static void AssertRestored(Harness h, string snapshotFile, string eventId, Dictionary<string, Dictionary<string, Dictionary<string, string>>> before, string label)
    {
        var snap = Load(snapshotFile, null); var live = Load(h.DbPath, eventId);
        foreach (var (t, keys, version, soft) in Tables)
        {
            foreach (var (key, srow) in snap[t])
            {
                Check(live[t].TryGetValue(key, out var lrow), $"{label}：{t} にスナップショットの行がある（{key[..Math.Min(40, key.Length)]}）");
                foreach (var (col, value) in srow)
                {
                    if (col == version || t == "EventPushRules" && col is "ArmedAt" or "ArmedProgressVersion" || t == "SessionEvents" && col is "HasEverRegistrationPhase" or "ImportHistoryKnown") continue; // 一度 true になった値は戻さない（D2）
                    Check(lrow![col] == value, $"{label}：{t}.{col} がスナップショットと一致");
                }
                if (version is not null)
                {
                    var snapVersion = long.Parse(srow[version][1..], CultureInfo.InvariantCulture);
                    var preVersion = before[t].TryGetValue(key, out var prow) ? long.Parse(prow[version][1..], CultureInfo.InvariantCulture) : (long?)null;
                    var expected = (preVersion is { } p ? Math.Max(p, snapVersion) : snapVersion) + 1;
                    Check(long.Parse(lrow![version][1..], CultureInfo.InvariantCulture) == expected, $"{label}：{t}.{version} は max(戻す前, スナップショット)+1（期待 {expected}）");
                }
            }
            foreach (var (key, lrow) in live[t].Where(x => !snap[t].ContainsKey(x.Key)))
                Check(soft && lrow["DeletedAt"] != "NULL", $"{label}：{t} の余剰の行は論理削除（物理削除の表は残らない）");
        }
    }

    // ---- 合成データ --------------------------------------------------------------------------------------------------------------------------------
    static async Task SeedEvent(Harness h, string id, params Seed[] admins) => await h.Db(async d =>
    {
        d.SessionEvents.Add(new SessionEvent
        {
            Id = id, Title = "元のタイトル", Location = "合成会場", Icon = "🎵", Description = "合成", DescriptionFormat = "text", AnnouncementMessage = "合成のお知らせ",
            ScheduledDate = "2031-01-02T13:00:30.123+09:00", PhaseKind = "Hidden", ManualPhaseOverride = false, ImportHistoryKnown = true, CreatedAt = "2026-01-01T00:00:00.000Z", RowVersion = 1,
            Phases = [new EventPhase { Id = id + ":hidden", EventId = id, Kind = "Hidden", Name = "非表示", MaxPicks = 0, IsActive = true, SortOrder = 0 }],
            Admins = admins.Select(a => new EventAdmin { EventId = id, UserId = a.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }).ToList()
        });
        await d.SaveChangesAsync();
    });

    static string Q(string s) => "'" + s.Replace("'", "''") + "'";

    // E1 の対象表の内容を、状態 S0（スナップショットの時点）または S1（その後の変更後）へ作り直す。SessionEvents 以外は全削除→全挿入（子→親の順）。
    static async Task Apply(Ctx x, bool changed, string ev = E1, string p = "rb-")
    {
        var u = x.U.Select(s => s.Id).ToArray(); // u1..u7
        var h = x.H; var e = Q(ev);
        var stmts = new List<string>
        {
            $"DELETE FROM EventQuestionAnswers WHERE QuestionId IN (SELECT Id FROM EventQuestions WHERE EventId={e})", $"DELETE FROM EventQuestions WHERE EventId={e}",
            $"DELETE FROM EventShorteningPolicies WHERE EventId={e}", $"DELETE FROM SongParts WHERE EventId={e}", $"DELETE FROM TimeParts WHERE EventId={e}", $"DELETE FROM Songs WHERE EventId={e}",
            $"DELETE FROM EventPartDefinitions WHERE EventId={e}", $"DELETE FROM EventSpectators WHERE EventId={e}", $"DELETE FROM EventParticipantStates WHERE EventId={e}", $"DELETE FROM EventComments WHERE EventId={e}",
            $"DELETE FROM EventPushRules WHERE EventId={e}", $"DELETE FROM EventHeaderImages WHERE EventId={e}", $"DELETE FROM EventThemePreferences WHERE EventId={e}", $"DELETE FROM Phases WHERE EventId={e} AND Id <> {Q(ev + ":hidden")}",
            $"UPDATE SessionEvents SET Title={Q(changed ? "変更後のタイトル" : "元のタイトル")}, Location={Q(changed ? "変更後の会場" : "合成会場")}, RowVersion={(changed ? 5 : 1)}, HasEverRegistrationPhase={(changed ? 1 : 0)}, ImportHistoryKnown={(changed ? 1 : 0)} WHERE Id={e}",
            $"UPDATE Phases SET IsActive={(changed ? 0 : 1)} WHERE Id={Q(ev + ":hidden")}",
            $"INSERT INTO Phases (Id,EventId,Kind,Name,MaxPicks,IsActive,SortOrder) VALUES ({Q(ev + ":c1")},{e},'Custom','募集',3,{(changed ? 1 : 0)},1)",
            $"INSERT INTO EventPartDefinitions (Id,EventId,Name,NormalizedName,Category,SortOrder) VALUES ('{p}d1',{e},{Q(changed ? "ギター改" : "ギター")},{Q(changed ? "ぎたーかい" : "ぎたー")},'Play',1)",
            $"INSERT INTO EventPartDefinitions (Id,EventId,Name,NormalizedName,Category,SortOrder) VALUES ('{p}d2',{e},'ドラム','どらむ','Play',2)",
            $"INSERT INTO EventPartDefinitions (Id,EventId,Name,NormalizedName,Category,SortOrder,DeletedAt) VALUES ('{p}d4',{e},'予備','よび','Play',4,{(changed ? Q("2026-10-05T00:00:00.000Z") : "NULL")})",
            $"INSERT INTO Songs (Id,EventId,Title,Artist,PerformanceSeconds,SortOrder) VALUES ('{p}s1',{e},{Q(changed ? "曲一改" : "曲一")},'合成',270,1)",
            $"INSERT INTO Songs (Id,EventId,Title,Artist,PerformanceSeconds,SortOrder) VALUES ('{p}s2',{e},'曲二','合成',270,2)",
            $"INSERT INTO TimeParts (Id,EventId,Kind,Name,DurationSeconds,SortOrder) VALUES ('{p}t1',{e},'Transition',{Q(changed ? "転換改" : "転換")},60,1)",
            $"INSERT INTO EventShorteningPolicies (EventId,PartId,Scope,AllowPrep,MinPrepSeconds,AllowDuration,MinDurationSeconds) VALUES ({e},'{p}t1','Plan',0,0,1,{(changed ? 45 : 30)})",
            $"INSERT INTO EventQuestions (Id,EventId,Text,Type,Required,Disabled,Public,PublicText,SortOrder) VALUES ('{p}q1',{e},'参加できますか','YesNo',0,0,0,0,1)",
            $"INSERT INTO EventQuestionAnswers (QuestionId,UserId,Value,UpdatedAt) VALUES ('{p}q1',{Q(u[0])},{Q(changed ? "NO" : "YES")},'2026-10-02T00:00:00.000Z')",
            $"INSERT INTO EventSpectators (EventId,UserId,RegisteredAt,RegisteredBy) VALUES ({e},{Q(u[changed ? 6 : 2])},'2026-10-01T00:00:00.000Z',{Q(u[changed ? 6 : 2])})",
            $"INSERT INTO EventSpectators (EventId,UserId,RegisteredAt,RegisteredBy) VALUES ({e},{Q(u[5])},'2026-10-01T00:00:00.000Z',{Q(u[5])})",
            $"INSERT INTO EventParticipantStates (EventId,UserId,RowVersion) VALUES ({e},{Q(u[0])},{(changed ? 7 : 1)})",
            $"INSERT INTO EventComments (Id,EventId,UserId,Body,CreatedAt) VALUES ('{p}c1',{e},{Q(u[0])},{Q("最初のコメント " + Sentinel)},'2026-10-02T00:00:00.000Z')",
            $"INSERT INTO EventPushRules (EventId,Kind,Enabled,Version,ArmedAt,ArmedProgressVersion,ChangedAt) VALUES ({e},'OpeningReminder',{(changed ? 0 : 1)},{(changed ? 3 : 2)},{(changed ? "NULL" : "100")},{(changed ? "NULL" : "0")},50)",
            $"INSERT INTO EventPushRules (EventId,Kind,Enabled,Version,ArmedAt,ArmedProgressVersion,ChangedAt) VALUES ({e},'SongPreparation',0,{(changed ? 5 : 1)},NULL,NULL,50)",
            $"INSERT INTO EventHeaderImages (EventId,Data,Width,Height) VALUES ({e},x'89504e470d0a1a0a{(changed ? "ff" : "00")}',10,10)",
            $"INSERT INTO EventThemePreferences (EventId,ThemeId,Mode,RowVersion) VALUES ({e},{Q(x.ThemeId)},{(changed ? 2 : 1)},{(changed ? 6 : 2)})",
        };
        // 演奏枠（参加登録）。S0：u1=p1, u2=p2, 空き=p3, u5=p4。S1：p1 は空き（u1 の登録が消えている）、p3 は u4、p5（余剰の曲 s3）は u4。
        stmts.Add($"INSERT INTO SongParts (Id,EventId,SongId,PartDefinitionId,AssignedUserId,PhaseId,RowVersion) VALUES ('{p}p1',{e},'{p}s1','{p}d1',{(changed ? "NULL" : Q(u[0]))},{(changed ? "NULL" : Q(ev + ":hidden"))},{(changed ? 3 : 1)})");
        stmts.Add($"INSERT INTO SongParts (Id,EventId,SongId,PartDefinitionId,AssignedUserId,PhaseId,RowVersion) VALUES ('{p}p2',{e},'{p}s1','{p}d2',{Q(u[1])},{Q(ev + ":hidden")},1)");
        stmts.Add($"INSERT INTO SongParts (Id,EventId,SongId,PartDefinitionId,AssignedUserId,PhaseId,RowVersion) VALUES ('{p}p3',{e},'{p}s2','{p}d1',{(changed ? Q(u[3]) : "NULL")},{(changed ? Q(ev + ":hidden") : "NULL")},1)");
        stmts.Add($"INSERT INTO SongParts (Id,EventId,SongId,PartDefinitionId,AssignedUserId,PhaseId,RowVersion) VALUES ('{p}p4',{e},'{p}s2','{p}d2',{Q(u[4])},{Q(ev + ":hidden")},1)");
        if (changed)
        {
            stmts.Add($"INSERT INTO Phases (Id,EventId,Kind,Name,MaxPicks,IsActive,SortOrder) VALUES ({Q(ev + ":c2")},{e},'Custom','余剰のフェーズ',2,0,5)");
            stmts.Add($"INSERT INTO EventPartDefinitions (Id,EventId,Name,NormalizedName,Category,SortOrder) VALUES ('{p}d3',{e},'余剰のパート','よじょう','Play',3)");
            stmts.Add($"INSERT INTO Songs (Id,EventId,Title,Artist,PerformanceSeconds,SortOrder) VALUES ('{p}s3',{e},'余剰の曲','合成',270,3)");
            stmts.Add($"INSERT INTO TimeParts (Id,EventId,Kind,Name,DurationSeconds,SortOrder) VALUES ('{p}t2',{e},'Transition','余剰の転換',30,2)");
            stmts.Add($"INSERT INTO EventShorteningPolicies (EventId,PartId,Scope,AllowPrep,MinPrepSeconds,AllowDuration,MinDurationSeconds) VALUES ({e},'{p}t1','Live',0,0,1,10)");
            stmts.Add($"INSERT INTO EventQuestions (Id,EventId,Text,Type,Required,Disabled,Public,PublicText,SortOrder) VALUES ('{p}q2',{e},'余剰の設問','YesNo',0,0,0,0,2)");
            stmts.Add($"INSERT INTO EventQuestionAnswers (QuestionId,UserId,Value,UpdatedAt) VALUES ('{p}q2',{Q(u[0])},'YES','2026-10-03T00:00:00.000Z')");
            stmts.Add($"INSERT INTO SongParts (Id,EventId,SongId,PartDefinitionId,AssignedUserId,PhaseId,RowVersion) VALUES ('{p}p5',{e},'{p}s3','{p}d1',{Q(u[3])},{Q(ev + ":hidden")},1)");
            stmts.Add($"INSERT INTO EventParticipantStates (EventId,UserId,RowVersion) VALUES ({e},{Q(u[3])},1)");
            stmts.Add($"INSERT INTO EventComments (Id,EventId,UserId,Body,CreatedAt) VALUES ('{p}c2',{e},{Q(u[1])},'余剰のコメント','2026-10-04T00:00:00.000Z')");
        }
        else
        {
            stmts.Add($"INSERT INTO EventParticipantStates (EventId,UserId,RowVersion) VALUES ({e},{Q(u[1])},1)");
            stmts.Add($"INSERT INTO EventComments (Id,EventId,UserId,Body,CreatedAt) VALUES ('{p}c3',{e},{Q(u[1])},'あとで消えるコメント','2026-10-02T00:00:00.000Z')");
        }
        await Sql(h, [.. stmts]);
    }

    internal static async Task<string> AddKey(Harness h, Seed u)
    {
        var credentialId = Encoding.UTF8.GetBytes("key-of-" + u.Id);
        using var scope = h.App.Services.CreateScope();
        var store = (Microsoft.AspNetCore.Identity.IUserPasskeyStore<ApplicationUser>)scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.IUserStore<ApplicationUser>>();
        var info = new Microsoft.AspNetCore.Identity.UserPasskeyInfo(credentialId, [1, 2, 3], h.Clock.Now, 0, [], true, true, false, [], []) { Name = "鍵1" };
        await store.AddOrUpdatePasskeyAsync(new ApplicationUser { Id = u.Id }, info, default);
        await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().SaveChangesAsync();
        return Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(credentialId);
    }

    static async Task<Ctx> Start(Action<EventAdminOptions>? options = null)
    {
        var x = new Ctx { Root = Path.Combine(Path.GetTempPath(), "sem-rollback-run-" + Guid.NewGuid().ToString("N")), State = new RollbackFixedReauthState(), Hook = new EventRollbackStageHook() };
        Directory.CreateDirectory(x.Root);
        var root = x.Root; var state = x.State; var hook = x.Hook;
        x.H = await Harness.StartAsync(o => { o.EventRollbackExecuteEnabled = true; options?.Invoke(o); },
            services: s => { s.AddSingleton(new BackupSettings(root)); s.AddSingleton(state); s.AddSingleton(hook); s.AddScoped<Sem.Authentication.IPasskeyReauthentication, RollbackFixedReauth>(); });
        var h = x.H;
        x.Admin = await h.SeedUser("rb-admin", "全体 太郎", admin: true); x.Manager = await h.SeedUser("rb-manager", "担当 花子"); x.Other = await h.SeedUser("rb-other"); x.General = await h.SeedUser("rb-general");
        x.U = [await h.SeedUser("rb-u1", "利用者一"), await h.SeedUser("rb-u2", "利用者二"), await h.SeedUser("rb-u3", "利用者三"), await h.SeedUser("rb-u4", "利用者四"), await h.SeedUser("rb-u5", "利用者五"), await h.SeedUser("rb-u6", "利用者六"), await h.SeedUser("rb-u7", "利用者七")];
        foreach (var s in new[] { x.Admin, x.Manager, x.Other }) x.KeyIds[s.Id] = await AddKey(h, s);
        await SeedEvent(h, E1, x.Manager); await SeedEvent(h, E2, x.Other);
        x.ThemeId = await h.Db(d => d.ThemeCatalogEntries.AsNoTracking().OrderBy(t => t.Id).Select(t => t.Id).FirstAsync());
        (x.Ca, _) = await h.Login(x.Admin); (x.Cm, _) = await h.Login(x.Manager); (x.Co, _) = await h.Login(x.Other); (x.Cg, _) = await h.Login(x.General);
        return x;
    }

    static async Task Stop(Ctx x)
    {
        await x.H.DisposeAsync();
        try { Directory.Delete(x.Root, true); } catch (IOException) { }
    }

    // ---- API ヘルパー -------------------------------------------------------------------------------------------------------------------------------

    // 古い版で取った保管を作る：取得したスナップショットのファイルから表・列を取り除き、verified.json のsha256を合わせる（検証は通る）。
    static void MakeLegacy(Ctx x, string eventId, string snapshotId, string[] dropTables, params string[] sql)
    {
        var entry = EventSnapshotStore.Find(x.Root, eventId, snapshotId)!;
        var marker = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(entry.FilePath))!, "verified.json");
        string Sha() => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(entry.FilePath)));
        var before = Sha();
        using (var c = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + entry.FilePath + ";Pooling=False")) {
            c.Open();
            foreach (var t in dropTables) { using var q = c.CreateCommand(); q.CommandText = "DROP TABLE \"" + t + "\""; q.ExecuteNonQuery(); }
            foreach (var t in sql) { using var q = c.CreateCommand(); q.CommandText = t; q.ExecuteNonQuery(); }
        }
        File.WriteAllText(marker, File.ReadAllText(marker).Replace(before, Sha(), StringComparison.OrdinalIgnoreCase));
        if (!EventSnapshotStore.VerifyFile(EventSnapshotStore.Find(x.Root, eventId, snapshotId)!)) throw new Exception("検査失敗: 古い版の保管を作れなかった");
    }

    static async Task<string> TakeSnapshot(Ctx x, string eventId, string reason = "ロールバック検査の基準点")
    {
        x.H.Clock.Advance(TimeSpan.FromSeconds(61));
        var r = await x.Ca.Post(SnapRoute(eventId), new Dictionary<string, object?> { ["operationId"] = Op(), ["reason"] = reason }); Bodies.Add(r.Body);
        if (r.Code != 200) throw new Exception("検査失敗: スナップショット取得 " + r.Code + " " + r.Body);
        return r.Json().GetProperty("snapshot").GetProperty("snapshotId").GetString()!;
    }

    static async Task<Resp> PreviewRaw(Ctx x, Client c, string eventId, string snapshotId)
    {
        var r = await c.Post(PreviewRoute(eventId), new Dictionary<string, object?> { ["snapshotId"] = snapshotId }); return r; // プレビューの snapshot.reason には取得時の理由が出る（全応答の検査の対象にしない）
    }

    static async Task<Pv> Preview(Ctx x, string eventId, string snapshotId)
    {
        var r = await PreviewRaw(x, x.Ca, eventId, snapshotId);
        if (r.Code != 200) throw new Exception("検査失敗: プレビュー " + r.Code + " " + r.Body);
        var j = r.Json();
        var users = j.GetProperty("users").EnumerateArray().ToArray();
        return new(snapshotId, j.GetProperty("previewFingerprint").GetString()!, users.Select(u => (u.GetProperty("key").GetString()!, u.GetProperty("changeHash").GetString()!)).ToArray(),
            users.Select(u => u.GetProperty("profileId").GetString()!).ToArray());
    }

    static object CheckObjects((string Key, string Hash)[] checks) => checks.Select(c => new Dictionary<string, string> { ["key"] = c.Key, ["changeHash"] = c.Hash }).ToArray();

    // options（束縛：binding）→ assertion → 実行。body の各値は上書きできる（束縛違い・内容違いの検査）。
    static async Task<Resp> Rb(Ctx x, Client c, Seed who, string eventId, Pv pv, string? op = null, string? reason = null, (string, string)[]? checks = null,
        (string Op, string Snap, string Fp)? binding = null, string? snap = null, string? fp = null, bool withOptions = true, string? credential = null, string? bindEvent = null)
    {
        x.H.Clock.Advance(TimeSpan.FromMinutes(6)); // 未使用のoptions（上限5件）を期限切れにして掃除させる
        op ??= Op(); snap ??= pv.SnapshotId; fp ??= pv.Fingerprint;
        var b = binding ?? (op, snap, fp);
        var cred = credential;
        if (cred is null && withOptions)
        {
            var o = await c.Post(ReauthRoute(bindEvent ?? eventId), new Dictionary<string, object?> { ["operationId"] = b.Op, ["snapshotId"] = b.Snap, ["previewFingerprint"] = b.Fp }); Bodies.Add(o.Body);
            if (o.Code != 200) throw new Exception("検査失敗: options発行 " + o.Code + " " + o.Body);
            cred = RollbackCred.Assertion(o.Json().GetProperty("options").GetRawText(), x.KeyIds[who.Id]);
        }
        var body = new Dictionary<string, object?>
        {
            ["operationId"] = op, ["snapshotId"] = snap, ["previewFingerprint"] = fp, ["reason"] = reason ?? ("検査の理由 " + Sentinel),
            ["checks"] = CheckObjects(checks ?? pv.Checks), ["credential"] = cred ?? "{}"
        };
        var r = await c.Post(RbRoute(eventId), body); Bodies.Add(r.Body); return r;
    }

    static string[] Dirs(string root, System.Text.RegularExpressions.Regex shape) => Directory.EnumerateDirectories(root).Select(Path.GetFileName).Where(n => shape.IsMatch(n!)).Order(StringComparer.Ordinal).ToArray()!;
    static Task<int> OpCount(Harness h) => h.Db(d => d.EventRollbackOperations.CountAsync());
    static Task<int> Used(Harness h) => h.Db(d => d.EmailTickets.CountAsync(t => t.Id.StartsWith("arq:") && t.Used));

    public static async Task RunAsync()
    {
        Check(EventRollbackRunner.SpecsMatchCatalog(), "（前提）置き換えの仕様の表の順がカタログと同じ");
        await RunDisabledAsync();
        await RunMainAsync();
        await RunPublishedHiddenAsync();
        await RunFaultsAsync();
        await RunLimitsAsync();
        await RunNoticeAsync(); // 知らせ（T57 PR⑤）：EventRollbackNoticeChecks.cs
        var leaked = Bodies.FirstOrDefault(b => b.Contains(Sentinel) || b.Contains("/tmp") || b.Contains("sem-rollback") || b.Contains("event-prerb") || b.Contains("@") || b.Contains("Exception") || b.Contains("SELECT "));
        if (leaked is not null) throw new Exception("検査失敗: 応答に出てはならない値：" + leaked[..Math.Min(300, leaked.Length)]);
        Check(Bodies.Count > 100 && Bodies.All(b => !b.Contains(Sentinel) && !b.Contains("/tmp") && !b.Contains("sem-rollback") && !b.Contains("event-prerb") && !b.Contains("event-manual") && !b.Contains(".sqlite") && !b.Contains("SnapshotMeta") &&
                !b.Contains("@") && !b.Contains("Exception") && !b.Contains("SecurityStamp") && !b.Contains("someone-else") && !b.Contains("SELECT ") && !b.Contains("EventRollbackOperations")),
            "全応答に理由・パス・コピーの名前・メール・stamp・SQL・表名・例外本文が含まれない（" + Bodies.Count + "件）");
    }

    // 既定（EventRollbackExecuteEnabled=false）：入力検査の後に、不明イベントと同じ404。BackupSettings 未登録は有効でも503 disabled。権限・入力検査は先。
    static async Task RunDisabledAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "sem-rollback-run-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            await using var h = await Harness.StartAsync(services: s => { s.AddSingleton(new BackupSettings(root)); s.AddSingleton(new RollbackFixedReauthState()); s.AddScoped<Sem.Authentication.IPasskeyReauthentication, RollbackFixedReauth>(); });
            var admin = await RoleChecks.Admin(h, "rbd-admin"); var general = await h.SeedUser("rbd-general");
            await SeedEvent(h, E1);
            var (ca, _) = await h.Login(admin); var (cg, _) = await h.Login(general);
            string Body(string snap = "") => JsonSerializer.Serialize(new Dictionary<string, object?> { ["operationId"] = Op(), ["snapshotId"] = new string('a', 32), ["previewFingerprint"] = new string('b', 64), ["reason"] = "理由", ["checks"] = Array.Empty<object>(), ["credential"] = "{}" });
            var before = await RoleChecks.All(h);
            var disabled = await ca.Send(HttpMethod.Post, RbRoute(E1), Body()); var unknown = await ca.Send(HttpMethod.Post, RbRoute("no-such-event"), Body());
            Check(disabled.Code == 404 && unknown.Code == 404 && disabled.Body == unknown.Body && disabled.Headers == unknown.Headers, "実行が無効（既定）の間は、不明イベントと同じ404（本文・ヘッダーも同じ）。実際：" + disabled.Code + " " + disabled.Body);
            var bad = await ca.Send(HttpMethod.Post, RbRoute(E1), "{}");
            Check(bad.Code == 400 && Code(bad) == "body", "無効の間でも入力検査（400）は先。実際：" + bad.Code);
            Check((await cg.Send(HttpMethod.Post, RbRoute(E1), "{}")).Code == 404 && (await h.NewClient().Send(HttpMethod.Post, RbRoute(E1), Body())).Code == 401, "権限が先（非管理者404）・未認証401");
            Check(RoleChecks.Changed(before, await RoleChecks.All(h)) == "" && Directory.GetFileSystemEntries(root).Length == 0, "無効の間は何も書かず、何も作らない");
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }

        await using var h2 = await Harness.StartAsync(o => o.EventRollbackExecuteEnabled = true, services: s => { s.AddSingleton(new RollbackFixedReauthState()); s.AddScoped<Sem.Authentication.IPasskeyReauthentication, RollbackFixedReauth>(); });
        var admin2 = await RoleChecks.Admin(h2, "rbn-admin"); var general2 = await h2.SeedUser("rbn-general");
        await SeedEvent(h2, E1);
        var (ca2, _) = await h2.Login(admin2); var (cg2, _) = await h2.Login(general2);
        var body2 = JsonSerializer.Serialize(new Dictionary<string, object?> { ["operationId"] = Op(), ["snapshotId"] = new string('a', 32), ["previewFingerprint"] = new string('b', 64), ["reason"] = "理由", ["checks"] = Array.Empty<object>(), ["credential"] = "{}" });
        var r2 = await ca2.Send(HttpMethod.Post, RbRoute(E1), body2);
        Check(r2.Code == 503 && Code(r2) == "disabled" && (await cg2.Send(HttpMethod.Post, RbRoute(E1), body2)).Code == 404, "BackupSettings 未登録は503 disabled（非管理者は404）。実際：" + r2.Code + " " + r2.Body);

        // QRQ18＝A：許可リスト（SEM_EVENT_ROLLBACK_EVENTS）。有効でも、リストにないイベントは不明イベントと同じ404。
        var allow = new EventAdminOptions();
        Check(!allow.EventRollbackAllowed("a") && !allow.EventRollbackExecuteEnabled && allow.EventRollbackOnlyEventIds.Count == 0, "既定は無効（許可リストも空）");
        allow.EventRollbackExecuteEnabled = true;
        Check(allow.EventRollbackAllowed("a") && allow.EventRollbackAllowed("b"), "有効で許可リストが空なら、全イベントで使える");
        allow.EventRollbackOnlyEventIds.Add("a");
        Check(allow.EventRollbackAllowed("a") && !allow.EventRollbackAllowed("b") && !allow.EventRollbackAllowed("A"), "許可リストがあれば、そのイベントだけ（大文字小文字も区別する）");
        allow.EventRollbackExecuteEnabled = false;
        Check(!allow.EventRollbackAllowed("a"), "無効なら許可リストにあっても使えない");
        await using (var h3 = await Harness.StartAsync(o => { o.EventRollbackExecuteEnabled = true; o.EventRollbackOnlyEventIds.Add("some-other-event"); }, services: s => { s.AddSingleton(new RollbackFixedReauthState()); s.AddScoped<Sem.Authentication.IPasskeyReauthentication, RollbackFixedReauth>(); }))
        {
            var admin3 = await RoleChecks.Admin(h3, "rbn-admin3"); await SeedEvent(h3, E1);
            var (ca3, _) = await h3.Login(admin3);
            var r3 = await ca3.Send(HttpMethod.Post, RbRoute(E1), body2);
            Check(r3.Code == 404, "許可リストにないイベントの実行は、不明イベントと同じ404。実際：" + r3.Code + " " + r3.Body);
        }
    }

    static async Task RunMainAsync()
    {
        var x = await Start(o => o.EventRollbackReauthFailureLimit = 100000);
        try
        {
            var h = x.H;
            await Apply(x, false);
            var anon = h.NewClient();
            // 他イベント E2（受付・進行の記録は別イベント。ロールバックの対象外であり、E1 のロールバックで一切変わらない）。
            await Apply(x, true, E2, "r2-"); // E2 には対象15表すべての行を入れる（E1 のロールバックの DELETE／UPSERT が範囲外へ及ばないことの検査。T1）
            var e2Rows = Load(h.DbPath, E2);
            Check(e2Rows.All(t => t.Value.Count > 0) && e2Rows.Count == 15, "（前提）E2 に対象15表すべての行がある。空の表：" + string.Join(",", e2Rows.Where(t => t.Value.Count == 0).Select(t => t.Key)));
            await Sql(h, $"INSERT INTO EventProgressStates (EventId,RowVersion,SourceVersion,PlanJson,CreatedAt) VALUES ('rb-e1',3,1,'{{}}','2026-10-01T00:00:00.000Z')");
            var snapA = await TakeSnapshot(x, E1);
            Check(snapA.Length == 32, "（前提）基準点のスナップショットを取得した");

            // ---- 認証・権限・入力検査・境界（権限が入力検査より先） ----------------------------------------------------------------------------------
            var pvNone = new Pv(snapA, new string('b', 64), [], []);
            string Good() => JsonSerializer.Serialize(new Dictionary<string, object?> { ["operationId"] = Op(), ["snapshotId"] = snapA, ["previewFingerprint"] = new string('b', 64), ["reason"] = "理由", ["checks"] = Array.Empty<object>(), ["credential"] = "{}" });
            Check((await anon.Send(HttpMethod.Post, RbRoute(E1), Good())).Code == 401, "未認証は401");
            var limited = h.NewClient(); await limited.Get($"/test/limited-cookie/enrollment/{x.Manager.Id}");
            Check((await limited.Send(HttpMethod.Post, RbRoute(E1), Good())).Code == 403, "限定Cookieだけなら403");
            var denied = new List<Resp>();
            foreach (var (c, id) in new[] { (x.Cg, E1), (x.Co, E1), (x.Cm, E2), (x.Ca, "rb-none"), (x.Cm, "rb-none") })
            {
                var r1 = await c.Send(HttpMethod.Post, RbRoute(id), Good()); var r2 = await c.Send(HttpMethod.Post, RbRoute(id), "{}");
                Check(r1.Code == 404 && r2.Code == 404, "権限のない要求は404（入力が正しくても不正でも）");
                denied.Add(r1); denied.Add(r2);
            }
            Check(denied.All(r => r.Code == 404 && r.Body == denied[0].Body && r.Headers == denied[0].Headers), "非管理者・他イベントの担当・不明イベントは、入力の正否によらず同じ本文・ヘッダーの404（入力検査の結果を返さない）");
            Check((await x.Cm.Send(HttpMethod.Post, RbRoute(E1) + "?x=1", Good())).Code == 400, "クエリ文字列は400");
            Check((await x.Cm.Send(HttpMethod.Post, RbRoute(E1), Good(), csrfHeader: false)).Code == 400, "CSRFトークンなしは400");
            Check((await x.Cm.Send(HttpMethod.Post, RbRoute(E1), Good(), origin: "https://evil.example")).Code is 400 or 403, "別Originは拒否");
            Check((await x.Cm.Send(HttpMethod.Post, RbRoute(E1), "x", contentType: "text/plain")).Code is 400 or 415, "Content-Type違いは拒否");
            Check((await x.Cm.Send(HttpMethod.Get, RbRoute(E1), sendOrigin: false, csrfHeader: false)).Code is 404 or 405, "GETは受け付けない");
            var huge = JsonSerializer.Serialize(new Dictionary<string, object?> { ["operationId"] = Op(), ["snapshotId"] = snapA, ["previewFingerprint"] = new string('b', 64), ["reason"] = "理由", ["checks"] = Array.Empty<object>(), ["credential"] = new string('x', 600_000) });
            Check((await x.Cm.Send(HttpMethod.Post, RbRoute(E1), huge)).Code is 400 or 413, "512KiB超は拒否");
            Check((await x.Cm.Send(HttpMethod.Post, RbRoute(E1), JsonSerializer.Serialize(new Dictionary<string, object?> { ["operationId"] = Op(), ["snapshotId"] = snapA, ["previewFingerprint"] = new string('b', 64), ["reason"] = "理由", ["checks"] = Array.Empty<object>(), ["credential"] = new string('x', 50_001) }))).Code == 400, "credentialが50,001字は400");

            var hex32 = new string('a', 32); var hex64 = new string('b', 64);
            Dictionary<string, object?> BodyWith(string key, object? value) { var d = new Dictionary<string, object?> { ["operationId"] = Op(), ["snapshotId"] = snapA, ["previewFingerprint"] = hex64, ["reason"] = "理由", ["checks"] = Array.Empty<object>(), ["credential"] = "{}" }; if (value is null && key == "__remove") return d; d[key] = value; return d; }
            var longChecks = Enumerable.Range(0, 2001).Select(i => new Dictionary<string, string> { ["key"] = i.ToString("x32"), ["changeHash"] = hex64 }).ToArray();
            var before0 = await RoleChecks.All(h);
            foreach (var (label, body, code) in new (string, Dictionary<string, object?>, string)[]
            {
                ("operationIdが不正", BodyWith("operationId", "x"), "operationId"), ("operationIdが空GUID", BodyWith("operationId", Guid.Empty.ToString()), "operationId"),
                ("snapshotIdが大文字", BodyWith("snapshotId", new string('A', 32)), "snapshotId"), ("snapshotIdが64桁", BodyWith("snapshotId", hex64), "snapshotId"),
                ("previewFingerprintが短い", BodyWith("previewFingerprint", hex32), "previewFingerprint"), ("理由が空白だけ", BodyWith("reason", "  　"), "reason"),
                ("理由が201字", BodyWith("reason", new string('あ', 201)), "reason"), ("理由に制御文字", BodyWith("reason", "理由\u0001"), "reason"), ("理由が数値", BodyWith("reason", 1), "reason"),
                ("checksが配列でない", BodyWith("checks", "x"), "checks"), ("checksの要素が文字列", BodyWith("checks", new[] { "x" }), "checks"),
                ("checksのkeyが短い", BodyWith("checks", new[] { new Dictionary<string, string> { ["key"] = "ab", ["changeHash"] = hex64 } }), "checks"),
                ("checksのhashが短い", BodyWith("checks", new[] { new Dictionary<string, string> { ["key"] = hex32, ["changeHash"] = "ab" } }), "checks"),
                ("checksの余分な項目", BodyWith("checks", new[] { new Dictionary<string, string> { ["key"] = hex32, ["changeHash"] = hex64, ["x"] = "y" } }), "checks"),
                ("checksのkeyの重複", BodyWith("checks", new[] { new Dictionary<string, string> { ["key"] = hex32, ["changeHash"] = hex64 }, new Dictionary<string, string> { ["key"] = hex32, ["changeHash"] = hex64 } }), "checks"),
                ("checksが2001件", BodyWith("checks", longChecks), "checks"),
                ("credentialが空", BodyWith("credential", ""), "credential"), ("credentialが数値", BodyWith("credential", 5), "credential"),
                ("余分な項目", BodyWith("extra", 1), "body"),
            })
            {
                var r = await x.Cm.Post(RbRoute(E1), body); Bodies.Add(r.Body);
                Check(r.Code == 400 && Code(r) == code, $"{label}は400 {code}。実際：{r.Code} {r.Body}");
            }
            foreach (var raw in new[] { "{}", "[]", "{\"operationId\":\"" + Op() + "\"}", "{\"operationId\":\"" + Op() + "\",\"operationId\":\"" + Op() + "\",\"snapshotId\":\"" + hex32 + "\",\"previewFingerprint\":\"" + hex64 + "\",\"reason\":\"a\",\"checks\":[],\"credential\":\"x\"}" })
            {
                var r = await x.Cm.Send(HttpMethod.Post, RbRoute(E1), raw); Bodies.Add(r.Body);
                Check(r.Code == 400 && Code(r) == "body", "欠落・重複・配列の本文は400 body。実際：" + r.Code + " " + r.Body);
            }
            Check(RoleChecks.Changed(before0, await RoleChecks.All(h)) == "" && Dirs(x.Root, BackupNames.EventPreRollback).Length == 0, "入力の拒否では何も書かず、退避も作らない");

            // ---- 変更を加える（S1）→ プレビュー → 実行の準備 -------------------------------------------------------------------------------------------
            await Apply(x, true);
            h.Clock.Advance(TimeSpan.FromSeconds(1));
            var pv = await Preview(x, E1, snapA);
            Check(pv.Checks.Length == 4 && pv.Users.ToHashSet().SetEquals([x.U[0].Id, x.U[2].Id, x.U[3].Id, x.U[6].Id]), "（前提）影響ユーザーは4人（u1・u3 が戻り、u4・u7 が消える）。実際：" + pv.Checks.Length);
            var prevState = Load(h.DbPath, E1);
            var e2Before = Canon(Load(h.DbPath, E2)); var progressBefore = await h.Db(d => d.EventProgressStates.AsNoTracking().Select(p => p.RowVersion).SingleAsync());

            // ---- 再認証の失敗：400 reauthentication。DBは変わらない（EmailTickets だけ）。退避も作らない ---------------------------------------------------
            var snapState = await RoleChecks.All(h);
            var preBase = 0;
            async Task Unchanged(string label, bool prerbMade = false)
            {
                var changed = RoleChecks.Changed(snapState, await RoleChecks.All(h));
                Check(changed is "" or "EmailTickets", label + "：変わる表は EmailTickets だけ。実際：" + changed);
                Check(prerbMade || Dirs(x.Root, BackupNames.EventPreRollback).Length == preBase, label + "：退避は作られない");
                snapState = await RoleChecks.All(h);
                preBase = Dirs(x.Root, BackupNames.EventPreRollback).Length;
            }
            var reauthCases = new (string Label, Func<Task<Resp>> Run)[]
            {
                ("credentialなし（options未発行）", () => Rb(x, x.Cm, x.Manager, E1, pv, withOptions: false)),
                ("別イベントへの束縛", () => Rb(x, x.Ca, x.Admin, E1, pv, bindEvent: E2)),
                ("別のsnapshotIdの束縛", () => Rb(x, x.Ca, x.Admin, E1, pv, binding: (Op(), new string('c', 32), pv.Fingerprint))),
                ("別のpreviewFingerprintの束縛", () => Rb(x, x.Ca, x.Admin, E1, pv, binding: (Op(), snapA, new string('d', 64)))),
                ("別のoperationIdの束縛", () => Rb(x, x.Ca, x.Admin, E1, pv, binding: (Op(), snapA, pv.Fingerprint))),
            };
            foreach (var (label, run) in reauthCases)
            {
                var r = await run();
                Check(r.Code == 400 && Code(r) == "reauthentication" && Keys(r.Json()).SequenceEqual(["code", "error"]), $"再認証：{label}は400 reauthentication。実際：{r.Code} {r.Body}");
            }
            await Unchanged("束縛違い");
            x.State.NotUserVerified = true;
            var uv = await Rb(x, x.Ca, x.Admin, E1, pv); x.State.NotUserVerified = false;
            Check(uv.Code == 400 && Code(uv) == "reauthentication", "UVなしは400 reauthentication");
            x.State.WrongUser = true;
            var wu = await Rb(x, x.Ca, x.Admin, E1, pv); x.State.WrongUser = false;
            Check(wu.Code == 400 && Code(wu) == "reauthentication", "他人の鍵（操作者と違う）は400 reauthentication");
            await Unchanged("UV・他人の鍵");
            // 期限切れ・別セッション・使用済みのcredentialの再利用
            {
                var opE = Op();
                var o = await x.Ca.Post(ReauthRoute(E1), new Dictionary<string, object?> { ["operationId"] = opE, ["snapshotId"] = snapA, ["previewFingerprint"] = pv.Fingerprint });
                var cred = RollbackCred.Assertion(o.Json().GetProperty("options").GetRawText(), x.KeyIds[x.Admin.Id]);
                h.Clock.Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1));
                var expired = await Rb(x, x.Ca, x.Admin, E1, pv, op: opE, credential: cred);
                Check(expired.Code == 400 && Code(expired) == "reauthentication", "期限切れ（5分超）のcredentialは400 reauthentication");
                var (cA2, _) = await h.Login(x.Admin);
                var o2 = await x.Ca.Post(ReauthRoute(E1), new Dictionary<string, object?> { ["operationId"] = opE, ["snapshotId"] = snapA, ["previewFingerprint"] = pv.Fingerprint });
                var stolen = RollbackCred.Assertion(o2.Json().GetProperty("options").GetRawText(), x.KeyIds[x.Admin.Id]);
                var other = await cA2.Post(RbRoute(E1), new Dictionary<string, object?> { ["operationId"] = opE, ["snapshotId"] = snapA, ["previewFingerprint"] = pv.Fingerprint, ["reason"] = "r", ["checks"] = CheckObjects(pv.Checks), ["credential"] = stolen });
                Check(other.Code == 400 && Code(other) == "reauthentication", "別セッション（盗まれたassertion）は400 reauthentication");
            }
            await Unchanged("期限切れ・別セッション");
            Check(h.Logs.Text.Contains(Sentinel) == false, "ログに理由が出ない");

            // ---- 指紋・チェック・スナップショット・migration・改ざん・受付（Q30）・busy。どれも変えない ---------------------------------------------------
            var wrongFp = await Rb(x, x.Ca, x.Admin, E1, pv, fp: new string('e', 64));
            Check(wrongFp.Code == 409 && Code(wrongFp) == "changed", "previewFingerprint不一致は409 changed。実際：" + wrongFp.Code + " " + wrongFp.Body);
            Check(Dirs(x.Root, BackupNames.EventPreRollback).Length == 0, "指紋不一致では退避ファイルを作らない（事前の読み取り照合で止まる）");
            var cs = pv.Checks;
            foreach (var (label, checks) in new (string, (string, string)[])[]
            {
                ("チェックが不足", cs[1..]), ("チェックが空", []), ("余分なチェック", [.. cs, (new string('9', 32), new string('9', 64))]),
                ("changeHashの違い", [(cs[0].Key, new string('7', 64)), .. cs[1..]]), ("keyの違い", [(new string('8', 32), cs[0].Hash), .. cs[1..]]),
            })
            {
                var r = await Rb(x, x.Ca, x.Admin, E1, pv, checks: checks);
                Check(r.Code == 400 && Code(r) == "checks", $"{label}は400 checks。実際：{r.Code} {r.Body}");
            }
            await Unchanged("チェックの不一致（退避はトランザクションの前に作られ、残る）", prerbMade: true);
            var wrongSnap = await Rb(x, x.Ca, x.Admin, E1, pv, snap: new string('c', 32));
            Check(wrongSnap.Code == 404, "存在しないsnapshotIdは404。実際：" + wrongSnap.Code);
            var snapE2 = await TakeSnapshot(x, E2); snapState = await RoleChecks.All(h); // （別イベントの取得が書いた監査を基準に含める）
            var otherEventSnap = await Rb(x, x.Ca, x.Admin, E1, pv, snap: snapE2);
            Check(otherEventSnap.Code == 404 && otherEventSnap.Body == wrongSnap.Body, "別イベントのsnapshotIdは404（不明と同じ本文）");
            await Unchanged("指紋・チェック・スナップショット");

            // 形の不一致：保管にある列が稼働中に無い（改名・削除）と、戻せない（409 incompatible）。migrationが増えただけなら戻せる（上の成功の前提）。
            await Sql(h, "ALTER TABLE EventComments RENAME COLUMN Body TO BodyZz");
            var inc = await Rb(x, x.Ca, x.Admin, E1, pv); var incPreview = await PreviewRaw(x, x.Ca, E1, snapA);
            Check(inc.Code == 409 && Code(inc) == "incompatible" && incPreview.Code == 409 && Code(incPreview) == "incompatible", "保管にある列が無いと409 incompatible（プレビューと実行）。実際：" + inc.Code + " " + inc.Body);
            Check(inc.Body.Contains("保存の形が変わった", StringComparison.Ordinal) && !inc.Body.Contains("Body", StringComparison.Ordinal) && !inc.Body.Contains("migration", StringComparison.OrdinalIgnoreCase), "理由は利用者に分かる言葉で出る（表名・列名・migrationを出さない）");
            await Sql(h, "ALTER TABLE EventComments RENAME COLUMN BodyZz TO Body");
            await Unchanged("形の不一致");

            // 改ざん：verified.json のsha256と合わない（500 verify）。
            var entry = EventSnapshotStore.Find(x.Root, E1, snapA)!;
            var original = File.ReadAllBytes(entry.FilePath);
            File.WriteAllBytes(entry.FilePath, [.. original, 0]);
            var tampered = await Rb(x, x.Ca, x.Admin, E1, pv);
            File.WriteAllBytes(entry.FilePath, original);
            Check(tampered.Code == 500 && Code(tampered) == "verify", "改ざんされたスナップショットは500 verify。実際：" + tampered.Code + " " + tampered.Body);
            await Unchanged("改ざん");

            // 受付（チェックイン）の記録が1件でもあれば拒否（Q30=C）。プレビューでも示す。再認証は消費しない。
            await Sql(h, $"INSERT INTO EventReceptions (Id,EventId,UserId,At,ActorId,Method,Note) VALUES ('rb-rc1','rb-e1',{Q(x.U[0].Id)},'2026-10-05T00:00:00.000Z',{Q(x.Manager.Id)},'Manual','')");
            var rec = await Rb(x, x.Ca, x.Admin, E1, pv); var recPreview = await PreviewRaw(x, x.Ca, E1, snapA);
            Check(rec.Code == 409 && Code(rec) == "reception-exists" && recPreview.Code == 409 && Code(recPreview) == "reception-exists", "受付の記録があると409 reception-exists（実行・プレビュー）。実際：" + rec.Code + " " + rec.Body);
            Check(await Used(h) == 0, "受付の記録による拒否では再認証を消費しない（発行したticketは未使用のまま）");
            await Sql(h, "UPDATE EventReceptions SET CancelledAt='2026-10-05T01:00:00.000Z', CancelledBy='" + x.Manager.Id + "' WHERE Id='rb-rc1'");
            Check((await Rb(x, x.Ca, x.Admin, E1, pv)).Code == 409, "取り消し済みの受付の記録も数える（拒否側）");
            await Sql(h, "DELETE FROM EventReceptions WHERE Id='rb-rc1'");
            await Unchanged("受付");

            // busy：他が backup.lock を保持している間は409 busy。退避は作られず、DBは変わらない。
            await Sql(h, "DELETE FROM EventReceptions WHERE Id='rb-rc1'");
            using (new FileStream(Path.Combine(x.Root, BackupRunner.LockFileName), new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None }))
            {
                var busy = await Rb(x, x.Ca, x.Admin, E1, pv);
                Check(busy.Code == 409 && Code(busy) == "busy", "backup.lock を他が保持中は409 busy。実際：" + busy.Code + " " + busy.Body);
            }
            await Unchanged("busy");

            // 実行中に担当を外された（トランザクション直前のフックで）：404で何も変えない。
            await Sql(h, $"INSERT INTO EventAdmins (EventId,UserId,GrantedAt) VALUES ('rb-e1',{Q(x.Other.Id)},'2026-01-01T00:00:00.000Z')");
            var (coAdmin, _) = await h.Login(x.Other);
            var keyOther = x.KeyIds[x.Other.Id];
            x.Hook.OnStage = async s => { if (s == "before-begin") await Exec(h, $"DELETE FROM EventAdmins WHERE UserId={Q(x.Other.Id)} AND EventId='rb-e1'"); };
            var revoked = await Rb(x, coAdmin, x.Other, E1, pv);
            x.Hook.OnStage = null;
            Check(revoked.Code == 404, "実行中に担当を外されたら404（トランザクション内の権限再確認）。実際：" + revoked.Code + " " + revoked.Body);
            await Unchanged("担当の解除", prerbMade: true);
            Check(await OpCount(h) == 0, "（再確認）ここまでで操作記録は0件");

            // トランザクション直前の変更（フックで差し込む）：409 changed。DBは差し込まれた変更だけ。
            x.Hook.OnStage = async s => { if (s == "before-begin") await Exec(h, $"UPDATE SongParts SET AssignedUserId={Q(x.U[4].Id)}, PhaseId={Q(E1 + ":hidden")} WHERE Id='rb-p3'"); };
            var raced = await Rb(x, x.Ca, x.Admin, E1, pv);
            x.Hook.OnStage = null;
            Check(raced.Code == 409 && Code(raced) == "changed", "トランザクション直前の変更は409 changed。実際：" + raced.Code + " " + raced.Body);
            preBase = Dirs(x.Root, BackupNames.EventPreRollback).Length;
            var afterRace = Load(h.DbPath, E1);
            Check(afterRace["SongParts"]["Trb-p3"]["AssignedUserId"] == "T" + x.U[4].Id, "差し込まれた変更だけが残る（ロールバックは何も変えていない）");
            await Sql(h, $"UPDATE SongParts SET AssignedUserId={Q(x.U[3].Id)} WHERE Id='rb-p3'"); // 元の S1 に戻す
            Check(Canon(Load(h.DbPath, E1)) == Canon(prevState), "（前提）S1 に戻した");
            pv = await Preview(x, E1, snapA);

            // ---- トランザクション内の再確認（T2）：サービス側の事前照合の後に状況を作り、トランザクション内の判定だけが捕まえる -------------------------------------------
            // (a) 受付の記録（Q30=C）：事前照合の後（before-begin）に入れる → 409 reception-exists。
            x.Hook.OnStage = async st => { if (st == "before-begin") await Exec(h, $"INSERT INTO EventReceptions (Id,EventId,UserId,At,ActorId,Method,Note) VALUES ('rb-rc3','rb-e1',{Q(x.U[0].Id)},'2026-10-05T00:00:00.000Z',{Q(x.Manager.Id)},'Manual','')"); };
            var recTx = await Rb(x, x.Ca, x.Admin, E1, pv);
            x.Hook.OnStage = null;
            await Sql(h, "DELETE FROM EventReceptions WHERE Id='rb-rc3'");
            Check(recTx.Code == 409 && Code(recTx) == "reception-exists" && Canon(Load(h.DbPath, E1)) == Canon(prevState) && await OpCount(h) == 0, "(a) トランザクション内の受付の再確認：409 reception-exists・何も変わらない。実際：" + recTx.Code + " " + recTx.Body);
            // (b) 冪等の再照合（17-2）：同じ operationId の完了済み記録が、サービスの事前照合の後に現れる。同じ内容は保存済みの結果（replayed:true）、内容違いは409 operationId。
            static string Sha(string v) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(v)));
            async Task<Resp> Injected(string requestHash)
            {
                var opB = Op(); const string reasonB = "冪等の再照合の検査";
                var keyB = "erb:" + Sha(JsonSerializer.Serialize(new[] { x.Admin.Id, E1, opB }));
                var ownHash = Sha(JsonSerializer.Serialize(new object[] { snapA, pv.Fingerprint, reasonB, pv.Checks.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => new[] { c.Key, c.Hash }).ToArray() }));
                x.Hook.OnStage = async st =>
                {
                    if (st == "before-begin")
                        await Exec(h, "INSERT INTO EventRollbackOperations (Id,EventId,ActorId,RequestHash,SnapshotId,SnapshotKind,SnapshotAt,PreRollbackSnapshotId,PreRollbackAt,PreviewFingerprint,Reason,AffectedUsers,NotificationState,AcceptedAt,ResultJson) " +
                            $"VALUES ({Q(keyB)},'rb-e1',{Q(x.Admin.Id)},{Q(requestHash == "" ? ownHash : requestHash)},{Q(snapA)},'manual',1,{Q(new string('f', 32))},1,{Q(pv.Fingerprint)},'事前の記録',99,'Unconnected',1234," +
                            "'{\"counts\":{\"users\":99,\"answersChangedUsers\":0,\"commentsAdded\":0,\"commentsRemoved\":0,\"commentsChanged\":0,\"songsAdded\":0,\"songsRemoved\":0},\"tables\":{}}')");
                };
                var r = await Rb(x, x.Ca, x.Admin, E1, pv, op: opB, reason: reasonB);
                x.Hook.OnStage = null;
                return r;
            }
            var idemSame = await Injected("");
            var idemJ = idemSame.Json();
            Check(idemSame.Code == 200 && idemJ.GetProperty("replayed").GetBoolean() && idemJ.GetProperty("rollback").GetProperty("affectedUsers").GetInt32() == 99 && idemJ.GetProperty("rollback").GetProperty("at").GetInt64() == 1234 &&
                  Canon(Load(h.DbPath, E1)) == Canon(prevState) && await OpCount(h) == 1 && !await h.Db(d => d.Audits.AnyAsync(a => a.Action == "EventRolledBack")),
                "(b) トランザクション内の冪等の再照合（同じ内容）：200 replayed:true・保存済みの値（99人・at=1234）・何も変えない。実際：" + idemSame.Code + " " + idemSame.Body);
            await Sql(h, "DELETE FROM EventRollbackOperations");
            var idemOther = await Injected(new string('e', 64));
            Check(idemOther.Code == 409 && Code(idemOther) == "operationId" && Canon(Load(h.DbPath, E1)) == Canon(prevState) && await OpCount(h) == 1, "(b) トランザクション内の冪等の再照合（内容違い）：409 operationId・何も変えない。実際：" + idemOther.Code + " " + idemOther.Body);
            await Sql(h, "DELETE FROM EventRollbackOperations");
            // (c) 退避と稼働中DBの照合（17-4）：退避の読み取り中だけ稼働中の状態が違い、トランザクションの時点では元に戻っている。
            //     （17-3 の指紋は現在の状態が元どおりなので一致し、退避だけが違う＝17-4 だけが捕まえる）。
            x.Hook.OnStage = async st =>
            {
                if (st == "prerb-copy") await Exec(h, $"UPDATE SongParts SET AssignedUserId={Q(x.U[4].Id)} WHERE Id='rb-p3'");
                if (st == "prerb-written") await Exec(h, $"UPDATE SongParts SET AssignedUserId={Q(x.U[3].Id)} WHERE Id='rb-p3'");
            };
            var preFp = await Rb(x, x.Ca, x.Admin, E1, pv);
            x.Hook.OnStage = null;
            Check(preFp.Code == 409 && Code(preFp) == "changed" && Canon(Load(h.DbPath, E1)) == Canon(prevState) && await OpCount(h) == 0, "(c) 退避が今の状態と違えば409 changed（17-4）・何も変えない。実際：" + preFp.Code + " " + preFp.Body);
            // D1：範囲外の既存の不整合（FK違反）があっても、ロールバックは止まらない（foreign_key_check は対象表と操作記録だけ）。
            await Exec(h, $"PRAGMA foreign_keys=OFF; INSERT INTO PartStartPreferences (EventId,UserId,PartId,Enabled,Version,ChangedAt) VALUES ('no-such-event',{Q(x.U[0].Id)},'x',0,1,1)");
            Check(await h.Db(d => d.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM PartStartPreferences WHERE EventId = 'no-such-event'").SingleAsync()) == 1, "（前提）範囲外の不整合な行を入れた");
            preBase = Dirs(x.Root, BackupNames.EventPreRollback).Length;

            // ---- 保管のあとで、列・表・migrationが増えた状態（取り消し申請が承認待ちで残る登録）から戻す ----------------------------------------------------
            await Sql(h, "ALTER TABLE SongParts ADD COLUMN ZzAdded TEXT NULL", "ALTER TABLE Songs ADD COLUMN ZzDefaulted INTEGER NOT NULL DEFAULT 7",
                "CREATE TABLE ZzNewTable (Id TEXT NOT NULL PRIMARY KEY)", "INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES ('99999999999999_Synthetic', '10.0.0')",
                $"INSERT INTO SelfReleaseRequests (Id,EventId,UserId,Target,Reason,Status,CreatedAt) VALUES ('rb-sr1','rb-e1',{Q(x.U[0].Id)},'spectator','検査の理由',  'Pending',1760000000)");
            var selfReleaseBefore = await h.Db(d => d.Database.SqlQueryRaw<string>("SELECT Id || '|' || EventId || '|' || UserId || '|' || Target || '|' || Reason || '|' || Status || '|' || CreatedAt AS Value FROM SelfReleaseRequests ORDER BY Id").ToListAsync());
            Check(selfReleaseBefore.Count == 1, "（前提）承認待ちの取り消し申請が1件残っている");
            pv = await Preview(x, E1, snapA); prevState = Load(h.DbPath, E1); e2Before = Canon(Load(h.DbPath, E2));
            Check(pv.Users.Length > 0, "保管のあとにmigration・列・表が増えても、プレビューできる（一覧の完全一致を見ない）");

            // ---- 成功 ------------------------------------------------------------------------------------------------------------------------------
            var tablesBefore = await RoleChecks.All(h);
            var ticketsBefore = await h.Db(d => d.EmailTickets.CountAsync());
            var opId = Op(); const string reasonOk = "検査の理由 " + Sentinel;
            var ok = await Rb(x, x.Ca, x.Admin, E1, pv, op: opId, reason: reasonOk);
            var j = ok.Json();
            Check(ok.Code == 200 && Keys(j).SequenceEqual(["replayed", "rollback", "state"]) && j.GetProperty("state").GetString() == "completed" && !j.GetProperty("replayed").GetBoolean() &&
                  ok.Headers.Contains("no-store", StringComparison.OrdinalIgnoreCase), "成功は200 completed・キー固定・no-store。実際：" + ok.Code + " " + ok.Body);
            var rb = j.GetProperty("rollback");
            Check(Keys(rb).SequenceEqual(["affectedUsers", "at", "counts", "notification", "operationId", "preRollback", "snapshot"]) && rb.GetProperty("operationId").GetString() == opId && rb.GetProperty("affectedUsers").GetInt32() == 4 &&
                  rb.GetProperty("at").GetInt64() == h.Clock.Now.ToUnixTimeSeconds() && rb.GetProperty("snapshot").GetProperty("snapshotId").GetString() == snapA && rb.GetProperty("snapshot").GetProperty("kind").GetString() == "manual" &&
                  Keys(rb.GetProperty("counts")).SequenceEqual(["answersChangedUsers", "commentsAdded", "commentsChanged", "commentsRemoved", "songsAdded", "songsRemoved", "users"]) && rb.GetProperty("counts").GetProperty("users").GetInt32() == 4,
                "応答のキー・値（4人・manual・counts）");
            Check(rb.GetProperty("notification").GetProperty("state").GetString() == "queued" && Keys(rb.GetProperty("notification")).SequenceEqual(["state"]), "通知は「積んだ（queued）」。送信済みとは言わない（送信は別の周期）");
            var preId = rb.GetProperty("preRollback").GetProperty("snapshotId").GetString()!;
            var preDirs = Dirs(x.Root, BackupNames.EventPreRollback);
            Check(preDirs.Length == preBase + 1 && preDirs.Any(d => EventSnapshotStore.SnapshotIdFor(d, E1) == preId) && rb.GetProperty("preRollback").GetProperty("at").GetInt64() > 0, "直前の退避（event-prerb-*）が1件でき、応答のIDと一致する");
            var preEntry = EventSnapshotStore.Find(x.Root, E1, preId)!;
            Check(preEntry.Kind == "prerb" && EventSnapshotStore.VerifyFile(preEntry) && preEntry.Reason == reasonOk && preEntry.ActorId == x.Admin.Id, "退避は検証済み（verified.jsonと一致）・種類prerb・理由と操作者が記録されている");
            Check(Canon(Load(preEntry.FilePath, null)) == Canon(prevState), "退避の中身は実行前の状態そのもの（全表の行が一致）");
            var list = await x.Ca.Get(SnapRoute(E1)); // 一覧の reason にだけ理由が出る（全応答の検査の対象にしない）
            var prerbItem = list.Json().GetProperty("snapshots").EnumerateArray().Single(s => s.GetProperty("snapshotId").GetString() == preId);
            Check(prerbItem.GetProperty("kind").GetString() == "prerb" && prerbItem.GetProperty("restorable").GetBoolean() && prerbItem.GetProperty("reason").GetString() == reasonOk, "一覧に kind=prerb で出る（理由つき・戻せる）");

            // E-1：戻した後の15表がスナップショットと一致。E-6：版。E-7：EventPushRules。
            AssertRestored(h, EventSnapshotStore.Find(x.Root, E1, snapA)!.FilePath, E1, prevState, "ロールバック後");
            var after = Load(h.DbPath, E1);
            Check(after["SessionEvents"].Values.Single()["HasEverRegistrationPhase"] == "I1" && after["SessionEvents"].Values.Single()["ImportHistoryKnown"] == "I1" &&
                  Load(EventSnapshotStore.Find(x.Root, E1, snapA)!.FilePath, null)["SessionEvents"].Values.Single()["HasEverRegistrationPhase"] == "I0", "D2：一度 true になった HasEverRegistrationPhase・ImportHistoryKnown は、スナップショットが false でも true のまま残る");
            Check(await h.Db(d => d.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM PartStartPreferences WHERE EventId = 'no-such-event'").SingleAsync()) == 1, "D1：範囲外の不整合な行があっても成功し、その行には触れない");
            var rules = after["EventPushRules"];
            Check(rules.Values.All(r => r["Enabled"] != "I0" || r["ArmedAt"] == "NULL" && r["ArmedProgressVersion"] == "NULL"), "無効の行は ArmedAt・ArmedProgressVersion が空");
            var nowSec = h.Clock.Now.ToUnixTimeSeconds();
            await using (var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = h.DbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
            {
                c.Open();
                using var q = c.CreateCommand(); q.CommandText = "SELECT \"Enabled\", \"ArmedAt\", \"ArmedProgressVersion\" FROM \"EventPushRules\" WHERE \"EventId\"='rb-e1' AND \"Kind\"='OpeningReminder'";
                using var r = q.ExecuteReader(); r.Read();
                Check(r.GetInt64(0) == 1 && r.GetInt64(1) == nowSec && r.GetInt64(2) == progressBefore, "有効に戻った EventPushRules は ArmedAt＝実行時点・ArmedProgressVersion＝現在の進行の版（スナップショットの古い値を戻さない）");
            }
            var changedTables = RoleChecks.Changed(tablesBefore, await RoleChecks.All(h)).Split(',');
            Check(changedTables.All(t => AllowedChanged.Contains(t)) && changedTables.Contains("EventRollbackOperations") && changedTables.Contains("EventRollbackAffectedUsers") && changedTables.Contains("Audits"),
                "変わる表は対象15表・操作記録・影響ユーザー・Audits・EmailTickets だけ。実際：" + string.Join(",", changedTables));
            Check(Canon(Load(h.DbPath, E2)) == e2Before, "他イベント（E2）は不変");
            Check((await h.Db(d => d.Database.SqlQueryRaw<string>("SELECT Id || '|' || EventId || '|' || UserId || '|' || Target || '|' || Reason || '|' || Status || '|' || CreatedAt AS Value FROM SelfReleaseRequests ORDER BY Id").ToListAsync())).SequenceEqual(selfReleaseBefore),
                "対象外の表（承認待ちの取り消し申請）は、戻したあとも同じ（食い違いが出ない）");
            Check(await h.Db(d => d.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM SongParts WHERE ZzAdded IS NOT NULL").SingleAsync()) == 0 && await h.Db(d => d.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM Songs WHERE ZzDefaulted <> 7").SingleAsync()) == 0,
                "保管のあとで増えた列は、戻したあとも省略値のまま（NULL可の列はNULL、既定値のある列は既定値）");
            Check(await h.Db(d => d.EventProgressStates.AsNoTracking().Select(p => p.RowVersion).SingleAsync()) == progressBefore && await h.Db(d => d.EventAdmins.CountAsync(a => a.EventId == E1)) == 1, "当日進行・権限（EventAdmins）は不変");
            Check(await h.Db(d => d.EmailTickets.CountAsync()) <= ticketsBefore + 1 && await Used(h) > 0, "再認証のticketは使用済みになる");

            // 記録：操作・影響ユーザー・監査
            var op = await h.Db(d => d.EventRollbackOperations.AsNoTracking().SingleAsync());
            var affected = await h.Db(d => d.EventRollbackAffectedUsers.AsNoTracking().ToListAsync());
            Check(op.EventId == E1 && op.ActorId == x.Admin.Id && op.SnapshotId == snapA && op.SnapshotKind == "manual" && op.PreRollbackSnapshotId == preId && op.PreviewFingerprint == pv.Fingerprint && op.Reason == reasonOk &&
                  op.AffectedUsers == 4 && op.NotificationState == "Queued" && op.AcceptedAt == nowSec && op.Id.StartsWith("erb:") && op.Id.Length == 68 && op.RequestHash.Length == 64,
                "EventRollbackOperations に1行（値・NotificationState=Queued）");
            Check(op.ResultJson.Contains("\"counts\"") && op.ResultJson.Contains("\"tables\"") && !op.ResultJson.Contains(x.Admin.Id) && x.U.All(u => !op.ResultJson.Contains(u.Id)) && !op.ResultJson.Contains(Sentinel), "ResultJson は件数だけ（利用者ID・理由を含まない）");
            Check(affected.Count == 4 && affected.All(a => a.OperationId == op.Id && a.NoticeState == "Queued" && a.UserStatus == "active") && affected.Select(a => a.UserId).ToHashSet().SetEquals(pv.Users) &&
                  affected.Single(a => a.UserId == x.U[0].Id).Change == "added" && affected.Single(a => a.UserId == x.U[3].Id).Change == "removed", "EventRollbackAffectedUsers が影響一覧と一致（added／removed・Queued）");
            var audit = await h.Db(d => d.Audits.AsNoTracking().Where(a => a.Action == "EventRolledBack").ToListAsync());
            Check(audit.Count == 1 && audit[0].Id == op.Id && audit[0].EntityId == E1 && audit[0].ActorId == x.Admin.Id && audit[0].At == nowSec &&
                  audit[0].Detail!.StartsWith("ロールバック：") && audit[0].Detail!.EndsWith("（手動）の時点へ；参加登録の変更 4 人") && !audit[0].Detail!.Contains(Sentinel) && !audit[0].Detail!.Contains("理由") && !audit[0].Detail!.Contains(snapA) &&
                  x.U.All(u => !audit[0].Detail!.Contains(u.Id)) && x.U.All(u => !audit[0].Detail!.Contains("利用者")), "監査 EventRolledBack が1行（同じID・要約に理由・名前・IDを含まない）。実際：" + audit.FirstOrDefault()?.Detail);
            var auditView = await x.Ca.Get($"/api/ui/events/{E1}/audit"); Bodies.Add(auditView.Body);
            Check(auditView.Code == 200 && auditView.Body.Contains("イベントのロールバック") && auditView.Body.Contains("スナップショットの取得") && !auditView.Body.Contains("その他の操作") && !auditView.Body.Contains(Sentinel), "イベント監査に日本語の種別名が出る（その他の操作にならない）。理由は出ない");

            // ---- 冪等：同じ operationId・同じ内容の再送は保存済みの結果（再認証を消費しない・退避も作らない・DB不変）。内容違いは409 ------------------------------------
            var snapIdem = await RoleChecks.All(h); var usedIdem = await Used(h);
            var replay = await Rb(x, x.Ca, x.Admin, E1, pv, op: opId, reason: reasonOk, withOptions: false);
            Check(replay.Code == 200 && replay.Json().GetProperty("replayed").GetBoolean() && replay.Json().GetProperty("rollback").GetRawText() == rb.GetRawText(), "同じ内容の再送は200 replayed:true・同じ結果。実際：" + replay.Code + " " + replay.Body);
            Check(await Used(h) == usedIdem && Dirs(x.Root, BackupNames.EventPreRollback).Length == preBase + 1 && await OpCount(h) == 1 && RoleChecks.Changed(snapIdem, await RoleChecks.All(h)) == "", "再送は再認証を消費せず、退避を作らず、DBを変えない（1回分だけ）");
            var conflictOp = await Rb(x, x.Ca, x.Admin, E1, pv, op: opId, reason: "別の理由");
            Check(conflictOp.Code == 409 && Code(conflictOp) == "operationId" && await OpCount(h) == 1, "同じ operationId で内容が違えば409 operationId");
            // 受付の記録ができた後でも、保存済みの結果の再送は返せる（新規の実行は拒否される）。
            await Sql(h, $"INSERT INTO EventReceptions (Id,EventId,UserId,At,ActorId,Method,Note) VALUES ('rb-rc2','rb-e1',{Q(x.U[0].Id)},'2026-10-05T00:00:00.000Z',{Q(x.Manager.Id)},'Manual','')");
            Check((await Rb(x, x.Ca, x.Admin, E1, pv, op: opId, reason: reasonOk, withOptions: false)).Code == 200, "受付の記録ができた後でも、保存済みの結果の再送は200");
            await Sql(h, "DELETE FROM EventReceptions WHERE Id='rb-rc2'");

            // ---- 往復（E-3）：直前の退避（prerb）を選んで戻すと、ロールバック前の状態に戻る ------------------------------------------------------------
            h.Clock.Advance(TimeSpan.FromSeconds(5));
            var preRound = await Preview(x, E1, preId);
            var stateBeforeRound = Load(h.DbPath, E1);
            Check(preRound.Checks.Length == 4, "（前提）prerb のプレビューも4人");
            var round = await Rb(x, x.Ca, x.Admin, E1, preRound);
            Check(round.Code == 200 && round.Json().GetProperty("rollback").GetProperty("snapshot").GetProperty("kind").GetString() == "prerb", "prerb を選んだロールバックは200（kind=prerb）。実際：" + round.Code + " " + round.Body);
            AssertRestored(h, preEntry.FilePath, E1, stateBeforeRound, "往復");
            Check(Dirs(x.Root, BackupNames.EventPreRollback).Length == preBase + 2 && await OpCount(h) == 2, "往復でも直前の退避ができ、操作記録は2件");
            Check((await Preview(x, E1, preId)).Checks.Length == 0, "往復の後、prerb との差（参加登録）は0人");
            var emptyRound = await Rb(x, x.Ca, x.Admin, E1, await Preview(x, E1, preId));
            Check(emptyRound.Code == 200 && emptyRound.Json().GetProperty("rollback").GetProperty("affectedUsers").GetInt32() == 0, "影響0人（チェックなし）でも実行でき、affectedUsers=0・通知は不要（not-required）。実際：" + emptyRound.Body);
            Check(emptyRound.Json().GetProperty("rollback").GetProperty("notification").GetProperty("state").GetString() == "not-required", "影響0人の通知は not-required（宛先なし。送るものがない）");

            // ---- 並行（E-11）：同時の2実行のうち実行できるのは1つだけ ---------------------------------------------------------------------------------
            await Apply(x, true);
            h.Clock.Advance(TimeSpan.FromSeconds(2));
            var pvC = await Preview(x, E1, snapA);
            var opsBefore = await OpCount(h);
            h.Clock.Advance(TimeSpan.FromMinutes(6));
            async Task<(string Op, string Cred)> Prepare()
            {
                var o = Op();
                var res = await x.Ca.Post(ReauthRoute(E1), new Dictionary<string, object?> { ["operationId"] = o, ["snapshotId"] = snapA, ["previewFingerprint"] = pvC.Fingerprint });
                return (o, RollbackCred.Assertion(res.Json().GetProperty("options").GetRawText(), x.KeyIds[x.Admin.Id]));
            }
            var p1 = await Prepare(); var p2 = await Prepare();
            Task<Resp> Fire((string Op, string Cred) p) => x.Ca.Post(RbRoute(E1), new Dictionary<string, object?> { ["operationId"] = p.Op, ["snapshotId"] = snapA, ["previewFingerprint"] = pvC.Fingerprint, ["reason"] = "並行", ["checks"] = CheckObjects(pvC.Checks), ["credential"] = p.Cred });
            var both = await Task.WhenAll(Fire(p1), Fire(p2));
            foreach (var r in both) Bodies.Add(r.Body);
            Check(both.Count(r => r.Code == 200) == 1 && both.Where(r => r.Code != 200).All(r => r.Code == 409 && Code(r) is "busy" or "changed") && await OpCount(h) == opsBefore + 1,
                "同時の2実行は1つだけ成功し、もう一方は409 busy／changed（操作記録は1件だけ増える）。実際：" + string.Join(",", both.Select(r => r.Code + Code(r))));
            // 同じ operationId・同じ内容の同時送信：1回分だけ実行される。
            await Apply(x, true);
            h.Clock.Advance(TimeSpan.FromSeconds(2));
            var pvD = await Preview(x, E1, snapA); var opsD = await OpCount(h);
            h.Clock.Advance(TimeSpan.FromMinutes(6));
            var sameOp = Op();
            async Task<string> Cred()
            {
                var res = await x.Ca.Post(ReauthRoute(E1), new Dictionary<string, object?> { ["operationId"] = sameOp, ["snapshotId"] = snapA, ["previewFingerprint"] = pvD.Fingerprint });
                return RollbackCred.Assertion(res.Json().GetProperty("options").GetRawText(), x.KeyIds[x.Admin.Id]);
            }
            var cr1 = await Cred(); var cr2 = await Cred();
            Task<Resp> Fire2(string cred) => x.Ca.Post(RbRoute(E1), new Dictionary<string, object?> { ["operationId"] = sameOp, ["snapshotId"] = snapA, ["previewFingerprint"] = pvD.Fingerprint, ["reason"] = "並行（同じ操作）", ["checks"] = CheckObjects(pvD.Checks), ["credential"] = cred });
            var same = await Task.WhenAll(Fire2(cr1), Fire2(cr2));
            foreach (var r in same) Bodies.Add(r.Body);
            Check(await OpCount(h) == opsD + 1 && same.Count(r => r.Code == 200 && !r.Json().GetProperty("replayed").GetBoolean()) == 1,
                "同じ operationId の同時送信は1回分だけ実行される。実際：" + string.Join(",", same.Select(r => r.Code + Code(r))));
            Check(Canon(Load(h.DbPath, E2)) == e2Before, "（最後）E2 の対象15表すべてが、全てのロールバックの後も不変（T1）");
        }
        finally { await Stop(x); }
    }

    // 公開済みのイベントは、ロールバックで非表示へ戻さない（QNT40補足）。取得時は非表示、いまは公開（手動で閲覧）→ 実行・プレビューとも409 published-hidden。
    // 再認証は消費せず、操作の記録・DBは変わらない。
    static async Task RunPublishedHiddenAsync()
    {
        var x = await Start(o => o.EventRollbackReauthFailureLimit = 100000);
        try
        {
            var h = x.H;
            await Apply(x, false);
            await Sql(h, "INSERT INTO Phases (Id,EventId,Kind,Name,MaxPicks,IsActive,SortOrder) VALUES ('rb-e1:view','rb-e1','View','閲覧',0,0,9)");
            var snap = await TakeSnapshot(x, E1);
            var pv = await Preview(x, E1, snap);
            Check(true, "（前提）非表示の状態のスナップショットを取得し、非表示のうちはプレビューできる");
            await Sql(h, "UPDATE Phases SET IsActive=0 WHERE Id='rb-e1:hidden'", "UPDATE Phases SET IsActive=1 WHERE Id='rb-e1:view'", "UPDATE SessionEvents SET ManualPhaseOverride=1 WHERE Id='rb-e1'");
            var before = Canon(Load(h.DbPath, E1)); var ops = await OpCount(h);
            var run = await Rb(x, x.Ca, x.Admin, E1, pv); var prev = await PreviewRaw(x, x.Ca, E1, snap);
            Check(run.Code == 409 && Code(run) == "published-hidden" && prev.Code == 409 && Code(prev) == "published-hidden", "公開済みを非表示へ戻すロールバックは409 published-hidden（実行・プレビュー）。実際：" + run.Code + " " + run.Body);
            Check(run.Body.Contains("一度公開したイベントは非表示へ戻せない", StringComparison.Ordinal), "理由は利用者に分かる言葉で出る");
            Check(await Used(h) == 0 && await OpCount(h) == ops && Canon(Load(h.DbPath, E1)) == before, "拒否では再認証を消費せず、操作の記録もイベントの状態も変わらない");
            await Sql(h, "UPDATE SessionEvents SET ManualPhaseOverride=0 WHERE Id='rb-e1'", "UPDATE Phases SET IsActive=0 WHERE Id='rb-e1:view'", "UPDATE Phases SET IsActive=1 WHERE Id='rb-e1:hidden'");
            var ok = await PreviewRaw(x, x.Ca, E1, snap);
            Check(ok.Code == 200, "いまも非表示なら（公開していないので）プレビューは通る。実際：" + ok.Code);
        }
        finally { await Stop(x); }
    }

    // 途中失敗（E-10）・一意索引の衝突（E-9）：全表がロールバック前と一致する（変わるのは EmailTickets だけ）。
    static async Task RunFaultsAsync()
    {
        var x = await Start();
        try
        {
            var h = x.H;
            await Apply(x, false);
            var snapA = await TakeSnapshot(x, E1);
            await Apply(x, true);
            h.Clock.Advance(TimeSpan.FromSeconds(2));
            var pv = await Preview(x, E1, snapA);
            var s0 = await RoleChecks.All(h); var state0 = Canon(Load(h.DbPath, E1));
            var oldErr = Console.Error; var err = new StringWriter(); Console.SetError(err);
            try {
            var stages = new[] { "prerb-written", "before-begin", "begin", "table:SessionEvents", "table:Phases", "table:Songs", "table:SongParts", "table:EventQuestionAnswers", "table:EventParticipantStates", "table:EventPushRules",
                "table:EventThemePreferences", "push-rules", "operation", "affected-users", "audit", "notice-done", "before-commit" };
            foreach (var stage in stages)
            {
                x.Hook.OnStage = s => s == stage ? throw new InvalidOperationException("注入した失敗 " + stage) : Task.CompletedTask;
                var r = await Rb(x, x.Ca, x.Admin, E1, pv);
                x.Hook.OnStage = null;
                Check(r.Code == 500 && Code(r) == "failed" && r.Json().GetProperty("state").GetString() == "failed" && !r.Body.Contains("注入した失敗"), $"段階 {stage} の失敗は500 failed（例外本文を出さない）。実際：{r.Code} {r.Body}");
                var changed = RoleChecks.Changed(s0, await RoleChecks.All(h));
                Check(changed is "" or "EmailTickets", $"段階 {stage} の失敗後、全表が実行前と一致（変わるのは EmailTickets だけ）。実際：{changed}");
                Check(Canon(Load(h.DbPath, E1)) == state0 && await OpCount(h) == 0 && !await h.Db(d => d.Audits.AnyAsync(a => a.Action == "EventRolledBack")), $"段階 {stage} の失敗後、対象表・操作記録・監査が増えない");
                s0 = await RoleChecks.All(h);
            }
            // L1：想定外の例外（パスを含む UnauthorizedAccessException）も固定語の失敗に丸め、応答にも標準エラーにも出さない。
            x.Hook.OnStage = st => st == "begin" ? throw new UnauthorizedAccessException("/secret/path/" + Sentinel) : Task.CompletedTask;
            var ua = await Rb(x, x.Ca, x.Admin, E1, pv);
            x.Hook.OnStage = null;
            Check(ua.Code == 500 && Code(ua) == "failed" && !ua.Body.Contains("/secret") && err.ToString().Split('\n').Count(l => l.StartsWith("SEM_EVENT_ROLLBACK_FAILED stage=failed")) >= stages.Length + 1, "L1：失敗の段階（固定語）が標準エラーに1行ずつ出る。実際：" + ua.Code);
            var errText = err.ToString();
            Check(!errText.Contains("/secret") && !errText.Contains(Sentinel) && !errText.Contains("/tmp") && !errText.Contains("注入した") && !errText.Contains("Exception") && !errText.Contains("@") &&
                  errText.Split('\n', StringSplitOptions.RemoveEmptyEntries).All(l => l.StartsWith("SEM_EVENT_ROLLBACK_FAILED stage=") || l.StartsWith("SEM_EVENT_SNAPSHOT_FAILED stage=")), "L1：標準エラーには固定語の段階だけ（パス・理由・例外本文を出さない）。実際：" + errText[..Math.Min(300, errText.Length)]);
            Check(!h.Logs.Text.Contains("/secret/path") && !h.Logs.Text.Contains(Sentinel), "L1：アプリのログにパス・理由が出ない");
            Check(Dirs(x.Root, BackupNames.EventPreRollback).Length >= 1, "（参考）退避ファイルは残る（保持で消える）");
            var good = await Rb(x, x.Ca, x.Admin, E1, pv);
            Check(good.Code == 200, "失敗の後、同じ状態で再実行すると成功する。実際：" + good.Code + " " + good.Body);

            // E-9：一意索引の衝突（パート名の入れ替え）。スナップショットの名前へ戻す途中で衝突し、全体を巻き戻す（409 conflict）。
            await SeedEvent(h, E3, x.Manager);
            await Sql(h, "INSERT INTO EventPartDefinitions (Id,EventId,Name,NormalizedName,Category,SortOrder) VALUES ('rb-x1','rb-e3','A','a','Play',1)", "INSERT INTO EventPartDefinitions (Id,EventId,Name,NormalizedName,Category,SortOrder) VALUES ('rb-x2','rb-e3','B','b','Play',2)");
            var snapC = await TakeSnapshot(x, E3);
            await Sql(h, "UPDATE EventPartDefinitions SET Name='C', NormalizedName='c' WHERE Id='rb-x1'", "UPDATE EventPartDefinitions SET Name='A', NormalizedName='a' WHERE Id='rb-x2'", "UPDATE EventPartDefinitions SET Name='B', NormalizedName='b' WHERE Id='rb-x1'");
            // x1=B・x2=A（入れ替わった）。スナップショットは x1=A・x2=B。x1 を A にしようとして x2 の A と衝突する。
            var pvC = await Preview(x, E3, snapC);
            var s1 = await RoleChecks.All(h);
            var conflict = await Rb(x, x.Ca, x.Admin, E3, pvC);
            Check(conflict.Code == 409 && Code(conflict) == "conflict", "一意索引の衝突は409 conflict。実際：" + conflict.Code + " " + conflict.Body);
            var changedC = RoleChecks.Changed(s1, await RoleChecks.All(h));
            Check(changedC is "" or "EmailTickets" && await h.Db(d => d.EventPartDefinitions.CountAsync(p => p.EventId == E3 && p.NormalizedName == "b" && p.Id == "rb-x1")) == 1, "衝突では全体を巻き戻す（DBは実行前のまま）。実際：" + changedC);

            // E-10：古い版で取ったスナップショット（あとから増えた表・列が無い）を、migrationのあとに戻す。
            //   取ったあとに増えた設定の表（EventCheckinItems）が無い保管は、その表に触れずに戻せる。増えた列（EventPushRules.LeadMinutes）は省略できる。
            //   参加登録に関わる表（EventSpectatorWaits）が無い保管は、戻さない（409 incompatible）。
            const string E4 = "rb-e4";
            await SeedEvent(h, E4, x.Manager);
            await Sql(h, "INSERT INTO EventPartDefinitions (Id,EventId,Name,NormalizedName,Category,SortOrder) VALUES ('rb-z1','rb-e4','A','a','Play',1)");
            var snapOld = await TakeSnapshot(x, E4);
            var snapNoWaits = await TakeSnapshot(x, E4);
            MakeLegacy(x, E4, snapOld, ["EventCheckinItems"], "ALTER TABLE EventPushRules DROP COLUMN LeadMinutes");
            MakeLegacy(x, E4, snapNoWaits, ["EventSpectatorWaits"]);
            await Sql(h, "UPDATE EventPartDefinitions SET Name='Z', NormalizedName='z' WHERE Id='rb-z1'", "INSERT INTO EventCheckinItems (Id,EventId,Text,SortOrder) VALUES ('rb-ci1','rb-e4','今の確認事項',1)");
            var noWaits = await PreviewRaw(x, x.Ca, E4, snapNoWaits);
            Check(noWaits.Code == 409 && Code(noWaits) == "incompatible" && noWaits.Body.Contains("保存の形が変わった", StringComparison.Ordinal) && !noWaits.Body.Contains("EventSpectatorWaits", StringComparison.Ordinal),
                "E-10：参加登録に関わる表（キャンセル待ち）が無い保管は戻さない（409 incompatible。理由は利用者に分かる言葉で、表名を出さない）。実際：" + noWaits.Code + " " + noWaits.Body);
            var rawOld = await PreviewRaw(x, x.Ca, E4, snapOld);
            Check(rawOld.Code == 200 && rawOld.Json().GetProperty("keptTables").EnumerateArray().Select(e => e.GetString()).SequenceEqual(["チェックイン項目"]), "E-10：戻す前のプレビューで、保管に無く今のまま残る項目（チェックイン項目）が分かる。実際：" + rawOld.Body);
            var pvOld = await Preview(x, E4, snapOld);
            var sOld = await RoleChecks.All(h);
            var okOld = await Rb(x, x.Ca, x.Admin, E4, pvOld);
            Check(okOld.Code == 200 && okOld.Json().GetProperty("state").GetString() == "completed", "E-10：増えた表・列が無い古い保管でも、戻せる。実際：" + okOld.Code + " " + okOld.Body);
            Check(await h.Db(d => d.Database.SqlQueryRaw<string>("SELECT Name AS Value FROM EventPartDefinitions WHERE Id='rb-z1'").SingleAsync()) == "A", "E-10：保管にある表（パート名）は戻る");
            Check(await h.Db(d => d.Database.SqlQueryRaw<string>("SELECT Text AS Value FROM EventCheckinItems WHERE Id='rb-ci1'").SingleAsync()) == "今の確認事項", "E-10：古い保管に無い表（チェックイン項目）は、今のまま残る");
            var ciRead = await x.Ca.Get($"/api/ui/events/{E4}/checkin-items");
            Check(ciRead.Code == 200 && ciRead.Body.Contains("今の確認事項", StringComparison.Ordinal) && await h.Db(d => d.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM pragma_foreign_key_check").SingleAsync()) == 0,
                "E-10：戻したあと、残ったチェックイン項目と戻ったイベントが食い違わない（項目を読める・外部キーの不整合なし）。実際：" + ciRead.Code);
            Check(RoleChecks.Changed(sOld, await RoleChecks.All(h)).Split(',').All(t => t is "" or "EventPartDefinitions" or "EventRollbackOperations" or "EventRollbackAffectedUsers" or "Audits" or "EmailTickets" or "SessionEvents" or "EventPushRules" or "EventThemePreferences"),
                "E-10：対象外の表（チェックイン項目・取り消し申請・受付・履歴など）は変わらない");
            } finally { Console.SetError(oldErr); }
        }
        finally { await Stop(x); }
    }

    // 流量（利用者別の窓）と再認証の失敗ロック（設計 3.7）。
    static async Task RunLimitsAsync()
    {
        var x = await Start(o => { o.EventRollbackRunUserPermitLimit = 3; });
        try
        {
            var h = x.H;
            await Apply(x, false);
            var snapA = await TakeSnapshot(x, E1);
            var pv = new Pv(snapA, new string('b', 64), [], []);
            var gate = h.App.Services.GetRequiredService<EventRollbackReauthLock>();
            string Body() => JsonSerializer.Serialize(new Dictionary<string, object?> { ["operationId"] = Op(), ["snapshotId"] = snapA, ["previewFingerprint"] = pv.Fingerprint, ["reason"] = "理由", ["checks"] = Array.Empty<object>(), ["credential"] = "{}" });
            // 窓の中の3回は通り（400 reauthentication）、4回目は429。別の利用者は別。窓が過ぎれば戻る。ただし失敗の計数でロックされるまで。
            var r1 = await x.Ca.Send(HttpMethod.Post, RbRoute(E1), Body()); var r2 = await x.Ca.Send(HttpMethod.Post, RbRoute(E1), Body()); var r3 = await x.Ca.Send(HttpMethod.Post, RbRoute(E1), Body());
            Check(r1.Code == 400 && Code(r1) == "reauthentication" && r2.Code == 400 && r3.Code == 400, "窓の中の3回は再認証の失敗（400 reauthentication）。実際：" + r1.Code + r2.Code + r3.Code);
            var limited = await x.Ca.Send(HttpMethod.Post, RbRoute(E1), Body()); Bodies.Add(limited.Body);
            Check(limited.Code == 429 && Code(limited) == "", "窓の上限を超えると429（失敗ロックの固定語ではない）。実際：" + limited.Code + " " + limited.Body);
            Check((await x.Cm.Send(HttpMethod.Post, RbRoute(E1), Body())).Code == 400, "別の利用者の窓は別");
            h.Clock.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));
            Check((await x.Ca.Send(HttpMethod.Post, RbRoute(E1), Body())).Code == 400, "窓が過ぎれば戻る");
            // 失敗ロック：再認証の失敗が5回（上の4回＋1回）に達すると429 reauth-locked（残り回数・解除時刻を出さない）。15分後に解除。
            Check(!gate.IsLocked(x.Admin.Id, h.Clock.Now), "（前提）4回の失敗ではロックしない");
            h.Clock.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));
            var fifth = await x.Ca.Send(HttpMethod.Post, RbRoute(E1), Body());
            Check(fifth.Code == 400 && gate.IsLocked(x.Admin.Id, h.Clock.Now), "5回目の失敗でロックする");
            h.Clock.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));
            var locked = await x.Ca.Send(HttpMethod.Post, RbRoute(E1), Body()); Bodies.Add(locked.Body);
            Check(locked.Code == 429 && Code(locked) == "reauth-locked" && !locked.Body.Contains("15") && !locked.Body.Contains("5回"), "ロック中は429 reauth-locked（実行）。実際：" + locked.Code + " " + locked.Body);
            var lockedOptions = await x.Ca.Post(ReauthRoute(E1), new Dictionary<string, object?> { ["operationId"] = Op(), ["snapshotId"] = snapA, ["previewFingerprint"] = pv.Fingerprint });
            Check(lockedOptions.Code == 429 && Code(lockedOptions) == "reauth-locked", "ロック中は optionsも429 reauth-locked");
            h.Clock.Advance(TimeSpan.FromMinutes(15));
            Check(!gate.IsLocked(x.Admin.Id, h.Clock.Now) && (await x.Ca.Send(HttpMethod.Post, RbRoute(E1), Body())).Code == 400, "15分後にロックが解除される");
        }
        finally { await Stop(x); }
    }
}
