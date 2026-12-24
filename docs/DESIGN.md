> **实施命名调整说明（用户确认）**：本文件为原始 v0.4 设计稿 `NanoDB-Design-AOT.md` 的镜像副本（正文按当前名称 `PicoDB` 记录）。
> 命名沿革：设计稿原名 `NanoDB` → NuGet 上 `NanoDb` 已被 ZenProgramming.it 占用（版本 1.0.2 / 1.0.3，触发原设计红线 #9「NuGet ID 冲突需用户决定」）
> → 用户先指示改用 `LiteDB.AOT`（v0.1.0–v0.1.2 已交付的包 ID）→ 审阅指出 `LiteDB.AOT` 易被误认为官方 LiteDB 出品（BLOCK-1）
> → 用户 2026-12-24 指示最终定为 **`PicoDB`**（v0.1.3 全量更名）。
> 实际交付映射关系：
> - NuGet 包 ID / 程序集名 / 根命名空间：`PicoDB`（引擎内部命名空间为 `PicoDB.Engine`，引擎类型 `PicoEngine` / `IPicoEngine` / `PicoException` 同样更名）。
> - 主包目录：`src/PicoDB`；生成器：`src/PicoDB.Generators`（打包在 `PicoDB` 的 `analyzers/dotnet/cs` 中）；可选 JIT 兼容包：`src/PicoDB.Compat`。
> - 门面主类型随更名：`PicoDatabase` / `PicoCollection<T>` / `PicoFind<T>` / `PicoQuery` / `PicoFileStorage` / `PicoFileInfo` / `PicoBsonCollection`（另有设计稿既有类型 `EntitySchema<T>` / `IBsonConverter<T>` / `IndexDefinition`）。
> - 编译期诊断 ID：`PICODB001`–`PICODB009`。
> - 测试与样例项目目录：`tests/PicoDB.*`、`samples/PicoDB.SmokeAot`、`benchmarks/PicoDB.*`，解决方案 `PicoDB.slnx`。
> - GitHub 仓库仍为 `https://github.com/cnefan31/nano-db`。
> - 完整更名清单见 `docs/MIGRATION.md` §4。

# PicoDB — AOT 原生嵌入式文档数据库设计与实施规格书

项目 / 包名：PicoDB
根命名空间：PicoDB
文档版本：v0.4
日期：2026-12-23
状态：可执行设计稿
用途：交付给编码 AGENT 作为实施依据
基础来源：基于 LiteDB 源码重构，保持独立衍生实现身份

---

## 0. AGENT 执行须知（红线，优先级最高）

以下约束优先于本文档其余任何内容。违反即视为任务失败。

1. **禁止重写存储引擎。** 页存储、WAL、事务、锁服务、索引跳表、BSON 序列化必须原样保留。仅在发现明确 bug 且通过差分测试验证后才允许改动，并单独记录。
2. **禁止改动磁盘文件格式。** 目标是能直接打开现有 LiteDB v5 数据文件。
3. **禁止在实体路径与表达式路径引入动态代码。** 不得出现 `Expression.Compile`、`Reflection.Emit`、`MethodInfo.Invoke`、`Activator.CreateInstance`、`Type.GetType(string)`。
4. **禁止使用 `BsonMapper` / `BsonMapper.Global`。** 映射一律走源生成器。
5. **不要臆断 LiteDB 内部实现。** 凡本文档标注「须核实」之处，必须先读源码或做探针实验确认，并在报告中写明结论与证据（文件路径 + 行号）。
6. **每个里程碑结束必须完成 AOT 发布并实际运行产物。** 仅在 JIT 下跑通单元测试不算通过。
7. **IL2xxx / IL3xxx 警告视为错误。** 不得用 `#pragma` 或 `SuppressTrimAnalysisWarnings` 掩盖。
8. **M0 完成后必须暂停并输出探针报告，等待确认后再进入 M1。**
9. **包名固定为 PicoDB。** 若 NuGet ID 冲突或不可用，暂停汇报，由用户决定，不得擅自改名。
10. **性能对比必须诚实。** 不得通过关闭持久化、禁用索引、挑选最好成绩、混淆 JIT/AOT 或不对齐 durability profile 来制造优势。所有对比必须标注运行模式、持久化级别、映射方式与原始数据。

---

## 1. 目标与非目标

### 1.1 目标

