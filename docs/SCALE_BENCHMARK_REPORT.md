# PicoDB 规模 / 文档大小 / 并发压测报告（Scale Benchmark Report）

本报告补充 `docs/BENCHMARK_REPORT.md`（10,000 文档规模矩阵）明确列为「未测试」的三块设计 10.3/10.4 要求：

1. **规模**：100,000 与 1,000,000 文档（设计 10.4「10k / 100k / 1M」）；
2. **文档大小**：约 200 B / 1 KB / 8 KB 文档（设计 10.4「~200B / 1KB / 8KB」）；
3. **并发**：1 writer + N readers（N = 1 / 4 / 8）读写混合（设计 10.3 / 10.4）。

所有数字来自 `benchmarks/results/scale/summary.json` 与其引用的每个进程原始 JSON（`benchmarks/results/scale/*.json`）、
命令行/stdout/stderr 日志（`benchmarks/results/scale/logs/`）。生成脚本：`benchmarks/generate_scale_report.py`。

## 环境
- **OS / RID**：macOS 15.7.9（arm64）
- **CPU**：Apple M1 Pro（10 logical cores）
- **RAM**：32 GiB
- **.NET SDK**：`10.0.404`
- **持久化级别**：`balanced`（与 `docs/BENCHMARK_REPORT.md` 的 balanced 对齐：PicoDB/LiteDB `CHECKPOINT=1000`；SQLite `journal_mode=WAL; synchronous=NORMAL`）
- **运行模式**：JIT（`dotnet exec` 发布的 dll）与 NativeAOT（`PublishAot=true -r osx-arm64 -p:IlcTreatWarningsAsErrors=true`，0 IL 警告）分列
- **映射**：PicoDB `generated`（源生成 `IBsonConverter<T>`）；LiteDB `reflection`（上游 `BsonMapper`）；SQLite `manual POCO`（`SqliteCommand` 参数 + `SqlDataReader` 手工物化）
- **独立进程**：每个「预导入 / 读场景 / 并发」单元是独立 OS 进程（`benchmarks/run_scale.py`）；预导入一次建库，读场景另起新进程打开该库文件（导入耗时不计入读延迟）
- **数据集**：固定种子 `seed=42`，`ScaleUser { Id, Name, Age, CreatedAt, Tags[2], Payload }`，索引 `_id`（主键）、`Age`、`Name`；`Payload` 长度按 `bson_doc_bytes_probe` 校准到请求尺寸（200 / 1024 / 8192 B，实测探针值见各表 `Bson/doc`）

## 1. 规模：100k / 1M 文档（200 B 文档，seed=42）

导入：batch=1000 分 100 / 1000 批写入同一进程；读场景：新进程打开已建好的库文件后计时。延迟列单位 ms（p50 / p95）。

