> **归档说明**：本文件是 2026-12-24 的审阅输入原文，按当时的项目名 `LiteDB.AOT` 记录，未做改动以保留证据。
> 项目在 v0.1.3 已按用户指示更名为 **PicoDB**（包 ID / 程序集 / 根命名空间 / 公开类型 / 诊断 ID 全部更新），
> 因此文中 `LiteDB.AOT`、`NanoDatabase`、`NanoQuery`、`NANODBxxx` 等名称请对应理解为 `PicoDB`、`PicoDatabase`、`PicoQuery`、`PICODBxxx`。

# LiteDB.AOT (nano-db) 代码评审结论与修复清单

仓库：https://github.com/cnefan31/nano-db
分支：main ｜ 审阅版本：0.1.1 ｜ 审阅日期：2026-12-23
用途：交付给开发者 / 编码 AGENT 作为修复依据
文档性质：评审结论 + 可执行修复清单

---

## 0. 审阅范围与可信度边界

### 0.1 实际读过的文件

- `README.md`、`NOTICE.md`、`Directory.Build.props`
- `src/LiteDB.AOT/LiteDB.AOT.csproj`
- `.github/workflows/ci.yml`、`.github/workflows/nightly-perf-gate.yml`
- `src/LiteDB.AOT/Engine/Disk/Streams/AesStream.cs`
- `src/LiteDB.AOT/Document/Expression/BsonExpression.cs`
- `src/LiteDB.AOT/Facade/NanoCollection.cs`、`NanoQuery.cs`、`NanoFind.cs`
- `src/LiteDB.AOT/Mapping/Contracts.cs`、`BsonValueHelper.cs`
- `src/LiteDB.AOT.Generators/EntityGenerator.cs`、`Diagnostics.cs`
- `tests/LiteDB.AOT.Differential/ExpressionDifferentialTests.cs`
- `docs/ARCHITECTURE_DIFF.md`、`docs/ACCEPTANCE_CHECKLIST.md`、`docs/BENCHMARK_REPORT.md`

### 0.2 未独立验证的事项（不要当作已确认结论）

- 109 个引擎文件与上游 v5.0.21 的逐字节 diff（仅抽验 `AesStream.cs`）。
- 文档引用的 GitHub Actions Run ID（`51380173873`、`51386631775`）未核实。
- 基准数值未复跑，仅审查其方法学与披露完整性。
- 未读全文：`NanoFileStorage.cs`、`Ast/ExprNodes.cs`、`Ast/BsonFunctionTable.cs`、`Parser/BsonExpressionParser.cs`、`Facade/NanoDatabase.cs`。
- 抓取管道会吞掉反斜杠，凡涉及字符串转义的判断均标注为「需自查」，不作断言。

---

## 1. 总体结论

**架构与 AOT 合规性达标，质量高于预期；映射层（源生成器）正确性不达标，存在多个高危缺陷。不建议以当前状态发布到 NuGet。**

| 维度 | 评级 |
|---|---|
| 架构分层与策略执行 | A |
| AOT / 裁剪合规 | A |
| 测试设计与报告诚实性 | A- |
| 映射层正确性 | C |
| 发布就绪度 | C |

核心判断：问题不在 AOT，而在「编译期生成的转换器」这一层——它绕过了反射，同时也绕过了上游 `BsonMapper` 长期积累的边界语义（null、init-only、string 主键、递归类型）。

---

## 2. 已确认做对的部分（保留，不要改动）

1. **AOT 合规是真实执行的。**
   - `ci.yml` 三平台矩阵（linux-x64 / win-x64 / osx-arm64）确实执行
     `dotnet publish -p:PublishAot=true -p:IlcTreatWarningsAsErrors=true -p:TrimmerSingleWarn=false`
     并**实际运行原生二进制**。
   - `LiteDB.AOT.csproj`：`IsAotCompatible=true`、`IsTrimmable=true`、`TreatWarningsAsErrors=true`，
     显式将 IL2026/IL2050/IL2070/IL2075/IL2080/IL3050 列为 error。
   - `NoWarn` 仅排除 CA2022/CA2200/1591 等与 IL 无关的规则；无 `ILLink.Descriptors.xml`，
     无 `SuppressTrimAnalysisWarnings`。红线守住。