- 提供名为 PicoDB 的纯托管、无 native 依赖嵌入式文档数据库。
- 完整支持 .NET Native AOT，AOT 产物可运行全部核心功能。
- 库自身零 IL2xxx / IL3xxx 裁剪与 AOT 分析器警告。
- POCO 映射由源生成器在编译期完成，运行时零反射。
- 保持与 LiteDB v5 磁盘文件格式兼容（须实测验证）。
- 不支持的用法在编译期报错，而非运行时崩溃。
- 提供可复现的性能测试，并与同类型嵌入式实现进行公平对比。

### 1.2 非目标

- 不承诺兼容 LiteDB 公开 API。
- 不提供运行时 `IQueryable` / LINQ 表达式树查询。
- 不支持 `object` 字段、运行时多态集合、字符串转类型的动态解析。
- 不实现动态代理式懒加载。
- 不重写存储引擎。
- 不做营销式跑分；性能报告必须可复现、可审计。

---

## 2. 背景与 AOT 障碍分析

LiteDB 的 AOT 障碍集中在上层，存储引擎基本安全。

| 问题类别 | 位置 | 处理方式 |
|---|---|---|
| 应用侧反射 | POCO 属性读写、构造、字段名发现 | 源生成器 |
| 库内部反射 | `BsonMapper` / `EntityMapper` / `Reflection` | 删除并替换 |
| 库内部反射调用 | 表达式内置函数的 `MethodInfo.Invoke`（须核实） | 静态函数分派表 |
| 库内部动态编译 | `Expression.Compile`（须核实） | AST 解释器替代 |
| 编译期不可知语义 | `object`、多态、动态类型名 | 设计禁止 + 编译期诊断 |
| 环境行为差异 | `InvariantGlobalization` 影响 `Collation` 排序 | 配置约定 + 专项测试 |

---

## 3. 总体策略

**保引擎、换上层、重写表达式求值、不动磁盘格式。**

AOT 改造改的是代码路径，不是数据格式。引擎 diff 最小化，便于后续 cherry-pick 上游修复。

### 3.1 模块处理清单

| 模块 | 处理 |
|---|---|
| 页存储 / WAL / 事务 / 锁 / 索引跳表 / `BsonValue` / `BsonDocument` / `ObjectId` / `Collation` / BSON 序列化 | 原样保留 |
| `BsonMapper` / `EntityMapper` / `Reflection` | 删除，替换为源生成映射 |
| `LiteCollection<T>` / `LiteQueryable<T>` / LINQ Visitor | 重写实现 |
| `BsonExpression` 求值后端 | 重写为 AST 解释器 + 静态分派 |
| `Include` / 懒加载 `ILazy<T>` | 移除，改显式关联查询 |
| 磁盘文件格式 | 不动 |

---

## 4. 架构分层

```
应用代码（[Entity] 标注的 POCO）
  ↓
源生成器（编译期）→ Converter / Schema / 字段常量 / 索引元数据
  ↓
类型化 API 层（PicoDB）→ PicoDatabase / PicoCollection<T> / Query Builder
  ↓
表达式层（重写）→ Parser → AST → 解释求值 + 静态函数表
  ↓
存储引擎（保留）→ PicoEngine / 页存储 / WAL / 索引 / 事务
  ↓
单文件数据库
```

---

## 5. 详细设计

### 5.1 映射层契约

运行时只允许 `BsonDocument` 进出引擎。

```csharp
public interface IBsonConverter<T>
{
    void Write(T value, BsonDocument doc);
    T Read(BsonDocument doc);
}

public sealed class EntitySchema<T>
{
    public required string Collection { get; init; }
    public required IBsonConverter<T> Converter { get; init; }
    public required Func<T, BsonValue> GetId { get; init; }
    public required Action<T, BsonValue> SetId { get; init; }
    public IndexDefinition[] Indexes { get; init; } = [];
}
```

### 5.2 用户侧写法

```csharp
[Entity("users")]
public partial class User
{
    [Id] public int Id { get; init; }
    public string Name { get; set; } = "";
    public int Age { get; set; }
    public DateTime CreatedAt { get; set; }
    [Ignore] public string? RuntimeCache { get; set; }
}
```

### 5.3 生成器产出（示意）

