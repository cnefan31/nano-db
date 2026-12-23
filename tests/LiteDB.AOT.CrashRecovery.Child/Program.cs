using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using LiteDB.AOT;
using LiteDB.AOT.Engine;

namespace LiteDB.AOT.CrashRecovery.Child
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            if (args.Length < 2)
            {
                Console.Error.WriteLine("Usage: <mode> <dbPath> [args...]");
                return 2;
            }

            string mode = args[0];
            string dbPath = args[1];

            try
            {
                switch (mode)
                {
                    case "crash-wal":
                        return RunCrashWal(
                            dbPath,
                            int.Parse(args[2], CultureInfo.InvariantCulture),
                            int.Parse(args[3], CultureInfo.InvariantCulture),
                            int.Parse(args[4], CultureInfo.InvariantCulture),
                            args[5]);
                    case "shared-worker":
                        return RunSharedWorker(
                            dbPath,
                            int.Parse(args[2], CultureInfo.InvariantCulture),
                            int.Parse(args[3], CultureInfo.InvariantCulture),
                            args[4]);
                    default:
                        Console.Error.WriteLine("Unknown mode: " + mode);
                        return 2;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("CHILD ERROR: " + ex);
                return 1;
            }
        }

        private static string MakePayload(int seed, int payloadBytes)
        {
            if (payloadBytes <= 0) return string.Empty;
            var chars = new char[payloadBytes];
            for (int i = 0; i < chars.Length; i++)
            {
                chars[i] = (char)('a' + ((seed + i) % 26));
            }
            return new string(chars);
        }

        private static BsonDocument MakeDoc(int id, string group, int payloadBytes)
        {
            return new BsonDocument
            {
                ["_id"] = id,
                ["group"] = group,
                ["seq"] = id,
                ["payload"] = MakePayload(id, payloadBytes)
            };
        }

        private static int RunCrashWal(string dbPath, int committedCount, int uncommittedCount, int payloadBytes, string readyFile)
        {
            var db = new NanoDatabase(dbPath);
            var col = db.GetCollection("events");
            int batchSize = 25;

            for (int start = 1; start <= committedCount; start += batchSize)
            {
                int end = Math.Min(committedCount, start + batchSize - 1);
                AssertTrue(db.BeginTrans(), "BeginTrans for committed batch");
                try
                {
                    var docs = new List<BsonDocument>();
                    for (int i = start; i <= end; i++)
                    {
                        docs.Add(MakeDoc(i, "committed", payloadBytes));
                    }
                    int inserted = col.Insert(docs);
                    AssertTrue(inserted == docs.Count, "committed batch insert count");
                    AssertTrue(db.Commit(), "Commit committed batch");
                }
                catch
                {
                    db.Rollback();
                    throw;
                }
            }

            // Baseline update committed on docs 1..10: each sets its own unique marker
            AssertTrue(db.BeginTrans(), "BeginTrans update baseline");
            try
            {
                for (int i = 1; i <= 10 && i <= committedCount; i++)
                {
                    var baseline = MakeDoc(i, "committed", payloadBytes);
                    baseline["baselineUpdate"] = true;
                    AssertTrue(col.Update(baseline), "baseline update " + i);
                }
                AssertTrue(db.Commit(), "Commit baseline update");
            }
            catch
            {
                db.Rollback();
                throw;
            }

            // Start an uncommitted transaction: inserts + updates to committed rows
            AssertTrue(db.BeginTrans(), "BeginTrans uncommitted");
            var uncommitted = new List<BsonDocument>();
            for (int i = 1; i <= uncommittedCount; i++)
            {
                uncommitted.Add(MakeDoc(1000000 + i, "uncommitted", payloadBytes));
            }
            if (uncommittedCount > 0)
            {
                col.Insert(uncommitted);
            }
            for (int i = 1; i <= Math.Min(10, committedCount); i++)
            {
                var dirty = MakeDoc(i, "uncommitted", payloadBytes);
                dirty["tainted"] = true;
                col.Update(dirty);
            }

            File.WriteAllText(readyFile, "READY");
            Console.WriteLine("READY");
            Console.Out.Flush();

            // Hold process (and open uncommitted transaction) until parent kills us with SIGKILL
            Thread.Sleep(Timeout.Infinite);
            return 0;
        }

        private static int RunSharedWorker(string dbPath, int workerId, int opsCount, string startSignalFile)
        {
            // Wait for the start signal so all workers contend simultaneously
            var spinDeadline = DateTime.UtcNow.AddSeconds(60);
            while (!File.Exists(startSignalFile))
            {
                if (DateTime.UtcNow > spinDeadline)
                {
                    Console.Error.WriteLine("Timed out waiting for start signal");
                    return 3;
                }
                Thread.Sleep(5);
            }

            ILiteEngine engine = new SharedEngine(new EngineSettings { Filename = dbPath });
            using (var db = new NanoDatabase(engine))
            {
                var col = db.GetCollection("shared");
                var counterCol = db.GetCollection("counters");
                int inserted = 0;

                for (int i = 0; i < opsCount; i++)
                {
                    int id = workerId * 100000 + i;
                    var doc = new BsonDocument
                    {
                        ["_id"] = id,
                        ["worker"] = workerId,
                        ["seq"] = i,
                        ["value"] = (long)i * 7L + workerId
                    };
                    col.Insert(doc);
                    inserted++;

                    // Periodically write a shared counter row (upsert) and read to exercise cross-process WAL visibility
                    if (i % 10 == 0)
                    {
                        counterCol.Upsert(new BsonDocument
                        {
                            ["_id"] = "w" + workerId.ToString(CultureInfo.InvariantCulture),
                            ["lastSeq"] = i
                        });
                    }
                }

                Console.WriteLine("DONE " + inserted.ToString(CultureInfo.InvariantCulture));
            }

            return 0;
        }

        private static void AssertTrue(bool condition, string message)
        {
            if (!condition)
            {
                throw new InvalidOperationException("Assertion failed in child: " + message);
            }
        }
    }
}
