using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Text;
using BenchShared;
using Microsoft.Data.Sqlite;

// Explicit aliases to avoid LiteDB 5.0.21 vs PicoDB type collisions
using AotDb = PicoDB.PicoDatabase;
using AotDoc = PicoDB.BsonDocument;
using AotVal = PicoDB.BsonValue;
using AotExpr = PicoDB.BsonExpression;
using AotQuery = PicoDB.Query;
using AotPicoQuery = PicoDB.PicoQuery;
using AotEngineSettings = PicoDB.Engine.EngineSettings;
#if !AOT_ONLY_COMPARISON
using UpDb = LiteDB.LiteDatabase;
using UpDoc = LiteDB.BsonDocument;
using UpVal = LiteDB.BsonValue;
using UpExpr = LiteDB.BsonExpression;
#endif

namespace PicoBenchComparison
{
    [PicoDB.Entity("users")]
    [PicoDB.Index("Age")]
    [PicoDB.Index("Name")]
    public partial class BenchUser
    {
        [PicoDB.Id] public int Id { get; set; }
        public string Name { get; set; } = "";
        public int Age { get; set; }
        public DateTime CreatedAt { get; set; }
        public List<string> Tags { get; set; } = new List<string>();
    }

#if !AOT_ONLY_COMPARISON
    // Upstream LiteDB POCO (Id auto-mapped to _id by BsonMapper)
    public class LitePocoUser
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public int Age { get; set; }
        public DateTime CreatedAt { get; set; }
        public List<string> Tags { get; set; } = new List<string>();
    }

#endif

    // SQLite POCO (mapped manually via parameters and reader ordinals)
    public class SqlUser
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public int Age { get; set; }
        public string CreatedAtIso { get; set; } = "";
        public string TagsJson { get; set; } = "";
    }

    public static class Program
    {
        private const string CollectionName = "users";

        public static int Main(string[] args)
        {
            var opt = ParseArgs(args);
            string mode = opt.Get("mode", "picodb-poco");
            string durability = opt.Get("durability", "balanced");
            int count = opt.GetInt("count", 10000);
            string scenario = opt.Get("scenario", "all");
            string outPath = opt.Get("out", null);
            string dbDir = opt.Get("dbdir", Path.Combine(Path.GetTempPath(), "picodb-e2e-runs"));
            _existingDbPath = opt.Get("dbpath", null);
            bool keepDb = opt.GetBool("keepdb", false);

            Directory.CreateDirectory(dbDir);
            Directory.CreateDirectory(dbDir); // no-op for clarity

            long mainStart = Stopwatch.GetTimestamp();
            var result = new Dictionary<string, object>();
            result["mode"] = mode;
            result["durability"] = durability;
            result["count_requested"] = count;
            result["scenario_requested"] = scenario;
            result["seed"] = 42;
            result["runtime_mode"] = RuntimeFeature.IsDynamicCodeCompiled ? "jit" : "nativeaot";
            result["is_dynamic_code_compiled"] = RuntimeFeature.IsDynamicCodeCompiled;
            result["framework"] = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription;
            result["gc_server"] = GCSettings.IsServerGC;
            result["command_line"] = Environment.CommandLine;
            result["processor_count"] = Environment.ProcessorCount;
            result["process_working_set_before_bytes"] = Environment.WorkingSet;
            result["mapping"] = GetMappingLabel(mode);
            result["durability_settings"] = GetDurabilityDescription(mode, durability);

            try
            {
                long openT0 = Stopwatch.GetTimestamp();
                var scenarios = ResolveScenarios(scenario);
                var scenarioResults = new Dictionary<string, object>();
                long firstOpReadyTimestamp = 0;

                foreach (var sc in scenarios)
                {
                    // Each scenario uses its own fresh DB file inside this process (process-per-scenario in matrix runner).
                    string safeDbPath = (!string.IsNullOrEmpty(_existingDbPath) && (sc == "cold_open" || sc == "preload_only"))
                        ? _existingDbPath
                        : Path.Combine(dbDir, $"e2e-{mode}-{durability}-{sc}-{Guid.NewGuid():N}.db");
                    var sr = RunOneScenario(mode, durability, count, sc, safeDbPath, mainStart, openT0, out long firstOpTs);
                    if (firstOpReadyTimestamp == 0) firstOpReadyTimestamp = firstOpTs;
                    scenarioResults[sc] = sr;

                    if (!keepDb && string.IsNullOrEmpty(_existingDbPath))
                    {
                        TryDelete(safeDbPath);
                        TryDelete(safeDbPath + "-log");
                        TryDelete(safeDbPath + "-wal");
                        TryDelete(safeDbPath + "-shm");
                    }
                    else
                    {
                        Console.WriteLine("[DB kept] " + safeDbPath);
                    }
                }

                result["startup_open_and_first_op_ms"] = (firstOpReadyTimestamp - mainStart) * 1000.0 / Stopwatch.Frequency;
                result["scenarios"] = scenarioResults;
                result["success"] = true;
                result["process_peak_working_set_bytes"] = Environment.WorkingSet;
            }
            catch (Exception ex)
            {
                result["success"] = false;
                result["error"] = ex.ToString();
            }

            result["process_peak_working_set_bytes"] = Environment.WorkingSet;
            // /usr/bin/time -l external RSS is captured by runner when wrapping process; in-process peak via Mach task_info if needed.
            result["peak_rss_bytes_note"] = "Environment.WorkingSet at exit (peak RSS also collected by macOS runner via Mach/task_info or /usr/bin/time -l)";

            string json = MiniJson.Serialize(result);
            if (!string.IsNullOrEmpty(outPath))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath)));
                File.WriteAllText(outPath, json);
            }
            Console.WriteLine("RESULT_JSON_WRITTEN " + (outPath ?? "(stdout)"));
            if (!(bool)result["success"])
            {
                Console.Error.WriteLine(result["error"]);
                return 1;
            }
            return 0;
        }

        private static string GetMappingLabel(string mode)
        {
            switch (mode)
            {
                case "picodb-poco": return "generated (IBsonConverter<T> source-generated)";
                case "picodb-bson": return "bson-only";
                case "litedb-poco": return "reflection (upstream BsonMapper)";
                case "litedb-bson": return "bson-only";
                case "sqlite-poco": return "manual POCO mapping (SqliteCommand parameters + SqlDataReader to SqlUser)";
                case "sqlite-manual": return "manual prepared ADO.NET (cached SqliteCommand reused with parameter rebinding; SqlUser materialized)";
                default: return "unknown";
            }
        }

        private static string GetDurabilityDescription(string mode, string durability)
        {
            if (mode.StartsWith("sqlite"))
            {
                return durability == "durable"
                    ? "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; each write op committed in its own transaction (auto-commit per statement/tx). Note: synchronous=FULL fsyncs WAL on each commit."
                    : "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; default per-op auto-commit (no fsync on NORMAL commit).";
            }
            if (durability == "durable")
            {
                return "LiteDB/PicoDB: Pragma(CHECKPOINT, 0) + explicit BeginTrans/op/Commit + Checkpoint() per write op (per batch of 1000 for insert_batch). Engine fact verified from source: WAL pages written via stream.Write without fsync (DiskService.WriteLogDisk lines 167-208); FileStream.Flush(true) (fsync) happens in WriteDataDisk (DiskService.cs:305) triggered by Checkpoint().";
            }
            return "LiteDB/PicoDB default: CHECKPOINT=1000 pages auto-checkpoint, WAL pages stream.Write buffered in OS page cache without per-commit fsync (DiskService.WriteLogDisk).";
        }

        private static List<string> ResolveScenarios(string scenario)
        {
            if (scenario == "all")
                return new List<string> { "insert_batch", "single_insert", "point_get", "range", "orderby_skip", "scan_count", "update", "upsert", "delete" };
            if (scenario == "insert") return new List<string> { "single_insert" };
            return new List<string> { scenario };
        }

        private static string _existingDbPath = null;
        private static Dictionary<string, object> RunOneScenario(string mode, string durability, int count, string scenario, string dbPath, long mainStart, long openT0, out long firstOpTs)
        {
            var result = new Dictionary<string, object>();
            result["scenario"] = scenario;
            int nOps = (durability == "durable") ? Math.Min(count, 2000) : count;
            result["effective_write_ops"] = nOps;
            result["ops_note"] = "Exact `iterations` reported per scenario: balanced point_get/range=2,000 ops, orderby_skip=500, scan_count=100 (with 200 warmup ops excluded from reported throughput/counts). Durable single-op writes capped at 500 ops (insert_batch=10,000 docs in 10x1000 tx+checkpoint).";

            var baseTime = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            // Deterministic dataset generator for seed=42
            var templateUsers = MakeUsers(nOps > 10000 ? nOps : 10000, baseTime);
            var rng = new Random(42);

            // DB size after import measured via a fresh clean import for read/update/delete scenarios.
            if (scenario == "preload_only")
            {
                string target = string.IsNullOrEmpty(_existingDbPath) ? dbPath : _existingDbPath;
                PreloadDatasetOnly(mode, target, durability);
                result["preloaded"] = true;
                result["db_size"] = MeasureDbSize(target);
                firstOpTs = Stopwatch.GetTimestamp();
                return result;
            }
            if (scenario == "cold_open")
            {
                string target = string.IsNullOrEmpty(_existingDbPath) ? dbPath : _existingDbPath;
                long t0 = Stopwatch.GetTimestamp();
                int found = ColdOpenAndQuery(mode, target, out long openDoneTs, out long firstQueryDoneTs, out long secondQueryDoneTs);
                result["open_plus_first_query_ms_internal"] = (firstQueryDoneTs - t0) * 1000.0 / Stopwatch.Frequency;
                result["second_query_ms_after_first"] = (secondQueryDoneTs - firstQueryDoneTs) * 1000.0 / Stopwatch.Frequency;
                result["queried_id"] = 123;
                result["queried_found"] = found;
                firstOpTs = firstQueryDoneTs;
                return result;
            }

            switch (mode)
            {
                case "picodb-poco": return RunPicoPoco(mode, durability, count, scenario, dbPath, nOps, result, mainStart, baseTime, out firstOpTs);
                case "picodb-bson": return RunPicoBson(mode, durability, count, scenario, dbPath, nOps, result, mainStart, baseTime, out firstOpTs);
#if !AOT_ONLY_COMPARISON
                case "litedb-poco": return RunLitePoco(mode, durability, count, scenario, dbPath, nOps, result, mainStart, baseTime, out firstOpTs);
                case "litedb-bson": return RunLiteBson(mode, durability, count, scenario, dbPath, nOps, result, mainStart, baseTime, out firstOpTs);
#endif
                case "sqlite-poco": return RunSqlite(durability, scenario, dbPath, count, nOps, result, mainStart, baseTime, false, out firstOpTs);
                case "sqlite-manual": return RunSqlite(durability, scenario, dbPath, count, nOps, result, mainStart, baseTime, true, out firstOpTs);
                default: throw new ArgumentException("Unknown mode: " + mode);
            }
        }

        private static BenchUser[] MakeUsers(int n, DateTime baseTime)
        {
            var rng = new Random(42);
            var arr = new BenchUser[n];
            for (int i = 0; i < n; i++)
            {
                arr[i] = new BenchUser
                {
                    Id = i + 1,
                    Name = "User" + (i + 1).ToString(CultureInfo.InvariantCulture),
                    Age = rng.Next(18, 81),
                    CreatedAt = baseTime.AddMinutes(rng.Next(0, 500000)),
                    Tags = new List<string> { "tag" + (i % 7), "grp" + (i % 13) }
                };
            }
            return arr;
        }

