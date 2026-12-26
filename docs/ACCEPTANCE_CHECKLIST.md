# 最终验收清单核对（ACCEPTANCE_CHECKLIST）

> 诚实核对设计第 14 节各项，区分“已在本机实测完成”与“受环境/设计取舍限制未完成或需 CI 验证”。

| 设计验收项 | 状态 | 证据 / 说明 |
|---|---|---|
| AOT 发布零 IL2xxx/IL3xxx 警告，且未使用抑制手段 | **已完成（osx-arm64 实测）** | `PicoDB` 开启 `IsAotCompatible=true`、`TreatWarningsAsErrors=true` 0 警告；`PicoDB.SmokeAot` 与两个基准项目在 `-p:PublishAot=true -p:IlcTreatWarningsAsErrors=true -p:TrimmerSingleWarn=false` 下均为 0 IL 警告。未使用 `#pragma` 抑制 IL 警告，未配置 `SuppressTrimAnalysisWarnings`，无 `ILLink.Descriptors.xml`（引擎仅排除与 IL 无关的旧代码质量规则 CA2022/CA2200） |
| 三平台 AOT 产物实际运行通过全部 smoke 场景 | **已完成（三平台 CI 全部实测通过）** | GitHub Actions Run `51380173873`（commit `667b499`）全部通过：`win-x64`、`linux-x64`、`osx-arm64` 三个平台均以 `-p:PublishAot=true -p:IlcTreatWarningsAsErrors=true` 零 IL 警告发布并实际执行原生二进制输出 `SMOKE_AOT_PASS`（覆盖 CRUD、索引、字符串/谓词查询、事务提交回滚、FileStorage、显式关联、schema 迁移）；`test-jit` 在 Ubuntu 上全部测试与全球化开关探针全绿 |
| 可直接打开原版 LiteDB v5 数据文件并通过读写验证 | **已完成** | `DiskCompatibilityTests`：上游 `LiteDB` 5.0.21 写入 50 条含嵌套/集合/字典/枚举 POCO 文件与索引，`PicoCollection<T>` 读/查/改/插，再由上游重新打开验证通过；另验证带密码加密库双向互读互写（`Encrypted_Upstream_File_Can_Be_Opened_By_PicoDb`） |
| 差分测试全绿 | **已完成（v0.1.4 更新）** | `PicoDB.Differential` **6/6** 通过：110+ 字符串表达式结果/类型/`Source`/`IsScalar` 与上游逐条一致；随机索引查询、分页排序一致；磁盘与加密互通一致；**新增提交失败差分（上游暴露未提交数据 vs PicoDB 受控回滚，见 `FailedCommitDifferentialTests`）** |
| 崩溃恢复测试全绿 | **已完成（v0.1.4 更新）** | `PicoDB.CrashRecovery` 连续多次运行 **22/22** 通过：SIGKILL 进程崩溃恢复、2000 文档跨 WAL/数据文件恢复、3 进程 SharedEngine 并发插入、1 写 4/8 读并发、模拟磁盘写失败、AutoRebuild、撕裂 WAL 尾截断、显式 Rebuild、**提交中途失败→受控回滚（原子性 + `pagesInUse == 0` 无泄漏）**、**IOException 关闭引擎**、**显式 Dispose 聚合上报 / 终结器不抛 / per-resource best-effort** |
| 运行时实体路径与表达式路径零反射、零动态代码 | **已完成** | 无 `BsonMapper`/`EntityMapper`/`Reflection`；表达式求值无 `Expression.Compile`、无 `MethodInfo.Invoke`、无 `System.Linq.Expressions`；Smoke 输出 `RuntimeFeature.IsDynamicCodeSupported=False` 下完整通过 |
| 不支持类型在编译期报错，诊断信息清晰 | **已完成（v0.1.4 更新，issue #1 追加 PICODB011）** | 增量源生成器 `PICODB001`–`PICODB010` 为 Error 级诊断、**`PICODB011` 为 Warning**（档位 2 的 `field` 字面量写成 C# 属性名而非 BSON 字段名，提示改用 `XxxFields.*` 常量），`PicoDB.Generators.Tests` **42/42** 覆盖测试通过（含 `object`、接口、非 string 键字典、缺 `[Id]`、未 `partial`、无效索引字段、init/只读 `[Id]`、**任意 back-edge 的循环实体图（含绕过根实体的嵌套环 + 环路径消息）**、索引名碰撞、**setter 不可访问 `PICODB010`**、**`PICODB011`**） |
| LICENSE 与衍生声明完备 | **已完成** | `LICENSE` 同时包含原作者 Mauricio David 与本项目版权；保留 `LICENSE-LiteDB`；`NOTICE.md` 与 `README.md` 显著声明“LiteDB 独立衍生实现，非官方版本” |
| 文档齐备：DESIGN / PROBE_REPORT / SUPPORT_MATRIX / PERFORMANCE_PLAN / COMPARISON_MATRIX / BENCHMARK_REPORT / 迁移指南 | **已完成** | `docs/` 下全部齐备，另附 `ARCHITECTURE_DIFF.md`、`CRASH_RECOVERY_NOTES.md`、`ACCEPTANCE_CHECKLIST.md` 及 `docs/probe-artifacts/` 原始探针日志 |
| NuGet 包 ID 为 PicoDB 且可被外部 AOT 项目正常引用 | **已发布（v0.1.4，2026-12-25）** | 命名沿革：设计稿 `NanoDB` → NuGet 上 `NanoDb` 被 ZenProgramming.it 占用 → 用户指示改 `LiteDB.AOT`（v0.1.0–0.1.2）→ 审阅 BLOCK-1 指出与上游 LiteDB 名称过于接近 → 用户 2026-12-24 指示 **改为 `PicoDB` 并全部更名**（v0.1.3）。`https://api.nuget.org/v3-flatcontainer/picodb/index.json` = 404（未被占用）。生成器打包在 `analyzers/dotnet/cs`，v0.1.2 时已实测外部独立项目 `PackageReference` 后 `PublishAot` 零告警发布并输出 `EXTERNAL_PKG_AOT_OK id=1`（当时包名为 `LiteDB.AOT`，包结构未变；v0.1.3 已重新 `dotnet pack` 验证包内文件名/目录）。**已发布 v0.1.4 到 nuget.org（2026-12-25，OIDC 受信任发布）**，详见本文件末尾「v0.1.4 已发布到 nuget.org」 |
| 性能报告包含 PicoDB / LiteDB / SQLite 对比，原始数据与环境信息可复现 | **已完成（10k + 100k/1M + 1KB/8KB + 并发，v0.1.5 复跑）** | ① `docs/BENCHMARK_REPORT.md`：10k 档 140 个独立进程矩阵（JIT/AOT × balanced/durable × 生成/反射/manual/bson-only）+ 映射/表达式微基准 + AOT 体积与冷启动，**全部为 v0.1.5 代码复跑**（2026-12-26），另含 §6「同码噪声与回归门禁判定」；② `docs/SCALE_BENCHMARK_REPORT.md`：**100k 与 1M 规模、200B/1KB/8KB 文档、1 writer + N readers(N=1/4/8) 并发**（设计 10.3/10.4 原先标注未测的三块），`benchmarks/run_scale.py` 驱动，0 failures；③ 原始数据：`benchmarks/results/raw/` 192 JSON、`benchmarks/results/scale/` 42 JSON、`summary.json`、`repeat_runs/`、`noise_analysis.txt`、`versions.lock.json` 可复现 |
| nightly 性能回归门禁已建立 | **未启用（脚本已修好，待真实 runner 上 bootstrap）** | v0.1.2 核实：原 workflow `runs-on: self-hosted` 无 runner 从未运行、`contents: write` 权限过宽、只跑微基准；且 `benchmarks/check_regression.py` 解析不了 `summary.json` 的 `cells` 结构，永远匹配 0 条却打印 PASSED。现：脚本支持 `cells`、0 条匹配直接失败、机器不一致 (os/arch/cpu) 退出码 3 拒绝对比；提交本机 macOS arm64 基线 `benchmarks/results/baseline.json`（150 单元格匹配，实跑 PASSED）；workflow 改为 `ubuntu-latest` + `contents: read` + 跑 `run_matrix.py` 全对比矩阵 + `check_regression.py`，并改为仅 `workflow_dispatch`（头部注释写明需在真实 runner 上 `--bootstrap` 后才能称已启用）。**因此本项不算"已建立"**。详见 `docs/REVIEW-2026-12-24-R2.md` §3 ENG-1。**2026-12-26 复测补充**：用 v0.1.5 全量复跑后门禁报 31–53 个单元格超阈值，其中对照组（LiteDB/SQLite，本轮未改代码）占 19–41 个；同码跑两遍噪声 p95 就达 ±15%（见 `docs/BENCHMARK_REPORT.md` §6、`benchmarks/noise_analysis.py`），而 PicoDB/LiteDB 归一化比值 8/9 项更好或持平 → 未发现回归，但门禁阈值本身不可靠，仍是「未启用」 |


