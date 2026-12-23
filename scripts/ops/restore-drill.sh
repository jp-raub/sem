#!/usr/bin/env bash
# 復元訓練（restore drill。DAILY-BACKUP-DEPLOY 8章の10）。実際のバックアップ1件を、公開版のデータに触れずに復元できるか確かめる。
#
# 安全：公開版の /data（DB・鍵）・コンテナ・sem-cd には一切触れない。
#   - バックアップの置き場（BACKUP_DIR）は読み取りだけ（選んだ1件を作業用の一時ディレクトリへコピーするだけ。置き場には何も書かない）。
#   - 復元は、一時ディレクトリの空の /data（このスクリプトが作る合成の空DB・新しい鍵）へだけ行う。公開版の volume は mount しない。
#   - 環境ファイルは秘密を含まない（ダミーの Origin と一時パスだけ）。実行後に作業領域ごと消す（--keep を付けたときは残す）。
#
# 使い方（アプリを止める必要はない。実行は `app` と同じ UID のコンテナ内。docker を使える権限で）:
#   curl -fsSL https://raw.githubusercontent.com/jp-raub/sem/main/scripts/ops/restore-drill.sh | bash
#   引数は省略できる。稼働中の SEM コンテナ（イメージのラベル org.opencontainers.image.source が https://github.com/jp-raub/sem）を `docker inspect` で読むだけで、
#   イメージ（稼働中と同じもの）と /backup のホスト側パスを自動で見つける。見つからない・複数あるときだけ、次の引数で渡す（`bash -s -- --image … --backup-dir …`）:
#   --image <稼働中と同じイメージのIDまたはdigest> --backup-dir <稼働中の /backup が置かれているホストのパス> [--name <バックアップ名>] [--keep]
#   --name を省くと、verified.json がある自動・手動の最新の1件を使う（今のイメージで戻せるかは隔離配置での --check が判定する）。
#
# 終了コード: 0＝--list・--check・--confirm（隔離した配置への復元）がすべて成功／1＝いずれかが失敗（出力に理由の語が出る）／2＝引数・前提の誤り。
# 出力は復元コマンドの結果行（result=… などの固定語）だけ。バックアップの中身・鍵・個人情報は出さない。
set -uo pipefail

image="" src="" name="" keep=0
while [ $# -gt 0 ]; do
  case "$1" in
    --image) image=${2:-}; shift 2 ;;
    --backup-dir) src=${2:-}; shift 2 ;;
    --name) name=${2:-}; shift 2 ;;
    --keep) keep=1; shift ;;
    *) echo "使い方: $0 --image <digest> --backup-dir <path> [--name <name>] [--keep]" >&2; exit 2 ;;
  esac
done
docker=${DRILL_DOCKER:-docker}

# 稼働中の SEM コンテナを読み取りだけで探す（docker inspect のみ。停止・変更・exec はしない）。
if [ -z "$image" ] || [ -z "$src" ]; then
  found=()
  while read -r id; do
    [ -n "$id" ] || continue
    label=$("$docker" inspect -f '{{index .Config.Labels "org.opencontainers.image.source"}}' "$id" 2>/dev/null)
    [ "$label" = "https://github.com/jp-raub/sem" ] && found+=("$id")
  done < <("$docker" ps -q 2>/dev/null)
  if [ "${#found[@]}" = 1 ]; then
    [ -n "$image" ] || image=$("$docker" inspect -f '{{.Image}}' "${found[0]}")
    [ -n "$src" ] || src=$("$docker" inspect -f '{{range .Mounts}}{{if eq .Destination "/backup"}}{{.Source}}{{end}}{{end}}' "${found[0]}")
    echo "稼働中のコンテナから取得: image=${image:0:19}… backup-dir=${src:-（なし）}"
  else
    echo "稼働中の SEM コンテナを1つに特定できません（${#found[@]}件）。--image と --backup-dir を渡してください" >&2
  fi
fi
[ -n "$image" ] && [ -n "$src" ] || { echo "引数が足りません（--image と --backup-dir が必要。/backup が mount されていない場合は日次バックアップが未設定です）" >&2; exit 2; }

work=$(mktemp -d "${TMPDIR:-/tmp}/sem-restore-drill.XXXXXX") || exit 2
chmod 700 "$work"
mkdir -p "$work/data/keys" "$work/pre" "$work/backup"
cleanup() {
  if [ "$keep" = 1 ]; then echo "作業領域を残しました: $work（確認後に自分で消してください）"; return; fi
  # コンテナ内の app（UID 1654）が作ったファイルは所有者が違うため、同じイメージの中で消す（失敗したら場所を示す）。
  "$docker" run --rm --user root --entrypoint /bin/sh -v "$work:/w" "$image" -c 'rm -rf /w/data /w/pre /w/backup' >/dev/null 2>&1
  rm -rf "$work" 2>/dev/null || echo "作業領域を消せませんでした。内容を確認して消してください: $work" >&2
}
trap cleanup EXIT

