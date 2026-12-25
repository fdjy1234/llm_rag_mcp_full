#!/usr/bin/env bash
# 備份與還原。在 compose 的 backup 服務裡執行，用法見 README「備份與還原」。
#   daily            每天自動備份（服務的預設動作）
#   now              立刻備份一次
#   list             列出備份
#   verify  檔名     試還原到暫時的資料庫並核對，不影響現有資料
#   restore 檔名     還原；原本的資料庫會改名保留
#   healthy          最近一次該做的備份是否完成（給健康檢查用）
# 連線設定用標準的 PGHOST、PGUSER、PGPASSWORD、PGDATABASE。
set -euo pipefail
shopt -s inherit_errexit
umask 077

DB=${PGDATABASE:-llmrag}
DIR=${BACKUP_PATH:-/backups}
AT=${BACKUP_TIME:-02:00}
KEEP=${BACKUP_KEEP_DAYS:-30}
SCRATCH="${DB}_verify"                                   # 試還原用，隨時可以刪
APPEND_ONLY="AdviceRecords AdviceDecisions SystemEvents" # 只能新增的資料表
export PGCLIENTENCODING=UTF8
export PGDATABASE=postgres                               # 以下一律明確指定資料庫

say() { echo "$(date '+%F %T') $*"; }
die() { say "失敗：$*" >&2; exit 1; }
sql() { psql -X -q -A -t -v ON_ERROR_STOP=1 -d "$1" -c "$2"; }

# 依時間排序，最後一個最新
backups() { find "$DIR" -maxdepth 1 -name "$DB-[0-9]*-[0-9]*.dump" -printf '%f\n' | sort; }

# 查詢失敗時直接結束，不能當成「沒有這張表」
has_table() {
  case "$(sql "$1" "SELECT to_regclass('\"$2\"') IS NOT NULL")" in t) return 0 ;; f) return 1 ;; *) die "無法查詢資料庫 $1" ;; esac
}

# 每張表一行「名稱=筆數」；較早的版本可能還沒有某些表
counts() {
  local t
  for t in $APPEND_ONLY AdviceOriginals DecisionOriginals Documents ClauseFiles Users; do
    if has_table "$1" "$t"; then echo "$t=$(sql "$1" "SELECT count(*) FROM \"$t\"")"; fi
  done
}
value() { sed -n "s/^$2=//p" <<<"$1"; }

# 每張只能新增的表都要有兩個啟用中的觸發器（修改刪除、清空）
check_guard() {
  local t n
  for t in $APPEND_ONLY; do
    has_table "$1" "$t" || continue
    n=$(sql "$1" "SELECT count(*) FROM pg_trigger t JOIN pg_proc p ON p.oid = t.tgfoid WHERE t.tgrelid = '\"$t\"'::regclass AND p.proname = 'reject_audit_change' AND t.tgenabled IN ('O', 'A')")
    [ "$n" = 2 ] || { say "$t 缺少「不可修改或刪除」的保護" >&2; return 1; }
  done
}

# 實際試一次。清空會鎖住資料表，所以只對暫時的資料庫做
try_guard() {
  local t reply
  for t in $APPEND_ONLY; do
    has_table "$1" "$t" || continue
    reply=$(sql "$1" "BEGIN; TRUNCATE \"$t\" CASCADE; ROLLBACK" 2>&1) || true   # 被擋下時 psql 會回傳失敗，正是我們要的
    [[ "$reply" == *不可修改或刪除* ]] || { say "$t 的保護沒有作用" >&2; return 1; }
  done
}

drop_scratch() { dropdb --if-exists --force "$SCRATCH" 2>/dev/null || true; }

# 還原到暫時的資料庫。任何一個錯誤都算失敗，不留半套資料。
# 不還原帳號權限：換一台機器時網站的帳號可能還不存在，由 migrate 重新設定
load_scratch() {
  drop_scratch
  createdb -T template0 "$SCRATCH"
  pg_restore --exit-on-error --no-owner --no-privileges -d "$SCRATCH" "$1" || return 1
  check_guard "$SCRATCH" && try_guard "$SCRATCH"
}