## v0.1.1 审阅修复后复验

- 审阅发现的门面缺陷（FileStorage 删除分块键、decimal/double 谓词字面量、PicoFind Count/Any 分页、PicoQuery.And/Or 参数隔离、`Query.Between/In` 重名解析）全部修复并新增 `tests/PicoDB.Tests/FacadeRegressionTests.cs`（7 个用例）；详见 `docs/REVIEW-2026-12-24.md`。
- 全量测试：**50/50 通过**（`PicoDB.Tests` 18、`Generators.Tests` 12、`Differential` 4、`CrashRecovery` 16）。
- 严格 NativeAOT Smoke（osx-arm64，`IlcTreatWarningsAsErrors=true`）：0 IL 警告、`SMOKE_AOT_PASS`。
- GitHub Actions Run `51386631775`（commit `93b4171`）：`test-jit`、`linux-x64`、`win-x64` AOT 已通过；`osx-arm64` job 当次因 GitHub 托管 macOS runner 排队（15 分钟容量限制，前一次 AB875FE 同一 run 被 cancelled 即此原因）未在等待窗口内完成，macOS 平台 AOT 由本机 osx-arm64 实测与 Run `51380173873` 覆盖。

## v0.1.2（第二轮审阅）修复后复验

- 逐项核对与修复记录见 `docs/REVIEW-2026-12-24-R2.md`（P0-1~P0-4、P1-1~P1-12、ENG-1/2/4/5 已修；ENG-3 部分；PERF-1..4 与 BLOCK-1 未做/待确认）。
- 全量测试：**95/95 通过**（`PicoDB.Tests` 49、`Generators.Tests` 26、`Differential` 4、`CrashRecovery` 16）。
- 严格 NativeAOT Smoke（osx-arm64，`IlcTreatWarningsAsErrors=true -p:TrimmerSingleWarn=false`）：0 IL 警告、`SMOKE_AOT_PASS`。
- 消费方 nullable 验证：`<Nullable>enable</Nullable> + <TreatWarningsAsErrors>true</TreatWarningsAsErrors>` 的独立项目编译 0 警告（实体含 `string?` 成员、`FindById` 返回 `T?`）。
- 发布破坏性变更（`PICODB007` init-only Id、null 语义、string 主键）：见 `docs/MIGRATION.md` §3 与 README 顶部提示；`PackageVersion` 0.1.1 → 0.1.2，**未推送 NuGet**（BLOCK-1 待用户书面确认包名）。

