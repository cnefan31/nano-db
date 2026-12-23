# LiteDB.AOT

一个原生支持 **.NET Native AOT** 的纯托管嵌入式文档数据库，基于 **LiteDB v5.0.21（MIT）** 独立衍生实现。

- **包 ID / 程序集名 / 根命名空间**：`LiteDB.AOT`（NuGet 原名 `NanoDb` 已被第三方占用，经作者确认更名为 `LiteDB.AOT`）
- **保留存储引擎与磁盘格式**：直接读写原版 LiteDB v5 数据文件（含主键索引、WAL、加密数据库）
- **编译期源生成映射**：Roslyn `IIncrementalGenerator` 产出 `IBsonConverter<T>`、`EntitySchema<T>`、`Fields` 字段常量，运行时零反射、零 `BsonMapper`
- **AST 表达式解释器 + 静态函数表**：彻底移除 `Expression.Compile`、`MethodInfo.Invoke`、`Reflection.Emit` 与运行时 `System.Linq.Expressions` 依赖
- **类型化门面 API**：`NanoDatabase` / `NanoCollection<T>`，支持字符串谓词与字段常量谓词构造器两档查询

> 声明：本项目为 LiteDB 的独立衍生实现，非 LiteDB 官方版本。许可证见 [LICENSE](LICENSE) 与 [NOTICE.md](NOTICE.md)。

---

## 快速开始（Native AOT）

`dotnet add package LiteDB.AOT`

```csharp
using LiteDB.AOT;

[Entity("users")]
[Index("Age")]
public partial class User
{
    [Id] public int Id { get; set; }
    public string Name { get; set; } = "";
    public int Age { get; set; }
    [Ignore] public string? Cache { get; set; }
}

using var db = new NanoDatabase("app.db");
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
  LiteDB.AOT              # 主包：保留引擎 + BSON + AST 表达式 + 门面 + 映射契约
  LiteDB.AOT.Generators   # IIncrementalGenerator（打包至 analyzers/dotnet/cs）+ NANODB001-006 诊断
  LiteDB.AOT.Compat       # 可选 JIT LINQ-to-Objects 桥接（不进入核心 AOT 包）
tests/
  LiteDB.AOT.Tests              # 核心功能与类型矩阵单测
  LiteDB.AOT.Generators.Tests   # 生成器编译期诊断测试
  LiteDB.AOT.Differential       # 与上游 LiteDB 5.0.21 差分 + 磁盘/加密互通测试
  LiteDB.AOT.CrashRecovery      # WAL / SIGKILL 崩溃恢复 / 事务回滚 / 并发测试
samples/
  LiteDB.SmokeAot         # PublishAot=true（零 IL 警告即错误）全场景 smoke，CI 必跑
benchmarks/               # 微基准与 LiteDB / SQLite 端到端对比（含 versions.lock.json 与原始结果）
docs/                     # DESIGN、PROBE_REPORT、SUPPORT_MATRIX、MIGRATION、性能报告等
```

## 构建与测试

```bash
# 运行全部 JIT 测试
dotnet test tests/LiteDB.AOT.Tests -c Release
dotnet test tests/LiteDB.AOT.Generators.Tests -c Release
dotnet test tests/LiteDB.AOT.Differential -c Release
dotnet test tests/LiteDB.AOT.CrashRecovery -c Release

# 严格 Native AOT 发布并实际执行 smoke（替换 RID 为 win-x64 / linux-x64 / osx-arm64）
RID=$(dotnet --info | awk '/RID:/ {print $2}')
dotnet publish samples/LiteDB.SmokeAot -c Release -r $RID \
  -p:PublishAot=true -p:TrimmerSingleWarn=false -p:IlcTreatWarningsAsErrors=true \
  -o ./artifacts/smoke-aot
./artifacts/smoke-aot/LiteDB.SmokeAot   # Windows 为 LiteDB.SmokeAot.exe
```

## 文档导航

- 原始设计稿（v0.4）：[docs/NanoDB-Design-AOT.md](docs/NanoDB-Design-AOT.md) / 附命名调整说明的镜像 [docs/DESIGN.md](docs/DESIGN.md)
- 存储引擎 diff 与合规审计：[docs/ARCHITECTURE_DIFF.md](docs/ARCHITECTURE_DIFF.md)
- 崩溃恢复测试说明：[docs/CRASH_RECOVERY_NOTES.md](docs/CRASH_RECOVERY_NOTES.md)
- 最终验收清单核对：[docs/ACCEPTANCE_CHECKLIST.md](docs/ACCEPTANCE_CHECKLIST.md)
- M0 AOT 探针报告（含证据与行号）：[docs/PROBE_REPORT.md](docs/PROBE_REPORT.md)
- 类型支持矩阵与编译期诊断：[docs/SUPPORT_MATRIX.md](docs/SUPPORT_MATRIX.md)
- 从 LiteDB 迁移指南：[docs/MIGRATION.md](docs/MIGRATION.md)
- 存储引擎 diff 与合规说明：[docs/ARCHITECTURE_DIFF.md](docs/ARCHITECTURE_DIFF.md)
- 性能与对比报告：[docs/BENCHMARK_REPORT.md](docs/BENCHMARK_REPORT.md)
