using System;
using System.Collections.Generic;
using System.Linq;
using LiteDB.AOT;
using Xunit;

namespace LiteDB.AOT.CrashRecovery
{
    public enum TxCategory
    {
        Standard = 0,
        Priority = 1,
        Archive = 2
    }

    [Entity("tx_orders")]
    [Index("Category")]
    public partial class TxOrder
    {
        [Id] public int Id { get; set; }
        public string Customer { get; set; } = "";
        public decimal Total { get; set; }
        public TxCategory Category { get; set; }
        public DateTime CreatedUtc { get; set; }
        public List<string> Tags { get; set; } = new List<string>();
        public TxOrderLine MainLine { get; set; } = new TxOrderLine();
        [Ignore] public string TransientCache { get; set; } = "not-persisted";
    }

    public partial class TxOrderLine
    {
        public string Sku { get; set; } = "";
        public int Quantity { get; set; }
    }

    public class EntityTransactionTests
    {
        private static TxOrder NewOrder(int id, string customer = "customer", decimal total = 10m)
        {
            return new TxOrder
            {
                Id = id,
                Customer = customer,
                Total = total,
                Category = (TxCategory)(id % 3),
                CreatedUtc = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(id),
                Tags = new List<string> { "tag" + (id % 4), "batch" },
                MainLine = new TxOrderLine { Sku = "SKU-" + (id % 10), Quantity = id % 50 },
                TransientCache = "in-memory-only"
            };
        }

        [Fact]
        public void GeneratedEntityConverter_InsertUpdateUpsertDeleteMany_WithCommitAndRollback()
        {
            using var scope = new TestDatabaseScope("entity-tx");

            using (var db = new NanoDatabase(scope.DbPath))
            {
                var orders = db.Collection(TxOrderSchema.Instance);
                Assert.Equal(100, orders.Insert(Enumerable.Range(1, 100).Select(i => NewOrder(i)).ToList()));
                Assert.Equal(100, (int)orders.Count());

                // Verify generated converter ignores [Ignore] and maps complex members properly
                var first = orders.FindById(1);
                Assert.Equal("customer", first.Customer);
                Assert.Equal("not-persisted", first.TransientCache); // property default initializer when missing from BSON
                var doc = orders.ToDocument(first);
                Assert.False(doc.ContainsKey("TransientCache"));
                Assert.Equal("tx_orders", TxOrderSchema.Instance.Collection);

                // Rollback an explicit transaction mixing Insert, Update, Upsert, DeleteMany
                Assert.True(db.BeginTrans());
                orders.Insert(NewOrder(500, "rolled-customer", 999m));
                orders.Upsert(NewOrder(501, "rolled-upsert", 888m));

                var update1 = orders.FindById(1);
                update1.Customer = "mutated-in-rolled-tx";
                update1.Total = 12345m;
                Assert.True(orders.Update(update1));

                int deleted = orders.DeleteMany("$._id % 5 = 0");
                Assert.True(deleted > 0);
                Assert.True(db.Rollback());

                // In-session verification of rollback
                Assert.Equal(100, (int)orders.Count());
                Assert.Null(orders.FindById(500));
                Assert.Null(orders.FindById(501));
                Assert.Equal("customer", orders.FindById(1).Customer);
                Assert.Equal(1m * 10m, orders.FindById(1).Total);

                // Commit a real multi-op transaction
                Assert.True(db.BeginTrans());
                orders.Insert(NewOrder(600, "committed-new", 250.75m));
                var update600 = orders.FindById(600);
                update600.Total = 300.5m;
                Assert.True(orders.Update(update600));

                var upsertExisting = orders.FindById(2);
                upsertExisting.Category = TxCategory.Archive;
                Assert.NotNull(orders.Upsert(upsertExisting));

                orders.Upsert(NewOrder(601, "upserted-new", 77m));
                int committedDeletes = orders.DeleteMany("$._id >= 90 AND $._id <= 95");
                Assert.Equal(6, committedDeletes);
                Assert.True(db.Commit());

                Assert.Equal(100 - 6 + 2, (int)orders.Count());
                Assert.Equal(300.5m, orders.FindById(600).Total);
                Assert.Equal(TxCategory.Archive, orders.FindById(2).Category);
                Assert.Equal("upserted-new", orders.FindById(601).Customer);

                // Upsert on existing entity inside a rolled-back transaction must restore prior state
                Assert.True(db.BeginTrans());
                var toRevert = orders.FindById(600);
                toRevert.Customer = "should-revert";
                toRevert.Tags = new List<string> { "bad" };
                orders.Upsert(toRevert);
                Assert.Equal("should-revert", orders.FindById(600).Customer);
                Assert.True(db.Rollback());
                Assert.Equal("committed-new", orders.FindById(600).Customer);
                Assert.Equal(2, orders.FindById(600).Tags.Count);

                // Auto-increment/Id semantics with generated [Id] and collection index ensured
                Assert.True(orders.Count(new NanoQuery("$.Category = " + (int)TxCategory.Archive)) > 0);
            }

            // Reopen and verify committed POCO graph exactness
            using (var reopened = new NanoDatabase(scope.DbPath))
            {
                var orders = reopened.Collection(TxOrderSchema.Instance);
                Assert.Equal(96, (int)orders.Count());
                Assert.Null(orders.FindById(92));
                Assert.Null(orders.FindById(500));
                Assert.Null(orders.FindById(90)); Assert.NotNull(orders.FindById(89));
                var c600 = orders.FindById(600);
                Assert.Equal("committed-new", c600.Customer);
                Assert.Equal(300.5m, c600.Total);
                Assert.Equal("SKU-0", c600.MainLine.Sku);
                Assert.Equal(new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(600), c600.CreatedUtc.ToUniversalTime());
            }
        }

        [Fact]
        public void InsertBulk_WithFailureInsideBatch_RollsBackPartialBatchAndKeepsExistingRows()
        {
            using var scope = new TestDatabaseScope("entity-bulk");

            using (var db = new NanoDatabase(scope.DbPath))
            {
                var orders = db.Collection(TxOrderSchema.Instance);
                Assert.Equal(20, orders.Insert(Enumerable.Range(1, 20).Select(i => NewOrder(i)).ToList()));

                // Batch of 50 items with duplicate _id at position 35 -> InsertBulk catches, rolls back transaction, rethrows
                var batch = Enumerable.Range(100, 50).Select(i => NewOrder(i)).ToList();
                batch[35] = NewOrder(5, "duplicate"); // conflicts with existing id 5

                Assert.ThrowsAny<Exception>(() => orders.InsertBulk(batch, batchSize: 10));

                // All-or-nothing: none of ids 100..149 should exist, existing ids 1..20 intact
                Assert.Equal(20, (int)orders.Count());
                Assert.Null(orders.FindById(100));
                Assert.Null(orders.FindById(109)); // committed sub-batch inside rolled-back outer transaction?
            }

            using (var verify = new NanoDatabase(scope.DbPath))
            {
                var orders = verify.Collection(TxOrderSchema.Instance);
                Assert.Equal(20, (int)orders.Count());
            }
        }
    }
}
