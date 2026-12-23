# PROBE_REPORT — M0 AOT 探针与基线报告

> 状态：**已完成并附实测证据**。按设计稿第 0 节红线 #8，M0 原本要求暂停等待确认；用户在本任务中明确下达“完成开发实现、测试并推送仓库”指令，并随后确认包名改用 `LiteDB.AOT`，因此本报告作为 M0 存档依据，后续里程碑连续执行。
> 探针机器：macOS 15.7.9 arm64，Apple M1 Pro（10 核），内存 32 GB，.NET SDK `10.0.404`，ILCompiler `10.0.15`，`clang` 与 `cmake` 已安装。
> 原始日志与 JSON 原始数据：仓库 `docs/probe-artifacts/`（复制自探针工作目录原始输出）。

---

## 1. 锁定版本与源码一致性核实（含 NuGet 构建 commit 差异）

- **NuGet `LiteDB` 包**：锁定 **5.0.21**。DLL 信息：`AssemblyVersion=5.0.21.0`、`FileVersion=5.0.21`、ProductVersion `5.0.21+391cc9318c5be6e56cb71b3ce14b1ed9cb324763`、强签名公钥标记 `4ee40123013c9f27`。
- **GitHub tag `v5.0.21`**：commit `84065086a8e8716063b255d0abb332708d0b2ad3`。其 `LiteDB/LiteDB.csproj:6-9` 仍写着 `5.0.20`（tag 漏改版本号），本地直接编译 tag 源码产出 `AssemblyVersion=5.0.20.0`。
- **源码一致性验证**：额外 fetch 了 NuGet 二进制 PDB 指向的 commit `391cc9318c5be6e56cb71b3ce14b1ed9cb324763`，执行 `git diff 84065086 391cc931 -- LiteDB/`：
  - **差异仅为 `LiteDB/LiteDB.csproj` 的 4 行版本号字段**，全部 `.cs` 源码逐字节一致。
  - 因此选择 tag `v5.0.21`（`84065086`）作为源码 fork 基线，与 NuGet `LiteDB` 5.0.21 行为完全一致。

---

## 2. 原版 LiteDB 5.0.21 Native AOT 探针结果

### 2.1 AOT 发布结果

- 命令：`dotnet publish -c Release -r osx-arm64 -p:PublishAot=true -p:TrimmerSingleWarn=false [-p:IlcTreatWarningsAsErrors=true/false]`
- **非严格模式（默认或 `IlcTreatWarningsAsErrors=false`）**：`dotnet publish` **退出码 0**，生成可执行文件 `6,366,792` 字节，但产生大量 IL 告警。
  - 补充证据（SDK 10.0.404 的 `microsoft.dotnet.ilcompiler/10.0.15/build/Microsoft.NETCore.Native.targets:31`）：`IlcTreatWarningsAsErrors` 默认继承 `TreatWarningsAsErrors`，默认为 `false`。
- **严格模式（`IlcTreatWarningsAsErrors=true`）**：发布 **失败，退出码 1**，最终报错 `error MSB3077`（ILC 返回 0，但错误列表非空）。

**IL 警告分布（非严格模式共 28 行 `warning ILxxxx`；严格模式为 28 行 `error ILxxxx` + 1 行汇总 `warning IL3000` + `MSB3077`）**：

| 代码 | 行数 | 位置（证据） |
|---|---:|---|
| IL2057 | 1 | `DefaultTypeNameBinder.GetType`（`Client/Mapper/TypeNameBinder/DefaultTypeNameBinder.cs:61` `Type.GetType(name)`） |
| IL2067 | 3 | `Reflection.CreateClass` / `Reflection.CreateStruct`（`Expression.New(Type)`）与 `BsonMapper.DeserializeAnonymousType`（`Activator.CreateInstance`） |
| IL2070 | 7 | `BsonMapper.GetTypeMembers` / `DeserializeList` / `DeserializeAnonymousType` / `Reflection.IsEnumerable` / `IsCollection` / `GetListItemType` |
| IL2072 | 1 | `BsonMapper.<GetTypeCtor>b__0` → `Activator.CreateInstance` |
| IL2075 | 1 | `BsonMapper.GetTypeCtor` → `Type.GetConstructors()` |
| IL3050 | 12 | `BsonExpressionParser` 中 `Expression.NewArrayInit` 共 10 处 + `LinqExpressionVisitor.Evaluate` 中 `Expression.Lambda` 1 处（`Client/Mapper/Linq/LinqExpressionVisitor.cs:706`）+ `Reflection.GetGenericListOfType`/`GetGenericDictionaryOfType`/`GetGenericSetOfType` 中 `MakeGenericType` 3 处 |
| IL2026 | 1 | 探针 harness 自身匿名类型投影 `Select(x => new { ... })`（非 LiteDB 库） |
| IL3000 | 2 / 1 | 探针 harness 自身使用 `Assembly.Location`（非 LiteDB 库） |

