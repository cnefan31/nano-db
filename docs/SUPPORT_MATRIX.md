# LiteDB.AOT 支持矩阵（SUPPORT_MATRIX）

> 生成器：`LiteDB.AOT.Generators`（随主包 `LiteDB.AOT` 自动附带于 `analyzers/dotnet/cs`，无需单独安装）。
> 所有映射代码在编译期生成，`Insert/Find/Update/Upsert` 进出引擎的数据类型均为 `BsonDocument`，运行时零反射。

## 1. 支持的属性与实体形态

| 项 | 支持情况 | 说明 |
|---|---|---|
| 实体声明 | 必须 `partial class` 并标注 `[Entity]` 或 `[Entity("collection_name")]` | 位置参数 `record class` 同样支持（生成器匹配同名属性构造参数） |
| `[Id]` 类型 | `int`（默认自增 Int32）、`long`（自增 Int64）、`Guid`（自增 Guid）、`ObjectId`（自增 ObjectId）、`string`（不自动生成，需显式赋值） | 存储字段固定为 `"_id"`（与 LiteDB v5 磁盘格式兼容） |
| `Id` 为 `init` 或只读属性 | **编译期报错 `NANODB007`** | 生成代码需要在 `Insert` 后把自动生成的 `_id` 回写到实例，`init` / `get`-only 无法赋值。以前是静默空实现（`SetId = (x,v) => { }`），v0.1.2 起改为拒绝编译：把 `[Id]` 改为 `{ get; set; }`（`internal set` 也可以）。迁移见 `docs/MIGRATION.md` |
| 属性访问器 | 被映射的属性需有 `set`/`init`（`public` 或 `internal`） | `get`-only 计算属性（`public string Display => A + B;`）**自动跳过**（与上游 `BsonMapper` 一致），既不出现在 BSON 里、也不出现在 `<TypeName>Fields` 常量里，不报错（P1-1） |
| 公共字段（field） | 默认只映射公共属性；如需持久化字段请包装为属性 | 与设计稿 5.2 属性示例一致 |

## 2. 字段类型支持矩阵

| 类别 | 类型 | BSON 存储形式（与上游兼容） |
|---|---|---|
| 基元 | `bool` `int` `long` `double` `decimal` `string` `byte[]` | Boolean / Int32 / Int64 / Double / Decimal / String / Binary。空字符串 `""` 与上游默认行为一致写成 `null`（上游 `EmptyStringToNull=true`） |
| 小整数 | `short` `ushort` `byte` `sbyte` `uint` `float` | Int32（`uint` 为 Int64，`float` 为 Double） |
| 日期与时间 | `DateTime` `DateTimeOffset` `TimeSpan` | DateTime（UTC 毫秒精度）；`DateTimeOffset` 按上游规则存 UTC DateTime（读取为本地时间偏移恢复的 UTC 时刻）；`TimeSpan` 存 Ticks（Int64） |
| 标识 | `Guid` `ObjectId` | Guid / ObjectId |
| 枚举 | 任意枚举类型（含 `Nullable<enum>`、`byte`/`long` 等非 int 底层类型） | 底层整数（`byte/sbyte/short/ushort/int` → Int32，`uint/long/ulong` → Int64；与 `EnumAsInteger=true` 兼容，字符串表达式 `$"$.Role = 1"` 可直接比较） |
| 可空值 | `Nullable<T>` / `T?` | BSON 值或缺失字段（与上游 `SerializeNullValues=false` 一致：`HasValue == false` 的属性不写入字段） |
| 数组与列表 | `T[]`、`List<T>`（含嵌套 `List<List<T>>` 或实体列表） | BSON Array |
| 字典 | `Dictionary<string, T>`（键**限 string**） | BSON Document（字段名 = 字典键） |
| 嵌套复合类型 | 普通嵌套类、`record`、位置参数 `record`、`partial` 与否均可（嵌套类型不需要 `[Entity]` 或 `partial`，只需有可访问构造路径和可写属性） | BSON Document |
| 原生 BSON | `BsonValue`、`BsonDocument`、`BsonArray` | 原样存储/读取 |

## 2.1 null / 空值 / 时间策略（v0.1.2 起明确声明）

**null 语义（P0-1）**

