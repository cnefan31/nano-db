# <img src="icon_64x64.png" width="36" align="left"> PicoDB

一个原生支持 **.NET Native AOT** 的纯托管嵌入式文档数据库，基于 **LiteDB v5.0.21（MIT）** 独立衍生实现。

- **包 ID / 程序集名 / 根命名空间**：`PicoDB`（命名沿革：原设计稿 `NanoDB` → NuGet 上 `NanoDb` 被第三方占用 → `LiteDB.AOT` → 经用户确认定名 **`PicoDB`**，避免与上游 LiteDB 名称混淆）
- **保留存储引擎与磁盘格式**：直接读写原版 LiteDB v5 数据文件（含主键索引、WAL、加密数据库）
- **编译期源生成映射**：Roslyn `IIncrementalGenerator` 产出 `IBsonConverter<T>`、`EntitySchema<T>`、`Fields` 字段常量，运行时零反射、零 `BsonMapper`
- **AST 表达式解释器 + 静态函数表**：彻底移除 `Expression.Compile`、`MethodInfo.Invoke`、`Reflection.Emit` 与运行时 `System.Linq.Expressions` 依赖
- **类型化门面 API**：`PicoDatabase` / `PicoCollection<T>`，支持字符串谓词与字段常量谓词构造器两档查询

> 声明：本项目为 LiteDB 的独立衍生实现，非 LiteDB 官方版本。许可证见 [LICENSE](LICENSE) 与 [NOTICE.md](NOTICE.md)。

**v0.1.6（NuGet 包图标更换为 PicoDB 专属图标）**

- 替换 `icon_64x64.png`：不再沿用上游 LiteDB 原版 logo，改为深靛蓝圆角底 + 三层数据盘 + 金色闪电（Native AOT）的独立图标（128×128）。无 API 与行为变更。
- 上一版本 v0.1.5 包含 issue #1 修正：

- 档位 2 的 `field` 实参（`Query.Eq("OwnerType", …)`、`OrderBy`、`EnsureIndex(field)`）现在支持 **C# 属性名**：生成器把「属性路径 → BSON 路径」写进 `EntitySchema<T>.FieldMap`，`PicoCollection<T>` 在交出表达式前做精确匹配翻译（`$.OwnerType` → `$.owner_type`，含 `Child.Label` 这类嵌路径），重写结果与索引表达式字面相同，索引照常命中。
- 新诊断 **`PICODB011`（Warning）**：`Query.*` / `OrderBy` 的 `field` 写成字符串字面量属性名时提示改用 `XxxFields.OwnerType` 常量。
- 边界：`PicoBsonCollection` 与档位 1 字符串表达式（`Find("$.OwnerType = 'bug'")`）**不翻译**，保持纯 BSON/JSON 路径语义（与上游 LiteDB 一致）；`PicoQuery.From(...)`（带参数占位符的字符串）也不翻译。

**v0.1.4 第三轮审查（R3）修正**

- 循环实体图检测覆盖**任意 back-edge**（不再只挡经过根实体的环）：`Root{Child Child}` + `Child{Child Next}`、`Root{A A}`+`A{B B}`+`B{A A}`、经 `List<T>`/`Dictionary` 的嵌套环都会报 `PICODB008`（消息带环路径）；非环菱形图仍通过。
- 事务提交失败改为**受控回滚**：`Commit()` 中途抛异常 → 恢复 header、归还页 buffer、`Aborted`、重抛；显式 `Dispose()` 逐资源 best-effort 并聚合上报（`AggregateException`），只有终结器路径吞异常记日志。与上游 LiteDB 5.0.21 同场景的差异已实测并记录（上游会向后续读者暴露未提交数据）。
- 可空性契约：`Nullable=enable` 项目里 `string Name`（非空注解）缺失字段读回 `""`、集合读回空集合，`string? Name` 仍读回 `null`；NRT 关闭的项目保持原行为。详见 [docs/SUPPORT_MATRIX.md](docs/SUPPORT_MATRIX.md) §2.1。
- 「BSON 类型不符」对嵌套对象 / `List<T>` / `T[]` / `Dictionary` / `byte[]` / `string` 统一按「缺失」处理（此前集合返回空集合、对象返回 null，不一致）。
- `PicoBsonCollection.Find` 的 `skip`/`take` 改 `int?`，与 typed 路径分页语义一致（`Skip(0)`/`Take(0)` 可重置）；`ToLiteral` 与 `FromDateTimeOffset` 统一走 `NormalizeDateTime`。
- 新诊断 **`PICODB010`**（setter 不可访问，以前误报 `PICODB002`）。
- 全部修正记录：[docs/REVIEW-2026-12-25-R3.md](docs/REVIEW-2026-12-25-R3.md)；引擎改动审计 [docs/ARCHITECTURE_DIFF.md](docs/ARCHITECTURE_DIFF.md) §2 已如实更新为 **3 处**。

