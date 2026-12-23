using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteDB.AOT;
using Xunit;

namespace LiteDB.AOT.Tests
{
    [Entity("metric_items")]
    [Index("Price")]
    [Index("Score")]
    public partial class MetricItem
    {
        [Id] public int Id { get; set; }
        public string Name { get; set; } = "";
        public decimal Price { get; set; }
        public double Score { get; set; }
        public DateTime When { get; set; }
        public Guid Ref { get; set; }
        public ObjectId Oid { get; set; }
    }

    /// <summary>
    /// Regression tests for the five facade defects found in the v0.1.0 quality review
    /// (FileStorage chunk delete key, decimal literal syntax, NanoFind Count/Any paging,
    /// NanoQuery.And/Or parameter loss, double literal precision truncation).
    /// </summary>
    public class FacadeRegressionTests
    {
        private static NanoDatabase CreateMetricDb(out NanoCollection<MetricItem> col, out List<MetricItem> items)
        {
            var db = new NanoDatabase(":memory:");
            col = db.Collection(MetricItemSchema.Instance);
            items = new List<MetricItem>();
            for (int i = 1; i <= 10; i++)
            {
                var m = new MetricItem
                {
                    Name = "n" + i,
                    Price = 1.5m * i,                         // 1.5, 3.0, ... 15.0
                    Score = i == 1 ? 3.14159265358979 : (double)(i - 1) + 3.14159265358979, // full double precision; i=1 exact literal
                    When = new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc).AddDays(i),
                    Ref = new Guid("11111111-2222-3333-4444-5555555555" + i.ToString("D2")),
                    Oid = ObjectId.NewObjectId()
                };
                items.Add(m);
                col.Insert(m);
            }
            return db;
        }

        [Fact]
        public void FileStorage_Delete_RemovesAllChunks_And_SameId_CanBe_Uploaded_Again()
        {
            using var db = new NanoDatabase(":memory:");
            var fs = db.FileStorage();
            db.GetCollection("_chunks").EnsureIndex("ix_chunk_f", "$._id.f");

            var payload1 = new byte[300_000]; // 2 chunks (> 255 KB)
            new Random(1).NextBytes(payload1);
            fs.Upload("a.bin", new MemoryStream(payload1));
            Assert.Equal(2, (int)db.GetCollection("_chunks").Count());

            Assert.True(fs.Delete("a.bin"));
            Assert.Equal(0, (int)db.GetCollection("_chunks").Count());
            Assert.Null(fs.FindById("a.bin"));

            // Same file id must be reusable (overwrite upload path calls Delete first)
            var payload2 = new byte[] { 1, 2, 3, 4 };
            fs.Upload("a.bin", new MemoryStream(payload2));
            Assert.Equal(1, (int)db.GetCollection("_chunks").Count());
            Assert.Equal(payload2, fs.ReadAllBytes("a.bin"));

            // Overwriting an existing file (Upload -> Delete -> Insert) must succeed too
            var payload3 = new byte[300_000];
            new Random(2).NextBytes(payload3);
            fs.Upload("a.bin", new MemoryStream(payload3));
            Assert.Equal(2, (int)db.GetCollection("_chunks").Count());
            Assert.Equal(payload3, fs.ReadAllBytes("a.bin"));

            // Deleting another id must not touch chunks of remaining files
            fs.Upload("b.bin", new MemoryStream(new byte[10]));
            Assert.True(fs.Delete("a.bin"));
            Assert.Single(fs.FindAll());
            Assert.Equal(1, (int)db.GetCollection("_chunks").Count());
        }