| 实现 | 模式 | N | 导入 docs/s | DB 大小 | Bson/doc | 读进程 RSS | point_get ops/s (p50/p95) | range ops/s (p50/p95) | orderby_skip ops/s (p50/p95) | scan_count ops/s (p50/p95) | update ops/s (p50/p95) |
|---|---|---|---|---|---|---|---|---|---|---|---|
| PicoDB | JIT | 100,000 | 46,971 | 43.8 MiB | 200 B | 139.5 MiB | 17,978 (0.0476/0.0595) | 1,245 (0.7901/1.1850) | 31 (29.2000/70.6521) | 14 (70.6137/72.3995) | 3,101 (0.1262/0.2485) |
| PicoDB | JIT | 1,000,000 | 48,344 | 439.0 MiB | 200 B | 573.0 MiB | 11,885 (0.0671/0.0893) | 235 (3.9004/9.2784) | 2 (488.4994/680.5995) | 1 (710.8464/719.2051) | 2,424 (0.1653/0.2759) |
| PicoDB | AOT | 100,000 | 47,285 | 43.8 MiB | 200 B | 99.2 MiB | 53,123 (0.0162/0.0238) | 3,869 (0.2534/0.4011) | 23 (39.9948/93.7378) | 10 (96.1011/99.7557) | 3,249 (0.1245/0.1959) |
| PicoDB | AOT | 1,000,000 | 36,473 | 439.0 MiB | 200 B | 513.9 MiB | 6,440 (0.0473/0.5655) | 212 (4.6868/7.8018) | 2 (690.5234/973.3781) | 1 (1002.8148/1012.9528) | 2,268 (0.1796/0.3284) |
| PicoDB.BsonOnly | JIT | 100,000 | 44,273 | 43.8 MiB | 200 B | 137.0 MiB | 16,396 (0.0506/0.0746) | 1,146 (0.8559/1.3877) | 28 (32.2457/76.1305) | 13 (77.3877/79.2454) | 2,536 (0.1734/0.3442) |
| PicoDB.BsonOnly | AOT | 100,000 | 42,718 | 43.8 MiB | 200 B | 98.8 MiB | 45,265 (0.0185/0.0300) | 3,167 (0.2931/0.5853) | 21 (43.6504/99.0980) | 10 (102.2666/107.2360) | 2,847 (0.1600/0.2938) |
| LiteDB upstream 5.0.21 | JIT | 100,000 | 36,569 | 43.8 MiB | — B | 169.1 MiB | 14,248 (0.0585/0.0807) | 882 (1.1102/1.7914) | 29 (31.7070/72.8363) | 41 (23.9173/29.7258) | 2,480 (0.1751/0.3610) |
| LiteDB upstream 5.0.21 | JIT | 1,000,000 | 40,974 | 439.0 MiB | — B | 726.9 MiB | 9,834 (0.0807/0.1183) | 169 (5.8555/10.7664) | 2 (508.2728/708.6873) | 4 (242.9411/251.1900) | 1,960 (0.2221/0.7669) |
| SQLite | JIT | 100,000 | 204,700 | 18.6 MiB | — B | 50.5 MiB | 147,341 (0.0063/0.0090) | 96,626 (0.0100/0.0112) | 2,943 (0.3282/0.7063) | 88,387 (0.0109/0.0119) | 18,991 (0.0224/0.0333) |
| SQLite | JIT | 1,000,000 | 246,289 | 187.1 MiB | — B | 50.8 MiB | 135,965 (0.0065/0.0098) | 91,177 (0.0104/0.0122) | 132 (9.4112/12.7496) | 357 (2.9458/3.1073) | 29,844 (0.0325/0.0385) |

> 迭代次数随规模缩减并写入每个原始 JSON 的 `iterations`：100k 档 point_get=2000、range=500、orderby_skip=100、scan_count=30、update=1000；
> 1M 档 point_get=2000、range=200、orderby_skip=20、scan_count=5、update=200（1M 档的全表 Count 单次约 0.7–1.0 s，迭代少故 p50/p95 参考性有限，已在结论中标注）。

### 1.1 规模扩展性（PicoDB JIT：100k → 1M）

| 场景 | 100k ops/s | 1M ops/s | 1M/100k 保留率 |
|---|---|---|---|
| point_get | 17,978 | 11,885 | 0.661x |
| range | 1,245 | 235 | 0.189x |
| orderby_skip | 31 | 2 | 0.078x |
| scan_count | 14 | 1 | 0.099x |
| update | 3,101 | 2,424 | 0.782x |

### 1.2 与上游 LiteDB JIT 同规模对比（PicoDB JIT / LiteDB JIT，balanced）

| 规模 | point_get | range | orderby_skip | scan_count | update |
|---|---|---|---|---|---|
| 100,000 | 1.262x | 1.412x | 1.081x | 0.348x | 1.251x |
| 1,000,000 | 1.209x | 1.390x | 1.053x | 0.340x | 1.237x |

## 2. 文档大小：200 B / 1 KB / 8 KB（N=100,000）