## v0.1.3（全量更名 LiteDB.AOT → PicoDB）复验

- 用户 2026-12-24 决定：**不接受 `LiteDB.AOT`，改为 `PicoDB` 并全部修改**（BLOCK-1 关闭）。完整新旧对照见 `docs/MIGRATION.md` §4。
- 更名范围：包 ID / 程序集 / 根命名空间、全部项目目录与 csproj、解决方案 `PicoDB.slnx`、命名空间 `PicoDB.*`、门面类型（`PicoDatabase` / `PicoCollection<T>` / `PicoFind<T>` / `PicoQuery` / `PicoFileStorage` / `PicoFileInfo` / `PicoBsonCollection`）、引擎类型（`PicoEngine` / `IPicoEngine` / `PicoException`）、诊断 ID `PICODB001–009`、生成器 hint 名、benchmarks（模式名 `picodb-poco` / `picodb-bson`、`picodb_fork`、结果文件名与内容）、CI workflow、README / NOTICE / LICENSE / docs。
- 未改：上游 LiteDB 的引用（NuGet `LiteDB` 5.0.21、`LICENSE-LiteDB`、衍生声明）、仓库名 `nano-db`、审阅输入原文 `PicoDB-Review-2026-12-24.md`（仅加归档说明）。
- 全量测试：**96/96 通过**（`PicoDB.Tests` 49、`Generators.Tests` 26、`Differential` 4、`CrashRecovery` 17 —— 新增 1 项崩溃恢复回归）。
- 更名后暴露并修复 1 个**潜伏引擎缺陷**：`Commit()` 在 WAL 写入阶段抛 `IOException` 后事务仍为 Active 且页面已移入可读缓存，后续 `Dispose()` / 终结器抛 `discarded page must be writable`，在 GC 线程上成为未处理异常并中止整个测试宿主机。`TransactionService.Dispose(bool)` 的清理段现在捕获异常并记日志（`docs/MIGRATION.md` §4 末段，回归测试 `FailedCommit_ThenDisposeAndFinalize_DoesNotThrowOnCleanupPath`）。
- 差分测试补强：异常类型名按角色比较（`PicoException` 视作原来的 `LiteException`）；无 `ORDER BY` 的过滤结果改为多重集比较（索引遍历顺序依赖共享的跳表随机层级器，不属于契约）。
- 严格 NativeAOT Smoke（osx-arm64，`IlcTreatWarningsAsErrors=true -p:TrimmerSingleWarn=false`）：0 IL 警告、`SMOKE_AOT_PASS`。
- `PackageVersion` 0.1.2 → 0.1.3；`PicoDB.Compat` 0.1.1 → 0.1.3；**未推送 NuGet**（等待发布授权 / 密钥）。