> 去掉探针 harness 自身的 IL2026 和 IL3000 后，**LiteDB 库本身仍有 25 处 IL 告警/错误（IL2057×1, IL2067×3, IL2070×7, IL2072×1, IL2075×1, IL3050×12）**，其中 `IL3050` 为 10 处 `NewArrayInit` + 1 处 `Expression.Lambda`（解析器侧共 11 处直接关联表达式引擎），其余映射侧通过 `MakeGenericType` 等计入（按输出文件逐行汇总）。精确逐行输出见 `docs/probe-artifacts/aot-publish.log` 与 `aot-publish-warnaserr-final.log`。

### 2.2 原版 LiteDB 5.0.21 在 Native AOT 产物中的实际运行结果

- **JIT 运行**（`dotnet run -c Release`）：退出码 0，**11/11 全部场景 PASS**（日志 `jit-run.log`，JSON `litedb-jit-results.json`）。
- **Native AOT 运行**（`IsDynamicCodeSupported=False`）：
  - 首次运行探针因读取 `Assembly.Location`（AOT 下为空字符串 `""`）在 `Main` 入口抛 `ArgumentException` 退出（退出码 134）。给 `Assembly.Location` 加保护后逐项隔离运行（日志 `aot-run-all.log`）：

| 场景（默认 `BsonMapper` 反射映射） | JIT | Native AOT（未 rooting） | AOT 失败现象 |
|---|---|---|---|
| POCO CRUD | PASS | **FAIL** | `InvalidCastException` 或构造失败；`_id` 映射错误 |
| `EnsureIndex` 后查询 | PASS | **FAIL** | `LiteException: Failed to create instance for type 'Person' ... Type 'Person' does not have a default constructor`，栈顶 `System.Linq.Expressions.Expression.New(Type)` ← `LiteDB.Reflection.CreateClass` |
| 字符串 `Where` 查询 | PASS | **FAIL** | 同上，`BsonMapper` 反序列化 POCO 失败 |
| LINQ `Where`/`OrderBy`/`Select` | PASS | **FAIL** | 匿名类型 `Expression.New(ConstructorInfo)` 在 AOT 下需 `DynamicDependency` rooting 才能工作 |
| `Include` 引用 / `[BsonRef]` | PASS | **FAIL** | `LiteException: There is no _id field mapped in your type: Author` |
| 事务（POCO 集合） | PASS | **FAIL** | POCO `_id` 映射被破坏，FindById 查不到已提交行 |
| `FileStorage` 上传读取 | PASS | **FAIL（静默损坏）** | 未 rooting 时 `LiteFileInfo<string>` 属性被裁剪，`ToDocument` 序列化为 `{}`，`_files` 写入仅含随机 ObjectId `_id` 的空文档，随后 `OpenRead` 抛 `File '...' not found` |
| 枚举/可空/嵌套集合/字典 POCO | PASS | **FAIL** | POCO `_id` 映射错误导致 `FindById` 返回 null |
| 纯 `BsonDocument` CRUD / 字符串表达式索引查询 / `OrderBy`+分页 / 事务 | PASS | **PASS** | 不经 `BsonMapper` 的 BSON 引擎路径在 AOT 下完全可用 |
| `LiteEngine` 直接使用 | PASS | **PASS** | 公开 `new LiteEngine(settings)` 在 AOT 下完全可用 |
| `BsonExpression.Create(...).Execute` / `ExecuteScalar` | PASS | **PASS（有代价）** | .NET 10 ILC 对 `lambda.Compile()` 回退到 **LINQ 解释器**运行；未触发运行时异常但保留了动态代码编译依赖并触发 `IL3050` |

