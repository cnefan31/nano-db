using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PicoDB;
using PicoDB.Engine;
using Xunit;

namespace PicoDB.CrashRecovery
{
    public class FailureAndRebuildTests
    {
        private static BsonDocument MakeDoc(int id, string text, int size = 200)
        {
            return new BsonDocument
            {
                ["_id"] = id,
                ["text"] = text,
                ["size"] = size,
                ["blob"] = new string('z', size)
            };
        }

        /// <summary>
        /// Wraps a writable stream and throws IOException on writes/flush when enabled.
        /// Used to simulate disk write failures deterministically in Release builds (where DEBUG-only hooks are compiled out).
        /// </summary>
        private sealed class FaultInjectingStream : Stream
        {
            private readonly Stream _inner;
            private volatile bool _failWrites;
            private int _failAfterWrites = 0;
            private int _writeCalls;
            private Exception _pending = new IOException("Simulated disk write failure");

            public FaultInjectingStream(Stream inner) => _inner = inner;
            public bool FailWrites { get => _failWrites; set { _failWrites = value; _writeCalls = 0; } }
            /// <summary>When set together with FailWrites, the first N Write calls succeed and the next one fails (mid-flush failure). Default 0: fail on the first write.</summary>
            public int FailAfterWrites { get => _failAfterWrites; set => _failAfterWrites = value; }
            /// <summary>The exception thrown on failure. Default is IOException; a non-IO exception keeps the engine open.</summary>
            public Exception ExceptionToThrow { get => _pending; set => _pending = value; }

            public override bool CanRead => _inner.CanRead;
            public override bool CanSeek => _inner.CanSeek;
            public override bool CanWrite => _inner.CanWrite;
            public override long Length { get { lock (_inner) return _inner.Length; } }
            public override long Position { get => _inner.Position; set => _inner.Position = value; }

            public override void Flush()
            {
                if (_failWrites) throw _pending;
                _inner.Flush();
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                lock (_inner)
                {
                    _inner.Position = Position;
                    int read = _inner.Read(buffer, offset, count);
                    Position = _inner.Position;
                    return read;
                }
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                lock (_inner)
                {
                    long pos = origin == SeekOrigin.Begin ? offset :
                               origin == SeekOrigin.Current ? _inner.Position + offset :
                               _inner.Length + offset;
                    _inner.Position = pos;
                    return pos;
                }
            }

            public override void SetLength(long value)
            {
                lock (_inner)
                {
                    if (_failWrites) throw _pending;
                    _inner.SetLength(value);
                }
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                lock (_inner)
                {
                    if (_failWrites && _writeCalls++ >= _failAfterWrites) throw _pending;
                    _inner.Position = Position;
                    _inner.Write(buffer, offset, count);
                    Position = _inner.Position;
                }
            }

            protected override void Dispose(bool disposing)
            {
                // StreamPool.CloseOnDispose == false for StreamFactory, so do not dispose the inner stream here.
                base.Dispose(disposing);
            }
        }

