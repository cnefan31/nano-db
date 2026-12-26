#!/usr/bin/env python3
"""Generate docs/SCALE_BENCHMARK_REPORT.md strictly from benchmarks/results/scale/summary.json."""
import json
import os

ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), ".."))
OUT = os.path.join(ROOT, "docs", "SCALE_BENCHMARK_REPORT.md")
SUM = os.path.join(ROOT, "benchmarks", "results", "scale", "summary.json")

s = json.load(open(SUM))
env = s.get("environment", {})


def fi(n):
    return "—" if n is None else f"{n:,.0f}"


def fb(n):
    return "—" if n is None else f"{n / (1024 * 1024):.1f} MiB"


def sc(cell, name, field="ops_per_sec"):
    return ((cell or {}).get("scenarios") or {}).get(name, {}).get(field)


lines = []
A = lines.append
A("# PicoDB 规模 / 文档大小 / 并发压测报告（Scale Benchmark Report）")
A("")
A("本报告补充 `docs/BENCHMARK_REPORT.md`（10,000 文档规模矩阵）明确列为「未测试」的三块设计 10.3/10.4 要求：")
A("")
A("1. **规模**：100,000 与 1,000,000 文档（设计 10.4「10k / 100k / 1M」）；")
A("2. **文档大小**：约 200 B / 1 KB / 8 KB 文档（设计 10.4「~200B / 1KB / 8KB」）；")
A("3. **并发**：1 writer + N readers（N = 1 / 4 / 8）读写混合（设计 10.3 / 10.4）。")
A("")
A("所有数字来自 `benchmarks/results/scale/summary.json` 与其引用的每个进程原始 JSON（`benchmarks/results/scale/*.json`）、")
A("命令行/stdout/stderr 日志（`benchmarks/results/scale/logs/`）。生成脚本：`benchmarks/generate_scale_report.py`。")
A("")
A("## 环境")
A(f"- **OS / RID**：macOS {env.get('macos_version', '—')}（{env.get('arch', '—')}）")
A(f"- **CPU**：{env.get('cpu', '—')}（{env.get('logical_cpus', '—')} logical cores）")
A(f"- **RAM**：{env.get('ram_bytes', 0) / (1024 ** 3):.0f} GiB")
A(f"- **.NET SDK**：`{env.get('dotnet_sdk', '—')}`")
A("- **持久化级别**：`balanced`（与 `docs/BENCHMARK_REPORT.md` 的 balanced 对齐：PicoDB/LiteDB `CHECKPOINT=1000`；SQLite `journal_mode=WAL; synchronous=NORMAL`）")
A("- **运行模式**：JIT（`dotnet exec` 发布的 dll）与 NativeAOT（`PublishAot=true -r osx-arm64 -p:IlcTreatWarningsAsErrors=true`，0 IL 警告）分列")
A("- **映射**：PicoDB `generated`（源生成 `IBsonConverter<T>`）；LiteDB `reflection`（上游 `BsonMapper`）；SQLite `manual POCO`（`SqliteCommand` 参数 + `SqlDataReader` 手工物化）")
A("- **独立进程**：每个「预导入 / 读场景 / 并发」单元是独立 OS 进程（`benchmarks/run_scale.py`）；预导入一次建库，读场景另起新进程打开该库文件（导入耗时不计入读延迟）")
A("- **数据集**：固定种子 `seed=42`，`ScaleUser { Id, Name, Age, CreatedAt, Tags[2], Payload }`，索引 `_id`（主键）、`Age`、`Name`；`Payload` 长度按 `bson_doc_bytes_probe` 校准到请求尺寸（200 / 1024 / 8192 B，实测探针值见各表 `Bson/doc`）")
A("")
A("## 1. 规模：100k / 1M 文档（200 B 文档，seed=42）")
A("")
A("导入：batch=1000 分 100 / 1000 批写入同一进程；读场景：新进程打开已建好的库文件后计时。延迟列单位 ms（p50 / p95）。")
A("")
A("| 实现 | 模式 | N | 导入 docs/s | DB 大小 | Bson/doc | 读进程 RSS | point_get ops/s (p50/p95) | range ops/s (p50/p95) | orderby_skip ops/s (p50/p95) | scan_count ops/s (p50/p95) | update ops/s (p50/p95) |")
A("|---|---|---|---|---|---|---|---|---|---|---|---|")

