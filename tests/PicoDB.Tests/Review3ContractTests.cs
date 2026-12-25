using System;
using System.Collections.Generic;
using System.Linq;
using PicoDB;
using Xunit;

namespace PicoDB.Tests
{
    // ---- R3-R6: type mismatch policy (oblivious / NRT-disabled members keep "null") ----

    [Entity("mismatch_hosts")]
    public partial class MismatchHost
    {
        [Id] public int Id { get; set; }
        public NullChild Child { get; set; }
        public List<string> Tags { get; set; }
        public int[] Numbers { get; set; }
        public Dictionary<string, string> Map { get; set; }
        public byte[] Blob { get; set; }
        public string Name { get; set; }
    }

    [Entity("shared_paging")]
    public partial class SharedPagingRow
    {
        [Id] public int Id { get; set; }
        public string Name { get; set; }
    }

    // ---- R3-R5: DateTime normalization through literal predicates ----

    [Entity("dt_literal_hosts")]
    public partial class DateTimeLiteralHost
    {
        [Id] public int Id { get; set; }
        public DateTime When { get; set; }
        public DateTimeOffset WhenOffset { get; set; }
    }

    public class Review3ContractTests
    {
        private static PicoDatabase NewDb() => new PicoDatabase(":memory:");

        // ---------------------------------------------------------------- R6

        [Fact]
        public void Type_Mismatch_Reads_As_Null_For_Object_List_Array_Dictionary_And_ByteArray()
        {
            using var db = NewDb();
            var bson = db.GetCollection("mismatch_hosts");
            bson.Insert(new BsonDocument
            {
                ["_id"] = 1,
                ["Child"] = "not-a-document",
                ["Tags"] = 42,
                ["Numbers"] = "not-an-array",
                ["Map"] = 7,
                ["Blob"] = "not-binary",
                ["Name"] = new BsonArray { 1, 2 },
            });

            var loaded = db.Collection(MismatchHostSchema.Instance).FindById(1);
            Assert.NotNull(loaded);
            Assert.Null(loaded.Child);
            Assert.Null(loaded.Tags);
            Assert.Null(loaded.Numbers);
            Assert.Null(loaded.Map);
            Assert.Null(loaded.Blob);
            Assert.Null(loaded.Name);
        }

        [Fact]
        public void Type_Mismatch_And_Missing_Field_Agree_For_Every_Collection_Shape()
        {
            using var db = NewDb();
            var bson = db.GetCollection("mismatch_hosts");
            bson.Insert(new BsonDocument { ["_id"] = 1 });                 // all fields missing
            bson.Insert(new BsonDocument
            {
                ["_id"] = 2,
                ["Child"] = 1, ["Tags"] = 1, ["Numbers"] = 1, ["Map"] = 1, ["Blob"] = 1, ["Name"] = 1
            });

            var col = db.Collection(MismatchHostSchema.Instance);
            var missing = col.FindById(1);
            var wrong = col.FindById(2);
            Assert.Null(missing.Child); Assert.Null(wrong.Child);
            Assert.Null(missing.Tags); Assert.Null(wrong.Tags);
            Assert.Null(missing.Numbers); Assert.Null(wrong.Numbers);
            Assert.Null(missing.Map); Assert.Null(wrong.Map);
            Assert.Null(missing.Blob); Assert.Null(wrong.Blob);
            Assert.Null(missing.Name); Assert.Null(wrong.Name);
        }

        [Fact]
        public void Null_And_Empty_Collections_Still_RoundTrip_Distinct()
        {
            using var db = NewDb();
            var col = db.Collection(MismatchHostSchema.Instance);
            col.Insert(new MismatchHost { Name = null });
            col.Insert(new MismatchHost { Name = "", Tags = new List<string>(), Numbers = Array.Empty<int>(), Blob = new byte[0], Map = new Dictionary<string, string>() });

            var first = col.FindById(1);
            var second = col.FindById(2);
            Assert.Null(first.Name); Assert.Null(first.Tags); Assert.Null(first.Numbers); Assert.Null(first.Blob); Assert.Null(first.Map);
            Assert.Equal("", second.Name); Assert.NotNull(second.Tags); Assert.Empty(second.Tags);
            Assert.NotNull(second.Numbers); Assert.Empty(second.Numbers);
            Assert.NotNull(second.Blob); Assert.Empty(second.Blob);
            Assert.NotNull(second.Map); Assert.Empty(second.Map);
        }