        [Fact]
        public void Query_PredicateBuilders_Work_For_Decimal_With_Full_Precision_And_Index()
        {
            using var db = CreateMetricDb(out var col, out var items);

            Assert.Equal(1, col.Find(Query.Eq(MetricItemFields.Price, 3.0m)).Count());
            Assert.Equal(8, col.Find(Query.Gt(MetricItemFields.Price, 3.0m)).Count());
            Assert.Equal(9, col.Find(Query.Gte(MetricItemFields.Price, 3.0m)).Count());
            Assert.Equal(1, col.Find(Query.Lt(MetricItemFields.Price, 3.0m)).Count());
            Assert.Equal(2, col.Find(Query.Lte(MetricItemFields.Price, 3.0m)).Count());
            Assert.Equal(9, col.Find(Query.NotEq(MetricItemFields.Price, 3.0m)).Count());
            Assert.Equal(3, col.Find(Query.BetweenValues(MetricItemFields.Price, 3.0m, 6.0m)).Count());
            Assert.Equal(2, col.Find(Query.InValues(MetricItemFields.Price, new object[] { 1.5m, 15.0m })).Count());
            Assert.Equal(2, col.Find(Query.InValues(MetricItemFields.Price, new object[] { 4.5m, 6.0m })).Count());
            Assert.Equal(0, col.Find(Query.Eq(MetricItemFields.Price, -0.0m).And(Query.Eq(MetricItemFields.Name, "none"))).Count());

            // Negative and fractional values
            var neg = new MetricItem { Name = "neg", Price = -2.25m, Score = -1.5, When = DateTime.UtcNow, Ref = Guid.NewGuid(), Oid = ObjectId.NewObjectId() };
            col.Insert(neg);
            Assert.Equal(1, col.Find(Query.Eq(MetricItemFields.Price, -2.25m)).Count());
            Assert.Equal(1, col.Find(Query.Lt(MetricItemFields.Price, 0m)).Count());

            // Index on Price is still selectable (immutable literal -> Left.Source == "$.Price")
            var eq = Query.Eq(MetricItemFields.Price, 3.0m);
            Assert.Equal("$.Price", eq.ToExpressionSource().Split('=')[0]);
            Assert.Equal(1, col.Find(eq).Count());
        }

        [Fact]
        public void Query_PredicateBuilders_Work_For_Double_Full_Precision_And_Special_Values()
        {
            using var db = CreateMetricDb(out var col, out var items);

            // 3.14159265358979 was previously truncated to 8 decimals by the 0.0######## format.
            // NOTE: Query.In resolves to the pre-existing upstream LiteDB helper Query.In(string, params BsonValue[])
            // (returns BsonExpression, formats values via BsonValue.ToString() -> JsonSerializer 8-decimal format),
            // not the NanoQuery predicate builder. Hence In() has no NanoQuery overload that avoids that.
            Assert.Equal(1, col.Find(Query.Eq(MetricItemFields.Score, 3.14159265358979)).Count());
            Assert.Equal(1, col.Find(Query.Eq(MetricItemFields.Score, (double)(2 - 1) + 3.14159265358979)).Count());
            Assert.Equal(9, col.Find(Query.Gt(MetricItemFields.Score, 3.14159265358979)).Count());
            Assert.Equal(1, col.Find(Query.InValues(MetricItemFields.Score, new object[] { 3.14159265358979, 100.5 })).Count());
            Assert.Equal(2, col.Find(Query.BetweenValues(MetricItemFields.Score, 3.14159265358979, (double)(2 - 1) + 3.14159265358979)).Count());
            Assert.True(Query.NotEq(MetricItemFields.Score, 3.14159265358979).ToExpressionSource().Length < 100);

            // Non-finite doubles must not produce un-parseable literals
            var weird = new MetricItem { Name = "nan", Price = 0m, Score = double.NaN, When = DateTime.UtcNow, Ref = Guid.NewGuid(), Oid = ObjectId.NewObjectId() };
            col.Insert(weird);
            var notNan = col.Find(Query.NotEq(MetricItemFields.Score, double.NaN)).ToList();
            Assert.DoesNotContain(notNan, x => double.IsNaN(x.Score));
            Assert.True(double.IsNaN(weird.Score));
            Assert.Equal(11, col.Count());
        }

        [Fact]
        public void Query_PredicateBuilders_Work_For_DateTime_Guid_ObjectId_And_String()
        {
            using var db = CreateMetricDb(out var col, out var items);
            var first = items[0];

            Assert.Equal(1, col.Find(Query.Eq(MetricItemFields.When, first.When)).Count());
            Assert.Equal(1, col.Find(Query.Eq(MetricItemFields.Ref, first.Ref)).Count());
            Assert.Equal(1, col.Find(Query.Eq(MetricItemFields.Oid, first.Oid)).Count());
            Assert.Equal(1, col.Find(Query.Eq(MetricItemFields.Name, "n1")).Count());
            Assert.Equal(2, col.Find(Query.StartsWithLike(MetricItemFields.Name, "n1")).Count());
            Assert.Equal(1, col.Find(Query.ContainsLike(MetricItemFields.Name, "0")).Count());
            Assert.Equal(0, col.Find(Query.IsNull(MetricItemFields.Name)).Count());
        }