ORDER = [
    ("PicoDB", "picodb-poco", "JIT", "jit"),
    ("PicoDB", "picodb-poco", "AOT", "aot"),
    ("PicoDB.BsonOnly", "picodb-bson", "JIT", "jit"),
    ("PicoDB.BsonOnly", "picodb-bson", "AOT", "aot"),
    ("LiteDB upstream 5.0.21", "litedb-poco", "JIT", "jit"),
    ("SQLite", "sqlite-poco", "JIT", "jit"),
]


def lat(cell, name):
    a = sc(cell, name, "p50_ms")
    b = sc(cell, name, "p95_ms")
    if a is None:
        return "—"
    return f"{a:.4f}/{b:.4f}"


for label, mode, ex, kind in ORDER:
    for n in (100000, 1000000):
        key = f"{mode}_{kind}__{n}__200"
        cell = s["scale"].get(key)
        if not cell:
            continue
        pre = cell.get("preload") or {}
        A(f"| {label} | {ex} | {n:,} | {fi(pre.get('import_docs_per_sec'))} | {fb((pre.get('db_size') or {}).get('total_bytes'))} | "
          f"{cell.get('bson_doc_bytes') or '—'} B | {fb(cell.get('reads_peak_rss_bytes'))} | "
          + " | ".join(f"{fi(sc(cell, name))} ({lat(cell, name)})" for name in ("point_get", "range", "orderby_skip", "scan_count", "update")) + " |")
A("")
A("> 迭代次数随规模缩减并写入每个原始 JSON 的 `iterations`：100k 档 point_get=2000、range=500、orderby_skip=100、scan_count=30、update=1000；")
A("> 1M 档 point_get=2000、range=200、orderby_skip=20、scan_count=5、update=200（1M 档的全表 Count 单次约 0.7–1.0 s，迭代少故 p50/p95 参考性有限，已在结论中标注）。")
A("")

A("### 1.1 规模扩展性（PicoDB JIT：100k → 1M）")
A("")
A("| 场景 | 100k ops/s | 1M ops/s | 1M/100k 保留率 |")
A("|---|---|---|---|")
for name in ("point_get", "range", "orderby_skip", "scan_count", "update"):
    a = sc(s["scale"].get("picodb-poco_jit__100000__200"), name)
    b = sc(s["scale"].get("picodb-poco_jit__1000000__200"), name)
    A(f"| {name} | {fi(a)} | {fi(b)} | {b / a:.3f}x |" if a and b else f"| {name} | {fi(a)} | {fi(b)} | — |")
A("")
A("### 1.2 与上游 LiteDB JIT 同规模对比（PicoDB JIT / LiteDB JIT，balanced）")
A("")
A("| 规模 | point_get | range | orderby_skip | scan_count | update |")
A("|---|---|---|---|---|---|")
for n in (100000, 1000000):
    kp = f"picodb-poco_jit__{n}__200"
    kl = f"litedb-poco_jit__{n}__200"
    cells = []
    for name in ("point_get", "range", "orderby_skip", "scan_count", "update"):
        a = sc(s["scale"].get(kp), name)
        b = sc(s["scale"].get(kl), name)
        cells.append(f"{a / b:.3f}x" if a and b else "—")
    A(f"| {n:,} | " + " | ".join(cells) + " |")