        // ---------------------------------------------------------------- R5

        [Fact]
        public void DateTime_Literal_Predicate_Is_Independent_Of_The_DateTime_Kind()
        {
            using var db = NewDb();
            var col = db.Collection(DateTimeLiteralHostSchema.Instance);
            var utc = new DateTime(2025, 3, 4, 10, 0, 0, DateTimeKind.Utc);
            var unspecified = new DateTime(2025, 3, 4, 10, 0, 0, DateTimeKind.Unspecified);
            var local = utc.ToLocalTime();
            col.Insert(new DateTimeLiteralHost { When = utc, WhenOffset = new DateTimeOffset(utc) });
            col.Insert(new DateTimeLiteralHost { When = unspecified, WhenOffset = new DateTimeOffset(utc) });
            col.Insert(new DateTimeLiteralHost { When = local, WhenOffset = new DateTimeOffset(utc) });

            // literal built from each Kind selects the same UTC instant
            Assert.Equal(3, col.Find(Query.Eq(DateTimeLiteralHostFields.When, utc)).Count());
            Assert.Equal(3, col.Find(Query.Eq(DateTimeLiteralHostFields.When, unspecified)).Count());
            Assert.Equal(3, col.Find(Query.Eq(DateTimeLiteralHostFields.When, local)).Count());

            // and the raw literal is byte-for-byte the same for all three kinds
            var litUtc = PicoQuery.ToLiteral(new BsonValue(BsonValueHelper.NormalizeDateTime(utc)));
            var litUnspecified = PicoQuery.ToLiteral(new BsonValue(unspecified));
            var litLocal = PicoQuery.ToLiteral(new BsonValue(local));
            Assert.Equal(litUtc, litUnspecified);
            Assert.Equal(litUtc, litLocal);

            // read back: instant is preserved, DateTimeOffset keeps the UTC offset
            var loaded = col.FindById(1);
            Assert.Equal(utc, loaded.When.ToUniversalTime());
            Assert.Equal(new DateTimeOffset(utc), loaded.WhenOffset);
            Assert.Equal(TimeSpan.Zero, loaded.WhenOffset.Offset);
        }

        [Fact]
        public void DateTimeOffset_Member_Read_And_Write_Use_The_Same_Normalization()
        {
            var utc = new DateTime(2025, 3, 4, 10, 0, 0, DateTimeKind.Utc);
            var unspecified = new DateTime(2025, 3, 4, 10, 0, 0, DateTimeKind.Unspecified);

            Assert.Equal(new DateTimeOffset(utc), BsonValueHelper.FromDateTimeOffset(new BsonValue(utc)));
            Assert.Equal(new DateTimeOffset(utc), BsonValueHelper.FromDateTimeOffset(new BsonValue(unspecified)));
            Assert.Equal(new DateTimeOffset(utc), BsonValueHelper.FromDateTimeOffset(BsonValueHelper.ToBson(new DateTimeOffset(utc))));
            Assert.Equal(new DateTimeOffset(utc), BsonValueHelper.FromDateTimeOffset(BsonValueHelper.ToBson(utc)));
            Assert.Equal(default(DateTimeOffset), BsonValueHelper.FromDateTimeOffset(BsonValue.Null));
            Assert.Equal(default(DateTimeOffset), BsonValueHelper.FromDateTimeOffset(new BsonValue("x")));

            Assert.Equal(utc, BsonValueHelper.FromDateTime(BsonValueHelper.ToBson(utc)));
            Assert.Equal(utc, BsonValueHelper.FromDateTime(new BsonValue(unspecified)));
            Assert.Equal(default(DateTime), BsonValueHelper.FromDateTime(BsonValue.Null));
            Assert.Equal(default(DateTime), BsonValueHelper.FromDateTime(new BsonValue("x")));
        }

        // ---------------------------------------------------------------- R3

