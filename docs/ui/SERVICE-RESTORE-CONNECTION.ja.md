# サービス全体の復旧画面の接続

設計は [SERVICE-RESTORE-DESIGN](../runtime/SERVICE-RESTORE-DESIGN.ja.md)。固定mockは変更しない（製品側 `ProductUI/admin-users-view.js` の `SemServiceRestoreView`）。実認証モードだけ。demoには画面もAPIも無い。

## 画面

`#/admin/backups`（全体管理者のみ。それ以外は「全体管理者の権限が必要です」）。メニュー：サービス管理 > バックアップ管理 > 手動バックアップ／復旧・ロールバック。

- 手動バックアップ：作り方の案内だけ（作成はイベント詳細の「バックアップ」タブ。変更なし）。
- 復旧・ロールバック：影響の説明、前回の結果、予約の状況（取り消し）、候補の表、確認欄（名前の打ち直し＋同意＋パスキー）。イベント1件だけ戻すときはイベント詳細のタブから、と案内する。
- 状態：disabled（バックアップ先なし。失敗に見せない）／unavailable／ready。読取失敗は候補を出さず再読み込み。形の合わない応答は採用しない。

## API（`MapSemServiceRestore`）

| 経路 | 内容 |
|---|---|
| `GET /api/ui/admin/service-restore` | 状態・候補・予約・前回の結果・退避の件数と上限 |
| `POST …/reauth-options {name}` | コピーを検証し、再認証のオプションを返す |
| `POST …/requests {name, confirmName, credential}` | 再認証を消費し、予約を作る。成功は `scheduled`（`stopsInSeconds`） |
| `POST …/cancel {}` | 予約を取り消す（復元はされない） |

主なコード：`confirm`（名前不一致）／`reauthentication`／`reserved`（予約済み）／`disabled`／`reauth-locked`（429）／`pre-restore-limit`／検証失敗。いずれも固定語で、パス・例外本文・メール・鍵を含まない。

## 確認できること／できないこと

- できる：Hosting／EventAdmin／Authorization／ブラウザー（合成DB・仮想認証器・応答の注入）で、予約・拒否・再消去・画面の各状態。
- できない：**実NASでの復旧、composeの再起動、復元後の実機の見え方、人の受入**。
