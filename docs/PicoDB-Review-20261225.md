# PicoDB (nano-db) 第三轮代码评审结论与修复清单

仓库：https://github.com/cnefan31/nano-db
分支：main ｜ HEAD：`b88be20` ｜ 版本：0.1.3 ｜ 评审日期：2026-12-25
评审轮次：R3（对应 R1 = 2026-12-23 首轮，R2 = 2026-12-24 修复后复核）
用途：交付给开发者 / 编码 AGENT 作为修复依据

---

## 0. 审阅范围与可信度边界

### 0.1 本轮实际读过的内容

- `src/PicoDB.Generators/EntityGenerator.cs`（全文）
- `src/PicoDB/Mapping/BsonValueHelper.cs`（全文）
- `src/PicoDB/Facade/PicoFind.cs`（全文）
- `src/PicoDB/Facade/PicoCollection.cs`（Insert / InsertBulk / FlushBatch / RemoveDefaultId / FindInternal / CountInternal / ExistsInternal / PicoBsonCollection.Find）
- `src/PicoDB/Facade/PicoQuery.cs`（NormalizePath / ValidatePath / ToLiteral）
- `src/PicoDB/Engine/Services/TransactionService.cs`（全文）
- `tests/PicoDB.Generators.Tests/DiagnosticTests.cs`（全文）
- `docs/SUPPORT_MATRIX.md`、`docs/ARCHITECTURE_DIFF.md`
- `.github/workflows/nightly-perf-gate.yml`、`README.md`
- 提交历史与提交信息：`ce567ed`（v0.1.2 修复）、`b88be20`（v0.1.3 更名）

### 0.2 未独立验证（不得当作已确认结论）

- 96 个测试未复跑；提交信息中的「95 → 96 全绿」未独立验证。
- GitHub Actions Run 未核实；三平台 AOT 结果沿用文档声明。
- 基准数值未复跑；`docs/BENCHMARK_REPORT.md` 本轮未重读。
- `ReviewRegressionTests` 未读全文（P1-10 高精度谓词走索引的断言仅见文档描述）。
- 109 个引擎文件与上游 v5.0.21 的逐字节 diff 未做（本轮只读了 `TransactionService.cs`）。
- 抓取管道会吞掉反斜杠；涉及转义的判断以「结构与测试是否存在」为准，不逐字符断言。

---

## 1. 总体结论

**实质性改善，不是敷衍修复。** R1 的 4 个 P0 中 3 个真修且带测试，1 个部分修；P1 绝大多数落地；命名阻塞项已关闭。

但**新引入一处存储引擎行为改动未纳入合规审计，且只治症状未治根因**；加上环检测覆盖不全，这两项是发布前必须闭环的。

| 维度 | R1 评级 | R3 评级 |
|---|---|---|
| 架构分层与策略执行 | A | A |
| AOT / 裁剪合规 | A | A |
| 映射层正确性 | C | **B+** |
| 测试设计 | A- | B+（差分断言有弱化） |
| 文档一致性 | — | **C+**（多处与代码不符） |
| 发布就绪度 | C | **B-** |

核心判断：剩余两个 P0 有共同特征——**修复停在「不崩」而没到「正确」**。环检测只挡了经过根的环；事务清理只挡了异常没保证原子性。

---

## 2. 已验证修复清单（逐条对应 R1 编号）

