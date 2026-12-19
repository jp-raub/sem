using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sem.Authentication;
using Sem.Authentication.Mail;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using Sem.Web.Runtime.PushDelivery;

/// <summary>検査の共有カウンター。失敗は例外で停止する（失敗を成功扱いにしない）。</summary>
static class Checks
{
    public static int Count;
    public static void Check(bool value, string label) { if (!value) throw new Exception("検査失敗: " + label); Count++; }
}

/// <summary>検査用の偽の時計。<see cref="TimeProvider.GetUtcNow"/> だけを固定する。</summary>
sealed class FakeClock : TimeProvider
{
    public DateTimeOffset Now = DateTimeOffset.Parse("2026-10-26T00:00:00Z");
    public override DateTimeOffset GetUtcNow() => Now;
    public void Advance(TimeSpan span) => Now += span;
    public long Unix => Now.ToUnixTimeSeconds();
}

sealed class CaptureLogs : ILoggerProvider
{
    public readonly ConcurrentQueue<string> Lines = new();
    public ILogger CreateLogger(string category) => new L(this);
    public void Dispose() { }
    public string Text => string.Join("\n", Lines);
    sealed class L(CaptureLogs o) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? e, Func<TState, Exception?, string> f) => o.Lines.Enqueue(f(state, e) + (e is null ? "" : "\n" + e));
    }
}

/// <summary>偽の送信器。実Pushサービスへは接続しない。</summary>
sealed class FakeSender : IPushSender
{
    public Func<string, PushSendOutcome> Behavior = _ => PushSendOutcome.Accepted;
    public Func<string, Task>? Hook;
    /// <summary>送信の中（送信後は鍵・平文の配列が消される）で本文を調べる（T71 PR③b）。</summary>
    public Action<PushTarget>? Inspect;
    public readonly ConcurrentQueue<(string Endpoint, int Ttl, string Urgency)> Calls = new();
    public int Count => Calls.Count;
    public async Task<PushSendResult> SendAsync(PushTarget target, CancellationToken ct)
    {
        Calls.Enqueue((target.Endpoint, target.TtlSeconds, target.Urgency));
        Inspect?.Invoke(target);
        if (Hook is not null) await Hook(target.Endpoint);
        return new(Behavior(target.Endpoint));
    }
}

sealed record U(string Id, string Stamp);

/// <summary>合成データだけの一時SQLite。実HTTP・実Pushへは接続しない。送信器は偽物を渡し、ワーカーは <c>RunOnceAsync</c> を直接呼ぶ（HostedService は登録しない）。</summary>
sealed class Env : IAsyncDisposable
{
    public string Dir = Path.Combine(Path.GetTempPath(), "sem-notification-checks-" + Guid.NewGuid().ToString("N"));
    public readonly FakeClock Clock = new();
    public readonly FakeSender Sender = new();
    public readonly CaptureLogs Logs = new();
    public ServiceProvider Provider = null!;
    public const string EventId = "ev1";
    public U Admin = null!;
    public string AdminSession = Guid.NewGuid().ToString("N");

    // 移行の適用に時間がかかるため、初期化済み（管理者・イベント登録済み）のDBを1度だけ作って複製する。
    static string? template; static U? templateAdmin; static readonly SemaphoreSlim templateGate = new(1, 1);

