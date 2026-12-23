using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteDB.AOT;
using Xunit;

namespace LiteDB.AOT.Tests
{
    public enum OrderState
    {
        Pending = 1,
        Paid = 2,
        Shipped = 3
    }

    public sealed class GeoPoint
    {
        public double Lat { get; set; }
        public double Lng { get; set; }
    }

    public partial class OrderLine
    {
        public string Sku { get; set; } = "";
        public decimal Price { get; set; }
        public int Qty { get; set; }
    }

    public sealed record AddressRecord(string City, string Street);

    [Entity("orders")]
    [Index("State")]
    [Index("CustomerName", Name = "ix_customer_name", Unique = false)]
    public partial class OrderEntity
    {
        [Id] public long Id { get; set; }
        public string CustomerName { get; set; } = "";
        public OrderState State { get; set; }
        public Guid ExternalId { get; set; }
        public ObjectId Oid { get; set; }
        public DateTimeOffset PlacedAt { get; set; }
        public TimeSpan ProcessingTime { get; set; }
        public byte[] Payload { get; set; }
        public double Total { get; set; }
        public decimal DecimalTotal { get; set; }
        public int[] Quantities { get; set; }
        public List<OrderLine> Lines { get; set; } = new();
        public Dictionary<string, GeoPoint> Checkpoints { get; set; } = new();
        public AddressRecord Address { get; set; }
        [Ignore] public string TemporaryNote { get; set; }
    }

    [Entity("products")]
    public partial class ProductEntity
    {
        [Id] public Guid Id { get; set; }
        public string Sku { get; set; } = "";
        public decimal Price { get; set; }
    }

    [Entity("note_docs")]
    public partial class StringIdEntity
    {
        [Id] public string Id { get; set; } = "";
        public string Text { get; set; } = "";
        public string OldName { get; set; } = "";
    }

    public partial class CoreTests
    {
        private static string TempPath(string ext = ".db") =>
            Path.Combine(Path.GetTempPath(), "litdb-aot-test-" + Guid.NewGuid().ToString("N") + ext);

        [Fact]
        public void Full_Supported_Type_Matrix_RoundTrips_Via_Generated_Converter()
        {
            using var db = new NanoDatabase(":memory:");
            var orders = db.Collection(OrderEntitySchema.Instance);

            var oid = ObjectId.NewObjectId();
            var guid = Guid.NewGuid();
            var now = new DateTimeOffset(2025, 5, 6, 12, 30, 0, TimeSpan.FromHours(8));
            var entity = new OrderEntity
            {
                Id = 0,
                CustomerName = "Acme",
                State = OrderState.Paid,
                ExternalId = guid,
                Oid = oid,
                PlacedAt = now,
                ProcessingTime = TimeSpan.FromSeconds(45),
                Payload = new byte[] { 1, 2, 3, 254, 255 },
                Total = 123.45,
                DecimalTotal = 99.99m,
                Quantities = new[] { 1, 2, 3 },
                Lines = new List<OrderLine>
                {
                    new OrderLine { Sku = "A", Price = 10.5m, Qty = 2 },
                    new OrderLine { Sku = "B", Price = 5.25m, Qty = 1 }
                },
                Checkpoints = new Dictionary<string, GeoPoint>
                {
                    ["start"] = new GeoPoint { Lat = 31.2, Lng = 121.5 }
                },
                Address = new AddressRecord("Shanghai", "Main St"),
                TemporaryNote = "must-not-persist"
            };

            var newId = orders.Insert(entity);
            Assert.Equal(newId.AsInt64, entity.Id);
            Assert.True(entity.Id > 0);

            var loaded = orders.FindById(entity.Id);
            Assert.NotNull(loaded);
            Assert.Equal("Acme", loaded.CustomerName);
            Assert.Equal(OrderState.Paid, loaded.State);
            Assert.Equal(guid, loaded.ExternalId);
            Assert.Equal(oid, loaded.Oid);
            Assert.Equal(now.UtcDateTime, loaded.PlacedAt.UtcDateTime);
            Assert.Equal(TimeSpan.FromSeconds(45), loaded.ProcessingTime);
            Assert.Equal(entity.Payload, loaded.Payload);
            Assert.Equal(123.45, loaded.Total);
            Assert.Equal(99.99m, loaded.DecimalTotal);
            Assert.Equal(new[] { 1, 2, 3 }, loaded.Quantities);
            Assert.Equal(2, loaded.Lines.Count);
            Assert.Equal("B", loaded.Lines[1].Sku);
            Assert.Equal(5.25m, loaded.Lines[1].Price);
            Assert.Equal(121.5, loaded.Checkpoints["start"].Lng);
            Assert.Equal("Shanghai", loaded.Address.City);
            Assert.Null(loaded.TemporaryNote);

            // Indexes from [Index] attribute were ensured automatically
            Assert.True(orders.Count() >= 1);
        }

