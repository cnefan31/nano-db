# PicoDB 支持矩阵（SUPPORT_MATRIX）

> 适用版本：v0.1.5（issue #1 字段名翻译 + PICODB011，2026-12-26）。

> 生成器：`PicoDB.Generators`（随主包 `PicoDB` 自动附带于 `analyzers/dotnet/cs`，无需单独安装）。
> 所有映射代码在编译期生成，`Insert/Find/Update/Upsert` 进出引擎的数据类型均为 `BsonDocument`，运行时零反射。

## 1. 支持的属性与实体形态

| 项 | 支持情况 | 说明 |
|---|---|---|
| 实体声明 | 必须 `partial class` 并标注 `[Entity]` 或 `[Entity("collection_name")]` | 位置参数 `record class` 同样支持（生成器匹配同名属性构造参数） |
| `[Id]` 类型 | `int`（默认自增 Int32）、`long`（自增 Int64）、`Guid`（自增 Guid）、`ObjectId`（自增 ObjectId）、`string`（不自动生成，需显式赋值） | 存储字段固定为 `"_id"`（与 LiteDB v5 磁盘格式兼容） |
| `Id` 为 `init` 或只读属性 | **编译期报错 `PICODB007`** | 生成代码需要在 `Insert` 后把自动生成的 `_id` 回写到实例，`init` / `get`-only 无法赋值。以前是静默空实现（`SetId = (x,v) => { }`），v0.1.2 起改为拒绝编译：把 `[Id]` 改为 `{ get; set; }`（`internal set` 也可以）。迁移见 `docs/MIGRATION.md` |
| 属性访问器 | 被映射的属性需有 `set`/`init`（`public` 或 `internal`） | `get`-only 计算属性（`public string Display => A + B;`）**自动跳过**（与上游 `BsonMapper` 一致），既不出现在 BSON 里、也不出现在 `<TypeName>Fields` 常量里，不报错（P1-1）。setter 存在但不可访问（`private set` / `protected set`）是另一类问题：报专属诊断 **`PICODB010`**（不再误报 `PICODB002`「类型不支持」），处理方式为放开访问器或加 `[Ignore]`（R3-R8） |
| 公共字段（field） | 默认只映射公共属性；如需持久化字段请包装为属性 | 与设计稿 5.2 属性示例一致 |

## 2. 字段类型支持矩阵

| 类别 | 类型 | BSON 存储形式（与上游兼容） |
|---|---|---|
| 基元 | `bool` `int` `long` `double` `decimal` `string` `byte[]` | Boolean / Int32 / Int64 / Double / Decimal / String / Binary。空字符串 `""` **写成空字符串**（不写成 null；上游 `EmptyStringToNull=true` 会写成 null，这是已记录的取舍，见 §2.1） |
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

**可空性契约（R3-R4，Nullable 注解按声明分流）**

| 成员声明（所在项目开启了 `Nullable=enable`） | 字段缺失 / BSON `null` / BSON 类型不符 时读回 |
|---|---|
| `string? Name` 等**可空注解**引用成员（`T?`） | 仍为 CLR `null`（上表行为不变） |
| `string Name` 等**非空注解**引用成员（`T`） | 永不返回 `null`：`string` → `""`；`List<T>` / `T[]` / `Dictionary<string,T>` / `byte[]` → 空集合（`new List<T>()` / `Array.Empty<T>()` / `new Dictionary<…>(StringComparer.Ordinal)` / `Array.Empty<byte>()`）；嵌套复合类型 → 一个新实例（用可访问构造器构造，参数取 `default`，或 `new T()`） |
| 声明在**未启用 NRT** 的项目里（`Nullable=disable`，注解为 oblivious） | 保持 P0-1 行为：读回 `null`（既有项目与既有测试不受影响） |

> 生成代码以 `#nullable enable annotations` 输出，上述分流在生成期按成员的 `NullableAnnotation` 决定（不是运行时反射）。
> 开启 `Nullable=enable` 的消费方因此不会「声明非空却拿到 null」；需要「缺失即 null」语义时请显式声明为 `T?`。

**「BSON 类型不符」策略（R3-R6，全形态一致）**

