# PicoDB.RestServer

用 **NanoHttp.Server 1.4.3**（Socket + Kestrel 移植解析，零反射 HTTP/1.1 服务器）+ **PicoDB**（源生成 `IBsonConverter<T>`，零反射数据库门面）搭的 **REST 后端示例**，支持 **NativeAOT 发布** 和 **`hey` 压测**。

## 依赖

- HTTP 层通过 NuGet 引用 **`NanoHttp` / `NanoHttp.Server` 1.4.3**（nuget.org 已发布）
- 数据库层通过项目引用引用本仓库 `src/PicoDB` 与源生成器 `src/PicoDB.Generators`（已发布包为 `PicoDB`）
- NativeAOT 下 JSON 全部走 `JsonSerializerContext` 源生成（`ApiJson`），映射全部走生成器产出的 `Item__BsonConverter`

## 端点

| 方法 | 路径 | 说明 |
|---|---|---|
| `GET` | `/api/health` | 纯 HTTP 健康检查（不查库），返回 `{"status":"ok","aot":true/false}` |
| `GET` | `/api/items/{id}` | 主键点查（`200` / `404` / 非法 id `400`） |
| `GET` | `/api/items?age=30` | 按 Age 精确查（走 `$.Age` 索引） |
| `GET` | `/api/items?minAge=20&maxAge=40&limit=50` | 索引范围查询（`BETWEEN` / `>=` / `<=`），`limit` 1..1000 |
| `GET` | `/api/items?orderBy=Name&desc=1&limit=20` | 排序分页（`desc=1` 降序） |
| `POST` | `/api/items` | 单条新建，返回 `201` + 分配后的 `id`；缺 `name` 或 `age` 越界返回 `400` |
| `PUT` | `/api/items/{id}` | 全量更新，存在 `200` / 不存在 `404` |
| `DELETE` | `/api/items/{id}` | 删除，成功 `204` / 不存在 `404` |
| `POST` | `/api/items/batch` | 批量插入（`{"items":[...]}`，1..10000 条），`201` 返回 `{"inserted":N}` |
| `GET` | `/api/stats` | 返回当前全表行数 `{"count":N}`（全表 `COUNT(*)`，开销较大） |
| `GET` | `/api/bench/prepare?count=N` | 压测辅助：插入 N 条并返回它们的真实自增 Id 列表，用于「真删除」压测 |

## 编译与运行

```bash
# JIT 调试运行（不预填种子数据可加 --seed 0）
dotnet run --project samples/PicoDB.RestServer -c Release -- --port 8090 --db /tmp/picodb-rest.db --seed 10000

# NativeAOT 发布（严格 IL 警告视为错误）
dotnet publish samples/PicoDB.RestServer/PicoDB.RestServer.csproj \
  -c Release -r osx-arm64 -p:PublishAot=true -p:TrimmerSingleWarn=false -p:IlcTreatWarningsAsErrors=true \
  -o samples/PicoDB.RestServer/bin/Release/net10.0/osx-arm64/publish

./samples/PicoDB.RestServer/bin/Release/net10.0/osx-arm64/publish/PicoDB.RestServer \
  --port 8090 --db /tmp/picodb-rest.db --seed 10000
```

启动参数：`--host`（默认 `127.0.0.1`）、`--port`（默认 `8090`）、`--db`（文件路径，默认 `/tmp/picodb-rest.db`）、`--seed`（库为空时预填的行数，默认 `10000`，传 `0` 不预填）、`--no-accesslog`（关闭 NanoHttp 访问日志，压测脚本默认加上）。

> 注意 `aot` 标志用 `RuntimeFeature.IsDynamicCodeCompiled` 判断（**不是** `IsDynamicCodeSupported`：如果把 `PublishAot=true` 写死在 `.csproj` 里，`dotnet run` 普通 JIT 运行也会被设置 `IsDynamicCodeSupported=false`，导致 JIT 和 AOT 分不出来）。所以本项目 `csproj` 只声明 `IsAotCompatible=true`，AOT 参数由发布命令显式传入。

## 端到端 smoke（正确性 + 强杀恢复）

```bash
./samples/PicoDB.RestServer/smoke.sh
```

覆盖全部端点的状态码与语义（201/200/204/400/404、JSON 校验、过滤条件正确性、300 线程并发写入）以及 **`kill -9` 强杀进程后重开行数一致**。已接入本仓库 `.github/workflows/ci.yml` 的 `linux-x64` AOT 任务。

## hey 压测（`bench.sh`）

```bash
# 默认 3 轮、每轮 20000 请求、并发 50；JIT 与 AOT 都跑
./samples/PicoDB.RestServer/bench.sh

./samples/PicoDB.RestServer/bench.sh 5 50000 50   # 5 轮 × 50000 请求
```

脚本同时跑两类工具：

1. **`hey`**：一次只能压一个固定 URL（`GET /api/health`、`GET /api/items/77`、列表、范围、`POST` 单条写、`PUT` 固定 Id 更新）；
2. **`loadgen`（`loadgen/main.go`，Go 写的 keep-alive 客户端）**：支持 **随机 Id 点查 / 真随机更新 / 先预建再真删除（100% 204）/ 80% 读 20% 写混合 / 批量 10 条** 与不同并发（c=1 / 50 / 100）。**为什么需要它**：`hey` 对 `DELETE /api/items/77` 只有第 1 次是真删除，其余全是 `404`；对 `GET` 固定行也永远命中缓存里同一行。

**口径与注意事项**：
- 默认**关闭访问日志**（`--no-accesslog`）：NanoHttp 默认同步写访问日志，实测会把吞吐砍掉几十个百分点；本示例 `Logger` 为 `NullLogger`，开关日志差距已很小（见下）。
- 每个写场景起跑前都新建空库、重新插入 10,000 条种子数据，避免上一轮写满导致结果漂移。
- 多轮取**中位数**，完整实测数据与结论见 [docs/REST_SERVER_BENCHMARK.md](../../docs/REST_SERVER_BENCHMARK.md)。
