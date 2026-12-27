using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Sem.Authentication;
namespace Sem.Hosting;

/// <summary>復旧の予約の中身。<see cref="MarkerSha256"/>は予約時の <c>verified.json</c> のSHA-256（別のコピーへのすり替え・予約後の書き換えを、適用時に見つける）。</summary>
public sealed record RestoreReservationData(string Name, string MarkerSha256, string RequestedBy, long RequestedAt, long ExpiresAt);

public enum ReservationState { None, Valid, Expired, Invalid }

public enum ReservationCreate { Created, Conflict, Failed }

/// <summary>
/// サービス全体の復旧の予約（設計 docs/runtime/SERVICE-RESTORE-DESIGN.ja.md）。保存先の <c>restore-request.json</c> を、製品の鍵（Data Protection）で保護して1件だけ置く。
/// 改ざん・別の保存先からの持ち込みは復号できず <see cref="ReservationState.Invalid"/>。期限は15分。適用は次の起動で、読んだ時点で名前を変えて消費する（一回性）。
/// 値はコピーの名前・SHA-256・予約者の利用者ID・時刻だけ。メール・パス・秘密を持たない。
/// </summary>
public static class RestoreReservation
{
    public const string FileName = "restore-request.json";
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);
    const string Purpose = "sem.restore-request.v1";
    const int MaxBytes = 16 * 1024;

    static IDataProtector Protector(ProductSettings product) =>
        DataProtectionProvider.Create(new DirectoryInfo(product.Authentication.KeysDirectory),
                b => b.SetApplicationName(AuthenticationPipeline.ProtectionApplicationName).DisableAutomaticKeyGeneration())
            .CreateProtector(Purpose);

    static string PathOf(BackupSettings backup) => Path.Combine(backup.Directory, FileName);

    /// <summary>コピーの <c>verified.json</c> のSHA-256（無ければnull）。</summary>
    public static string? MarkerSha(BackupSettings backup, string name)
    {
        try
        {
            if (!BackupNames.IsRestorableName(name)) return null;
            var marker = Path.Combine(backup.Directory, name, "verified.json");
            return File.Exists(marker) ? SnapshotParts.HashFile(marker) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>予約を1件だけ作る。有効な予約が既にあれば <see cref="ReservationCreate.Conflict"/>（期限切れ・壊れたものは置き換える）。</summary>
    public static ReservationCreate Create(ProductSettings product, BackupSettings backup, string name, string markerSha, string requestedBy, DateTimeOffset now, out RestoreReservationData? created)
    {
        created = null;
        try
        {
            StorageLease.RejectLinks(PathOf(backup));
            if (Read(product, backup, now, out _) == ReservationState.Valid) return ReservationCreate.Conflict;
            var data = new RestoreReservationData(name, markerSha, requestedBy, now.ToUnixTimeSeconds(), (now + Lifetime).ToUnixTimeSeconds());
            var protectedText = Protector(product).Protect(JsonSerializer.Serialize(data));
            var path = PathOf(backup); var temp = path + ".tmp";
            File.Delete(temp);
            using (var output = SnapshotParts.CreateNew(temp)) { output.Write(System.Text.Encoding.UTF8.GetBytes(protectedText)); output.Flush(true); }
            File.Move(temp, path, true);
            created = data;
            return ReservationCreate.Created;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.Cryptography.CryptographicException) { return ReservationCreate.Failed; }
    }

    /// <summary>予約を読む（消費しない）。無い→None、読めて期限内→Valid、期限切れ→Expired、リンク・大きすぎる・復号できない・形式違い→Invalid。</summary>
    public static ReservationState Read(ProductSettings product, BackupSettings backup, DateTimeOffset now, out RestoreReservationData? data)
    {
        data = null;
        var path = PathOf(backup);
        try
        {
            if (!File.Exists(path) && new FileInfo(path).LinkTarget is null) return ReservationState.None;
            try { StorageLease.RejectLinks(path); } catch (InvalidOperationException) { return ReservationState.Invalid; }
            var info = new FileInfo(path);
            if (info.Length is 0 or > MaxBytes) return ReservationState.Invalid;
            var plain = Protector(product).Unprotect(System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(path)));
            var parsed = JsonSerializer.Deserialize<RestoreReservationData>(plain);
            if (parsed is null || !BackupNames.IsRestorableName(parsed.Name) || parsed.MarkerSha256.Length != 64 || string.IsNullOrEmpty(parsed.RequestedBy) || parsed.ExpiresAt <= parsed.RequestedAt) return ReservationState.Invalid;
            data = parsed;
            return now.ToUnixTimeSeconds() < parsed.ExpiresAt ? ReservationState.Valid : ReservationState.Expired;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or System.Security.Cryptography.CryptographicException or InvalidOperationException or ArgumentException) { return ReservationState.Invalid; }
    }

    /// <summary>取り消し（予約があれば消す）。消せたか、元から無かったときtrue。</summary>
    public static bool Cancel(BackupSettings backup)
    {
        try { File.Delete(PathOf(backup)); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>消費：名前を変えて予約の再実行を防ぐ。変えられたとき（読んだ者だけが適用できる）true。作業後に <see cref="DropConsumed"/> で消す。</summary>
    public static bool Consume(BackupSettings backup, out string consumedPath)
    {
        consumedPath = Path.Combine(backup.Directory, FileName + ".consumed-" + Guid.NewGuid().ToString("N"));
        try { File.Move(PathOf(backup), consumedPath, overwrite: false); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    public static void DropConsumed(string consumedPath)
    {
        try { File.Delete(consumedPath); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public static string Iso(long unix) => DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
}