字段存在、值非 null，但 BSON 类型与成员类型不匹配（schema 漂移 / 手工写入）时，
嵌套对象、`List<T>`、`T[]`、`Dictionary<string,T>`、`byte[]`、`string` **统一**按上表「缺失」处理
（可空注解 / oblivious → `null`；非空注解 → 文档化的回落默认值）。
v0.1.3 之前 `List<T>` / `T[]` / `Dictionary` / `byte[]` 会返回空集合而嵌套对象返回 `null`，两条路径策略不一致，已统一。

**DateTime Kind 策略（P1-9）**

- 存储始终是 UTC 毫秒（与 LiteDB v5 磁盘格式一致）。
- 写入时用 `BsonValueHelper.NormalizeDateTime`：`Utc` 原样、`Local` 转 UTC、**`Unspecified` 当作 UTC**（不再按写入机器本地时区解释）。
- 读取回来的 `Kind` 与上游一致（引擎 `UtcDate=false` 时由 `BufferReader` 返回本地时间），比较/查询一律按 UTC 瞬时值。查询字面量 `Query.Eq(field, dt)`（`PicoQuery.ToLiteral`）与 `BsonValueHelper.FromDateTimeOffset` 均已改调同一个 `NormalizeDateTime`（R3-R5，不再各自 `ToUniversalTime()`），因此 Utc / Local / Unspecified 三种 Kind 在「写入 → 字面量查询 → 读回」全链路一致，跨时区机器结果相同。

**enum 查询策略（P1-7）**

- 写入：按枚举的**底层整数类型**写 BSON 数字（`byte/sbyte/short/ushort/int` → Int32；`uint/long/ulong` → Int64）。
- 查询：`Query.Eq/NotEq/Gt/Gte/Lt/Lte/BetweenValues/InValues(field, MyEnum.Value)` 把枚举转成同一底层数值再生成字面量，因此写入/查询一致；字符串表达式 `$.Role = 1` 同样可用。

**LIKE 与元字符（P1-8）**

- `Query.Like(field, pattern)` 是 SQL LIKE 模式，`%` / `_` 是通配符；本引擎（与上游一致）**没有转义字符**，`\%` 无法转义。
- `Query.StartsWithLike(field, prefix)` / `Query.ContainsLike(field, substring)` 是**字面量**匹配：前缀/子串里的 `%`、`_`、`'` 都按普通字符处理（含元字符时编译成 `INDEXOF(path, lit) = 0` / `>= 0`，不含元字符时仍用可走索引的 `LIKE`）。

## 3. 不支持项（编译期直接报错，绝不静默跳过）

| 类型 / 用法 | 编译期诊断 |
|---|---|
| `object` 字段或根实体 | `PICODB002`（Error） |
| 接口类型字段（如 `IList<T>`、`IDisposable`）或抽象类字段 | `PICODB002`（Error） |
| 运行时多态集合（如 `List<BaseClass>` 中放入派生类）、动态类型名 `_type` | 不支持（设计上移除非目标 `DefaultTypeNameBinder` 与 `Type.GetType`） |
| 非 `string` 键字典（`Dictionary<int, T>` 等） | `PICODB002`（Error） |
| 其它泛型集合（`HashSet<T>`、`Queue<T>`、`IEnumerable<T>`、`ISet<T>` 等） | `PICODB002`（Error），请改用 `T[]` 或 `List<T>` |
| `Lazy<T>` 属性 / 动态代理懒加载 / DbRef `ILazy` | 不支持，使用 `PicoCollection<T>.LoadRelated` 显式批量关联 |
| 泛型参数 `T` 未特化的成员类型 | `PICODB002`（Error） |
| 自引用 / 循环实体图（`Node { Node Next }`、`Tree { List<Tree> Children }`、`A→B→A`） | `PICODB008`（Error）。**任意 back-edge 都算环**（不只回到根实体的环）：`Root{Child Child}` + `Child{Child Next}`、`Root{A A}` + `A{B B}` + `B{A A}`、以及经 `List<T>` / `Dictionary<string,T>` / 数组的嵌套环都会报错，诊断消息带环路径（`Root.Child -> Child.Next -> Child (cycle)`）。非环菱形图（同一叶子经两条属性抵达）仍正常生成。嵌套文档无法表示环，请只存对方 Id 并用 `LoadRelated` 显式解析（v0.1.2 前会递归到栈溢出） |
| `[Id]` 为 `init` / 只读 | `PICODB007`（Error），见 §1 |
| 同一实体两个 `[Index]` 生成同名索引（如 `A_B` 与 `AB` 都自动得到 `idx_ab`） | `PICODB009`（Error），给其中一个加 `Name = "..."` |
| 被映射属性的 setter 存在但不可访问（`private set` / `protected set` / `private init`） | `PICODB010`（Error），改为 `public`/`internal` 或加 `[Ignore]` |
| `Query.Eq("OwnerType", …)` 这类档位 2 `field` 实参写成 C# 属性名（而该属性有 `[Field("owner_type")]` 重命名，即不是 BSON 字段名） | `PICODB011`（**Warning**，不建议报错）：`PicoCollection<T>` 会按 `EntitySchema.FieldMap` 自动翻译成 BSON 名，所以**运行时是对的**；但 `PicoBsonCollection` 与档位 1 字符串表达式只认 BSON 名，换到那边就静默 0 条。建议改用生成的 `XxxFields.OwnerType` 常量（诊断消息直接给出该常量名） |