- **补充实验：加 `[DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(T))]` 手工 rooting 后**：POCO CRUD、`LiteFileInfo<string>` FileStorage 能恢复工作（见 `rooted-aot.log`、`fs-rooted-aot.log`），证明 AOT 失败根因是 **反射映射 + 构造器/成员被裁剪 + `Expression.Compile` 动态代码告警**，而不是引擎本身。
- **LiteDB v5 `Include` / 懒加载澄清**：上游 LiteDB 5.0.21 源码中**不存在 `ILazy<T>` 类型**；所谓懒加载引用是 `BsonMapper` 生成的 DbRef 桩对象（只含 `_id`），需 `.Include(...)` 填充。

---

## 3. 源码核实结论（文件 + 行号证据）

以下路径相对于上游 `LiteDB/`：

### 3.1 `BsonExpression` 是否走 `Expression.Compile` —— **是，每次解析都编译 Lambda**

- `Document/Expression/BsonExpression.cs:7`：`using System.Linq.Expressions;`
- `Document/Expression/BsonExpression.cs:68`：`internal Expression Expression { get; set; }`
- `Document/Expression/BsonExpression.cs:337-352`：`ParseAndCompile` 解析后调用 `Compile(expr, context)`（`:350`）。
- `Document/Expression/BsonExpression.cs:355-385`：
  - `:363-365`：标量分支 `System.Linq.Expressions.Expression.Lambda<BsonExpressionScalarDelegate>(...).Compile()`，结果缓存进 `_cacheScalar`（`:282`）。
  - `:374-376`：多值分支 `Expression.Lambda<BsonExpressionEnumerableDelegate>(...).Compile()`，结果缓存进 `_cacheEnumerable`（`:283`）。
  - `:383-384`：递归编译 `expr.Left`、`expr.Right`。
- **结论**：上游 v5 不存在纯解释器回退；JIT 下依赖 `DynamicMethod` JIT 编译，在 Native AOT 下依赖 .NET 运行时解释器回退并伴随 `IL3050`。

### 3.2 内置函数是否走 `MethodInfo.Invoke` —— **不走 `.Invoke()`，但强依赖 `MethodInfo` + `Expression.Call`**

- `BsonExpression` 执行时调用的是编译后的委托 `_funcScalar`（`:267`）与 `_funcEnumerable`（`:207`），表达式内部是 `Expression.Call(MethodInfo, ...)`，因此**运行时调用方法本身不经过 `MethodInfo.Invoke`**（这点与部分版本直觉不同，已核实并纠正设计稿中的“须核实”假设）。
- 但 parser 构建 `Expression.Call` 时大量使用反射查找方法句柄：
  - `BsonExpression.cs:410-417`：`typeof(BsonExpressionMethods).GetMethods(BindingFlags.Public | BindingFlags.Static)` 建立 `Dictionary<string, MethodInfo> _methods`；`:422-427` `GetMethod(name, parameterCount)`。
  - `BsonExpression.cs:436-453`：`typeof(BsonExpressionFunctions).GetMethods(...)` 建立 `_functions`；`:449` `GetFunction(name, parameterCount)`。
  - `Parser/BsonExpressionParser.cs:24`：`typeof(BsonExpressionOperators).GetMethod(s)`；`:29-78` 全部运算符映射到 `MethodInfo`；`:80-89` 静态缓存 `_parameterPathMethod`、`_memberPathMethod`、`_arrayIndexMethod`、`_arrayFilterMethod`、`_documentInitMethod`、`_arrayInitMethod`、`_itemsMethod`、`_arrayMethod`。
  - 内建方法解析 `:927` `BsonExpression.GetMethod(...)` → `:975` `Expression.Call(method, args.ToArray())`；参数强转在 `:946-961` 使用 `Type.IsEnumerable()`（内部通过 `GetTypeInfo()` 反射判断）与 `GetParameters()` 反射检查。
  - `IsANY` 判断在 `BsonExpression.cs:115`：`this.Expression.ToString().Contains("_ANY")`（靠字符串匹配 LINQ 树中的方法名，而非显式标记）。

### 3.3 `LiteEngine` 公开 API 是否够用 —— **够用**