2. **PBKDF2 改动等价性成立（已独立核对）。**
   `AesStream.cs` 中
   `Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), Salt, 1000, HashAlgorithmName.SHA1, 48)`
   再切 `0..32` / `32..48`，与旧 `Rfc2898DeriveBytes(string, byte[])` 默认构造
   （1000 次迭代、HMAC-SHA1、UTF-8）连续 `GetBytes(32)` + `GetBytes(16)` 逐字节相同。
   PBKDF2 输出为确定性流，推导正确，加密文件互通结论可信。

3. **差分测试是真差分。**
   同进程引用上游 NuGet LiteDB 5.0.21，100+ 表达式逐条比对 scalar / source / 结果；
   固定种子随机谓词 + 索引 + `OrderBy/Skip/Take` 与上游 SQL `LIMIT/OFFSET` 对齐；
   磁盘与加密双向互通。这是项目最有价值的资产，务必保留并扩展。

4. **表达式层细节处理到位。**
   保留上游自身的 collation 不一致（`GT/LT` 走 `Collation.Binary`，`EQ/LIKE/BETWEEN` 走传入 collation）；
   7 个易变方法的 `IsVolatile` 显式硬编码进静态表；
   保留 `.Source` 逐字一致以维持索引持久化与 `QueryOptimization` 匹配。

5. **报告诚实。** 主动披露未达标项与未测范围，未粉饰。

6. **许可合规齐备。** `LICENSE` + `LICENSE-LiteDB` + `NOTICE.md`，衍生声明清晰。

---

## 3. P0 — 发布前必须修复

### P0-1 嵌套对象 / 集合的 null 语义丢失，往返不幂等

**位置**：`src/LiteDB.AOT.Generators/EntityGenerator.cs` → `ReadComposite` / `ReadExpression`

**证据**：

```csharp
// ReadComposite 末尾：两个分支完全相同，IsDocument 守卫失效
return $"(({bsonExpr}.IsDocument) ? {construct} : {construct})";
```

```csharp
// ReadExpression：引用类型缺失/null 时返回默认实例，而非 null
return $"({bsonExpr}.IsNull ? {defaultInstance} : {core})";
```

**影响**：
- 缺失 / null 的嵌套成员被读成**非 null 的空实例**；`List<T>` / `T[]` / `Dictionary<string,T>` 被读成空集合而非 null。
- Write 侧策略是「omit null member like upstream LiteDB」，于是形成漂移链：
  `存 null → 读成 new Child() → 再存变成 {}`。
- **往返不幂等，且改变磁盘数据**，影响 `$.Child` 存在性查询与索引结果。
- 上游 `BsonMapper` 对缺失引用成员返回 null → 语义分歧。
- 现有互通测试使用非空 `Address`，恰好未覆盖此路径。

**关联问题**：`BsonValueHelper.ReadString` 对 null / 缺失返回 `""`，而 Write 又把 `""` 写成 `Null`
→ **null 与空字符串不可区分**。

**修复方向**：
1. 明确并书面化 null 策略，写入 `docs/SUPPORT_MATRIX.md`。
2. 引用类型（嵌套对象、集合、字典、string）缺失 / null 时还原为 null，而非默认实例。
3. 修复 `ReadComposite` 的三元表达式，使 `IsDocument == false` 走真正的 fallback 分支。
4. 区分 null 与空字符串（`ReadString` 返回 null，或提供显式策略开关）。

**验收**：
- [ ] 新增往返幂等测试：`Write(Read(Write(x))) == Write(x)`，覆盖 null 嵌套对象、null 集合、null 字典、null string、空字符串、空集合。
- [ ] 新增与上游对照测试：同一文档在上游 `BsonMapper` 与本库读出后，null 成员语义一致。
- [ ] 新增测试：缺失字段读出后再写入，磁盘文档的字段集合不发生变化。

---

### P0-2 init-only Id 的自增值静默不回写

**位置**：`EntityGenerator.cs` → `EmitSchemaAndFields`；`Mapping/Contracts.cs`；`Facade/NanoCollection.cs` → `ApplyId`

**证据**：

```csharp
// 生成器对 init-only Id 发出空实现
SetId = static (x, v) => { },
// 且所有实体恒为 null
SetIdOrClone = null,
```