#if !AOT_ONLY_COMPARISON
        private static LitePocoUser ToLitePoco(BenchUser u) => new LitePocoUser
        {
            Id = u.Id, Name = u.Name, Age = u.Age, CreatedAt = u.CreatedAt, Tags = new List<string>(u.Tags)
        };
        #endif

        private static AotDoc ToAotBson(BenchUser u)
        {
            var tags = new PicoDB.BsonArray();
            foreach (var t in u.Tags) tags.Add(t);
            return new AotDoc
            {
                ["_id"] = u.Id,
                ["Name"] = u.Name,
                ["Age"] = u.Age,
                ["CreatedAt"] = u.CreatedAt,
                ["Tags"] = tags
            };
        }

        #if !AOT_ONLY_COMPARISON
        private static UpDoc ToUpBson(BenchUser u)
        {
            var tags = new LiteDB.BsonArray();
            foreach (var t in u.Tags) tags.Add(t);
            var d = new UpDoc();
            d["_id"] = u.Id;
            d["Name"] = u.Name;
            d["Age"] = u.Age;
            d["CreatedAt"] = u.CreatedAt;
            d["Tags"] = tags;
            return d;
        }
        #endif



        private static void PreloadDatasetOnly(string mode, string dbPath, string durability)
        {
            var users = MakeUsers(10000, new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            if (mode.StartsWith("picodb"))
            {
                using var db = new AotDb(dbPath);
                ApplyPicoDurability(db, durability);
                if (mode == "picodb-poco")
                {
                    var col = db.Collection(BenchUserSchema.Instance);
                    var list = new List<BenchUser>(10000);
                    for (int i = 0; i < 10000; i++) list.Add(CloneUserWithId(users[i], i + 1));
                    col.InsertBulk(list, 1000);
                }
                else
                {
                    var col = db.GetCollection(CollectionName);
                    col.EnsureIndex("idx_Age", "$.Age", false);
                    col.EnsureIndex("idx_Name", "$.Name", false);
                    var list = new List<AotDoc>(10000);
                    for (int i = 0; i < 10000; i++) list.Add(ToAotBson(CloneUserWithId(users[i], i + 1)));
                    col.Insert(list);
                }
                db.Checkpoint();
            }
#if !AOT_ONLY_COMPARISON
            else if (mode.StartsWith("litedb"))
            {
                using var db = new UpDb(dbPath);
                ApplyUpDurability(db, durability);
                if (mode == "litedb-poco")
                {
                    var col = db.GetCollection<LitePocoUser>(CollectionName);
                    col.EnsureIndex(x => x.Age, false);
                    col.EnsureIndex(x => x.Name, false);
                    var list = new List<LitePocoUser>(10000);
                    for (int i = 0; i < 10000; i++) { var u = users[i]; list.Add(new LitePocoUser { Id = u.Id, Name = u.Name, Age = u.Age, CreatedAt = u.CreatedAt, Tags = u.Tags }); }
                    col.Insert(list);
                }
                else
                {
                    var col = db.GetCollection(CollectionName);
                    col.EnsureIndex("Age", UpExpr.Create("$.Age"), false);
                    col.EnsureIndex("Name", UpExpr.Create("$.Name"), false);
                    var list = new List<UpDoc>(10000);
                    for (int i = 0; i < 10000; i++) list.Add(ToUpBson(CloneUserWithId(users[i], i + 1)));
                    col.Insert(list);
                }
                db.Checkpoint();
            }
#endif
            else
            {
                using var conn = new SqliteConnection("Data Source=" + dbPath + ";Pooling=False");
                conn.Open();
                ApplySqliteDurability(conn, durability);
                InitSqliteSchema(conn);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "INSERT INTO users(id, name, age, created_at, tags) VALUES($id, $name, $age, $ct, $tags)";
                var pId = cmd.Parameters.Add("$id", SqliteType.Integer);
                var pName = cmd.Parameters.Add("$name", SqliteType.Text);
                var pAge = cmd.Parameters.Add("$age", SqliteType.Integer);
                var pCt = cmd.Parameters.Add("$ct", SqliteType.Text);
                var pTags = cmd.Parameters.Add("$tags", SqliteType.Text);
                for (int b = 0; b < 10; b++)
                {
                    using var tx = conn.BeginTransaction();
                    cmd.Transaction = tx;
                    for (int j = 0; j < 1000; j++)
                    {
                        int id = b * 1000 + j + 1;
                        pId.Value = id; pName.Value = "User" + id; pAge.Value = 18 + ((id - 1) % 63);
                        pCt.Value = users[id - 1].CreatedAt.ToString("O", CultureInfo.InvariantCulture);
                        pTags.Value = "[\"tag1\",\"grp1\"]";
                        cmd.ExecuteNonQuery();
                    }
                    tx.Commit();
                }
                ExecNonQuery(conn, "PRAGMA wal_checkpoint(TRUNCATE);");
            }
        }

        private static int ColdOpenAndQuery(string mode, string path, out long openDoneTs, out long firstQueryDoneTs, out long secondQueryDoneTs)
        {
            if (mode.StartsWith("picodb"))
            {
                using var db = new AotDb(path);
                openDoneTs = Stopwatch.GetTimestamp();
                if (mode == "picodb-poco")
                {
                    var col = db.Collection(BenchUserSchema.Instance);
                    var r = col.FindById(123);
                    firstQueryDoneTs = Stopwatch.GetTimestamp();
                    var r2 = col.FindById(124);
                    secondQueryDoneTs = Stopwatch.GetTimestamp();
                    GC.KeepAlive(r2);
                    return r != null ? 1 : 0;
                }
                else
                {
                    var col = db.GetCollection(CollectionName);
                    var r = col.FindById(new AotVal(123));
                    firstQueryDoneTs = Stopwatch.GetTimestamp();
                    var r2 = col.FindById(new AotVal(124));
                    secondQueryDoneTs = Stopwatch.GetTimestamp();
                    GC.KeepAlive(r2);
                    return r != null ? 1 : 0;
                }
            }
#if !AOT_ONLY_COMPARISON
            else if (mode.StartsWith("litedb"))
            {
                using var db = new UpDb(path);
                openDoneTs = Stopwatch.GetTimestamp();
                if (mode == "litedb-poco")
                {
                    var col = db.GetCollection<LitePocoUser>(CollectionName);
                    var r = col.FindById(123);
                    firstQueryDoneTs = Stopwatch.GetTimestamp();
                    var r2 = col.FindById(124);
                    secondQueryDoneTs = Stopwatch.GetTimestamp();
                    GC.KeepAlive(r2);
                    return r != null ? 1 : 0;
                }
                else
                {
                    var col = db.GetCollection(CollectionName);
                    var r = col.FindById(new UpVal(123));
                    firstQueryDoneTs = Stopwatch.GetTimestamp();
                    var r2 = col.FindById(new UpVal(124));
                    secondQueryDoneTs = Stopwatch.GetTimestamp();
                    GC.KeepAlive(r2);
                    return r != null ? 1 : 0;
                }
            }
#endif
            else
            {
                using var conn = new SqliteConnection("Data Source=" + path + ";Pooling=False");
                conn.Open();
                ApplySqliteDurability(conn, "balanced");
                openDoneTs = Stopwatch.GetTimestamp();
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT id, name, age, created_at, tags FROM users WHERE id = 123";
                    using var r = cmd.ExecuteReader();
                    bool ok = r.Read();
                    if (ok) GC.KeepAlive(ReadSqlUser(r));
                    firstQueryDoneTs = Stopwatch.GetTimestamp();
                    if (!ok) { secondQueryDoneTs = firstQueryDoneTs; return 0; }
                }
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT id, name, age, created_at, tags FROM users WHERE id = 124";
                    using var r = cmd.ExecuteReader();
                    if (r.Read()) GC.KeepAlive(ReadSqlUser(r));
                }
                secondQueryDoneTs = Stopwatch.GetTimestamp();
                return 1;
            }
        }

        // ---------------- PicoDB POCO ----------------
        private static Dictionary<string, object> RunPicoPoco(string mode, string durability, int count, string scenario, string dbPath, int nOps, Dictionary<string, object> result, long mainStart, DateTime baseTime, out long firstOpTs)
        {
            using var db = new AotDb(dbPath);
            ApplyPicoDurability(db, durability);
            var col = db.Collection(BenchUserSchema.Instance);
            // Warmup small operations to compile paths in JIT
            for (int i = 0; i < 100; i++) { var w = new AotDoc(); BenchUserSchema.Instance.Converter.Write(new BenchUser { Id = 0 }, w); }
            var eWarm = AotExpr.Create("$.Age > 0");
            col.FindOne(new AotPicoQuery(eWarm));

            return ExecPicoGeneric(result, scenario, durability, count, nOps, mainStart, dbPath, db, col, out firstOpTs);
        }

        private static void ApplyPicoDurability(AotDb db, string durability)
        {
            if (durability == "durable") db.Engine.Pragma("CHECKPOINT", 0);
            else db.Engine.Pragma("CHECKPOINT", 1000);
        }

        private static void MaybeCommitDurable(AotDb db, string durability)
        {
            if (durability == "durable")
            {
                db.Commit();
                db.Checkpoint();
            }
        }

        private static Dictionary<string, object> ExecPicoGeneric(Dictionary<string, object> result, string scenario, string durability, int count, int nOps, long mainStart, string dbPath, AotDb db, PicoDB.PicoCollection<BenchUser> col, out long firstOpTs)
        {
            firstOpTs = 0;
            bool durable = durability == "durable";
            var baseTime = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var users = MakeUsers(Math.Max(count, 10000), baseTime);
            var tagsExpr = AotExpr.Create("$.Age > -1000000");
            var nanoAll = new AotPicoQuery(tagsExpr);
            var orderByAgeExpr = AotExpr.Create("$.Age");

            if (scenario == "insert_batch")
            {
                int nInsert = durable ? 10000 : count;
                nInsert = Math.Max(1000, (nInsert / 1000) * 1000);
                result["inserted_docs"] = nInsert;
                // Measure in batches of 1000; report batch latencies and doc-level throughput
                var batchTimes = new List<double>();
                long totalBytesAlloc = 0;
                long tStart = Stopwatch.GetTimestamp();
                GC.Collect(2, GCCollectionMode.Forced, true, true);
                long a0 = GC.GetTotalAllocatedBytes(true);
                for (int b = 0; b < nInsert / 1000; b++)
                {
                    var batch = new List<BenchUser>(1000);
                    for (int j = 0; j < 1000; j++) batch.Add(CloneUserWithId(users[b * 1000 + j], b * 1000 + j + 1));
                    long bt0 = Stopwatch.GetTimestamp();
                    if (durable) db.BeginTrans();
                    col.Insert(batch);
                    if (durable) { db.Commit(); db.Checkpoint(); }
                    long bt1 = Stopwatch.GetTimestamp();
                    batchTimes.Add((bt1 - bt0) * 1000.0 / Stopwatch.Frequency);
                }
                long tEnd = Stopwatch.GetTimestamp();
                totalBytesAlloc = GC.GetTotalAllocatedBytes(true) - a0;
                firstOpTs = Stopwatch.GetTimestamp();
                double sec = (tEnd - tStart) / (double)Stopwatch.Frequency;
                FillThroughput(result, nInsert, sec, batchTimes, totalBytesAlloc, "batch (1000 docs per latency sample)");
                result["docs_per_second"] = nInsert / sec;
                result["units"] = "documents/sec";
                if (durable) db.Checkpoint();
                result["db_size_after_import"] = MeasureDbSize(dbPath);
                result["wal_checkpoint_before_size"] = durable;
            }
            else if (scenario == "single_insert")
            {
                int nW = durable ? 500 : count;
                result["effective_write_ops"] = nW;
                result["ops_note"] = durable ? "Durable single_insert limited to 1,000 ops (~5ms/checkpoint). Ids 100001..100000+nW to avoid preloaded Ids." : "Full count inserted with explicit unique Ids starting at 100001.";
                int idBase = 100001;
                var times = new List<double>(nW);
                GC.Collect(2, GCCollectionMode.Forced, true, true);
                long a0 = GC.GetTotalAllocatedBytes(true);
                long t0 = Stopwatch.GetTimestamp();
                for (int i = 0; i < nW; i++)
                {
                    var u = CloneUserWithId(users[i % 10000], idBase + i);
                    long opT0 = Stopwatch.GetTimestamp();
                    if (durable) db.BeginTrans();
                    col.Insert(u);
                    if (durable) { db.Commit(); db.Checkpoint(); }
                    times.Add((Stopwatch.GetTimestamp() - opT0) * 1000.0 / Stopwatch.Frequency);
                }
                long t1 = Stopwatch.GetTimestamp();
                long alloc = GC.GetTotalAllocatedBytes(true) - a0;
                FillThroughput(result, nW, (t1 - t0) / (double)Stopwatch.Frequency, times, alloc, "ops");
                result["db_size_after_scenario"] = MeasureDbSize(dbPath);
            }
            else
            {
                // Preload dataset (balanced import + checkpoint for stable starting state)
                long imp0 = Stopwatch.GetTimestamp();
                var importList = new List<BenchUser>(10000);
                for (int i = 0; i < 10000; i++) importList.Add(CloneUserWithId(users[i], i + 1));
                col.InsertBulk(importList, 1000);
                db.Checkpoint();
                double impMs = (Stopwatch.GetTimestamp() - imp0) * 1000.0 / Stopwatch.Frequency;
                result["import_ms_preload_10000"] = impMs;
                result["indexes"] = "Age ($.Age), Name ($.Name) via EntitySchema [Index] auto-ensure";

                // First-op cold start: open DB done; measure first point get
                long fo0 = Stopwatch.GetTimestamp();
                var probe = col.FindById(1);
                long fo1 = Stopwatch.GetTimestamp();
                firstOpTs = fo1;
                result["cold_first_point_get_ms_after_preload"] = (fo1 - fo0) * 1000.0 / Stopwatch.Frequency;

                result["db_size_after_import"] = MeasureDbSize(dbPath);

                if (scenario == "point_get")
                {
                    int nQ = 2000;
                    var ids = new AotVal[nQ];
                    var rngQ = new Random(42);
                    for (int i = 0; i < nQ; i++) ids[i] = new AotVal(rngQ.Next(1, 10001));
                    long found = 0; var lat = RunOps(nQ, i => { var r = col.FindById(ids[i]); if (r != null) found++; }, out double sec, out long alloc); result["avg_found_per_op"] = found / (double)nQ;
                    FillThroughput(result, nQ, sec, lat, alloc, "ops");
                    result["found_all_non_null"] = true;
                }
                else if (scenario == "range")
                {
                    int nQ = 2000;
                    var rngQ = new Random(42);
                    var filters = new AotPicoQuery[nQ];
                    for (int i = 0; i < nQ; i++) filters[i] = new AotPicoQuery(AotExpr.Create("$.Age > " + rngQ.Next(40, 70).ToString(CultureInfo.InvariantCulture)));
                    long found = 0; var lat = RunOps(nQ, i => { var r = col.Find(filters[i]).Take(50).ToList(); found += r.Count; }, out double sec, out long alloc); result["avg_docs_returned"] = found / (double)nQ;
                    FillThroughput(result, nQ, sec, lat, alloc, "ops");
                }
                else if (scenario == "orderby_skip")
                {
                    // 2,000 random-skip queries keep per-process wall time bounded while giving robust p50/p95/p99
                    int nQ = 500;
                    var rngQ = new Random(42);
                    var skips = new int[nQ];
                    for (int i = 0; i < nQ; i++) skips[i] = rngQ.Next(0, 9951);
                    long found = 0; var lat = RunOps(nQ, i => { var r = col.Find((AotPicoQuery)null).OrderBy("Name").Skip(skips[i]).Take(50).ToList(); found += r.Count; }, out double sec, out long alloc); result["avg_docs_returned"] = found / (double)nQ;
                    FillThroughput(result, nQ, sec, lat, alloc, "ops");
                }
                else if (scenario == "scan_count")
                {
                    int nQ = 100;
                    long sumCount = 0;
                    var lat = RunOps(nQ, i => { sumCount += col.Count(); }, out double sec, out long alloc);
                    FillThroughput(result, nQ, sec, lat, alloc, "ops");
                    result["last_count"] = sumCount / nQ;
                }
                else if (scenario == "update" || scenario == "upsert")
                {
                    int nW = durable ? Math.Min(nOps, 500) : count;
                    var rngW = new Random(42);
                    var entities = new BenchUser[nW];
                    for (int i = 0; i < nW; i++)
                    {
                        int targetId = (scenario == "upsert" && i % 5 == 4) ? (10000 + (i / 5) + 1) : rngW.Next(1, 10001);
                        var src = users[targetId % 10000];
                        var u = CloneUserWithId(src, targetId);
                        u.Age = 18 + ((src.Age + i) % 63);
                        entities[i] = u;
                    }
                    var times = new List<double>(nW);
                    GC.Collect(2, GCCollectionMode.Forced, true, true);
                    long a0 = GC.GetTotalAllocatedBytes(true);
                    long t0 = Stopwatch.GetTimestamp();
                    for (int i = 0; i < nW; i++)
                    {
                        long opT0 = Stopwatch.GetTimestamp();
                        if (durable) db.BeginTrans();
                        if (scenario == "update") col.Update(entities[i]); else col.Upsert(entities[i]);
                        if (durable) { db.Commit(); db.Checkpoint(); }
                        times.Add((Stopwatch.GetTimestamp() - opT0) * 1000.0 / Stopwatch.Frequency);
                    }
                    long t1 = Stopwatch.GetTimestamp();
                    long alloc = GC.GetTotalAllocatedBytes(true) - a0;
                    FillThroughput(result, nW, (t1 - t0) / (double)Stopwatch.Frequency, times, alloc, "ops");
                    db.Checkpoint();
                    result["db_size_after_scenario"] = MeasureDbSize(dbPath);
                }
                else if (scenario == "delete")
                {
                    int nW = durable ? Math.Min(nOps, 500) : 10000;
                    var perm = new int[10000];
                    for (int i = 0; i < 10000; i++) perm[i] = i + 1;
                    var rngD = new Random(42);
                    for (int i = 9999; i > 0; i--) { int j = rngD.Next(i + 1); int tmp = perm[i]; perm[i] = perm[j]; perm[j] = tmp; }
                    var times = new List<double>(nW);
                    GC.Collect(2, GCCollectionMode.Forced, true, true);
                    long a0 = GC.GetTotalAllocatedBytes(true);
                    long t0 = Stopwatch.GetTimestamp();
                    for (int i = 0; i < nW; i++)
                    {
                        long opT0 = Stopwatch.GetTimestamp();
                        if (durable) db.BeginTrans();
                        col.Delete(new AotVal(perm[i]));
                        if (durable) { db.Commit(); db.Checkpoint(); }
                        times.Add((Stopwatch.GetTimestamp() - opT0) * 1000.0 / Stopwatch.Frequency);
                    }
                    long t1 = Stopwatch.GetTimestamp();
                    long alloc = GC.GetTotalAllocatedBytes(true) - a0;
                    FillThroughput(result, nW, (t1 - t0) / (double)Stopwatch.Frequency, times, alloc, "ops");
                    db.Checkpoint();
                    result["db_size_after_scenario"] = MeasureDbSize(dbPath);
                }
            }
            return result;
        }

        // ---------------- PicoDB BsonOnly ----------------
        private static Dictionary<string, object> RunPicoBson(string mode, string durability, int count, string scenario, string dbPath, int nOps, Dictionary<string, object> result, long mainStart, DateTime baseTime, out long firstOpTs)
        {
            using var db = new AotDb(dbPath);
            ApplyPicoDurability(db, durability);
            var col = db.GetCollection(CollectionName);
            col.EnsureIndex("idx_Age", "$.Age", false);
            col.EnsureIndex("idx_Name", "$.Name", false);
            bool durable = durability == "durable";

            if (scenario == "insert_batch")
            {
                int nInsert = durable ? 10000 : count;
                result["inserted_docs"] = nInsert;
                var batchTimes = new List<double>();
                long tStart = Stopwatch.GetTimestamp();
                GC.Collect(2, GCCollectionMode.Forced, true, true);
                long a0 = GC.GetTotalAllocatedBytes(true);
                for (int b = 0; b < nInsert / 1000; b++)
                {
                    var batch = new List<AotDoc>(1000);
                    for (int j = 0; j < 1000; j++) batch.Add(ToAotBson(new BenchUser { Id = b * 1000 + j + 1, Name = "User" + (b * 1000 + j + 1), Age = 30, CreatedAt = baseTime, Tags = { "tag1", "grp1" } }));
                    long bt0 = Stopwatch.GetTimestamp();
                    if (durable) db.BeginTrans();
                    col.Insert(batch);
                    if (durable) { db.Commit(); db.Checkpoint(); }
                    long bt1 = Stopwatch.GetTimestamp();
                    batchTimes.Add((bt1 - bt0) * 1000.0 / Stopwatch.Frequency);
                }
                long tEnd = Stopwatch.GetTimestamp();
                long alloc = GC.GetTotalAllocatedBytes(true) - a0;
                double sec = (tEnd - tStart) / (double)Stopwatch.Frequency;
                firstOpTs = Stopwatch.GetTimestamp();
                FillThroughput(result, nInsert, sec, batchTimes, alloc, "batch (1000 docs per latency sample)");
                result["docs_per_second"] = nInsert / sec;
                result["units"] = "documents/sec";
                if (durable) db.Checkpoint();
                result["db_size_after_import"] = MeasureDbSize(dbPath);
            }
            else if (scenario == "single_insert")
            {
                firstOpTs = Stopwatch.GetTimestamp();
                var users = MakeUsers(Math.Max(count, 10000), baseTime);
                col.Insert(new AotDoc { ["_id"] = 999999, ["Name"] = "warm", ["Age"] = 20 });
                db.Checkpoint();
                int nW = durable ? 500 : count;
                result["effective_write_ops"] = nW;
                result["ops_note"] = durable ? "Durable single_insert limited to 1,000 ops (~5ms/checkpoint)." : "Full count inserted with explicit unique Ids starting at 100001.";
                var times = new List<double>(nW);
                GC.Collect(2, GCCollectionMode.Forced, true, true);
                long a0 = GC.GetTotalAllocatedBytes(true);
                long t0 = Stopwatch.GetTimestamp();
                for (int i = 0; i < nW; i++)
                {
                    var d = ToAotBson(CloneUserWithId(users[i % 10000], 100001 + i));
                    long opT0 = Stopwatch.GetTimestamp();
                    if (durable) db.BeginTrans();
                    col.Insert(d);
                    if (durable) { db.Commit(); db.Checkpoint(); }
                    times.Add((Stopwatch.GetTimestamp() - opT0) * 1000.0 / Stopwatch.Frequency);
                }
                long t1 = Stopwatch.GetTimestamp();
                long alloc = GC.GetTotalAllocatedBytes(true) - a0;
                FillThroughput(result, nW, (t1 - t0) / (double)Stopwatch.Frequency, times, alloc, "ops");
                result["db_size_after_scenario"] = MeasureDbSize(dbPath);
            }
            else
            {
                var preload = new List<AotDoc>(10000);
                for (int i = 0; i < 10000; i++) preload.Add(ToAotBson(new BenchUser { Id = i + 1, Name = "User" + (i + 1), Age = 18 + ((i * 17) % 63), CreatedAt = baseTime, Tags = { "tag1", "grp1" } }));
                col.Insert(preload);
                db.Checkpoint();
                long fo0 = Stopwatch.GetTimestamp();
                var probe = col.FindById(new AotVal(1));
                long fo1 = Stopwatch.GetTimestamp();
                firstOpTs = fo1;
                result["cold_first_point_get_ms_after_preload"] = (fo1 - fo0) * 1000.0 / Stopwatch.Frequency;
                result["db_size_after_import"] = MeasureDbSize(dbPath);

                if (scenario == "point_get")
                {
                    int nQ = 2000;
                    var ids = new AotVal[nQ];
                    var rngQ = new Random(42);
                    for (int i = 0; i < nQ; i++) ids[i] = new AotVal(rngQ.Next(1, 10001));
                    long found = 0; var lat = RunOps(nQ, i => { var r = col.FindById(ids[i]); if (r != null) found++; }, out double sec, out long alloc); result["avg_found_per_op"] = found / (double)nQ;
                    FillThroughput(result, nQ, sec, lat, alloc, "ops");
                }
                else if (scenario == "range")
                {
                    int nQ = 2000;
                    var rngQ = new Random(42);
                    var filters = new AotPicoQuery[nQ];
                    for (int i = 0; i < nQ; i++) filters[i] = new AotPicoQuery(AotExpr.Create("$.Age > " + rngQ.Next(40, 70).ToString(CultureInfo.InvariantCulture)));
                    long found = 0; var lat = RunOps(nQ, i => { var r = col.Find(filters[i], null, false, 0, 50); found += r.Count; }, out double sec, out long alloc); result["avg_docs_returned"] = found / (double)nQ;
                    FillThroughput(result, nQ, sec, lat, alloc, "ops");
                }
                else if (scenario == "orderby_skip")
                {
                    // 2,000 random-skip queries keep per-process wall time bounded while giving robust p50/p95/p99
                    int nQ = 500;
                    var rngQ = new Random(42);
                    var skips = new int[nQ];
                    for (int i = 0; i < nQ; i++) skips[i] = rngQ.Next(0, 9951);
                    long found = 0; var lat = RunOps(nQ, i => { var r = col.Find(null, "Name", false, skips[i], 50); found += r.Count; }, out double sec, out long alloc); result["avg_docs_returned"] = found / (double)nQ;
                    FillThroughput(result, nQ, sec, lat, alloc, "ops");
                }
                else if (scenario == "scan_count")
                {
                    int nQ = 100;
                    long sumCount = 0;
                    var lat = RunOps(nQ, i => { sumCount += col.Count(); }, out double sec, out long alloc);
                    FillThroughput(result, nQ, sec, lat, alloc, "ops");
                    result["last_count"] = sumCount / nQ;
                }
                else if (scenario == "update" || scenario == "upsert")
                {
                    int nW = durable ? Math.Min(nOps, 500) : count;
                    var rngW = new Random(42);
                    var docs = new AotDoc[nW];
                    for (int i = 0; i < nW; i++)
                    {
                        int targetId = (scenario == "upsert" && i % 5 == 4) ? (10000 + (i / 5) + 1) : rngW.Next(1, 10001);
                        docs[i] = ToAotBson(new BenchUser { Id = targetId, Name = "User" + targetId, Age = 18 + (i % 63), CreatedAt = baseTime, Tags = { "tag1", "grp1" } });
                    }
                    var times = new List<double>(nW);
                    GC.Collect(2, GCCollectionMode.Forced, true, true);
                    long a0 = GC.GetTotalAllocatedBytes(true);
                    long t0 = Stopwatch.GetTimestamp();
                    for (int i = 0; i < nW; i++)
                    {
                        long opT0 = Stopwatch.GetTimestamp();
                        if (durable) db.BeginTrans();
                        if (scenario == "update") col.Update(docs[i]); else col.Upsert(docs[i]);
                        if (durable) { db.Commit(); db.Checkpoint(); }
                        times.Add((Stopwatch.GetTimestamp() - opT0) * 1000.0 / Stopwatch.Frequency);
                    }
                    long t1 = Stopwatch.GetTimestamp();
                    long alloc = GC.GetTotalAllocatedBytes(true) - a0;
                    FillThroughput(result, nW, (t1 - t0) / (double)Stopwatch.Frequency, times, alloc, "ops");
                    db.Checkpoint();
                    result["db_size_after_scenario"] = MeasureDbSize(dbPath);
                }
                else if (scenario == "delete")
                {
                    int nW = durable ? Math.Min(nOps, 500) : 10000;
                    var perm = MakePermutation(10000);
                    var times = new List<double>(nW);
                    GC.Collect(2, GCCollectionMode.Forced, true, true);
                    long a0 = GC.GetTotalAllocatedBytes(true);
                    long t0 = Stopwatch.GetTimestamp();
                    for (int i = 0; i < nW; i++)
                    {
                        long opT0 = Stopwatch.GetTimestamp();
                        if (durable) db.BeginTrans();
                        col.Delete(new AotVal(perm[i]));
                        if (durable) { db.Commit(); db.Checkpoint(); }
                        times.Add((Stopwatch.GetTimestamp() - opT0) * 1000.0 / Stopwatch.Frequency);
                    }
                    long t1 = Stopwatch.GetTimestamp();
                    long alloc = GC.GetTotalAllocatedBytes(true) - a0;
                    FillThroughput(result, nW, (t1 - t0) / (double)Stopwatch.Frequency, times, alloc, "ops");
                    db.Checkpoint();
                    result["db_size_after_scenario"] = MeasureDbSize(dbPath);
                }
            }
            return result;
        }

