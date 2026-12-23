# 对比实现矩阵与公平性约束（COMPARISON_MATRIX）

## 1. 版本锁定（详见 `benchmarks/versions.lock.json`）

| 实现 | 版本 / 标识 | 映射方式 | 支持模式 | 原生依赖 |
|---|---|---|---|---|
| LiteDB.AOT（NanoDB） | 本仓库 `0.1.0` | `generated`（源生成）或 `bson-only` | JIT / Native AOT | 无（纯托管） |
| LiteDB.AOT.BsonOnly | 本仓库 `0.1.0` | `bson-only` | JIT / Native AOT | 无 |
| LiteDB upstream | NuGet `5.0.21`（源码对应 `391cc931`，tag `84065086`） | `reflection`（`BsonMapper`）或 `bson-only` | JIT（AOT 实测默认失败，见 PROBE_REPORT） | 无（纯托管） |
| SQLite embedded | `Microsoft.Data.Sqlite` `10.0.16` + `SQLitePCLRaw.bundle_e_sqlite3` `3.0.5`（SQLite `3.53.4`） | `manual`（手写参数绑定/列读取） | JIT / Native AOT | `libe_sqlite3` 动态库（AOT 发布产物外置） |

可选 KV 参照（Microsoft FASTER、RocksDB）：不是文档模型，**默认不启用，不与文档查询混比**。

## 2. 等价语义映射表（SQLite 对照表结构）

文档模型实体（LiteDB / LiteDB.AOT）：

```text
User { int Id, string Name, int Age, DateTime CreatedAt, List<string> Tags }
索引: _id (PK), Age, Name
```

SQLite 等价表（标量列 + 嵌套/数组以 JSON 列存储，遵循设计 10.4）：

```sql
CREATE TABLE users (
  Id INTEGER PRIMARY KEY,
  Name TEXT NOT NULL,
  Age INTEGER NOT NULL,
  CreatedAt TEXT NOT NULL,      -- ISO-8601 / 或 UTC 整数刻度（各场景保持一致并记录）
  Tags TEXT                     -- JSON 数组文本，不参与跨模型范围比较
);
CREATE INDEX ix_users_age ON users(Age);
CREATE INDEX ix_users_name ON users(Name);
```

- **等价查询语义**：
  - 点查：`Id = ?`（对应 `FindById(id)` / `Query.Eq("_id", id)`）。
  - 范围查询：`Age > ?` + `ORDER BY Id LIMIT 50`（与文档库 `Age > x` limit 50 的排序约定保持一致，报告中注明排序字段）。
  - 排序分页：`ORDER BY Name LIMIT 50 OFFSET n`（对应 `OrderBy(Name).Skip(n).Take(50)`）。
  - 全表计数：`SELECT COUNT(*) FROM users`（注意：无过滤 `COUNT(*)` 在 SQLite 上走优化计数，文档库 `COUNT(*)` 走引擎 `SelectAll` 扫描；报告中同时记录物化扫描行数的说明）。
- **不跨模型混比的场景**：嵌套文档内部路径查询（如 `$.Address.City`）只在文档型实现之间对比，不与 SQLite 标量列直接混比（除非双方使用等价 JSON 表达式并明确标注）。

## 3. 公平性检查清单（每项结果必须附带）

- [x] 运行模式（`JIT` 或 `AOT`）明确标注，原生可执行文件路径或 `RuntimeFeature.IsDynamicCodeSupported` 记录
- [x] 持久化级别（`balanced` 或 `durable`）及精确参数（LiteDB pragma / SQLite `journal_mode` + `synchronous`）
- [x] 映射方式（`generated` / `reflection` / `manual` / `bson-only`）
- [x] 固定种子（`42`）、文档规模、文档大小、索引定义
- [x] 独立进程运行（harness 按 `--mode ... --scenario ...` 分进程执行）
- [x] 报告 `p50 / p95 / p99` 与原始 JSON 路径
- [x] 记录未运行或失败组合的真实原因（如 LiteDB AOT `IlcTreatWarningsAsErrors=true` 失败、未 rooting POCO 运行时异常），绝不补造数字