**v0.1.3 更名（破坏性，请先看 [docs/MIGRATION.md](docs/MIGRATION.md) §4）**

- 包 ID / 程序集名 / 根命名空间：`LiteDB.AOT` → **`PicoDB`**；`LiteDB.AOT.Engine` → `PicoDB.Engine`。
- 公开类型同步更名：`NanoDatabase` → `PicoDatabase`、`NanoCollection<T>` → `PicoCollection<T>`、`NanoFind<T>` → `PicoFind<T>`、`NanoQuery` → `PicoQuery`、`NanoFileStorage` → `PicoFileStorage`、`NanoFileInfo` → `PicoFileInfo`、`NanoBsonCollection` → `PicoBsonCollection`、`LiteEngine` → `PicoEngine`、`ILiteEngine` → `IPicoEngine`、`LiteException` → `PicoException`。
- 编译期诊断 ID：`NANODB001-009` → **`PICODB001-009`**（v0.1.4 起新增 `PICODB010`，v0.1.5 起新增 `PICODB011`）；生成器 hint 名 `*.PicoDB.g.cs`。
- 项目/目录/解决方案：`src/PicoDB*`、`tests/PicoDB.*`、`benchmarks/PicoDB.*`、`samples/PicoDB.SmokeAot`、`PicoDB.slnx`。
- 未改：上游 LiteDB 的引用（NuGet 包 `LiteDB` 5.0.21、`LICENSE-LiteDB`、`NOTICE.md` 的衍生声明）、Git 仓库名 `nano-db`、以及 `PicoDB-Review-2026-12-24.md` 这份审阅输入原文（保留 `LiteDB.AOT` 字样作为当时证据）。

**v0.1.2 映射层修正（破坏性变更，请先看 [docs/MIGRATION.md](docs/MIGRATION.md)）**

- `[Id]` 必须是可写属性：`{ get; init; }` / 只读 `[Id]` 现在编译期报 `PICODB007`（以前是静默空实现，插入后实体 `Id` 不回写）。
- null 语义修正：引用类型成员为 `null` 时字段不写入、读回是 CLR `null`（不再返回 `new T()` / 空集合 / `""`）；`""` 存成空字符串。
- `string` 主键不参与自增，未赋值 `Insert` 抛 `ArgumentException`；自引用 / 循环实体图报 `PICODB008`（v0.1.4 起覆盖任意嵌套环）；`get`-only 计算属性自动跳过不再报错。
- 详细策略见 [docs/SUPPORT_MATRIX.md](docs/SUPPORT_MATRIX.md) 与 [docs/REVIEW-2026-12-24-R2.md](docs/REVIEW-2026-12-24-R2.md)。

---

## 快速开始（Native AOT）

```bash
dotnet add package PicoDB --version 0.1.6
```

> 已发布到 nuget.org：**`PicoDB` 0.1.6**、**`PicoDB.Compat` 0.1.6**（可选 JIT LINQ 桥接）。
> 发布走 nuget.org 受信任发布（OIDC 临时 API Key），流程见 [docs/PUBLISHING.md](docs/PUBLISHING.md)。

```csharp
using PicoDB;

[Entity("users")]
[Index("Age")]
public partial class User
{
    [Id] public int Id { get; set; }
    public string Name { get; set; } = "";
    public int Age { get; set; }
    [Ignore] public string? Cache { get; set; }
}

using var db = new PicoDatabase("app.db");
var users = db.Collection(UserSchema.Instance); // 自动 EnsureIndex 来自 [Index] 声明

users.Insert(new User { Name = "Tom", Age = 20 });

// 档位 1：字符串表达式（兼容 LiteDB 语法）
var a = users.Find("$.Age > 18").ToList();

// 档位 2：字段常量 + 谓词构造器（主推，支持链式排序分页）
var list = users.Find(Query.Gt(UserFields.Age, 18))
                .OrderBy(UserFields.Name)
                .Skip(0)
                .Take(50)
                .ToList();
```

