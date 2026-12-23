using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Text.Json;
using LiteDB.AOT;

namespace LiteDB.AOT.Benchmarks
{
    public sealed class BenchAddress
    {
        public string City { get; set; } = "";
        public string Zip { get; set; } = "";
    }

    [Entity("bench_users")]
    public partial class BenchUser
    {
        [Id] public int Id { get; set; }
        public string Name { get; set; } = "";
        public int Age { get; set; }
        public DateTime CreatedAt { get; set; }
        public List<string> Tags { get; set; } = new List<string>();
        public BenchAddress Address { get; set; } = new BenchAddress();
    }

    /// <summary>Handwritten mapping matching the generated converter field-for-field (no reflection).</summary>
    public sealed class ManualBenchUserConverter : IBsonConverter<BenchUser>
    {
        public void Write(BenchUser v, BsonDocument d)
        {
            d["_id"] = v.Id;
            d["Name"] = v.Name;
            d["Age"] = v.Age;
            d["CreatedAt"] = v.CreatedAt;
            var tags = new BsonArray();
            foreach (var t in v.Tags) tags.Add(t);
            d["Tags"] = tags;
            var addr = new BsonDocument();
            addr["City"] = v.Address.City;
            addr["Zip"] = v.Address.Zip;
            d["Address"] = addr;
        }

        public BenchUser Read(BsonDocument d)
        {
            var bTags = d["Tags"];
            var list = new List<string>();
            if (bTags != null && bTags.IsArray)
            {
                foreach (var item in bTags.AsArray) list.Add(item.AsString);
            }
            var bAddr = d["Address"];
            var addr = new BenchAddress();
            if (bAddr != null && bAddr.IsDocument)
            {
                addr.City = bAddr["City"].AsString ?? "";
                addr.Zip = bAddr["Zip"].AsString ?? "";
            }
            return new BenchUser
            {
                Id = d["_id"].IsNumber ? d["_id"].AsInt32 : 0,
                Name = d["Name"].IsString ? d["Name"].AsString : "",
                Age = d["Age"].IsNumber ? d["Age"].AsInt32 : 0,
                CreatedAt = d["CreatedAt"].IsDateTime ? d["CreatedAt"].AsDateTime : default(DateTime),
                Tags = list,
                Address = addr
            };
        }
    }

    public static class Program
    {
        private const string ExprText = "$.Age > 18 AND UPPER($.Name) LIKE 'A%'";
        private const int DocCount = 10000;
        private const int Rounds = 3;

        public static int Main(string[] args)
        {
            string outPath = null;
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (args[i] == "--out") outPath = args[i + 1];
            }

            Console.WriteLine("[Micro] IsDynamicCodeSupported=" + RuntimeFeature.IsDynamicCodeSupported +
                              " IsDynamicCodeCompiled=" + RuntimeFeature.IsDynamicCodeCompiled);

            var rng = new Random(42);
            var cities = new[] { "Shanghai", "Beijing", "Auckland", "Sydney", "Toronto", "Boston", "Amsterdam", "Austin" };
            var namesPrefix = new[] { "Alice", "Amy", "Anna", "Ben", "Bob", "Carol", "Cathy", "Aaron" };
            var docs = new BenchUser[DocCount];
            var baseTime = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            for (int i = 0; i < DocCount; i++)
            {
                docs[i] = new BenchUser
                {
                    Id = i + 1,
                    Name = namesPrefix[rng.Next(namesPrefix.Length)] + i.ToString(CultureInfo.InvariantCulture) + "X",
                    Age = rng.Next(18, 81),
                    CreatedAt = baseTime.AddMinutes(rng.Next(0, 500000)),
                    Tags = new List<string> { "tag" + (i % 7), "grp" + (i % 13) },
                    Address = new BenchAddress { City = cities[rng.Next(cities.Length)], Zip = (100000 + rng.Next(89999)).ToString(CultureInfo.InvariantCulture) }
                };
            }

