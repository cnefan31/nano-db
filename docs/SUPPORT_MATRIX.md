# LiteDB.AOT 支持矩阵（SUPPORT_MATRIX）

> 生成器：`LiteDB.AOT.Generators`（随主包 `LiteDB.AOT` 自动附带于 `analyzers/dotnet/cs`，无需单独安装）。
> 所有映射代码在编译期生成，`Insert/Find/Update/Upsert` 进出引擎的数据类型均为 `BsonDocument`，运行时零反射。

## 1. 支持的属性与实体形态

| 项 | 支持情况 | 说明 |
|---|---|---|
| 实体声明 | 必须 `partial class` 并标注 `[Entity]` 或 `[Entity("collection_name")]` | 位置参数 `record class` 同样支持（生成器匹配同名属性构造参数） |
| `[Id]` 类型 | `int`（默认自增 Int32）、`long`（自增 Int64）、`Guid`（自增 Guid）、`ObjectId`（自增 ObjectId）、`string`（不自动生成，需显式赋值） | 存储字段固定为 `"_id"`（与 LiteDB v5 磁盘格式兼容） |
| `Id` 为 `init` 属性 | 支持转换器读写；`Insert` 返回生成的 `BsonValue` | **C# 语言限制**：lambda 内给 `init` 属性赋值编译报错 `CS8852`，因此生成的 `SetId` 为空实现，自动生成的 `_id` 通过 `Insert` 返回值返回；若希望插入后原地回填实体属性，请使用 `{ get; set; }`（设计稿 5.2 示例使用 `init`，已在迁移文档注明） |
| 属性访问器 | 需有可访问的 `set` 或 `init`（`public` 或 `internal`） | 仅 `get` 只读属性不受支持（NANODB002） |
| 公共字段（field） | 默认只映射公共属性；如需持久化字段请包装为属性 | 与设计稿 5.2 属性示例一致 |

## 2. 字段类型支持矩阵

| 类别 | 类型 | BSON 存储形式（与上游兼容） |
|---|---|---|
| 基元 | `bool` `int` `long` `double` `decimal` `string` `byte[]` | Boolean / Int32 / Int64 / Double / Decimal / String / Binary。空字符串 `""` 与上游默认行为一致写成 `null`（上游 `EmptyStringToNull=true`） |
| 小整数 | `short` `ushort` `byte` `sbyte` `uint` `float` | Int32（`uint` 为 Int64，`float` 为 Double） |
| 日期与时间 | `DateTime` `DateTimeOffset` `TimeSpan` | DateTime（UTC 毫秒精度）；`DateTimeOffset` 按上游规则存 UTC DateTime（读取为本地时间偏移恢复的 UTC 时刻）；`TimeSpan` 存 Ticks（Int64） |
| 标识 | `Guid` `ObjectId` | Guid / ObjectId |
| 枚举 | 任意枚举类型（含 `Nullable<enum>`） | Int32（与 `EnumAsInteger=true` 兼容，确保字符串索引表达式 `$"$.Role = 1"` 可直接比较；读取兼容数字 BSON 值） |
| 可空值 | `Nullable<T>` / `T?` | BSON 值或缺失字段（与上游 `SerializeNullValues=false` 一致：null 属性默认不写入字段，读取时返回默认值/`null`） |
| 数组与列表 | `T[]`、`List<T>`（含嵌套 `List<List<T>>` 或实体列表） | BSON Array |
| 字典 | `Dictionary<string, T>`（键**限 string**） | BSON Document（字段名 = 字典键） |
| 嵌套复合类型 | 普通嵌套类、`record`、位置参数 `record`、`partial` 与否均可（嵌套类型不需要 `[Entity]` 或 `partial`，只需有可访问构造路径和可写属性） | BSON Document |
| 原生 BSON | `BsonValue`、`BsonDocument`、`BsonArray` | 原样存储/读取 |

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

## 4. 编译期诊断一览（全部 Severity = Error）

| ID | 触发条件 | 示例 |
|---|---|---|
| `NANODB001` | 实体缺少可访问的构造路径（如抽象类、仅有 `private` 构造器且参数无法映射） | `abstract partial class Foo` |
| `NANODB002` | 字段类型不受支持（`object`、接口、非 string 键字典、`HashSet<T>`、只读属性等） | `public object Data { get; set; }` |
| `NANODB003` | 缺少 `[Id]`、`[Id]` 多于一个，或 `[Id]` 类型不受支持（支持 `int`/`long`/`Guid`/`ObjectId`/`string` 及其可空值形式） | 忘记标注 `[Id]` 或 `[Id] bool Id` |
| `NANODB004` | 字段名冲突（含 BSON 名大小写不敏感冲突，或与生成字段常量名冲突） | 两个 `[Field("Name")]` 属性 |
| `NANODB005` | 实体（或其外层包含类型）未声明 `partial` | `public class User` 未加 `partial` |
| `NANODB006` | `[Index("...")]` 引用了不存在或已被 `[Ignore]` 忽略的字段名 | `[Index("RuntimeCache")]` 指向 `[Ignore]` 属性 |

## 5. 查询语法支持

- **字符串表达式（Tier-1）**：完整支持 LiteDB 字符串语法，由同一个 AST 解释器求值，内置全部 **110** 个上游方法重载（字符串/日期/数学/类型转换/聚合/JSON/EXTEND/COALESCE/IIF/MAP/FILTER/SORT/ANY/ALL/BETWEEN/IN/LIKE 等）。
- **谓词构造器（Tier-2）**：`Query.Gt/Gte/Lt/Lte/Eq/NotEq/Like/BetweenValues/InValues/IsNull/StartsWithLike/ContainsLike` 配合生成的 `<TypeName>Fields` 字段常量类与链式 `.OrderBy(...).Skip(...).Take(...).ToList()`。
  - 注意 `Between` / `In` 两个名字已被引擎原有静态助手 `Query.Between(string, BsonValue, BsonValue)` / `Query.In(string, params BsonValue[])` 占用（返回 `BsonExpression`，走 8 位小数 JSON 格式化，遇到 decimal 会失败），因此 NanoQuery 谓词版本命名为 `BetweenValues` / `InValues`；两者支持 `int/long/double/decimal/string/bool/DateTime/Guid/ObjectId` 全精度字面量。
  - 谓词构造器生成的过滤表达式为不可变常量（如 `$.Price = { "$numberDecimal": "3.0" }`），可正常命中索引；`double` 以 `Format("R")` 全精度输出，`NaN/±Infinity` 用 `DOUBLE(...)` 函数字面量。
  - `NanoQuery.And()/Or()` 在 AST 层合并并把两侧各自参数文档隔离求值，`@0` 等占位符重名不会互相覆盖。
- **编译期 lambda 翻译（Tier-3，原 M5）**：当前版本未实现 lambda 表达式树翻译（刻意避免 `System.Linq.Expressions` 运行时解析），如需 lambda 风格请在 JIT 环境使用 `LiteDB.AOT.Compat` 或在应用层使用谓词构造器。
- **索引键提取与查询共用同一求值器**：`LiteEngine.EnsureIndex` 接收的 `BsonExpression` 与查询过滤条件使用完全相同的 AST 解释器实例路径。