```csharp
file sealed class UserConverter : IBsonConverter<User>
{
    public void Write(User v, BsonDocument d)
    {
        d["Id"] = v.Id;
        d["Name"] = v.Name;
        d["Age"] = v.Age;
        d["CreatedAt"] = v.CreatedAt;
    }

    public User Read(BsonDocument d) => new()
    {
        Id        = d.TryGetValue("Id", out var a) ? a.AsInt32 : 0,
        Name      = d.TryGetValue("Name", out var b) && !b.IsNull ? b.AsString : "",
        Age       = d.TryGetValue("Age", out var c) ? c.AsInt32 : 0,
        CreatedAt = d.TryGetValue("CreatedAt", out var e) ? e.AsDateTime : default,
    };
}

public static class UserSchema
{
    public static readonly EntitySchema<User> Instance = new()
    {
        Collection = "users",
        Converter  = new UserConverter(),
        GetId      = static x => x.Id,
        SetId      = static (x, v) => x.Id = v.AsInt32,
    };
}

public static class UserFields
{
    public const string Name = "Name";
    public const string Age  = "Age";
}
```

`init` 属性通过对象初始化器赋值，无需反射。

### 5.4 支持类型矩阵

| 类别 | 支持 |
|---|---|
| 基元 | `bool` `int` `long` `double` `decimal` `string` `byte[]` |
| 常用值类型 | `DateTime` `DateTimeOffset` `Guid` `TimeSpan` `ObjectId` 枚举 `Nullable<T>` |
| 集合 | `T[]` `List<T>` `Dictionary<string,T>`（键限 string） |
| 复合 | 嵌套 `[Entity]` 类型、`record`、`init` 属性 |
| 不支持 | `object`、接口/抽象类型字段、运行时多态、非 string 键字典、动态类型名 |

不支持项一律编译期报错，不得静默跳过。

### 5.5 编译期诊断

| ID | 触发条件 |
|---|---|
| PICODB001 | 实体缺少可访问的构造路径 |
| PICODB002 | 字段类型不受支持（如 `object`、接口） |
| PICODB003 | 缺少 `[Id]` 或 Id 类型不受支持 |
| PICODB004 | 字段名冲突或重复 |
| PICODB005 | 实体未声明 `partial` |
| PICODB006 | 索引引用了不存在或被忽略的字段 |

### 5.6 表达式层：AST 解释器 + 静态分派

将求值后端改为手写 AST 求值，移除运行时 `System.Linq.Expressions` 依赖。字符串解析器可保留，只换求值后端。

```csharp
internal abstract class ExprNode
{
    public abstract BsonValue Eval(EvalContext ctx);
}

internal sealed class CallNode : ExprNode
{
    public string Name = "";
    public ExprNode[] Args = [];

    public override BsonValue Eval(EvalContext ctx)
        => FunctionTable.Invoke(Name, EvalArgs(ctx));
}

internal static class FunctionTable
{
    private static readonly Dictionary<string, Func<BsonValue[], BsonValue>> Map =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["UPPER"]  = static a => a[0].AsString.ToUpperInvariant(),
            ["LOWER"]  = static a => a[0].AsString.ToLowerInvariant(),
            ["LENGTH"] = static a => a[0].AsString.Length,
            // 其余内置函数照搬原语义
        };

    public static BsonValue Invoke(string name, BsonValue[] args)
        => Map.TryGetValue(name, out var f)
            ? f(args)
            : throw new NotSupportedException(name);
}
```

收益：消除 `Reflection.Emit` 与 AOT 解释器回退；消除 `MethodInfo.Invoke`，无需保留描述符；产物更小、启动更快；字符串查询语法保持兼容。

关键约束：类型 coercion、null 处理、`Collation` 比较规则必须与原版逐条对齐。索引键提取与查询必须共用同一求值器。

### 5.7 查询 API 三档

| 档位 | 形式 | 阶段 |
|---|---|---|
| 1 | 字符串表达式 `"$.Age > 18"` | MVP |
| 2 | 字段常量 + 谓词构造器 `Query.Gt(UserFields.Age, 18)` | 主推 |
| 3 | 源生成器编译期翻译 `x => x.Age > 18` | v2 |

AOT 核心包不提供运行时 `IQueryable`。JIT 兼容需求另出 `PicoDB.Compat` 包。

### 5.8 门面 API 草案