| R1 编号 | 状态 | 代码证据 |
|---|---|---|
| P0-1 null 语义 | ✅ 真修 | `ReadString` 返回 `null`；写侧 `if (__s != null)`，`""` 存空串；`ReadExpression` 引用类型 `IsNull ? default(T) : core`；`ReadComposite` 改为 `IsDocument ? construct : default(fq)`，三元守卫真实生效 |
| P0-2 init-only Id | ✅ 真修 | `PICODB007` 拒绝 init / get-only Id；`SetIdOrClone` 契约删除；`SetId` 恒为真实赋值；两个专项测试 |
| P0-3 string 主键 | ✅ 真修 | `TryGetIdInfo` 输出 `autoIdSupported=false`；`RemoveDefaultId` 显式抛 `ArgumentException`；测试断言生成 `AutoIdSupported = false` |
| P0-4 循环实体 | ⚠️ **部分修** | 见 R1（本文档第 3 节） |
| P1-1 get-only 属性 | ✅ | `CollectPublicProperties(requireSetter)` 分流；测试断言 `Display` 不出现在生成代码 |
| P1-2 InsertBulk | ✅ | `ownTransaction = _engine.BeginTrans()` 复用外层事务；`FlushBatch` 内 `ApplyId` 回写 Id |
| P1-3 / P1-4 分页 | ⚠️ 部分修 | typed 改 `int?`；BsonOnly 的 take 已统一，**skip 未统一**（见 R3） |
| P1-5 Any() | ✅ | `ExistsInternal` 走 `Limit=1`；`Take(0)` 直接返回 false |
| P1-6 Count 空集合 | ✅ | 增加 `reader.Current != null && reader.Current.IsDocument` 守卫 |
| P1-7 enum | ✅ | 写入 `EnumNumericCast`、读取 `IsLongBackedEnum`、查询 `EnumToNumber` 三处口径一致（含 uint / long / ulong） |
| P1-8 LIKE 元字符 | ✅ | 含元字符时编译为 `INDEXOF` 字面量匹配；文档明确引擎无转义符 |
| P1-9 DateTime | ✅ 主路径 | `NormalizeDateTime`：Unspecified→UTC、Local→UTC；写入与 `ToBsonValue` 均走它（`ToLiteral` 未统一，见 R5） |
| P1-10 高精度谓词 | ✅ 声明 | 文档称有 `EXPLAIN` 索引断言测试；本轮未读该测试，标为「按声明接受」 |
| P1-12 field 校验 | ✅ | `NormalizePath` / `ValidatePath` 完整语法校验，非法输入抛 `ArgumentException` |
| ENG-2 增量性 | ✅ | per-entity `RegisterSourceOutput` + `WithComparer(SymbolEqualityComparer.Default)`；计数器改 `ref`；tracked-steps 测试断言第二次全 Cached / Unchanged |
| ENG-3 可空标注 | ⚠️ 部分 | 生成代码 `#nullable enable annotations`；但 annotation 被主动抹除（见 R4） |
| ENG-4 转义 | ✅ | `EscapeString` 完整 switch + 控制字符 `\uXXXX` 兜底 + `JsonQuote`；测试覆盖引号 / 反斜杠 / 换行 / 中文 / 标点，并断言生成代码可编译 |
| ENG-5 索引名碰撞 | ✅ | `PICODB009` + 两个测试（碰撞报错、显式命名可通过） |
| ENG-1 nightly 门禁 | ✅ 诚实部分修 | 改 hosted runner、`contents: read`、跑真实对比矩阵；主动声明未端到端验证（baseline 录于 macOS，跨机器 `check_regression` 退出码 3），schedule 关闭仅 `workflow_dispatch`。此处理方式认可 |
| BLOCK-1 命名 | ✅ 关闭 | 全量更名 PicoDB；README / NOTICE / MIGRATION §4 齐备；NuGet `PicoDB` 查为 404，ID 可用 |

---

## 3. 残留与新发现

### R1【P0】环检测只覆盖「回到 root」的环，嵌套环仍栈溢出

**位置**：`src/PicoDB.Generators/EntityGenerator.cs` → `FindCyclePath` / `WriteNonNullableStatement` / `ReadComposite`

**证据**：

```csharp
// 判定条件是「回到根实体」，而不是「回到 onPath 上任意类型」
private static string FindCyclePath(INamedTypeSymbol root)
{
    ...
    return Visit(root, root, onPath, path) ? string.Join(" -> ", path) : null;

    bool Visit(INamedTypeSymbol current, INamedTypeSymbol target, ...)
    {
        onPath.Add(current);
        foreach (var p in CollectMappableProperties(current))
            foreach (var nt in ExpandType(p.Type))
            {
                if (SymbolEqualityComparer.Default.Equals(nt, target)) { ... return true; }
                if (... && !onPath.Contains(nt)) { ... }   // 只是防止 DFS 自身无限递归
            }
        onPath.Remove(current);
        return false;
    }
}
```

`onPath` 只保护 DFS，**发射阶段（`WriteNonNullableStatement` / `ReadComposite`）没有任何环守卫或深度上限**。

