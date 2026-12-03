using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;
public sealed record EntryQuestion(string Id,string Text,string Type,bool Required);
// 登録者向けの設問と本人の保存済み回答。EventDetailReaderの現認証・イベント認可済みread snapshotからだけ呼ぶ（独立公開APIにはしない）。
// 「有効な設問」の判定（イベント一致・削除なし・使用停止なし）は演奏登録（EventEntryService）の回答検査と共通のActiveで行う。
public static class EventEntryQuestions {
 public const int QuestionMax=50,ValueMax=2000;
 public static IQueryable<EventQuestion> Active(ApplicationDbContext db,string eventId)=>db.EventQuestions.AsNoTracking().Where(q=>q.EventId==eventId&&q.DeletedAt==null&&!q.Disabled);
 // 保存データが既存の上限（設問50件・値2000文字）を超えるときは判定不能（null）。氏名・メール・他人の回答は選択しない。
 public static async Task<(EntryQuestion[] Questions,Dictionary<string,string> Own)?> ReadAsync(ApplicationDbContext db,string eventId,string userId,CancellationToken ct=default){
  var questions=await Active(db,eventId).OrderBy(q=>q.SortOrder).ThenBy(q=>q.Id).Select(q=>new EntryQuestion(q.Id,q.Text,q.Type,q.Required)).ToArrayAsync(ct);
  if(questions.Length>QuestionMax)return null;
  var ids=questions.Select(q=>q.Id).ToArray();
  var rows=await db.EventQuestionAnswers.AsNoTracking().Where(a=>a.UserId==userId&&ids.Contains(a.QuestionId)&&a.Value!=null).Select(a=>new{a.QuestionId,a.Value}).ToArrayAsync(ct);
  if(rows.Any(r=>r.Value!.Length>ValueMax))return null;
  return (questions,rows.ToDictionary(r=>r.QuestionId,r=>r.Value!,StringComparer.Ordinal));
 }
}
