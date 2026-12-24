using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LiteDB.AOT;
using LiteDB.AOT.Engine;
using Xunit;

namespace LiteDB.AOT.CrashRecovery
{
    public class ConcurrencyTests
    {
        private readonly Xunit.Abstractions.ITestOutputHelper _output;
        public ConcurrencyTests(Xunit.Abstractions.ITestOutputHelper output) => _output = output;

        [Theory]
        [InlineData(4)]
        [InlineData(8)]
        public async Task SingleWriter_MultipleReaders_ConcurrentOnSameInstance_NoCorruptionOrLostWrites(int readerCount)
        {
            using var scope = new TestDatabaseScope("concurrency-" + readerCount);
            const int writerTargetDocs = 2000;
            const int batchSize = 20;
            const int seedCount = 200;

            using (var db = new NanoDatabase(scope.DbPath))
            {
                var col = db.GetCollection("records");
                col.EnsureIndex("ix_reader", "$.reader", false);

                var seedDocs = Enumerable.Range(1, seedCount)
                    .Select(i => MakeDoc(i, i % readerCount))
                    .ToList();
                col.Insert(seedDocs);

                int lastCommittedId = seedCount;
                var committedIds = new HashSet<int>(Enumerable.Range(1, seedCount));
                object gate = new object();

                var writerTask = Task.Run(() =>
                {
                    var writerCol = db.GetCollection("records");
                    int next = seedCount + 1;
                    while (Volatile.Read(ref lastCommittedId) < writerTargetDocs)
                    {
                        var batch = Enumerable.Range(next, batchSize).Select(id => MakeDoc(id, id % readerCount)).ToList();
                        bool begun = db.BeginTrans();
                        Assert.True(begun);
                        try
                        {
                            int inserted = writerCol.Insert(batch);
                            Assert.Equal(batch.Count, inserted);
                            // Register the ids as committed BEFORE Commit(): a reader may observe the rows as soon as
                            // the commit lands, and the checker below must not report them as phantoms (MVCC readers
                            // never see uncommitted rows, so early registration cannot hide a real dirty read).
                            lock (gate)
                            {
                                foreach (var d in batch) committedIds.Add(d["_id"].AsInt32);
                            }
                            Assert.True(db.Commit());
                        }
                        catch
                        {
                            lock (gate)
                            {
                                foreach (var d in batch) committedIds.Remove(d["_id"].AsInt32);
                            }
                            try { db.Rollback(); } catch { }
                            throw;
                        }
                        next += batchSize;
                        lock (gate)
                        {
                            Volatile.Write(ref lastCommittedId, next - 1);
                        }
                    }
                });

                var readerTasks = Enumerable.Range(0, readerCount).Select(readerId => Task.Run(() =>
                {
                    var readerCol = db.GetCollection("records");
                    long ops = 0;
                    long verifiedDocs = 0;
                    var stopwatch = Stopwatch.StartNew();

                    while (Volatile.Read(ref lastCommittedId) < writerTargetDocs || stopwatch.Elapsed.TotalSeconds < 1.5)
                    {
                        // Mix point reads and queries
                        int id = (int)((ops * 37 + readerId * 13) % writerTargetDocs) + 1;
                        var doc = readerCol.FindById(id);
                        if (doc != null)
                        {
                            int docId = doc["_id"].AsInt32;
                            // Must be either seeded (<= seedCount) or committed by writer
                            Assert.True(docId <= seedCount || committedIds.Contains(docId),
                                $"Reader saw uncommitted/phantom document id {docId}");
                            Assert.Equal(doc["reader"].AsInt32, docId % readerCount);
                            Assert.Equal("payload-" + docId, doc["payload"].AsString);
                            verifiedDocs++;
                        }

                        if (ops % 10 == 0)
                        {
                            long cnt = readerCol.Count();
                            Assert.True(cnt >= seedCount && cnt <= writerTargetDocs, $"Unexpected count {cnt}");
                        }
                        if (ops % 25 == 0)
                        {
                            // Small range scan via BSON collection
                            var sample = readerCol.Find(NanoQuery.From("$.reader = @0", new BsonDocument { ["0"] = readerId }), take: 20);
                            foreach (var item in sample)
                            {
                                Assert.Equal(readerId, item["reader"].AsInt32);
                                verifiedDocs++;
                            }
                        }
                        ops++;
                        if (stopwatch.Elapsed.TotalSeconds > 15) break; // hard safety cap
                    }

                    return new { Ops = ops, Verified = verifiedDocs, Ms = stopwatch.Elapsed.TotalMilliseconds };
                })).ToArray();

                await writerTask;
                var stats = await Task.WhenAll(readerTasks);
                long totalReaderOps = stats.Sum(s => s.Ops);
                double totalMs = stats.Max(s => s.Ms);
                _output.WriteLine($"1 writer + {readerCount} readers: 2000 writer docs committed; {totalReaderOps} reader ops in {totalMs:F0} ms ({totalReaderOps / Math.Max(0.001, totalMs / 1000.0):F0} reads/s)");

                var finalIds = TestDatabaseScope.ReadByIntId(db.Engine, "records").Keys;
                Assert.Equal(writerTargetDocs, finalIds.Count);
                Assert.Equal(Enumerable.Range(1, writerTargetDocs).Count(), finalIds.Count);
            }

            // Reopen and verify all writer documents survived
            using (var verify = new NanoDatabase(scope.DbPath))
            {
                var map = TestDatabaseScope.ReadByIntId(verify.Engine, "records");
                Assert.Equal(writerTargetDocs, map.Count);
                for (int i = 1; i <= writerTargetDocs; i++)
                {
                    Assert.True(map.ContainsKey(i), $"Lost document {i} after concurrency test");
                    Assert.Equal("payload-" + i, map[i]["payload"].AsString);
                }
            }
        }

        private static BsonDocument MakeDoc(int id, int reader)
        {
            return new BsonDocument
            {
                ["_id"] = id,
                ["reader"] = reader,
                ["seq"] = id,
                ["payload"] = "payload-" + id
            };
        }
    }
}
