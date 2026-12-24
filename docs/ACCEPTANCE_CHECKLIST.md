# 最终验收清单核对（ACCEPTANCE_CHECKLIST）

> 诚实核对设计第 14 节各项，区分“已在本机实测完成”与“受环境/设计取舍限制未完成或需 CI 验证”。

| 设计验收项 | 状态 | 证据 / 说明 |
|---|---|---|
| AOT 发布零 IL2xxx/IL3xxx 警告，且未使用抑制手段 | **已完成（osx-arm64 实测）** | `LiteDB.AOT` 开启 `IsAotCompatible=true`、`TreatWarningsAsErrors=true` 0 警告；`LiteDB.SmokeAot` 与两个基准项目在 `-p:PublishAot=true -p:IlcTreatWarningsAsErrors=true -p:TrimmerSingleWarn=false` 下均为 0 IL 警告。未使用 `#pragma` 抑制 IL 警告，未配置 `SuppressTrimAnalysisWarnings`，无 `ILLink.Descriptors.xml`（引擎仅排除与 IL 无关的旧代码质量规则 CA2022/CA2200） |
| 三平台 AOT 产物实际运行通过全部 smoke 场景 | **已完成（三平台 CI 全部实测通过）** | GitHub Actions Run `51380173873`（commit `667b499`）全部通过：`win-x64`、`linux-x64`、`osx-arm64` 三个平台均以 `-p:PublishAot=true -p:IlcTreatWarningsAsErrors=true` 零 IL 警告发布并实际执行原生二进制输出 `SMOKE_AOT_PASS`（覆盖 CRUD、索引、字符串/谓词查询、事务提交回滚、FileStorage、显式关联、schema 迁移）；`test-jit` 在 Ubuntu 上全部测试与全球化开关探针全绿 |
| 可直接打开原版 LiteDB v5 数据文件并通过读写验证 | **已完成** | `DiskCompatibilityTests`：上游 `LiteDB` 5.0.21 写入 50 条含嵌套/集合/字典/枚举 POCO 文件与索引，`NanoCollection<T>` 读/查/改/插，再由上游重新打开验证通过；另验证带密码加密库双向互读互写（`Encrypted_Upstream_File_Can_Be_Opened_By_NanoDb`） |
| 差分测试全绿 | **已完成** | `LiteDB.AOT.Differential` 4/4 通过：110+ 字符串表达式结果/类型/`Source`/`IsScalar` 与上游逐条一致；随机索引查询、分页排序一致；磁盘与加密互通一致 |
| 崩溃恢复测试全绿 | **已完成** | `LiteDB.AOT.CrashRecovery` 连续多次运行 16/16 通过：SIGKILL 进程崩溃恢复、2000 文档跨 WAL/数据文件恢复、3 进程 SharedEngine 并发插入、1 写 4/8 读并发、模拟磁盘写失败、AutoRebuild、撕裂 WAL 尾截断、显式 Rebuild |
| 运行时实体路径与表达式路径零反射、零动态代码 | **已完成** | 无 `BsonMapper`/`EntityMapper`/`Reflection`；表达式求值无 `Expression.Compile`、无 `MethodInfo.Invoke`、无 `System.Linq.Expressions`；Smoke 输出 `RuntimeFeature.IsDynamicCodeSupported=False` 下完整通过 |
| 不支持类型在编译期报错，诊断信息清晰 | **已完成** | 增量源生成器 `NANODB001`–`NANODB009` 全部为 Error 级诊断，`LiteDB.AOT.Generators.Tests` 26/26 覆盖测试通过（含 `object`、接口、非 string 键字典、缺 `[Id]`、未 `partial`、无效索引字段、init/只读 `[Id]`、循环实体图、索引名碰撞） |
| LICENSE 与衍生声明完备 | **已完成** | `LICENSE` 同时包含原作者 Mauricio David 与本项目版权；保留 `LICENSE-LiteDB`；`NOTICE.md` 与 `README.md` 显著声明“LiteDB 独立衍生实现，非官方版本” |
| 文档齐备：DESIGN / PROBE_REPORT / SUPPORT_MATRIX / PERFORMANCE_PLAN / COMPARISON_MATRIX / BENCHMARK_REPORT / 迁移指南 | **已完成** | `docs/` 下全部齐备，另附 `ARCHITECTURE_DIFF.md`、`CRASH_RECOVERY_NOTES.md`、`ACCEPTANCE_CHECKLIST.md` 及 `docs/probe-artifacts/` 原始探针日志 |
| NuGet 包 ID 为 NanoDB 且可被外部 AOT 项目正常引用 | **已按用户决定改为 LiteDB.AOT 并完成验证** | `NanoDb` 已被第三方占用，用户指示改用 `LiteDB.AOT`（NuGet 未注册，可用）。生成器打包在 `analyzers/dotnet/cs`，已实测外部独立项目 `PackageReference LiteDB.AOT` 后 `PublishAot` 零告警发布并输出 `EXTERNAL_PKG_AOT_OK id=1`。**尚未发布到 nuget.org**（未收到发布授权/密钥） |
| 性能报告包含 NanoDB / LiteDB / SQLite 对比，原始数据与环境信息可复现 | **已完成（10k 档实测）** | `docs/BENCHMARK_REPORT.md` 含 JIT/AOT、balanced/durable、生成/反射/manual/bson-only 各组合结果及未达标项分析；`benchmarks/results/raw/` 192 个原始 JSON + `versions.lock.json` + `run_matrix.py` 可复现。100k/1M 规模与 1KB/8KB 文档档位未在本轮耗时预算内运行，已明确标注 |
| nightly 性能回归门禁已建立 | **未启用（脚本已修好，待真实 runner 上 bootstrap）** | v0.1.2 核实：原 workflow `runs-on: self-hosted` 无 runner 从未运行、`contents: write` 权限过宽、只跑微基准；且 `benchmarks/check_regression.py` 解析不了 `summary.json` 的 `cells` 结构，永远匹配 0 条却打印 PASSED。现：脚本支持 `cells`、0 条匹配直接失败、机器不一致 (os/arch/cpu) 退出码 3 拒绝对比；提交本机 macOS arm64 基线 `benchmarks/results/baseline.json`（150 单元格匹配，实跑 PASSED）；workflow 改为 `ubuntu-latest` + `contents: read` + 跑 `run_matrix.py` 全对比矩阵 + `check_regression.py`，并改为仅 `workflow_dispatch`（头部注释写明需在真实 runner 上 `--bootstrap` 后才能称已启用）。**因此本项不算"已建立"**。详见 `docs/REVIEW-2026-12-24-R2.md` §3 ENG-1 |


