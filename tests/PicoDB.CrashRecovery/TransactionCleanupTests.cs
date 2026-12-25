using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using PicoDB;
using PicoDB.Engine;
using Xunit;

namespace PicoDB.CrashRecovery
{
    /// <summary>
    /// R3-R2: cleanup contract of TransactionService.
    ///  * explicit Dispose() reports state errors (AggregateException) instead of hiding them,
    ///  * the finalizer path (Dispose(false)) never throws - it only logs,
    ///  * cleanup is per-resource best effort: one broken snapshot/buffer does not stop the remaining ones.
    /// </summary>
    public class TransactionCleanupTests
    {
        private static BsonDocument Doc(int id) => new BsonDocument { ["_id"] = id, ["blob"] = new string('z', 300) };

        private static TransactionService CurrentTransaction(PicoDatabase db)
        {
            var engine = (PicoEngine)db.Engine;
            var monitorField = typeof(PicoEngine).GetField("_monitor", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(monitorField);
            var monitor = monitorField.GetValue(engine);
            var slotField = monitor.GetType().GetField("_slot", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(slotField);
            var slot = (ThreadLocal<TransactionService>)slotField.GetValue(monitor);
            return slot.Value;
        }

        /// <summary>
        /// Injects a broken resource: disposes a write snapshot behind the transaction's back, so enumerating it
        /// from the cleanup path throws (the snapshot is already disposed). The state-tolerant buffer release
        /// (ShareCounter == 0 after a failed WAL write) is NOT an error any more - that is the whole point of R2.
        /// </summary>
        private static void BreakFirstWriteSnapshot(TransactionService tx)
        {
            var snapshot = tx.Snapshots.First(s => s.Mode == LockMode.Write);
            snapshot.Dispose();
        }

        [Fact]
        public void Explicit_Dispose_Reports_Cleanup_Errors_As_AggregateException()
        {
            using var db = new PicoDatabase(":memory:");
            var col = db.GetCollection("broken");
            Assert.True(db.BeginTrans());
            for (int i = 1; i <= 30; i++) col.Insert(Doc(i));

            var tx = CurrentTransaction(db);
            Assert.NotNull(tx);
            Assert.Equal(TransactionState.Active, tx.State);
            BreakFirstWriteSnapshot(tx);

            var ex = Record.Exception(() => tx.Dispose());
            var agg = Assert.IsType<AggregateException>(ex);
            Assert.NotEmpty(agg.InnerExceptions);
            Assert.All(agg.InnerExceptions, e => Assert.NotNull(e.Message));

            // the transaction is still marked disposed - a second call is a no-op, not a second failure
            Assert.Equal(TransactionState.Disposed, tx.State);
            Assert.Null(Record.Exception(() => tx.Dispose()));
        }

        [Fact]
        public void Finalizer_Path_Never_Throws_And_Only_Logs()
        {
            using var db = new PicoDatabase(":memory:");
            var col = db.GetCollection("broken_finalizer");
            Assert.True(db.BeginTrans());
            for (int i = 1; i <= 30; i++) col.Insert(Doc(i));

            var tx = CurrentTransaction(db);
            BreakFirstWriteSnapshot(tx);

            // call the protected Dispose(false) exactly as the finalizer would
            var disposeBool = typeof(TransactionService).GetMethod("Dispose", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(disposeBool);

            var ex = Record.Exception(() => disposeBool.Invoke(tx, new object[] { false }));
            Assert.Null(ex);                                   // no TargetInvocationException / no AggregateException
            Assert.Equal(TransactionState.Disposed, tx.State);
        }

        [Fact]
        public void Cleanup_Is_Per_Resource_Best_Effort_So_Later_Snapshots_Are_Still_Released()
        {
            using var db = new PicoDatabase(":memory:");
            var first = db.GetCollection("first_col");
            var second = db.GetCollection("second_col");
            Assert.True(db.BeginTrans());
            for (int i = 1; i <= 30; i++) first.Insert(Doc(i));
            for (int i = 100; i <= 130; i++) second.Insert(Doc(i));

            var tx = CurrentTransaction(db);
            Assert.Equal(2, tx.Snapshots.Count());

            // break ONLY the first write snapshot
            tx.Snapshots.First().Dispose();

            var ex = Record.Exception(() => tx.Dispose());
            var agg = Assert.IsType<AggregateException>(ex);

            // exactly one failure was reported -> every other page / snapshot was still cleaned up
            Assert.Single(agg.InnerExceptions);

            // and the surviving snapshot was disposed too (a disposed snapshot throws when asked for writable pages)
            foreach (var s in tx.Snapshots)
            {
                Assert.ThrowsAny<Exception>(() => s.GetWritablePages(true, true).ToList());
            }
        }
    }
}