**字段名怎么传（issue #1）**：`Query.*` / `OrderBy` 的 `field` 推荐直接用生成的 `XxxFields.*` 常量（值就是 BSON 字段名）。
如果实体用了 `[Field("owner_type")]` 而你把 C# 属性名 `"OwnerType"` 传给了 `PicoCollection<T>` 的 `Query.Eq("OwnerType", "bug")`，
**它会按生成器写进 `EntitySchema.FieldMap` 的映射自动翻译成 `$.owner_type`**（同样适用于嵌套的 `"Child.Label"`、`OrderBy`、`EnsureIndex(field)`），
索引照常命中。但这类字面量会得到编译期警告 **`PICODB011`**（建议改用常量），因为在没有 schema 的 `PicoBsonCollection` 和档位 1 字符串表达式
（`Find("$.OwnerType = 'bug'")`）里字段名**不做翻译**，只认 BSON 字段名 —— 与上游 LiteDB 的 JSON 路径语义保持一致。

`.csproj`（或 `dotnet publish` 参数）：

```xml
<PropertyGroup>
  <TargetFramework>net10.0</TargetFramework>
  <PublishAot>true</PublishAot>
  <IlcTreatWarningsAsErrors>true</IlcTreatWarningsAsErrors>
  <TrimmerSingleWarn>false</TrimmerSingleWarn>
</PropertyGroup>
```

---

## 仓库结构

```
src/
  PicoDB              # 主包：保留引擎 + BSON + AST 表达式 + 门面 + 映射契约
  PicoDB.Generators   # IIncrementalGenerator（打包至 analyzers/dotnet/cs）+ PICODB001-011 诊断
  PicoDB.Compat       # 可选 JIT LINQ-to-Objects 桥接（不进入核心 AOT 包）
tests/
  PicoDB.Tests              # 核心功能与类型矩阵单测
  PicoDB.Generators.Tests   # 生成器编译期诊断测试
  PicoDB.Differential       # 与上游 LiteDB 5.0.21 差分 + 磁盘/加密互通测试
  PicoDB.CrashRecovery      # WAL / SIGKILL 崩溃恢复 / 事务回滚 / 并发测试
samples/
  PicoDB.SmokeAot         # PublishAot=true（零 IL 警告即错误）全场景 smoke，CI 必跑
  PicoDB.RestServer       # NanoHttp.Server + PicoDB 的 REST 示例（NativeAOT + hey 读写压测，见 docs/REST_SERVER_BENCHMARK.md）
benchmarks/               # 微基准与 LiteDB / SQLite 端到端对比（10k 矩阵：run_matrix.py；规模/文档大小/并发：run_scale.py）
docs/                     # DESIGN、PROBE_REPORT、SUPPORT_MATRIX、MIGRATION、性能报告等
```

## 构建与测试

```bash
# 运行全部 JIT 测试
dotnet test tests/PicoDB.Tests -c Release
dotnet test tests/PicoDB.Generators.Tests -c Release
dotnet test tests/PicoDB.Differential -c Release
dotnet test tests/PicoDB.CrashRecovery -c Release

# 严格 Native AOT 发布并实际执行 smoke
# 注意：必须用「本机」的 RID（osx-arm64 / linux-x64 / win-x64）；跨操作系统交叉 AOT 发布不受支持。
# 一键脚本（自动取 RID、发布到 ./artifacts/smoke-aot 并执行）：
./samples/PicoDB.SmokeAot/publish-aot.sh          # Windows: bash samples/PicoDB.SmokeAot/publish-aot.sh win-x64

# 等价的显式命令：
RID=$(dotnet --info | awk '/RID:/ {print $2}')
dotnet publish samples/PicoDB.SmokeAot -c Release -r $RID \
  -p:PublishAot=true -p:TrimmerSingleWarn=false -p:IlcTreatWarningsAsErrors=true \
  -o ./artifacts/smoke-aot
./artifacts/smoke-aot/PicoDB.SmokeAot   # Windows 为 PicoDB.SmokeAot.exe
```