| CLR 值 | 写入的 BSON | 读回（字段缺失或 BSON null） |
|---|---|---|
| 引用类型成员为 `null`（嵌套对象、`List<T>`、`T[]`、`Dictionary<string,T>`、`byte[]`、`string`） | **字段不写入**（与上游 `SerializeNullValues=false` 一致） | 返回 CLR `null`（**不再是** `new T()` / 空集合 / `""`） |
| `string` 为 `""` | 写成空字符串 `""`（不再是 BSON null） | `""` |
| 集合为空（`new List<T>()`、`Array.Empty<T>()`、`new byte[0]`） | 写成空 Array / 空 Binary | 空集合（与 null 可区分） |
| 字典为空 | 写成空 Document | 空字典 |
| `Nullable<T>` 为 `null` | 字段不写入 | `null` |
| 值类型缺字段 | —— | 该类型的默认值（`0` / `false` / `default(DateTime)` 等） |
| `BsonValue` / `BsonDocument` / `BsonArray` 成员 | 原样写入（`null` 写成 `BsonValue.Null`） | 原生 BSON 值；`BsonValue` 成员缺失时是 `BsonValue.Null`（不是 CLR null） |

> 因此 `Write(Read(Write(x))) == Write(x)`：`null` 字段读回为 `null`、再写仍不写入字段。与上游 LiteDB 的差别有两处、均为已记录的取舍：
> 上游 `BsonMapper` 默认 `EmptyStringToNull=true` 会把 `""` 也存成 `Null`，本实现保留空串；上游读取缺失字段时对引用类型返回 `null`（与本文一致）。
> `byte[]` 为空时是 Binary(0 字节)，与 `null`（缺失字段）可区分。

**DateTime Kind 策略（P1-9）**

- 存储始终是 UTC 毫秒（与 LiteDB v5 磁盘格式一致）。
- 写入时用 `BsonValueHelper.NormalizeDateTime`：`Utc` 原样、`Local` 转 UTC、**`Unspecified` 当作 UTC**（不再按写入机器本地时区解释）。
- 读取回来的 `Kind` 与上游一致（引擎 `UtcDate=false` 时由 `BufferReader` 返回本地时间），比较/查询一律按 UTC 瞬时值。查询字面量 `Query.Eq(field, dt)` 同样先归一化，因此跨时区机器结果相同。

**enum 查询策略（P1-7）**

- 写入：按枚举的**底层整数类型**写 BSON 数字（`byte/sbyte/short/ushort/int` → Int32；`uint/long/ulong` → Int64）。
- 查询：`Query.Eq/NotEq/Gt/Gte/Lt/Lte/BetweenValues/InValues(field, MyEnum.Value)` 把枚举转成同一底层数值再生成字面量，因此写入/查询一致；字符串表达式 `$.Role = 1` 同样可用。

**LIKE 与元字符（P1-8）**

- `Query.Like(field, pattern)` 是 SQL LIKE 模式，`%` / `_` 是通配符；本引擎（与上游一致）**没有转义字符**，`\%` 无法转义。
- `Query.StartsWithLike(field, prefix)` / `Query.ContainsLike(field, substring)` 是**字面量**匹配：前缀/子串里的 `%`、`_`、`'` 都按普通字符处理（含元字符时编译成 `INDEXOF(path, lit) = 0` / `>= 0`，不含元字符时仍用可走索引的 `LIKE`）。

## 3. 不支持项（编译期直接报错，绝不静默跳过）

| 类型 / 用法 | 编译期诊断 |
|---|---|
| `object` 字段或根实体 | `NANODB002`（Error） |
| 接口类型字段（如 `IList<T>`、`IDisposable`）或抽象类字段 | `NANODB002`（Error） |
| 运行时多态集合（如 `List<BaseClass>` 中放入派生类）、动态类型名 `_type` | 不支持（设计上移除非目标 `DefaultTypeNameBinder` 与 `Type.GetType`） |
| 非 `string` 键字典（`Dictionary<int, T>` 等） | `NANODB002`（Error） |
| 其它泛型集合（`HashSet<T>`、`Queue<T>`、`IEnumerable<T>`、`ISet<T>` 等） | `NANODB002`（Error），请改用 `T[]` 或 `List<T>` |
| `Lazy<T>` 属性 / 动态代理懒加载 / DbRef `ILazy` | 不支持，使用 `NanoCollection<T>.LoadRelated` 显式批量关联 |
| 泛型参数 `T` 未特化的成员类型 | `NANODB002`（Error） |
| 自引用 / 循环实体图（`Node { Node Next }`、`Tree { List<Tree> Children }`、`A→B→A`） | `NANODB008`（Error）。嵌套文档无法表示环，请只存对方 Id 并用 `LoadRelated` 显式解析（v0.1.2 前会递归到栈溢出） |
| `[Id]` 为 `init` / 只读 | `NANODB007`（Error），见 §1 |
| 同一实体两个 `[Index]` 生成同名索引（如 `A_B` 与 `AB` 都自动得到 `idx_ab`） | `NANODB009`（Error），给其中一个加 `Name = "..."` |

## 4. 编译期诊断一览（全部 Severity = Error）

