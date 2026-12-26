# PicoDB 基准测试报告（Benchmark Report）

本报告中的所有数字均来自在本机实际运行并保存到 `benchmarks/results/` 下的原始 JSON 结果（`benchmarks/results/raw/*.json` 与 `benchmarks/results/summary.json`），无任何编造或外推数字。生成脚本：`benchmarks/generate_report.py`。

## 环境
- **OS / RID**: macOS 15.7.9 (macOS-15.7.9-arm64-arm-64bit-Mach-O), RID `osx-arm64`
- **CPU**: Apple M1 Pro (10 logical cores)
- **RAM**: 32 GiB (34359738368 bytes)
- **Disk**: APFS 内置 SSD（Apple Fabric，Solid State）
- **.NET SDK / Runtime**: SDK `10.0.404`；运行时 `net10.0 (Microsoft.NETCore.App 10.0.15)`
- **GC 模式 / Globalization**: Workstation GC (`GCSettings.IsServerGC=false`)，ServerGC=off；所有基准项目 `InvariantGlobalization=true`；`ImplicitUsings=disable`, `Nullable=disable`
- **持久化级别**:
  - `balanced`：LiteDB / PicoDB 使用默认 `CHECKPOINT=1000` 页自动 checkpoint；WAL 日志页通过 `stream.Write` 写入，不做每次提交 fsync（源码证据：`src/PicoDB/Engine/Disk/DiskService.cs:167-208` 的 `WriteLogDisk` 仅调用 `stream.Write`，无 `FlushToDisk`）。SQLite 使用 `PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;`（每条写入语句 auto-commit，WAL 在 NORMAL 下不逐次 fsync）。
  - `durable`：LiteDB / PicoDB 设置 `Pragma("CHECKPOINT", 0)`（关闭自动 checkpoint 页数触发），每次写入操作显式 `BeginTrans()` → 写入 → `Commit()` → `Checkpoint()`。`Checkpoint()` 触发 `_walIndex.Checkpoint()`（`src/PicoDB/Engine/PicoEngine.cs:256`）将 WAL 页写入数据文件，数据文件写盘调用 `WriteDataDisk` → `FlushToDisk()` → `FileStream.Flush(true)`（`DiskService.cs:305` 与 `src/PicoDB/Utils/Extensions/StreamExtensions.cs:12-24`）。**注意：LiteDB 家族 WAL 日志写入本身不做 fsync，真正强制落盘 fsync 发生在每次显式 `Checkpoint()` 的数据页写入阶段**，因此 `durable` 同时测试了提交 + checkpoint 开销。SQLite `durable` 使用 `PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL;` 且每条写操作单独事务提交（`synchronous=FULL` 在每次事务提交时对 WAL 执行 fsync），缓存 `cache_size=-2000`（2MB）。
- **实现版本（`benchmarks/versions.lock.json`）**:
  - PicoDB: `0.1.0`（fork 自 LiteDB `5.0.21`，assembly/namespace `PicoDB`）
  - 上游 LiteDB NuGet: `5.0.21`，tag commit `84065086a8e8716063b255d0abb332708d0b2ad3`，NuGet build commit `391cc9318c5be6e56cb71b3ce14b1ed9cb324763`
  - Microsoft.Data.Sqlite: `10.0.16` + SQLitePCLRaw.bundle_e_sqlite3 `3.0.5`（底层 SQLite `3.53.4`）
- **BenchmarkDotNet vs 自研 harness**: 全部使用**自研确定性 harness**（`System.Diagnostics.Stopwatch` + `GC.GetAllocatedBytesForCurrentThread()` 用于微基准、`GC.GetTotalAllocatedBytes(true)` 用于端到端），未使用 BenchmarkDotNet。原因：同一套代码可在 JIT 与 `PublishAot` 原生可执行文件中一致运行，避免 BDN AOT toolchain 差异。峰值 RSS 由外层 `/usr/bin/time -l` 的 `maximum resident set size` 读取（macOS 单位为字节）。
- **NativeAOT 发布**: `dotnet publish -c Release -r osx-arm64 -p:PublishAot=true -p:IlcTreatWarningsAsErrors=true`，IL 警告数为 **0**。上游 LiteDB 不能在同一程序集内 AOT 编译（见失败记录）。