            // Pre-converted BSON docs for Read / expression benchmarks (so Write allocs don't affect Read numbers)
            var gen = BenchUserSchema.Instance.Converter;
            var manual = new ManualBenchUserConverter();
            var genBson = new BsonDocument[DocCount];
            var manualBson = new BsonDocument[DocCount];
            for (int i = 0; i < DocCount; i++)
            {
                genBson[i] = new BsonDocument();
                gen.Write(docs[i], genBson[i]);
                manualBson[i] = new BsonDocument();
                manual.Write(docs[i], manualBson[i]);
                VerifyEqual(docs[i], gen.Read(genBson[i]));
                VerifyEqual(docs[i], manual.Read(manualBson[i]));
            }

            var results = new Dictionary<string, object>();
            results["config"] = new Dictionary<string, object>
            {
                ["tool"] = "custom Stopwatch + GC.GetAllocatedBytesForCurrentThread harness (no BenchmarkDotNet)",
                ["harness_file"] = "benchmarks/LiteDB.AOT.Benchmarks/Program.cs",
                ["framework"] = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
                ["is_dynamic_code_supported"] = RuntimeFeature.IsDynamicCodeSupported,
                ["is_dynamic_code_compiled"] = RuntimeFeature.IsDynamicCodeCompiled,
                ["runtime_mode"] = (!RuntimeFeature.IsDynamicCodeCompiled) ? "nativeaot" : "jit",
                ["gc_server"] = GCSettings.IsServerGC,
                ["invariant_globalization"] = true,
                ["doc_count"] = DocCount,
                ["rounds"] = Rounds,
                ["seed"] = 42,
                ["entity"] = "BenchUser { Id(int), Name(string), Age(int), CreatedAt(DateTime), Tags(List<string>, 2 items), Address(City, Zip) }",
                ["command_line"] = Environment.CommandLine
            };

            // Micro mapping: Write (to fresh BsonDocument) and Read back; also combined roundtrip
            var mapResults = new Dictionary<string, object>
            {
                ["generated_write"] = MeasureMapWrite(gen, docs),
                ["manual_write"] = MeasureMapWrite(manual, docs),
                ["generated_read"] = MeasureMapRead(gen, genBson),
                ["manual_read"] = MeasureMapRead(manual, manualBson),
                ["generated_write_then_read"] = MeasureRoundtrip(gen, docs),
                ["manual_write_then_read"] = MeasureRoundtrip(manual, docs)
            };
            results["mapping"] = mapResults;

            // Expression steady state (pre-parsed outside timed loop)
            var expr = BsonExpression.Create(ExprText);
            results["expression"] = new Dictionary<string, object>
            {
                ["expression"] = ExprText,
                ["steady_state_preparsed"] = MeasureExprSteady(expr, docs),
                ["cold_parse_plus_eval_per_doc"] = MeasureExprColdPerDoc(docs),
                ["cold_parse_once_plus_eval_batch"] = MeasureExprColdBatch(docs),
                ["function_dispatch_upper_only"] = MeasureSimpleFunc(docs)
            };

