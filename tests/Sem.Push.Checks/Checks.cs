/// <summary>検査の共有カウンター。失敗は例外で停止する（失敗を成功扱いにしない）。</summary>
static class Checks
{
    public static int Count;
    public static void Check(bool value, string label) { if (!value) throw new Exception("検査失敗: " + label); Count++; }
}
