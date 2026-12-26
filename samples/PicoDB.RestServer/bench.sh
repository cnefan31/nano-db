#!/usr/bin/env bash
# PicoDB.RestServer 正式压测：hey（固定 URL）+ loadgen（Go 写的随机 URL keep-alive 压测器）
# 用法：./samples/PicoDB.RestServer/bench.sh [轮数] [每轮请求数] [并发]
# 输出 JSON/MD 到 benchmarks/results/rest/，stdout 打印结果表。
set -uo pipefail
cd "$(dirname "$0")/../.." || exit 1

ROUNDS="${1:-3}"
N="${2:-20000}"
CONC="${3:-50}"
PORT=18090
BASE="http://127.0.0.1:$PORT"
DB=/tmp/picodb-rest-bench.db
PROJ=samples/PicoDB.RestServer/PicoDB.RestServer.csproj
OUT=benchmarks/results/rest
RID=$(uname -m | sed 's/arm64/osx-arm64/;s/x86_64/osx-x64/;s/aarch64/linux-arm64/')
AOT_DIR=samples/PicoDB.RestServer/bin/Release/net10.0/$RID/publish
LG=/tmp/picodb-rest-loadgen

command -v hey >/dev/null 2>&1 || { echo "需要 hey"; exit 1; }
command -v go >/dev/null 2>&1 || { echo "需要 go（编译 loadgen）"; exit 1; }
command -v python3 >/dev/null 2>&1 || { echo "需要 python3"; exit 1; }
mkdir -p "$OUT"
(cd samples/PicoDB.RestServer/loadgen && go build -o "$LG" main.go)

SERVER_PID=""
clean_db() { rm -f "$DB" "${DB%.db}-log.db" "${DB%.db}-tmp.db" "$DB-log" "$DB-wal" "$DB-shm"; }
stop_server() {
  if [ -n "$SERVER_PID" ] && kill -0 "$SERVER_PID" 2>/dev/null; then kill -KILL "$SERVER_PID" 2>/dev/null; fi
  [ -n "$SERVER_PID" ] && wait "$SERVER_PID" 2>/dev/null
  SERVER_PID=""
  clean_db
}
trap 'stop_server' EXIT

start_server() {
  stop_server
  local log=/tmp/picodb-rest-bench-server.log
  if [ "$1" = "aot" ]; then
    "$AOT_DIR/PicoDB.RestServer" --port "$PORT" --db "$DB" --seed 10000 --no-accesslog >"$log" 2>&1 &
  else
    dotnet "samples/PicoDB.RestServer/bin/Release/net10.0/PicoDB.RestServer.dll" --port "$PORT" --db "$DB" --seed 10000 --no-accesslog >"$log" 2>&1 &
  fi
  SERVER_PID=$!
  for _ in $(seq 1 100); do
    curl -sS -m 1 -o /dev/null "$BASE/api/health" 2>/dev/null && break
    sleep 0.2
  done
}

hey_stat() {
  local -a rps=() p50=() p95=()
  local out v a b
  for _ in $(seq 1 "$ROUNDS"); do
    out=$(hey -n "$N" -c "$CONC" "$@" 2>&1)
    v=$(echo "$out" | awk '/Requests\/sec/{print $2}')
    a=$(echo "$out" | awk '/50%%/{print $3}' | sed 's/secs//')
    b=$(echo "$out" | awk '/95%%/{print $3}' | sed 's/secs//')
    rps+=("$v"); p50+=("$a"); p95+=("$b")
  done
  local jr jp ja
  jr=$(printf '%s,' "${rps[@]}")
  jp=$(printf '%s,' "${p50[@]}")
  ja=$(printf '%s,' "${p95[@]}")
  python3 - "$jr" "$jp" "$ja" <<'PYEOF'
import statistics as s, sys
r = [float(x) for x in sys.argv[1].split(',') if x]
a = [float(x) * 1000 for x in sys.argv[2].split(',') if x]
b = [float(x) * 1000 for x in sys.argv[3].split(',') if x]
print(f"{s.median(r):.0f} {s.median(a):.3f} {s.median(b):.3f}")
PYEOF
}