## v0.1.4（R3 第三轮审查）修复后复验

- 逐项核对与修复记录见 `docs/REVIEW-2026-12-25-R3.md`（对应审阅输入 `docs/PicoDB-Review-20261225.md`）。
- 全量测试：**122/122 通过**（`PicoDB.Tests` 61、`Generators.Tests` 33、`Differential` 6、`CrashRecovery` 22；v0.1.3 为 96）。
- 引擎非命名空间改动由 2 处更新为 **3 处**并补理由 / 等价性 / 风险：`ARCHITECTURE_DIFF.md` §2；故障语义同步到 `CRASH_RECOVERY_NOTES.md`。
- 严格 NativeAOT Smoke（osx-arm64，`IlcTreatWarningsAsErrors=true -p:TrimmerSingleWarn=false`）：0 IL 警告、`SMOKE_AOT_PASS`。
- 回归门禁脚本 `python3 benchmarks/check_regression.py`：PASS（150 单元格匹配；基线仍为本机 macOS arm64）。
- **诚实声明**：GitHub Actions 三平台 AOT 未在本轮重跑（沿用 Run `51380173873` 的 v0.1.1 结果 + 本轮本机 osx-arm64 实测）；nightly 性能门禁仍为「脚本已修好、未在真实 runner 上 bootstrap、未端到端验证」；NuGet `PicoDB` 上次确认 404（未发布）。
- `PackageVersion` 0.1.3 → 0.1.4；`PicoDB.Compat` 0.1.3 → 0.1.4；**未推送 NuGet**。

## v0.1.4 已发布到 nuget.org（2026-12-25）