```csharp
// Contracts.cs 中却声明了该契约会被生成代码实现
/// ... generated code assigns via object initializer and returns the instance here.
/// NanoCollection calls SetIdOrClone first when non-null.
public Func<T, BsonValue, T> SetIdOrClone { get; init; }
```

**影响**：
- `[Id] public int Id { get; init; }`（正是设计稿 §5.2 的示例写法）→ `Insert` 返回 id，
  但 `entity.Id` 仍为 0 → 随后 `Update(entity)` 以 `_id=0` 匹配不到，**静默失败**。
- 契约声明与实现不一致：`SetIdOrClone` 从未被生成。
- `ApplyId` 的 clone 分支逻辑冗余 / 错误：

```csharp
var updated = _schema.SetIdOrClone(entity, id);
_schema.SetId(updated, id);   // clone 已赋值，此处重复且语义错误
```

**修复方向**（二选一，不要保留静默 no-op）：
- A. 真正实现 clone 路径：生成器发出 `SetIdOrClone`，用对象初始化器 / `with` 表达式复制并赋 Id；
     `ApplyId` 改为返回新实例并由调用方替换引用（需同步调整 `Insert`/`Upsert` 签名或文档说明）。
- B. 对 init-only Id 直接报编译期诊断（新增 NANODB007 或复用 NANODB003），要求 Id 可写。

**验收**：
- [ ] 新增测试：init-only Id 实体 `Insert` → `entity.Id` 正确回写，或编译期报错（取决于所选方案）。
- [ ] 新增测试：`Insert` 后紧接 `Update(entity)` 返回 true。
- [ ] `Contracts.cs` 注释与实际生成行为一致；`ApplyId` 无重复赋值。

---

### P0-3 string 主键路径不自洽

**位置**：`EntityGenerator.cs` → `TryGetIdInfo`；`NanoCollection.cs` → `RemoveDefaultId`；`BsonValueHelper.ReadString`

**证据**：

```csharp
case "string": bsonAs = "AsString"; autoIdExpr = "BsonAutoId.Int32"; return true;
```

```csharp
// RemoveDefaultId 只识别数值 / Guid / ObjectId 的默认值，不识别字符串空 Id
if ((_schema.AutoId == BsonAutoId.Int32 && id.IsInt32 && id.AsInt32 == 0) || ...)
```

```csharp
public static string ReadString(BsonValue value) => value != null && value.IsString ? value.AsString : "";
```

**影响（需端到端测试确认）**：
string Id 未设置时 Write 产出 `_id = Null` → `RemoveDefaultId` 不处理 →
引擎按 `BsonAutoId.Int32` 赋自增值的概率很高 → 读回时 `ReadString` 把 Int32 变成 `""` →
`Update` 再写 `Null`。判断为失败或静默数据错乱。

**修复方向**：
1. string 主键禁用自增：`AutoId` 语义改为「无自增」，未提供 Id 时显式抛异常或报编译期诊断。
2. `RemoveDefaultId` 覆盖字符串空值分支（若决定支持空串触发某种行为，需明确定义）。
3. `ReadString` 对非字符串类型不应静默返回 `""`（与 P0-1 联动）。

**验收**：
- [ ] 新增端到端测试：string 主键实体**不设 Id** → `Insert` → `FindById` → `Update`，行为明确（成功或显式异常），不得静默错乱。
- [ ] 新增测试：string 主键显式赋值 → Insert / FindById / Update / Delete 全链路通过。
- [ ] 新增测试：string 主键与上游 LiteDB 文件互通。

---

### P0-4 自引用 / 循环实体图导致生成器无限递归

**位置**：`EntityGenerator.cs` → `IsSupportedMemberType` 有环检测，但 `WriteNonNullableStatement` / `ReadComposite` **发射阶段无环检测**

**证据**：

```csharp
// 校验阶段放行循环引用
if (visiting.Contains(nt)) return true;
```

发射阶段对复合类型逐属性递归，无任何深度 / 环保护。

**触发示例**：

```csharp
[Entity("nodes")]
public partial class Node
{
    [Id] public int Id { get; set; }
    public Node Next { get; set; }        // 自引用
}

[Entity("tree")]
public partial class Tree
{
    [Id] public int Id { get; set; }
    public List<Tree> Children { get; set; }   // 集合自引用
}
```