## 4. 编译期诊断一览（`PICODB001`–`PICODB010` 为 Error，`PICODB011` 为 Warning）

| ID | 触发条件 | 示例 |
|---|---|---|
| `PICODB001` | 实体缺少可访问的构造路径（如抽象类、仅有 `private` 构造器且参数无法映射） | `abstract partial class Foo` |
| `PICODB002` | 字段类型不受支持（`object`、接口、非 string 键字典、`HashSet<T>` 等）；只读计算属性不在此列（自动跳过），setter 不可访问也不在此列（见 `PICODB010`） | `public object Data { get; set; }` |
| `PICODB003` | 缺少 `[Id]`、`[Id]` 多于一个，或 `[Id]` 类型不受支持（支持 `int`/`long`/`Guid`/`ObjectId`/`string` 及其可空值形式） | 忘记标注 `[Id]` 或 `[Id] bool Id` |
| `PICODB004` | 字段名冲突（含 BSON 名大小写不敏感冲突，或与生成字段常量名冲突） | 两个 `[Field("Name")]` 属性 |
| `PICODB005` | 实体（或其外层包含类型）未声明 `partial` | `public class User` 未加 `partial` |
| `PICODB006` | `[Index("...")]` 引用了不存在或已被 `[Ignore]` 忽略的字段名 | `[Index("RuntimeCache")]` 指向 `[Ignore]` 属性 |
| `PICODB007` | `[Id]` 属性没有可写（`public`/`internal set`）的 setter：`init` 或只读 | `[Id] public int Id { get; init; }` |
| `PICODB008` | 循环实体图（无法用嵌套文档表达）：**任意 back-edge**（回到 DFS 路径上的任意类型），含不经过根实体的嵌套环；消息带完整环路径 | `[Entity] class Node { [Id] public int Id { get; set; } public Node Next { get; set; } }`、`Root { Child Child }` + `Child { Child Next }` |
| `PICODB009` | 同一实体内两个 `[Index]` 解析出相同索引名 | `[Index("A_B")] [Index("AB")]`（都生成 `idx_ab`） |
| `PICODB010` | 被映射属性的 setter 存在但不可访问（`private set` / `protected set`），生成代码无法赋值；不是「类型不支持」 | `public string Name { get; private set; }` |
| `PICODB011` | 档位 2 `Query.*` / `OrderBy` 的 `field` **字符串字面量**是某个实体的 C# 属性名，却不是该实体（也不是任何实体）的 BSON 字段名 —— 即 `[Field]` 重命名后的属性名（**Warning**，不是 Error） | `[Field("owner_type")] public string OwnerType { get; set; }` 之后写 `Query.Eq("OwnerType", "bug")` → 建议改用 `ItemFields.OwnerType` |

## 5. 查询语法支持