# 環境ファイル（秘密なし）。Origin はダミー（このコンテナは待ち受けず、運用者コマンドだけを実行する）。
envfile="$work/env"
cat >"$envfile" <<ENV
SEM_APPLICATION_MODE=authenticated
SEM_AUTH_ORIGIN=https://restore-drill.invalid
SEM_AUTH_DATABASE=/data/sem.db
SEM_AUTH_KEYS_DIRECTORY=/data/keys
SEM_AUTH_BACKUP_DIRECTORY=/pre
SEM_BACKUP_DIRECTORY=/backup
ENV
chmod 600 "$envfile"
# 作業用ディレクトリを app（UID 1654）の所有・0700 にする。sudo なしの実行者は chown できず、umask や ACL（Synology など）で
# 作成時の権限も実行環境で変わるため、同じイメージの root で所有者と権限を明示する（アプリの「他者が書ける保存先は拒否」は緩めない。
# 以前の chmod a+rwX の代替は 0777 になり unsafe-permissions で失敗した）。作業領域の中だけを対象にする。
prepare() {
  "$docker" run --rm --user root --entrypoint /bin/sh -v "$work:/w" "$image" -c \
    'chown -R 1654:1654 /w/data /w/pre /w/backup && chmod 700 /w/data /w/data/keys /w/pre /w/backup && find /w/backup -type d -exec chmod u+rwx,go-w {} + && find /w/backup -type f -exec chmod u+rw,go-w {} +' \
    || { echo "作業領域の権限の準備に失敗しました" >&2; return 1; }
}
op() { "$docker" run --rm --user app -v "$work/data:/data" -v "$work/pre:/pre" -v "$work/backup:/backup" --env-file "$envfile" "$image" --host-operator "$@"; }

fail=0
step() { echo "== $*"; }

# 1. 対象のバックアップを選び、読み取りだけで作業領域へコピーする。
# 置き場の各バックアップは app（UID 1654）の 0700 で作られるため、sudo なしの実行者は中の verified.json を読めない
# （「見つからない」と誤って見える）。そこで、置き場は読み取り専用（:ro）で mount した同じイメージの root コンテナで読む。
# 置き場には何も書かない（:ro）。コンテナは作業領域と置き場以外に触れない。
srcrun() { "$docker" run --rm --user root --entrypoint /bin/sh -v "$src:/src:ro" -v "$work:/w" "$image" -c "$@"; }
if [ -z "$name" ]; then
  # 自動・手動のうち verified.json がある最新の1件を、名前の時刻（auto-日付-時刻… と manual-時刻…）で選ぶ。
  # 今のイメージで戻せるか（migration の一致）は、隔離した配置での --check が判定する。
  name=$(srcrun 'for d in /src/auto-* /src/manual-*; do
    [ -f "$d/verified.json" ] || continue
    b=$(basename "$d"); t=$(printf "%s" "$b" | grep -oE "[0-9]{8}T[0-9]{9}" | tail -n 1)
    [ -n "$t" ] && printf "%s %s\n" "$t" "$b"
  done | sort | tail -n 1 | cut -d" " -f2') || { echo "バックアップの置き場を読めませんでした（docker を使えない・置き場が mount できない）。--name を省いた選択に失敗: $src" >&2; exit 1; }
  [ -n "$name" ] || { echo "検証済み（verified.json あり）の自動・手動バックアップが見つかりません（root コンテナで置き場を読んだ結果。置き場: $src）" >&2; exit 1; }
fi
case "$name" in */*|*..*|"") echo "バックアップ名が不正です" >&2; exit 2 ;; esac
srcrun '[ -d "/src/$0" ]' "$name" || { echo "バックアップが見つかりません: $name" >&2; exit 2; }
step "コピー（読み取りだけ）: $name"
srcrun 'cp -a "/src/$0" "/w/backup/$0"' "$name" || { echo "コピーに失敗しました" >&2; exit 1; }
# コピーは root コンテナで行ったため、続けて app の所有・0700 にする。
prepare || exit 1
# 2. 隔離した空の配置を作る（合成の空DB＋新しい鍵。復元の前に「今のDB」が要るため）。
step "init-storage（隔離した空の配置。公開版ではない）"
op init-storage --confirm || { echo "隔離配置の初期化に失敗しました" >&2; exit 1; }

# 3. 一覧・検査・復元（すべて隔離した配置の中）。
step "restore-backup --list"; op restore-backup --list || fail=1
step "restore-backup --check $name"; op restore-backup --check "$name" || fail=1
if [ "$fail" = 0 ]; then
  step "restore-backup --confirm $name（隔離した配置へ）"; op restore-backup --confirm "$name" || fail=1
fi

if [ "$fail" = 0 ]; then
  echo "== 結果: 成功（--list・--check・--confirm とも成功。公開版には触れていない）"
  echo "次の確認は人が行う: 復元後の起動・ログイン・データの見え方は、この訓練の範囲外（8章の12）"
else
  echo "== 結果: 失敗（上の result=… の語を記録してください。公開版には触れていない）" >&2
fi
exit "$fail"
