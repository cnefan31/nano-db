using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteDB.AOT;
using LiteDB.AOT.Engine;
using Xunit;

namespace LiteDB.AOT.CrashRecovery
{
    public class WalDurabilityTests
    {
        private static BsonDocument MakeDoc(int id, string group, int version = 1, string payload = null)
        {
            return new BsonDocument
            {
                ["_id"] = id,
                ["group"] = group,
                ["version"] = version,
                ["payload"] = payload ?? new string((char)('a' + (id % 26)), 256)
            };
        }

        [Fact]
        public void CommittedAndRolledBackTransactions_SurviveNormalCloseAndReopen_ExactCountAndContent()
        {
            using var scope = new TestDatabaseScope("normal-reopen");

            var expected = new Dictionary<int, BsonDocument>();

            using (var db = new NanoDatabase(scope.DbPath))
            {
                var col = db.GetCollection("items");

                // 1. Several committed multi-document transactions
                for (int tx = 0; tx < 6; tx++)
                {
                    Assert.True(db.BeginTrans());
                    var docs = new List<BsonDocument>();
                    for (int i = 0; i < 40; i++)
                    {
                        int id = tx * 1000 + i + 1;
                        var doc = MakeDoc(id, "tx" + tx, 1, new string('x', 512 + id));
                        docs.Add(doc);
                        expected[id] = doc;
                    }
                    Assert.Equal(docs.Count, col.Insert(docs));
                    Assert.True(db.Commit());
                }

                Assert.Equal(expected.Count, (int)col.Count());

                // 2. Explicitly rolled back transactions: inserts, updates of committed rows, and deletes
                for (int tx = 0; tx < 3; tx++)
                {
                    Assert.True(db.BeginTrans());
                    var toInsert = Enumerable.Range(1, 50)
                        .Select(i => MakeDoc(900000 + tx * 100 + i, "rolled-back"))
                        .ToList();
                    col.Insert(toInsert);

                    var modified = MakeDoc(1, "rolled-back", 999);
                    col.Update(modified);
                    col.Delete(2);

                    Assert.True(db.Rollback());

                    // Verify in the same session that rollback was immediate and exact
                    Assert.Equal(1, col.FindById(1)["version"].AsInt32);
                    Assert.NotNull(col.FindById(2));
                    Assert.Null(col.FindById(900000 + tx * 100 + 1));
                    Assert.Equal(expected.Count, (int)col.Count());
                }

                // 3. A failed insert (duplicate _id) inside an explicit transaction:
                // LiteDB v5 behavior (verified identical in upstream 5.0.21): AutoTransaction catches the exception
                // and rolls back the active transaction, so subsequent Rollback() returns false and the earlier
                // inserts from this transaction are already rolled back.
                Assert.True(db.BeginTrans());
                col.Insert(new List<BsonDocument> { MakeDoc(50001, "partial"), MakeDoc(50002, "partial") });
                Assert.ThrowsAny<Exception>(() =>
                    col.Insert(new List<BsonDocument> { MakeDoc(50003, "partial"), MakeDoc(1, "duplicate-id") }));
                Assert.False(db.Rollback(), "Transaction was already rolled back by the engine on exception");
                Assert.Null(col.FindById(50001));
                Assert.Null(col.FindById(50002));
                Assert.Equal(expected.Count, (int)col.Count());

                // 4. Committed updates and committed insert afterwards
                Assert.True(db.BeginTrans());
                for (int id = 1; id <= 10; id++)
                {
                    var updated = MakeDoc(id, "tx0-updated", 2);
                    Assert.True(col.Update(updated));
                    expected[id] = updated;
                }
                Assert.True(db.Commit());

                Assert.True(db.BeginTrans());
                var committedNew = MakeDoc(777777, "last-commit");
                col.Insert(committedNew);
                expected[777777] = committedNew;
                Assert.True(db.Commit());

                Assert.True(File.Exists(scope.LogPath), "Expected WAL log file to exist after commits");
            }

            // Reopen twice to verify both WAL restore and post-checkpoint datafile state
            for (int reopen = 0; reopen < 2; reopen++)
            {
                using (var db = new NanoDatabase(scope.DbPath))
                {
                    var col = db.GetCollection("items");
                    Assert.Equal(expected.Count, (int)col.Count());
                    var actual = TestDatabaseScope.ReadByIntId(db.Engine, "items");
                    Assert.Equal(expected.Count, actual.Count);
                    foreach (var kv in expected)
                    {
                        Assert.True(actual.ContainsKey(kv.Key), $"Missing committed _id {kv.Key} on reopen {reopen}");
                        Assert.Equal(kv.Value["group"].AsString, actual[kv.Key]["group"].AsString);
                        Assert.Equal(kv.Value["version"].AsInt32, actual[kv.Key]["version"].AsInt32);
                        Assert.Equal(kv.Value["payload"].AsString, actual[kv.Key]["payload"].AsString);
                    }
                    Assert.Empty(col.Find(NanoQuery.From("$.group = @0", new BsonDocument { ["0"] = "rolled-back" })));
                }
            }
        }