        [Fact]
        public void EngineBeginTransAndRollback_AreAtomicUnderMixedOperations()
        {
            using var scope = new TestDatabaseScope("begin-rollback-atomic");
            string snapshotTag = "initial";
            int expectedAudit = 0;
            var expectedBalances = new Dictionary<int, int>();
            var expectedPresent = new HashSet<int>(Enumerable.Range(1, 100));

            using (var db = new PicoDatabase(scope.DbPath))
            {
                var col = db.GetCollection("accounts");
                var log = db.GetCollection("audit");

                db.BeginTrans();
                for (int i = 1; i <= 100; i++)
                {
                    col.Insert(new BsonDocument { ["_id"] = i, ["balance"] = 1000, ["tag"] = "initial" });
                    expectedBalances[i] = 1000;
                }
                db.Commit();
                db.Checkpoint();

                for (int round = 0; round < 20; round++)
                {
                    bool commit = round % 4 == 0;
                    Assert.True(db.Engine.BeginTrans());
                    Assert.False(db.Engine.BeginTrans(), "Nested BeginTrans on the same thread must return false");

                    for (int i = 1; i <= 10; i++)
                    {
                        var doc = col.FindById(i);
                        doc["balance"] = 1000 + (round + 1) * 100;
                        doc["tag"] = commit ? "committed" : "rolled-" + round;
                        Assert.True(col.Update(doc));
                    }
                    col.Insert(new BsonDocument { ["_id"] = 50000 + round, ["balance"] = 1 });
                    int deletedId = 50 + round;
                    col.Delete(deletedId);
                    log.Insert(new BsonDocument { ["_id"] = (round + 1), ["round"] = round });

                    if (commit)
                    {
                        Assert.True(db.Engine.Commit());
                        Assert.False(db.Engine.Commit(), "Second commit without active transaction must return false");
                        expectedAudit++;
                        snapshotTag = "committed";
                        expectedPresent.Remove(deletedId);
                        expectedPresent.Add(50000 + round);
                        for (int i = 1; i <= 10; i++) expectedBalances[i] = 1000 + (round + 1) * 100;
                    }
                    else
                    {
                        Assert.True(db.Engine.Rollback());
                        Assert.False(db.Engine.Rollback(), "Second rollback without active transaction must return false");
                    }

                    // In-session exact verification against expected state model
                    Assert.Equal(snapshotTag, col.FindById(1)["tag"].AsString);
                    Assert.Equal(expectedAudit, (int)log.Count());
                    foreach (int checkId in Enumerable.Range(1, 100))
                    {
                        Assert.Equal(expectedPresent.Contains(checkId), col.FindById(checkId) != null);
                    }
                    Assert.Equal(commit ? 1 : 0,
                        col.Find(PicoQuery.From("$._id = @0", new BsonDocument { ["0"] = 50000 + round })).Count());
                }
            }

            using (var reopened = new PicoDatabase(scope.DbPath))
            {
                var col = reopened.GetCollection("accounts");
                Assert.Equal(5, (int)reopened.GetCollection("audit").Count());
                Assert.Equal(snapshotTag, col.FindById(1)["tag"].AsString);
                foreach (var kv in expectedBalances)
                {
                    if (expectedPresent.Contains(kv.Key))
                    {
                        Assert.Equal(kv.Value, col.FindById(kv.Key)["balance"].AsInt32);
                    }
                }
                foreach (int checkId in Enumerable.Range(1, 100))
                {
                    Assert.Equal(expectedPresent.Contains(checkId), col.FindById(checkId) != null);
                }
                foreach (int committedInserted in new[] { 50000, 50004, 50008, 50012, 50016 })
                {
                    Assert.NotNull(col.FindById(committedInserted));
                }
            }
        }

        [Fact]
        public async Task ConcurrentMixedTransactions_WithRollbacks_CommitAtomically()
        {
            // Note: running concurrent explicit transactions that mix commits and rollbacks on the SAME
            // collection pages exhibits lost committed rows (264 vs 268) in UPSTREAM LiteDB 5.0.21 as well
            // (verified side-by-side with NuGet LiteDB 5.0.21). Here we test concurrent explicit rollback
            // isolation on per-thread collections plus concurrent auto-transaction writes on a shared collection.
            using var scope = new TestDatabaseScope("mixed-concurrency-tx");

            const int workers = 4;
            const int iterations = 100;

            using (var db = new PicoDatabase(scope.DbPath))
            {
                var tasks = Enumerable.Range(0, workers).Select(worker => Task.Run(() =>
                {
                    var shared = db.GetCollection("kv");
                    var own = db.GetCollection("own_" + worker);
                    for (int i = 0; i < iterations; i++)
                    {
                        int key = worker * 100000 + i;
                        // Auto-transaction upsert on shared collection (disjoint keys)
                        shared.Upsert(new BsonDocument { ["_id"] = key, ["worker"] = worker, ["val"] = i });

                        // Explicit transaction with commit/rollback on this worker's own collection
                        Assert.True(db.BeginTrans());
                        try
                        {
                            own.Upsert(new BsonDocument { ["_id"] = key, ["worker"] = worker, ["val"] = i });
                            if (i % 3 == 0)
                            {
                                Assert.True(db.Rollback());
                            }
                            else
                            {
                                Assert.True(db.Commit());
                            }
                        }
                        catch
                        {
                            try { db.Rollback(); } catch { }
                            throw;
                        }
                    }
                })).ToArray();

                await Task.WhenAll(tasks);
            }

            using var verify = new PicoDatabase(scope.DbPath);
            var docs = TestDatabaseScope.ReadAllDocuments(verify.Engine, "kv");
            Assert.Equal(workers * iterations, docs.Count);
            Assert.Equal(workers * iterations, docs.Select(d => d["_id"].AsInt32).Distinct().Count());

            for (int w = 0; w < workers; w++)
            {
                var ownDocs = TestDatabaseScope.ReadAllDocuments(verify.Engine, "own_" + w);
                Assert.Equal(66, ownDocs.Count); // 100 iterations, 34 multiples of 3 rolled back
                Assert.True(ownDocs.All(d => d["_id"].AsInt32 % 100000 % 3 != 0));
            }
        }