**影响**：校验通过 → 发射无限递归 → 生成器栈溢出 / 编译器崩溃。这是常见实体形状。

**修复方向**：
- 在校验阶段直接拒绝循环引用，报 NANODB002（诊断信息说明「不支持自引用 / 循环实体图，请改用显式关联 + LoadRelated」）；
- 或实现深度上限 + 显式诊断，但不得静默崩溃。

**验收**：
- [ ] 新增生成器测试：自引用类、`List<自身>`、A→B→A 互引用，均产生明确编译期诊断而非崩溃。
- [ ] 生成器测试套件整体无 StackOverflow / 进程崩溃。

---

## 4. P1 — 应修复

### P1-1 只读计算属性触发编译错误

- 位置：`EntityGenerator.cs`，对 `p.SetMethod == null` 报 NANODB002。
- 影响：`public string Display => A + B;` 直接构建失败；上游是自动跳过。
- 修复：get-only 属性自动跳过（视为非映射成员），不报错；仅对「有 setter 但类型不支持」报 NANODB002。
- 验收：[ ] 含计算属性的实体正常编译，且该属性不出现在 BSON / Fields 常量中。

### P1-2 `InsertBulk` 不回写 Id，且事务边界未定义

- 位置：`NanoCollection.cs` → `InsertBulk`。
- 证据：调用 `RemoveDefaultId(doc)` 但丢弃返回值，无 `ApplyId`；自行 `BeginTrans/Commit`。
- 影响：与 `Insert(IEnumerable<T>)` 行为不一致，批量插入后实体 Id 全为默认值；调用方已有事务时嵌套语义未定义。
- 修复：回写 Id（与 `Insert(IEnumerable<T>)` 对齐）；明确嵌套事务策略（检测并复用外层事务，或文档声明不支持嵌套）。
- 验收：[ ] `InsertBulk` 后所有实体 Id 正确；[ ] 外层事务内调用 `InsertBulk` 行为有测试覆盖。

### P1-3 两条 Find 路径 limit 优先级相反

- 证据：
  - typed `FindInternal`：`if (take >= 0) q.Limit = take; else if (query.LimitValue.HasValue) ...`
  - `NanoBsonCollection.Find`：`var lim = query?.LimitValue ?? (take >= 0 ? take : (int?)null);`
- 影响：同一语义两种结果。
- 修复：统一为「显式参数优先于 query 内置值」。
- 验收：[ ] 对 typed 与 BsonOnly 两条路径做同参数对照测试，结果一致。

### P1-4 `Skip(0)` 无法重置继承的 offset

- 证据：`_skip = skip > 0 ? skip : (query?.OffsetValue ?? 0)`；`off = skip > 0 ? skip : ...`
- 影响：显式 `Skip(0)` 被忽略（而 `Take(0)` 却生效，语义不一致）。
- 修复：用 `int?` 区分「未设置」与「显式 0」。
- 验收：[ ] `Query.Skip(10)` 后 `.Find(q).Skip(0)` 实际 offset 为 0；[ ] `Take(0)` 与 `Skip(0)` 语义一致。

### P1-5 `Any()` 走全量 `COUNT(*)`

- 证据：`NanoFind.Any() => _collection.CountInternal(_query, _skip, _take) > 0`
- 影响：O(n) 全量聚合而非短路；`Exists()` 已用 `FindOne` 正确实现，两者语义 / 性能不统一。
- 修复：`Any()` 改为 `Limit=1` 存在性判断。
- 验收：[ ] 大集合 `Any()` 的耗时与集合规模无关（基准或计数断言）。

### P1-6 `CountInternal` 对聚合查询施加 Offset/Limit，语义依赖引擎管道顺序

- 证据：`Select = COUNT(*)` 同时设置 `q.Offset` / `q.Limit`。
- 风险：Offset/Limit 在聚合前还是后生效，决定 `Count()` 是「分页后计数」还是「跳过唯一结果行返回 0」。
- 修复：显式确认引擎管道顺序并加断言；必要时改为先取分页子集再计数。
- 验收：[ ] 覆盖 skip=0/take=0/skip>0/take>0/skip 超界 的 `Count()`/`Any()` 测试，含空集合。