            string json = BenchShared.MiniJson.Serialize(results);
            if (!string.IsNullOrEmpty(outPath))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath)));
                File.WriteAllText(outPath, json);
            }
            Console.WriteLine(json);
            return 0;
        }

        private static void VerifyEqual(BenchUser expected, BenchUser actual)
        {
            if (expected.Id != actual.Id || expected.Name != actual.Name || expected.Age != actual.Age ||
                expected.CreatedAt != actual.CreatedAt || expected.Tags.Count != actual.Tags.Count ||
                expected.Tags[0] != actual.Tags[0] || expected.Address.City != actual.Address.City ||
                expected.Address.Zip != actual.Address.Zip)
            {
                throw new InvalidOperationException("Roundtrip mismatch for Id=" + expected.Id);
            }
        }

        private static Dictionary<string, object> BuildSummary(double[] roundOpsSec, double[] perOpMs, long[] roundAllocBytes, long checksum)
        {
            Array.Sort(roundOpsSec);
            Array.Sort(roundAllocBytes);
            var sorted = (double[])perOpMs.Clone();
            Array.Sort(sorted);
            double totalMeanMs = 0;
            for (int i = 0; i < perOpMs.Length; i++) totalMeanMs += perOpMs[i];
            totalMeanMs /= perOpMs.Length;

            return new Dictionary<string, object>
            {
                ["rounds_ops_per_sec"] = roundOpsSec,
                ["median_ops_per_sec"] = roundOpsSec[Rounds / 2],
                ["p50_ms"] = Percentile(sorted, 0.50),
                ["p95_ms"] = Percentile(sorted, 0.95),
                ["p99_ms"] = Percentile(sorted, 0.99),
                ["mean_ms"] = totalMeanMs,
                ["alloc_bytes_per_op"] = (double)roundAllocBytes[Rounds / 2] / DocCount,
                ["alloc_bytes_per_op_rounds"] = DivAll(roundAllocBytes, DocCount),
                ["latency_samples"] = perOpMs.Length,
                ["checksum"] = checksum
            };
        }

        private static double Percentile(double[] sorted, double q)
        {
            if (sorted.Length == 0) return 0;
            double pos = q * (sorted.Length - 1);
            int lo = (int)Math.Floor(pos);
            int hi = Math.Min(lo + 1, sorted.Length - 1);
            double frac = pos - lo;
            return Math.Round(sorted[lo] * (1 - frac) + sorted[hi] * frac, 6);
        }

        private static double[] DivAll(long[] vals, double div)
        {
            var res = new double[vals.Length];
            for (int i = 0; i < vals.Length; i++) res[i] = vals[i] / div;
            return res;
        }

        private static Dictionary<string, object> MeasureMapWrite(IBsonConverter<BenchUser> conv, BenchUser[] src)
        {
            for (int w = 0; w < 2000; w++) { var d = new BsonDocument(); conv.Write(src[w], d); }
            var rOps = new double[Rounds];
            var rAlloc = new long[Rounds];
            var lat = new List<double>(Rounds * DocCount);
            long sink = 0;
            for (int r = 0; r < Rounds; r++)
            {
                GC.Collect(2, GCCollectionMode.Forced, true, true);
                long a0 = GC.GetAllocatedBytesForCurrentThread();
                long t0 = Stopwatch.GetTimestamp();
                for (int i = 0; i < DocCount; i++)
                {
                    long opT0 = Stopwatch.GetTimestamp();
                    var doc = new BsonDocument();
                    conv.Write(src[i], doc);
                    long opT1 = Stopwatch.GetTimestamp();
                    lat.Add((opT1 - opT0) * 1000.0 / Stopwatch.Frequency);
                    sink += doc.Count;
                }
                long t1 = Stopwatch.GetTimestamp();
                rAlloc[r] = GC.GetAllocatedBytesForCurrentThread() - a0;
                rOps[r] = DocCount / ((t1 - t0) / (double)Stopwatch.Frequency);
            }
            GC.KeepAlive(sink);
            return BuildSummary(rOps, lat.ToArray(), rAlloc, sink);
        }

        private static Dictionary<string, object> MeasureMapRead(IBsonConverter<BenchUser> conv, BsonDocument[] src)
        {
            for (int w = 0; w < 2000; w++) { var u = conv.Read(src[w]); }
            var rOps = new double[Rounds];
            var rAlloc = new long[Rounds];
            var lat = new List<double>(Rounds * DocCount);
            long sink = 0;
            for (int r = 0; r < Rounds; r++)
            {
                GC.Collect(2, GCCollectionMode.Forced, true, true);
                long a0 = GC.GetAllocatedBytesForCurrentThread();
                long t0 = Stopwatch.GetTimestamp();
                for (int i = 0; i < DocCount; i++)
                {
                    long opT0 = Stopwatch.GetTimestamp();
                    var u = conv.Read(src[i]);
                    long opT1 = Stopwatch.GetTimestamp();
                    lat.Add((opT1 - opT0) * 1000.0 / Stopwatch.Frequency);
                    sink += u.Id + u.Tags.Count;
                }
                long t1 = Stopwatch.GetTimestamp();
                rAlloc[r] = GC.GetAllocatedBytesForCurrentThread() - a0;
                rOps[r] = DocCount / ((t1 - t0) / (double)Stopwatch.Frequency);
            }
            GC.KeepAlive(sink);
            return BuildSummary(rOps, lat.ToArray(), rAlloc, sink);
        }

        private static Dictionary<string, object> MeasureRoundtrip(IBsonConverter<BenchUser> conv, BenchUser[] src)
        {
            for (int w = 0; w < 2000; w++) { var d = new BsonDocument(); conv.Write(src[w], d); conv.Read(d); }
            var rOps = new double[Rounds];
            var rAlloc = new long[Rounds];
            var lat = new List<double>(Rounds * DocCount);
            long sink = 0;
            for (int r = 0; r < Rounds; r++)
            {
                GC.Collect(2, GCCollectionMode.Forced, true, true);
                long a0 = GC.GetAllocatedBytesForCurrentThread();
                long t0 = Stopwatch.GetTimestamp();
                for (int i = 0; i < DocCount; i++)
                {
                    long opT0 = Stopwatch.GetTimestamp();
                    var d = new BsonDocument();
                    conv.Write(src[i], d);
                    var u = conv.Read(d);
                    long opT1 = Stopwatch.GetTimestamp();
                    lat.Add((opT1 - opT0) * 1000.0 / Stopwatch.Frequency);
                    sink += u.Id;
                }
                long t1 = Stopwatch.GetTimestamp();
                rAlloc[r] = GC.GetAllocatedBytesForCurrentThread() - a0;
                rOps[r] = DocCount / ((t1 - t0) / (double)Stopwatch.Frequency);
            }
            GC.KeepAlive(sink);
            return BuildSummary(rOps, lat.ToArray(), rAlloc, sink);
        }

        private static Dictionary<string, object> MeasureExprSteady(BsonExpression expr, BenchUser[] users)
        {
            var docs = new BsonDocument[users.Length];
            var conv = BenchUserSchema.Instance.Converter;
            for (int i = 0; i < users.Length; i++) { docs[i] = new BsonDocument(); conv.Write(users[i], docs[i]); }
            long warm = 0;
            for (int i = 0; i < DocCount; i++) if (expr.ExecuteScalar(docs[i]).AsBoolean) warm++;

            var rOps = new double[Rounds];
            var rAlloc = new long[Rounds];
            var lat = new List<double>(Rounds * DocCount);
            long matches = 0;
            for (int r = 0; r < Rounds; r++)
            {
                GC.Collect(2, GCCollectionMode.Forced, true, true);
                long a0 = GC.GetAllocatedBytesForCurrentThread();
                long t0 = Stopwatch.GetTimestamp();
                long m = 0;
                for (int i = 0; i < DocCount; i++)
                {
                    long opT0 = Stopwatch.GetTimestamp();
                    bool ok = expr.ExecuteScalar(docs[i]).AsBoolean;
                    long opT1 = Stopwatch.GetTimestamp();
                    lat.Add((opT1 - opT0) * 1000.0 / Stopwatch.Frequency);
                    if (ok) m++;
                }
                long t1 = Stopwatch.GetTimestamp();
                matches = m;
                rAlloc[r] = GC.GetAllocatedBytesForCurrentThread() - a0;
                rOps[r] = DocCount / ((t1 - t0) / (double)Stopwatch.Frequency);
            }
            var summary = BuildSummary(rOps, lat.ToArray(), rAlloc, matches);
            summary["matched_docs_of_10000"] = matches;
            return summary;
        }

        private static Dictionary<string, object> MeasureExprColdPerDoc(BenchUser[] users)
        {
            var docs = new BsonDocument[users.Length];
            var conv = BenchUserSchema.Instance.Converter;
            for (int i = 0; i < users.Length; i++) { docs[i] = new BsonDocument(); conv.Write(users[i], docs[i]); }

            var rOps = new double[Rounds];
            var rAlloc = new long[Rounds];
            var lat = new List<double>(Rounds * DocCount);
            long matches = 0;
            for (int r = 0; r < Rounds; r++)
            {
                GC.Collect(2, GCCollectionMode.Forced, true, true);
                long a0 = GC.GetAllocatedBytesForCurrentThread();
                long t0 = Stopwatch.GetTimestamp();
                long m = 0;
                for (int i = 0; i < DocCount; i++)
                {
                    long opT0 = Stopwatch.GetTimestamp();
                    var e = BsonExpression.Create(ExprText);
                    bool ok = e.ExecuteScalar(docs[i]).AsBoolean;
                    long opT1 = Stopwatch.GetTimestamp();
                    lat.Add((opT1 - opT0) * 1000.0 / Stopwatch.Frequency);
                    if (ok) m++;
                }
                long t1 = Stopwatch.GetTimestamp();
                matches = m;
                rAlloc[r] = GC.GetAllocatedBytesForCurrentThread() - a0;
                rOps[r] = DocCount / ((t1 - t0) / (double)Stopwatch.Frequency);
            }
            var summary = BuildSummary(rOps, lat.ToArray(), rAlloc, matches);
            summary["matched_docs_of_10000"] = matches;
            summary["note"] = "BsonExpression.Create(ExprText) called fresh inside timed loop on every document (parse cost included per doc).";
            return summary;
        }

        private static Dictionary<string, object> MeasureExprColdBatch(BenchUser[] users)
        {
            var docs = new BsonDocument[users.Length];
            var conv = BenchUserSchema.Instance.Converter;
            for (int i = 0; i < users.Length; i++) { docs[i] = new BsonDocument(); conv.Write(users[i], docs[i]); }

            var rOps = new double[Rounds];
            var rAlloc = new long[Rounds];
            var parseMs = new double[Rounds];
            for (int r = 0; r < Rounds; r++)
            {
                GC.Collect(2, GCCollectionMode.Forced, true, true);
                long a0 = GC.GetAllocatedBytesForCurrentThread();
                long t0 = Stopwatch.GetTimestamp();
                var e = BsonExpression.Create(ExprText);
                long tParse = Stopwatch.GetTimestamp();
                long m = 0;
                for (int i = 0; i < DocCount; i++) if (e.ExecuteScalar(docs[i]).AsBoolean) m++;
                long t1 = Stopwatch.GetTimestamp();
                rAlloc[r] = GC.GetAllocatedBytesForCurrentThread() - a0;
                rOps[r] = DocCount / ((t1 - t0) / (double)Stopwatch.Frequency);
                parseMs[r] = (tParse - t0) * 1000.0 / Stopwatch.Frequency;
            }
            return new Dictionary<string, object>
            {
                ["median_batch_ops_per_sec_including_single_parse"] = rOps[1],
                ["rounds_batch_ops_per_sec"] = rOps,
                ["parse_ms_per_round"] = parseMs,
                ["median_parse_ms"] = Median3(parseMs),
                ["alloc_bytes_per_doc_amortized"] = rAlloc[1] / (double)DocCount,
                ["note"] = "Parse expression once per cold query, then evaluate over all 10,000 docs (realistic cold-query batch execution)."
            };
        }

        private static double Median3(double[] a)
        {
            var b = (double[])a.Clone();
            Array.Sort(b);
            return b[1];
        }

        private static Dictionary<string, object> MeasureSimpleFunc(BenchUser[] users)
        {
            var docs = new BsonDocument[users.Length];
            var conv = BenchUserSchema.Instance.Converter;
            for (int i = 0; i < users.Length; i++) { docs[i] = new BsonDocument(); conv.Write(users[i], docs[i]); }
            var expr = BsonExpression.Create("UPPER($.Name)");
            var rOps = new double[Rounds];
            var rAlloc = new long[Rounds];
            var lat = new List<double>(Rounds * DocCount);
            long chars = 0;
            for (int r = 0; r < Rounds; r++)
            {
                GC.Collect(2, GCCollectionMode.Forced, true, true);
                long a0 = GC.GetAllocatedBytesForCurrentThread();
                long t0 = Stopwatch.GetTimestamp();
                long c = 0;
                for (int i = 0; i < DocCount; i++)
                {
                    long opT0 = Stopwatch.GetTimestamp();
                    string s = expr.ExecuteScalar(docs[i]).AsString;
                    long opT1 = Stopwatch.GetTimestamp();
                    lat.Add((opT1 - opT0) * 1000.0 / Stopwatch.Frequency);
                    c += s.Length;
                }
                long t1 = Stopwatch.GetTimestamp();
                chars = c;
                rAlloc[r] = GC.GetAllocatedBytesForCurrentThread() - a0;
                rOps[r] = DocCount / ((t1 - t0) / (double)Stopwatch.Frequency);
            }
            return BuildSummary(rOps, lat.ToArray(), rAlloc, chars);
        }
    }
}