```csharp
using var db = new PicoDatabase("app.db");
var users = db.Collection(UserSchema.Instance);

users.Insert(new User { Name = "Tom", Age = 20 });

var list = users.Find(Query.Gt(UserFields.Age, 18))
                .OrderBy(UserFields.Name)
                .Skip(0).Take(50)
                .ToList();
```

`PicoCollection<T>` 是引擎之上的薄封装，POCO ↔ `BsonDocument` 转换全部由生成的 converter 完成。引擎 API 签名以实际锁定版本为准。

### 5.9 关联与 Include

移除动态代理懒加载。替代方案：显式二次查询（推荐）；或生成的 join 计划，编译期已知关联键，运行时批量取回后装配。

### 5.10 索引与迁移

- 索引定义由生成器随 schema 产出，字段名来自常量。
- 提供显式 `EnsureIndex` API，表达式走新求值器。
- schema 版本化：记录实体版本，提供字段增删/重命名迁移钩子。

### 5.11 FileStorage

保留基于引擎集合的文件存储能力，按新门面重新实现，不引入反射。

---

## 6. AOT 与裁剪合规

```xml
<PropertyGroup>
  <TargetFramework>net10.0</TargetFramework>
  <IsAotCompatible>true</IsAotCompatible>
  <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
  <WarningsAsErrors>$(WarningsAsErrors);IL2026;IL3050</WarningsAsErrors>
</PropertyGroup>
```

- 目标是不需要任何保留描述符文件。若某处确实无法静态化，必须以 `ILLink.Descriptors.xml` 显式根住并在文档记录理由。
- CI 发布参数：`-p:PublishAot=true -p:TrimmerSingleWarn=false -p:IlcTreatWarningsAsErrors=true`。

---

## 7. 兼容性承诺

| 项 | 承诺 |
|---|---|
| 磁盘文件格式 | 目标兼容 LiteDB v5（须实测验证） |
| 字符串表达式语法 | 保持兼容 |
| 公开 API | 不承诺兼容，提供迁移指南 |
| 自定义 `BsonMapper` 用法 | 不支持，需改用生成器 |

---

## 8. 仓库结构

```
src/
  PicoDB                  // 主包：引擎 + 契约 + 类型化 API，IsAotCompatible=true
  PicoDB.Generators       // netstandard2.0 增量源生成器，随 PicoDB 打包
  PicoDB.Compat           // 可选：JIT 场景兼容层，独立包
tests/
  PicoDB.Tests            // 常规 JIT 全量功能
  PicoDB.Differential     // 与原版 LiteDB 结果比对
  PicoDB.CrashRecovery    // WAL / checkpoint / 并发 / 损坏恢复
benchmarks/
  PicoDB.Benchmarks       // 微基准：映射、表达式求值、函数分派
  PicoDB.Comparison       // 端到端对比：PicoDB / LiteDB / SQLite
  PicoDB.AotHarness       // PublishAot=true 的独立性能 harness
  versions.lock.json      // 所有对比实现的精确版本
  results/                // 原始结果、环境信息、生成报告
samples/
  PicoDB.SmokeAot         // PublishAot=true，CI 必须发布并运行成功
docs/
  DESIGN.md               // 本文档
  PROBE_REPORT.md         // M0 探针报告
  SUPPORT_MATRIX.md       // 支持类型与不支持项
  PERFORMANCE_PLAN.md     // 性能测试计划
  COMPARISON_MATRIX.md    // 对比实现与公平性约束
  BENCHMARK_REPORT.md     // 性能与对比报告
```

生成器以 `IIncrementalGenerator` 实现，打包时 dll 置于 PicoDB 包的 `analyzers/dotnet/cs`。

---

## 9. 测试策略

1. **AOT 探针**：改造前把原版 LiteDB 放进 `PublishAot` 小程序跑全功能，产出不兼容清单。
2. **差分测试**：同一批查询/索引操作分别跑原版 LiteDB（JIT）与本分支（AOT），逐条比对结果。
3. **崩溃恢复测试**：继承上游引擎测试，覆盖 WAL、checkpoint、并发、异常中断。
4. **AOT CI 矩阵**：win-x64 / linux-x64 / osx-arm64 发布并运行 smoke。
5. **行为差异测试**：`InvariantGlobalization` 开关下的 `Collation` 排序行为。
6. **性能与对比测试**：见第 10 节，必须产出可复现报告。

验证命令模板（RID 按平台替换）：