## v0.1.1 审阅修复后复验

- 审阅发现的门面缺陷（FileStorage 删除分块键、decimal/double 谓词字面量、NanoFind Count/Any 分页、NanoQuery.And/Or 参数隔离、`Query.Between/In` 重名解析）全部修复并新增 `tests/LiteDB.AOT.Tests/FacadeRegressionTests.cs`（7 个用例）；详见 `docs/REVIEW-2026-12-24.md`。
- 全量测试：**50/50 通过**（`LiteDB.AOT.Tests` 18、`Generators.Tests` 12、`Differential` 4、`CrashRecovery` 16）。
- 严格 NativeAOT Smoke（osx-arm64，`IlcTreatWarningsAsErrors=true`）：0 IL 警告、`SMOKE_AOT_PASS`。
- GitHub Actions Run `51386631775`（commit `93b4171`）：`test-jit`、`linux-x64`、`win-x64` AOT 已通过；`osx-arm64` job 当次因 GitHub 托管 macOS runner 排队（15 分钟容量限制，前一次 AB875FE 同一 run 被 cancelled 即此原因）未在等待窗口内完成，macOS 平台 AOT 由本机 osx-arm64 实测与 Run `51380173873` 覆盖。

## v0.1.2（第二轮审阅）修复后复验

- 逐项核对与修复记录见 `docs/REVIEW-2026-12-24-R2.md`（P0-1~P0-4、P1-1~P1-12、ENG-1/2/4/5 已修；ENG-3 部分；PERF-1..4 与 BLOCK-1 未做/待确认）。
- 全量测试：**95/95 通过**（`LiteDB.AOT.Tests` 49、`Generators.Tests` 26、`Differential` 4、`CrashRecovery` 16）。
- 严格 NativeAOT Smoke（osx-arm64，`IlcTreatWarningsAsErrors=true -p:TrimmerSingleWarn=false`）：0 IL 警告、`SMOKE_AOT_PASS`。
- 消费方 nullable 验证：`<Nullable>enable</Nullable> + <TreatWarningsAsErrors>true</TreatWarningsAsErrors>` 的独立项目编译 0 警告（实体含 `string?` 成员、`FindById` 返回 `T?`）。
- 发布破坏性变更（`NANODB007` init-only Id、null 语义、string 主键）：见 `docs/MIGRATION.md` §3 与 README 顶部提示；`PackageVersion` 0.1.1 → 0.1.2，**未推送 NuGet**（BLOCK-1 待用户书面确认包名）。