### P1-7 enum 写入与查询断裂

- 证据：生成器把 enum 写为 `(int)`；`BsonValueHelper.ToBsonValue` 对 `Enum` 抛 `NotSupportedException`。
- 影响：`Query.Eq(UserFields.Kind, MyEnum.A)` 直接抛异常，用户必然踩。
- 修复：`ToBsonValue` 对 enum 统一转 underlying 数值（与写入侧一致），或提供 `Query.EqEnum` 并在文档明示；不要保留「写能读不能查」。
- 验收：[ ] enum 字段的 Eq / In / Between 查询与写入往返一致，并与上游对照。

### P1-8 LIKE 元字符未转义

- 证据：`StartsWithLike(f, prefix) => Like(f, prefix + "%")`；`ContainsLike` 同理。
- 影响：prefix 含 `%` / `_` 时匹配范围超出预期。
- 修复：转义 LIKE 元字符，或改名 / 文档明确「按模式匹配，不做转义」。
- 验收：[ ] prefix 含 `%`、`_`、`'` 的测试。

### P1-9 DateTime 字面量依赖机器时区

- 证据：`ToLiteral` 用 `value.AsDateTime.ToUniversalTime().ToString("O")`；`FromDateTimeOffset` 用 `AsDateTime.ToUniversalTime()`。
- 影响：`Kind=Unspecified` 按本地时区解释，跨机器 / 跨时区结果不同。
- 修复：明确 Kind 策略（建议 Unspecified 视为 UTC 或显式抛错），并在 SUPPORT_MATRIX 声明。
- 验收：[ ] Utc / Local / Unspecified 三种 Kind 的写入-查询-读回测试；[ ] 变更 TZ 环境变量后结果稳定。

### P1-10 double 字面量精度与 `.Source` 规范化冲突

- 证据：`ToLiteral` 用 `"R"`，注释自承认 parser 按 8 位小数格式化 Source；
  `ARCHITECTURE_DIFF.md` 明确索引匹配与持久化依赖 `.Source` 逐字一致。
- 风险：索引未被命中（性能退化）或匹配语义漂移。
- 修复：确认 double / decimal 字面量在 Source 规范化后仍与索引表达式匹配；必要时统一字面量格式化策略。
- 验收：[ ] 高精度 double / decimal 谓词命中索引的测试（断言走索引路径而非全扫描）；[ ] 边界值差分对照。

### P1-11 `BsonValueEqualityComparer` 可能违反 Equals/GetHashCode 契约

- 证据：`Equals` 用 `Collation.Binary.Equals`，`GetHashCode` 直接 `obj.GetHashCode()`。
- 风险：若数值跨类型（Int32 1 / Int64 1 / Double 1）被判相等而 hash 不同，
  `LoadRelated` 的 `HashSet` / `Dictionary` 会漏匹配。**需先核实 `BsonValue.GetHashCode` 是否归一化。**
- 修复：使 hash 与 Equals 归一化口径一致。
- 验收：[ ] 跨数值类型外键的 `LoadRelated` 测试；[ ] comparer 契约属性测试（相等则 hash 相等）。

### P1-12 field 路径未校验

- 证据：`field.StartsWith("$") ? field : "$." + field`，任意字符串拼入表达式。
- 修复：校验标识符 / 路径语法，非法输入抛 `ArgumentException`。
- 验收：[ ] 非法 field（含空格、运算符、引号）被拒绝的测试。

---

## 5. 工程与流程问题

### ENG-1 nightly 性能门禁形同虚设

- 证据：`.github/workflows/nightly-perf-gate.yml` 使用 `runs-on: self-hosted`，仓库无注册 runner；
  仅运行微基准项目，不跑对比矩阵；`permissions: contents: write` 权限过宽。
- 修复：接入可用 runner（或改 hosted runner 并降低矩阵规模），纳入对比矩阵；权限收敛为 `contents: read`；
  若暂不启用，明确标注 disabled 并从验收清单移除「已建立」。
- 验收：[ ] 门禁至少成功运行一次并产出可追溯基线；[ ] 阈值触发时确实阻断。

### ENG-2 增量生成器实际不增量