### AOT 产物在哪里 & 常见"无法执行"原因

| 情况 | 说明 / 解决 |
|---|---|
| 不加 `-o` 直接 `dotnet publish samples/PicoDB.SmokeAot -c Release -r osx-arm64` | 产物在 `samples/PicoDB.SmokeAot/bin/Release/net10.0/osx-arm64/publish/PicoDB.SmokeAot`（中间目录 `.../osx-arm64/native/PicoDB.SmokeAot` 同样是可执行的原生二进制）。**不存在** `bin/Release/net10.0/publish/` 这个目录 |
| 只做了 `dotnet build`（加了 `-r osx-arm64`） | `bin/Release/net10.0/osx-arm64/PicoDB.SmokeAot` 是 apphost（需本机 dotnet 运行时，仍能跑但并非 AOT 原生码）；不带 `-r` 的 build 只有 `PicoDB.SmokeAot.dll`，没有原生可执行文件 |
| 在 Finder 里双击 | 裸 Mach-O 命令行程序不是 `.app` bundle，双击报 `No application knows how to open ...`。请在终端里 `./PicoDB.SmokeAot`，或 `open -a Terminal <路径>` |
| `dotnet ./PicoDB.SmokeAot` | AOT 产物是原生可执行文件，不是 IL dll，不能交给 `dotnet` 启动；直接 `./PicoDB.SmokeAot` |
| 交叉 RID | 在 macOS 上 `-r win-x64` 会报 `Cross-OS native compilation is not supported`，`-r linux-x64` 会因缺 `llvm-objcopy` 失败。请用本机 RID，其他平台交给 GitHub Actions 三平台 CI |
| 拷贝/压缩包传送后无法执行 | 可执行位丢失时 `chmod +x PicoDB.SmokeAot`；从网络下载带 quarantine 时 `xattr -d com.apple.quarantine PicoDB.SmokeAot`（本仓库构建产物不带 quarantine，实测可直接运行） |
| 目录里同时存在多个构建产物 | `bin/` 下可能残留之前 JIT build 的 apphost 或 `native/` 中间文件；判断原生 AOT 产物：`file PicoDB.SmokeAot` 显示 `Mach-O 64-bit executable arm64`，运行首行会打印 `RuntimeFeature.IsDynamicCodeSupported=False` |

## 文档导航

- 原始设计稿（v0.4）：[docs/PicoDB-Design-AOT.md](docs/PicoDB-Design-AOT.md) / 附命名调整说明的镜像 [docs/DESIGN.md](docs/DESIGN.md)
- 更名记录（`LiteDB.AOT` → `PicoDB`，v0.1.3）：[docs/MIGRATION.md](docs/MIGRATION.md) §4
- 发布流程（NuGet 受信任发布 / OIDC / dry-run / 验证步骤）：[docs/PUBLISHING.md](docs/PUBLISHING.md)
- 存储引擎 diff 与合规审计：[docs/ARCHITECTURE_DIFF.md](docs/ARCHITECTURE_DIFF.md)
- 崩溃恢复测试说明：[docs/CRASH_RECOVERY_NOTES.md](docs/CRASH_RECOVERY_NOTES.md)
- 最终验收清单核对：[docs/ACCEPTANCE_CHECKLIST.md](docs/ACCEPTANCE_CHECKLIST.md)
- M0 AOT 探针报告（含证据与行号）：[docs/PROBE_REPORT.md](docs/PROBE_REPORT.md)
- 类型支持矩阵与编译期诊断：[docs/SUPPORT_MATRIX.md](docs/SUPPORT_MATRIX.md)
- 从 LiteDB 迁移指南：[docs/MIGRATION.md](docs/MIGRATION.md)
- 存储引擎 diff 与合规说明：[docs/ARCHITECTURE_DIFF.md](docs/ARCHITECTURE_DIFF.md)
- 性能与对比报告：[docs/BENCHMARK_REPORT.md](docs/BENCHMARK_REPORT.md)（10k 档矩阵 + 微基准 + AOT 体积/冷启动）、[docs/SCALE_BENCHMARK_REPORT.md](docs/SCALE_BENCHMARK_REPORT.md)（100k/1M 规模、1KB/8KB 文档、1 writer + N readers 并发）