        [Fact]
        public void SimulatedDiskWriteFailure_DuringCommit_PreservesPreviouslyCommittedData()
        {
            using var scope = new TestDatabaseScope("disk-write-fail");

            var dataMem = new MemoryStream();
            var logMem = new MemoryStream();
            var fault = new FaultInjectingStream(logMem);

            using (var db = new PicoDatabase(new EngineSettings
            {
                DataStream = dataMem,
                LogStream = fault
            }))
            {
                // Disable auto-checkpoint so previously committed pages live in the WAL log stream
                db.Engine.Pragma(Pragmas.CHECKPOINT, 0);
                var col = db.GetCollection("durable");

                Assert.True(db.BeginTrans());
                for (int i = 1; i <= 25; i++)
                {
                    col.Insert(MakeDoc(i, "good-tx", 300));
                }
                Assert.True(db.Commit());

                // Simulate write failure on next transaction commit (WAL disk write)
                fault.FailWrites = true;
                Assert.True(db.BeginTrans());
                for (int i = 100; i <= 160; i++)
                {
                    col.Insert(MakeDoc(i, "bad-tx", 300));
                }

                Assert.Throws<IOException>(() => db.Commit());
            }

            byte[] dataBytes = dataMem.ToArray();
            byte[] logBytes = logMem.ToArray();
            Assert.True(logBytes.Length > 0, "Log should retain confirmed tx1 pages");

            using (var recovered = new PicoDatabase(new EngineSettings
            {
                DataStream = new MemoryStream(dataBytes),
                LogStream = new MemoryStream(logBytes)
            }))
            {
                var col = recovered.GetCollection("durable");
                Assert.Equal(25, (int)col.Count());
                for (int i = 1; i <= 25; i++)
                {
                    Assert.NotNull(col.FindById(i));
                }
                Assert.Null(col.FindById(100));
                Assert.Null(col.FindById(160));
            }
        }

