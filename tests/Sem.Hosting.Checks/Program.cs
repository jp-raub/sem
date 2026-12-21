using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Authentication;
using Sem.Hosting;
using Sem.Web.Data;
using Microsoft.AspNetCore.Identity;
int checks=0;
void Check(bool v,string label){if(!v)throw new Exception(label);checks++;}
async Task Rejected(Func<Task> run,string label){try{await run();}catch(InvalidOperationException e){Check(e.Message.StartsWith("SEM_PRODUCT_"),label);return;}throw new Exception("拒否されません: "+label);}
string Hash(string file){using var stream=File.OpenRead(file);return Convert.ToHexString(SHA256.HashData(stream));}
if(!OperatingSystem.IsLinux())throw new Exception("Linuxの隔離環境で実行してください");
// migration起動統合（PR③）の集中検査用の合成ホスト（scripts/migration-startup-browser.cjs が起動する）。通常の検査は走らせない。
if(args.Length==2&&args[0]=="--migration-startup-host"){Environment.ExitCode=await MigrationStartupHost.RunAsync(args[1],[]);return;}
// 保留時のWeb（PR⑤）の集中検査用の合成ホスト（scripts/migration-web-browser.cjs が起動する）。通常の検査は走らせない。
if(args.Length==2&&args[0]=="--migration-web-host"){Environment.ExitCode=await MigrationWebHost.RunAsync(args[1],[]);return;}
// 初回設定の画面の集中検査（scripts/first-setup-browser.cjs）用の合成ホスト。通常の検査は走らせない。
if(args.Length==2&&args[0]=="--first-setup-mail-host"){Environment.ExitCode=await FirstSetupMailHost.RunAsync(args[1],[]);return;}
var root=Path.Combine(Path.GetTempPath(),"sem-hosting-check-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
var part=args.Length==2&&args[0]=="--part"?args[1]:null;
var sw=System.Diagnostics.Stopwatch.StartNew();
try {
 if(part is null or "core") {
 var data=Path.Combine(root,"data");var keys=Path.Combine(data,"keys");var backup=Path.Combine(root,"backup");Directory.CreateDirectory(data);Directory.CreateDirectory(keys);Directory.CreateDirectory(backup);
 var dbPath=Path.Combine(data,"synthetic.sqlite");var settings=new ProductSettings(dbPath,backup,new("https://localhost:19876",keys));
 var map=new Dictionary<string,string>{{"SEM_APPLICATION_MODE","authenticated"},{"SEM_AUTH_ORIGIN","https://localhost:19876"},{"SEM_AUTH_DATABASE",dbPath},{"SEM_AUTH_KEYS_DIRECTORY",keys},{"SEM_AUTH_BACKUP_DIRECTORY",backup}};
 string? Env(string name)=>map.GetValueOrDefault(name);
 Check(ProductSettings.Load(_=>null) is null,"既定はDB非接触demo");
 Check(ProductSettings.Load(Env)!.Database==dbPath,"明示設定");
 foreach(var name in map.Keys.ToArray()) {var saved=map[name];map.Remove(name);await Rejected(()=>{ProductSettings.Load(Env);return Task.CompletedTask;},"必須設定の欠落 "+name);map[name]=saved;}
 map["SEM_APPLICATION_MODE"]="demo";await Rejected(()=>{ProductSettings.Load(Env);return Task.CompletedTask;},"demoに実配置値を混在しない");map["SEM_APPLICATION_MODE"]="authenticated";
 foreach(var invalid in new[]{data,keys,Path.Combine(data,"backups"),root}) {map["SEM_AUTH_BACKUP_DIRECTORY"]=invalid;await Rejected(()=>{ProductSettings.Load(Env);return Task.CompletedTask;},"保全先の重複拒否");}map["SEM_AUTH_BACKUP_DIRECTORY"]=backup;
 map["SEM_AUTH_TRUSTED_PROXIES"]="not-ip";await Rejected(()=>{ProductSettings.Load(Env);return Task.CompletedTask;},"不正プロキシ拒否");map.Remove("SEM_AUTH_TRUSTED_PROXIES");
 // 信頼プロキシ：単体IP（従来どおり）・CIDR・混在・IPv6。拒否は SEM_PRODUCT_INVALID_CONFIGURATION の固定語だけで入力値を出さない。
 Check(ProductSettings.Load(Env)!.Authentication is {TrustedProxies.Count:0,TrustedNetworks.Count:0},"信頼プロキシ未指定は空");
 map["SEM_AUTH_TRUSTED_PROXIES"]="192.0.2.10, 198.51.100.7";
 Check(ProductSettings.Load(Env)!.Authentication is var single && single.TrustedProxies.SequenceEqual(new[]{System.Net.IPAddress.Parse("192.0.2.10"),System.Net.IPAddress.Parse("198.51.100.7")}) && single.TrustedNetworks.Count==0,"信頼プロキシ：単体IP（従来どおり）");
 map["SEM_AUTH_TRUSTED_PROXIES"]="172.18.0.0/16";
 Check(ProductSettings.Load(Env)!.Authentication is var cidr && cidr.TrustedProxies.Count==0 && cidr.TrustedNetworks.SequenceEqual(new[]{System.Net.IPNetwork.Parse("172.18.0.0/16")}),"信頼プロキシ：CIDR");
 map["SEM_AUTH_TRUSTED_PROXIES"]="192.0.2.10,172.18.0.0/16,fd00::/8,2001:db8::1";
 Check(ProductSettings.Load(Env)!.Authentication is var mixed && mixed.TrustedProxies.SequenceEqual(new[]{System.Net.IPAddress.Parse("192.0.2.10"),System.Net.IPAddress.Parse("2001:db8::1")}) &&
  mixed.TrustedNetworks.SequenceEqual(new[]{System.Net.IPNetwork.Parse("172.18.0.0/16"),System.Net.IPNetwork.Parse("fd00::/8")}),"信頼プロキシ：混在・IPv6");
 foreach(var bad in new[]{"0.0.0.0/0","2.0.0.0/7","::/0","fc00::/7","172.18.0.1/16","fd00::1/8","10.0.0.0/33","2001:db8::/129","10.0.0.0/","10.0.0.0/x","192.0.2.10,","192.0.2.10,,172.18.0.0/16","192.0.2.10,192.0.2.10","172.18.0.0/16,172.18.0.0/16"}){
  map["SEM_AUTH_TRUSTED_PROXIES"]=bad;
  var message="";try{ProductSettings.Load(Env);}catch(InvalidOperationException e){message=e.Message;}
  Check(message=="SEM_PRODUCT_INVALID_CONFIGURATION","信頼プロキシ拒否・入力値を出さない ["+bad+"]");
 }
 map.Remove("SEM_AUTH_TRUSTED_PROXIES");
 await Rejected(async()=>{using var runtime=await ProductStorage.OpenAsync(settings);},"DBなしで新規作成しない");Check(!File.Exists(dbPath),"拒否でDBを作らない");
 var seedServices=new ServiceCollection();seedServices.AddLogging();seedServices.AddDbContext<ApplicationDbContext>(o=>o.UseSqlite(ProductStorage.ConnectionString(dbPath,SqliteOpenMode.ReadWriteCreate)));seedServices.AddIdentityCore<ApplicationUser>(o=>o.Stores.SchemaVersion=IdentitySchemaVersions.Version3).AddEntityFrameworkStores<ApplicationDbContext>();
 await using(var seedProvider=seedServices.BuildServiceProvider()) {
  await using var seedScope=seedProvider.CreateAsyncScope();var db=seedScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
  await SqliteStorageInitializer.InitializeAsync(db);
  db.Users.Add(new(){Id="synthetic",UserName="synthetic@example.invalid",Email="synthetic@example.invalid",EmailConfirmed=true,SecurityStamp="synthetic-stamp",DisplayName="合成人物",Enabled=true});await db.SaveChangesAsync();
 }
 var services=new ServiceCollection();services.AddDataProtection().SetApplicationName(AuthenticationPipeline.ProtectionApplicationName).PersistKeysToFileSystem(new DirectoryInfo(keys));using(var sp=services.BuildServiceProvider())sp.GetRequiredService<IDataProtectionProvider>().CreateProtector("fixture").Protect("synthetic-only");
 var before=Hash(dbPath);var beforeKeys=Directory.GetFiles(keys).ToDictionary(p=>Path.GetFileName(p)!,p=>Hash(p));
 using(var runtime=await ProductStorage.OpenAsync(settings)) {
  Check(Hash(dbPath)==before,"原DBバイト不変");
  Check(Directory.GetFiles(keys).All(p=>beforeKeys[Path.GetFileName(p)]==Hash(p)),"原鍵バイト不変");
  Check(Directory.GetFiles(backup,"verified.json",SearchOption.AllDirectories).Length==1,"検証済み保全1式");
  var marker=Directory.GetFiles(backup,"verified.json",SearchOption.AllDirectories).Single();var snapshot=Path.GetDirectoryName(marker)!;
  Check((File.GetUnixFileMode(snapshot)&(UnixFileMode.GroupRead|UnixFileMode.GroupWrite|UnixFileMode.OtherRead|UnixFileMode.OtherWrite|UnixFileMode.OtherExecute|UnixFileMode.GroupExecute))==0,"保全directoryは所有者のみ");
  foreach(var f in Directory.GetFiles(snapshot,"*",SearchOption.AllDirectories))Check((File.GetUnixFileMode(f)&(UnixFileMode.GroupRead|UnixFileMode.GroupWrite|UnixFileMode.OtherRead|UnixFileMode.OtherWrite))==0,"保全fileは所有者のみ");
  await using var restored=new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(ProductStorage.ConnectionString(Path.Combine(snapshot,"database.sqlite")) ).Options);
  Check((await restored.Users.SingleAsync()).SecurityStamp=="synthetic-stamp","保全DBから人物とstampを復元");
  var restoreServices=new ServiceCollection();restoreServices.AddDataProtection().SetApplicationName(AuthenticationPipeline.ProtectionApplicationName).PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(snapshot,"keys")));using var rp=restoreServices.BuildServiceProvider();
  using var op=services.BuildServiceProvider();var encrypted=op.GetRequiredService<IDataProtectionProvider>().CreateProtector("fixture").Protect("synthetic-roundtrip");
  Check(rp.GetRequiredService<IDataProtectionProvider>().CreateProtector("fixture").Unprotect(encrypted)=="synthetic-roundtrip","保全鍵で既存保護値を復元");
  var children=Directory.GetDirectories(backup).Length;
  await Rejected(async()=>{using var second=await ProductStorage.OpenAsync(settings);},"重複起動のlease拒否");Check(Directory.GetDirectories(backup).Length==children,"重複起動は保全処理も始めない");
 }
 using(var again=await ProductStorage.OpenAsync(settings))Check(true,"停止後のlease再取得");
 using(var wal=new SqliteConnection(ProductStorage.ConnectionString(dbPath))) {
  wal.Open();using var write=wal.CreateCommand();write.CommandText="PRAGMA journal_mode=WAL; UPDATE AspNetUsers SET DisplayName='WAL合成人物';";write.ExecuteNonQuery();
  using(var runtime=await ProductStorage.OpenAsync(settings)) {
   var marker=Directory.GetFiles(backup,"verified.json",SearchOption.AllDirectories).OrderDescending().First();
   await using var recovered=new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(ProductStorage.ConnectionString(Path.Combine(Path.GetDirectoryName(marker)!,"database.sqlite"))).Options);
   Check((await recovered.Users.SingleAsync()).DisplayName=="WAL合成人物","WAL内の確定データを保全・復元");
  }
 }
 using(var c=new SqliteConnection(ProductStorage.ConnectionString(dbPath))){c.Open();using var command=c.CreateCommand();command.CommandText="CREATE TABLE UnknownFixture (Id TEXT);";command.ExecuteNonQuery();}
 var unknown=Hash(dbPath);await Rejected(async()=>{using var runtime=await ProductStorage.OpenAsync(settings);},"未知schema拒否");Check(Hash(dbPath)==unknown,"未知schema拒否でも原DB不変");
 // 拒否後もleaseは必ず解放する。
 using(var lease=StorageLease.Acquire(data))Check(true,"失敗後のlease解放");
 var link=Path.Combine(root,"link-data");Directory.CreateSymbolicLink(link,data);
 await Rejected(async()=>{using var runtime=await ProductStorage.OpenAsync(settings with {Database=Path.Combine(link,"synthetic.sqlite")});},"symlink拒否");
 var badKey=Path.Combine(keys,"invalid.xml");File.WriteAllText(badKey,"<!DOCTYPE x [<!ENTITY e SYSTEM 'file:///etc/passwd'>]><key>&e;</key>");
 await Rejected(async()=>{using var runtime=await ProductStorage.OpenAsync(settings);},"鍵XML外部参照拒否");
 File.Delete(badKey);
 File.WriteAllText(badKey,"<key id='11111111-1111-1111-1111-111111111111' version='1'><creationDate>2026-01-01T00:00:00Z</creationDate><activationDate>2026-01-01T00:00:00Z</activationDate><expirationDate>2027-01-01T00:00:00Z</expirationDate></key>");
 await Rejected(async()=>{using var runtime=await ProductStorage.OpenAsync(settings);},"標準鍵ringの不正descriptor拒否");
 // 起動保全の保持：新しい16件（今回分を含む）へ古い順に整理し、形式外・ファイル・リンクには触れない。
 File.Delete(badKey);
 using(var c=new SqliteConnection(ProductStorage.ConnectionString(dbPath))){c.Open();using var command=c.CreateCommand();command.CommandText="DROP TABLE UnknownFixture;";command.ExecuteNonQuery();}
 {
  string Name(int i)=>"startup-20260101T"+(i*1000L).ToString("D13")+"-"+i.ToString("x32");
  foreach(var d in Directory.GetDirectories(backup,"startup-*"))Directory.Delete(d,true);
  var outside=Path.Combine(root,"outside-marker.txt");File.WriteAllText(outside,"m");var outsideHash=Hash(outside);
  var keysBefore=Directory.GetFiles(keys).OrderBy(x=>x).Select(f=>f+Hash(f)).ToArray();
  for(int i=1;i<=20;i++){var d=Path.Combine(backup,Name(i));Directory.CreateDirectory(d);File.WriteAllText(Path.Combine(d,"x"),"x");}
  // 形式外（名前違い・通常ファイル・symlink）は対象外。リンクを含む最古の対象は残す。
  var oddDir=Path.Combine(backup,"startup-synthetic-a");Directory.CreateDirectory(oddDir);
  var oddFile=Path.Combine(backup,"startup-20260101T0000000000001-"+new string('0',32)+".txt");File.WriteAllText(oddFile,"f");
  var oddUpper=Path.Combine(backup,"startup-20260101T"+(1L).ToString("D13")+"-"+new string('A',32));Directory.CreateDirectory(oddUpper);
  var targetDir=Path.Combine(root,"link-target");Directory.CreateDirectory(targetDir);File.WriteAllText(Path.Combine(targetDir,"keep.txt"),"k");
  var linkName=Path.Combine(backup,Name(30));Directory.CreateSymbolicLink(linkName,targetDir);
  var withLink=Path.Combine(backup,Name(0));Directory.CreateDirectory(withLink);Directory.CreateSymbolicLink(Path.Combine(withLink,"inner"),targetDir);
  var dbBefore=Hash(dbPath);
  using(var runtime=await ProductStorage.OpenAsync(settings)){
   var formatted=Directory.GetDirectories(backup,"startup-*").Where(d=>System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(d),@"^startup-[0-9]{8}T[0-9]{13}-[0-9a-f]{32}$")&&new DirectoryInfo(d).LinkTarget is null).Select(Path.GetFileName).OrderBy(x=>x,StringComparer.Ordinal).ToArray();
   Check(formatted.Contains(Name(0))&&Directory.Exists(withLink),"削除対象にリンクを含むdirectoryは残る");
   Check(Enumerable.Range(6,15).All(i=>formatted.Contains(Name(i)))&&!Enumerable.Range(1,5).Any(i=>formatted.Contains(Name(i))),"古い順に削除し新しい15件を残す");
   Check(formatted.Contains(runtime.SnapshotId)&&formatted.Length==17,"今回の1件を加えて保持（リンク入りの残存1件を除き16件）");
  }
  Check(Directory.Exists(oddDir)&&File.Exists(oddFile)&&Directory.Exists(oddUpper)&&new DirectoryInfo(linkName).LinkTarget is not null,"形式外名・通常ファイル・symlinkは残る");
  Check(File.Exists(Path.Combine(targetDir,"keep.txt"))&&new DirectoryInfo(Path.Combine(withLink,"inner")).LinkTarget is not null,"リンク先をたどって削除しない");
  Check(dbBefore==Hash(dbPath),"整理でDB不変");
  Check(keysBefore.SequenceEqual(Directory.GetFiles(keys).OrderBy(x=>x).Select(f=>f+Hash(f)).ToArray()),"鍵ディレクトリ不変");
  Check(File.Exists(outside)&&Hash(outside)==outsideHash,"保全先の外の目印ファイル不変");
  // 形式外項目だけで32件以上なら、整理しても許容件数に届かないので従来どおり拒否する。
  foreach(var d in Directory.GetDirectories(backup,"startup-*"))if(new DirectoryInfo(d).LinkTarget is null)Directory.Delete(d,true);else Directory.Delete(d);
  foreach(var f in Directory.GetFiles(backup,"startup-*"))File.Delete(f);
  for(int i=0;i<32;i++)Directory.CreateDirectory(Path.Combine(backup,"startup-synthetic-"+i));
  var count=Directory.GetFileSystemEntries(backup,"startup-*").Length;
  await Rejected(async()=>{using var runtime=await ProductStorage.OpenAsync(settings);},"形式外32件で保全数上限停止");Check(Directory.GetFileSystemEntries(backup,"startup-*").Length==count,"形式外項目は削除も増加もされない");
 }
 Console.WriteLine($"製品配置・保全 {checks}検査: 成功（合成DB／鍵のみ）");
 }
 if(part is null||part=="backup"){var t=sw.Elapsed;await InitStorageChecks.RunAsync();Console.Error.WriteLine("  [InitStorageChecks] "+(sw.Elapsed-t).TotalSeconds.ToString("F0")+"s");} // 運用者コマンド init-storage（新規インストール初期化）
 if(part is null||part=="backup"){var t=sw.Elapsed;await BackupRunnerChecks.RunAsync();Console.Error.WriteLine("  [BackupRunnerChecks] "+(sw.Elapsed-t).TotalSeconds.ToString("F0")+"s");} // 日次バックアップの作成・検証部品（BackupRunner）
 if(part is null||part=="migration"){var t=sw.Elapsed;await MigrationApplierChecks.RunAsync();Console.Error.WriteLine("  [MigrationApplierChecks] "+(sw.Elapsed-t).TotalSeconds.ToString("F0")+"s");} // migration自動適用の適用コア（MigrationApplier。設計PR②）
 if(part is null||part=="core"){var t=sw.Elapsed;await FirstSetupChecks.RunAsync();Console.Error.WriteLine("  [FirstSetupChecks] "+(sw.Elapsed-t).TotalSeconds.ToString("F0")+"s");} // 初回設定のWeb化 PR①：起動判定と初期化待ちホスト（作成操作なし）
 if(part is null||part=="core"){var t=sw.Elapsed;await FirstSetupCodeChecks.RunAsync();Console.Error.WriteLine("  [FirstSetupCodeChecks] "+(sw.Elapsed-t).TotalSeconds.ToString("F0")+"s");} // 初回設定のWeb化 PR②：一回限りのコードと限定セッション
 if(part is null||part=="core"){var t=sw.Elapsed;await FirstSetupStorageChecks.RunAsync();Console.Error.WriteLine("  [FirstSetupStorageChecks] "+(sw.Elapsed-t).TotalSeconds.ToString("F0")+"s");} // 初回設定のWeb化 PR③：DB・鍵の作成
 if(part is null||part=="core"){var t=sw.Elapsed;await FirstSetupAdminChecks.RunAsync();Console.Error.WriteLine("  [FirstSetupAdminChecks] "+(sw.Elapsed-t).TotalSeconds.ToString("F0")+"s");} // 初回設定のWeb化 PR④：初期管理者の作成と通常起動への移行
 if(part is null||part=="core"){var t=sw.Elapsed;await FirstSetupMailChecks.RunAsync();Console.Error.WriteLine("  [FirstSetupMailChecks] "+(sw.Elapsed-t).TotalSeconds.ToString("F0")+"s");} // 初回設定のメール先行 PR②：③のメール設定の保存・確認と、管理者作成での一括有効化
} finally {SqliteConnection.ClearAllPools();Directory.Delete(root,true);}