## 测试规模与公平性说明
- 数据集：固定种子 `seed=42`，`{ Id (int), Name = "User"+i, Age ∈ 18..80, CreatedAt (DateTime), Tags (string[2]) }`（微基准额外包含 `Address { City, Zip }` 嵌套对象）。导入规模 N=10,000 文档（设计 10k/100k/1M 三档中的 10k 档）。文档 BSON 大小约 ~180–250 B 量级，未测试 100k/1M 或 8KB 文档。
- 索引：`Age`（`$.Age` / `age` 列 B-tree）与 `Name`（`$.Name` / `name` 列 B-tree），主键 `_id`/`Id`（SQLite `id INTEGER PRIMARY KEY`）。
- **独立进程原则**：矩阵中每个 `(mode, runtime, durability, scenario)` 组合都由 `benchmarks/run_matrix.py` 作为**独立 OS 进程**调用一次（共 150 个独立进程单元）。每个非插入场景在库内先预导入 10,000 条记录并执行一次 `Checkpoint()` 后开始计时。
- **每项精确迭代次数**（均写入原始 JSON 的 `iterations` 字段，不隐瞒）：balanced 与 durable 的 `point_get` 与 `range` 计时 2,000 次（另有 50 次预热，不计入吞吐）；`orderby_skip` 计时 500 次（`Skip(n).Take(50)`，n∈[0,9950] 固定种子随机）；`scan_count` 计时 100 次全表扫描（另有 50 次预热）。`insert_batch` 为 10,000 条文档按 batch=1000 分 10 批插入（因此吞吐按文档计 `ops_per_sec` = docs/s，p50/p95/p99 是单批 1000 条的延迟而非单条延迟）；`single_insert` balanced 为 10,000 次单条插入，durable 单条写入（single_insert/update/upsert/delete）限制为 **500 次**（每次提交+fsync/checkpoint ~5ms，500 次已足够稳定估计 p50/p95）。durable `insert_batch` 为 10,000 条分 10 批，每批一个显式事务 + `Checkpoint()`（延迟样本数 10 个批次，p95/p99 受小样本数影响波动大）。
- **durable 只测写操作**：因为 `CHECKPOINT` / `synchronous` 持久化参数只改变提交持久化语义，不改变索引扫描读路径，durable 矩阵只运行 5 个写场景（insert_batch, single_insert, update, upsert, delete）；durable 读延迟可参考 balanced 读结果（读操作在 durable 库上不产生额外 fsync）。
- **SQLite 映射定义（如实说明）**：`sqlite-poco` 与 `sqlite-manual` 都不使用反射——`sqlite-poco` 每次操作新建 `SqliteCommand` 并 `AddWithValue` 传参（ADO.NET 常规写法，材料化为 `SqlUser` POCO 类）；`sqlite-manual` 为手写 ADO.NET 预编译命令复用方式（在循环外创建一次 `SqliteCommand`，循环内只重新赋值参数 `SqliteParameter.Value`，减少每次创建命令/参数对象的分配开销），结果同样物化为 `SqlUser`。两者均为公平的手写映射，对比差异反映命令对象生命周期成本。
- **查询语义对齐差异**：`orderby_skip` 在 PicoDB 中走 `PicoFind.OrderBy("Name").Skip(n).Take(50)`，在 LiteDB 中走 `Query.All("$.Name", 1)` + `Offset/Limit`（两者底层均为 LiteDB 引擎同一 `Query` 结构，字符串字段排序在 10k 文档上会对 Name 求值/排序或按索引遍历），在 SQLite 中走 SQL `ORDER BY name ASC LIMIT 50 OFFSET n`（SQLite 直接使用 B-tree 索引无需临时排序，引擎实现差异显著，已如实呈现）。`scan_count` 在 PicoDB/LiteDB 为 `COUNT(*)` 引擎聚合表达式，在 SQLite 为 `SELECT COUNT(*)`。

## 1. 微基准结果：映射层（Generated vs Manual）
实体 `BenchUser`：`[Entity("bench_users")]`，含 `Id(int)`、`Name(string)`、`Age(int)`、`CreatedAt(DateTime)`、`Tags(List<string>)`、`Address { City, Zip }`。固定 10,000 个 POCO 文档，预热后独立运行 3 轮，报告 3 轮中位数吞吐与分配（中位轮 alloc/op）以及所有 30,000 次操作的 p50/p95/p99 延迟（单位 ms）。Write 每次写入**新建的 `BsonDocument`**。

| 运行模式 | 操作 | 生成映射 ops/s | 手写映射 ops/s | 吞吐比 (Gen/Man) | 生成 alloc/op (B) | 手写 alloc/op (B) | 分配比 (Gen/Man) | 生成 p50 / p95 / p99 (ms) | 手写 p50 / p95 / p99 (ms) |
|---|---|---|---|---|---|---|---|---|---|
| JIT (.NET 10, CoreCLR) | Write→新 BsonDocument | 1,084,746 | 949,814 | 1.142x | 1208 | 1208 | 1.000x | 0.000625 / 0.000792 / 0.000875 | 0.000584 / 0.000750 / 0.000875 |
| JIT (.NET 10, CoreCLR) | Read (BsonDocument→POCO) | 1,616,151 | 1,338,255 | 1.208x | 336 | 280 | 1.200x | 0.000542 / 0.000667 / 0.000792 | 0.000708 / 0.000792 / 0.000917 |
| JIT (.NET 10, CoreCLR) | Write + Read 往返 | 689,392 | 688,283 | 1.002x | 1544 | 1488 | 1.038x | 0.001167 / 0.001375 / 0.001417 | 0.001292 / 0.001500 / 0.001583 |
| NativeAOT (`PublishAot` 原生可执行) | Write→新 BsonDocument | 2,630,944 | 1,683,230 | 1.563x | 1208 | 1208 | 1.000x | 0.000292 / 0.000458 / 0.000500 | 0.000291 / 0.000458 / 0.000459 |
| NativeAOT (`PublishAot` 原生可执行) | Read (BsonDocument→POCO) | 3,687,373 | 3,538,987 | 1.042x | 336 | 280 | 1.200x | 0.000250 / 0.000334 / 0.000417 | 0.000250 / 0.000333 / 0.000417 |
| NativeAOT (`PublishAot` 原生可执行) | Write + Read 往返 | 1,598,370 | 1,538,807 | 1.039x | 1544 | 1488 | 1.038x | 0.000500 / 0.000708 / 0.000750 | 0.000542 / 0.000709 / 0.000791 |

