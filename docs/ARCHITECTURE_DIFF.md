# 存储引擎与表达式层改动审计（ARCHITECTURE_DIFF）

## 1. 基线与锁定版本

| 项 | 值 |
|---|---|
| NuGet 对比基线 | `LiteDB` **5.0.21**（AssemblyVersion `5.0.21.0`，PDB SourceLink commit `391cc9318c5be6e56cb71b3ce14b1ed9cb324763`） |
| 源码锁定 tag / commit | tag `v5.0.21` = `84065086a8e8716063b255d0abb332708d0b2ad3` |
| 源码与 NuGet 二进制差异 | 已实测 fetch `391cc931` 并执行 `git diff 84065086 391cc931 -- LiteDB/`：**唯一差异为 `LiteDB.csproj` 中的 4 行版本号**（tag 漏改版本号为 5.0.20），所有 `.cs` 源码完全一致 |

## 2. 引擎 diff 审计结果（红线 #1 / #2）

- `src/PicoDB/Engine/` 共 109 个 C# 源文件，与上游 tag `v5.0.21` **文件数、目录结构 1:1 对齐，0 缺失**。
- 109 个文件中 **106 个仅有命名空间/using/`Query.Ascending` 静态类型引用前缀改动**（`LiteDB` → `PicoDB`），无任何控制流、页布局、序列化或索引算法改动。
- 以下 **3 个文件存在非命名空间改动**（2 个是 .NET 10 编译兼容，1 个是 v0.1.3 引入、R3 审查指出的**行为改动**，此处如实补录）：

| # | 文件 | 改动 | 等价性 / 理由 | 风险 |
|---|---|---|---|---|
| 1 | `Engine/Disk/Streams/AesStream.cs:93-96` | `new Rfc2898DeriveBytes(password, Salt)` + 连续 `GetBytes(32)`、`GetBytes(16)` 改为 `Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), Salt, 1000, HashAlgorithmName.SHA1, 48)`，再取 `0..32` 与 `32..48` | **等价**：旧构造器默认迭代次数 **1000**、哈希 **HMAC-SHA1**、密码编码 **UTF-8**；单次 `Pbkdf2` 派生 48 字节与连续两次 `GetBytes` 的前 48 字节逐字节相同。理由：`Rfc2898DeriveBytes(string, byte[])` 在 .NET 10 触发 `SYSLIB0060` 错误级过时警告 | 无（字节级等价，已有上游互通测试） |
| 2 | `Engine/FileReader/Legacy/AesEncryption.cs:21-23` | 同上（仅用于 v4→v5 升级读取） | 同上 | 无 |
| 3 | `Engine/Services/TransactionService.cs`（另加同属缺陷修复的 `Engine/Engine/Transaction.cs`、`Engine/Services/TransactionMonitor.cs`） | v0.1.3 为「Commit 失败后终结器抛异常终止进程」加的**吞异常块**；v0.1.4（R3-R2）改为**受控回滚**：`Commit()` 捕获 `PersistDirtyPages` / `ConfirmTransaction` 的失败 → `RollbackFailedCommit()`（恢复 header savepoint、按 `ShareCounter` 归还页 buffer、dispose 快照、`_state = Aborted`）后重抛；`Dispose(bool)` 改为**逐资源 best-effort**，显式 `Dispose()` 聚合上报 `AggregateException`，仅终结器路径（`dispose == false`）吞并记日志；`Transaction.Commit()` 失败时释放 monitor 槽并走 `_state.Handle(ex)`；`TransactionMonitor.Dispose()` 逐个事务 catch 后聚合抛出 | **非等价、有意偏离上游**：上游 LiteDB 5.0.21 同场景（已实测，见 `CRASH_RECOVERY_NOTES.md`）会留下 `Active` 事务，**未提交数据对同一连接上的后续读取可见**（25 → 86 条），再 `Commit()` 报 `to enqueue page, page must be writable`、`Checkpoint()` 报 `LockRecursionException`，只有落盘字节一致。理由：这是上游潜伏缺陷，我们选择「Commit 失败 → 受控回滚 + 失败事务不可继续 + IOException 关闭引擎（沿用 `EngineState.Handle` 既有策略）」以保证原子性。**只改内存中的事务/缓存状态机，不动页布局、WAL 格式、索引算法或提交协议**；成功路径与上游逐语句一致 | 中低：改动集中在 `TransactionService` 的错误路径。三条失败路径均有测试覆盖（`FailedCommit_RollsBack_LeavesUncommittedDataInvisible_And_ReleasesAllBuffers`、`FailedCommit_IOException_ClosesTheEngine_AndNoLeakIsLeftBehind`、`FailedCommit_ThenDisposeAndFinalize_DoesNotThrowOnCleanupPath` + `TransactionCleanupTests` 三条 + 差分 `FailedCommitDifferentialTests` 两条）；正常路径由 122 个测试（含差分、崩溃恢复、并发）回归 |