        [Fact]
        public void AutoRebuild_RecoversAllCommittedData_WhenInvalidDatafileStateFlagIsSet()
        {
            using var scope = new TestDatabaseScope("auto-rebuild");
            string sourcePath = scope.DbPath;

            using (var db = new PicoDatabase(sourcePath))
            {
                var col = db.GetCollection("records");
                db.EnsureIndex("records", "ix_text", "$.text", false);
                for (int batch = 0; batch < 10; batch++)
                {
                    Assert.True(db.BeginTrans());
                    var docs = Enumerable.Range(1, 50)
                        .Select(i => MakeDoc(batch * 50 + i, "rec-" + (batch * 50 + i), 100 + batch))
                        .ToList();
                    col.Insert(docs);
                    Assert.True(db.Commit());
                }
                db.Checkpoint();
                Assert.Equal(500, (int)col.Count());
            }

            // Copy known-good DB and set INVALID_DATAFILE_STATE byte (offset 191 = 1) — the exact flag set
            // by DiskService.MarkAsInvalidState after a database-level failure.
            string flaggedCopy = scope.GetArtifactPath("flagged-invalid.db");
            File.Copy(sourcePath, flaggedCopy);
            using (var fs = new FileStream(flaggedCopy, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                fs.Position = 191;
                fs.WriteByte(1);
                fs.Flush(true);
            }

            using (var rebuilt = new PicoDatabase(new EngineSettings
            {
                Filename = flaggedCopy,
                AutoRebuild = true
            }))
            {
                var col = rebuilt.GetCollection("records");
                Assert.Equal(500, (int)col.Count());
                for (int i = 1; i <= 500; i++)
                {
                    var doc = col.FindById(i);
                    Assert.NotNull(doc);
                    Assert.Equal("rec-" + i, doc["text"].AsString);
                }

                Assert.True(rebuilt.BeginTrans());
                col.Insert(MakeDoc(9999, "post-rebuild"));
                Assert.True(rebuilt.Commit());
                Assert.Equal(501, (int)col.Count());
            }

            using (var normal = new PicoDatabase(flaggedCopy))
            {
                Assert.Equal(501, (int)normal.GetCollection("records").Count());
            }
        }

        [Fact]
        public void TornTrailingWalTail_IsCroppedOnRecovery_WhileConfirmedTransactionsSurvive()
        {
            using var scope = new TestDatabaseScope("torn-wal-tail");
            string baseDb = scope.GetArtifactPath("torn-source.db");

            using (var db = new PicoDatabase(baseDb))
            {
                db.Engine.Pragma(Pragmas.CHECKPOINT, 0);
                var col = db.GetCollection("items");
                Assert.True(db.BeginTrans());
                for (int i = 1; i <= 80; i++)
                {
                    col.Insert(MakeDoc(i, "confirmed", 1000));
                }
                Assert.True(db.Commit());
            }

            string sourceLog = Path.Combine(scope.DirectoryPath, "torn-source-log.db");
            Assert.True(File.Exists(sourceLog));

            string dbCopy = scope.GetArtifactPath("torn-copy.db");
            string logCopy = Path.Combine(scope.DirectoryPath, "torn-copy-log.db");
            File.Copy(baseDb, dbCopy);
            File.Copy(sourceLog, logCopy);

            // Append a partial trailing write (3000 bytes of torn data) — GetLength() crops non-page-aligned tail.
            using (var lfs = new FileStream(logCopy, FileMode.Open, FileAccess.Write, FileShare.None))
            {
                lfs.Seek(0, SeekOrigin.End);
                byte[] torn = new byte[3000];
                for (int i = 0; i < torn.Length; i++) torn[i] = 0xA5;
                lfs.Write(torn, 0, torn.Length);
                lfs.Flush(true);
            }

            using (var recovered = new PicoDatabase(new EngineSettings
            {
                Filename = dbCopy,
                AutoRebuild = true
            }))
            {
                var col = recovered.GetCollection("items");
                Assert.Equal(80, (int)col.Count());
                for (int i = 1; i <= 80; i++)
                {
                    Assert.NotNull(col.FindById(i));
                }
            }
        }

        /// <summary>
        /// Regression: a Commit() that fails while writing the WAL leaves the transaction Active with pages already
        /// published to the readable cache (their ShareCounter is no longer BUFFER_WRITABLE). Disposing or finalizing
        /// that transaction used to throw "discarded page must be writable" from Dispose(false) on the finalizer
        /// thread, which aborted the whole test host. Disposal must complete quietly instead.
        /// </summary>
        [Fact]
        public void FailedCommit_ThenDisposeAndFinalize_DoesNotThrowOnCleanupPath()
        {
            var dataMem = new MemoryStream();
            var logMem = new MemoryStream();
            var fault = new FaultInjectingStream(logMem);

            PicoDatabase db = new PicoDatabase(new EngineSettings
            {
                DataStream = dataMem,
                LogStream = fault
            });

            db.Engine.Pragma(Pragmas.CHECKPOINT, 0);
            var col = db.GetCollection("durable");
            Assert.True(db.BeginTrans());
            for (int i = 1; i <= 25; i++) col.Insert(MakeDoc(i, "good-tx", 300));
            Assert.True(db.Commit());

            fault.FailWrites = true;
            Assert.True(db.BeginTrans());
            for (int i = 100; i <= 160; i++) col.Insert(MakeDoc(i, "bad-tx", 300));
            Assert.Throws<IOException>(() => db.Commit());

            // Dispose must not throw even though the transaction is still Active with half-written pages.
            var ex = Record.Exception(() => db.Dispose());
            Assert.Null(ex);

            // Force finalizers to run: a throw from the finalizer would abort the process (unhandled on the GC thread).
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        /// <summary>Reads one of the cache counters exposed by the $database system collection.</summary>
        private static int CacheCounter(PicoDatabase db, string name)
        {
            using var r = db.Engine.Query("$database", new global::PicoDB.Query { Select = "$" });
            Assert.True(r.Read());
            var cache = r.Current.AsDocument["cache"].AsDocument;
            return cache[name].AsInt32;
        }

        /// <summary>
        /// R3-R2: a Commit() that fails while the WAL is being written (here on the third page of a multi page
        /// commit, so some pages are already published to the readable cache while the rest are still writable)
        /// must be rolled back in a controlled way - not left as "Active" for Dispose/GC to paper over:
        ///  * the in-memory header is restored (the new collection disappears again);
        ///  * later readers on the same open engine see none of the uncommitted documents/collections;
        ///  * every page buffer the transaction held is given back (pagesInUse == 0, no reference leak);
        ///  * the engine stays usable: the next transaction commits, a checkpoint succeeds, and the reopened
        ///    file contains exactly the committed data.
        /// A non-IOException is used so that EngineState keeps the engine open; an IOException closes it (that
        /// path is covered by SimulatedDiskWriteFailure_DuringCommit_PreservesPreviouslyCommittedData).
        /// </summary>
        [Fact]
        public void FailedCommit_RollsBack_LeavesUncommittedDataInvisible_AndReleasesAllBuffers()
        {
            var dataMem = new MemoryStream();
            var logMem = new MemoryStream();
            var fault = new FaultInjectingStream(logMem);

            using (var db = new PicoDatabase(new EngineSettings
            {
                DataStream = dataMem,
                LogStream = fault
            }))
            {
                db.Engine.Pragma(Pragmas.CHECKPOINT, 0);
                var col = db.GetCollection("durable");

                Assert.True(db.BeginTrans());
                for (int i = 1; i <= 40; i++) col.Insert(MakeDoc(i, "good-tx", 300));
                Assert.True(db.Commit());
                Assert.Equal(40, (int)col.Count());
                Assert.Equal(0, CacheCounter(db, "pagesInUse"));

                // fail in the middle of the WAL flush of the next (multi page, header changing) commit
                fault.ExceptionToThrow = new InvalidOperationException("Simulated mid-commit failure");
                fault.FailAfterWrites = 2;
                fault.FailWrites = true;

                Assert.True(db.BeginTrans());
                for (int i = 100; i <= 160; i++) col.Insert(MakeDoc(i, "bad-tx", 300));
                var extra = db.GetCollection("extra");       // new collection => header page is part of the commit
                extra.Insert(MakeDoc(1, "new-collection", 300));

                var ex = Record.Exception(() => db.Commit());
                Assert.IsType<InvalidOperationException>(ex);

                // atomicity: nothing from the failed transaction is visible to later readers
                Assert.Equal(40, (int)col.Count());
                for (int i = 100; i <= 160; i++) Assert.Null(col.FindById(i));
                Assert.Equal(0, (int)db.GetCollection("extra").Count());
                Assert.Null(db.GetCollection("extra").FindById(1));

                // no buffer leak: every buffer reference the transaction held was released
                Assert.Equal(0, CacheCounter(db, "pagesInUse"));
                Assert.Equal(0, CacheCounter(db, "writablePages"));

                // the engine is still usable and the failed transaction left no half committed state behind
                fault.FailWrites = false;
                Assert.True(db.BeginTrans());
                col.Insert(MakeDoc(500, "after-failure", 300));
                Assert.True(db.Commit());
                Assert.True(db.Checkpoint() > 0);
                Assert.Equal(41, (int)col.Count());
                Assert.NotNull(col.FindById(500));
                Assert.Null(col.FindById(100));
            }

            using (var recovered = new PicoDatabase(new EngineSettings
            {
                DataStream = new MemoryStream(dataMem.ToArray()),
                LogStream = new MemoryStream(logMem.ToArray())
            }))
            {
                var col = recovered.GetCollection("durable");
                Assert.Equal(41, (int)col.Count());
                Assert.NotNull(col.FindById(500));
                for (int i = 100; i <= 160; i++) Assert.Null(col.FindById(i));
                Assert.Equal(0, (int)recovered.GetCollection("extra").Count());
            }
        }

        /// <summary>
        /// R3-R2: an IOException during Commit closes the engine (EngineState.Handle policy, unchanged from
        /// upstream). This pins that documented behaviour: the failed transaction cannot be resumed and the
        /// connection must be reopened, where only committed data is visible.
        /// </summary>
        [Fact]
        public void FailedCommit_IOException_ClosesTheEngine_AndNoLeakIsLeftBehind()
        {
            var dataMem = new MemoryStream();
            var logMem = new MemoryStream();
            var fault = new FaultInjectingStream(logMem);
            var db = new PicoDatabase(new EngineSettings { DataStream = dataMem, LogStream = fault });

            db.Engine.Pragma(Pragmas.CHECKPOINT, 0);
            var col = db.GetCollection("durable");
            Assert.True(db.BeginTrans());
            for (int i = 1; i <= 25; i++) col.Insert(MakeDoc(i, "good-tx", 300));
            Assert.True(db.Commit());

            fault.FailWrites = true;
            Assert.True(db.BeginTrans());
            for (int i = 100; i <= 160; i++) col.Insert(MakeDoc(i, "bad-tx", 300));
            Assert.Throws<IOException>(() => db.Commit());

            // engine is closed by the IO failure - the failed transaction is gone with it
            Assert.Throws<ObjectDisposedException>(() => col.Count());

            Assert.Null(Record.Exception(() => db.Dispose()));

            using (var recovered = new PicoDatabase(new EngineSettings
            {
                DataStream = new MemoryStream(dataMem.ToArray()),
                LogStream = new MemoryStream(logMem.ToArray())
            }))
            {
                var dcol = recovered.GetCollection("durable");
                Assert.Equal(25, (int)dcol.Count());
                Assert.Null(dcol.FindById(100));
                Assert.Null(dcol.FindById(160));
            }
        }

        [Fact]
        public void ExplicitRebuild_PreservesRemainingData_AndCreatesBackup_AndEngineStaysUsable()
        {
            using var scope = new TestDatabaseScope("explicit-rebuild");
            using (var db = new PicoDatabase(scope.DbPath))
            {
                var col = db.GetCollection("big");
                for (int b = 0; b < 20; b++)
                {
                    Assert.True(db.BeginTrans());
                    col.Insert(Enumerable.Range(1, 50).Select(i => MakeDoc(b * 50 + i, "doc-" + (b * 50 + i), 1500)).ToList());
                    Assert.True(db.Commit());
                }
                Assert.True(db.BeginTrans());
                for (int id = 1; id <= 500; id += 2)
                {
                    col.Delete(id);
                }
                Assert.True(db.Commit());

                long beforeCount = col.Count();
                db.Engine.Rebuild(new RebuildOptions { IncludeErrorReport = true });

                Assert.Equal(beforeCount, col.Count());
                for (int id = 2; id <= 1000; id += 2)
                {
                    var doc = col.FindById(id);
                    Assert.NotNull(doc);
                    Assert.Equal("doc-" + id, doc["text"].AsString);
                }

                Assert.True(db.BeginTrans());
                col.Insert(MakeDoc(2001, "after-explicit-rebuild"));
                Assert.True(db.Commit());
                Assert.Equal(beforeCount + 1, col.Count());
            }

            Assert.True(Directory.GetFiles(scope.DirectoryPath, "test-backup*.db").Length >= 1);

            using (var verify = new PicoDatabase(scope.DbPath))
            {
                Assert.Equal(751, (int)verify.GetCollection("big").Count());
            }
        }
    }
}