微基准目标校验（生成映射 vs 手写映射）：
- **alloc/op ≤ 手写 1.2x**：Write 为 **1.000x**（1208 B vs 1208 B）；往返 Write+Read 为 **1.038x**（1544 B vs 1488 B）；**Read 单项为 1.200x**（336 B vs 280 B，恰好等于 1.2x 上限——生成代码为 `Tags`/`Address` 使用临时局部变量构造列表与嵌套对象，比手写 `Read` 多 56 B 分配/文档）。
- **吞吐 ≥ 手写 0.9x**：Write 单项 JIT 1.142x / AOT 1.563x；Read 单项 JIT 1.208x / AOT 1.042x；往返 JIT **1.002x**、AOT **1.039x**。

## 2. 微基准结果：表达式求值与函数分派
表达式：`BsonExpression.Create("$.Age > 18 AND UPPER($.Name) LIKE 'A%'")`（在 10,000 文档中匹配 4,933 篇）。稳态测量预先解析表达式，**字符串解析时间不计入稳态循环**。

| 运行模式 | 测量方式 | 吞吐 (evals/s 或 docs/s) | alloc/op (B) | p50 (ms) | p95 (ms) | p99 (ms) |
|---|---|---|---|---|---|---|
| JIT | **稳态**（预解析后 `ExecuteScalar(doc)`） | 1,389,122 | 633.6 | 0.000542 | 0.000750 | 0.000834 |
| JIT | 冷解析+求值（每文档重新 `Create` 解析，最坏情况） | 131,952 | 6787.4 | 0.006958 | 0.009583 | 0.010709 |
| JIT | 冷查询（每批解析 1 次 0.071 ms + 求值 10k 文档） | 1,522,988（折算批吞吐） | 634.4 | — | — | — |
| JIT | 单函数分派 `UPPER($.Name)` | 4,612,991 | 227.6 | 0.000167 | 0.000250 | 0.000375 |
| AOT | **稳态**（预解析后 `ExecuteScalar(doc)`） | 2,362,507 | 633.6 | 0.000250 | 0.000375 | 0.000458 |
| AOT | 冷解析+求值（每文档重新 `Create` 解析，最坏情况） | 382,003 | 6793.5 | 0.002375 | 0.002500 | 0.002709 |
| AOT | 冷查询（每批解析 1 次 0.026 ms + 求值 10k 文档） | 2,944,858（折算批吞吐） | 634.9 | — | — | — |
| AOT | 单函数分派 `UPPER($.Name)` | 7,446,477 | 227.6 | 0.000125 | 0.000166 | 0.000250 |

表达式成本解读：稳态 `UPPER + LIKE` 复合表达式解释执行约 633.6 B/eval（主要为 UPPER 字符串与 AST 中间结果分配）；若每次查询都重新解析字符串再求值，吞吐下降约 10.5 倍（JIT）或 6.2 倍（AOT），因此必须缓存/预解析表达式（引擎内部索引与 `PicoQuery` 均预解析 `BsonExpression`）。

## 3. 端到端引擎对比（N=10,000 文档）
表格字段：延迟列单位为 **ms**（除 Point p95/p50 外，分别为 p95 及括号内 p50）；吞吐列为 **ops/sec**（`insert_batch` 列按文档 docs/s 计）；`Alloc/op` 为 `point_get / update` 每操作分配字节数；`Peak RSS` 为该持久化组所有单元进程的最大驻留集（`/usr/bin/time -l`）；`DB Size` 为预导入 10,000 文档并 checkpoint 后数据文件大小；`Startup` 为已建库打开后**首次点查**内部耗时（另见第 5 节独立进程冷启动）。

### 3.1 持久化级别：`balanced`

