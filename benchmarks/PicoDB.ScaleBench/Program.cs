using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using BenchShared;

using AotDb = PicoDB.PicoDatabase;
using AotDoc = PicoDB.BsonDocument;
using AotVal = PicoDB.BsonValue;
using AotExpr = PicoDB.BsonExpression;
using AotPicoQuery = PicoDB.PicoQuery;
#if !AOT_ONLY_SCALEBENCH
using UpDb = LiteDB.LiteDatabase;
using UpDoc = LiteDB.BsonDocument;
using UpVal = LiteDB.BsonValue;
using UpExpr = LiteDB.BsonExpression;
#endif

namespace PicoDB.ScaleBench
{
    [PicoDB.Entity("users")]
    [PicoDB.Index("Age")]
    [PicoDB.Index("Name")]
    public partial class ScaleUser
    {
        [PicoDB.Id] public int Id { get; set; }
        public string Name { get; set; } = "";
        public int Age { get; set; }
        public DateTime CreatedAt { get; set; }
        public List<string> Tags { get; set; } = new List<string>();
        public string Payload { get; set; } = "";
    }

#if !AOT_ONLY_SCALEBENCH
    public class LiteScaleUser
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public int Age { get; set; }
        public DateTime CreatedAt { get; set; }
        public List<string> Tags { get; set; } = new List<string>();
        public string Payload { get; set; } = "";
    }
