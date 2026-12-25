# 从 LiteDB v5 迁移到 PicoDB 指南

> 包名说明：原设计稿拟用 `NanoDB`，因 NuGet 上 `NanoDb` 已被 ZenProgramming.it 注册（1.0.2 / 1.0.3），v0.1.0 起曾用包 ID `LiteDB.AOT`；
> v0.1.3 起按用户指示统一更名为 **`PicoDB`**（避免与上游 LiteDB 名称混淆）。从 `LiteDB.AOT` 升级请看 §4。

## 1. 磁盘文件兼容性

- **直接打开现有 LiteDB v5 数据库文件**：无需导出/导入。页存储、WAL、索引跳表与 BSON 二进制序列化保持上游原格式。
- **加密数据库**：支持 `new PicoDatabase(path, password: "...")` 打开原版加密库。
- **字段名与主键**：`[Id]` 属性写入 BSON `_id`；其余属性默认写入与属性名相同的字段（可用 `[Field("customName")]` 指定原字段名，或用 `OldName` 迁移钩子重命名）。
- **枚举**：PicoDB 默认将枚举写成 Int32（等价于上游 `mapper.EnumAsInteger = true`）。若上游库使用默认 `EnumAsInteger = false`（枚举存成字符串），读取端生成代码暂按数字读取，请在升级前将原库枚举转换或联系维护者扩展字符串枚举读取。
- **`Include` / `BsonRef` / 懒加载桩对象**：PicoDB 不支持 DbRef 自动装配和动态代理懒加载，改用显式二次查询或 `LoadRelated` 批量关联（一次 `IN` 查询，避免 N+1）。

## 2. API 对照表

| LiteDB v5 写法 | PicoDB 写法 |
|---|---|
| `new LiteDatabase("app.db")` | `using var db = new PicoDatabase("app.db");` |
| `db.GetCollection<User>()` | `var col = db.Collection(UserSchema.Instance);`（类上标注 `[Entity("...")]` 并加 `partial`） |
| `col.Insert(new User { ... })` | `col.Insert(entity)`（返回 `BsonValue`） |
| `col.Find(x => x.Age > 18)` | `col.Find(Query.Gt(UserFields.Age, 18))` 或 `col.Find("$.Age > 18")` |
| `.OrderBy(x => x.Name).Skip(10).Limit(20).ToList()` | `col.Find(...).OrderBy(UserFields.Name).Skip(10).Take(20).ToList()` |
| `col.EnsureIndex(x => x.Age)` | 类上 `[Index("Age")]`（自动创建）或 `col.EnsureIndex("$.Age")` |
| `col.Update(entity)` / `col.Upsert(entity)` / `col.Delete(id)` | `col.Update(entity)` / `col.Upsert(entity)` / `col.Delete(id)` |
| `db.BeginTrans()` / `Commit()` / `Rollback()` | `db.BeginTrans()` / `Commit()` / `Rollback()`（与 `PicoDatabase` 同实例绑定引擎事务上下文） |
| `db.FileStorage.Upload(...)` | `db.FileStorage().Upload(filename, stream)`（磁盘格式兼容 `_files`/`_chunks`） |
| `col.Include(x => x.Author)` | 先查主集合，再用外键集合 `LoadRelated(parents, p => ...)` 批量取回关联文档 |
| `BsonMapper.Global.Serialize/ToObject` | 不支持；映射由 `[Entity]` 源生成器完成。仅操作 BSON 时用 `db.GetCollection(name)` |

## 3. 注意事项

1. **`init` 主键不再支持（v0.1.2 起为编译期错误 `PICODB007`）**：C# 禁止在 lambda 中给 `init` 属性赋值，之前生成的 `SetId` 是静默空实现（`Insert` 后实体 `Id` 仍为 0）。现在请把 `[Id]` 改成 `{ get; set; }`（`internal set` 也可以），生成器会在 `Insert` / `Insert(IEnumerable)` / `InsertBulk` / `Upsert` 后把 `_id` 回写到实例。只读计算属性（`get`-only）则自动跳过，不再报 `PICODB002`。
2. **string 主键必须显式赋值**：`[Id] string` 不参与自增；未赋值（`null` / `""`）时 `Insert` 抛 `ArgumentException`（以前会走到引擎内部报 `Invalid BSON data type 'Null' on field '_id'` 之类的底层错误）。
3. **null 语义（v0.1.2 修正）**：引用类型成员为 `null` 时字段不写入，读回是 CLR `null`（以前会变成 `new T()` / 空集合 / `""`）；`""` 保留为空字符串不再写成 null。自定义实体里如果依赖"读回非 null 默认实例"，请改为 `??=` 或给属性默认值并在读取后判断。
4. **外部数据文件移动**：若数据库旁存在 `<filename>-log`（WAL 日志），请将 `-log` 文件一并拷贝，或先正常关闭数据库完成 checkpoint。
5. **JIT LINQ 需求**：核心包刻意不提供 `IQueryable`；如仅需在 JIT 服务中做内存 LINQ 过滤，可引用可选包 `PicoDB.Compat` 的 `WhereLinq` / `OrderByLinq` 扩展。
6. **可空性（v0.1.4 起，仅对 `Nullable=enable` 项目）**：非空注解的引用成员（`string Name`）在字段缺失 / 类型不符时**不再**读回 `null`，而是回落为 `""` / 空集合 / 新实例；需要「缺失即 null」请显式声明为 `T?`。`Nullable=disable`（oblivious）项目行为不变（仍读回 `null`）。细节见 `docs/SUPPORT_MATRIX.md` §2.1「可空性契约」。
7. **setter 不可访问（v0.1.4 起）**：`public string Name { get; private set; }` 这类成员以前误报 `PICODB002`（「类型不支持」），现在报专属 `PICODB010`；把 setter 放开为 `public`/`internal`，或对确实不想持久化的属性加 `[Ignore]`。
8. **`field` 实参的属性名会自动翻译（issue #1）**：实体有 `[Field("owner_type")] public string OwnerType` 时，`Query.Eq("OwnerType", "bug")` 在 `PicoCollection<T>` 上现在能正常命中（生成器写 `EntitySchema<T>.FieldMap`，门面据此把 C# 属性路径改写成 BSON 路径；`OrderBy("OwnerType")`、`EnsureIndex("OwnerType")` 同理）。但要注意两点：① **档位 1 字符串表达式与 `PicoBsonCollection` 不翻译**（`Find("$.OwnerType = 'bug'")` 依旧 0 条，`Find("$.owner_type = 'bug'")` 才对），与上游 LiteDB 的 JSON 路径语义一致；② 写成字面量属性名会得到新警告 **`PICODB011`**，长期仍建议改用生成的 `XxxFields.OwnerType` 常量。迁移成本为零：现有代码不改也能跑，只是多了编译期警告。