| 实现 | 模式 | 文档大小 | Bson/doc | DB 大小 | 导入 docs/s | point_get ops/s | range ops/s | orderby_skip ops/s | scan_count ops/s | update ops/s |
|---|---|---|---|---|---|---|---|---|---|---|
| PicoDB | JIT | 200 B | 200 B | 43.8 MiB | 46,971 | 17,978 | 1,245 | 31 | 14 | 3,101 |
| PicoDB | JIT | 1024 B | 1024 B | 145.1 MiB | 34,870 | 16,026 | 1,646 | 21 | 10 | 2,590 |
| PicoDB | JIT | 8192 B | 8192 B | 803.8 MiB | 23,016 | 12,657 | 809 | 6 | 3 | 2,110 |
| PicoDB | AOT | 200 B | 200 B | 43.8 MiB | 47,285 | 53,123 | 3,869 | 23 | 10 | 3,249 |
| PicoDB | AOT | 1024 B | 1024 B | 145.1 MiB | 36,053 | 43,463 | 2,754 | 17 | 8 | 2,756 |
| PicoDB | AOT | 8192 B | 8192 B | 803.8 MiB | 21,938 | 35,609 | 1,536 | 6 | 3 | 2,198 |
| LiteDB upstream 5.0.21 | JIT | 200 B | — B | 43.8 MiB | 36,569 | 14,248 | 882 | 29 | 41 | 2,480 |
| LiteDB upstream 5.0.21 | JIT | 1024 B | — B | 145.1 MiB | 34,136 | 13,993 | 881 | 21 | 40 | 2,218 |
| LiteDB upstream 5.0.21 | JIT | 8192 B | — B | 803.8 MiB | 20,648 | 12,782 | 657 | 6 | 42 | 1,906 |
| SQLite | JIT | 200 B | — B | 18.6 MiB | 204,700 | 147,341 | 96,626 | 2,943 | 88,387 | 18,991 |
| SQLite | JIT | 8192 B | — B | 785.1 MiB | 29,438 | 126,165 | 88,335 | 2,987 | 62,571 | 13,582 |

## 3. 并发：1 writer + N readers（N=1/4/8，100,000 文档起始，5 秒，PicoDB）

同一进程内多线程：1 个写线程持续 `Insert`（新 Id 追加），N 个读线程按固定比例混合读：每 100 次读操作 = 60 次 `FindById`、30 次 `Age > x` 取 20 条、9 次 `OrderBy(Name).Skip(n).Take(20)`、1 次全表 `Count()`。
并发单元在 100k 库文件的副本上运行（写线程会追加数据，不污染读场景的可复现性）。错误计数为异常/断言失败次数（应为 0）。

| 运行模式 | readers | writer ops/s | reader 混合 ops/s | reader p50 / p95 / p99 (ms) | writer errors | reader errors | 结束行数 |
|---|---|---|---|---|---|---|---|
| JIT | 1 | 6,353 | 499 | 0.03 / 3.02 / 53.58 | 0 | 0 | 131,767 |
| JIT | 4 | 4,396 | 1,267 | 0.06 / 5.83 / 29.10 | 0 | 0 | 122,211 |
| JIT | 8 | 2,284 | 1,567 | 0.11 / 10.70 / 50.31 | 0 | 0 | 111,663 |
| AOT | 1 | 7,038 | 420 | 0.02 / 3.86 / 88.45 | 0 | 0 | 135,190 |
| AOT | 4 | 5,014 | 1,337 | 0.03 / 5.61 / 13.83 | 0 | 0 | 125,499 |
| AOT | 8 | 2,972 | 1,729 | 0.04 / 9.44 / 25.14 | 0 | 0 | 115,124 |
| JIT（BsonOnly 对照） | 4 | 2,982 | 1,424 | 0.04 / 5.23 / 110.02 | 0 | 0 | 114,913 |

### 3.1 读线程按操作类型分解（ops/s，括号内为该类型平均延迟 ms）