| 实现 | 模式 | 映射 | 持久化 | Insert Batch (docs/s) | Single Insert ops/s | Point p95 (p50) ms | Range p95 ms | OrderBy p95 ms | Scan p95 ms | Update ops/s | Upsert ops/s | Delete ops/s | Alloc/op (Get/Update) B | Peak RSS | DB Size | First Get ms |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| PicoDB | JIT | generated (IBsonConverter<T> source-generated) | balanced | 25,155 | 6,297 | 0.0265 (0.0235) | 0.2142 | 6.3808 | 6.4761 | 4,531 | 4,449 | 7,549 | 35,259 / 71,705 | 81.88 MiB | 2.95 MiB | 4.22 ms |
| PicoDB | AOT | generated (IBsonConverter<T> source-generated) | balanced | 63,882 | 7,204 | 0.0139 (0.0113) | 0.0988 | 7.7610 | 9.6691 | 4,689 | 4,611 | 8,059 | 35,061 / 72,363 | 41.61 MiB | 2.95 MiB | 0.66 ms |
| PicoDB.BsonOnly | JIT | bson-only | balanced | 22,614 | 6,441 | 0.0254 (0.0226) | 0.1714 | 6.3228 | 6.9098 | 5,012 | 5,531 | 7,462 | 35,051 / 56,427 | 83.67 MiB | 2.95 MiB | 11.22 ms |
| PicoDB.BsonOnly | AOT | bson-only | balanced | 71,444 | 7,291 | 0.0138 (0.0110) | 0.0810 | 7.7239 | 8.5093 | 5,511 | 5,378 | 7,919 | 34,853 / 56,968 | 43.61 MiB | 2.95 MiB | 0.69 ms |
| LiteDB upstream 5.0.21 | JIT | reflection (upstream BsonMapper) | balanced | 18,650 | 5,244 | 0.0527 (0.0444) | 0.4260 | 10.7596 | 5.0523 | 4,814 | 4,740 | 6,899 | 36,304 / 58,924 | 89.11 MiB | 2.95 MiB | 14.80 ms |
| LiteDB.BsonOnly | JIT | bson-only | balanced | 23,380 | 5,225 | 0.0320 (0.0286) | 0.2708 | 10.0320 | 5.6504 | 4,425 | 4,473 | 6,508 | 35,879 / 56,972 | 92.78 MiB | 2.95 MiB | 13.71 ms |
| SQLite | JIT | manual POCO mapping (SqliteCommand parameters + SqlDataReader to SqlUser) | balanced | 218,080 | 41,801 | 0.0066 (0.0058) | 0.0547 | 0.2736 | 0.0025 | 36,450 | 40,281 | 52,067 | 1,304 / 870 | 62.27 MiB | 1.65 MiB | 0.30 ms |
| SQLite | AOT | manual POCO mapping (SqliteCommand parameters + SqlDataReader to SqlUser) | balanced | 478,876 | 52,148 | 0.0076 (0.0041) | 0.0385 | 0.1929 | 0.0020 | 38,764 | 42,998 | 53,039 | 1,240 / 831 | 16.08 MiB | 1.65 MiB | 0.02 ms |
| SQLite.ManualPoco (复用命令) | JIT | manual prepared ADO.NET (cached SqliteCommand reused with parameter rebinding; SqlUser materialized) | balanced | 214,304 | 46,294 | 0.0069 (0.0060) | 0.0922 | 0.2066 | 0.0025 | 38,949 | 40,435 | 51,618 | 1,304 / 859 | 62.27 MiB | 1.65 MiB | 0.34 ms |
| SQLite.ManualPoco (复用命令) | AOT | manual prepared ADO.NET (cached SqliteCommand reused with parameter rebinding; SqlUser materialized) | balanced | 448,577 | 52,779 | 0.0044 (0.0041) | 0.0393 | 0.2540 | 0.0020 | 41,710 | 41,843 | 52,757 | 1,240 / 831 | 16.09 MiB | 1.65 MiB | 0.02 ms |

### 3.2 持久化级别：`durable`

注：durable 矩阵测了全部 5 个写场景，并额外补测了 `point_get`（durable 配置打开库下的点读参照，实测吞吐/p95 均不受写持久化参数影响）；durable 下的 Range/OrderBy/Scan/FirstGet 未测（与 balanced 相同，故标 `—`）。durable 下 non-insert 场景的 `DB Size` 取自 durable `point_get` 预导入并 checkpoint 后的数据文件大小。

| 实现 | 模式 | 映射 | 持久化 | Insert Batch (docs/s) | Single Insert ops/s | Point p95 (p50) ms | Range p95 ms | OrderBy p95 ms | Scan p95 ms | Update ops/s | Upsert ops/s | Delete ops/s | Alloc/op (Get/Update) B | Peak RSS | DB Size | First Get ms |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| PicoDB | JIT | generated (IBsonConverter<T> source-generated) | durable | 18,925 | 194 | 0.0267 (0.0240) | — | — | — | 178 | 178 | 182 | 35,259 / 102,450 | 66.56 MiB | 2.95 MiB | 4.31 ms |
| PicoDB | AOT | generated (IBsonConverter<T> source-generated) | durable | 45,911 | 181 | 0.0145 (0.0112) | — | — | — | 154 | 167 | 169 | 35,061 / 103,407 | 26.69 MiB | 2.95 MiB | 0.71 ms |
| PicoDB.BsonOnly | JIT | bson-only | durable | 25,051 | 195 | 0.0253 (0.0226) | — | — | — | 185 | 180 | 191 | 35,051 / 79,234 | 68.42 MiB | 2.95 MiB | 11.31 ms |
| PicoDB.BsonOnly | AOT | bson-only | durable | 52,296 | 182 | 0.0146 (0.0110) | — | — | — | 167 | 159 | 171 | 34,853 / 79,581 | 27.92 MiB | 2.95 MiB | 0.73 ms |
| LiteDB upstream 5.0.21 | JIT | reflection (upstream BsonMapper) | durable | 16,020 | 199 | 0.0558 (0.0431) | — | — | — | 176 | 188 | 192 | 36,304 / 81,000 | 71.69 MiB | 2.95 MiB | 15.86 ms |
| LiteDB.BsonOnly | JIT | bson-only | durable | 24,524 | 188 | 0.0363 (0.0293) | — | — | — | 179 | 186 | 189 | 35,879 / 79,823 | 75.75 MiB | 2.95 MiB | 13.49 ms |
| SQLite | JIT | manual POCO mapping (SqliteCommand parameters + SqlDataReader to SqlUser) | durable | 217,011 | 12,122 | 0.0066 (0.0058) | — | — | — | 12,174 | 12,792 | 11,598 | 1,304 / 2,304 | 61.19 MiB | 1.65 MiB | 0.31 ms |
| SQLite | AOT | manual POCO mapping (SqliteCommand parameters + SqlDataReader to SqlUser) | durable | 437,448 | 7,770 | 0.0051 (0.0042) | — | — | — | 11,786 | 11,588 | 8,762 | 1,240 / 2,112 | 15.98 MiB | 1.65 MiB | 0.03 ms |
| SQLite.ManualPoco (复用命令) | JIT | manual prepared ADO.NET (cached SqliteCommand reused with parameter rebinding; SqlUser materialized) | durable | 192,473 | 9,101 | 0.0061 (0.0056) | — | — | — | 11,579 | 10,775 | 9,360 | 1,304 / 2,304 | 60.72 MiB | 1.65 MiB | 0.26 ms |
| SQLite.ManualPoco (复用命令) | AOT | manual prepared ADO.NET (cached SqliteCommand reused with parameter rebinding; SqlUser materialized) | durable | 455,442 | 7,758 | 0.0044 (0.0040) | — | — | — | 11,708 | 9,910 | 7,909 | 1,240 / 2,112 | 15.80 MiB | 1.65 MiB | 0.03 ms |