> **合规声明**：第 3 项是行为改动，不是编译兼容修复。上游既有的一切正常路径（成功 commit / rollback / checkpoint / rebuild / 索引）字节级等价，仅「`Commit()` 抛异常之后」的处置不同，且该差异已用上游真实运行结果对照并写入 `docs/CRASH_RECOVERY_NOTES.md`。

**互通实测证据**：
- `Encrypted_Upstream_File_Can_Be_Opened_By_PicoDb`：用上游 NuGet `LiteDB` 5.0.21（反射 mapper + 旧加密实现）创建带密码数据文件并写入文档，`PicoDatabase` 用密码打开、读出原值、写入新文档；再用上游 `LiteDatabase` 重新打开并读到 PicoDB 写入的文档，全部通过。
- `PicoDb_Reads_Upstream_LiteDb_Poco_File_And_Writes_Back`：上游 `BsonMapper` 写入 50 个含枚举/可空/列表/字典/嵌套地址的 POCO 和索引，`PicoCollection<T>` 读取、查询、更新、新增，随后上游 `LiteDatabase` 重新打开并读到 PicoDB 的更新与新增数据。

## 3. 表达式层重写（允许重写的范围）

按设计 3.1 与 5.6，仅重写 `Document/Expression` 求值后端：

| 上游文件 | 处理 |
|---|---|
| `BsonExpression.cs` | 保留公开 `Execute` / `ExecuteScalar` / `Create` / `Source` / `Type` / `Fields` / `IsScalar` / `IsImmutable` 与内部 `Left`/`Right`/`IsANY`/`IsIndexable`/`IsValue` 外观；内部改为持有 `ExprNode Node`，删除 `_funcScalar`/`_funcEnumerable` 编译委托、`Expression.Compile()` 缓存与反射 `GetMethods()` 表 |
| `Parser/BsonExpressionParser.cs` | 保留全部语法解析逻辑与 `Source` 字符串拼接规则（索引定义持久化与 `QueryOptimization` 索引匹配依赖 `.Source` 完全一致）；删除 `MethodInfo` 字典与 `Expression.*` 工厂，产出 AST 节点 |
| `Parser/ExpressionContext.cs` | 替换为纯数据类 `EvalContext`（持有 `Source/Root/Current/Collation/Parameters`） |
| `Parser/BsonExpressionOperators.cs` / `BsonExpressionFunctions.cs` / `Methods/*.cs` | **0 算法改动**（仅去掉未使用的 `using System.Linq.Expressions` 与 `[Volatile]` 特性标记——7 个易变方法的易变性已显式硬编码到静态分派表 `BsonFunctionTable` 的 `IsVolatile` 字段中） |
| `Ast/ExprNodes.cs`（新增） | `ConstNode` / `ParameterNode` / `PathNode` / `ItemsNode` / `ArrayWrapNode` / `BinaryOpNode` / `LogicNode` / `DocumentNode` / `ArrayInitNode` / `MethodCallNode` / `ConditionalNode` / `LambdaFunctionNode` 等纯 C# 节点 |
| `Ast/BsonFunctionTable.cs`（新增） | 全部 **110** 个方法重载的显式 lambda 分派项（参数数量、是否返回 `IEnumerable`、是否接收 `Collation`、参数标量/集合类别全部在编译期静态写死） |

### 语义逐条对齐要点

- `AND`/`OR` 短路求值（通过 `BsonValue.AsBoolean` 转换，非 Boolean 类型抛 `InvalidCastException`，与上游一致）与 `IIF` 分支延迟求值一致。
- `MAP`/`FILTER`/`SORT`/`ARRAY_FILTER` 的 `root`/`current`/`Parameters` 上下文传递与原 lambda 参数传递一致。
- 排序与比较中上游本身的 collation 差异也被原样保留：例如 `GT/GTE/LT/LTE` 调用 `BsonValue` 比较运算符（走 `Collation.Binary`），而 `EQ/NEQ/LIKE/BETWEEN` 与 `*_ANY` 比较走传入的 `Collation`——直接复用上游 `BsonExpressionOperators` 静态方法使这类细节零漂移。
- `QueryOptimization` 中的 `IsANY` 索引匹配、`SplitWherePredicateInTerms` 的 `AND` 拆分（依赖 `Left`/`Right`）与索引表达式匹配（依赖 `Left.Source`）全部零改动工作。

## 4. 实体路径与表达式路径动态代码审计

- `src/PicoDB` 中已无任何 `BsonMapper` / `EntityMapper` / `Reflection` / `TypeNameBinder` / `LinqExpressionVisitor` 类型。
- 核心库内 `Expression.Compile`、`Reflection.Emit`、`MethodInfo`、`.Invoke(`（仅余 4 处强类型 C# `Action`/事件委托调用，非 `MethodInfo.Invoke`）、`Activator.CreateInstance`、`Type.GetType`、`System.Linq.Expressions` 静态 grep 均为 0。
- Native AOT 运行时 `RuntimeFeature.IsDynamicCodeSupported == False` 下完整 Smoke 通过（见 `docs/PROBE_REPORT.md` 与 CI 配置）。