| 运行模式 | readers | FindById | Age range (take 20) | OrderBy(Name).Skip(n).Take(20) | Count() |
|---|---|---|---|---|---|
| JIT | 1 | 300.0 (0.46) | 150.0 (0.73) | 44.4 (3.26) | 4.8 (126.88) |
| JIT | 4 | 760.0 (0.06) | 380.0 (0.99) | 114.0 (5.74) | 12.7 (230.85) |
| JIT | 8 | 940.0 (0.11) | 470.0 (2.25) | 141.0 (10.48) | 15.7 (340.78) |
| AOT | 1 | 252.0 (0.59) | 126.0 (0.66) | 37.8 (3.16) | 4.2 (154.32) |
| AOT | 4 | 802.2 (0.03) | 401.1 (0.90) | 120.3 (5.09) | 13.4 (224.30) |
| AOT | 8 | 1037.6 (0.07) | 518.8 (1.89) | 155.6 (8.53) | 17.3 (324.39) |

## 4. 结论与发现

### 4.1 规模
- 1M 文档 / 200 B 文档：库文件 439.0 MiB；导入 1M 在 JIT 下 48,344 docs/s（≈21 s），100k 档 46,971 docs/s。
- 规模 10 倍后的吞吐保留率（PicoDB JIT）：point_get 0.66x、range 0.189x、orderby_skip 0.078x、scan_count 0.099x。主键点查最好（仍 11,885 ops/s），范围与排序随规模明显退化，全表 `Count` 近似线性——文档引擎按页遍历 / 排序的固有代价，与 10k 报告的结论一致。
- 读进程峰值 RSS：100k 档 JIT 139.5 MiB / AOT 99.2 MiB；1M 档 JIT 573.0 MiB / AOT 513.9 MiB——随集合线性增长，符合把整个查询结果/页缓存留在进程内的行为。

### 4.2 文档大小
- 100k 文档、200 B → 1 KB → 8 KB：库文件 43.8 MiB → 145.1 MiB → 803.8 MiB；导入 23,016 docs/s（8 KB）。
- 点查吞吐对文档大小不敏感（200 B 17,978 → 1 KB 16,026 → 8 KB 12,657 ops/s，8 KB 保留 0.70x）；范围查询 0.65x、排序分页 0.19x（31 → 6 ops/s）对文档大小敏感得多：8 KB 时一次 `OrderBy(Name).Skip(n).Take(50)` 要把大文档从页里反序列化出来。

### 4.3 并发
- 1 writer + N readers（N=1/4/8，各 5 秒）总共 **0 个异常**（写/读错误都是 0），且每个单元的 `final_count` = 100,000 起始行数 + 该单元实际写入数，**无丢失写**。并发正确性此前由 `PicoDB.CrashRecovery` 的并发测试覆盖，本轮补上了吞吐数字。
- 写吞吐随读者数上升而下降（JIT 1→8 读者：6,353 → 2,284 ops/s；AOT 7,038 → 2,972），读吞吐同步上升（混合 ops/s JIT 499 → 1,567）。AOT 在相同读者数下写吞吐更高。
- 混合读 p50 很低（JIT 1 读者 0.03 ms）但 p95/p99 被 1% 的全表 `Count()` 拉高（见 3.1 分解：Count 单次平均 127 ms，其余三种读 0.03–11 ms）。这是**读混合比例**造成的样貌，不是锁等待。

### 4.4 未覆盖 / 后续
- 本轮只做 `balanced` 持久化；durable 并发（每次提交 + checkpoint）与断电恢复属 `PicoDB.CrashRecovery` 的正确性范围，未在本压测重复。
- 并发只测到设计 10.3 的 N=1/4/8（单进程多线程）；多进程 Shared mode 的吞吐未测（正确性已有测试）。
- 1M 档 `scan_count` 只 5 次迭代、`orderby_skip` 20 次，其 p95 仅作量级参考（原始 JSON 的 `iterations` 字段已如实记录）。

## 附：复现命令
```bash
dotnet publish benchmarks/PicoDB.ScaleBench -c Release -o benchmarks/results/publish/scale-jit
dotnet publish benchmarks/PicoDB.ScaleBench.Aot -c Release -r osx-arm64 -p:PublishAot=true -p:IlcTreatWarningsAsErrors=true -o benchmarks/results/publish/scale-aot
python3 benchmarks/run_scale.py
python3 benchmarks/generate_scale_report.py
```