        private static void SeedPaging(PicoDatabase db, int n)
        {
            var bson = db.GetCollection("paging");
            for (int i = 1; i <= n; i++) bson.Insert(new BsonDocument { ["_id"] = i, ["v"] = i });
        }

        [Fact]
        public void BsonOnly_Explicit_SkipZero_TakeZero_Win_Over_The_Query_OffsetLimit()
        {
            using var db = NewDb();
            SeedPaging(db, 10);
            var bson = db.GetCollection("paging");

            var q = new PicoQuery(BsonExpression.Create("$._id > 0")).Skip(5).Take(3);

            // no explicit arguments: query settings apply
            var fromQuery = bson.Find(q).Select(d => d["_id"].AsInt32).ToList();
            Assert.Equal(new[] { 6, 7, 8 }, fromQuery);

            // explicit skip:0 resets the query offset; explicit take:0 yields no rows
            var skipZero = bson.Find(q, skip: 0).Select(d => d["_id"].AsInt32).ToList();
            Assert.Equal(3, skipZero.Count);
            Assert.Equal(new[] { 1, 2, 3 }, skipZero);

            var takeZero = bson.Find(q, skip: 0, take: 0);
            Assert.Empty(takeZero);

            // explicit take overrides the query limit
            var takeOne = bson.Find(q, skip: 0, take: 1).Select(d => d["_id"].AsInt32).ToList();
            Assert.Equal(new[] { 1 }, takeOne);
        }

        [Fact]
        public void Typed_And_BsonOnly_Paging_Agree_For_SkipZero_TakeZero_And_Unset()
        {
            using var db = NewDb();
            var bson = db.GetCollection("shared_paging");
            for (int i = 1; i <= 10; i++) bson.Insert(new BsonDocument { ["_id"] = i, ["Name"] = "n" + i });
            var typed = db.Collection(SharedPagingRowSchema.Instance);

            // unset: query offset/limit apply on both paths
            Assert.Equal(new[] { 5, 6 }, bson.Find(NewQuery(), skip: null, take: null).Select(d => d["_id"].AsInt32));
            Assert.Equal(new[] { 5, 6 }, typed.Find(NewQuery()).ToList().Select(d => d.Id));

            // Skip(0): resets the offset inherited from the query on both paths
            Assert.Equal(new[] { 1, 2 }, bson.Find(NewQuery(), skip: 0, take: null).Select(d => d["_id"].AsInt32));
            Assert.Equal(new[] { 1, 2 }, typed.Find(NewQuery()).Skip(0).ToList().Select(d => d.Id));

            // Take(0): no rows on both paths
            Assert.Empty(bson.Find(NewQuery(), skip: null, take: 0));
            Assert.Empty(typed.Find(NewQuery()).Take(0).ToList());

            // Skip(0) + Take(0)
            Assert.Empty(bson.Find(NewQuery(), skip: 0, take: 0));
            Assert.Empty(typed.Find(NewQuery()).Skip(0).Take(0).ToList());

            // explicit take wins over the query limit
            Assert.Equal(new[] { 5 }, bson.Find(NewQuery(), skip: null, take: 1).Select(d => d["_id"].AsInt32));
            Assert.Equal(new[] { 5 }, typed.Find(NewQuery()).Take(1).ToList().Select(d => d.Id));

            // both paths agree on every combination
            foreach (var (skipArg, takeArg) in new (int?, int?)[] { (null, null), (0, null), (null, 0), (0, 0), (2, 3), (0, 3), (3, null) })
            {
                var bsonIds = bson.Find(NewQuery(), skip: skipArg, take: takeArg).Select(d => d["_id"].AsInt32).ToList();
                var chain = typed.Find(NewQuery());
                if (skipArg.HasValue) chain = chain.Skip(skipArg.Value);
                if (takeArg.HasValue) chain = chain.Take(takeArg.Value);
                Assert.Equal(chain.ToList().Select(d => d.Id).ToList(), bsonIds);
            }

            static PicoQuery NewQuery() => new PicoQuery(BsonExpression.Create("$._id > 0")).Skip(4).Take(2);
        }
    }
}