#endif

    /// <summary>
    /// Scale / document-size / concurrency benchmark that fills the gaps the 10k matrix left:
    ///   * 100k and 1M documents (design 10.4 "10k / 100k / 1M")
    ///   * ~1KB and ~8KB documents (design 10.4 "~200B / 1KB / 8KB")
    ///   * 1 writer + N readers (N=1/4/8) mixed read/write (design 10.3 / 10.4)
    /// peer databases are measured with the same harness (LiteDB JIT, SQLite JIT) at the same scale.
    ///
    /// Independent-process model: `preload` builds a DB file once; every read scenario is then a fresh
    /// process that opens that file (no import cost in the measurement) — same approach as the 10k matrix.
    /// </summary>
    public static class Program
    {
        private const string CollectionName = "users";
        private static string _dbPath;

        public static int Main(string[] args)
        {
            var opt = ParseArgs(args);
            string mode = opt.Get("mode", "picodb-poco");
            string scenario = opt.Get("scenario", "preload");
            int count = opt.GetInt("count", 100000);
            int docSize = opt.GetInt("docsize", 200);
            string outPath = opt.Get("out", null);
            string dbDir = opt.Get("dbdir", Path.Combine(Path.GetTempPath(), "picodb-scalebench"));
            _dbPath = opt.Get("dbpath", Path.Combine(dbDir, "scale-" + mode + "-" + count + "-" + docSize + ".db"));
            int readers = opt.GetInt("readers", 4);
            double seconds = opt.GetDouble("seconds", 5.0);

            Directory.CreateDirectory(dbDir);
            if (scenario == "preload") Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_dbPath)));

            long mainStart = Stopwatch.GetTimestamp();
            var result = new Dictionary<string, object>();
            result["mode"] = mode;
            result["scenario"] = scenario;
            result["count_requested"] = count;
            result["docsize_requested"] = docSize;
            result["seed"] = 42;
            result["runtime_mode"] = RuntimeFeature.IsDynamicCodeCompiled ? "jit" : "nativeaot";
            result["framework"] = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription;
            result["gc_server"] = GCSettings.IsServerGC;
            result["processor_count"] = Environment.ProcessorCount;
            result["command_line"] = Environment.CommandLine;

            try
            {
                switch (scenario)
                {
                    case "preload":
                        result["preload"] = Preload(mode, count, docSize);
                        break;
                    case "all_reads":
                        result["scenarios"] = RunAllReads(mode, count, docSize);
                        break;
                    case "concurrency":
                        result["concurrency"] = RunConcurrency(mode, readers, seconds);
                        break;
                    default:
                        throw new ArgumentException("unknown scenario " + scenario);
                }
                result["success"] = true;
            }
            catch (Exception ex)
            {
                result["success"] = false;
                result["error"] = ex.ToString();
            }
            result["elapsed_sec"] = (Stopwatch.GetTimestamp() - mainStart) / (double)Stopwatch.Frequency;

            string json = MiniJson.Serialize(result);
            if (!string.IsNullOrEmpty(outPath))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath)));
                File.WriteAllText(outPath, json);
            }
            Console.WriteLine("RESULT_JSON_WRITTEN " + (outPath ?? "(stdout)"));
            if (!(bool)result["success"]) { Console.Error.WriteLine(result["error"]); return 1; }
            return 0;
        }

        // ---------------- dataset ----------------

        private static ScaleUser[] MakeUsers(int n, int docSize, DateTime baseTime)
        {
            // Doc size knob (design 10.4: ~200 B / 1 KB / 8 KB documents). The base document
            // (Id, Name, Age, CreatedAt, Tags[2]) measures 107 B of BSON; the rest is filled with a single
            // ASCII string payload, calibrated from a probe so the measured bson_doc_bytes_probe is the
            // requested size (payload chars == payload bytes for ASCII).
            var probe = new ScaleUser
            {
                Id = 1, Name = "User1", Age = 30, CreatedAt = baseTime,
                Tags = new List<string> { "tag1", "grp1" }, Payload = ""
            };
            int baseBytes = (int)AotSerializer(ToAotBson(probe));
            int payloadChars = Math.Max(0, docSize - baseBytes);
            var payload = payloadChars == 0 ? "" : new string('x', payloadChars);
            var rng = new Random(42);
            var arr = new ScaleUser[n];
            for (int i = 0; i < n; i++)
            {
                arr[i] = new ScaleUser
                {
                    Id = i + 1,
                    Name = "User" + (i + 1).ToString(CultureInfo.InvariantCulture),
                    Age = 18 + ((i * 17) % 63),
                    CreatedAt = baseTime.AddMinutes(rng.Next(0, 500000)),
                    Tags = new List<string> { "tag" + (i % 7), "grp" + (i % 13) },
                    Payload = payload
                };
            }
            return arr;
        }

        private static Dictionary<string, object> Preload(string mode, int count, int docSize)
        {
            var baseTime = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var users = MakeUsers(count, docSize, baseTime);
            TryDelete(_dbPath);
            TryDelete(_dbPath + "-log");
            long t0 = Stopwatch.GetTimestamp();
            long imported = 0;
            long bsonBytes = 0;

            if (mode.StartsWith("picodb", StringComparison.Ordinal))
            {
                using var db = new AotDb(_dbPath);
                db.Engine.Pragma("CHECKPOINT", 1000);
                if (mode == "picodb-poco")
                {
                    var col = db.Collection(ScaleUserSchema.Instance);
                    var probe = new AotDoc();
                    ScaleUserSchema.Instance.Converter.Write(users[0], probe);
                    bsonBytes = AotSerializer(probe);
                    const int batchSize = 1000;
                    for (int b = 0; b * batchSize < count; b++)
                    {
                        int n = Math.Min(batchSize, count - b * batchSize);
                        var batch = new List<ScaleUser>(n);
                        for (int j = 0; j < n; j++) batch.Add(users[b * batchSize + j]);
                        col.Insert(batch);
                        imported += n;
                    }
                }
                else
                {
                    var col = db.GetCollection(CollectionName);
                    col.EnsureIndex("idx_Age", "$.Age", false);
                    col.EnsureIndex("idx_Name", "$.Name", false);
                    var probe = ToAotBson(users[0]);
                    bsonBytes = AotSerializer(probe);
                    const int batchSize = 1000;
                    for (int b = 0; b * batchSize < count; b++)
                    {
                        int n = Math.Min(batchSize, count - b * batchSize);
                        var batch = new List<AotDoc>(n);
                        for (int j = 0; j < n; j++) batch.Add(ToAotBson(users[b * batchSize + j]));
                        col.Insert(batch);
                        imported += n;
                    }
                }
                db.Checkpoint();
            }
#if !AOT_ONLY_SCALEBENCH
            else if (mode.StartsWith("litedb", StringComparison.Ordinal))
            {
                using var db = new UpDb(new LiteDB.ConnectionString { Filename = _dbPath });
                db.Pragma("CHECKPOINT", 1000);
                if (mode == "litedb-poco")
                {
                    var col = db.GetCollection<LiteScaleUser>(CollectionName);
                    col.EnsureIndex(x => x.Age, false);
                    col.EnsureIndex(x => x.Name, false);
                    const int batchSize = 1000;
                    for (int b = 0; b * batchSize < count; b++)
                    {
                        int n = Math.Min(batchSize, count - b * batchSize);
                        var batch = new List<LiteScaleUser>(n);
                        for (int j = 0; j < n; j++)
                        {
                            var u = users[b * batchSize + j];
                            batch.Add(new LiteScaleUser { Id = u.Id, Name = u.Name, Age = u.Age, CreatedAt = u.CreatedAt, Tags = u.Tags, Payload = u.Payload });
                        }
                        col.Insert(batch);
                        imported += n;
                    }
                }
                else
                {
                    var col = db.GetCollection(CollectionName);
                    col.EnsureIndex("Age", UpExpr.Create("$.Age"), false);
                    col.EnsureIndex("Name", UpExpr.Create("$.Name"), false);
                    const int batchSize = 1000;
                    for (int b = 0; b * batchSize < count; b++)
                    {
                        int n = Math.Min(batchSize, count - b * batchSize);
                        var batch = new List<UpDoc>(n);
                        for (int j = 0; j < n; j++) batch.Add(ToUpBson(users[b * batchSize + j]));
                        col.Insert(batch);
                        imported += n;
                    }
                }
                db.Checkpoint();
            }
#endif
            else if (mode == "sqlite-poco")
            {
                using var conn = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + _dbPath + ";Pooling=False");
                conn.Open();
                Exec(conn, "PRAGMA journal_mode=WAL;");
                Exec(conn, "PRAGMA synchronous=NORMAL;");
                Exec(conn, "PRAGMA cache_size=-2000;");
                Exec(conn, "CREATE TABLE users (id INTEGER PRIMARY KEY, name TEXT NOT NULL, age INTEGER NOT NULL, created_at TEXT NOT NULL, tags TEXT NOT NULL, payload TEXT NOT NULL);");
                Exec(conn, "CREATE INDEX idx_users_age ON users(age);");
                Exec(conn, "CREATE INDEX idx_users_name ON users(name);");
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "INSERT INTO users(id, name, age, created_at, tags, payload) VALUES($id, $name, $age, $ct, $tags, $payload)";
                var pId = cmd.Parameters.Add("$id", Microsoft.Data.Sqlite.SqliteType.Integer);
                var pName = cmd.Parameters.Add("$name", Microsoft.Data.Sqlite.SqliteType.Text);
                var pAge = cmd.Parameters.Add("$age", Microsoft.Data.Sqlite.SqliteType.Integer);
                var pCt = cmd.Parameters.Add("$ct", Microsoft.Data.Sqlite.SqliteType.Text);
                var pTags = cmd.Parameters.Add("$tags", Microsoft.Data.Sqlite.SqliteType.Text);
                var pPayload = cmd.Parameters.Add("$payload", Microsoft.Data.Sqlite.SqliteType.Text);
                const int batchSize = 1000;
                for (int b = 0; b * batchSize < count; b++)
                {
                    int n = Math.Min(batchSize, count - b * batchSize);
                    using var tx = conn.BeginTransaction();
                    cmd.Transaction = tx;
                    for (int j = 0; j < n; j++)
                    {
                        var u = users[b * batchSize + j];
                        pId.Value = u.Id; pName.Value = u.Name; pAge.Value = u.Age;
                        pCt.Value = u.CreatedAt.ToString("O", CultureInfo.InvariantCulture);
                        pTags.Value = "[\"tag1\",\"grp1\"]";
                        pPayload.Value = u.Payload;
                        cmd.ExecuteNonQuery();
                    }
                    tx.Commit();
                    imported += n;
                }
                Exec(conn, "PRAGMA wal_checkpoint(TRUNCATE);");
            }
            else
            {
                throw new ArgumentException("unknown mode " + mode);
            }

            double importSec = (Stopwatch.GetTimestamp() - t0) / (double)Stopwatch.Frequency;
            var d = new Dictionary<string, object>();
            d["imported_docs"] = imported;
            d["import_sec"] = importSec;
            d["import_docs_per_sec"] = imported / importSec;
            d["bson_doc_bytes_probe"] = bsonBytes;
            d["db_size"] = DbSize(_dbPath);
            return d;
        }

        private static long AotSerializer(AotDoc doc)
        {
            try { return PicoDB.BsonSerializer.Serialize(doc).LongLength; }
            catch { return 0; }
        }

        private static AotDoc ToAotBson(ScaleUser u)
        {
            var tags = new PicoDB.BsonArray();
            foreach (var t in u.Tags) tags.Add(t);
            return new AotDoc
            {
                ["_id"] = u.Id,
                ["Name"] = u.Name,
                ["Age"] = u.Age,
                ["CreatedAt"] = u.CreatedAt,
                ["Tags"] = tags,
                ["Payload"] = u.Payload
            };
        }