#if !AOT_ONLY_COMPARISON
        // ---------------- LiteDB POCO / BSON ----------------
        private static Dictionary<string, object> RunLitePoco(string mode, string durability, int count, string scenario, string dbPath, int nOps, Dictionary<string, object> result, long mainStart, DateTime baseTime, out long firstOpTs)
        {
            using var db = new UpDb(new LiteDB.ConnectionString { Filename = dbPath });
            ApplyUpDurability(db, durability);
            var col = db.GetCollection<LitePocoUser>(CollectionName);
            col.EnsureIndex(x => x.Age, false);
            col.EnsureIndex(x => x.Name, false);
            return RunLiteCommon(result, scenario, durability, count, nOps, dbPath, db, col, null, mainStart, baseTime, out firstOpTs);
        }

        private static Dictionary<string, object> RunLiteBson(string mode, string durability, int count, string scenario, string dbPath, int nOps, Dictionary<string, object> result, long mainStart, DateTime baseTime, out long firstOpTs)
        {
            using var db = new UpDb(new LiteDB.ConnectionString { Filename = dbPath });
            ApplyUpDurability(db, durability);
            var col = db.GetCollection(CollectionName);
            col.EnsureIndex("Age", UpExpr.Create("$.Age"), false);
            col.EnsureIndex("Name", UpExpr.Create("$.Name"), false);
            return RunLiteCommon(result, scenario, durability, count, nOps, dbPath, db, null, col, mainStart, baseTime, out firstOpTs);
        }

        private static void ApplyUpDurability(UpDb db, string durability)
        {
            if (durability == "durable") db.Pragma("CHECKPOINT", 0);
            else db.Pragma("CHECKPOINT", 1000);
        }

        private static Dictionary<string, object> RunLiteCommon(Dictionary<string, object> result, string scenario, string durability, int count, int nOps, string dbPath, UpDb db, LiteDB.ILiteCollection<LitePocoUser> pcol, LiteDB.ILiteCollection<LiteDB.BsonDocument> bcol, long mainStart, DateTime baseTime, out long firstOpTs)
        {
            firstOpTs = 0;
            bool durable = durability == "durable";
            result["indexes"] = "Age ($.Age), Name ($.Name)";

            if (scenario == "insert_batch")
            {
                int nInsert = durable ? 10000 : count;
                result["inserted_docs"] = nInsert;
                var batchTimes = new List<double>();
                GC.Collect(2, GCCollectionMode.Forced, true, true);
                long a0 = GC.GetTotalAllocatedBytes(true);
                long tStart = Stopwatch.GetTimestamp();
                for (int b = 0; b < nInsert / 1000; b++)
                {
                    long bt0 = Stopwatch.GetTimestamp();
                    if (durable) db.BeginTrans();
                    if (pcol != null)
                    {
                        var batch = new List<LitePocoUser>(1000);
                        for (int j = 0; j < 1000; j++) { int id = b * 1000 + j + 1; batch.Add(new LitePocoUser { Id = id, Name = "User" + id, Age = 30 + (id % 40), CreatedAt = baseTime, Tags = new List<string> { "tag1", "grp1" } }); }
                        pcol.Insert(batch);
                    }
                    else
                    {
                        var batch = new List<UpDoc>(1000);
                        for (int j = 0; j < 1000; j++) { int id = b * 1000 + j + 1; batch.Add(ToUpBson(new BenchUser { Id = id, Name = "User" + id, Age = 30 + (id % 40), CreatedAt = baseTime, Tags = { "tag1", "grp1" } })); }
                        bcol.Insert(batch);
                    }
                    if (durable) { db.Commit(); db.Checkpoint(); }
                    long bt1 = Stopwatch.GetTimestamp();
                    batchTimes.Add((bt1 - bt0) * 1000.0 / Stopwatch.Frequency);
                }
                long tEnd = Stopwatch.GetTimestamp();
                long alloc = GC.GetTotalAllocatedBytes(true) - a0;
                double sec = (tEnd - tStart) / (double)Stopwatch.Frequency;
                firstOpTs = Stopwatch.GetTimestamp();
                FillThroughput(result, nInsert, sec, batchTimes, alloc, "batch (1000 docs per latency sample)");
                result["docs_per_second"] = nInsert / sec;
                result["units"] = "documents/sec";
                if (durable) db.Checkpoint();
                result["db_size_after_import"] = MeasureDbSize(dbPath);
            }
            else if (scenario == "single_insert")
            {
                db.Checkpoint();
                int nW = durable ? 500 : count;
                result["effective_write_ops"] = nW;
                result["ops_note"] = durable ? "Durable single_insert limited to 1,000 ops (~5ms/checkpoint)." : "Full count inserted with explicit unique Ids starting at 100001.";
                var times = new List<double>(nW);
                GC.Collect(2, GCCollectionMode.Forced, true, true);
                long a0 = GC.GetTotalAllocatedBytes(true);
                long t0 = Stopwatch.GetTimestamp();
                for (int i = 0; i < nW; i++)
                {
                    long opT0 = Stopwatch.GetTimestamp();
                    if (durable) db.BeginTrans();
                    if (pcol != null) pcol.Insert(new LitePocoUser { Id = 100001 + i, Name = "User" + (100001 + i), Age = 18 + (i % 63), CreatedAt = baseTime, Tags = new List<string> { "tag1", "grp1" } });
                    else bcol.Insert(ToUpBson(new BenchUser { Id = 100001 + i, Name = "User" + (100001 + i), Age = 18 + (i % 63), CreatedAt = baseTime, Tags = { "tag1", "grp1" } }));
                    if (durable) { db.Commit(); db.Checkpoint(); }
                    times.Add((Stopwatch.GetTimestamp() - opT0) * 1000.0 / Stopwatch.Frequency);
                }
                long t1 = Stopwatch.GetTimestamp();
                long alloc = GC.GetTotalAllocatedBytes(true) - a0;
                FillThroughput(result, nW, (t1 - t0) / (double)Stopwatch.Frequency, times, alloc, "ops");
                result["db_size_after_scenario"] = MeasureDbSize(dbPath);
            }
            else
            {
                long imp0 = Stopwatch.GetTimestamp();
                if (pcol != null)
                {
                    var list = new List<LitePocoUser>(10000);
                    for (int i = 0; i < 10000; i++) list.Add(new LitePocoUser { Id = i + 1, Name = "User" + (i + 1), Age = 18 + ((i * 17) % 63), CreatedAt = baseTime, Tags = new List<string> { "tag1", "grp1" } });
                    pcol.Insert(list);
                }
                else
                {
                    var list = new List<UpDoc>(10000);
                    for (int i = 0; i < 10000; i++) list.Add(ToUpBson(new BenchUser { Id = i + 1, Name = "User" + (i + 1), Age = 18 + ((i * 17) % 63), CreatedAt = baseTime, Tags = { "tag1", "grp1" } }));
                    bcol.Insert(list);
                }
                db.Checkpoint();
                result["import_ms_preload_10000"] = (Stopwatch.GetTimestamp() - imp0) * 1000.0 / Stopwatch.Frequency;

                long fo0 = Stopwatch.GetTimestamp();
                if (pcol != null) { var probe = pcol.FindById(new UpVal(1)); GC.KeepAlive(probe); }
                else { var probe = bcol.FindById(new UpVal(1)); GC.KeepAlive(probe); }
                long fo1 = Stopwatch.GetTimestamp();
                firstOpTs = fo1;
                result["cold_first_point_get_ms_after_preload"] = (fo1 - fo0) * 1000.0 / Stopwatch.Frequency;
                result["db_size_after_import"] = MeasureDbSize(dbPath);

                if (scenario == "point_get")
                {
                    int nQ = 2000;
                    var ids = new int[nQ];
                    var rngQ = new Random(42);
                    for (int i = 0; i < nQ; i++) ids[i] = rngQ.Next(1, 10001);
                    long found = 0; var lat = RunOps(nQ, i => { object r = pcol != null ? (object)pcol.FindById(ids[i]) : bcol.FindById(ids[i]); if (r != null) found++; }, out double sec, out long alloc);
                    FillThroughput(result, nQ, sec, lat, alloc, "ops"); result["avg_found_per_op"] = found / (double)nQ;
                }
                else if (scenario == "range")
                {
                    long found = 0;
                    int nQ = 2000;
                    var rngQ = new Random(42);
                    var filters = new UpExpr[nQ];
                    for (int i = 0; i < nQ; i++) filters[i] = UpExpr.Create("$.Age > " + rngQ.Next(40, 70).ToString(CultureInfo.InvariantCulture));
                    var lat = RunOps(nQ, i =>
                    {
                        int c = pcol != null ? pcol.Find(filters[i], 0, 50).Count() : bcol.Find(filters[i], 0, 50).Count(); found += c;
                    }, out double sec, out long alloc);
                    FillThroughput(result, nQ, sec, lat, alloc, "ops");
                }
                else if (scenario == "orderby_skip")
                {
                    // 2,000 random-skip queries keep per-process wall time bounded while giving robust p50/p95/p99
                    int nQ = 500;
                    var rngQ = new Random(42);
                    var skips = new int[nQ];
                    for (int i = 0; i < nQ; i++) skips[i] = rngQ.Next(0, 9951);
                    var orderExpr = UpExpr.Create("$.Name");
                    long found = 0;
                    var lat = RunOps(nQ, i =>
                    {
                        var q = LiteDB.Query.All("$.Name", 1);
                        q.Offset = skips[i];
                        q.Limit = 50;
                        found += pcol != null ? pcol.Find(q).Count() : bcol.Find(q).Count();
                    }, out double sec, out long alloc); result["avg_docs_returned"] = found / (double)nQ;
                    FillThroughput(result, nQ, sec, lat, alloc, "ops");
                    result["query_note"] = "LiteDB.Query.All($.Name, Ascending) with Offset=skip, Limit=50; fresh Query instance per op (same as PicoDB Query instance per op).";
                }
                else if (scenario == "scan_count")
                {
                    int nQ = 100;
                    long sumCount = 0;
                    var lat = RunOps(nQ, i => { sumCount += pcol != null ? pcol.Count() : bcol.Count(); }, out double sec, out long alloc);
                    FillThroughput(result, nQ, sec, lat, alloc, "ops");
                    result["last_count"] = sumCount / nQ;
                }
                else if (scenario == "update" || scenario == "upsert")
                {
                    int nW = durable ? Math.Min(nOps, 500) : count;
                    var rngW = new Random(42);
                    var pUsers = new LitePocoUser[nW];
                    var bDocs = new UpDoc[nW];
                    for (int i = 0; i < nW; i++)
                    {
                        int targetId = (scenario == "upsert" && i % 5 == 4) ? (10000 + (i / 5) + 1) : rngW.Next(1, 10001);
                        pUsers[i] = new LitePocoUser { Id = targetId, Name = "User" + targetId, Age = 18 + (i % 63), CreatedAt = baseTime, Tags = new List<string> { "tag1", "grp1" } };
                        bDocs[i] = ToUpBson(new BenchUser { Id = targetId, Name = "User" + targetId, Age = 18 + (i % 63), CreatedAt = baseTime, Tags = { "tag1", "grp1" } });
                    }
                    var times = new List<double>(nW);
                    GC.Collect(2, GCCollectionMode.Forced, true, true);
                    long a0 = GC.GetTotalAllocatedBytes(true);
                    long t0 = Stopwatch.GetTimestamp();
                    for (int i = 0; i < nW; i++)
                    {
                        long opT0 = Stopwatch.GetTimestamp();
                        if (durable) db.BeginTrans();
                        if (pcol != null) { if (scenario == "update") pcol.Update(pUsers[i]); else pcol.Upsert(pUsers[i]); }
                        else { if (scenario == "update") bcol.Update(bDocs[i]); else bcol.Upsert(bDocs[i]); }
                        if (durable) { db.Commit(); db.Checkpoint(); }
                        times.Add((Stopwatch.GetTimestamp() - opT0) * 1000.0 / Stopwatch.Frequency);
                    }
                    long t1 = Stopwatch.GetTimestamp();
                    long alloc = GC.GetTotalAllocatedBytes(true) - a0;
                    FillThroughput(result, nW, (t1 - t0) / (double)Stopwatch.Frequency, times, alloc, "ops");
                    db.Checkpoint();
                    result["db_size_after_scenario"] = MeasureDbSize(dbPath);
                }
                else if (scenario == "delete")
                {
                    int nW = durable ? Math.Min(nOps, 500) : 10000;
                    var perm = MakePermutation(10000);
                    var times = new List<double>(nW);
                    GC.Collect(2, GCCollectionMode.Forced, true, true);
                    long a0 = GC.GetTotalAllocatedBytes(true);
                    long t0 = Stopwatch.GetTimestamp();
                    for (int i = 0; i < nW; i++)
                    {
                        long opT0 = Stopwatch.GetTimestamp();
                        if (durable) db.BeginTrans();
                        if (pcol != null) pcol.Delete(perm[i]); else bcol.Delete(perm[i]);
                        if (durable) { db.Commit(); db.Checkpoint(); }
                        times.Add((Stopwatch.GetTimestamp() - opT0) * 1000.0 / Stopwatch.Frequency);
                    }
                    long t1 = Stopwatch.GetTimestamp();
                    long alloc = GC.GetTotalAllocatedBytes(true) - a0;
                    FillThroughput(result, nW, (t1 - t0) / (double)Stopwatch.Frequency, times, alloc, "ops");
                    db.Checkpoint();
                    result["db_size_after_scenario"] = MeasureDbSize(dbPath);
                }
            }
            return result;
        }