**现有测试为何漏掉**：三个 PICODB008 用例恰好全部经过 root
（`Node.Next`、`List<Tree>`、`A.Child → B.Parent → A` 其中 A 是 root）。

**未覆盖的反例**：

```csharp
// 反例 1：嵌套类型自引用（环不含 root）
[Entity("roots")]
public partial class Root { [Id] public int Id { get; set; } public Child Child { get; set; } }
public class Child { public Child Next { get; set; } }

// 反例 2：不经过 root 的互引用
[Entity("roots")]
public partial class Root { [Id] public int Id { get; set; } public A A { get; set; } }
public class A { public B B { get; set; } }
public class B { public A A { get; set; } }
```

**推演**：`Visit(Child)` 时 `Child` 已在 `onPath` → 跳过 → 返回 false → 不报诊断 →
`WriteNonNullableStatement(Child)` → 属性 `Next`（类型 Child）→ 无限递归 → 生成器栈溢出。

**附加问题**：`docs/SUPPORT_MATRIX.md` §3 明确写 `A→B→A` 会报 PICODB008，
**文档承诺大于实现**。

**修复方向**：
1. 判定改为「回到 `onPath` 上任意类型」——任何 back-edge 即环，报告完整路径。
2. 或在发射阶段加深度上限 + 显式诊断兜底（双保险）。
3. 保留非环菱形图（`Diamond { Leaf First; Leaf Second; }`）必须继续通过。

**验收**：
- [ ] 反例 1、反例 2 均产生 PICODB008，生成器不崩溃。
- [ ] 现有三个 PICODB008 测试与 `Non_Cyclic_Diamond_Graph_Still_Emits` 保持通过。
- [ ] `SUPPORT_MATRIX.md` §3 描述与实现一致。

---

### R2【P0】引擎第三处非命名空间改动未纳入审计，且只治症状

**位置**：`src/PicoDB/Engine/Services/TransactionService.cs` → `Dispose(bool)`；
`docs/ARCHITECTURE_DIFF.md` §2

**证据（新增的吞异常块）**：

```csharp
protected virtual void Dispose(bool dispose)
{
    ...
    try
    {
        if (_state == TransactionState.Active && _snapshots.Count > 0)
        {
            foreach (var snapshot in _snapshots.Values.Where(x => x.Mode == LockMode.Write))
            {
                _disk.DiscardDirtyPages(...);
                _disk.DiscardCleanPages(...);
            }
            foreach (var snapshot in _snapshots.Values.Where(x => x.Mode == LockMode.Read))
            { ... page.Buffer.Release(); ... }
        }
    }
    catch (Exception ex)
    {
        LOG(ex.Message, "TRANSACTION");   // 显式 Dispose 与终结器两条路径都吞
    }
    ...
}
```

**问题 1：合规审计文档已失真。**
`ARCHITECTURE_DIFF.md` §2 仍写「109 文件中 107 仅命名空间改动，仅 **2** 个文件存在非命名空间改动（均为 SYSLIB0060）」。
实际已有第三处，且它是**行为改动**而非编译兼容修复。该文档是红线 #1 的举证材料，必须准确。

**问题 2：根因未处理，原子性未证明。**
提交信息自述根因：`Commit()` 在 WAL 写入阶段抛 IOException 后事务仍为 `Active`，
页面已由 `DiskService.WriteLogDisk` 发布到可读缓存。对照 `Commit()` 代码：

```csharp
public void Commit()
{
    ENSURE(_state == TransactionState.Active, ...);
    if (_mode == LockMode.Write || _transPages.HeaderChanged)
    {
        lock (_header)
        {
            var count = this.PersistDirtyPages(true);   // 此处抛出 → 后续全部跳过
            if (count > 0) _walIndex.ConfirmTransaction(...);
        }
    }
    foreach (var snapshot in _snapshots.Values) snapshot.Dispose();
    _state = TransactionState.Committed;   // 抛异常时不会执行，_state 仍 Active
}
```

`PersistDirtyPages` 的 `source()` 迭代中已执行 `page.Item.TransactionID = _transactionID`、
`UpdateBuffer()`、部分页写入 log 并记入 `_transPages.DirtyPages`。
**未提交页对后续读者是否可见、是否被回滚，没有任何证明。**
新增测试 `FailedCommit_ThenDisposeAndFinalize_DoesNotThrowOnCleanupPath` 只断言「不抛异常」，
不断言原子性与数据完整性——这是把崩溃换成了静默。

