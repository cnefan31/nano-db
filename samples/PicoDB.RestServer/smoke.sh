#!/usr/bin/env bash
# PicoDB.RestServer 端到端 smoke：REST 全部端点 + 状态码断言 + kill -9 强杀后重开数据完整性校验。
# 默认对当前平台的 NativeAOT 二进制测试；找不到则先 publish。
set -uo pipefail
cd "$(dirname "$0")/../.." || exit 1

PORT="${PORT:-18190}"
RID=$(uname -s | tr '[:upper:]' '[:lower:]')
ARCH=$(uname -m)
case "$RID-$ARCH" in
  linux-x86_64) RID=linux-x64 ;;
  darwin-arm64) RID=osx-arm64 ;;
  darwin-x86_64) RID=osx-x64 ;;
  *) echo "unsupported host $RID-$ARCH"; exit 1 ;;
esac
BIN="samples/PicoDB.RestServer/bin/Release/net10.0/$RID/publish/PicoDB.RestServer"
[ -x "$BIN" ] || dotnet publish samples/PicoDB.RestServer/PicoDB.RestServer.csproj -c Release -r "$RID" -p:PublishAot=true -p:TrimmerSingleWarn=false -p:IlcTreatWarningsAsErrors=true -o "$(dirname "$BIN")"

DB=$(mktemp -u /tmp/picodb-rest-smoke-XXXX).db
BASE="http://127.0.0.1:$PORT"
cleanup_db() { rm -f "$DB" "${DB%.db}-log.db" "${DB%.db}-tmp.db"; }
PID=""
stop() { [ -n "$PID" ] && kill -KILL "$PID" 2>/dev/null; [ -n "$PID" ] && wait "$PID" 2>/dev/null; PID=""; cleanup_db; }
trap stop EXIT

pass=0; fail=0
check() { # expected actual label
  if [ "$1" = "$2" ]; then pass=$((pass+1)); else fail=$((fail+1)); echo "FAIL $3: expected=$1 actual=$2"; fi
}

start() {
  "$BIN" --port "$PORT" --db "$DB" --seed 1000 --no-accesslog >/tmp/picodb-rest-smoke.log 2>&1 &
  PID=$!
  for _ in $(seq 1 60); do curl -s -m 1 -o /dev/null "$BASE/api/health" && return 0; sleep 0.2; done
  echo "server not ready: $(cat /tmp/picodb-rest-smoke.log)"; exit 1
}

start
# 1. AOT flag must be true in the published binary
check true "$(curl -s "$BASE/api/health" | python3 -c 'import json,sys; print(str(json.load(sys.stdin)["aot"]).lower())')" "health aot=true"
check '{"count":1000}' "$(curl -s "$BASE/api/stats")" "initial count 1000"
check 200 "$(curl -s -o /dev/null -w '%{http_code}' "$BASE/api/items/5")" "GET existing 200"
check 404 "$(curl -s -o /dev/null -w '%{http_code}' "$BASE/api/items/999999")" "GET missing 404"
check 400 "$(curl -s -o /dev/null -w '%{http_code}' "$BASE/api/items/abc")" "GET invalid id 400"

# POST -> 201 + id assigned
ID=$(curl -s -X POST -H 'Content-Type: application/json' -d '{"name":"smoke-item","age":42,"category":"smoke","payload":"hello"}' "$BASE/api/items" | python3 -c 'import json,sys; print(json.load(sys.stdin)["id"])')
check "1001" "$ID" "POST id=1001"
# PUT -> 200 updated
check updated "$(curl -s -X PUT -H 'Content-Type: application/json' -d '{"name":"updated","age":43,"category":"smoke","payload":"p2"}' "$BASE/api/items/$ID" | python3 -c 'import json,sys; print(json.load(sys.stdin)["name"])')" "PUT name updated"
check 400 "$(curl -s -o /dev/null -w '%{http_code}' -X POST -H 'Content-Type: application/json' -d 'not json' "$BASE/api/items")" "POST bad json 400"
check 400 "$(curl -s -o /dev/null -w '%{http_code}' -X POST -H 'Content-Type: application/json' -d '{"age":30}' "$BASE/api/items")" "POST missing name 400"

# list / range / batch / delete
check true "$(curl -s "$BASE/api/items?age=42&limit=50" | python3 -c 'import json,sys; d=json.load(sys.stdin); print(str(d["count"]>0 and all(i["age"]==42 for i in d["items"])).lower())')" "GET items?age=42 filters by age"
check 20 "$(curl -s "$BASE/api/items?limit=20" | python3 -c 'import json,sys; print(json.load(sys.stdin)["count"])')" "limit=20"
check 201 "$(curl -s -o /dev/null -w '%{http_code}' -X POST -H 'Content-Type: application/json' -d '{"items":[{"name":"b1","age":20},{"name":"b2","age":21}]}' "$BASE/api/items/batch")" "batch POST 201"
check 204 "$(curl -s -o /dev/null -w '%{http_code}' -X DELETE "$BASE/api/items/$ID")" "DELETE 204"
check 404 "$(curl -s -o /dev/null -w '%{http_code}' "$BASE/api/items/$ID")" "deleted row now 404"

# concurrency + kill -9 persistence
python3 - "$PORT" <<'PY'
import json, urllib.request, threading
def post(i):
    import sys
    port = sys.argv[1]
    r = urllib.request.Request(f"http://127.0.0.1:{port}/api/items", data=json.dumps({"name": f"p{i}", "age": 25, "category": "c", "payload": "x"}).encode(), headers={"Content-Type": "application/json"})
    with urllib.request.urlopen(r, timeout=10) as resp:
        assert resp.status == 201
ts = [threading.Thread(target=post, args=(i,)) for i in range(300)]
for t in ts: t.start()
for t in ts: t.join()
PY
BEFORE=$(curl -s "$BASE/api/stats" | python3 -c 'import json,sys; print(json.load(sys.stdin)["count"])')
kill -KILL "$PID"; wait "$PID" 2>/dev/null; PID=""
start
AFTER=$(curl -s "$BASE/api/stats" | python3 -c 'import json,sys; print(json.load(sys.stdin)["count"])')
check "$BEFORE" "$AFTER" "row count survives kill -9"

echo "REST smoke: pass=$pass fail=$fail"
[ "$fail" -eq 0 ]