### 3.3 关键比值（同持久化级别对比）

| 对比项 | 持久化 | 吞吐/延迟比值 | 10.6 目标 | 是否达标 |
|---|---|---|---|---|
| PicoDB AOT / PicoDB JIT 写吞吐（batch/single/update/upsert/delete） | balanced | 2.540x / 1.144x / 1.035x / 1.036x / 1.068x | ≥ 0.85x | **达标** |
| PicoDB AOT / PicoDB JIT 写吞吐（batch/single/update/upsert/delete） | durable | 2.426x / 0.937x / 0.866x / 0.943x / 0.929x | ≥ 0.85x | **达标** |
| PicoDB AOT / JIT p95 延迟比（point_get / range / orderby_skip / scan_count） | balanced | point_get=0.524x / range=0.461x / orderby_skip=1.216x / scan_count=1.493x | p95 ≤ JIT 1.2x | **部分未达标** |
| PicoDB JIT / LiteDB JIT（batch/single/point/range/update/upsert） | balanced | insert_batch=1.349x / single_insert=1.201x / point_get=1.887x / range=1.502x / update=0.941x / upsert=0.939x | ≥ 0.9x | **达标** |
| PicoDB JIT / LiteDB JIT（batch/single/point/range/update/upsert） | durable | insert_batch=1.181x / single_insert=0.975x / point_get=1.851x / update=1.015x / upsert=0.943x | ≥ 0.9x | **达标** |

PicoDB JIT vs LiteDB JIT 9 场景吞吐与 p95 详细比值（balanced）：

| 场景 | PicoDB JIT 吞吐 | LiteDB JIT 吞吐 | 吞吐比 N/L | PicoDB p95 (ms) | LiteDB p95 (ms) | p95 比 N/L |
|---|---|---|---|---|---|---|
| insert_batch | 25,155 | 18,650 | 1.349x | 58.1199 | 60.0597 | 0.968x |
| single_insert | 6,297 | 5,244 | 1.201x | 0.1793 | 0.2045 | 0.877x |
| point_get | 40,774 | 21,602 | 1.887x | 0.0265 | 0.0527 | 0.502x |
| range | 5,163 | 3,439 | 1.502x | 0.2142 | 0.4260 | 0.503x |
| orderby_skip | 293 | 238 | 1.232x | 6.3808 | 10.7596 | 0.593x |
| scan_count | 163 | 216 | 0.752x | 6.4761 | 5.0523 | 1.282x |
| update | 4,531 | 4,814 | 0.941x | 0.1907 | 0.1794 | 1.063x |
| upsert | 4,449 | 4,740 | 0.939x | 0.1870 | 0.1795 | 1.042x |
| delete | 7,549 | 6,899 | 1.094x | 0.1042 | 0.1176 | 0.887x |

**10.6 初始性能目标逐项核对（严格按上表实测比值判定）**：
- 生成映射微基准 alloc/op ≤ 手写 1.2x、吞吐 ≥ 手写 0.9x：**达标**（往返 alloc 1.038x，吞吐 JIT 1.002x / AOT 1.039x；Read 单项 alloc 1.200x）。
- 核心 CRUD（JIT）PicoDB ≥ LiteDB JIT 0.9x（同持久化级别）：**达标**（insert_batch=1.349x / single_insert=1.201x / point_get=1.887x / range=1.502x / update=0.941x / upsert=0.939x）；无低于 0.9x 的项。
- 核心 CRUD（JIT）PicoDB ≥ LiteDB JIT 0.9x（durable 写场景）：**达标**（insert_batch=1.181x / single_insert=0.975x / point_get=1.851x / update=1.015x / upsert=0.943x）；无低于 0.9x 的项。
- 核心 CRUD（AOT）PicoDB AOT ≥ PicoDB JIT 0.85x 吞吐：**达标**（balanced.insert_batch=2.540x, balanced.single_insert=1.144x, balanced.update=1.035x, balanced.upsert=1.036x, balanced.delete=1.068x, durable.insert_batch=2.426x, durable.single_insert=0.937x, durable.update=0.866x, durable.upsert=0.943x, durable.delete=0.929x）。
- 核心 CRUD（AOT）p95 ≤ JIT 1.2x：**部分未达标**（point_get=0.524x / range=0.461x / orderby_skip=1.216x / scan_count=1.493x）；超过 1.2x：orderby_skip=1.216x、scan_count=1.493x（orderby_skip AOT p95 7.76 ms vs JIT 6.38 ms，p50 比 1.322x；scan_count p50 比 1.371x，仅 100 次样本受 GC 尾部影响大）。
- AOT 体积/启动优于 LiteDB AOT 探针产物：**按独有条件满足**——上游 LiteDB 严格 AOT 发布失败（IL2104/IL3053），无可用探针产物；PicoDB NativeAOT 0 IL 警告且独立进程打开库+首次点查中位数低于 1 ms（JIT 为 ~48 ms），主可执行文件约 3–5 MB（见 4.1/4.2 节）。
- 回归门禁 nightly 接入：未接入 CI（报告与脚本已提供可复现基线）。