    static ServiceProvider Build(Env e)
    {
        var services = new ServiceCollection();
        services.AddLogging(b => { b.SetMinimumLevel(LogLevel.Trace); b.AddProvider(e.Logs); });
        services.AddSingleton<TimeProvider>(e.Clock);
        services.AddSingleton<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider()); // 登録・解除メールの payload の保護（WP25 PR⑩。検査ごとの一時鍵）
        var cs = new SqliteConnectionStringBuilder { DataSource = Path.Combine(e.Dir, "n.db"), ForeignKeys = true, DefaultTimeout = 30, Pooling = false }.ToString();
        services.AddDbContext<ApplicationDbContext>(o => o.UseSqlite(cs));
        services.AddIdentityCore<ApplicationUser>(o => o.Stores.SchemaVersion = IdentitySchemaVersions.Version3).AddEntityFrameworkStores<ApplicationDbContext>(); // 製品と同じIdentityスキーマ版
        return services.BuildServiceProvider();
    }

    public static async Task<Env> StartAsync()
    {
        await templateGate.WaitAsync();
        try
        {
            if (template is null)
            {
                var t = new Env(); Directory.CreateDirectory(t.Dir); t.Provider = Build(t);
                await t.Db(d => SqliteStorageInitializer.InitializeAsync(d));
                templateAdmin = await t.SeedUser("admin", admin: true); await t.SeedEvent();
                await t.Provider.DisposeAsync(); SqliteConnection.ClearAllPools();
                template = Path.Combine(t.Dir, "n.db");
            }
        }
        finally { templateGate.Release(); }
        var e = new Env(); Directory.CreateDirectory(e.Dir);
        File.Copy(template, Path.Combine(e.Dir, "n.db"));
        e.Provider = Build(e); e.Admin = templateAdmin!;
        return e;
    }

    public static void CleanupTemplate() { if (template is not null) try { Directory.Delete(Path.GetDirectoryName(template)!, true); } catch (IOException) { } }

    public NotificationWorker NewWorker(IPushSender? sender = null, ISemEmailSender? mail = null) => new(Provider.GetRequiredService<IServiceScopeFactory>(), Clock, sender ?? Sender, mail);

    public async Task<T> Db<T>(Func<ApplicationDbContext, Task<T>> body)
    {
        using var scope = Provider.CreateScope();
        return await body(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
    }
    public Task Db(Func<ApplicationDbContext, Task> body) => Db<int>(async d => { await body(d); return 0; });
    public Task Sql(string sql, params object[] args) => Db(d => d.Database.ExecuteSqlRawAsync(sql, args));

    public async Task<U> SeedUser(string tag, bool admin = false)
    {
        var id = "u-" + tag; var stamp = Guid.NewGuid().ToString("N"); var email = $"{tag}@example.invalid";
        await Db(async d =>
        {
            d.Users.Add(new ApplicationUser { Id = id, UserName = email, NormalizedUserName = email.ToUpperInvariant(), Email = email, NormalizedEmail = email.ToUpperInvariant(), EmailConfirmed = true, Enabled = true,
                IsAdmin = admin, DisplayName = "合成 " + tag, SecurityStamp = stamp, ConcurrencyStamp = Guid.NewGuid().ToString("N") });
            await d.SaveChangesAsync();
        });
        return new U(id, stamp);
    }

    /// <summary>Hidden／Viewの2フェーズ。開始時刻が時計より前なので View（一般の利用者にも見える）。</summary>
    public Task SeedEvent() => Db(async d =>
    {
        d.SessionEvents.Add(new SessionEvent
        {
            Id = EventId, Title = "合成イベント", Location = "合成会場", Icon = "🎵", ScheduledDate = "2026-10-25T00:00:00Z", PhaseKind = "Hidden", ManualPhaseOverride = false, ImportHistoryKnown = true,
            CreatedAt = "2026-01-01T00:00:00.000Z", RowVersion = 1, DefaultPrepSeconds = 600, RoundStarts = false,
            Phases = [new() { Id = EventId + ":hidden", EventId = EventId, Kind = "Hidden", Name = "hidden", SortOrder = 0 }, new() { Id = EventId + ":view", EventId = EventId, Kind = "View", Name = "view", SortOrder = 1 }]
        });
        await d.SaveChangesAsync();
    });

    /// <summary>参加登録（観覧者）の利用者と、有効な端末1台（利用者の現在のSecurityStamp・未失効のセッション）。</summary>
    public async Task<(U User, string DeviceId, string Endpoint)> SeedAttendee(string tag, bool device = true)
    {
        var u = await SeedUser(tag);
        await Db(async d => { d.EventSpectators.Add(new EventSpectator { EventId = EventId, UserId = u.Id, RegisteredAt = "2026-01-01T00:00:00.000Z", RegisteredBy = u.Id }); await d.SaveChangesAsync(); });
        if (!device) return (u, "", "");
        var (id, endpoint) = await AddDevice(u);
        return (u, id, endpoint);
    }

    public async Task<(string Id, string Endpoint)> AddDevice(U u, string? tag = null)
    {
        tag ??= Guid.NewGuid().ToString("N");
        var id = "d-" + tag; var endpoint = "https://fcm.googleapis.com/fcm/send/synthetic-" + tag;
        await Db(async d => { d.PushDevices.Add(new PushDevice { Id = id, UserId = u.Id, Endpoint = endpoint, P256dh = "x", Auth = "y", SecurityStamp = u.Stamp, SessionHash = "s-" + tag }); await d.SaveChangesAsync(); });
        return (id, endpoint);
    }

    public Task ActivationOn(long epoch = 1) => Db(async d =>
    {
        d.Set<ManualNotificationPushActivation>().Add(new ManualNotificationPushActivation { Id = 1, Enabled = true, Epoch = epoch });
        await d.SaveChangesAsync();
    });

    public Task Activation(bool enabled, long epoch) => Sql("UPDATE \"ManualNotificationPushActivations\" SET \"Enabled\"={0}, \"Epoch\"={1} WHERE \"Id\"=1", enabled ? 1 : 0, epoch);

    /// <summary>全体管理者がアプリ内APIと同じサービス（<see cref="ManualPushActivationService"/>）で全体スイッチを切り替える。</summary>
    public async Task<ManualPushActivationResult> SetSwitch(bool enabled, long expectedEpoch)
    {
        using var scope = Provider.CreateScope();
        var service = new ManualPushActivationService(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(), Clock);
        return await service.SetAsync(new AccountPasskeySession(Admin.Id, AdminSession, Admin.Stamp), new ManualPushActivationInput(Guid.NewGuid().ToString("D"), expectedEpoch, enabled), CancellationToken.None);
    }

    /// <summary>管理者が任意通知を送る（製品のサービスをそのまま通す。送信Tx内で Admission 等が作られる）。</summary>
    public async Task<ManualNotificationResult> Send(string title = "合成の通知", string? requestId = null, string pushMode = ManualNotificationRules.ModeOn, string? forceReason = null, U? actor = null, bool mail = false, string body = "合成の本文")
    {
        using var scope = Provider.CreateScope();
        var service = new ManualNotificationService(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(), Clock);
        var who = actor ?? Admin;
        return await service.SendAsync(new AccountPasskeySession(who.Id, AdminSession, who.Stamp), EventId, new ManualNotificationInput(requestId ?? Guid.NewGuid().ToString("D"), title, body, pushMode, forceReason, mail), CancellationToken.None);
    }

    /// <summary>イベントの担当管理者（全体管理者ではない）を作る。</summary>
    public async Task<U> SeedEventAdmin(string tag)
    {
        var u = await SeedUser(tag);
        await Db(async d => { d.EventAdmins.Add(new EventAdmin { EventId = EventId, UserId = u.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }); await d.SaveChangesAsync(); });
        return u;
    }

    /// <summary>任意通知のメールの受け取りを有効にする（T58 Q41=A。行なし→行を作る／ある→更新。Push のオプトアウトは変えない）。</summary>
    public Task MailOptIn(U u, bool on = true) => Sql("INSERT INTO \"UserNotificationPreferences\" (\"UserId\",\"ManualPushOptedOut\",\"DailyDigestOptedOut\",\"ManualMailOptedIn\",\"Version\",\"ChangedAt\") VALUES ({0},0,0,{1},1,0) ON CONFLICT(\"UserId\") DO UPDATE SET \"ManualMailOptedIn\"={1}", u.Id, on ? 1 : 0);

    public Task OptOut(U u) => Sql("INSERT INTO \"UserNotificationPreferences\" (\"UserId\",\"ManualPushOptedOut\",\"DailyDigestOptedOut\",\"Version\",\"ChangedAt\") VALUES ({0},1,0,1,0)", u.Id);

    public Task<List<ManualNotificationPushDelivery>> Deliveries() => Db(d => d.Set<ManualNotificationPushDelivery>().AsNoTracking().OrderBy(x => x.Id).ToListAsync());
    public async Task<ManualNotificationPushDelivery> OnlyDelivery() => (await Deliveries()).Single();

    public async ValueTask DisposeAsync()
    {
        await Provider.DisposeAsync();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(Dir, true); } catch (IOException) { }
    }
}