- `ILiteEngine` 为公开接口（`Engine/ILiteEngine.cs:6`），`LiteEngine` 为公开 partial 类（`Engine/LiteEngine.cs:19`），公开构造函数 `:57`（内存库）、`:65`（文件名）、`:73`（`EngineSettings`）。
- 公开方法完整覆盖门面需求：
  - CRUD：`Insert`（`Engine/Engine/Insert.cs:15`）、`Update`（`Update.cs:13`）、`UpdateMany`（`Update.cs:49`）、`Upsert`（`Upsert.cs:14`）、`Delete`（`Delete.cs:13`）、`DeleteMany`（`Delete.cs:59`）。
  - 查询：`IBsonDataReader Query(string collection, Query query)`（`Engine/Engine/Query.cs:15`）。`Query` 对象提供 `Select`、`Where`、`OrderBy`、`Order`、`GroupBy`、`Having`、`Offset`、`Limit`、`Into`、`ExplainPlan`（`Engine/Query/Query.cs:13-33`）。
  - 索引与集合：`EnsureIndex`（`Index.cs:14`）、`DropIndex`（`Index.cs:100`）、`GetCollectionNames`（`Collection.cs:14`，仅在 `LiteEngine` 类上而非 `ILiteEngine`）、`DropCollection`（`:22`）、`RenameCollection`（`:51`）。
  - 事务与维护：`BeginTrans`/`Commit`/`Rollback`（`Transaction.cs:15,33,58`）、`Checkpoint`（`LiteEngine.cs:256`）、`Rebuild`（`Rebuild.cs:18,41`）、`Pragma`（`Pragma.cs:14,22`）。
- **引擎对 `BsonMapper` 零代码引用**：`Engine/` 与 `Document/` 中没有任何 `BsonMapper` 类/实例引用（唯一出现是 `Document/BsonValue.cs:182` 的一句异常提示字符串）。因此删去 `BsonMapper` 后引擎可原样编译。

### 3.4 原 `LiteStorage` 对 `BsonMapper` 的强依赖

- `Client/Storage/LiteStorage.cs:15-24`：唯一公开构造函数为 `public LiteStorage(ILiteDatabase db, string filesCollection, string chunksCollection)`，内部 `_files = db.GetCollection<LiteFileInfo<TFileId>>(...)`，多处调用 `_db.Mapper.Serialize(...)`。因此不能在不使用 `BsonMapper` 的前提下复用 `LiteStorage`。
- 上游文件存储磁盘布局（经源码核实 `Client/Storage/LiteFileStream.Write.cs:37-54` 与 `LiteStorage.cs:241`）：
  - 默认集合名为 `_files` 和 `_chunks`（`Client/Database/LiteDatabase.cs:160`）。
  - 文件元数据字段：`_id`（文件 ID）、`filename`、`mimeType`、`length`、`chunks`、`uploadDate`、`metadata`。
  - 分块文档：`_id` 为复合文档 `{ f: fileId, n: chunkIndex }`，内容字段 `data` 为 `byte[]`，每块最大 **255 KB**（`255 * 1024`，`LiteFileStream.cs:13`）。
- **实施**：本项目的 `NanoFileStorage` 按上述完全相同的 BSON 字段和分块规则直接操作 `_files`/`_chunks` 集合，测试已验证上游 `LiteDatabase.FileStorage` 能直接读取 `NanoFileStorage` 上传的文件。

---

## 4. LiteDB 5.0.21 JIT 基线性能（seed=42）

测试环境：macOS arm64、.NET 10、Release。原始 JSON：`docs/probe-artifacts/jit-baseline.json`。

- **持久化机制核实**：LiteDB v5 没有名为 `durability` 或 `async` 的 ConnectionString 开关；`Connection=Direct` 表示非共享进程模式（另一值为 `Shared`，`Client/Structures/ConnectionString.cs`）。默认 pragma `CHECKPOINT=1000`（按页数/阈值自动 checkpoint），**普通事务提交只写 WAL 页缓冲，不在每次 commit 执行 `fsync`**（`Engine/Disk/DiskService.cs` 仅在 checkpoint 与部分数据刷盘时调用 `FlushToDisk`）。
  - 默认 balanced 模式下 POCO 单条插入约 **5,207 ops/s**（p50 0.0918ms，p95 0.174ms，p99 0.469ms）。
  - 若强制每次操作显式事务 + `db.Checkpoint()`（durable），吞吐降至约 **199 ops/s**（p50 5.06ms），证明持久化级别对齐对跑分影响极大（约 25 倍），因此性能报告严格分开 durable 与 balanced。
  - `LiteEngine` 直接插入 BSON 文档在 balanced 下约 **18.2k ops/s**（p50 0.027ms），反映 POCO 反射映射开销占比显著。