**问题 3：catch 范围过宽，导致资源静默泄漏。**
try 包住整个嵌套 foreach：第一个 write snapshot 抛出后，
**后续所有 write snapshot 与全部 read snapshot 的 buffer 都不会释放**。
原来是响亮地抛，现在是静默泄漏。

**问题 4：显式 Dispose 也被吞。**
`dispose == true` 路径同样降级为 LOG，把可诊断的状态错误藏起来。
终结器不抛是对的，但应只在 `dispose == false` 时吞。

**修复方向**：
1. `Commit()` 失败路径显式转 `Aborted` 并走受控回滚，或标记引擎进入需 recovery 状态；
   不要留 `Active` 让 `Dispose` 兜底。
2. `Dispose` 改 per-resource best-effort：每个 snapshot / buffer 单独 try/catch + continue，
   保证其余资源仍被释放。
3. 吞异常仅限终结器路径（`dispose == false`）；显式 Dispose 应抛出或聚合上报。
4. 与上游 LiteDB 同场景做差分，明确「这是上游潜伏 bug，我们的处置是 X」。
5. 更新 `ARCHITECTURE_DIFF.md`（2 → 3 处，含理由 / 等价性 / 风险）与 `CRASH_RECOVERY_NOTES.md`。

**验收**：
- [ ] 新增测试：Commit 中途失败后，**未提交数据对后续读者不可见**（原子性断言，而非仅「不抛」）。
- [ ] 新增测试：Commit 失败后 Dispose，所有 snapshot / buffer 引用计数归零（无泄漏）。
- [ ] 新增测试：显式 Dispose 路径的状态错误仍可被观测（抛出或日志 + 断言）。
- [ ] `FailedCommit_ThenDisposeAndFinalize_DoesNotThrowOnCleanupPath` 保留。
- [ ] `ARCHITECTURE_DIFF.md` 与 `CRASH_RECOVERY_NOTES.md` 更新完毕。

---

### R3【P1】BsonOnly 的 `Skip(0)` 仍不能重置

**位置**：`src/PicoDB/Facade/PicoCollection.cs` → `PicoBsonCollection.Find`

**证据**：

```csharp
// 签名仍是 int skip = 0（typed 路径已改 int?）
public List<BsonDocument> Find(PicoQuery? query = null, string? orderByField = null,
                               bool descending = false, int skip = 0, int take = -1)
{
    ...
    var off = skip > 0 ? skip : (query?.OffsetValue ?? 0);   // skip=0 无法重置
    if (off > 0) q.Offset = off;
    var lim = take >= 0 ? take : query?.LimitValue;          // take 已统一
    ...
}
```

**影响**：`Find(q, skip: 0)` 在 q 携带 `Skip(10)` 时仍取 10；
而 `SUPPORT_MATRIX.md` §5 声称「`Skip(0)` / `Take(0)` 都有效」。

**修复**：签名改 `int? skip = null, int? take = null`，与 `FindInternal` 同口径 `skip ?? query?.OffsetValue ?? 0`。

**验收**：
- [ ] typed 与 BsonOnly 两条路径在 `Skip(0)` / `Take(0)` / 未设置 三种情形下结果一致。

---

### R4【P1】可空性契约不成立（annotation 被抹除）

**位置**：`EntityGenerator.cs` → `StripAnnotations`；生成代码 `#nullable enable annotations`

**证据**：

```csharp
private static ITypeSymbol StripAnnotations(ITypeSymbol type) =>
    type == null ? null : type.WithNullableAnnotation(NullableAnnotation.None);
```

**影响**：`string` 与 `string?` 被一视同仁。
`public string Name { get; set; } = ""`（非可空声明）在字段缺失时被赋 `null`，
而生成代码用 `annotations`-only 模式（只标注不告警）→
**消费方即使开启 `Nullable=enable` 也收不到任何警告**，静态契约与运行时行为不符，
NRE 风险转嫁调用方。

P0-1 的修复方向正确，但正确解法是**按 annotation 分流**，而非统一返回 null。