- 发布前核查：`https://api.nuget.org/v3-flatcontainer/picodb/index.json`、`.../picodb.generators/index.json`、`.../picodb.compat/index.json` 均为 **404**；nuget.org 搜索 `picodb` / `pico db` / `pico-db` / `picodata` 命中 **0**，`https://www.nuget.org/packages/PicoDB` 为 404 → **无重名冲突**。
- 发布方式：**nuget.org 受信任发布（OIDC 临时 API Key，无长期密钥）**。新增 `.github/workflows/release.yml`（tag `v*.*.*` 或手动 `workflow_dispatch`，支持 dry-run）与 `docs/PUBLISHING.md`；创建 GitHub Environment `release` 并写入 environment 级 secret `NUGET_USER=cnefan31`。
- 发布批次：dry-run `51804125972` 全绿 → 正式发布 `51804557413`（OIDC `Successfully exchanged OIDC token for NuGet API key` + 两次 `Created / Your package was pushed`）→ tag `v0.1.4` 触发 `51805394630`（`--skip-duplicate` 报 already exists，属预期）并创建 GitHub Release `v0.1.4`（附 `PicoDB.0.1.4.nupkg` 与 `PicoDB.Compat.0.1.4.nupkg`）。
- 已上架：`PicoDB` **0.1.4** 与 `PicoDB.Compat` **0.1.4**；flatcontainer `.../picodb/index.json` = `{"versions":["0.1.4"]}`，包页面 200，搜索 `packageid:picodb` 命中 1 条（作者 `cnefan31`）。
- 消费端真实安装验证（干净工程 + 只配 nuget.org 源）：`dotnet add package PicoDB --version 0.1.4` → `PublishAot=true` + `IlcTreatWarningsAsErrors=true` 发布 osx-arm64 原生二进制并运行输出 `NUGET_PKG_AOT_OK id=1 name=alice age=1 dyn=False`；`dotnet add package PicoDB.Compat --version 0.1.4` → `NUGET_COMPAT_OK alice`。
- `PicoDB.Compat` 在发布前补齐 `PackageReadmeFile` / `PackageTags` / `PackageIcon` / `RepositoryType` 元数据（此前缺 README 与图标）。

## v0.1.5（issue #1：档位 2 字段名翻译 + PICODB011）

- 生成器在 `EntitySchema<T>.FieldMap` 写出「C# 属性路径 → BSON 路径」静态只读字典（仅列出 BSON 名与属性名不同的成员；`[Id]` 也在内，`$.Id → $._id`）。`PicoCollection<T>` 的 `Find(PicoQuery)` / `FindOne` / `Count(PicoQuery)` / `Exists` / `DeleteMany(PicoQuery)` / `EnsureIndex(field)` / `OrderBy(field)` 按该表精确匹配（大小写不敏感）翻译档位 2 的 `field` 实参；重写后的表达式源码与索引表达式字面相同（`$.owner_type="bug"`），`EXPLAIN` 仍命中 `idx_ownertype`。`PicoBsonCollection` 与档位 1 字符串表达式（含 `PicoQuery.From`）不翻译，保持纯 BSON/JSON 路径语义。
- 新诊断 **`PICODB011`（Warning）**：`Query.*` / `OrderBy` 的 `field` 字符串字面量是某实体 C# 属性名而非 BSON 字段名时提示改用 `XxxFields.*` 常量（仅诊断管线，不改变每实体一个生成源）。
- 全量测试：**141/141 通过**（`PicoDB.Tests` 71、`Generators.Tests` 42、`Differential` 6、`CrashRecovery` 22；v0.1.4 为 122）。
- 严格 NativeAOT Smoke（osx-arm64）：新增 issue #1 断言（`Query.Eq("OwnerType", …)` / `OrderBy("OwnerType")` / 档位 1 不翻译）后 `SMOKE_AOT_PASS`。

## v0.1.5 已发布到 nuget.org（2026-12-26）