```bash
dotnet publish samples/PicoDB.SmokeAot -r win-x64 -c Release \
  -p:PublishAot=true -p:TrimmerSingleWarn=false -p:IlcTreatWarningsAsErrors=true
# 随后必须实际执行发布产物并校验退出码与输出
```

---

## 10. 性能测试与同类型实现对比

### 10.1 对比实现集合

必须对比：

| 实现 | 模式 | 说明 |
|---|---|---|
| PicoDB | JIT / AOT | 本项目，POCO 生成映射 |
| PicoDB.BsonOnly | JIT / AOT | 仅 `BsonDocument` 进出，隔离映射成本 |
| LiteDB upstream | JIT | M0 锁定的同一版本，POCO 反射映射 |
| LiteDB.BsonOnly | JIT | 仅 `BsonDocument`，隔离映射成本 |
| LiteDB upstream | AOT | 探针产物；若无法运行，记录失败原因，不伪造数据 |
| SQLite embedded | JIT / AOT | `Microsoft.Data.Sqlite` + `SQLitePCLRaw.bundle_e_sqlite3`；AOT 可发布性须核实 |
| SQLite.ManualPoco | JIT / AOT | 手写 POCO 映射，避免反射，公平对比映射层 |

可选对照（默认不启用，仅作 KV 参照）：Microsoft FASTER、RocksDB。它们不是文档模型，不得与文档查询直接混比。

所有对比实现版本写入 `benchmarks/versions.lock.json`。

### 10.2 公平性约束

- 同一硬件、OS、.NET SDK、RID、Release 配置。
- 同一数据集、固定随机种子、相同索引定义、相同查询语义。
- 明确区分 JIT 与 AOT；不得把 PicoDB AOT 与 LiteDB JIT 的对比包装成同模式对比。
- 明确持久化级别：`durable`（每次提交确保持久化）与 `balanced`（WAL/常规提交）。SQLite 需标注 `journal_mode` 与 `synchronous`。不同持久化级别的结果不得混排。
- 明确映射方式：generated / reflection / manual / bson-only。
- 每项测试独立进程运行，避免 GC/JIT 交叉污染。
- 报告 p50/p95/p99，不只报平均或最好成绩。
- 公开原始数据、命令行、环境信息，结果可复现。

### 10.3 测试分层

| 层级 | 内容 | 工具 |
|---|---|---|
| 微基准 | POCO↔BsonDocument 映射、表达式 AST 求值、函数分派、字段访问 | BenchmarkDotNet（JIT）；AOT 用自研 harness |
| 引擎操作 | 单条/批量 Insert、Point GetById、索引范围查询、全扫描、Update/Upsert/Delete、事务提交、checkpoint | 自研端到端 harness |
| AOT 专项 | 发布体积、启动时间、首次操作延迟、稳态吞吐、GC 分配、峰值内存 | PublishAot 产物 + harness |
| 并发 | 1 writer + N readers（N=1/4/8），读写混合 | 自研 harness |
| 恢复 | 异常中断后恢复时间与完整性 | CrashRecovery 测试 |

AOT 基准必须使用实际 `PublishAot` 产物。若 BenchmarkDotNet 的 AOT toolchain 不可用或不稳定，使用自研 harness，不得用 JIT 结果冒充 AOT。

### 10.4 标准数据集与场景

数据集规模：10k / 100k / 1M 文档。
文档大小：约 200B / 1KB / 8KB。
实体：`User { Id, Name, Age, CreatedAt, Tags, Address }`。
索引：`Id` 主键，`Age` 范围索引，`Name` 排序索引。

核心场景：

- 批量导入：batch=1000。
- 单条插入：durable 与 balanced 各一组。
- 主键点查：随机 Id。
- 索引范围查询：`Age > x`，limit 50。
- 排序分页：`OrderBy(Name).Skip(n).Take(50)`。
- 全扫描计数：无索引过滤。
- 主键更新 / Upsert / 删除。
- 事务：每 100 次操作提交一次。
- 并发读写：1 writer + N readers。
- 冷启动：打开空库/已有库到首次查询完成。
- 文件体积：导入后 DB 文件大小。

SQLite 对照使用等价表结构：标量列 + JSON 列存嵌套数据；索引对齐。嵌套文档查询仅在文档型实现间对比，不与 SQLite 混比。

### 10.5 指标

