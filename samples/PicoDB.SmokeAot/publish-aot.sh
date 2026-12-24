#!/usr/bin/env bash
# 一键：按本机 RID 严格 Native AOT 发布并运行 PicoDB.SmokeAot。
# 用法： samples/PicoDB.SmokeAot/publish-aot.sh [RID]     # RID 缺省取 `dotnet --info` 的 RID 字段
set -euo pipefail
cd "$(dirname "$0")/../.."
RID="${1:-$(dotnet --info | awk '/RID:/ {print $2}')}"
dotnet publish samples/PicoDB.SmokeAot -c Release -r "$RID" \
  -p:PublishAot=true -p:TrimmerSingleWarn=false -p:IlcTreatWarningsAsErrors=true \
  -o ./artifacts/smoke-aot
BIN="./artifacts/smoke-aot/PicoDB.SmokeAot"
[ -f "${BIN}.exe" ] && BIN="${BIN}.exe"
echo ">>> Executing native binary: $BIN"
exec "$BIN"