**修复方向（择一并文档化）**：
- A. 保留 annotation：`T?` 缺失 → null；非可空 `T` 缺失 → 回落默认值（`""` / `new T()`），并在 SUPPORT_MATRIX 声明。
- B. 保留 annotation：非可空引用成员在可能读回 null 时报编译期诊断，要求声明为 `T?`。

**验收**：
- [ ] `string` 与 `string?` 成员在字段缺失时行为按所选策略区分，且有测试。
- [ ] 开启 `Nullable=enable` 的消费项目不会拿到「声明非空实际为 null」的静默值。
- [ ] SUPPORT_MATRIX 增补可空性契约条目。

---

### R5【P1】`ToLiteral` 的 DateTime 未复用 `NormalizeDateTime`

**位置**：`src/PicoDB/Facade/PicoQuery.cs` → `ToLiteral`；`BsonValueHelper.FromDateTimeOffset`

**证据**：

```csharp
case BsonType.DateTime:
    return $"DATE('{value.AsDateTime.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)}')";
```

```csharp
public static DateTimeOffset FromDateTimeOffset(BsonValue? value)
{
    if (value == null || value.IsNull) return default;
    return value.AsDateTime.ToUniversalTime();
}
```

**影响**：写入侧已统一 `NormalizeDateTime`（Unspecified→UTC），
查询字面量侧仍用 `ToUniversalTime()`（Unspecified 按本地时区）。
常见入口经 `ToBsonValue` 已归一化，因此暂时一致；但两套归一化逻辑并存是漂移隐患，
任何直接传入未归一化 `BsonValue` 的调用点都会不一致。

**修复**：两处统一改调 `BsonValueHelper.NormalizeDateTime`。

**验收**：
- [ ] Utc / Local / Unspecified 三种 Kind 在「写入 → 字面量查询 → 读回」全链路一致。
- [ ] 变更进程时区环境变量后结果不变。

---

### R6【P1】集合在「非 null 但类型不符」时返回空集合而非 null

**位置**：`EntityGenerator.cs` → `ReadExpression`

**证据**：

```csharp
// List<T> 的 core：非 Array 时给空集合
core = $"({bsonExpr}.IsArray ? new {listType}(...) : new {listType}())";
// 外层守卫只看 IsNull
return $"({bsonExpr}.IsNull ? default({FullName(t)}) : {core})";
```

对比 `ReadComposite` 同场景返回 `default(fq)`（null）。

**影响**：BSON 值是字符串 / 数字（schema 漂移或手工写入）时，
`List<T>` / `T[]` / `Dictionary` / `byte[]` 得到空集合，嵌套对象得到 null——两条路径策略不一致。

**修复**：统一「类型不符 → null」（或抛可诊断异常），与 `ReadComposite` 对齐。

**验收**：
- [ ] 字段类型不符时，嵌套对象 / 列表 / 数组 / 字典 / byte[] 行为一致，且有测试。

---

### R7【P2】差分断言强度被下调，需补偿

**证据**：`b88be20` 提交信息——「无 ORDER BY 的过滤结果改多重集比较（索引遍历顺序依赖共享跳表随机层级器）」。

**评价**：理由成立（无 ORDER BY 时顺序未定义），但这确实弱化了断言。
异常类型按角色比较（`PicoException ≡ LiteException`）合理，无需回退。

**修复方向**：
- 带 ORDER BY 的场景保持严格 `SequenceEqual`。
- 无 ORDER BY 场景额外断言「排序后序列相等 + 计数相等」，避免多重集比较掩盖重复 / 丢失。

**验收**：
- [ ] 差分测试中 ORDER BY 场景为严格顺序断言。
- [ ] 无序场景同时断言计数与排序后序列。

---

### R8【P2】诊断分类与测试脆弱性

1. **私有 setter 报 PICODB002（类型不支持），分类误导。**
   `public string Name { get; private set; }` 会进入 mappable 集合（`requireSetter` 只判 `!= null`），
   随后因 accessibility 报「类型不支持」。
   修复：独立诊断 ID（如 PICODB010「setter 不可访问」），或像 get-only 一样自动跳过。
   - [ ] 私有 setter 场景有明确、分类正确的诊断或跳过行为，并有测试。