- 吞吐：ops/sec。
- 延迟：p50 / p95 / p99。
- 分配：alloc/op、GC 次数。
- 内存：峰值 RSS / working set。
- 体积：AOT 发布产物大小、DB 文件大小。
- 启动：进程启动到首次操作完成。
- 正确性：差分测试通过率、恢复完整性。
- 合规：IL 警告数必须为 0。

### 10.6 初始性能目标（M0 后校准）

| 项 | 目标 |
|---|---|
| 生成映射微基准 | alloc/op ≤ 手写映射 1.2x；吞吐 ≥ 手写映射 0.9x |
| 核心 CRUD（JIT） | PicoDB ≥ LiteDB upstream JIT 0.9x（同持久化级别） |
| 核心 CRUD（AOT） | PicoDB AOT ≥ PicoDB JIT 0.85x 吞吐；p95 ≤ JIT 1.2x |
| AOT 体积/启动 | 优于 LiteDB AOT 探针产物；若探针不可运行，记录为 PicoDB 独有能力 |
| 回归门禁 |  nightly 对比基线：吞吐下降 >10% 或 p95 上升 >15% 必须解释或阻断 |

若目标未达成，必须报告差距与原因，不得调整测试条件来掩盖。

### 10.7 报告模板

```markdown
## 环境
- OS / RID / CPU / RAM / Disk
- .NET SDK / Runtime
- 持久化级别 / GC 模式 / InvariantGlobalization
- 实现版本（versions.lock.json）

## 结果
| 实现 | 模式 | 映射 | 持久化 | Insert ops/s | Point p95 | Range p95 | Scan p95 | Update ops/s | Alloc/op | Peak RSS | DB Size | Publish Size | Startup |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|

## 结论
- 映射层收益/成本
- 表达式求值收益/成本
- AOT 体积与启动收益
- 与 LiteDB / SQLite 的差距及原因
- 未达标项与后续优化
```

原始结果存入 `benchmarks/results/`，报告生成到 `docs/BENCHMARK_REPORT.md`。

---

## 11. 里程碑与任务分解

### M0 — AOT 探针与基线（必须先完成并暂停汇报）

- [ ] 锁定 LiteDB 版本，记录版本号与 commit。
- [ ] 建 `samples/PicoDB.SmokeAot`，引入原版 LiteDB。
- [ ] 覆盖 CRUD、`EnsureIndex`、LINQ `Where/OrderBy`、`Include`、事务、`FileStorage`、枚举/Nullable/嵌套集合/字典。
- [ ] AOT 发布并运行，收集全部 IL2xxx/IL3xxx 与运行时异常。
- [ ] 读源码核实：`BsonExpression` 是否走 `Expression.Compile`；内置函数是否走 `MethodInfo.Invoke`；`PicoEngine` 公开 API 是否够用。
- [ ] 采集 LiteDB JIT 核心 CRUD 基线性能。
- [ ] 核实 SQLite embedded 的 AOT 可发布性。
- [ ] 输出 `docs/PROBE_REPORT.md`，含证据（文件路径 + 行号）与工作量评估。

验收：报告完成，结论有据可查。**在此暂停等待确认。**

### M1 — 骨架与映射层

- [ ] Fork 源码，建立 `src/` 结构，保留 LICENSE 与版权声明。
- [ ] 删除 `BsonMapper` / `EntityMapper` / `Reflection` 及 LINQ 相关文件。
- [ ] 实现 `IBsonConverter<T>` / `EntitySchema<T>` / `PicoDatabase` / `PicoCollection<T>`。
- [ ] 实现增量源生成器：converter、schema、字段常量、诊断 PICODB001–006。
- [ ] SmokeAot 覆盖 CRUD + 索引 + 事务。
- [ ] 建立映射微基准，对比生成映射 vs 手写映射 vs LiteDB 反射映射。

验收：AOT 发布零 IL 警告，产物运行通过；能打开原版 LiteDB 生成的数据文件；映射微基准有初步报告。

### M2 — 表达式求值器重写

- [ ] 定义 AST 节点与解释求值器。
- [ ] 内置函数改为静态分派表，移除全部 `MethodInfo.Invoke`。
- [ ] 移除运行时 `System.Linq.Expressions` 依赖。
- [ ] 索引键提取切换到同一求值器。
- [ ] 建立差分测试，覆盖 coercion、null、collation、边界值。
- [ ] 建立表达式求值微基准。