- **字符串表达式（Tier-1）**：完整支持 LiteDB 字符串语法，由同一个 AST 解释器求值，内置全部 **110** 个上游方法重载（字符串/日期/数学/类型转换/聚合/JSON/EXTEND/COALESCE/IIF/MAP/FILTER/SORT/ANY/ALL/BETWEEN/IN/LIKE 等）。
- **谓词构造器（Tier-2）**：`Query.Gt/Gte/Lt/Lte/Eq/NotEq/Like/BetweenValues/InValues/IsNull/StartsWithLike/ContainsLike` 配合生成的 `<TypeName>Fields` 字段常量类与链式 `.OrderBy(...).Skip(...).Take(...).ToList()`。
  - 注意 `Between` / `In` 两个名字已被引擎原有静态助手 `Query.Between(string, BsonValue, BsonValue)` / `Query.In(string, params BsonValue[])` 占用（返回 `BsonExpression`，走 8 位小数 JSON 格式化，遇到 decimal 会失败），因此 PicoQuery 谓词版本命名为 `BetweenValues` / `InValues`；两者支持 `int/long/double/decimal/string/bool/DateTime/Guid/ObjectId` 全精度字面量。
  - 谓词构造器生成的过滤表达式为不可变常量（如 `$.Price = { "$numberDecimal": "3.0" }`），可正常命中索引；`double` 以 `Format("R")` 全精度输出，`NaN/±Infinity` 用 `DOUBLE(...)` 函数字面量。高精度 `double` / `decimal` 谓词走索引已被测试断言（`ReviewRegressionTests.High_Precision_Double_And_Decimal_Predicates_Use_The_Index`，查 `EXPLAIN` 计划的 `index` 节点）。
  - field 实参（`Query.*`、`OrderBy`、`EnsureIndex`）会做语法校验：只接受 `Name`、`$.A.B`、`$.["name with space"]` 这类路径；含空格 / 运算符 / 引号 / 不配对括号的输入抛 `ArgumentException`。
  - **field 实参的属性名翻译（issue #1）**：生成器在 `EntitySchema<T>.FieldMap` 里写入「C# 属性路径 → BSON 路径」的静态只读表（只列 BSON 名与属性名不同的成员，如 `$.OwnerType → $.owner_type`、`$.Child.Label → $.Child.label_text`；集合成员本身如 `$.Children → $.child_list` 也在表内，但不含 `Children[*].Label` 这类要下标的形式）。**只有 `PicoCollection<T>` 使用它**：`Find(PicoQuery)`、`FindOne`、`Count(PicoQuery)`、`Exists`、`DeleteMany(PicoQuery)`、`EnsureIndex(field)`，以及 `OrderBy`/`OrderByDescending` 的字段名，都会把档位 2 的 field 实参按该表**精确匹配**（大小写不敏感）翻译成 BSON 名；重写后的表达式源码与索引声明字面相同（`$.owner_type="bug"`），`EXPLAIN` 仍命中 `idx_ownertype`。已写成 BSON 名 / 未重命名的属性名 / 不认识的字段名一律原样返回（不认识的仍然匹 0 条）。`PicoBsonCollection`（没有 schema）与**档位 1 字符串表达式**（`Find("$.OwnerType = 'bug'")`、`PicoQuery.From(...)`）**不做任何翻译**，保持与上游 LiteDB 一致的纯 JSON 路径语义。写成字面量属性名会在编译期得到 `PICODB011` 警告，提示改用 `XxxFields.OwnerType` 常量。
  - 链式分页：显式 `.Skip(n)` / `.Take(n)` 优先于 `PicoQuery.Skip/Take` 携带的值（`Skip(0)` / `Take(0)` 都有效，`Skip(0)` 可重置从 `PicoQuery` 继承的 offset）；**typed 路径（`PicoCollection<T>.Find`）与 BsonOnly 路径（`PicoBsonCollection.Find(…, int? skip = null, int? take = null)`）语义一致**（`skip ?? query?.OffsetValue ?? 0`、`take ?? query?.LimitValue`），有两条路径逐组合对比的测试；`Count()` 返回分页后的子集大小；`Any()` 用 `LIMIT 1` 短路（不计数）。
  - `PicoQuery.And()/Or()` 在 AST 层合并并把两侧各自参数文档隔离求值，`@0` 等占位符重名不会互相覆盖。
- **编译期 lambda 翻译（Tier-3，原 M5）**：当前版本未实现 lambda 表达式树翻译（刻意避免 `System.Linq.Expressions` 运行时解析），如需 lambda 风格请在 JIT 环境使用 `PicoDB.Compat` 或在应用层使用谓词构造器。
- **索引键提取与查询共用同一求值器**：`PicoEngine.EnsureIndex` 接收的 `BsonExpression` 与查询过滤条件使用完全相同的 AST 解释器实例路径。