#if !AOT_ONLY_SCALEBENCH
        private static UpDoc ToUpBson(ScaleUser u)
        {
            var tags = new LiteDB.BsonArray();
            foreach (var t in u.Tags) tags.Add(t);
            var d = new UpDoc();
            d["_id"] = u.Id;
            d["Name"] = u.Name;
            d["Age"] = u.Age;
            d["CreatedAt"] = u.CreatedAt;
            d["Tags"] = tags;
            d["Payload"] = u.Payload;
            return d;
        }
#endif

        // ---------------- read scenarios on a preloaded db ----------------

        private static Dictionary<string, object> RunAllReads(string mode, int count, int docSize)
        {
            var scenarios = new Dictionary<string, object>();
            // Iteration counts scale down with dataset size so the whole suite stays inside a few minutes
            // per process; the exact count is always reported in `iterations`.
            int nPoint = 2000;
            int nRange = count >= 1000000 ? 200 : 500;
            int nOrder = count >= 1000000 ? 20 : 100;
            int nScan = count >= 1000000 ? 5 : 30;
            int nUpdate = count >= 1000000 ? 200 : 1000;

            if (mode.StartsWith("picodb", StringComparison.Ordinal))
            {
                using var db = new AotDb(_dbPath);
                db.Engine.Pragma("CHECKPOINT", 1000);
                if (mode == "picodb-poco")
                {
                    var col = db.Collection(ScaleUserSchema.Instance);
                    AddReadResults(scenarios, nPoint, nRange, nOrder, nScan, nUpdate, count,
                        pointGet: ids => { long n = 0; for (int i = 0; i < ids.Length; i++) { if (col.FindById(ids[i]) != null) n++; } return n; },
                        range: (x, limit) => col.Find(new AotPicoQuery(AotExpr.Create("$.Age > " + x.ToString(CultureInfo.InvariantCulture)))).Take(limit).ToList().Count,
                        orderBySkip: (skip, limit) => col.Find((AotPicoQuery)null).OrderBy("Name").Skip(skip).Take(limit).ToList().Count,
                        scanCount: () => col.Count(),
                        update: i => { var u = col.FindById(i); if (u == null) return false; u.Age = 18 + ((u.Age + 1) % 63); return col.Update(u); });
                }
                else
                {
                    var col = db.GetCollection(CollectionName);
                    AddReadResults(scenarios, nPoint, nRange, nOrder, nScan, nUpdate, count,
                        pointGet: ids => { long n = 0; for (int i = 0; i < ids.Length; i++) { if (col.FindById(new AotVal(ids[i])) != null) n++; } return n; },
                        range: (x, limit) => col.Find(AotPicoQuery.From("$.Age > @0", new AotDoc { ["0"] = x }), null, false, 0, limit).Count,
                        orderBySkip: (skip, limit) => col.Find(null, "Name", false, skip, limit).Count,
                        scanCount: () => col.Count(),
                        update: i => { var d = col.FindById(new AotVal(i)); if (d == null) return false; d["Age"] = 18 + ((d["Age"].AsInt32 + 1) % 63); return col.Update(d); });
                }
            }
#if !AOT_ONLY_SCALEBENCH
            else if (mode.StartsWith("litedb", StringComparison.Ordinal))
            {
                using var db = new UpDb(new LiteDB.ConnectionString { Filename = _dbPath });
                db.Pragma("CHECKPOINT", 1000);
                if (mode == "litedb-poco")
                {
                    var col = db.GetCollection<LiteScaleUser>(CollectionName);
                    AddReadResults(scenarios, nPoint, nRange, nOrder, nScan, nUpdate, count,
                        pointGet: ids => { long n = 0; for (int i = 0; i < ids.Length; i++) { if (col.FindById(ids[i]) != null) n++; } return n; },
                        range: (x, limit) => { var e = UpExpr.Create("$.Age > " + x.ToString(CultureInfo.InvariantCulture)); return col.Find(e, 0, limit).Count(); },
                        orderBySkip: (skip, limit) => { var q = LiteDB.Query.All("$.Name", 1); q.Offset = skip; q.Limit = limit; return col.Find(q).Count(); },
                        scanCount: () => col.Count(),
                        update: i => { var u = col.FindById(i); if (u == null) return false; u.Age = 18 + ((u.Age + 1) % 63); return col.Update(u); });
                }
                else
                {
                    var col = db.GetCollection(CollectionName);
                    AddReadResults(scenarios, nPoint, nRange, nOrder, nScan, nUpdate, count,
                        pointGet: ids => { long n = 0; for (int i = 0; i < ids.Length; i++) { if (col.FindById(new UpVal(ids[i])) != null) n++; } return n; },
                        range: (x, limit) => { var e = UpExpr.Create("$.Age > " + x.ToString(CultureInfo.InvariantCulture)); return col.Find(e, 0, limit).Count(); },
                        orderBySkip: (skip, limit) => { var q = LiteDB.Query.All("$.Name", 1); q.Offset = skip; q.Limit = limit; return col.Find(q).Count(); },
                        scanCount: () => col.Count(),
                        update: i => { var d = col.FindById(new UpVal(i)); if (d == null) return false; d["Age"] = 18 + ((d["Age"].AsInt32 + 1) % 63); return col.Update(d); });
                }
            }
#endif
            else
            {
                using var conn = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + _dbPath + ";Pooling=False");
                conn.Open();
                Exec(conn, "PRAGMA journal_mode=WAL;");
                Exec(conn, "PRAGMA synchronous=NORMAL;");
                Exec(conn, "PRAGMA cache_size=-2000;");
                AddReadResults(scenarios, nPoint, nRange, nOrder, nScan, nUpdate, count,
                    pointGet: ids => { long n = 0; using var cmd = conn.CreateCommand(); cmd.CommandText = "SELECT id FROM users WHERE id = $id"; var p = cmd.Parameters.Add("$id", Microsoft.Data.Sqlite.SqliteType.Integer); for (int i = 0; i < ids.Length; i++) { p.Value = ids[i]; if (cmd.ExecuteScalar() != null) n++; } return n; },
                    range: (x, limit) => { using var cmd = conn.CreateCommand(); cmd.CommandText = "SELECT COUNT(*) FROM (SELECT id FROM users WHERE age > $x LIMIT $lim)"; cmd.Parameters.AddWithValue("$x", x); cmd.Parameters.AddWithValue("$lim", limit); return Convert.ToInt32(cmd.ExecuteScalar()); },
                    orderBySkip: (skip, limit) => { using var cmd = conn.CreateCommand(); cmd.CommandText = "SELECT COUNT(*) FROM (SELECT id FROM users ORDER BY name ASC LIMIT $lim OFFSET $off)"; cmd.Parameters.AddWithValue("$lim", limit); cmd.Parameters.AddWithValue("$off", skip); return Convert.ToInt32(cmd.ExecuteScalar()); },
                    scanCount: () => { using var cmd = conn.CreateCommand(); cmd.CommandText = "SELECT COUNT(*) FROM users"; return Convert.ToInt64(cmd.ExecuteScalar()); },
                    update: i => { using var cmd = conn.CreateCommand(); cmd.CommandText = "UPDATE users SET age = 18 + ((age + 1) % 63) WHERE id = $id"; cmd.Parameters.AddWithValue("$id", i); return cmd.ExecuteNonQuery() > 0; });
            }

            return scenarios;
        }

        private static void AddReadResults(Dictionary<string, object> scenarios, int nPoint, int nRange, int nOrder, int nScan, int nUpdate, int count,
            Func<int[], long> pointGet, Func<int, int, int> range, Func<int, int, int> orderBySkip, Func<long> scanCount, Func<int, bool> update)
        {
            var rng = new Random(42);
            var ids = new int[nPoint];
            for (int i = 0; i < nPoint; i++) ids[i] = rng.Next(1, count + 1);
            scenarios["point_get"] = Measure(nPoint, i => { pointGet(new[] { ids[i] }); }, "ops");

            var xs = new int[nRange];
            for (int i = 0; i < nRange; i++) xs[i] = rng.Next(40, 70);
            scenarios["range"] = Measure(nRange, i => { range(xs[i], 50); }, "ops",
                extra: new Dictionary<string, object> { ["limit"] = 50, ["iterations_note"] = "Age > x LIMIT 50" });

            var skips = new int[nOrder];
            for (int i = 0; i < nOrder; i++) skips[i] = rng.Next(0, Math.Max(1, count - 49));
            scenarios["orderby_skip"] = Measure(nOrder, i => { orderBySkip(skips[i], 50); }, "ops",
                extra: new Dictionary<string, object> { ["limit"] = 50, ["iterations_note"] = "OrderBy(Name).Skip(n).Take(50)" });

            scenarios["scan_count"] = Measure(nScan, i => { scanCount(); }, "ops");

            var targets = new int[nUpdate];
            for (int i = 0; i < nUpdate; i++) targets[i] = rng.Next(1, count + 1);
            scenarios["update"] = Measure(nUpdate, i => { update(targets[i]); }, "ops",
                extra: new Dictionary<string, object> { ["iterations_note"] = "find by id + modify Age + Update" });
        }

        private static Dictionary<string, object> Measure(int iterations, Action<int> action, string unitNote, Dictionary<string, object> extra = null)
        {
            // Warmup (not reported)
            int warm = Math.Min(30, Math.Max(1, iterations / 4));
            for (int i = 0; i < warm; i++) action(i % Math.Max(1, iterations));

            GC.Collect(2, GCCollectionMode.Forced, true, true);
            var times = new List<double>(iterations);
            long a0 = GC.GetTotalAllocatedBytes(true);
            long t0 = Stopwatch.GetTimestamp();
            for (int i = 0; i < iterations; i++)
            {
                long op0 = Stopwatch.GetTimestamp();
                action(i);
                times.Add((Stopwatch.GetTimestamp() - op0) * 1000.0 / Stopwatch.Frequency);
            }
            long t1 = Stopwatch.GetTimestamp();
            long alloc = GC.GetTotalAllocatedBytes(true) - a0;
            double sec = (t1 - t0) / (double)Stopwatch.Frequency;

            var sorted = times.ToArray();
            Array.Sort(sorted);
            var d = new Dictionary<string, object>
            {
                ["iterations"] = iterations,
                ["elapsed_sec"] = sec,
                ["ops_per_sec"] = iterations / sec,
                ["p50_ms"] = Math.Round(Percentile(sorted, 0.50), 6),
                ["p95_ms"] = Math.Round(Percentile(sorted, 0.95), 6),
                ["p99_ms"] = Math.Round(Percentile(sorted, 0.99), 6),
                ["mean_ms"] = Math.Round(sorted.Average(), 6),
                ["min_ms"] = Math.Round(sorted[0], 6),
                ["max_ms"] = Math.Round(sorted[sorted.Length - 1], 6),
                ["alloc_bytes_per_op"] = alloc / (double)iterations,
                ["latency_sample_unit"] = unitNote
            };
            if (extra != null) foreach (var kv in extra) d[kv.Key] = kv.Value;
            return d;
        }

        // ---------------- concurrency: 1 writer + N readers ----------------

        private static Dictionary<string, object> RunConcurrency(string mode, int readers, double seconds)
        {
            var d = new Dictionary<string, object>();
            d["readers"] = readers;
            d["seconds"] = seconds;
            d["mode"] = mode;

            if (!mode.StartsWith("picodb", StringComparison.Ordinal))
                throw new ArgumentException("concurrency scenario measures PicoDB typed/bson collections only: " + mode);

            using var db = new AotDb(_dbPath);
            db.Engine.Pragma("CHECKPOINT", 1000);
            var col = db.Collection(ScaleUserSchema.Instance);

            int seedCount = 10000;           // preload wrote at least this many; writer appends from count+1
            int writerStart = (int)col.Count() + 1;
            long writerOps = 0, writerErrors = 0;
            long readerErrors = 0;
            var readerLatencies = new List<List<double>>();
            var perReaderOps = new long[readers];
            var perKind = new object();
            var perKindCount = new long[4];
            var perKindMs = new double[4];
            long stopAt = Stopwatch.GetTimestamp() + (long)(seconds * Stopwatch.Frequency);
            var swAll = Stopwatch.StartNew();

            var writer = Task.Run(() =>
            {
                int nextId = writerStart;
                while (Stopwatch.GetTimestamp() < stopAt)
                {
                    try
                    {
                        col.Insert(new ScaleUser
                        {
                            Id = nextId,
                            Name = "W" + nextId.ToString(CultureInfo.InvariantCulture),
                            Age = 18 + (nextId % 63),
                            CreatedAt = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                            Tags = new List<string> { "w", "live" },
                            Payload = ""
                        });
                        Interlocked.Increment(ref writerOps);
                        nextId++;
                    }
                    catch { Interlocked.Increment(ref writerErrors); }
                }
            });

            var readerTasks = new Task[readers];
            for (int r = 0; r < readers; r++)
            {
                int rid = r;
                readerLatencies.Add(new List<double>());
                readerTasks[r] = Task.Run(() =>
                {
                    var local = new List<double>(4096);
                    var rng = new Random(100 + rid);
                    long ops = 0;
                    // Reader mix (documented, deterministic): per 100 ops -> 60 point_get, 30 index range
                    // (Age > x, take 20), 9 OrderBy(Name).Skip(n).Take(20), 1 full Count(). A full-table
                    // Count() on a 100k-doc collection is ~70 ms single-threaded, so it is kept rare to
                    // keep the mixed throughput interpretable (it is reported separately per op kind).
                    var kindCount = new long[4];
                    var kindMs = new double[4];
                    while (Stopwatch.GetTimestamp() < stopAt)
                    {
                        try
                        {
                            long t0 = Stopwatch.GetTimestamp();
                            int slot = (int)(ops % 100);
                            int op = slot < 60 ? 0 : (slot < 90 ? 1 : (slot < 99 ? 2 : 3));
                            if (op == 0) col.FindById(rng.Next(1, seedCount + 1));
                            else if (op == 1) col.Find(AotPicoQuery.From("$.Age > @0", new AotDoc { ["0"] = rng.Next(30, 60) })).Take(20).ToList();
                            else if (op == 2) col.Find((AotPicoQuery)null).OrderBy("Name").Skip(rng.Next(0, 5000)).Take(20).ToList();
                            else col.Count();
                            double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                            local.Add(ms);
                            kindCount[op]++; kindMs[op] += ms;
                            ops++;
                        }
                        catch { Interlocked.Increment(ref readerErrors); }
                    }
                    perReaderOps[rid] = ops;
                    readerLatencies[rid] = local;
                    lock (perKind)
                    {
                        for (int k = 0; k < 4; k++) { perKindCount[k] += kindCount[k]; perKindMs[k] += kindMs[k]; }
                    }
                });
            }

            Task.WaitAll(readerTasks);
            writer.Wait();
            double elapsed = swAll.Elapsed.TotalSeconds;

            var allLat = readerLatencies.SelectMany(x => x).ToArray();
            Array.Sort(allLat);
            long readerOps = perReaderOps.Sum();
            d["elapsed_sec"] = elapsed;
            d["writer_ops"] = writerOps;
            d["writer_ops_per_sec"] = writerOps / elapsed;
            d["writer_errors"] = writerErrors;
            d["reader_ops_total"] = readerOps;
            d["reader_ops_per_sec"] = readerOps / elapsed;
            d["reader_errors"] = readerErrors;
            d["reader_p50_ms"] = Math.Round(Percentile(allLat, 0.50), 6);
            d["reader_p95_ms"] = Math.Round(Percentile(allLat, 0.95), 6);
            d["reader_p99_ms"] = Math.Round(Percentile(allLat, 0.99), 6);
            d["per_reader_ops_per_sec"] = perReaderOps.Select(x => x / elapsed).ToArray();
            // Reader op kind: 0 = FindById (60%), 1 = Age range take 20 (30%),
            // 2 = OrderBy(Name).Skip(n).Take(20) (9%), 3 = Count() (1%) - see the reader mix comment
            var kinds = new string[] { "point_get", "range_take20", "orderby_skip_take20", "count" };
            var byKind = new Dictionary<string, object>();
            for (int k = 0; k < 4; k++)
            {
                byKind[kinds[k]] = new Dictionary<string, object>
                {
                    ["ops_total"] = perKindCount[k],
                    ["ms_total"] = Math.Round(perKindMs[k], 2),
                    ["ops_per_sec"] = perKindCount[k] / elapsed,
                    ["avg_ms"] = perKindCount[k] == 0 ? 0 : Math.Round(perKindMs[k] / perKindCount[k], 4)
                };
            }
            d["reader_by_kind"] = byKind;
            d["final_count"] = col.Count();
            return d;
        }

        // ---------------- helpers ----------------

        private static double Percentile(double[] sorted, double q)
        {
            if (sorted.Length == 0) return 0;
            double pos = q * (sorted.Length - 1);
            int lo = (int)Math.Floor(pos);
            int hi = Math.Min(lo + 1, sorted.Length - 1);
            double frac = pos - lo;
            return sorted[lo] * (1 - frac) + sorted[hi] * frac;
        }

        private static Dictionary<string, object> DbSize(string dbPath)
        {
            var d = new Dictionary<string, object>();
            d["data_file_bytes"] = File.Exists(dbPath) ? new FileInfo(dbPath).Length : 0;
            long log = 0;
            if (File.Exists(dbPath + "-log")) log = new FileInfo(dbPath + "-log").Length;
            if (File.Exists(dbPath + "-wal")) log += new FileInfo(dbPath + "-wal").Length;
            d["wal_or_log_bytes"] = log;
            d["total_bytes"] = (long)d["data_file_bytes"] + log;
            return d;
        }

        private static void TryDelete(string p) { try { if (File.Exists(p)) File.Delete(p); } catch { } }

        private static ArgMap ParseArgs(string[] args) => new ArgMap(args);

        private static void Exec(Microsoft.Data.Sqlite.SqliteConnection conn, string sql)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        private sealed class ArgMap
        {
            private readonly Dictionary<string, string> _kv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public ArgMap(string[] args)
            {
                for (int i = 0; i < args.Length; i++)
                {
                    if (args[i].StartsWith("--", StringComparison.Ordinal))
                    {
                        string key = args[i].Substring(2);
                        if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) { _kv[key] = args[i + 1]; i++; }
                        else _kv[key] = "true";
                    }
                }
            }
            public string Get(string k, string def) => _kv.TryGetValue(k, out var v) ? v : def;
            public int GetInt(string k, int def) => int.TryParse(Get(k, def.ToString(CultureInfo.InvariantCulture)), out var v) ? v : def;
            public double GetDouble(string k, double def) => double.TryParse(Get(k, def.ToString(CultureInfo.InvariantCulture)), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : def;
        }
    }
}
