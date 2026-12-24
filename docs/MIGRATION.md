# 从 LiteDB v5 迁移到 LiteDB.AOT 指南

> 包名说明：原设计稿拟用 `NanoDB`，因 NuGet 上 `NanoDb` 已被 ZenProgramming.it 注册（1.0.2 / 1.0.3），经用户确认改用 **`LiteDB.AOT`**。

## 1. 磁盘文件兼容性

- **直接打开现有 LiteDB v5 数据库文件**：无需导出/导入。页存储、WAL、索引跳表与 BSON 二进制序列化保持上游原格式。
- **加密数据库**：支持 `new NanoDatabase(path, password: "...")` 打开原版加密库。
- **字段名与主键**：`[Id]` 属性写入 BSON `_id`；其余属性默认写入与属性名相同的字段（可用 `[Field("customName")]` 指定原字段名，或用 `OldName` 迁移钩子重命名）。
- **枚举**：LiteDB.AOT 默认将枚举写成 Int32（等价于上游 `mapper.EnumAsInteger = true`）。若上游库使用默认 `EnumAsInteger = false`（枚举存成字符串），读取端生成代码暂按数字读取，请在升级前将原库枚举转换或联系维护者扩展字符串枚举读取。
- **`Include` / `BsonRef` / 懒加载桩对象**：LiteDB.AOT 不支持 DbRef 自动装配和动态代理懒加载，改用显式二次查询或 `LoadRelated` 批量关联（一次 `IN` 查询，避免 N+1）。

## 2. API 对照表

| LiteDB v5 写法 | LiteDB.AOT 写法 |
|---|---|
| `new LiteDatabase("app.db")` | `using var db = new NanoDatabase("app.db");` |
| `db.GetCollection<User>()` | `var col = db.Collection(UserSchema.Instance);`（类上标注 `[Entity("...")]` 并加 `partial`） |
| `col.Insert(new User { ... })` | `col.Insert(entity)`（返回 `BsonValue`） |
| `col.Find(x => x.Age > 18)` | `col.Find(Query.Gt(UserFields.Age, 18))` 或 `col.Find("$.Age > 18")` |
| `.OrderBy(x => x.Name).Skip(10).Limit(20).ToList()` | `col.Find(...).OrderBy(UserFields.Name).Skip(10).Take(20).ToList()` |
| `col.EnsureIndex(x => x.Age)` | 类上 `[Index("Age")]`（自动创建）或 `col.EnsureIndex("$.Age")` |
| `col.Update(entity)` / `col.Upsert(entity)` / `col.Delete(id)` | `col.Update(entity)` / `col.Upsert(entity)` / `col.Delete(id)` |
| `db.BeginTrans()` / `Commit()` / `Rollback()` | `db.BeginTrans()` / `Commit()` / `Rollback()`（与 `NanoDatabase` 同实例绑定引擎事务上下文） |
| `db.FileStorage.Upload(...)` | `db.FileStorage().Upload(filename, stream)`（磁盘格式兼容 `_files`/`_chunks`） |
| `col.Include(x => x.Author)` | 先查主集合，再用外键集合 `LoadRelated(parents, p => ...)` 批量取回关联文档 |
| `BsonMapper.Global.Serialize/ToObject` | 不支持；映射由 `[Entity]` 源生成器完成。仅操作 BSON 时用 `db.GetCollection(name)` |

## 3. 注意事项

1. **`init` 主键不再支持（v0.1.2 起为编译期错误 `NANODB007`）**：C# 禁止在 lambda 中给 `init` 属性赋值，之前生成的 `SetId` 是静默空实现（`Insert` 后实体 `Id` 仍为 0）。现在请把 `[Id]` 改成 `{ get; set; }`（`internal set` 也可以），生成器会在 `Insert` / `Insert(IEnumerable)` / `InsertBulk` / `Upsert` 后把 `_id` 回写到实例。只读计算属性（`get`-only）则自动跳过，不再报 `NANODB002`。
2. **string 主键必须显式赋值**：`[Id] string` 不参与自增；未赋值（`null` / `""`）时 `Insert` 抛 `ArgumentException`（以前会走到引擎内部报 `Invalid BSON data type 'Null' on field '_id'` 之类的底层错误）。
3. **null 语义（v0.1.2 修正）**：引用类型成员为 `null` 时字段不写入，读回是 CLR `null`（以前会变成 `new T()` / 空集合 / `""`）；`""` 保留为空字符串不再写成 null。自定义实体里如果依赖"读回非 null 默认实例"，请改为 `??=` 或给属性默认值并在读取后判断。
4. **外部数据文件移动**：若数据库旁存在 `<filename>-log`（WAL 日志），请将 `-log` 文件一并拷贝，或先正常关闭数据库完成 checkpoint。
5. **JIT LINQ 需求**：核心包刻意不提供 `IQueryable`；如仅需在 JIT 服务中做内存 LINQ 过滤，可引用可选包 `LiteDB.AOT.Compat` 的 `WhereLinq` / `OrderByLinq` 扩展。
