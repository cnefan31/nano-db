using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using PicoDB.Engine;
using Xunit;

namespace PicoDB.Differential
{
    /// <summary>
    /// R3-R2: differential run of the SAME failure scenario against upstream LiteDB 5.0.21 and PicoDB:
    /// a Commit() that throws IOException while the WAL is being written.
    ///
    /// Upstream (probed, see docs/CRASH_RECOVERY_NOTES.md): the failed transaction stays Active and the pages that
    /// were already written are published to the readable cache, so LATER READERS ON THE SAME OPEN CONNECTION SEE
    /// UNCOMMITTED DATA (count went 25 -> 86, _id 100 was found). A retried Commit() then fails with
    /// "to enqueue page, page must be writable" and Checkpoint() fails with LockRecursionException. Only the bytes
    /// on disk are consistent (reopen => 25 documents) - the in-memory state is what is broken.
    ///
    /// PicoDB treats the same failure as a controlled rollback (TransactionService.RollbackFailedCommit): the
    /// transaction goes Aborted, nothing uncommitted is visible, buffers are released, and the engine is closed by
    /// the IO error (EngineState.Handle policy, same as upstream on open) so a reopen yields the committed state.
    ///
    /// This test pins BOTH sides: if upstream ever changes, the first block fails and this note must be revisited.
    /// </summary>
    public class FailedCommitDifferentialTests
    {
        /// <summary>Wraps a stream and throws IOException on writes when FailWrites is set.</summary>
        private sealed class FaultStream : Stream
        {
            private readonly Stream _inner;
            private volatile bool _failWrites;
            public FaultStream(Stream inner) => _inner = inner;
            public bool FailWrites { get => _failWrites; set => _failWrites = value; }
            public override bool CanRead => true;
            public override bool CanSeek => true;
            public override bool CanWrite => true;
            public override long Length { get { lock (_inner) return _inner.Length; } }
            public override long Position { get => _inner.Position; set => _inner.Position = value; }
            public override void Flush() { if (_failWrites) throw new IOException("simulated disk write failure"); _inner.Flush(); }
            public override int Read(byte[] b, int o, int c) { lock (_inner) { _inner.Position = Position; var r = _inner.Read(b, o, c); Position = _inner.Position; return r; } }
            public override long Seek(long o, SeekOrigin or) { lock (_inner) { long p = or == SeekOrigin.Begin ? o : or == SeekOrigin.Current ? _inner.Position + o : _inner.Length + o; _inner.Position = p; return p; } }
            public override void SetLength(long v) { lock (_inner) { if (_failWrites) throw new IOException("simulated disk write failure"); _inner.SetLength(v); } }
            public override void Write(byte[] b, int o, int c)
            {
                lock (_inner)
                {
                    if (_failWrites) throw new IOException("simulated disk write failure");
                    _inner.Position = Position;
                    _inner.Write(b, o, c);
                    Position = _inner.Position;
                }
            }
        }

        private const int Committed = 25;
        private const int BadFirst = 100;
        private const int BadLast = 160;

        [Fact]
        public void Upstream_LiteDB_Exposes_Uncommitted_Data_To_Later_Readers_After_A_Failed_Commit()
        {
            var dataMem = new MemoryStream();
            var logMem = new MemoryStream();
            var fault = new FaultStream(logMem);

            using var db = new LiteDB.LiteDatabase(new LiteDB.Engine.LiteEngine(new LiteDB.Engine.EngineSettings
            {
                DataStream = dataMem,
                LogStream = fault
            }));
            db.Pragma("CHECKPOINT", 0);
            var col = db.GetCollection("durable");

            db.BeginTrans();
            for (int i = 1; i <= Committed; i++) col.Insert(new LiteDB.BsonDocument { ["_id"] = i, ["text"] = "good-tx" });
            db.Commit();
            Assert.Equal(Committed, (int)col.Count());

            fault.FailWrites = true;
            db.BeginTrans();
            for (int i = BadFirst; i <= BadLast; i++) col.Insert(new LiteDB.BsonDocument { ["_id"] = i, ["text"] = "bad-tx" });
            Assert.Throws<IOException>(() => db.Commit());

            // Upstream LATENT BUG (documented, not fixed by us): the failed transaction is still Active and its
            // pages are readable -> later readers on the same connection see data that was never committed.
            Assert.True(col.Count() > Committed, "upstream behaviour changed: failed commit no longer leaks pages to readers");
            Assert.NotNull(col.FindById(BadFirst));

            // and the failed transaction cannot be retried/checkpointed any more
            fault.FailWrites = false;
            var retry = Record.Exception(() => db.Commit());
            Assert.NotNull(retry);
            Assert.Contains("writable", retry.Message, StringComparison.OrdinalIgnoreCase);

            // ... yet the bytes on disk are consistent: only committed data survives a reopen
            db.Dispose();
            using var reopened = new LiteDB.LiteDatabase(new LiteDB.Engine.LiteEngine(new LiteDB.Engine.EngineSettings
            {
                DataStream = new MemoryStream(dataMem.ToArray()),
                LogStream = new MemoryStream(logMem.ToArray())
            }));
            var rcol = reopened.GetCollection("durable");
            Assert.Equal(Committed, (int)rcol.Count());
            Assert.Null(rcol.FindById(BadFirst));
        }

        [Fact]
        public void PicoDB_Hides_Uncommitted_Data_From_Later_Readers_After_A_Failed_Commit()
        {
            var dataMem = new MemoryStream();
            var logMem = new MemoryStream();
            var fault = new FaultStream(logMem);

            var db = new PicoDatabase(new EngineSettings
            {
                DataStream = dataMem,
                LogStream = fault
            });
            db.Engine.Pragma(Pragmas.CHECKPOINT, 0);
            var col = db.GetCollection("durable");

            Assert.True(db.BeginTrans());
            for (int i = 1; i <= Committed; i++) col.Insert(new PicoDB.BsonDocument { ["_id"] = i, ["text"] = "good-tx" });
            Assert.True(db.Commit());
            Assert.Equal(Committed, (int)col.Count());

            fault.FailWrites = true;
            Assert.True(db.BeginTrans());
            for (int i = BadFirst; i <= BadLast; i++) col.Insert(new PicoDB.BsonDocument { ["_id"] = i, ["text"] = "bad-tx" });
            Assert.Throws<IOException>(() => db.Commit());

            // PicoDB handling (the documented divergence): Commit() rolled the transaction back and the IO error
            // closed the engine (EngineState.Handle), so the failed transaction cannot be observed or resumed.
            Assert.Throws<ObjectDisposedException>(() => col.Count());
            Assert.Throws<ObjectDisposedException>(() => col.FindById(BadFirst));
            Assert.Null(Record.Exception(() => db.Dispose()));

            // on disk: exactly the committed data, same as upstream
            using var reopened = new PicoDatabase(new EngineSettings
            {
                DataStream = new MemoryStream(dataMem.ToArray()),
                LogStream = new MemoryStream(logMem.ToArray())
            });
            var rcol = reopened.GetCollection("durable");
            Assert.Equal(Committed, (int)rcol.Count());
            Assert.Null(rcol.FindById(BadFirst));
            for (int i = 1; i <= Committed; i++) Assert.NotNull(rcol.FindById(i));
        }
    }
}