验收：差分测试全绿；AOT 发布零警告；字符串查询语法兼容；表达式微基准有报告。

### M3 — 查询与功能补齐

- [ ] 字段常量 + 谓词构造器 API。
- [ ] 分页、排序、批量操作、Upsert、Delete。
- [ ] FileStorage 等价能力。
- [ ] 建立端到端性能 harness，覆盖 10.4 核心场景。

验收：功能测试与差分测试全绿，AOT smoke 通过；端到端 harness 可运行。

### M4 — 工程化与性能对比

- [ ] 关联替代方案、schema 迁移。
- [ ] CI 三平台 AOT 矩阵，IL 警告视为错误。
- [ ] 完成 PicoDB / LiteDB / SQLite 全量对比，产出 `docs/BENCHMARK_REPORT.md`。
- [ ] 建立 nightly 性能回归门禁。
- [ ] 确认 NuGet ID `PicoDB` 可用；若冲突，暂停汇报。
- [ ] 打包 PicoDB（生成器置于 `analyzers/dotnet/cs`）、README、迁移指南、支持矩阵文档。

验收：CI 全绿；性能报告可复现；PicoDB 包可被外部项目引用并在 AOT 下正常工作。

### M5 — 编译期 lambda 翻译（可选）

- [ ] 生成器将受限 lambda 语法翻译为 AST 构造或查询字符串。
- [ ] 不支持的表达式形式给出编译期诊断。
- [ ] 补充翻译路径的性能与差分测试。

---

## 12. 风险与对策

| 风险 | 对策 |
|---|---|
| 改数据库破坏持久性/并发正确性 | 引擎 diff 最小化，保留崩溃恢复测试 |
| 表达式语义漂移 | 差分测试逐条对齐 |
| 索引与查询语义不一致 | 共用同一求值器 |
| 生成器类型覆盖不全 | 明确支持矩阵 + 编译期诊断 |
| 长期维护 fork 成本 | 锁定上游版本，引擎零改动便于 cherry-pick |
| 环境行为差异 | 专项测试 + 文档声明 |
| NuGet ID 冲突 | 暂停汇报，由用户决定，不擅自改名 |
| 性能对比不公平 | 固定环境/版本/持久化/映射方式，公开原始数据 |
| AOT 基准工具链不稳定 | 使用自研 PublishAot harness，不冒充 AOT 结果 |
| 性能回归 | nightly 门禁 + 基线归档 |

---

## 13. 许可证与命名

- LiteDB 为 MIT，fork 须保留原版权与 LICENSE，并注明修改。
- 包名固定为 `PicoDB`，根命名空间为 `PicoDB`。
- 主类型命名：`PicoDatabase` / `PicoCollection<T>`。
- 诊断 ID 前缀：`PICODB`。
- 仓库显著位置声明：PicoDB 为 LiteDB 的独立衍生实现，非官方 LiteDB 版本。
- 若 NuGet ID `PicoDB` 不可用，暂停汇报，不擅自改名。

---

## 14. 最终验收清单

- [ ] AOT 发布零 IL2xxx / IL3xxx 警告，且未使用抑制手段。
- [ ] 三平台 AOT 产物实际运行通过全部 smoke 场景。
- [ ] 可直接打开原版 LiteDB v5 数据文件并通过读写验证。
- [ ] 差分测试全绿。
- [ ] 崩溃恢复测试全绿。
- [ ] 运行时实体路径与表达式路径零反射、零动态代码。
- [ ] 不支持类型在编译期报错，诊断信息清晰。
- [ ] LICENSE 与衍生声明完备。
- [ ] 文档齐备：DESIGN / PROBE_REPORT / SUPPORT_MATRIX / PERFORMANCE_PLAN / COMPARISON_MATRIX / BENCHMARK_REPORT / 迁移指南。
- [ ] NuGet 包 ID 为 PicoDB，且可被外部 AOT 项目正常引用。
- [ ] 性能报告包含 PicoDB / LiteDB / SQLite 对比，原始数据与环境信息可复现。
- [ ] nightly 性能回归门禁已建立。

---

## 15. 一句话总结

改动严格限制在映射层与表达式求值层，存储引擎原封不动，磁盘格式保持不变；对外包名与根命名空间统一为 PicoDB；性能必须可复现，并与 LiteDB / SQLite 做公平对比。