- 证据：`entities.Collect()` + 静态可变字段 `_tempCounter`。
- 影响：任一实体变更重生成全部实体；静态状态在生成器中是脆弱设计；大项目 IDE 体验退化。
- 修复：改为 per-entity `RegisterSourceOutput`；消除静态可变状态（改为局部计数器 / 传入上下文）。
- 验收：[ ] 单实体修改时仅该实体重新生成（增量测试或日志验证）。

### ENG-3 全库 `Nullable disable`

- 证据：`Directory.Build.props` 中 `Nullable=disable`、`ImplicitUsings=disable`；生成器发出 `#nullable disable`。
- 影响：消费方即使开启 nullable 也拿不到任何可空性标注；且掩盖了 P0-1 的 null 语义问题。
- 修复：至少在公共 API 与生成代码启用 nullable 标注（引擎内部可保留 disable 以最小化 diff）。
- 验收：[ ] 公共 API 具备可空性标注；[ ] 开启 nullable 的消费项目无 CS8632 等噪声。

### ENG-4 字符串转义正确性（需自查，非断言）

- 位置：`EntityGenerator.cs` → `EscapeString` / `Quote`，用于集合名、BSON 字段名、索引名拼接。
- 说明：抓取文本中反斜杠疑似被工具吞掉，无法判定实现是否正确。
- 动作：自查并补测试——`[Entity("a\"b")]`、`[Field("x\\y")]`、含换行 / 非 ASCII 的字段名，生成代码必须可编译且语义正确。
- 验收：[ ] 上述特殊字符生成器测试通过。

### ENG-5 索引名可能碰撞

- 证据：`idxName = "idx_" + RegexSafeIndexName(expr).ToLowerInvariant()`，剥掉非字母数字。
- 影响：`A_B` 与 `AB` 生成同名索引；大小写归一后更易碰撞。
- 修复：碰撞检测并报诊断，或改用确定性哈希后缀。
- 验收：[ ] 碰撞场景产生明确诊断而非静默覆盖。

---

## 6. 性能与对比报告评审

**诚实性 A，覆盖度 C+。**

### 做得好的

- 持久化差异有源码级举证（`WriteLogDisk` 仅 `stream.Write` 无 fsync；真正落盘在显式 `Checkpoint()`）。
- 每场景独立 OS 进程；迭代次数、预热、样本量全部披露。
- 明确说明 `insert_batch` 的 p95 是批延迟而非单条延迟。
- 主动列出未达标项。

### PERF-1 规模覆盖不足

- 仅 10k 文档；设计 §10.4 要求的 100k / 1M、1KB / 8KB 文档、1 writer + N readers 并发全部未测。
- 动作：至少补 100k 档 + 并发档；结论不得外推到未测规模。
- 验收：[ ] 100k 档矩阵；[ ] 并发 1/4/8 readers 矩阵。

### PERF-2 durable 组不是同口径对比

- LiteDB 家族每次操作做完整 `Checkpoint()`（数据页随机写 + `Flush(true)`）；
  SQLite `synchronous=FULL` 只对 WAL 尾 append + fsync。
- 报告解释了原因，但表格并列呈现，读者会得出「SQLite 快数十倍」的错误结论。
- 动作：该列显式标注 **不可比（NOT APPLICABLE / 口径不同）**，或补一组组提交口径对齐的数据。
- 验收：[ ] 报告中不可比单元格有醒目标注与脚注。

### PERF-3 同引擎却慢于上游的项需定位

- `scan_count` 0.753x、`upsert` 0.880x。引擎零改动 → 差异只能来自门面开销或 AST 解释器在聚合 / 扫描热路径慢于上游编译委托。
- 动作：profile 定位并给出结论；这是重写求值器的固有代价，需量化并说明缓解手段。
- 验收：[ ] 定位报告 + 至少一项优化或明确的「接受此代价」书面结论。

### PERF-4 环境与全球化单一

- 全部基准 `InvariantGlobalization=true`、单机 osx-arm64。
- 动作：补一组 `InvariantGlobalization=false`，尤其覆盖排序 / collation 场景。
- 验收：[ ] 两种全球化开关下的排序结果对照。

---

## 7. 阻塞项：包名决策

### BLOCK-1 `LiteDB.AOT` 命名