        [Fact]
        public void NanoFind_Count_And_Any_Respect_Take_And_Skip()
        {
            using var db = CreateMetricDb(out var col, out _);

            Assert.Equal(10, col.Count());
            Assert.Equal(3, col.Find().Take(3).Count());
            Assert.Equal(3, col.Find().Take(3).ToList().Count);
            Assert.Equal(2, col.Find().Skip(8).Count());
            Assert.Equal(2, col.Find().Skip(8).ToList().Count);
            Assert.Equal(3, col.Find().Skip(2).Take(3).Count());
            Assert.Equal(3, col.Find().Skip(2).Take(3).ToList().Count);
            Assert.False(col.Find().Take(0).Any());
            Assert.False(col.Find().Skip(10).Any());
            Assert.True(col.Find().Skip(9).Any());
            Assert.True(col.Find().Take(1).Any());

            // Filtered chain
            var filtered = col.Find(Query.Gt(MetricItemFields.Price, 3.0m)); // 8 rows
            Assert.Equal(8, filtered.Count());
            Assert.Equal(3, filtered.Take(3).Count());
            Assert.Equal(5, filtered.Skip(3).Count());
            Assert.False(filtered.Skip(8).Any());
            Assert.True(filtered.Skip(7).Any());
        }

        [Fact]
        public void NanoQuery_And_Or_Preserve_Parameters_Of_Both_Sides()
        {
            using var db = CreateMetricDb(out var col, out _);

            // Each side uses the SAME placeholder name @0 with different values.
            var left = NanoQuery.From("$.Price = @0", new BsonDocument { ["0"] = 3.0m });
            var right = NanoQuery.From("$.Name = @0", new BsonDocument { ["0"] = "n2" });
            var both = left.And(right);

            Assert.Equal(1, col.Find(left).Count());
            Assert.Equal(1, col.Find(right).Count());
            Assert.Equal(1, col.Find(both).Count());

            // Non-matching combos must not accidentally match (previously @0 clobbered -> wrong rows)
            var impossible = NanoQuery.From("$.Price = @0", new BsonDocument { ["0"] = 3.0m })
                .And(NanoQuery.From("$.Name = @0", new BsonDocument { ["0"] = "n9" }));
            Assert.Equal(0, col.Find(impossible).Count());

            // OR with overlapping @0 placeholders
            var orQuery = NanoQuery.From("$.Price = @0", new BsonDocument { ["0"] = 1.5m })
                .Or(NanoQuery.From("$.Price = @0", new BsonDocument { ["0"] = 15.0m }));
            Assert.Equal(2, col.Find(orQuery).Count());

            // 3-way combination and negation of other side
            var q3 = NanoQuery.From("$.Price > @0", new BsonDocument { ["0"] = 100m })
                .And(NanoQuery.From("$.Name = @0", new BsonDocument { ["0"] = "n1" }));
            Assert.Equal(0, col.Find(q3).Count());

            // Ordering/paging metadata carried through combined query
            var ordered = both.OrderBy(MetricItemFields.Name).Skip(0).Take(5);
            Assert.Equal(1, col.Find(ordered).Count());

            // Null / empty-filter combinations: null other is a no-op; null filter + query yields the query
            Assert.Same(left, left.And(null));
            Assert.Same(left, left.Or(null));
            var empty = new NanoQuery((BsonExpression)null);
            Assert.Same(left, empty.And(left));

            // OR with a parameterized side and a plain literal side
            var mixed = NanoQuery.From("$.Name = @0", new BsonDocument { ["0"] = "n1" })
                .Or(NanoQuery.From("$.Name = 'n2'"));
            Assert.Equal(2, col.Find(mixed).Count());
        }

        [Fact]
        public void DeleteMany_Null_Query_Deletes_All_Documents()
        {
            using var db = CreateMetricDb(out var col, out _);
            Assert.Equal(10, (int)col.Count());
            var deleted = col.DeleteMany((NanoQuery)null);
            Assert.Equal(10, deleted);
            Assert.Equal(0, (int)col.Count());
        }
    }
}