        [Fact]
        public void LogFile_ExistsDuringActiveTransaction_AndCheckpointPersistsWalIntoDataFile()
        {
            using var scope = new TestDatabaseScope("wal-checkpoint");

            using (var db = new NanoDatabase(scope.DbPath))
            {
                var col = db.GetCollection("docs");
                col.Insert(MakeDoc(1, "seed"));
                db.Checkpoint();
                if (File.Exists(scope.LogPath))
                {
                    Assert.Equal(0L, new FileInfo(scope.LogPath).Length);
                }

                // Active transaction opens/creates the WAL log file. Note: LiteDB writes dirty pages to WAL
                // on Commit (or Safepoint when transaction exceeds max page budget), so file length is
                // asserted after commit while log file existence is asserted during the active transaction.
                Assert.True(db.BeginTrans());
                for (int i = 2; i <= 120; i++)
                {
                    col.Insert(MakeDoc(i, "active-tx"));
                }
                Assert.True(File.Exists(scope.LogPath), "WAL log file must exist while a write transaction is active");
                Assert.True(db.Commit());

                var logLengthBeforeCheckpoint = new FileInfo(scope.LogPath).Length;
                Assert.True(logLengthBeforeCheckpoint > 0, "Committed WAL pages must make log file non-empty");

                // Explicit checkpoint moves WAL pages into data file
                int checkpointed = db.Checkpoint();
                Assert.True(checkpointed > 0, "Checkpoint should report checkpointed pages");
                Assert.Equal(0L, new FileInfo(scope.LogPath).Length);

                Assert.Equal(120, (int)col.Count());
            }

            using (var reopened = new NanoDatabase(scope.DbPath))
            {
                Assert.Equal(120, (int)reopened.GetCollection("docs").Count());
                Assert.Equal("active-tx", reopened.GetCollection("docs").FindById(120)["group"].AsString);
            }
        }

        [Fact]
        public void Checkpoint_PersistsCommittedWalPages_AndDeletesEmptyLogOnClose()
        {
            using var scope = new TestDatabaseScope("wal-close-clean");
            string dbPath = scope.GetArtifactPath("clean-close.db");
            string logPath = Path.Combine(scope.DirectoryPath, "clean-close-log.db");

            using (var db = new NanoDatabase(dbPath))
            {
                var col = db.GetCollection("docs");
                Assert.True(db.BeginTrans());
                for (int i = 1; i <= 60; i++)
                {
                    col.Insert(MakeDoc(i, "committed"));
                }
                Assert.True(db.Commit());
                Assert.True(File.Exists(logPath));
                Assert.True(db.Checkpoint() > 0);
                if (File.Exists(logPath))
                {
                    Assert.Equal(0L, new FileInfo(logPath).Length);
                }
            }

            // After normal dispose with empty log, log file is deleted and all data remains in data file
            Assert.False(File.Exists(logPath));

            using (var reopened = new NanoDatabase(dbPath))
            {
                Assert.Equal(60, (int)reopened.GetCollection("docs").Count());
            }
        }
    }
}