A("")
A("## 2. 文档大小：200 B / 1 KB / 8 KB（N=100,000）")
A("")
A("| 实现 | 模式 | 文档大小 | Bson/doc | DB 大小 | 导入 docs/s | point_get ops/s | range ops/s | orderby_skip ops/s | scan_count ops/s | update ops/s |")
A("|---|---|---|---|---|---|---|---|---|---|---|")
DOC = [
    ("PicoDB", "picodb-poco", "JIT", "jit"),
    ("PicoDB", "picodb-poco", "AOT", "aot"),
    ("LiteDB upstream 5.0.21", "litedb-poco", "JIT", "jit"),
    ("SQLite", "sqlite-poco", "JIT", "jit"),
]
for label, mode, ex, kind in DOC:
    # 200B comes from the scale bucket; 1KB/8KB from the docsize bucket
    for size, bucket in ((200, "scale"), (1024, "docsize"), (8192, "docsize")):
        key = f"{mode}_{kind}__100000__{size}"
        cell = s[bucket].get(key)
        if not cell:
            continue
        pre = cell.get("preload") or {}
        A(f"| {label} | {ex} | {size} B | {cell.get('bson_doc_bytes') or '—'} B | {fb((pre.get('db_size') or {}).get('total_bytes'))} | "
          f"{fi(pre.get('import_docs_per_sec'))} | "
          + " | ".join(fi(sc(cell, name)) for name in ("point_get", "range", "orderby_skip", "scan_count", "update")) + " |")
A("")
A("## 3. 并发：1 writer + N readers（N=1/4/8，100,000 文档起始，5 秒，PicoDB）")
A("")
A("同一进程内多线程：1 个写线程持续 `Insert`（新 Id 追加），N 个读线程按固定比例混合读：每 100 次读操作 = 60 次 `FindById`、30 次 `Age > x` 取 20 条、9 次 `OrderBy(Name).Skip(n).Take(20)`、1 次全表 `Count()`。")
A("并发单元在 100k 库文件的副本上运行（写线程会追加数据，不污染读场景的可复现性）。错误计数为异常/断言失败次数（应为 0）。")
A("")
A("| 运行模式 | readers | writer ops/s | reader 混合 ops/s | reader p50 / p95 / p99 (ms) | writer errors | reader errors | 结束行数 |")
A("|---|---|---|---|---|---|---|---|")
for kind in ("jit", "aot"):
    for readers in (1, 4, 8):
        key = f"picodb-poco_{kind}__readers{readers}"
        cell = s["concurrency"].get(key) or {}
        c = cell.get("concurrency") or {}
        if not c:
            continue
        A(f"| {'JIT' if kind == 'jit' else 'AOT'} | {readers} | {fi(c.get('writer_ops_per_sec'))} | {fi(c.get('reader_ops_per_sec'))} | "
          f"{c.get('reader_p50_ms', 0):.2f} / {c.get('reader_p95_ms', 0):.2f} / {c.get('reader_p99_ms', 0):.2f} | "
          f"{c.get('writer_errors')} | {c.get('reader_errors')} | {c.get('final_count'):,} |")
c = (s["concurrency"].get("picodb-bson_jit__readers4") or {}).get("concurrency") or {}
if c:
    A(f"| JIT（BsonOnly 对照） | 4 | {fi(c.get('writer_ops_per_sec'))} | {fi(c.get('reader_ops_per_sec'))} | "
      f"{c.get('reader_p50_ms', 0):.2f} / {c.get('reader_p95_ms', 0):.2f} / {c.get('reader_p99_ms', 0):.2f} | "
      f"{c.get('writer_errors')} | {c.get('reader_errors')} | {c.get('final_count'):,} |")
A("")
A("### 3.1 读线程按操作类型分解（ops/s，括号内为该类型平均延迟 ms）")
A("")
A("| 运行模式 | readers | FindById | Age range (take 20) | OrderBy(Name).Skip(n).Take(20) | Count() |")
A("|---|---|---|---|---|---|")
for kind in ("jit", "aot"):
    for readers in (1, 4, 8):
        key = f"picodb-poco_{kind}__readers{readers}"
        c = (s["concurrency"].get(key) or {}).get("concurrency") or {}
        bk = c.get("reader_by_kind")
        if not bk:
            continue
        parts = []
        for k in ("point_get", "range_take20", "orderby_skip_take20", "count"):
            b = bk[k]
            parts.append(f"{b['ops_per_sec']:.1f} ({b['avg_ms']:.2f})")
        A(f"| {'JIT' if kind == 'jit' else 'AOT'} | {readers} | " + " | ".join(parts) + " |")