**已核实事实**：
- NuGet 上 `NanoDb` 确实被第三方（ZenProgramming.it，net45 JSON 内存库）占用。
- `LiteDB.AOT` 目前在 NuGet 为 404，尚未发布。
- 上游 LiteDB 正在发布 `6.0.0-prerelease` 系列。

**问题**：
1. README 称「经作者确认更名」，但**本轮设计对话中用户从未确认过此次改名**。
   设计稿红线 #9 要求「冲突则暂停汇报，由用户决定，不得擅自改名」，该流程被绕过。
2. `LiteDB.AOT` 强烈暗示官方 LiteDB 出品，与设计 §13「避免被误认为官方」直接冲突；
   上游未来若发布官方 AOT 版本会撞名；若上游持有 `LiteDB.*` 保留前缀，发布将被拒。

**建议**：改为无歧义名称（如 `NanoDB.Aot`、`AotLiteDb`、`LiteDbAot.Community`），
把「LiteDB 独立衍生」放在 description 与 `NOTICE.md`，而非包 ID。

**动作**：
- [ ] 由用户书面确认最终包 ID。
- [ ] 若坚持 `LiteDB.AOT`，需书面记录理由、商标 / 前缀风险与上游沟通结果。
- [ ] 同步更新 csproj / README / NOTICE / docs / 命名空间（若改名涉及命名空间，需评估破坏性）。

---

## 8. 建议修复顺序

1. **第一轮（P0，映射层正确性）**：P0-1 → P0-4 → P0-2 → P0-3
   （先修 null 语义与递归崩溃，再修 Id 两条路径；每条都要带回归测试）
2. **第二轮（P1 高危使用痛点）**：P1-7 enum → P1-2 InsertBulk → P1-1 计算属性 → P1-3 / P1-4 分页一致性 → P1-5 / P1-6 Count/Any
3. **第三轮（P1 语义边界）**：P1-9 DateTime → P1-10 double × 索引 → P1-8 LIKE → P1-11 comparer → P1-12 field 校验
4. **第四轮（工程化）**：ENG-2 增量性 → ENG-3 nullable → ENG-4 / ENG-5 转义与索引名 → ENG-1 门禁
5. **第五轮（性能补齐）**：PERF-1 → PERF-2 → PERF-3 → PERF-4
6. **发布前**：BLOCK-1 命名决策落定

---

## 9. 发布前最小清单（全部勾选才可发 NuGet）

- [ ] P0-1 ~ P0-4 全部修复，且每条有对应回归测试。
- [ ] null 往返幂等测试 + 与上游 null 语义对照测试通过。
- [ ] init-only Id：要么正确回写，要么编译期报错；无静默 no-op。
- [ ] string 主键端到端测试通过（Insert → FindById → Update）。
- [ ] 自引用 / 循环实体产生明确编译期诊断，生成器不崩溃。
- [ ] enum 查询、LIKE 转义、DateTime Kind、double 精度 × 索引命中 专项测试通过。
- [ ] typed 与 BsonOnly 两条 Find 路径 skip/take 语义一致；`Any()` 已短路。
- [ ] `InsertBulk` 回写 Id；事务嵌套语义有定义与测试。
- [ ] 特殊字符集合名 / 字段名生成器测试通过；索引名碰撞有诊断。
- [ ] nightly 门禁真实可运行，或明确标注未启用并从验收清单移除。
- [ ] 基准补 100k 档 + 并发档；durable 不可比列显式标注。
- [ ] 包名决策由用户书面确认。
- [ ] 三平台 AOT 发布零 IL 警告且实际执行 smoke 通过（保持现有 CI 强度，不得放宽）。
- [ ] 差分测试、崩溃恢复测试全绿。
- [ ] `docs/SUPPORT_MATRIX.md` 更新 null 策略、DateTime Kind 策略、enum 查询策略、不支持的实体形状。

---

## 10. 一句话结论

AOT 这条路已经走通，工程纪律与报告诚实度都值得肯定；但「零反射」的代价是「边界语义要自己重新实现一遍」。
目前映射层在 **null 语义、init-only Id、string 主键、递归实体** 这四处还没兜住。
把这四处补上并加测试，这个库就从「能跑」变成「敢用」。