| ID | 触发条件 | 示例 |
|---|---|---|
| `NANODB001` | 实体缺少可访问的构造路径（如抽象类、仅有 `private` 构造器且参数无法映射） | `abstract partial class Foo` |
| `NANODB002` | 字段类型不受支持（`object`、接口、非 string 键字典、`HashSet<T>` 等）；只读计算属性不在此列（自动跳过） | `public object Data { get; set; }` |
| `NANODB003` | 缺少 `[Id]`、`[Id]` 多于一个，或 `[Id]` 类型不受支持（支持 `int`/`long`/`Guid`/`ObjectId`/`string` 及其可空值形式） | 忘记标注 `[Id]` 或 `[Id] bool Id` |
| `NANODB004` | 字段名冲突（含 BSON 名大小写不敏感冲突，或与生成字段常量名冲突） | 两个 `[Field("Name")]` 属性 |
| `NANODB005` | 实体（或其外层包含类型）未声明 `partial` | `public class User` 未加 `partial` |
| `NANODB006` | `[Index("...")]` 引用了不存在或已被 `[Ignore]` 忽略的字段名 | `[Index("RuntimeCache")]` 指向 `[Ignore]` 属性 |
| `NANODB007` | `[Id]` 属性没有可写（`public`/`internal set`）的 setter：`init` 或只读 | `[Id] public int Id { get; init; }` |
| `NANODB008` | 自引用 / 互相引用的循环实体图（无法用嵌套文档表达） | `[Entity] class Node { [Id] public int Id { get; set; } public Node Next { get; set; } }` |
| `NANODB009` | 同一实体内两个 `[Index]` 解析出相同索引名 | `[Index("A_B")] [Index("AB")]`（都生成 `idx_ab`） |

## 5. 查询语法支持

- **字符串表达式（Tier-1）**：完整支持 LiteDB 字符串语法，由同一个 AST 解释器求值，内置全部 **110** 个上游方法重载（字符串/日期/数学/类型转换/聚合/JSON/EXTEND/COALESCE/IIF/MAP/FILTER/SORT/ANY/ALL/BETWEEN/IN/LIKE 等）。
- **谓词构造器（Tier-2）**：`Query.Gt/Gte/Lt/Lte/Eq/NotEq/Like/BetweenValues/InValues/IsNull/StartsWithLike/ContainsLike` 配合生成的 `<TypeName>Fields` 字段常量类与链式 `.OrderBy(...).Skip(...).Take(...).ToList()`。
  - 注意 `Between` / `In` 两个名字已被引擎原有静态助手 `Query.Between(string, BsonValue, BsonValue)` / `Query.In(string, params BsonValue[])` 占用（返回 `BsonExpression`，走 8 位小数 JSON 格式化，遇到 decimal 会失败），因此 NanoQuery 谓词版本命名为 `BetweenValues` / `InValues`；两者支持 `int/long/double/decimal/string/bool/DateTime/Guid/ObjectId` 全精度字面量。
  - 谓词构造器生成的过滤表达式为不可变常量（如 `$.Price = { "$numberDecimal": "3.0" }`），可正常命中索引；`double` 以 `Format("R")` 全精度输出，`NaN/±Infinity` 用 `DOUBLE(...)` 函数字面量。高精度 `double` / `decimal` 谓词走索引已被测试断言（`ReviewRegressionTests.High_Precision_Double_And_Decimal_Predicates_Use_The_Index`，查 `EXPLAIN` 计划的 `index` 节点）。
  - field 实参（`Query.*`、`OrderBy`、`EnsureIndex`）会做语法校验：只接受 `Name`、`$.A.B`、`$.["name with space"]` 这类路径；含空格 / 运算符 / 引号 / 不配对括号的输入抛 `ArgumentException`。
  - 链式分页：显式 `.Skip(n)` / `.Take(n)` 优先于 `NanoQuery.Skip/Take` 携带的值（`Skip(0)` / `Take(0)` 都有效）；`Count()` 返回分页后的子集大小；`Any()` 用 `LIMIT 1` 短路（不计数）。
  - `NanoQuery.And()/Or()` 在 AST 层合并并把两侧各自参数文档隔离求值，`@0` 等占位符重名不会互相覆盖。
- **编译期 lambda 翻译（Tier-3，原 M5）**：当前版本未实现 lambda 表达式树翻译（刻意避免 `System.Linq.Expressions` 运行时解析），如需 lambda 风格请在 JIT 环境使用 `LiteDB.AOT.Compat` 或在应用层使用谓词构造器。
- **索引键提取与查询共用同一求值器**：`LiteEngine.EnsureIndex` 接收的 `BsonExpression` 与查询过滤条件使用完全相同的 AST 解释器实例路径。
