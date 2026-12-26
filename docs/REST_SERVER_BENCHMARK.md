# PicoDB.RestServer（NanoHttp + PicoDB + NativeAOT）REST 压测报告

本报告基于 **`samples/PicoDB.RestServer`**：用 **NanoHttp.Server 1.4.3**（NuGet，Socket + Kestrel 移植解析）做 HTTP 层、**PicoDB**（本仓库源码 + 源生成映射）做数据库后端，**NativeAOT 原生二进制**（同时给出 JIT 对照），用 **`hey`** 与一个自写的 **Go 随机 Id 压测客户端 `loadgen`** 压测读写。

代码与脚本全部在仓库内可复现：
- 服务：`samples/PicoDB.RestServer/Program.cs`（端点与 AOT JSON 源生成 `ApiJson`）、`Item.cs`（`[Entity]` + `[Index("Age")]` / `[Index("Name")]`）
- 压测：`samples/PicoDB.RestServer/bench.sh`、`loadgen/main.go`
- 正确性 smoke：`samples/PicoDB.RestServer/smoke.sh`（15 项断言，含 `kill -9` 强杀重开）
- 原始输出：`benchmarks/results/rest/table_jit.md`、`table_aot.md`、`extra.json`

## 环境

- **OS / CPU / RAM**：macOS 15.7.9（`osx-arm64`），Apple M1 Pro（10 logical cores），32 GiB
- **.NET SDK / 运行时**：SDK `10.0.404`；JIT 为 `net10.0` CoreCLR，AOT 为 `PublishAot=true -p:TrimmerSingleWarn=false -p:IlcTreatWarningsAsErrors=true` 原生二进制（**0 IL 警告**）
- **产物大小**：`PicoDB.RestServer` 单文件 Mach-O arm64 原生可执行 **6,943,616 B（6.62 MiB）**，无托管 DLL 依赖目录
- **持久化级别**：`balanced`（`CHECKPOINT=1000` 页自动 checkpoint，WAL 写入 OS 页缓存，不做每次提交 fsync；与 `docs/BENCHMARK_REPORT.md` 的 `balanced` 定义一致）。**这不是每次提交都 fsync 的 `durable` 模式**。
- **数据集**：启动时预填 **10,000 条**（`Id` 1..10000 自增主键，`Name = "item-{i}"`，`Age` 18..80，`Category`，`CreatedAt`，`Payload` 约 200 B 文档），`Age` 与 `Name` 二级索引由 `[Index]` 自动建立。
- **访问日志**：压测默认关闭（`--no-accesslog`）；同时补测了开启访问日志的对照（见 §5）。
- **压测口径**：`hey` 与 `loadgen` 都在同一台机器回环（`127.0.0.1:18090`）跑，keep-alive 开启，每场景 **3 轮取中位数**（单轮 `20000` 请求，并发 `c=50` 除非特别说明）。**每个写场景起跑前都新建库并重新插入 10000 条种子**，避免上一轮写满影响下一轮。

## 1. NativeAOT 结果（主结果）

### 1.1 `hey` 固定 URL（同一 URL 反复请求）

| 场景 | req/s（中位数） | p50 (ms) | p95 (ms) | 说明 |
|---|---:|---:|---:|---|
| `GET /api/health`（不查库，纯 HTTP） | **91,937** | 0.40 | 1.40 | 协议栈 + 路由 + JSON 序列化基线 |
| `GET /api/items/77`（固定行点查） | **61,984** | 0.60 | 1.70 | 同一条数据常驻缓存 |
| `GET /api/items?limit=20`（取前 20 条） | **44,370** | 1.10 | 2.00 | 每页 20 条 JSON 序列化 |
| `GET /api/items?minAge=30&maxAge=45&limit=20`（范围） | **32,949** | 1.60 | 2.50 | 走 `$.Age` 索引 |
| `POST /api/items`（单条写） | **6,680** | 5.80 | 10.90 | 全部返回 `201`（status 计数已核对） |
| `PUT /api/items/77`（固定行更新） | **18,664** | 2.40 | 3.90 | 全部返回 `200` |

