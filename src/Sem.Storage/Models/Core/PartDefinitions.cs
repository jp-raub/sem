// 保全済み旧mainからモデル宣言のみを抽出。サービス・画面・起動処理は含めない。

namespace Sem.Web.Core;
public sealed class PartPresetState { public int Id {get;set;}=1; public long RowVersion {get;set;} }

public sealed class PartPreset {
 public string Id {get;set;}=Guid.NewGuid().ToString(); public string Name {get;set;}="";
 public string NormalizedName {get;set;}=""; public string Category {get;set;}="Play";
 public int SortOrder {get;set;} public string? DeletedAt {get;set;}
}

public sealed class EventPartDefinition {
 public string Id {get;set;}=Guid.NewGuid().ToString(); public string EventId {get;set;}="";
 public string? SourcePresetId {get;set;} public string Name {get;set;}="";
 public string NormalizedName {get;set;}=""; public string Category {get;set;}="Play";
 public int SortOrder {get;set;} public string? DeletedAt {get;set;}
}

/// <summary>
/// イベント作成時にコピーするプリセットの1区画（フェーズ・タイムテーブル・イベント設問）。区画ごとに1行、本文は検証済みJSON。
/// 行が無い区画＝未設定（版0。フェーズ・設問は0件、タイムテーブルは組込みの既定）。版は区画ごとに独立して、変更があったときだけ+1する。
/// </summary>
public sealed class EventPresetSection {
 public string Section {get;set;}=""; public string Body {get;set;}="{}"; public long RowVersion {get;set;}
}
