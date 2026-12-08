# 保管一覧の読取APIの接続

全体管理者と担当管理者（いずれかのイベントの担当）が、**保管中のバックアップの一覧と、自動バックアップの最後の成功／失敗**を読むAPI。設計は [日次バックアップ設計書](../runtime/DAILY-BACKUP-DESIGN.ja.md) 8.2（`GET /api/ui/admin/backups`）。**この接続はAPI（サーバー）のみ**で、画面は別PR（[BACKUP-SCREEN-CONNECTION](BACKUP-SCREEN-CONNECTION.ja.md) の「未接続」の解消）。`wwwroot`・`Program.cs`・migration・`model-provenance.json` は変更しない。**実DB・実鍵・実volumeには触れていない**（検査は合成DB・一時ディレクトリの合成コピーだけ）。

## API

実認証モード（`MapSemEventCreation` 経由）だけに登録され、**demoには存在しない**。**GETだけ**（削除・復元・更新の経路は無い。POST／DELETE は404／405）。

`GET /api/ui/admin/backups` → 200

| 項目 | 内容 |
|---|---|
| `state` | `disabled`（保存先 `SEM_BACKUP_DIRECTORY` が未構成）／`unavailable`（保存先が無い・リンク・読めない）／`ready` |
| `items[]` | 保管中のコピー。名前の時刻の新しい順、最大100件。`{kind（auto／manual）, at（UNIX秒。コピー名の時刻＝UTC）, verified, bytes}`。`bytes` は検証済みで `verified.json` にサイズがあるときだけ（それ以外は `null`） |
| `truncated` | 走査または一覧の上限（走査5000件・一覧100件）に達して、全部は返していないとき `true` |
| `lastAuto` | 状態ファイル `backup-status.json` の最後の自動。`null` または `{result, at, bytes, seconds}`。`result` は固定語（`ok`／`unavailable`／`space`／`copy`／`verify`／`mark`／`cancelled`／`failed-attempts-limit`／`failed`。未知の語は `failed` に丸める）。`bytes`・`seconds` は `ok` のときだけ。状態ファイルが無い・壊れた・64KB超・リンクのときは `null`（成功に見せない） |
| `consecutiveFailures` | 連続失敗回数（状態ファイル。読めなければ0） |
| `nextAuto` | **全体管理者にだけ**キーごと含める：`{at（UNIX秒・目安）, timeOfDayMinutesJst, todayDone}`。当日（JST）の検証済みの自動があれば翌日の指定時刻、無ければ当日の指定時刻（過ぎていれば次の周期＝最大約1分後に作る目安）。指定時刻は `BackupSchedules`（行なしは03:30） |

- **権限**：手動実行（`backup-runs`）と同じ。全体管理者、またはいずれかのイベントの担当管理者（毎回DBで確認）。未認証401・限定セッション403・一般／降格後で担当なしは403（本文は同一で一覧を含まない）。
- **`nextAuto` を担当管理者に含めない理由（判断）**：設計書4章は時刻設定を「全体管理者だけ（担当管理者・一般は 403。時刻設定は手動実行と別の権限）」としている。時刻設定APIが担当管理者に閉じている以上、同じ値を一覧で渡すと権限の線が崩れるため、担当管理者の応答にはキー自体を出さない（`null` にもしない。画面側は「キーが無い＝全体管理者が設定する旨を出す」で足りる）。
- **境界**：実認証・`no-store`・クエリ文字列と本文は400。流量制限は **専用のIP別の窓 `sem-backup-state`**（手動の状態取得 `GET backup-runs` と同じ窓。イベント系の共有読取窓 `sem-event-read` と管理系の `sem-event-admin` は消費しない）＋ユーザー別（`BackupManualUserPermitLimit`＝30回/分・暫定。手動の状態取得・実行とは別の枠 `backup-list-read:`）。
- **保存先の走査**（`BackupListReader`）：保存先直下の実ディレクトリのうち、名前が自動／手動の形式（`BackupNames`）に一致し、名前の時刻が読めるものだけが対象。**リンク・形式外・通常ファイル・`pre-restore-*`・不正な日付の名前は一覧に出さず、辿らない**（保存先自体がリンクなら `unavailable`）。`verified.json`（JSONで `files` が配列。`BackupRetention.IsVerified` と同じ規則）が無い・壊れたものは `verified:false`（残骸）として出す（検証済みに見せない・サイズなし）。**保存先は一切変更しない**（読取のみ・DBも不変）。
- **応答に出ないもの**：コピーの名前（ディレクトリ名）・パス・`verified.json` の中身（sha256・migration一覧・作成者）・例外本文・利用者・メール・操作番号・手動の最後の結果や復元の記録。出るのは固定語・種類・時刻・件数・バイト数・所要秒だけ。

## 確認できること／できないこと

| 確認できる | 確認できない（この接続の対象外） |
|---|---|
| 保管中のコピーの種類・作成時刻・検証済みか・サイズ（新しい順100件まで） | コピーの名前・場所・中身、今のイメージで復元できるか（`migrations` の一致。復元は運用者の手順） |
| 自動バックアップの最後の成功／失敗（固定語・時刻・サイズ・所要秒）と連続失敗回数 | 失敗の原因の詳細（例外本文・パスは持たない。段階の固定語まで） |
| 次回の自動実行の目安（全体管理者のみ） | 実行時刻の保証（起動直後・失敗後の再試行・実行中で前後する） |
| 残骸（未検証）が混ざっていること（`verified:false`） | 残骸の削除・整理（削除・復元・自動の停止はこのAPIに無い） |
| 保存先が未構成（`disabled`）・読めない（`unavailable`）の区別 | 保存先の空き容量・実volumeの状態（運用者の確認） |

状態ファイルは「最後に実行した時点」の記録で、手動・自動の保持整理や復元で消えたコピーとは時点がずれ得る（一覧は保存先の実体、`lastAuto` は状態ファイル）。

## 仮決定（変更したい場合は指摘してほしい）

1. 上限：走査5000件・一覧100件・状態ファイル64KB（暫定。自動7件＋手動180日保持なら通常は届かない）。
2. 経路名は設計書8.2どおり `backups`（手動の `backup-runs` は据え置き。統合は画面接続時に判断）。
3. 一覧は残骸（`verified:false`）も出す。件数の絞込み・「残骸の件数」の別項目は設けない（一覧に載せた範囲で数えられる）。
4. `nextAuto` は全体管理者のみ（上記）。担当管理者に時刻を見せる場合は、時刻設定の権限（設計書4章）の見直しが先。

## 検査

`tests/Sem.EventAdmin.Checks/BackupListChecks.cs`（`dotnet run --project tests/Sem.EventAdmin.Checks -c Release -- --backup-list` で単独実行も可）：各役割（全体管理者・担当管理者・一般・降格後・未認証・限定Cookie・失効）、未構成（`disabled`）、保存先なし／リンク（`unavailable`）、空、複数件（auto／manual混在・未検証・壊れた印・リンク・形式外・不正日付・通常ファイル・`pre-restore-*`）、状態ファイル（成功・失敗・未知の語・壊れた・上限超・リンク）、パス・名前・内部の詳細が出ないこと、保存先とDBが変わらないこと、POST／DELETEが無いこと、専用窓（イベント系・管理系の窓を消費しない）・ユーザー別制限、件数・時間の上限（130件・5000件超）。ローカルのみ。CI・実機・実volume・人の受入は未実施。