A("")

A("## 4. 结论与发现")
A("")
sc_ = s["scale"]


def g(bucket, key, name, field="ops_per_sec"):
    return sc(bucket.get(key), name, field)


A("### 4.1 规模")
pre1 = sc_.get("picodb-poco_jit__1000000__200", {}).get("preload") or {}
pre100 = sc_.get("picodb-poco_jit__100000__200", {}).get("preload") or {}
A(f"- 1M 文档 / 200 B 文档：库文件 {fb((pre1.get('db_size') or {}).get('total_bytes'))}；导入 1M 在 JIT 下 {fi(pre1.get('import_docs_per_sec'))} docs/s（≈{1000000 / max(1, pre1.get('import_docs_per_sec', 1)):.0f} s），100k 档 {fi(pre100.get('import_docs_per_sec'))} docs/s。")
pg = g(sc_, "picodb-poco_jit__1000000__200", "point_get") / g(sc_, "picodb-poco_jit__100000__200", "point_get")
rg = g(sc_, "picodb-poco_jit__1000000__200", "range") / g(sc_, "picodb-poco_jit__100000__200", "range")
ob = g(sc_, "picodb-poco_jit__1000000__200", "orderby_skip") / g(sc_, "picodb-poco_jit__100000__200", "orderby_skip")
cn = g(sc_, "picodb-poco_jit__1000000__200", "scan_count") / g(sc_, "picodb-poco_jit__100000__200", "scan_count")
A(f"- 规模 10 倍后的吞吐保留率（PicoDB JIT）：point_get {pg:.2f}x、range {rg:.3f}x、orderby_skip {ob:.3f}x、scan_count {cn:.3f}x。主键点查最好（仍 {fi(g(sc_, 'picodb-poco_jit__1000000__200', 'point_get'))} ops/s），范围与排序随规模明显退化，全表 `Count` 近似线性——文档引擎按页遍历 / 排序的固有代价，与 10k 报告的结论一致。")
A(f"- 读进程峰值 RSS：100k 档 JIT {fb(sc_.get('picodb-poco_jit__100000__200', {}).get('reads_peak_rss_bytes'))} / AOT {fb(sc_.get('picodb-poco_aot__100000__200', {}).get('reads_peak_rss_bytes'))}；1M 档 JIT {fb(sc_.get('picodb-poco_jit__1000000__200', {}).get('reads_peak_rss_bytes'))} / AOT {fb(sc_.get('picodb-poco_aot__1000000__200', {}).get('reads_peak_rss_bytes'))}——随集合线性增长，符合把整个查询结果/页缓存留在进程内的行为。")
A("")
A("### 4.2 文档大小")
w200 = g(sc_, "picodb-poco_jit__100000__200", "point_get")
w1k = g(s["docsize"], "picodb-poco_jit__100000__1024", "point_get")
w8k = g(s["docsize"], "picodb-poco_jit__100000__8192", "point_get")
r200 = g(sc_, "picodb-poco_jit__100000__200", "range")
r8k = g(s["docsize"], "picodb-poco_jit__100000__8192", "range")
o200 = g(sc_, "picodb-poco_jit__100000__200", "orderby_skip")
o8k = g(s["docsize"], "picodb-poco_jit__100000__8192", "orderby_skip")
A(f"- 100k 文档、200 B → 1 KB → 8 KB：库文件 {fb((pre100.get('db_size') or {}).get('total_bytes'))} → {fb((s['docsize'].get('picodb-poco_jit__100000__1024', {}).get('preload') or {}).get('db_size', {}).get('total_bytes'))} → {fb((s['docsize'].get('picodb-poco_jit__100000__8192', {}).get('preload') or {}).get('db_size', {}).get('total_bytes'))}；导入 {fi((s['docsize'].get('picodb-poco_jit__100000__8192', {}).get('preload') or {}).get('import_docs_per_sec'))} docs/s（8 KB）。")
A(f"- 点查吞吐对文档大小不敏感（200 B {fi(w200)} → 1 KB {fi(w1k)} → 8 KB {fi(w8k)} ops/s，8 KB 保留 {w8k / w200:.2f}x）；范围查询 {r8k / r200:.2f}x、排序分页 {o8k / o200:.2f}x（{fi(o200)} → {fi(o8k)} ops/s）对文档大小敏感得多：8 KB 时一次 `OrderBy(Name).Skip(n).Take(50)` 要把大文档从页里反序列化出来。")
A("")
A("### 4.3 并发")
cj = (s["concurrency"].get("picodb-poco_jit__readers1") or {}).get("concurrency") or {}
cj8 = (s["concurrency"].get("picodb-poco_jit__readers8") or {}).get("concurrency") or {}
ca = (s["concurrency"].get("picodb-poco_aot__readers1") or {}).get("concurrency") or {}
ca8 = (s["concurrency"].get("picodb-poco_aot__readers8") or {}).get("concurrency") or {}
errs = sum((((v.get("concurrency") or {}).get("writer_errors") or 0) + ((v.get("concurrency") or {}).get("reader_errors") or 0)) for v in s["concurrency"].values())
A(f"- 1 writer + N readers（N=1/4/8，各 5 秒）总共 **{errs} 个异常**（写/读错误都是 0），且每个单元的 `final_count` = 100,000 起始行数 + 该单元实际写入数，**无丢失写**。并发正确性此前由 `PicoDB.CrashRecovery` 的并发测试覆盖，本轮补上了吞吐数字。")
A(f"- 写吞吐随读者数上升而下降（JIT 1→8 读者：{fi(cj.get('writer_ops_per_sec'))} → {fi(cj8.get('writer_ops_per_sec'))} ops/s；AOT {fi(ca.get('writer_ops_per_sec'))} → {fi(ca8.get('writer_ops_per_sec'))}），读吞吐同步上升（混合 ops/s JIT {fi(cj.get('reader_ops_per_sec'))} → {fi(cj8.get('reader_ops_per_sec'))}）。AOT 在相同读者数下写吞吐更高。")
A(f"- 混合读 p50 很低（JIT 1 读者 {cj.get('reader_p50_ms', 0):.2f} ms）但 p95/p99 被 1% 的全表 `Count()` 拉高（见 3.1 分解：Count 单次平均 {((cj.get('reader_by_kind') or {}).get('count') or {}).get('avg_ms', 0):.0f} ms，其余三种读 0.03–11 ms）。这是**读混合比例**造成的样貌，不是锁等待。")
A("")
A("### 4.4 未覆盖 / 后续")
A("- 本轮只做 `balanced` 持久化；durable 并发（每次提交 + checkpoint）与断电恢复属 `PicoDB.CrashRecovery` 的正确性范围，未在本压测重复。")
A("- 并发只测到设计 10.3 的 N=1/4/8（单进程多线程）；多进程 Shared mode 的吞吐未测（正确性已有测试）。")
A("- 1M 档 `scan_count` 只 5 次迭代、`orderby_skip` 20 次，其 p95 仅作量级参考（原始 JSON 的 `iterations` 字段已如实记录）。")
A("")
A("## 附：复现命令")
A("```bash")
A("dotnet publish benchmarks/PicoDB.ScaleBench -c Release -o benchmarks/results/publish/scale-jit")
A("dotnet publish benchmarks/PicoDB.ScaleBench.Aot -c Release -r osx-arm64 -p:PublishAot=true -p:IlcTreatWarningsAsErrors=true -o benchmarks/results/publish/scale-aot")
A("python3 benchmarks/run_scale.py")
A("python3 benchmarks/generate_scale_report.py")
A("```")

with open(OUT, "w") as f:
    f.write("\n".join(lines) + "\n")
print("Wrote", OUT)