## 4. `LiteDB.AOT` → `PicoDB` 更名（v0.1.3，破坏性）

用户 2026-12-24 指示：不接受 `LiteDB.AOT`（与上游 LiteDB 名称过于接近，有商标 / 官方误认风险），改为 `PicoDB` 并全部修改。**磁盘格式不变，数据文件无需迁移。**

| 类别 | v0.1.2（旧） | v0.1.3（新） |
|---|---|---|
| NuGet 包 ID / 程序集名 / 根命名空间 | `LiteDB.AOT` | `PicoDB` |
| 引擎命名空间 | `LiteDB.AOT.Engine` | `PicoDB.Engine` |
| 门面主类型 | `NanoDatabase` | `PicoDatabase` |
| 集合门面 | `NanoCollection<T>` / `NanoBsonCollection` | `PicoCollection<T>` / `PicoBsonCollection` |
| 查询构造器 / 链式查询 | `NanoQuery` / `NanoFind<T>` | `PicoQuery` / `PicoFind<T>` |
| 文件存储 | `NanoFileStorage` / `NanoFileInfo` | `PicoFileStorage` / `PicoFileInfo` |
| 引擎类型 | `LiteEngine` / `ILiteEngine` / `LiteException` | `PicoEngine` / `IPicoEngine` / `PicoException` |
| 编译期诊断 ID | `NANODB001`–`NANODB009` | `PICODB001`–`PICODB009` |
| 生成代码 hint 名 | `{Type}.LiteDB.AOT.g.cs` | `{Type}.PicoDB.g.cs` |
| 生成代码命名空间 | `using LiteDB.AOT;` / `global::LiteDB.AOT.*` | `using PicoDB;` / `global::PicoDB.*` |
| 解决方案 / 目录 | `LiteDB.AOT.slnx`、`src/LiteDB.AOT*`、`tests/LiteDB.AOT.*`、`benchmarks/LiteDB.AOT.*`、`samples/LiteDB.SmokeAot` | `PicoDB.slnx`、`src/PicoDB*`、`tests/PicoDB.*`、`benchmarks/PicoDB.*`、`samples/PicoDB.SmokeAot` |
| 可选 JIT 兼容包 | `LiteDB.AOT.Compat` | `PicoDB.Compat` |
| 兼容层扩展方法所在命名空间 | `LiteDB.AOT.Compat` | `PicoDB.Compat` |

迁移步骤：

1. `.csproj`：`PackageReference Include="LiteDB.AOT"` → `Include="PicoDB"`（若曾引用兼容包，同时改 `PicoDB.Compat`）。
2. 源码：`using LiteDB.AOT;` → `using PicoDB;`；`LiteDB.AOT.Engine` → `PicoDB.Engine`。
3. 类型名按上表批量替换（`NanoDatabase` → `PicoDatabase`、`NanoQuery` → `PicoQuery` …）。
4. 若在 `#pragma warning disable` / `NoWarn` / CI 断言里写过诊断 ID，把 `NANODB00x` 改成 `PICODB00x`。
5. 生成器产出的 `*.g.cs` 会随重新编译自动更新，无需手工处理。

**刻意没有改的东西**：

- 上游 LiteDB 的一切引用：NuGet 包 `LiteDB` 5.0.21、`LICENSE-LiteDB`、`NOTICE.md` 的衍生声明、文档里「上游 LiteDB / LiteDB.BsonOnly」的对照写法。
- GitHub 仓库名 `https://github.com/cnefan31/nano-db`（未改名）。
- `PicoDB-Review-2026-12-24.md`（2026-12-24 审阅输入原文）：正文仍用 `LiteDB.AOT`，只在顶部加了归档说明。
- 磁盘格式、集合名语义、`_files`/`_chunks` 存储结构：全部不变。仅内部的 schema 版本集合名由 `_nanodb_schema` 改为 `_picodb_schema`（`PicoDatabase.Migrate` 的内部簿记集合）。

**同时修复的引擎缺陷（同版本）**：`Commit()` 在 WAL 写入阶段抛 `IOException` 后事务仍停留在 Active 且页面已发布到可读缓存，随后的 `Dispose()` / 终结器会抛「discarded page must be writable」并在 GC 线程中止进程。现在事务清理路径不再抛异常。回归测试 `FailedCommit_ThenDisposeAndFinalize_DoesNotThrowOnCleanupPath`。