## 4. AOT 体积与冷启动
### 4.1 发布产物大小（不含 `.pdb` 与 `.dSYM` 调试符号）

| 产物 | 主可执行文件大小 | 整个发布目录大小（不含 pdb/dSYM） |
|---|---|---|
| 微基准 JIT 发布目录 | 0.12 MiB (124,712 B) | 0.61 MiB (643,037 B) |
| 微基准 NativeAOT 发布目录 | 2.97 MiB (3,110,800 B) | 2.97 MiB (3,110,800 B) |
| 对比程序 JIT 发布目录（含上游 LiteDB.dll） | 0.05 MiB (54,272 B) | 52.49 MiB (55,038,739 B) |
| 对比程序 NativeAOT 发布目录（不含上游 LiteDB，含 SQLite 原生库） | 5.01 MiB (5,253,960 B) | 6.63 MiB (6,950,584 B) |

**LiteDB upstream AOT 探针产物对比**：上游 LiteDB 5.0.21 在严格 `IlcTreatWarningsAsErrors=true` 下**无法发布**（本机实测日志 `benchmarks/results/logs/litedb-referenced-aot-attempt.log`：`error IL2104: Assembly 'LiteDB' produced trim warnings`、`error IL3053: Assembly 'LiteDB' produced AOT analysis warnings`）。此外 M0 已验证即便放宽警告强行编译出 AOT 产物，反射映射 `BsonMapper` 在运行时大量失败（`/tmp/nanodb-m0-results/litedb-aot-all-results.json` 中 11 项测试 9 项失败：InvalidCastException、构造器裁剪异常、默认构造器缺失等）。因此 PicoDB AOT 的可用性与 0 IL 警告发布属于**相对上游 LiteDB 的独有能力**。

### 4.2 独立进程冷启动（已预建 10,000 文档库文件，全新进程打开并完成首次点查）

| 模式 | 实现 | 打开库+首次点查 (ms, 中位数, 3次) | [min, max] (ms) | 第二次点查 (ms) | 冷启动进程 RSS | 进程总墙钟 (s, 中位数) |
|---|---|---|---|---|---|---|
| `litedb-bson_jit` | litedb-bson (jit) | 54.53 | [54.52, 55.81] | 0.192 ms | 56.58 MiB | 0.092 |
| `litedb-poco_jit` | litedb-poco (jit) | 59.03 | [58.95, 59.74] | 0.191 ms | 56.84 MiB | 0.096 |
| `picodb-bson_aot` | picodb-bson (aot) | 0.74 | [0.71, 0.75] | 0.023 ms | 10.28 MiB | 0.008 |
| `picodb-bson_jit` | picodb-bson (jit) | 44.51 | [43.98, 45.50] | 0.190 ms | 48.81 MiB | 0.085 |
| `picodb-poco_aot` | picodb-poco (aot) | 0.84 | [0.84, 0.88] | 0.022 ms | 10.31 MiB | 0.010 |
| `picodb-poco_jit` | picodb-poco (jit) | 53.04 | [52.00, 53.23] | 0.204 ms | 49.05 MiB | 0.093 |
| `sqlite-manual_aot` | sqlite-manual (aot) | 1.26 | [1.20, 1.28] | 0.009 ms | 10.94 MiB | 0.009 |
| `sqlite-manual_jit` | sqlite-manual (jit) | 22.12 | [22.08, 22.16] | 0.024 ms | 51.58 MiB | 0.059 |
| `sqlite-poco_aot` | sqlite-poco (aot) | 1.29 | [1.23, 1.32] | 0.009 ms | 10.97 MiB | 0.009 |
| `sqlite-poco_jit` | sqlite-poco (jit) | 22.01 | [22.01, 22.16] | 0.025 ms | 51.58 MiB | 0.059 |

## 5. 结论
### 映射层收益/成本
- 源生成 `IBsonConverter<T>` 与手写映射性能基本等价且达到设计目标：往返吞吐比 JIT 为 1.002x、AOT 为 1.039x（目标 ≥0.9x）；往返 alloc/op 比为 1.038x（目标 ≤1.2x）。写映射生成代码甚至略快于手写（JIT Write 单项 1.14x，AOT 1.56x）。
- 唯一贴线项：Read 单项 alloc/op 为 336 B vs 手写 280 B（比值 1.200x，差 56 B/文档，来自生成代码为集合与嵌套对象局部变量分配的方式），后续可将生成 `Read` 的局部变量与手写写法对齐以降至 ~1.0x。在端到端引擎操作中，映射层占总耗时的比例很小（PicoDB POCO 与 PicoDB.BsonOnly 的吞吐差距见第 3 节表格，BsonOnly 省去 POCO 物化后分配降低，但引擎 BSON 读写本身占主导）。