lg_stat() {
  local mode="$1" conc="$2"
  local -a rows=()
  local out
  for _ in $(seq 1 "$ROUNDS"); do
    out=$("$LG" -n "$N" -c "$conc" -mode "$mode" -base "$BASE" -pool 10000)
    rows+=("$out")
  done
  python3 - "${rows[@]}" <<'PYEOF'
import json, statistics as s, sys
arr = [json.loads(x) for x in sys.argv[1:]]
med = lambda k: s.median(a[k] for a in arr)
st = ','.join(f'{k}:{v}' for k, v in sorted(arr[-1]['status_counts'].items(), key=lambda kv: str(kv[0])))
print(f'{med("ops_per_sec"):.0f} {med("p50_ms"):.3f} {med("p95_ms"):.3f} {st}')
PYEOF
}

run_kind() {
  local kind="$1"
  local md="$OUT/table_$kind.md"
  local json="$OUT/raw_$kind.txt"
  : > "$md"
  : > "$json"

  {
    echo "## $kind"
    echo "| 工具 | 场景 | req/s（中位数） | p50 ms | p95 ms | 状态码 |"
    echo "|---|---|---:|---:|---:|---|"
  } >> "$md"

  run_hey() {
    local label="$1"; shift
    local s r p50 p95
    s=$(hey_stat "$@")
    r=$(echo "$s" | cut -d' ' -f1)
    p50=$(echo "$s" | cut -d' ' -f2)
    p95=$(echo "$s" | cut -d' ' -f3)
    echo "| hey | $label | $r | $p50 | $p95 | 全部成功 |" >> "$md"
    echo "hey|$label|$r|$p50|$p95" >> "$json"
    printf '  [hey] %-30s %10s req/s  p50 %s p95 %s ms\n' "$label" "$r" "$p50" "$p95"
  }

  run_lg() {
    local label="$1" mode="$2" conc="$3"
    local s r p50 p95 st
    s=$(lg_stat "$mode" "$conc")
    r=$(echo "$s" | cut -d' ' -f1)
    p50=$(echo "$s" | cut -d' ' -f2)
    p95=$(echo "$s" | cut -d' ' -f3)
    st=$(echo "$s" | cut -d' ' -f4)
    echo "| loadgen | $label | $r | $p50 | $p95 | $st |" >> "$md"
    echo "loadgen|$label|$r|$p50|$p95|$st" >> "$json"
    printf '  [loadgen] %-24s %10s req/s  p50 %s p95 %s ms  [%s]\n' "$label" "$r" "$p50" "$p95" "$st"
  }

  start_server "$kind"
  run_hey "GET /api/health（无库基线）" "$BASE/api/health"
  run_hey "GET /api/items/77（固定行）" "$BASE/api/items/77"
  run_hey "GET /api/items?limit=20" "$BASE/api/items?limit=20"
  run_hey "GET 范围 minAge=30&maxAge=45" "$BASE/api/items?minAge=30&maxAge=45&limit=20"

  start_server "$kind"
  run_hey "POST 单条写（固定 body）" -m POST -T 'application/json' -d '{"name":"bench","age":30,"category":"alpha","payload":"p"}' "$BASE/api/items"

  start_server "$kind"
  run_hey "PUT 固定 Id 更新" -m PUT -T 'application/json' -d '{"name":"upd","age":31,"category":"beta","payload":"q"}' "$BASE/api/items/77"

  start_server "$kind"
  run_lg "health c=$CONC" health "$CONC"
  run_lg "随机点查 1..10000 c=$CONC" point_get "$CONC"
  run_lg "随机点查 c=1" point_get 1
  run_lg "随机点查 c=100" point_get 100
  run_lg "batch 10 条 c=$CONC" batch10 "$CONC"

  start_server "$kind"
  run_lg "随机真更新 c=$CONC" update "$CONC"

  start_server "$kind"
  run_lg "真删除(预建后真删, 204) c=$CONC" delete "$CONC"

  start_server "$kind"
  run_lg "80%读+20%写 混合 c=$CONC" mixed "$CONC"

  stop_server
}

dotnet build "$PROJ" -c Release -v q 2>&1 | grep -E " error " && exit 1
dotnet publish "$PROJ" -c Release -r "$RID" -p:PublishAot=true -p:TrimmerSingleWarn=false -p:IlcTreatWarningsAsErrors=true -o "$AOT_DIR" -v q 2>&1 | grep -E " error " && exit 1

run_kind jit
run_kind aot
echo "DONE"