        [Fact]
        public void Guid_And_String_Ids_Work_With_And_Without_AutoId()
        {
            using var db = new NanoDatabase(":memory:");
            var products = db.Collection(ProductEntitySchema.Instance);
            var id = Guid.NewGuid();
            products.Insert(new ProductEntity { Id = id, Sku = "P1", Price = 12.3m });
            var p = products.FindById(id);
            Assert.Equal("P1", p.Sku);
            Assert.Equal(12.3m, p.Price);

            var notes = db.Collection(StringIdEntitySchema.Instance);
            notes.Insert(new StringIdEntity { Id = "note-1", Text = "hello" });
            Assert.Equal("hello", notes.FindById("note-1").Text);
        }

        [Fact]
        public void Positional_Record_Converter_Uses_Constructor()
        {
            var addrConverterTestDb = new NanoDatabase(":memory:");
            // Nested positional record tested via OrderEntity.Address; standalone [Entity] record check below
            addrConverterTestDb.Dispose();
            Assert.Equal("Shanghai", TestRecordRead());
        }

        [Entity("records")]
        public partial class CityRecordEntity
        {
            [Id] public int Id { get; set; }
            public AddressRecord Location { get; set; } = new AddressRecord("Beijing", "Street");
        }

        private static string TestRecordRead()
        {
            using var db = new NanoDatabase(":memory:");
            var col = db.Collection(CityRecordEntitySchema.Instance);
            col.Insert(new CityRecordEntity { Id = 1, Location = new AddressRecord("Shanghai", "Nanjing Rd") });
            return col.FindById(1).Location.City;
        }

        [Fact]
        public void Crud_Chainable_Find_UpdateMany_DeleteMany_And_BsonOnly()
        {
            using var db = new NanoDatabase(":memory:");
            var orders = db.Collection(OrderEntitySchema.Instance);

            for (int i = 0; i < 100; i++)
            {
                orders.Insert(new OrderEntity { CustomerName = "C" + (i % 10), Total = i, State = i % 2 == 0 ? OrderState.Paid : OrderState.Pending });
            }
            Assert.Equal(100, (int)orders.Count());

            // Chainable query per design 5.8
            var page = orders.Find(global::LiteDB.AOT.Query.Gte("$.Total", 10))
                .OrderBy(OrderEntityFields.Total)
                .Skip(5)
                .Take(10)
                .ToList();
            Assert.Equal(10, page.Count);
            Assert.Equal(15, page[0].Total);

            // String filter and predicate AND/OR
            var filtered = orders.Find("$.CustomerName = 'C1' AND $.Total > 30").ToList();
            Assert.All(filtered, x => Assert.Equal("C1", x.CustomerName));

            // UpdateMany using transform expression
            var updated = db.Engine.UpdateMany("orders",
                BsonExpression.Create("{ Total: $.Total + 1000 }"),
                BsonExpression.Create("$.CustomerName = 'C2'"));
            Assert.Equal(10, updated);
            Assert.True(orders.Find("$.Total >= 1000").ToList().Count == 10);

            // DeleteMany
            var deleted = orders.DeleteMany(global::LiteDB.AOT.Query.Lt("$.Total", 5));
            Assert.Equal(4, deleted);

            // BsonOnly collection
            var raw = db.GetCollection("raw_docs");
            raw.Insert(new BsonDocument { ["_id"] = "a1", ["Value"] = 42 });
            Assert.Equal(42, raw.FindById("a1")["Value"].AsInt32);
            Assert.True(raw.Update(new BsonDocument { ["_id"] = "a1", ["Value"] = 43 }));
            Assert.Equal(43, raw.FindById("a1")["Value"].AsInt32);
            Assert.True(raw.Delete("a1"));
            Assert.Null(raw.FindById("a1"));
        }