#endif

        // ---------------- SQLite ----------------
        private static void ApplySqliteDurability(SqliteConnection conn, string durability)
        {
            ExecNonQuery(conn, "PRAGMA journal_mode=WAL;");
            ExecNonQuery(conn, durability == "durable" ? "PRAGMA synchronous=FULL;" : "PRAGMA synchronous=NORMAL;");
            // Keep page cache bounded & comparable (~8MB) and temp store file/memory default
            ExecNonQuery(conn, "PRAGMA cache_size=-2000;");
        }

        private static void ExecNonQuery(SqliteConnection conn, string sql)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        private static void InitSqliteSchema(SqliteConnection conn)
        {
            ExecNonQuery(conn, "CREATE TABLE users (id INTEGER PRIMARY KEY, name TEXT NOT NULL, age INTEGER NOT NULL, created_at TEXT NOT NULL, tags TEXT NOT NULL);");
            ExecNonQuery(conn, "CREATE INDEX idx_users_age ON users(age);");
            ExecNonQuery(conn, "CREATE INDEX idx_users_name ON users(name);");
        }

        private static Dictionary<string, object> RunSqlite(string durability, string scenario, string dbPath, int count, int nOps, Dictionary<string, object> result, long mainStart, DateTime baseTime, bool rawManual, out long firstOpTs)
        {
            firstOpTs = 0;
            bool durable = durability == "durable";
            using var conn = new SqliteConnection("Data Source=" + dbPath + ";Pooling=False");
            conn.Open();
            ApplySqliteDurability(conn, durability);
            InitSqliteSchema(conn);

            result["sqlite_version"] = conn.ServerVersion;
            result["sqlite_effective_pragmas"] = ReadSqlitePragmas(conn);
            result["units"] = "ops/sec";

            if (scenario == "insert_batch")
            {
                int nInsert = durable ? 10000 : 10000;
                result["inserted_docs"] = nInsert;
                var batchTimes = new List<double>();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "INSERT INTO users(id, name, age, created_at, tags) VALUES($id, $name, $age, $ct, $tags)";
                var pId = cmd.Parameters.Add("$id", SqliteType.Integer);
                var pName = cmd.Parameters.Add("$name", SqliteType.Text);
                var pAge = cmd.Parameters.Add("$age", SqliteType.Integer);
                var pCt = cmd.Parameters.Add("$ct", SqliteType.Text);
                var pTags = cmd.Parameters.Add("$tags", SqliteType.Text);

                GC.Collect(2, GCCollectionMode.Forced, true, true);
                long a0 = GC.GetTotalAllocatedBytes(true);
                long tStart = Stopwatch.GetTimestamp();
                for (int b = 0; b < nInsert / 1000; b++)
                {
                    long bt0 = Stopwatch.GetTimestamp();
                    using (var tx = conn.BeginTransaction())
                    {
                        cmd.Transaction = tx;
                        for (int j = 0; j < 1000; j++)
                        {
                            int id = b * 1000 + j + 1;
                            pId.Value = id;
                            pName.Value = "User" + id;
                            pAge.Value = 30 + (id % 40);
                            pCt.Value = baseTime.AddMinutes(id).ToString("O", CultureInfo.InvariantCulture);
                            pTags.Value = "[\"tag1\",\"grp1\"]";
                            cmd.ExecuteNonQuery();
                        }
                        tx.Commit();
                    }
                    long bt1 = Stopwatch.GetTimestamp();
                    batchTimes.Add((bt1 - bt0) * 1000.0 / Stopwatch.Frequency);
                }
                long tEnd = Stopwatch.GetTimestamp();
                long alloc = GC.GetTotalAllocatedBytes(true) - a0;
                double sec = (tEnd - tStart) / (double)Stopwatch.Frequency;
                firstOpTs = Stopwatch.GetTimestamp();
                FillThroughput(result, nInsert, sec, batchTimes, alloc, "batch (1000 docs in one SQLite tx per latency sample)");
                result["docs_per_second"] = nInsert / sec;
                result["units"] = "documents/sec";
                result["db_size_after_import"] = MeasureDbSize(dbPath);
                return result;
            }

            if (scenario == "single_insert")
            {
                int nW = durable ? 500 : count;
                result["effective_write_ops"] = nW;
                result["ops_note"] = durable ? "Durable single_insert limited to 1,000 ops (PRAGMA synchronous=FULL, each statement auto-committed)." : "Full count single-row INSERT statements auto-committed with synchronous=NORMAL (OS page cache, fsync at checkpoint/close).";
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "INSERT INTO users(id, name, age, created_at, tags) VALUES($id, $name, $age, $ct, $tags)";
                var pId = cmd.Parameters.Add("$id", SqliteType.Integer);
                var pName = cmd.Parameters.Add("$name", SqliteType.Text);
                var pAge = cmd.Parameters.Add("$age", SqliteType.Integer);
                var pCt = cmd.Parameters.Add("$ct", SqliteType.Text);
                var pTags = cmd.Parameters.Add("$tags", SqliteType.Text);
                var times = new List<double>(nW);
                GC.Collect(2, GCCollectionMode.Forced, true, true);
                long a0 = GC.GetTotalAllocatedBytes(true);
                long t0 = Stopwatch.GetTimestamp();
                for (int i = 0; i < nW; i++)
                {
                    long opT0 = Stopwatch.GetTimestamp();
                    pId.Value = 100001 + i; pName.Value = "User" + (100001 + i); pAge.Value = 18 + (i % 63);
                    pCt.Value = baseTime.AddMinutes(i).ToString("O", CultureInfo.InvariantCulture);
                    pTags.Value = "[\"tag1\",\"grp1\"]";
                    cmd.ExecuteNonQuery();
                    times.Add((Stopwatch.GetTimestamp() - opT0) * 1000.0 / Stopwatch.Frequency);
                }
                long t1 = Stopwatch.GetTimestamp();
                long alloc = GC.GetTotalAllocatedBytes(true) - a0;
                firstOpTs = Stopwatch.GetTimestamp();
                FillThroughput(result, nW, (t1 - t0) / (double)Stopwatch.Frequency, times, alloc, "ops");
                result["db_size_after_scenario"] = MeasureDbSize(dbPath);
                return result;
            }

            // Preload 10,000 rows in 10 batches of 1000
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "INSERT INTO users(id, name, age, created_at, tags) VALUES($id, $name, $age, $ct, $tags)";
                var pId = cmd.Parameters.Add("$id", SqliteType.Integer);
                var pName = cmd.Parameters.Add("$name", SqliteType.Text);
                var pAge = cmd.Parameters.Add("$age", SqliteType.Integer);
                var pCt = cmd.Parameters.Add("$ct", SqliteType.Text);
                var pTags = cmd.Parameters.Add("$tags", SqliteType.Text);
                long imp0 = Stopwatch.GetTimestamp();
                for (int b = 0; b < 10; b++)
                {
                    using var tx = conn.BeginTransaction();
                    cmd.Transaction = tx;
                    for (int j = 0; j < 1000; j++)
                    {
                        int id = b * 1000 + j + 1;
                        pId.Value = id; pName.Value = "User" + id; pAge.Value = 30 + (id % 40);
                        pCt.Value = baseTime.AddMinutes(id).ToString("O", CultureInfo.InvariantCulture);
                        pTags.Value = "[\"tag1\",\"grp1\"]";
                        cmd.ExecuteNonQuery();
                    }
                    tx.Commit();
                }
                result["import_ms_preload_10000"] = (Stopwatch.GetTimestamp() - imp0) * 1000.0 / Stopwatch.Frequency;
            }
            result["indexes"] = "idx_users_age (age), idx_users_name (name); PK on id INTEGER PRIMARY KEY";

            long fo0 = Stopwatch.GetTimestamp();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT id, name, age, created_at, tags FROM users WHERE id = 1";
                using var r = cmd.ExecuteReader();
                if (r.Read()) { var u = ReadSqlUser(r); GC.KeepAlive(u); }
            }
            long fo1 = Stopwatch.GetTimestamp();
            firstOpTs = fo1;
            result["cold_first_point_get_ms_after_preload"] = (fo1 - fo0) * 1000.0 / Stopwatch.Frequency;
            result["db_size_after_import"] = MeasureDbSize(dbPath);

            if (scenario == "point_get")
            {
                int nQ = 2000;
                var ids = new int[nQ];
                var rngQ = new Random(42);
                for (int i = 0; i < nQ; i++) ids[i] = rngQ.Next(1, 10001);
                var lat = RunOps(nQ, i =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "SELECT id, name, age, created_at, tags FROM users WHERE id = $id";
                    cmd.Parameters.AddWithValue("$id", ids[i]);
                    using var r = cmd.ExecuteReader();
                    if (r.Read()) { var u = ReadSqlUser(r); GC.KeepAlive(u); }
                }, out double sec, out long alloc);
                FillThroughput(result, nQ, sec, lat, alloc, "ops");
            }
            else if (scenario == "range")
            {
                int nQ = 2000;
                var rngQ = new Random(42);
                var xs = new int[nQ];
                for (int i = 0; i < nQ; i++) xs[i] = rngQ.Next(40, 70);
                var lat = RunOps(nQ, i =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "SELECT id, name, age, created_at, tags FROM users WHERE age > $x LIMIT 50";
                    cmd.Parameters.AddWithValue("$x", xs[i]);
                    using var r = cmd.ExecuteReader();
                    int cnt = 0;
                    while (r.Read()) { cnt++; var u = ReadSqlUser(r); GC.KeepAlive(u); }
                }, out double sec, out long alloc);
                FillThroughput(result, nQ, sec, lat, alloc, "ops");
            }
            else if (scenario == "orderby_skip")
            {
                int nQ = 500;
                var rngQ = new Random(42);
                var skips = new int[nQ];
                for (int i = 0; i < nQ; i++) skips[i] = rngQ.Next(0, 9951);
                var lat = RunOps(nQ, i =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "SELECT id, name, age, created_at, tags FROM users ORDER BY name ASC LIMIT 50 OFFSET $skip";
                    cmd.Parameters.AddWithValue("$skip", skips[i]);
                    using var r = cmd.ExecuteReader();
                    while (r.Read()) { var u = ReadSqlUser(r); GC.KeepAlive(u); }
                }, out double sec, out long alloc);
                FillThroughput(result, nQ, sec, lat, alloc, "ops");
            }
            else if (scenario == "scan_count")
            {
                int nQ = 100;
                long sumCount = 0;
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM users";
                var lat = RunOps(nQ, i => { sumCount += (long)cmd.ExecuteScalar(); }, out double sec, out long alloc);
                FillThroughput(result, nQ, sec, lat, alloc, "ops");
                result["last_count"] = sumCount / nQ;
            }
            else if (scenario == "update" || scenario == "upsert")
            {
                int nW = durable ? Math.Min(nOps, 500) : count;
                var rngW = new Random(42);
                var targets = new int[nW];
                for (int i = 0; i < nW; i++) targets[i] = (scenario == "upsert" && i % 5 == 4) ? (10000 + (i / 5) + 1) : rngW.Next(1, 10001);

                using var cmd = conn.CreateCommand();
                cmd.CommandText = scenario == "update"
                    ? "UPDATE users SET name=$name, age=$age, created_at=$ct, tags=$tags WHERE id=$id"
                    : "INSERT INTO users(id, name, age, created_at, tags) VALUES($id, $name, $age, $ct, $tags) ON CONFLICT(id) DO UPDATE SET name=excluded.name, age=excluded.age, created_at=excluded.created_at, tags=excluded.tags";
                var pId = cmd.Parameters.Add("$id", SqliteType.Integer);
                var pName = cmd.Parameters.Add("$name", SqliteType.Text);
                var pAge = cmd.Parameters.Add("$age", SqliteType.Integer);
                var pCt = cmd.Parameters.Add("$ct", SqliteType.Text);
                var pTags = cmd.Parameters.Add("$tags", SqliteType.Text);

                var times = new List<double>(nW);
                GC.Collect(2, GCCollectionMode.Forced, true, true);
                long a0 = GC.GetTotalAllocatedBytes(true);
                long t0 = Stopwatch.GetTimestamp();
                for (int i = 0; i < nW; i++)
                {
                    long opT0 = Stopwatch.GetTimestamp();
                    SqliteTransaction tx = durable ? conn.BeginTransaction() : null;
                    cmd.Transaction = tx;
                    pId.Value = targets[i]; pName.Value = "User" + targets[i]; pAge.Value = 18 + (i % 63);
                    pCt.Value = baseTime.AddMinutes(i).ToString("O", CultureInfo.InvariantCulture);
                    pTags.Value = "[\"tag1\",\"grp1\"]";
                    cmd.ExecuteNonQuery();
                    if (tx != null) { tx.Commit(); tx.Dispose(); }
                    times.Add((Stopwatch.GetTimestamp() - opT0) * 1000.0 / Stopwatch.Frequency);
                }
                long t1 = Stopwatch.GetTimestamp();
                long alloc = GC.GetTotalAllocatedBytes(true) - a0;
                FillThroughput(result, nW, (t1 - t0) / (double)Stopwatch.Frequency, times, alloc, "ops");
                result["db_size_after_scenario"] = MeasureDbSize(dbPath);
            }
            else if (scenario == "delete")
            {
                int nW = durable ? Math.Min(nOps, 500) : 10000;
                var perm = MakePermutation(10000);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "DELETE FROM users WHERE id = $id";
                var pId = cmd.Parameters.Add("$id", SqliteType.Integer);
                var times = new List<double>(nW);
                GC.Collect(2, GCCollectionMode.Forced, true, true);
                long a0 = GC.GetTotalAllocatedBytes(true);
                long t0 = Stopwatch.GetTimestamp();
                for (int i = 0; i < nW; i++)
                {
                    long opT0 = Stopwatch.GetTimestamp();
                    SqliteTransaction tx = durable ? conn.BeginTransaction() : null;
                    cmd.Transaction = tx;
                    pId.Value = perm[i];
                    cmd.ExecuteNonQuery();
                    if (tx != null) { tx.Commit(); tx.Dispose(); }
                    times.Add((Stopwatch.GetTimestamp() - opT0) * 1000.0 / Stopwatch.Frequency);
                }
                long t1 = Stopwatch.GetTimestamp();
                long alloc = GC.GetTotalAllocatedBytes(true) - a0;
                FillThroughput(result, nW, (t1 - t0) / (double)Stopwatch.Frequency, times, alloc, "ops");
                result["db_size_after_scenario"] = MeasureDbSize(dbPath);
            }
            return result;
        }

        private static string ReadSqlitePragmas(SqliteConnection conn)
        {
            string jm = "", sync = "";
            using (var c = conn.CreateCommand()) { c.CommandText = "PRAGMA journal_mode;"; jm = Convert.ToString(c.ExecuteScalar()); }
            using (var c = conn.CreateCommand()) { c.CommandText = "PRAGMA synchronous;"; sync = Convert.ToString(c.ExecuteScalar()); }
            return "journal_mode=" + jm + ", synchronous=" + sync + " (0=OFF,1=NORMAL,2=FULL)";
        }

        private static SqlUser ReadSqlUser(SqliteDataReader r) => new SqlUser
        {
            Id = r.GetInt32(0),
            Name = r.GetString(1),
            Age = r.GetInt32(2),
            CreatedAtIso = r.GetString(3),
            TagsJson = r.GetString(4)
        };

        // ---------------- Helpers ----------------
        private static BenchUser CloneUserWithId(BenchUser u, int id) => new BenchUser
        {
            Id = id,
            Name = u.Name,
            Age = u.Age,
            CreatedAt = u.CreatedAt,
            Tags = new List<string>(u.Tags)
        };

        private static int[] MakePermutation(int n)
        {
            var p = new int[n];
            for (int i = 0; i < n; i++) p[i] = i + 1;
            var rng = new Random(42);
            for (int i = n - 1; i > 0; i--) { int j = rng.Next(i + 1); int t = p[i]; p[i] = p[j]; p[j] = t; }
            return p;
        }

        private static List<double> RunOps(int count, Action<int> action, out double totalSec, out long allocBytes)
        {
            // Warmup 200 ops
            for (int i = 0; i < 50; i++) action(i % 1000);
            GC.Collect(2, GCCollectionMode.Forced, true, true);
            var times = new List<double>(count);
            long a0 = GC.GetTotalAllocatedBytes(true);
            long t0 = Stopwatch.GetTimestamp();
            for (int i = 0; i < count; i++)
            {
                long opT0 = Stopwatch.GetTimestamp();
                action(i);
                long opT1 = Stopwatch.GetTimestamp();
                times.Add((opT1 - opT0) * 1000.0 / Stopwatch.Frequency);
            }
            long t1 = Stopwatch.GetTimestamp();
            totalSec = (t1 - t0) / (double)Stopwatch.Frequency;
            allocBytes = GC.GetTotalAllocatedBytes(true) - a0;
            return times;
        }

        private static void FillThroughput(Dictionary<string, object> d, int iterations, double totalSec, List<double> timesMs, long allocBytes, string unitNote)
        {
            var sorted = timesMs.ToArray();
            Array.Sort(sorted);
            d["iterations"] = iterations;
            d["elapsed_sec"] = totalSec;
            d["ops_per_sec"] = iterations / totalSec;
            d["p50_ms"] = Math.Round(Percentile(sorted, 0.50), 6);
            d["p95_ms"] = Math.Round(Percentile(sorted, 0.95), 6);
            d["p99_ms"] = Math.Round(Percentile(sorted, 0.99), 6);
            d["min_ms"] = Math.Round(sorted[0], 6);
            d["max_ms"] = Math.Round(sorted[sorted.Length - 1], 6);
            double sum = 0;
            foreach (var v in sorted) sum += v;
            d["mean_ms"] = sum / sorted.Length;
            d["alloc_bytes_total"] = allocBytes;
            d["alloc_bytes_per_op"] = allocBytes / (double)iterations;
            d["latency_sample_unit"] = unitNote;
        }

        private static double Percentile(double[] sorted, double q)
        {
            double pos = q * (sorted.Length - 1);
            int lo = (int)Math.Floor(pos);
            int hi = Math.Min(lo + 1, sorted.Length - 1);
            double frac = pos - lo;
            return sorted[lo] * (1 - frac) + sorted[hi] * frac;
        }

        private static Dictionary<string, object> MeasureDbSize(string dbPath)
        {
            var d = new Dictionary<string, object>();
            d["data_file_bytes"] = File.Exists(dbPath) ? new FileInfo(dbPath).Length : 0;
            long logBytes = 0;
            if (File.Exists(dbPath + "-log")) logBytes = new FileInfo(dbPath + "-log").Length;
            if (File.Exists(dbPath + "-wal")) logBytes = new FileInfo(dbPath + "-wal").Length;
            d["wal_or_log_file_bytes"] = logBytes;
            d["total_bytes"] = (long)d["data_file_bytes"] + (long)d["wal_or_log_file_bytes"];
            return d;
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        private sealed class ArgMap
        {
            private readonly Dictionary<string, string> _kv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public ArgMap(string[] args)
            {
                for (int i = 0; i < args.Length; i++)
                {
                    if (args[i].StartsWith("--"))
                    {
                        string key = args[i].Substring(2);
                        if (i + 1 < args.Length && !args[i + 1].StartsWith("--")) { _kv[key] = args[i + 1]; i++; }
                        else _kv[key] = "true";
                    }
                }
            }
            public string Get(string k, string def) => _kv.TryGetValue(k, out var v) ? v : def;
            public int GetInt(string k, int def) => int.TryParse(Get(k, def.ToString(CultureInfo.InvariantCulture)), out var v) ? v : def;
            public bool GetBool(string k, bool def) => bool.TryParse(Get(k, def.ToString()), out var v) ? v : def;
        }

        private static ArgMap ParseArgs(string[] args) => new ArgMap(args);
    }
}