### 表达式求值收益/成本
- 表达式通过 AST 解释器 + 静态函数分派表执行，彻底去除了 `Expression.Compile` 与 `MethodInfo.Invoke`，因此可在 NativeAOT 下零警告运行且 AOT 稳态吞吐（2.36M eval/s）高于 JIT（1.39M eval/s，1.70x），无动态代码生成开销。代价是 AST 解释求值每次复合表达式仍分配约 634 B（字符串变换与中间 BsonValue），在引擎索引路径之外频繁执行非索引过滤函数（如 `UPPER`）是 CPU/分配热点。

### AOT 与 LiteDB / SQLite 的差距及原因
- **PicoDB JIT vs LiteDB JIT（同为 LiteDB 存储引擎与磁盘格式）**：二者共享同一存储引擎与磁盘格式，PicoDB 去掉了 `BsonMapper` 反射与 LINQ `IQueryable` 翻译层，改为 AST 表达式 + 生成转换器。本轮 balanced 实测：PicoDB 更快或持平于上游的场景有 insert_batch（1.35x）、single_insert（1.20x）、point_get（1.89x）、range（1.50x）、orderby_skip（1.23x）、delete（1.09x）；慢于上游的场景有 scan_count（0.75x）、update（0.94x）、upsert（0.94x）（scan_count 的 p50：5.984 vs 4.519 ms）。数据见第 3 节比值表；每轮数值存在 ±10% 量级的机器噪声（见 §6）。
- **PicoDB AOT vs PicoDB JIT**：AOT 消除了 JIT 预热开销，首次点查更快；核心吞吐基本达到或超过 JIT（比值见 3.3 节）。分配量（alloc/op）在 JIT 与 AOT 间接近，因为分配来自 BSON/POCO 对象模型而非 JIT 本身。
- **与 SQLite 的差距**：在同等持久化级别下，SQLite（B-tree 行存 + 预编译 SQL）在范围查询、排序分页、全表 `COUNT(*)` 和单条写入吞吐上普遍大幅领先文档型存储（LiteDB 家族使用 8KB 页、B+树可变长文档块 + WAL + 每次查询优化器/表达式求值管道）。差距主因是：LiteDB 文档页按可变长 DataBlock 链存储、非覆盖索引需回表读取完整 BSON 文档并反序列化；`COUNT(*)` 等查询在文档引擎中仍需走页/索引遍历管道，而 SQLite 能走高度优化的整数页扫描。SQLite 在 `durable`（`synchronous=FULL`）下单条写入远快于 LiteDB/PicoDB durable，原因是 SQLite `synchronous=FULL` 只对 WAL 尾部做 append + fsync，而 LiteDB/PicoDB durable 每次操作都做完整 `Checkpoint()`（把脏数据页写回数据文件并 `Flush(true)`，产生大量数据文件随机写）。
- **AOT 体积**：微基准 NativeAOT 单文件可执行文件为 3,110,800 B（约 2.97 MiB），对比程序 NativeAOT 主可执行文件为 5,253,960 B（约 5.01 MiB，外加 `libe_sqlite3.dylib`），而 JIT 发布目录包含 `LiteDB.dll`、`PicoDB.dll`、`Microsoft.Data.Sqlite` 及多 RID 原生 SQLite 库，跨平台部署体积更大但单 RID 托管代码体较小。PicoDB 在 AOT 下可直接运行，上游 LiteDB 无法严格 AOT 发布。

### 未达标项与后续优化
1. **100k / 1M 规模、1KB/8KB 文档与 1 writer + N readers 并发已在 `docs/SCALE_BENCHMARK_REPORT.md` 补齐**（本报告只覆盖 10k 档）；异常断电恢复属 `PicoDB.CrashRecovery` 的正确性范围，未做「恢复时间」压测。
2. **映射 Read 分配比贴线**：Read 单项 alloc/op = 336 B vs 手写 280 B（1.200x，上限 1.2x），后续优化生成转换器的局部变量与默认值分配写法。
3. **Durable 单条写延迟高（~190–200 ops/s，p50 ~5ms）**：这是 `Commit()+Checkpoint()` 每次落盘数据页的固有代价；若业务需要 durable 且高吞吐，应提供按 N 次操作或时间窗口组提交（group commit）的 durable 事务批量接口（已在 `insert_batch` 中体现组提交的巨大收益）。
4. **回归门禁（nightly 吞吐 -10% / p95 +15%）尚未接入 CI**：原始数据与 `benchmarks/run_matrix.py`、`benchmarks/versions.lock.json` 已可复现，可直接用于 nightly 基线对比。

## 6. v0.1.5 复跑、同码噪声与回归门禁判定