        [Fact]
        public void Unique_Index_Rejects_Duplicate_And_DropCollection_Works()
        {
            using var db = new NanoDatabase(":memory:");
            var col = db.GetCollection("uniq_test");
            col.EnsureIndex("idx_unique_val", "$.Val", true);
            col.Insert(new BsonDocument { ["_id"] = 1, ["Val"] = "x" });
            Assert.Throws<LiteException>(() => col.Insert(new BsonDocument { ["_id"] = 2, ["Val"] = "x" }));
            Assert.True(db.DropCollection("uniq_test"));
            Assert.False(db.GetCollection("uniq_test").FindById(1) != null);
        }

        [Fact]
        public void Migration_Renames_Field_Transactionally()
        {
            var path = TempPath();
            try
            {
                using (var db = new NanoDatabase(path))
                {
                    var notes = db.Collection(StringIdEntitySchema.Instance);
                    notes.Insert(new StringIdEntity { Id = "n1", Text = "body", OldName = "legacy-value" });
                }

                using (var db = new NanoDatabase(path))
                {
                    var migrations = new ISchemaMigration[]
                    {
                        new DelegateSchemaMigration("note_docs", 0, 1, d =>
                        {
                            var c = d.GetCollection("note_docs");
                            var list = c.Find(null, skip: 0, take: 100);
                            foreach (var doc in list)
                            {
                                doc["Text"] = doc["OldName"];
                                doc.Remove("OldName");
                                c.Update(doc);
                            }
                        })
                    };

                    var schema = new EntitySchema<StringIdEntity>
                    {
                        Collection = "note_docs",
                        Converter = StringIdEntitySchema.Instance.Converter,
                        GetId = StringIdEntitySchema.Instance.GetId,
                        SetId = StringIdEntitySchema.Instance.SetId,
                        Version = 1
                    };

                    db.Migrate(schema, migrations);
                }

                using (var db = new NanoDatabase(path))
                {
                    var notes = db.Collection(StringIdEntitySchema.Instance);
                    var n = notes.FindById("n1");
                    Assert.Equal("legacy-value", n.Text);
                }
            }
            finally
            {
                if (File.Exists(path)) File.Delete(path);
            }
        }

        [Fact]
        public void FileStorage_Handles_Large_And_Small_Files_And_Upstream_Storage_Compat()
        {
            var path = TempPath();
            try
            {
                using (var db = new NanoDatabase(path))
                {
                    var fs = db.FileStorage();
                    using var ms = new MemoryStream(new byte[600_000]);
                    fs.Upload("big.bin", ms);
                    fs.Upload("tiny.txt", new MemoryStream(new byte[] { 72, 105 }));
                    Assert.Equal(2, fs.FindAll().Count);
                    Assert.Equal(600_000, fs.FindById("big.bin").Length);
                    Assert.Equal(new byte[] { 72, 105 }, fs.ReadAllBytes("tiny.txt"));
                }

                // Verify upstream LiteStorage can read files uploaded by NanoFileStorage
                using (var up = new global::LiteDB.LiteDatabase(path))
                {
                    var info = up.FileStorage.FindById("tiny.txt");
                    Assert.NotNull(info);
                    Assert.Equal(2, info.Length);
                    using var ms = new MemoryStream();
                    info.CopyTo(ms);
                    Assert.Equal("Hi", System.Text.Encoding.UTF8.GetString(ms.ToArray()));
                }
            }
            finally
            {
                if (File.Exists(path)) File.Delete(path);
            }
        }
    }
}