- 版本：`PicoDB` **0.1.5**、`PicoDB.Compat` **0.1.5**（commit `c94ea0c`，tag `v0.1.5`）；内容为 issue #1（档位 2 字段名翻译 + `PICODB011`）。
- 流程：dry-run `51920355460` 绿 → 正式 `workflow_dispatch` `51920698891` 绿（`Successfully exchanged OIDC token for NuGet API key` + 两次 `Your package was pushed`）→ tag `v0.1.5` 触发的 `51920961773` 绿（`--skip-duplicate` 报 already exists 属预期）→ GitHub Release `v0.1.5` 带两个 nupkg。
- 已上架核验：flatcontainer `picodb/index.json` 与 `picodb.compat/index.json` 均含 `0.1.5`（首查 404，约 3-4 分钟后 200，需轮询）；两个 `.nupkg` 直链与包页均 200。
- 消费端真实安装验证（干净工程 + 只配 nuget.org 源）：
  - `dotnet add package PicoDB --version 0.1.5` + `PublishAot=true -p:IlcTreatWarningsAsErrors=true` 发 osx-arm64 原生二进制，输出 `dyn=False`、`Eq("OwnerType")=1`、`Eq(ItemFields.OwnerType)=1`、`Eq("owner_type")=1`、`Eq("NoSuchField")=0`、档位 1 `$.OwnerType=0`、`OrderBy("OwnerType")=1`、`NUGET_PKG_015_OK`；构建时如实给出 `PICODB011` 警告（生成器随包生效）。
  - `dotnet add package PicoDB.Compat --version 0.1.5`：`WhereLinq` / `OrderByLinq` 可用，输出 `NUGET_COMPAT_015_OK`。
- CI：`c94ea0c` 的 `main` CI run `51920346745` **三平台 AOT smoke（win-x64 / linux-x64 / osx-arm64）与 test-jit 全绿**。（前一个提交 `b121225` 的 run `51851526507` 里 `macos-latest` 一项曾因 GitHub 托管 runner 容量不足未被分配而超时失败，属基础设施瞬时问题：同次其余三项通过。）

## 性能压测补全（2026-12-26，v0.1.5 代码，未发版）

- 用户问「是否做过性能测试，没有就按同类型数据库标准补全」。核实：**做过**（`docs/BENCHMARK_REPORT.md`，v0.1.0 时的 10k 档 150 进程矩阵 + 微基准），但覆盖不全：设计 10.4 的 **100k/1M 规模、1KB/8KB 文档**与 10.3 的 **1 writer + N readers 并发**只在文档里标了「未测」，且报告数值是 v0.1.0 的、未随 0.1.1–0.1.5 复跑。
- 补全：新增 `benchmarks/PicoDB.ScaleBench`（+ `.Aot` 变体）与 `benchmarks/run_scale.py`，390 s 跑完 10 个规模单元（100k/1M × PicoDB JIT/AOT、PicoDB.BsonOnly JIT/AOT、LiteDB JIT、SQLite JIT）、7 个文档大小单元（1KB/8KB × PicoDB JIT/AOT + LiteDB JIT，另 8KB SQLite）、7 个并发单元（PicoDB JIT/AOT × readers 1/4/8 + BsonOnly 4），独立进程、0 failures，报告 `docs/SCALE_BENCHMARK_REPORT.md`。
- 10k 矩阵用 v0.1.5 代码全量复跑（150 进程 0 failures，含 durable point_get），微基准同步复跑；报告叙述改为从数据计算（原先若干句是 v0.1.0 手写的旧数值，与新数据矛盾）。
- **回归门禁判定**：v0.1.5 复跑后门禁两轮各报 53 / 27 个单元格超阈值，但对照组（LiteDB 5.0.21 / SQLite，本轮未改代码）占 41 / 26 个；同一份二进制跑两遍，吞吐噪声 ±10%（44/140 单元格越界）、p95 噪声 ±15%（56/140）→ 阈值落在噪声里。可靠的对照是 PicoDB/LiteDB 归一化比值：**9/9 项持平或更好**。唯一两轮都越界的 PicoDB 格 `picodb-poco_aot__durable__delete` 做 A/B 交替对照：同机同码的 v0.1.0 今天也只有 175/162/178 ops/s（基线记 188），v0.1.5 为 162/165/168 → 基线不可复现而非回归。**结论：未发现 v0.1.1–v0.1.5 引入的性能回归**；`baseline.json` 未改（保持 v0.1.0 可追溯）。
- 顺手修的三个 harness 缺陷：`run_matrix.py` 的 `WRITE_SCENARIOS` 漏了文档里写的 durable `point_get` 参照场景（v0.1.0 基线 150 格含它，脚本只剩 140 格，导致 10 个 raw 被当作删除）；`run_matrix.py` 的发布体积统计用 `root.endswith(".dSYM")` 只挡住了 bundle 根目录、内部 `...dSYM/Contents/...` 仍被算进去（AOT 目录体积被夸大到 16.4MB/27.9MB，实为 3.11MB/6.95MB）；`PicoDB.Comparison.GetMappingLabel` 缺 `litedb-*` 两个 case，导致报告里上游 LiteDB 的映射列显示 `unknown`（应为 `reflection (upstream BsonMapper)` / `bson-only`）。
- 新增文件：`benchmarks/PicoDB.ScaleBench/`（csproj + Program.cs）、`benchmarks/PicoDB.ScaleBench.Aot/`、`benchmarks/run_scale.py`、`benchmarks/generate_scale_report.py`、`benchmarks/noise_analysis.py`、`docs/SCALE_BENCHMARK_REPORT.md`、`benchmarks/results/scale/`（42 JSON + summary + logs）、`benchmarks/results/repeat_runs/`、`benchmarks/results/noise_analysis.txt`；`PicoDB.slnx` 加入两个 scale 项目；`.gitignore` 加 `benchmarks/results/scale/dbs/`（5.7 GB 的 100k/1M 库文件，可复现构建产物）。
- 主要数字（v0.1.5，Apple M1 Pro，osx-arm64）：1M 文档/200B 库 439 MiB，导入 48.3k docs/s(JIT)，点查 11.9k ops/s(JIT)/6.4k(AOT)；PicoDB JIT/LiteDB JIT 点查 1.21x、范围 1.39x（1M 档）；100k 文档 8KB 库 803.8 MiB、导入 23.0k docs/s、点查 12.7k ops/s；并发 0 错误 0 丢失写，写吞吐 JIT 6.35k→2.28k ops/s（readers 1→8）。