2. **源码文本断言脆弱。**
   `Generator_Has_No_Static_Mutable_Fields_And_Uses_PerEntity_Output` 通过
   `LocateGeneratorSource()` 从磁盘读源码 + `Assert.DoesNotContain("entities.Collect()")` 断言，
   依赖仓库布局，在打包 / 发布目录运行会失败。
   tracked-steps 那个测试才是正解。
   - [ ] 移除文本断言与磁盘路径依赖，保留 tracked-steps 增量测试。

---

## 4. 文档一致性校准（文档是合规证据，必须准确）

| 文档 / 位置 | 问题 | 动作 |
|---|---|---|
| `docs/ARCHITECTURE_DIFF.md` §2 | 仍写「仅 2 处非命名空间改动」，实际已有第三处（R2） | 更新为 3 处，补理由 / 等价性 / 风险 |
| `docs/SUPPORT_MATRIX.md` §2 基元行 | 仍写「`""` 与上游一致写成 null（EmptyStringToNull=true）」，与 §2.1「`""` 写成空字符串」**自相矛盾** | 修正 §2 |
| `docs/SUPPORT_MATRIX.md` §3 | 声称 `A→B→A` 报 PICODB008，实际不经过 root 时不报（R1） | 修实现后保留描述，或先修正描述 |
| `docs/SUPPORT_MATRIX.md` §5 | 声称 `Skip(0)` 都有效，BsonOnly 路径不成立（R3） | 修实现后保留描述 |
| `PicoQuery.InvalidPath` 错误信息 | 仍写 "not a valid **LiteDB** field path"，更名遗漏 | 改为 PicoDB（或明确「LiteDB 兼容语法」） |

---

## 5. 建议修复顺序

1. **第一轮（P0）**：R1 环检测 → R2 事务原子性 + 审计文档
2. **第二轮（P1 契约）**：R4 可空性策略 → R3 BsonOnly skip → R5 DateTime 归一化统一 → R6 类型不符策略
3. **第三轮（P2）**：R7 差分断言补偿 → R8 诊断分类与测试脆弱性
4. **第四轮**：第 4 节全部文档校准
5. **发布前**：第 6 节清单逐项勾选

---

## 6. 发布前最小清单

- [ ] R1：任意 back-edge 即环；补嵌套自引用 / 非 root 互引用测试；菱形图仍通过。
- [ ] R2：Commit 失败走受控回滚或标记 recovery；**原子性断言**测试到位。
- [ ] R2：Dispose 改 per-resource best-effort；吞异常仅限终结器路径；无 buffer 泄漏测试。
- [ ] R2：`ARCHITECTURE_DIFF.md` 更新为 3 处引擎改动 + 理由 + 风险；`CRASH_RECOVERY_NOTES.md` 同步。
- [ ] R3：BsonOnly skip 改 `int?`，两条路径分页语义一致。
- [ ] R4：可空性策略确定并实现，写入 SUPPORT_MATRIX，有测试。
- [ ] R5 / R6：DateTime 归一化与「类型不符」策略统一。
- [ ] R7：ORDER BY 严格顺序断言；无序场景补计数 + 排序后序列断言。
- [ ] R8：私有 setter 诊断分类正确；移除源码文本断言。
- [ ] 第 4 节 5 处文档 / 文案校准全部完成。
- [ ] 三平台 AOT 发布零 IL 警告 + **实际执行** smoke（保持现有 CI 强度，不得放宽）。
- [ ] 全部测试复跑通过（本轮 96 个未独立复跑）。
- [ ] 差分测试、崩溃恢复测试全绿。
- [ ] NuGet `PicoDB` 已确认 404 可用；发布前再核一次保留前缀与商标风险。
- [ ] nightly 门禁：要么在目标 runner 上 bootstrap baseline 并启用，要么保持「未启用」的诚实标注（当前状态可接受）。

---

## 7. 一句话结论

这轮修复质量高、证据链清楚，P0 从「静默错乱」变成了「编译期拒绝」，方向完全正确。
剩下两个 P0 有共同特征——**修复停在「不崩」而没到「正确」**：
环检测只挡了经过根的环，事务清理只挡了异常没保证原子性。
把这两处从「不崩」推到「正确」，再校准文档，就可以发了。