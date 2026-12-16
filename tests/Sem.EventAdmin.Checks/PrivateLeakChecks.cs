using Sem.Web.Core;
using Sem.Web.Data;
using static Checks;

/// <summary>T54：一般の参加者が読める製品APIの応答に、ほかの利用者のメールアドレス・私的な回答・内部の識別情報が出ないことの横断検査。実HTTP経路・合成DB。</summary>
static class PrivateLeakChecks
{
    const string Secret = "PRIVATE_LEAK_SENTINEL";

    public static async Task RunAsync(Harness h)
    {
        var viewer = await h.SeedUser("pl-viewer", "漏えい検査 閲覧者");
        var other = await h.SeedUser("pl-other", "漏えい検査 ほかの人");
        const string E = "pl-e1", Q = "pl-q1";
        await h.Db(async d =>
        {
            d.SessionEvents.Add(new SessionEvent
            {
                Id = E, Title = "漏えい検査の合成イベント", Location = "合成会場", Icon = "🎵", Description = "合成", DescriptionFormat = "text", AnnouncementMessage = "合成",
                ScheduledDate = "2031-02-02T13:00:30.123+09:00", PhaseKind = "Hidden", ManualPhaseOverride = false, ImportHistoryKnown = true, CreatedAt = "2026-01-01T00:00:00.000Z",
                Phases = [new EventPhase { Id = E + ":hidden", EventId = E, Kind = "Hidden", Name = "非表示", MaxPicks = 0, IsActive = true, SortOrder = 0 }]
            });
            d.EventQuestions.Add(new EventQuestion { Id = Q, EventId = E, Text = "合成の非公開質問", Type = "Text", Public = false, SortOrder = 0 });
            d.EventQuestionAnswers.Add(new EventQuestionAnswer { QuestionId = Q, UserId = other.Id, Value = Secret, UpdatedAt = "2026-01-01T00:00:00.000Z" });
            await d.SaveChangesAsync();
        });
        var (v, _) = await h.Login(viewer);
        var otherEmail = $"event-admin-{other.Tag}@example.invalid";
        string[] paths = ["/api/ui/events", $"/api/ui/events/{E}", $"/api/ui/events/{E}/header", $"/api/ui/events/{E}/appearance", $"/api/ui/profiles/{other.Id}",
            "/api/ui/account", "/api/ui/messages", "/api/ui/notifications", "/api/ui/site", "/api/ui/appearance", "/api/ui/invitations"];
        foreach (var p in paths)
        {
            var r = await v.Get(p);
            Check(r.Code < 500, $"{p} は5xxにならない（{r.Code}）");
            Check(!r.Body.Contains(Secret) && !r.Body.Contains(otherEmail) && !r.Body.Contains(other.Id + "\"") && !r.Body.Contains("SecurityStamp") && !r.Body.Contains("PasswordHash"),
                $"{p} の応答に、ほかの利用者のメール・私的な回答・内部識別情報・認証の内部値が出ない");
        }
    }
}