### 1.2 `loadgen`（每请求随机 Id / 真更新 / 真删除 / 混合）

`hey` 只能打固定 URL：用它测 `DELETE /api/items/77` 只有第 1 次是真删（`204`），其余全是 `404`，不能代表删除性能。因此写删除/更新与随机点查用 Go 写的 `loadgen`（每 worker 一条 keep-alive 连接）：

| 场景 | 并发 | req/s（中位数） | p50 (ms) | p95 (ms) | 状态码（全部核对） |
|---|---:|---:|---:|---:|---|
| `health`（对照） | 50 | **89,197** | 0.433 | 1.295 | `200:20000` |
| 随机点查（Id ∈ 1..10000） | 50 | **57,318** | 0.676 | 1.696 | `200:20000` |
| 随机点查 | 1 | **11,940** | 0.077 | 0.112 | `200:20000` |
| 随机点查 | 100 | **60,074** | 1.651 | 2.993 | `200:20000` |
| `POST /api/items/batch`（一次 10 条，共 20 万条文档） | 50 | **1,244** 批/s ≈ **12,440 文档/s** | 37.288 | 49.414 | `201:20000` |
| **随机真更新**（每次 PUT 随机存在的 Id） | 50 | **3,706** | 8.661 | 25.452 | `200:20000` |
| **真删除**（先 `bench/prepare` 预建再逐条删不同 Id） | 50 | **12,729** | 2.869 | 4.657 | **`204:20000`** |
| **80% 读 + 20% 写 混合** | 50 | **31,575**（合计） | 1.035 | 3.035 | `200:15946, 201:4054` |

## 2. JIT 对照结果

同样脚本在 JIT 下（`dotnet build -c Release` + `dotnet ...dll`，`csproj` 未写死 `PublishAot`）：

| 场景 | JIT req/s | AOT req/s | AOT / JIT |
|---|---:|---:|---:|
| `hey` `GET /api/health` | 84,139 | 91,937 | **1.09x** |
| `hey` `GET /api/items/77`（固定行） | 48,354 | 61,984 | **1.28x** |
| `hey` `GET /api/items?limit=20` | 34,581 | 44,370 | **1.28x** |
| `hey` 索引范围 | 34,915 | 32,949 | 0.94x |
| `hey` `POST` 单条写 | 7,273 | 6,680 | 0.92x |
| `hey` `PUT` 固定 Id 更新 | 13,729 | 18,664 | **1.36x** |
| `loadgen` 随机点查 c=50 | 45,166 | 57,318 | **1.27x** |
| `loadgen` 随机点查 c=100 | 63,554 | 60,074 | 0.95x |
| `loadgen` 随机真更新 c=50 | 3,261 | 3,706 | **1.14x** |
| `loadgen` 真删除 c=50 | 12,032 | 12,729 | **1.06x** |
| `loadgen` 80% 读 + 20% 写 | 19,140 | 31,575 | **1.65x** |

（JIT 原始表在 `benchmarks/results/rest/table_jit.md`。）

## 3. 写并发曲线与批量写吞吐

对随机更新（`PUT`）测了不同并发（AOT，`loadgen`，每档 10,000 请求）：

| 并发 c | 更新吞吐 (req/s) | p50 (ms) | p95 (ms) |
|---:|---:|---:|---:|
| 1 | **2,735** | 0.21 | 0.35 |
| 10 | **3,892** | 1.93 | 3.15 |
| 50 | **3,768** | 10.63 | 13.12 |