| 场景（LiteDB 5.0.21 JIT，balanced） | 延迟 p50 / p95 / p99 (ms) | 吞吐 |
|---|---|---|
| 单条 POCO Insert（10k） | 0.0918 / 0.174 / 0.469 | ~5,207 ops/s |
| 批量 Insert batch=1000（10 批共 10k） | 12.35ms/批 | ~74,000 docs/s |
| 随机主键点查 `FindById`（10k 次） | 0.0211 / 0.0247 / 0.0318 | ~40,900 ops/s |
| 范围查询 `Age > x` limit 50 | 0.194 / - / - | ~4,800 次查询/s |
| `OrderBy(Name).Skip(n).Take(50)` | 3.16 / 6.05 / 8.48 | ~312 次查询/s |
| 全表计数扫描（20k 文档） | 7.08 / - / - | - |
| 单条 Update / Upsert / Delete p50 | 0.076 / 0.086 / 0.047 ms | - |

NanoDB 侧对比数据见 `docs/BENCHMARK_REPORT.md` 与 `benchmarks/results/`。

---

## 5. SQLite embedded AOT 可发布性核实

- 依赖：`Microsoft.Data.Sqlite` **10.0.16** + `SQLitePCLRaw.bundle_e_sqlite3` **3.0.5**（SQLite 引擎版本 3.53.4）。
- JIT：CRUD 测试全部 PASS，退出码 0。
- `PublishAot=true`（包含 `IlcTreatWarningsAsErrors=true` 严格模式）：**发布退出码 0，IL 警告/错误数为 0**。
- **运行时约束**：发布目录包含主二进制（约 2.93 MB）和原生动态库 `libe_sqlite3.dylib`（约 1.70 MB）。`otool -L` 显示主二进制**未静态链接** `libe_sqlite3`，而是运行时 `dlopen`。
  - 在发布目录内或任意 cwd 运行（只要 dylib 与二进制同目录或动态库搜索路径可达）均通过。
  - **只复制单个二进制文件到隔离目录运行会失败**：`DllNotFoundException`（日志 `sqlite-aot-isolated.log`）。
  - 对比结论：LiteDB.AOT 为**零 native 依赖、单文件自包含**（AOT Smoke 产物仅约 4.26 MB，无需随附 `.dylib`/`.so`/`.dll`）；SQLite AOT 需随包部署 native SQLite 动态库。

---

## 6. 改造工作量评估与实际完成映射

| 模块 | M0 预估改动点 | 实际实施结果 |
|---|---|---|
| 移除 `BsonMapper`/`EntityMapper`/`Reflection`/LINQ Visitor | 删除整个 `Client/Mapper`（约 40 文件），引擎需零改动 | 完成。`src/LiteDB.AOT` 不含 `Client/Mapper`，引擎 109 文件 1:1 保留，仅 2 处 PBKDF2 等价替换（详见 `ARCHITECTURE_DIFF.md`） |
| `BsonExpression` 后端改 AST + 静态分派 | `BsonExpression.cs`（删 `Expression` 属性与 `Compile`）、`BsonExpressionParser.cs`（替换约 25 处 `Expression.*` 构造与全部 `MethodInfo` 表），保留 `Left/Right/Fields/Source/IsScalar/IsANY` 外观使引擎查询规划器零改动 | 完成。新增 `ExprNodes.cs` 与 110 项静态 `BsonFunctionTable.cs`，引擎 `QueryOptimization.cs`/`IndexCost.cs`/`QueryPipe.cs` 零改动；110+ 表达式差分测试对上游全绿 |
| POCO 源生成映射 | 生成 `IBsonConverter<T>`、`EntitySchema<T>`、`Fields` 常量，诊断 `NANODB001-006` | 完成。增量源生成器已随 NuGet 打包到 `analyzers/dotnet/cs`，外部工程引用包发布 AOT 实测通过 |
| FileStorage / Include / 事务门面 | 用纯 `BsonDocument` 重写 FileStorage；显式关联替代 DbRef/`Include` | 完成。`NanoFileStorage` 与上游磁盘布局双向兼容；提供 `LoadRelated` 批量关联查询，无动态代理懒加载 |