## v0.1.6 已发布到 nuget.org（2026-12-26）

- 版本：`PicoDB` **0.1.6**、`PicoDB.Compat` **0.1.6**（csproj 版本提交 `2c85444`，tag `v0.1.6`）；内容为更换 NuGet 包图标为 PicoDB 专属图标（`icon_64x64.png`，无 API/行为变更），包内亦包含自 0.1.5 后未发版的压测代码改动（仅 benchmarks 与新增 `samples/PicoDB.RestServer` 示例，不进入核心 nupkg 的 `lib/` 或 `analyzers/`）。
- 流程：dry-run `51957364826` 全绿（1m25s）→ 推送注解 tag `v0.1.6` 触发正式发布 `51957545356` 绿（`Successfully exchanged OIDC token for NuGet API key` + 两包均 `Created`）→ 自动创建 GitHub Release `v0.1.6` 并附两个 nupkg。
- 上架核验：两包 flatcontainer `index.json` 均出现 `0.1.6`（主包页面先到 200，flatcontainer 与 Compat 同步耗时约 10 分钟，需轮询）；从 flatcontainer 下载的两个 0.1.6 `.nupkg` 内 `icon_64x64.png` SHA256 与新图标一致；gallery 图标端点 `/v3-flatcontainer/picodb/0.1.6/icon` 返回新图标（sha256 `8cca73f3...`），而 `/0.1.5/icon` 仍返回旧 LiteDB 图（`ee2e3a76...`）。
- 消费端真实安装验证：干净工程 `/tmp/pico-verify-016/probe`（nuget.config 仅 nuget.org 源）`dotnet add package PicoDB --version 0.1.6` → `PublishAot=true -p:IlcTreatWarningsAsErrors=true` 发布 `osx-arm64` 原生二进制运行输出 `NUGET_PKG_016_OK dyn=False id=1 name=new-icon`。