# 找出備份檔並核對雜湊、還原後的筆數與保護。成功時資料留在暫時的資料庫
load_and_check() {
  local file="$DIR/$1" info restored line
  [[ "$1" != */* && "$1" == *.dump ]] || die "請只給備份檔名，例如 $DB-20270101-020000.dump"
  [ -f "$file" ] || die "找不到 $1，請用 list 查看有哪些備份"
  info=""
  if [ -f "$file.info" ]; then
    info=$(cat "$file.info")
    [ "$(sha256sum <"$file" | cut -d' ' -f1)" = "$(value "$info" sha256)" ] || die "$1 的內容與備份當時不同，檔案可能損壞或被改過"
  else say "注意：沒有 $1.info，無法核對雜湊與筆數"; fi
  load_scratch "$file" || die "$1 無法完整還原"
  restored=$(counts "$SCRATCH")
  while read -r line; do
    [[ -z "$line" || "$line" == sha256=* ]] && continue
    grep -qxF -- "$line" <<<"$restored" || die "筆數不符：備份時 $line，還原後 $(value "$restored" "${line%%=*}")"
  done <<<"$info"
}

backup() {
  local name file before after restored t n old cutoff
  [ "$(sql postgres "SELECT count(*) FROM pg_database WHERE datname = '$DB'")" = 1 ] || die "找不到資料庫 $DB"
  has_table "$DB" __EFMigrationsHistory || die "資料庫還沒有資料表，等 web 第一次啟動後再備份"
  check_guard "$DB" || die "現有資料庫的保護不完整，請先查明原因"

  name="$DB-$(date +%Y%m%d-%H%M%S).dump"; file="$DIR/$name"
  rm -f "$DIR"/.partial-*
  before=$(counts "$DB")
  pg_dump -Fc -d "$DB" -f "$DIR/.partial-$name" || die "pg_dump 沒有完成"
  after=$(counts "$DB")

  load_scratch "$DIR/.partial-$name" || die "備份檔無法完整還原，不予保留"
  restored=$(counts "$SCRATCH")
  # 備份途中可能有新紀錄，所以筆數要介於前後之間；這些表只會增加
  for t in $APPEND_ONLY; do
    n=$(value "$restored" "$t"); [ -z "$(value "$before" "$t")" ] && continue
    [ "$n" -ge "$(value "$before" "$t")" ] && [ "$n" -le "$(value "$after" "$t")" ] || die "$t 的筆數不符"
  done
  { echo "sha256=$(sha256sum <"$DIR/.partial-$name" | cut -d' ' -f1)"; echo "$restored"; } >"$file.info"
  mv "$DIR/.partial-$name" "$file"   # 檢查全部通過才用正式檔名
  say "備份完成並已試還原：$name（$(du -h "$file" | cut -f1)，建議紀錄 $(value "$restored" AdviceRecords) 筆）"

  # 有了新的備份才刪舊的
  cutoff="$DB-$(date -d "-$KEEP days" +%Y%m%d-%H%M%S).dump"
  for old in $(backups); do
    if [[ "$old" < "$cutoff" ]]; then rm -f "$DIR/$old" "$DIR/$old.info"; say "已刪除超過 $KEEP 天的 $old"; fi
  done
}

in_use() { sql postgres "SELECT count(*) FROM pg_stat_activity WHERE datname = '$DB'"; }

restore() {
  local kept now
  [ "$(in_use)" = 0 ] || die "還有程式連著資料庫，請先執行 docker compose stop web"
  load_and_check "$1"
  sql "$SCRATCH" "ANALYZE"
  now=$(counts "$DB"); kept="${DB}_before_$(date +%Y%m%d_%H%M%S)"
  # 兩個改名在同一個交易裡，要嘛都成功，要嘛都沒發生
  sql postgres "BEGIN; ALTER DATABASE \"$DB\" RENAME TO \"$kept\"; ALTER DATABASE \"$SCRATCH\" RENAME TO \"$DB\"; COMMIT" || die "無法切換資料庫，現有資料沒有改變"
  say "已還原 $1；請執行 docker compose up -d web，它會先重新設定網站帳號的權限"
  say "建議紀錄：還原前 $(value "$now" AdviceRecords | grep . || echo 0) 筆，還原後 $(value "$(counts "$DB")" AdviceRecords) 筆"
  say "原本的資料庫保留為 $kept，確認不需要後可用 dropdb $kept 刪除"
}

# 最近一次該備份的時間，例如現在是 01:00、設定 02:00，就是昨天 02:00
last_due() {
  local due; due=$(date -d "today $AT" +%Y%m%d-%H%M%S)
  [[ "$(date +%Y%m%d-%H%M%S)" < "$due" ]] && due=$(date -d "yesterday $AT" +%Y%m%d-%H%M%S)
  echo "$DB-$due.dump"
}
is_done() { local newest; newest=$(backups | tail -1); [[ -n "$newest" && ! "$newest" < "$(last_due)" ]]; }

daily() {
  [[ "$AT" =~ ^([01][0-9]|2[0-3]):[0-5][0-9]$ ]] || die "BACKUP_TIME 要像 02:00"
  [[ "$KEEP" =~ ^[1-9][0-9]*$ ]] || die "BACKUP_KEEP_DAYS 要是正整數"
  trap 'exit 0' TERM INT
  say "每天 $AT 自動備份，保留 $KEEP 天"
  while true; do
    # 關機錯過的時間，開機後會補做；失敗時十分鐘後再試
    if is_done; then sleep 60 & else
      if PGDATABASE="$DB" bash "$0" now; then continue; fi   # 上面已把 PGDATABASE 改成 postgres
      sleep 600 &
    fi
    wait $!
  done
}

# 同時只能有一個備份或還原
exclusive() {
  exec 9>/tmp/llmrag-backup.lock
  flock -n 9 || die "另一個備份或還原正在進行"
  trap drop_scratch EXIT
}

case "${1:-}" in
  daily) daily ;;
  now) exclusive; backup ;;
  list) for f in $(backups); do echo "$f  $(du -h "$DIR/$f" | cut -f1)"; done ;;
  verify) exclusive; load_and_check "${2:-}"; say "$2 可以完整還原，筆數與保護都正確"; counts "$SCRATCH" ;;
  restore) exclusive; restore "${2:-}" ;;
  healthy) is_done ;;
  *) sed -n '2,9p' "$0"; exit 2 ;;
esac