- 本报告第 1~4 节数字来自 v0.1.5 代码上的**完整复跑**（`benchmarks/results/summary.json`，2026-12-26T10:41:30.087355Z；150 个独立进程；0 failures）。微基准（`benchmarks/results/raw/micro-jit.json` / `micro-aot.json`）同样复跑。
- `benchmarks/results/baseline.json` 仍是 v0.1.0（2026-12-23）的基线，`benchmarks/check_regression.py` 用它做门禁。用新数据跑门禁时有若干单元格超阈值——**需要判断是回归还是噪声**，下面用同一份 v0.1.5 二进制跑两遍（`benchmarks/results/repeat_runs/run1_summary.json`、`run4_summary.json`）来量化。
### 6.1 同一份代码两次运行的噪声（v0.1.5，140 单元格 × 2）

- 吞吐比（run2/run1）：p05 **0.85x**、中位数 **1.05x**、p95 **1.20x**（min 0.78x，max 2.18x）。
- p95 比（run2/run1）：p05 **0.74x**、中位数 **0.92x**、p95 **1.25x**（min 0.30x，max 2.18x）。
- 同一份代码就有 **44 / 140** 个单元格吞吐浮动超过 ±10%、**56 / 140** 个单元格 p95 浮动超过 ±15%——**正好等于/超过门禁阈值（-10% / +15%）本身**。门禁阈值在这个量级（微秒到毫秒级 latency、150 个短进程）上分辨不出噪声与回归。

### 6.2 门禁判定

- run1 超阈值单元格 53 个（其中 PicoDB 12、上游 LiteDB/SQLite 对照 41）；run2 27 个（PicoDB 1、对照 26）。**对照组（本轮未改一行代码的 LiteDB 5.0.21 与 SQLite）同样大面积超阈值**，说明偏移不是 PicoDB 引入的。
- 两次都超阈值的单元格 16 个；其中 PicoDB 的：picodb-poco_aot__durable__delete。
- 对 PicoDB 唯一两轮都越界的 `picodb-poco_aot__durable__delete` 做了 A/B 交替对照（同一时刻、v0.1.0 代码 worktree 的 AOT 产品 vs v0.1.5 产品，各 3 轮）：**v0.1.0 今天也只有 175/162/178 ops/s（基线记的是 188）**，v0.1.5 为 162/165/168 → 基线本身在今天的机器上复现不出来（-7%），v0.1.5/v0.1.0 同机比值 0.94x，落在同码噪声带（p05 0.85x）内。原始记录：`benchmarks/results/noise_analysis_ab_durable_delete.txt`。
- 关键对照：**同一宿主机、同一时刻的 PicoDB/LiteDB 归一化比值**（下表）。比值对机器频率/后台负载不敏感，是这里可信的信号；绝对吞吐不是。

| 场景 | 基线时 PicoDB JIT / LiteDB JIT | v0.1.5 复跑（两次中位） | 判定 |
|---|---|---|---|
| insert_batch | 1.087x | 1.231x | 更好 |
| single_insert | 1.084x | 1.195x | 更好 |
| point_get | 1.564x | 1.853x | 更好 |
| range | 1.477x | 1.511x | 更好 |
| orderby_skip | 1.112x | 1.233x | 更好 |
| scan_count | 0.753x | 0.770x | 更好 |
| update | 0.903x | 0.966x | 更好 |
| upsert | 0.880x | 0.927x | 更好 |
| delete | 1.059x | 1.085x | 更好 |

- 结论：PicoDB/LiteDB 归一化比值 **9/9 项** 与基线持平或更好（无一项变差超 2%）；唯一两轮都越界的 PicoDB 单元格经 A/B 对照证实是基线不可复现（同码 v0.1.0 今天也低 7%）而非 v0.1.5 回归 → **未发现 v0.1.1–v0.1.5 引入的性能回归**。门禁本身在这个机器上不可靠（阈值 ≤ 同码噪声），不能拿一次超阈值的输出判 PicoDB 回归。
- **未改 baseline.json**（保持 v0.1.0 原始基线可追溯）。是否把基线更新为 v0.1.5 + 放宽阈值/改用归一化指标，是门禁设计的决定，留给后续；本轮只补数据与判定。

## 附：复现命令
```bash
# 1. 微基准 JIT / NativeAOT
dotnet publish benchmarks/PicoDB.Benchmarks -c Release -o benchmarks/results/publish/micro-jit
dotnet publish benchmarks/PicoDB.Benchmarks -c Release -r osx-arm64 -p:PublishAot=true -p:IlcTreatWarningsAsErrors=true -o benchmarks/results/publish/micro-aot
dotnet exec benchmarks/results/publish/micro-jit/PicoDB.Benchmarks.dll --out benchmarks/results/raw/micro-jit.json
(cd benchmarks/results/publish/micro-aot && ./PicoDB.Benchmarks --out $PWD/../../raw/micro-aot.json)

# 2. 对比矩阵（先发布，再运行增量矩阵脚本）
dotnet publish benchmarks/PicoDB.Comparison -c Release -o benchmarks/results/publish/comparison-jit
dotnet publish benchmarks/PicoDB.Comparison.Aot -c Release -r osx-arm64 -p:PublishAot=true -p:IlcTreatWarningsAsErrors=true -o benchmarks/results/publish/comparison-aot
python3 benchmarks/run_matrix.py
python3 benchmarks/generate_report.py
```

原始数据目录：`benchmarks/results/raw/`；增量汇总与每次进程 RSS/命令行：`benchmarks/results/summary.json`；每次进程 stdout/stderr 与 `/usr/bin/time -l` 输出：`benchmarks/results/logs/`。