结论：
- **写吞吐在 `c=10` 左右就到顶（约 3.8k req/s）**：PicoDB 每个集合一把写锁（`LockService.EnterLock`），同一时刻只有一个线程能改这个集合；继续加并发只会把延迟推高（c=50 时 p50 从 1.9 ms 涨到 10.6 ms，p95 到 13–25 ms），总量不再增加。
- **为什么 `POST` 单条写只有 ~6.7k 而随机 `PUT` 只有 ~3.7k**：`PUT` 处理器里是**先 `FindById` 再 `Update`** 两次数据库往返（一次读事务 + 一次写事务），且随机 Id 落在不同数据页/索引页上；`POST` 只有 `Insert` 一次写事务。`hey` 的 `PUT` 固定 Id 比随机 `PUT` 快得多（18.6k vs 3.7k），主要就是固定行一直落在内存热页上。
- **批量写显著放大吞吐**：一次提交 10 条（`/api/items/batch`）为 **1,244 批/s ≈ 12,440 文档/s**；一次提交 500 条（50,000 条文档分 100 批插入）实测 **29,481 文档/s**（1.70 s 插完 50,000 条）。组提交摊薄了事务提交开销。

## 4. 与纯 HTTP 基线的差距（NanoHttp 本身不是瓶颈）

对照 `hey` 数字：
- 纯 HTTP 健康检查：`91.9k` req/s，p50 `0.40 ms`（与 NanoHttp.Server 官方 `docs/PERFORMANCE.md` 报的 90–101k req/s 一致，说明 NanoHttp 集成后性能正常）。
- 加上数据库点查后：`62.0k`（固定行）/ `57.3k`（随机 Id）req/s，约是 HTTP 基线的 **62%–67%**，p50 只多了 **0.2–0.3 ms**。也就是说在这个应用里，**读路径的剩余开销主要花在 BSON→POCO 物化、JSON 序列化和 HTTP 响应拼装，而不是引擎索引查找**。
- 对比 `benchmarks` 里的进程内微基准（10k 点查 AOT ~53k ops/s，100k 档 AOT ~53k）：HTTP 包装成 NativeAOT 的 REST 服务后随机点查反而跑到了 **57.3k req/s（c=50）/ 60.1k（c=100）**，没有「HTTP 层拖垮引擎」的问题。

## 5. 访问日志与可靠性补充

- **访问日志开关影响很小（本示例）**：AOT 下 `hey` 固定行点查，关访问日志 `61,984` req/s，开访问日志 `60,521` req/s（差 ~2%）。原因是本示例使用 `NullLogger` 不写文件；NanoHttp 官方压测里 44%–70% 的下降来自接了**同步写文件**的 NLog provider。
- **正确性验证**（`smoke.sh`，AOT 二进制实测 15/15 通过）：
  - 全部端点状态码与语义正确（含非法 Id `400`、缺 `name`/坏 JSON `400`、不存在 `404`、删除后 `404`、`?age=` 过滤后每条都等于该 age）；
  - 300 线程并发 POST 全部 `201`；
  - **写入后 `kill -9` 强杀再重开**：行数一致（批量 50,000 + 更新/删除混合后内存读到 `60,000`，强杀重开也是 `60,000`），抽样原种子记录均可读。说明在 `balanced` 级别下即使进程被强杀，已提交事务经 WAL 恢复也不丢（掉电未 fsync 的场景不在本报告断言范围内）。
- 压测脚本编写过程中发现并修掉的一个**脚本自身的坑**（记录防重踩）：PicoDB 的 WAL 文件名是 `<基名>-log<扩展名>`（例如 `picodb-rest-bench-log.db`），不是 `.db-log`。脚本最初只删 `.db-log`，残留的旧 WAL 在新库启动恢复时报 `Page type must be data page`。这不是库在干净文件上的缺陷（干净库连跑 30 次种子插入 + Count 0 失败；另做 20 轮「预填 2000 条后，一边并发 POST 一边对进程 `kill -9`，再重开」，20/20 全部恢复成功、行数 ≥ 已提交的 2000 条、0 失败），已在 `bench.sh` / `smoke.sh` 里按真实 WAL 文件名清理。

## 6. 复现方法

```bash
# 1. 正确性 smoke（AOT 原生二进制，会自动 publish）
./samples/PicoDB.RestServer/smoke.sh

# 2. 完整压测（JIT + AOT，3 轮，每轮 20000 请求，并发 50）
./samples/PicoDB.RestServer/bench.sh

# 自定义轮数 / 请求数 / 并发
./samples/PicoDB.RestServer/bench.sh 5 50000 100
```
