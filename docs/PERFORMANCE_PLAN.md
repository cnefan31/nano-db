# 性能测试计划（PERFORMANCE_PLAN）

## 1. 原则（对应设计第 10 节）

- **公平持久化对齐**：`balanced` 与 `durable` 分开测量、分开排序，绝不混排。
  - LiteDB / PicoDB `balanced`：默认 `CHECKPOINT=1000` 常规事务提交（WAL 写缓冲，非每次 commit fsync）。
  - LiteDB / PicoDB `durable`：每次操作独立事务提交 + `Checkpoint()` 强制刷盘（或开启 `CHECKPOINT=1` 并记录实际引擎刷盘行为；报告中必须写明所用机制）。
  - SQLite `balanced`：`PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;`；`durable`：`PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL;`（每次提交 fsync）。
- **区分运行模式**：JIT（`dotnet run -c Release` / JIT publish）与 AOT（`PublishAot=true` 原生可执行文件）严格分列；不得拿 AOT 成绩冒充同模式对比。若上游 LiteDB 在 AOT 下失败，引用 `docs/PROBE_REPORT.md` 实测失败证据并标记为“无法运行”。
- **区分映射方式**：`generated`（源生成器 POCO 映射）、`reflection`（上游 LiteDB `BsonMapper`）、`manual`（手写 C# 映射/SQLite 参数赋值）、`bson-only`（纯 `BsonDocument`）。
- **独立进程运行**：每个实现 × 模式 × 持久化级别 × 场景组合在独立进程中执行，避免 JIT 编译、GC 堆状态交叉污染。
- **固定种子与数据集**：随机种子固定为 `42`。标准实体 `User { Id, Name, Age, CreatedAt, Tags }`（地址嵌套子集按场景配置），主键 `Id`，索引 `Age` 和 `Name`。
- **指标**：吞吐 `ops/sec`、延迟 `p50/p95/p99`（ms）、`alloc/op`（字节，通过 `GC.GetAllocatedBytesForCurrentThread()` 采样）、DB 文件大小、进程 RSS/WorkingSet、AOT 产物体积与首次查询冷启动时间。
- **原始数据归档**：每次运行的命令行、环境信息、参数、耗时样本摘要和汇总 JSON 存入 `benchmarks/results/`，并汇总到 `docs/BENCHMARK_REPORT.md`。

## 2. 分层计划

1. **微基准**（`benchmarks/PicoDB.Benchmarks`）：
   - 生成映射 Write / Read 对比手写映射 Write / Read（报告 alloc/op 与吞吐比值，对照设计目标 alloc ≤ 1.2x、吞吐 ≥ 0.9x）。
   - AST 表达式预编译后 `ExecuteScalar` 稳态吞吐 vs 冷解析+执行；静态函数分派 `UPPER`/`LENGTH`/`COALESCE` 等。
   - 同一套代码支持 JIT 与 PublishAot 两种运行方式，避免用 JIT 冒充 AOT。
2. **端到端场景**（`benchmarks/PicoDB.Comparison`）：
   - 批量导入（batch=1000）、单条插入（balanced/durable）、主键点查（随机 Id）、索引范围查询 `Age > x LIMIT 50`、排序分页 `OrderBy(Name).Skip(n).Take(50)`、全扫描计数、Update/Upsert/Delete。
   - 实现集合：PicoDB JIT/AOT、PicoDB.BsonOnly JIT/AOT、LiteDB upstream JIT（AOT 记录探针失败原因）、LiteDB.BsonOnly JIT、SQLite JIT/AOT（含 manual POCO）。
   - 文档规模 10k（`run_matrix.py` + `docs/BENCHMARK_REPORT.md`）与 100k / 1M、1KB/8KB 文档、1 writer + N readers 并发（`run_scale.py` + `docs/SCALE_BENCHMARK_REPORT.md`）均已实测；迭代次数与样本量写在每份原始 JSON 的 `iterations` 字段。
3. **AOT 冷启动与体积**：
   - 记录空库打开到首次 `Find` 完成的冷启动时间，测量 `PublishAot` 发布目录单二进制大小。
4. **并发**（`PicoDB.CrashRecovery` 与并发测试）：
   - 1 writer + N readers（N=1/4/8）线程并发读写，校验无丢失更新与无异常死锁。
5. **回归门禁**：
   - `benchmarks/check_regression.py` + `.github/workflows/nightly-perf-gate.yml`：与 `benchmarks/results/baseline.json` 对比，吞吐下降 >10% 或 p95 上升 >15% 退出码非零阻断（如基线不适用需显式说明或归档新基线）。
