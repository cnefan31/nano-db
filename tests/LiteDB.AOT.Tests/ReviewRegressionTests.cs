using System;
using System.Collections.Generic;
using System.Linq;
using LiteDB.AOT;
using Xunit;

namespace LiteDB.AOT.Tests
{
    // ---- P0-1 / P1-7 / P1-9 entities ------------------------------------------------

    public enum QueryKind
    {
        Alpha = 1,
        Beta = 2,
        Gamma = 3
    }

    public enum WideState : long
    {
        Low = 1,
        High = 5000000000L
    }

    public partial class NullChild
    {
        public string Label { get; set; }
        public int Value { get; set; }
    }

    [Entity("null_hosts")]
    [Index("Kind")]
    public partial class NullHost
    {
        [Id] public int Id { get; set; }
        public string Name { get; set; }
        public string EmptyText { get; set; }
        public NullChild Child { get; set; }
        public List<string> Tags { get; set; }
        public List<string> EmptyTags { get; set; }
        public Dictionary<string, string> Map { get; set; }
        public int[] Numbers { get; set; }
        public byte[] Blob { get; set; }
        public QueryKind Kind { get; set; }
        public WideState Wide { get; set; }
    }

    [Entity("string_keys")]
    public partial class StringKeyNote
    {
        [Id] public string Id { get; set; }
        public string Text { get; set; }
    }

    [Entity("related_longs")]
    public partial class RelatedParent
    {
        [Id] public int Id { get; set; }
        public int ChildKey { get; set; }
    }

    [Entity("related_long_children")]
    public partial class RelatedChild
    {
        [Id] public long Id { get; set; }
        public string Name { get; set; }
    }

    public class ReviewRegressionTests
    {
        // ---- P0-1 null semantics ----------------------------------------------------

        [Fact]
        public void Null_Members_Read_Back_As_Null_Not_Default_Instances()
        {
            using var db = new NanoDatabase(":memory:");
            var hosts = db.Collection(NullHostSchema.Instance);

            hosts.Insert(new NullHost { Name = "a", Kind = QueryKind.Beta });
            var loaded = hosts.FindById(1);

            Assert.Equal("a", loaded.Name);
            Assert.Null(loaded.Child);
            Assert.Null(loaded.Tags);
            Assert.Null(loaded.Map);
            Assert.Null(loaded.Numbers);
            Assert.Null(loaded.Blob);
            Assert.Null(loaded.EmptyText);
            Assert.Null(loaded.EmptyTags);
        }

        [Fact]
        public void Empty_String_Empty_Collection_Stay_Distinct_From_Null()
        {
            using var db = new NanoDatabase(":memory:");
            var hosts = db.Collection(NullHostSchema.Instance);

            hosts.Insert(new NullHost { Name = "", EmptyText = "", EmptyTags = new List<string>(), Numbers = Array.Empty<int>(), Blob = new byte[0], Kind = QueryKind.Gamma });
            var loaded = hosts.FindById(1);

            Assert.Equal("", loaded.Name);
            Assert.Equal("", loaded.EmptyText);
            Assert.NotNull(loaded.EmptyTags);
            Assert.Empty(loaded.EmptyTags);
            Assert.NotNull(loaded.Numbers);
            Assert.Empty(loaded.Numbers);
            Assert.NotNull(loaded.Blob);
            Assert.Empty(loaded.Blob);
            // still null
            Assert.Null(loaded.Child);
            Assert.Null(loaded.Tags);
            Assert.Null(loaded.Map);
        }

        [Fact]
        public void Round_Trip_Is_Idempotent_For_Null_And_Empty_Values()
        {
            using var db = new NanoDatabase(":memory:");
            var hosts = db.Collection(NullHostSchema.Instance);

            hosts.Insert(new NullHost { Name = "a", Kind = QueryKind.Alpha });
            var stored = hosts.FindById(1);
            var first = hosts.ToDocument(stored);
            var again = hosts.ToDocument(hosts.Schema.Converter.Read(first));
            Assert.Equal(JsonSerializer.Serialize(first), JsonSerializer.Serialize(again));

            // doc field set unchanged by read->write
            Assert.Equal(first.Keys.OrderBy(k => k), again.Keys.OrderBy(k => k));

            // and an empty-string host stays stable too
            hosts.Insert(new NullHost { Name = "", EmptyText = "", EmptyTags = new List<string>(), Kind = QueryKind.Beta });
            var stored2 = hosts.FindById(2);
            var d1 = hosts.ToDocument(stored2);
            var d2 = hosts.ToDocument(hosts.Schema.Converter.Read(d1));
            Assert.Equal(JsonSerializer.Serialize(d1), JsonSerializer.Serialize(d2));
        }

        [Fact]
        public void Null_Members_Are_Omitted_From_The_Stored_Document()
        {
            using var db = new NanoDatabase(":memory:");
            var hosts = db.Collection(NullHostSchema.Instance);
            hosts.Insert(new NullHost { Name = "a", Kind = QueryKind.Alpha });
            var doc = hosts.FindById(1) != null ? hosts.ToDocument(hosts.FindById(1)) : null;
            Assert.NotNull(doc);

            var raw = db.GetCollection("null_hosts").FindById(1);
            Assert.False(raw.ContainsKey("Child"));
            Assert.False(raw.ContainsKey("Tags"));
            Assert.False(raw.ContainsKey("Map"));
            Assert.False(raw.ContainsKey("Numbers"));
            Assert.False(raw.ContainsKey("Blob"));
            Assert.False(raw.ContainsKey("EmptyText"));
            Assert.False(raw.ContainsKey("EmptyTags"));
            Assert.Equal("a", raw["Name"].AsString);
        }

        [Fact]
        public void Read_Then_Write_Of_Partial_Document_Keeps_Field_Set()
        {
            using var db = new NanoDatabase(":memory:");
            var raw = db.GetCollection("null_hosts");
            raw.Insert(new BsonDocument { ["_id"] = 7, ["Name"] = "only-name" });

            var hosts = db.Collection(NullHostSchema.Instance);
            var loaded = hosts.FindById(7);
            Assert.Equal("only-name", loaded.Name);
            Assert.Null(loaded.Child);

            var back = hosts.ToDocument(loaded);
            // null reference members stay absent: the read->write cycle adds no new fields
            foreach (var absent in new[] { "Child", "Tags", "EmptyTags", "Map", "Numbers", "Blob", "EmptyText" })
                Assert.False(back.ContainsKey(absent), absent + " should stay absent");
            Assert.Equal("only-name", back["Name"].AsString);
            Assert.Equal(7, back["_id"].AsInt32);
            Assert.True(hosts.Update(loaded));
            Assert.Equal(1, (int)hosts.Count());
        }

        // ---- P0-2: no silent id no-op on writable ids ------------------------------

        [Fact]
        public void Insert_Then_Update_Of_The_Same_Entity_Instance_Returns_True()
        {
            using var db = new NanoDatabase(":memory:");
            var hosts = db.Collection(NullHostSchema.Instance);
            var host = new NullHost { Name = "x", Kind = QueryKind.Alpha };
            var id = hosts.Insert(host);
            Assert.Equal(id.AsInt32, host.Id);
            Assert.True(host.Id > 0);

            host.Name = "y";
            Assert.True(hosts.Update(host));
            Assert.Equal("y", hosts.FindById(host.Id).Name);
        }

        // ---- P0-3: string primary key ------------------------------------------------

        [Fact]
        public void String_Key_With_Unset_Id_Throws_Explicitly_Instead_Of_Corrupting()
        {
            using var db = new NanoDatabase(":memory:");
            var notes = db.Collection(StringKeyNoteSchema.Instance);

            var ex = Assert.Throws<ArgumentException>(() => notes.Insert(new StringKeyNote { Id = null, Text = "x" }));
            Assert.Contains("string", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, (int)notes.Count());

            Assert.Throws<ArgumentException>(() => notes.Insert(new StringKeyNote { Id = "", Text = "x" }));
            Assert.Throws<ArgumentException>(() => notes.Insert(new[] { new StringKeyNote { Id = null, Text = "x" } }));
            Assert.Equal(0, (int)notes.Count());
            Assert.False(StringKeyNoteSchema.Instance.AutoIdSupported);
        }

        [Fact]
        public void String_Key_Explicit_Value_Full_Chain_Works()
        {
            using var db = new NanoDatabase(":memory:");
            var notes = db.Collection(StringKeyNoteSchema.Instance);

            var note = new StringKeyNote { Id = "note-1", Text = "hello" };
            var id = notes.Insert(note);
            Assert.Equal("note-1", id.AsString);

            var loaded = notes.FindById("note-1");
            Assert.Equal("hello", loaded.Text);
            Assert.Equal("note-1", notes.Find("$._id = 'note-1'").First().Id);

            loaded.Text = "updated";
            Assert.True(notes.Update(loaded));
            Assert.Equal("updated", notes.FindById("note-1").Text);

            Assert.True(notes.Delete("note-1"));
            Assert.Null(notes.FindById("note-1"));
        }

        // ---- P1-2: InsertBulk writes ids back, reuses an outer transaction -----------

        [Fact]
        public void InsertBulk_Writes_Back_Generated_Ids()
        {
            using var db = new NanoDatabase(":memory:");
            var hosts = db.Collection(NullHostSchema.Instance);
            var batch = Enumerable.Range(0, 25).Select(i => new NullHost { Name = "n" + i, Kind = QueryKind.Alpha }).ToList();

            var inserted = hosts.InsertBulk(batch, batchSize: 10);
            Assert.Equal(25, inserted);
            Assert.All(batch, h => Assert.True(h.Id > 0));
            Assert.Equal(25, batch.Select(h => h.Id).Distinct().Count());
            foreach (var h in batch) Assert.Equal("n" + (h.Id - 1), hosts.FindById(h.Id).Name);
        }

        [Fact]
        public void InsertBulk_Uses_The_Outer_Transaction_When_One_Is_Open()
        {
            using var db = new NanoDatabase(":memory:");
            var hosts = db.Collection(NullHostSchema.Instance);
            hosts.Insert(new NullHost { Name = "seed", Kind = QueryKind.Alpha });

            Assert.True(db.BeginTrans());
            var batch = Enumerable.Range(0, 15).Select(i => new NullHost { Name = "t" + i, Kind = QueryKind.Beta }).ToList();
            Assert.Equal(15, hosts.InsertBulk(batch, batchSize: 5));
            Assert.Equal(16, (int)hosts.Count()); // visible inside the transaction
            Assert.All(batch, h => Assert.True(h.Id > 0));
            Assert.True(db.Rollback());

            Assert.Equal(1, (int)hosts.Count()); // outer rollback undid the bulk insert
            Assert.Null(hosts.FindById(batch[0].Id));
            // and no implicit transaction was left dangling
            Assert.False(db.Commit());
        }

        [Fact]
        public void InsertBulk_Without_Outer_Transaction_Is_Atomic()
        {
            using var db = new NanoDatabase(":memory:");
            var hosts = db.Collection(NullHostSchema.Instance);
            hosts.Insert(new NullHost { Id = 5, Name = "dup", Kind = QueryKind.Alpha });

            var batch = Enumerable.Range(100, 30).Select(i => new NullHost { Id = i, Name = "b", Kind = QueryKind.Alpha }).ToList();
            batch[15].Id = 5; // duplicate id
            Assert.ThrowsAny<Exception>(() => hosts.InsertBulk(batch, batchSize: 10));
            Assert.Equal(1, (int)hosts.Count());
        }

        // ---- P1-3 / P1-4: paging precedence is the same on both Find paths -----------

        [Fact]
        public void Explicit_Take_Wins_Over_Query_Limit_On_Both_Find_Paths()
        {
            using var db = new NanoDatabase(":memory:");
            var hosts = db.Collection(NullHostSchema.Instance);
            hosts.Insert(Enumerable.Range(1, 10).Select(i => new NullHost { Name = "n" + i, Kind = QueryKind.Alpha }).ToList());

            var q = new NanoQuery((BsonExpression)null).Take(3);

            // typed chain: explicit Take(5) overrides the query's Take(3)
            Assert.Equal(5, hosts.Find(q).Take(5).ToList().Count);
            Assert.Equal(3, hosts.Find(q).ToList().Count);

            // BsonOnly path: same rule
            var raw = db.GetCollection("null_hosts");
            Assert.Equal(5, raw.Find(q, take: 5).Count);
            Assert.Equal(3, raw.Find(q).Count);
        }

        [Fact]
        public void Explicit_Skip_Zero_Resets_An_Inherited_Offset()
        {
            using var db = new NanoDatabase(":memory:");
            var hosts = db.Collection(NullHostSchema.Instance);
            hosts.Insert(Enumerable.Range(1, 10).Select(i => new NullHost { Name = "n" + i, Kind = QueryKind.Alpha }).ToList());

            var q = new NanoQuery((BsonExpression)null).OrderBy("Name").Skip(8);
            Assert.Equal(2, hosts.Find(q).ToList().Count);
            Assert.Equal(2, hosts.Find(q).Count());
            // .Skip(0) on the chain overrides the offset carried by the query (previously ignored)
            Assert.Equal(10, hosts.Find(q).Skip(0).ToList().Count);
            Assert.Equal(10, hosts.Find(q).Skip(0).Count());
            Assert.Equal(3, hosts.Find(q).Skip(0).Take(3).ToList().Count);
            // Take(0) and Skip(0) behave consistently
            Assert.Empty(hosts.Find(q).Skip(0).Take(0).ToList());
            Assert.Equal(0, hosts.Find(q).Skip(0).Take(0).Count());

            // BsonOnly path: an explicit skip argument still wins when > 0
            var raw = db.GetCollection("null_hosts");
            Assert.Equal(2, raw.Find(q, skip: 8, take: 10).Count);
        }

        // ---- P1-5 / P1-6: Any() short-circuits, Count() asserts engine pipeline order --

        [Fact]
        public void Any_Uses_Limit_One_And_Respects_Paging()
        {
            using var db = new NanoDatabase(":memory:");
            var hosts = db.Collection(NullHostSchema.Instance);
            hosts.Insert(Enumerable.Range(1, 10).Select(i => new NullHost { Name = "n" + i, Kind = QueryKind.Alpha }).ToList());

            Assert.True(hosts.Find().Any());
            Assert.True(hosts.Find().Skip(9).Any());
            Assert.False(hosts.Find().Skip(10).Any());
            Assert.False(hosts.Find().Take(0).Any());
            Assert.True(hosts.Find(Query.Eq(NullHostFields.Kind, QueryKind.Alpha)).Any());
            Assert.False(hosts.Find(Query.Eq(NullHostFields.Name, "nope")).Any());
            Assert.False(hosts.Find().Skip(5).Take(0).Any());
        }

        [Fact]
        public void Count_With_Skip_And_Take_Counts_The_Paged_Subset_And_Handles_Empty()
        {
            using var db = new NanoDatabase(":memory:");
            var hosts = db.Collection(NullHostSchema.Instance);

            // empty collection
            Assert.Equal(0, hosts.Count());
            Assert.Equal(0, hosts.Find().Count());
            Assert.Equal(0, hosts.Find().Take(0).Count());
            Assert.Equal(0, hosts.Find().Skip(3).Count());
            Assert.Equal(0, hosts.Find().Skip(3).Take(2).Count());
            Assert.False(hosts.Find().Any());

            hosts.Insert(Enumerable.Range(1, 10).Select(i => new NullHost { Name = "n" + i, Kind = QueryKind.Alpha }).ToList());

            Assert.Equal(10, hosts.Find().Count());                 // skip=0, take unset
            Assert.Equal(0, hosts.Find().Take(0).Count());          // take=0
            Assert.Equal(4, hosts.Find().Skip(6).Count());          // skip>0, take unset
            Assert.Equal(3, hosts.Find().Skip(2).Take(3).Count());  // skip>0, take>0
            Assert.Equal(0, hosts.Find().Skip(20).Count());         // skip past the end
            Assert.Equal(0, hosts.Find().Skip(20).Take(5).Count());
            Assert.Equal(10, hosts.Find().Skip(0).Take(100).Count());
            // same on the BsonOnly path
            Assert.Equal(10, (int)db.GetCollection("null_hosts").Count());
        }

        // ---- P1-7: enum write / query round trip -------------------------------------

        [Fact]
        public void Enum_Predicates_Match_The_Written_Representation()
        {
            using var db = new NanoDatabase(":memory:");
            var hosts = db.Collection(NullHostSchema.Instance);
            hosts.Insert(new NullHost { Name = "a", Kind = QueryKind.Alpha });
            hosts.Insert(new NullHost { Name = "b", Kind = QueryKind.Beta });
            hosts.Insert(new NullHost { Name = "c", Kind = QueryKind.Gamma });
            hosts.Insert(new NullHost { Name = "d", Kind = QueryKind.Beta, Wide = WideState.High });

            Assert.Equal(2, hosts.Find(Query.Eq(NullHostFields.Kind, QueryKind.Beta)).Count());
            Assert.Equal(2, hosts.Find(Query.InValues(NullHostFields.Kind, QueryKind.Alpha, QueryKind.Gamma)).Count());
            Assert.Equal(3, hosts.Find(Query.BetweenValues(NullHostFields.Kind, QueryKind.Beta, QueryKind.Gamma)).Count());
            Assert.Equal(1, hosts.Find(Query.Gt(NullHostFields.Kind, QueryKind.Beta)).Count());
            Assert.Equal(1, hosts.Find(Query.Lt(NullHostFields.Kind, QueryKind.Beta)).Count());
            Assert.Equal(0, hosts.Find(Query.Eq(NullHostFields.Kind, (QueryKind)99)).Count());

            // round trip keeps the enum value
            Assert.Equal(QueryKind.Gamma, hosts.FindById(3).Kind);
            Assert.Equal(WideState.High, hosts.FindById(4).Wide);
            Assert.Equal(1, hosts.Find(Query.Eq(NullHostFields.Wide, WideState.High)).Count());
            // index on the enum field is still usable
            Assert.Equal("idx_kind", IndexNameUsed(db, "null_hosts", Query.Eq(NullHostFields.Kind, QueryKind.Beta).ToExpressionSource()));
        }

        // ---- P1-8: LIKE metacharacters are matched literally -------------------------

        [Fact]
        public void StartsWithLike_And_ContainsLike_Treat_Metacharacters_Literally()
        {
            using var db = new NanoDatabase(":memory:");
            var hosts = db.Collection(NullHostSchema.Instance);
            hosts.Insert(new NullHost { Name = "100% done", Kind = QueryKind.Alpha });
            hosts.Insert(new NullHost { Name = "100x done", Kind = QueryKind.Alpha });
            hosts.Insert(new NullHost { Name = "a_b", Kind = QueryKind.Alpha });
            hosts.Insert(new NullHost { Name = "axb", Kind = QueryKind.Alpha });
            hosts.Insert(new NullHost { Name = "it's ok", Kind = QueryKind.Alpha });
            hosts.Insert(new NullHost { Name = "plain", Kind = QueryKind.Alpha });

            Assert.Equal(1, hosts.Find(Query.StartsWithLike(NullHostFields.Name, "100%")).Count());
            Assert.Equal(1, hosts.Find(Query.StartsWithLike(NullHostFields.Name, "a_")).Count());
            Assert.Equal(1, hosts.Find(Query.ContainsLike(NullHostFields.Name, "%")).Count());
            Assert.Equal(1, hosts.Find(Query.ContainsLike(NullHostFields.Name, "a_b")).Count());
            Assert.Equal(1, hosts.Find(Query.ContainsLike(NullHostFields.Name, "it's ok")).Count());
            Assert.Equal(1, hosts.Find(Query.StartsWithLike(NullHostFields.Name, "plain")).Count());
            Assert.Equal(1, hosts.Find(Query.ContainsLike(NullHostFields.Name, "'")).Count());
            Assert.Equal(0, hosts.Find(Query.StartsWithLike(NullHostFields.Name, "%")).Count());
            // plain prefixes keep working (and stay index-selectable through LIKE)
            Assert.Equal(1, hosts.Find(Query.StartsWithLike(NullHostFields.Name, "plain")).Count());
        }

        // ---- P1-9: DateTime kind policy -----------------------------------------------

        [Fact]
        public void DateTime_RoundTrip_Is_Independent_Of_The_Writers_TimeZone()
        {
            using var db = new NanoDatabase(":memory:");
            var hosts = db.Collection(NullHostSchema.Instance);
            var utc = new DateTime(2025, 3, 4, 10, 0, 0, DateTimeKind.Utc);
            var unspecified = new DateTime(2025, 3, 4, 10, 0, 0, DateTimeKind.Unspecified);
            var local = utc.ToLocalTime();

            Assert.Equal(utc, BsonValueHelper.NormalizeDateTime(utc));
            Assert.Equal(utc, BsonValueHelper.NormalizeDateTime(unspecified)); // Unspecified is treated as UTC
            Assert.Equal(utc, BsonValueHelper.NormalizeDateTime(local));       // Local is converted to UTC

            var e = new DateTimeHost { Utc = utc, Unspecified = unspecified, Local = local };
            db.Collection(DateTimeHostSchema.Instance).Insert(e);
            var loaded = db.Collection(DateTimeHostSchema.Instance).FindById(1);

            Assert.Equal(utc, loaded.Utc.ToUniversalTime());
            Assert.Equal(DateTimeKind.Utc, loaded.Utc.ToUniversalTime().Kind);
            Assert.Equal(utc, loaded.Unspecified.ToUniversalTime());
            Assert.Equal(utc, loaded.Local.ToUniversalTime());

            // querying by the UTC instant hits all three fields
            Assert.Equal(1, db.Collection(DateTimeHostSchema.Instance).Find(Query.Eq(DateTimeHostFields.Utc, utc)).Count());
            Assert.Equal(1, db.Collection(DateTimeHostSchema.Instance).Find(Query.Eq(DateTimeHostFields.Unspecified, utc)).Count());
        }

        // ---- P1-10: high-precision literals still select the index --------------------

        [Fact]
        public void High_Precision_Double_And_Decimal_Predicates_Use_The_Index()
        {
            using var db = new NanoDatabase(":memory:");
            var col = db.Collection(MetricItemSchema.Instance);
            col.Insert(new MetricItem { Name = "a", Price = 3.14159265358979323846m, Score = 3.14159265358979, When = DateTime.UtcNow, Ref = Guid.NewGuid(), Oid = ObjectId.NewObjectId() });

            Assert.Equal(1, col.Find(Query.Eq(MetricItemFields.Score, 3.14159265358979)).Count());
            Assert.Equal("idx_score", IndexNameUsed(db, "metric_items", Query.Eq(MetricItemFields.Score, 3.14159265358979).ToExpressionSource()));
            Assert.Equal("idx_price", IndexNameUsed(db, "metric_items", Query.Eq(MetricItemFields.Price, 3.14159265358979323846m).ToExpressionSource()));
        }

        // ---- P1-11: comparer contract + cross-numeric LoadRelated ---------------------

        [Fact]
        public void BsonValueComparer_Contract_Holds_For_Cross_Numeric_And_DateTime_Values()
        {
            var pairs = new (BsonValue A, BsonValue B)[]
            {
                (new BsonValue(1), new BsonValue(1L)),
                (new BsonValue(1), new BsonValue(1.0)),
                (new BsonValue(1), new BsonValue(1m)),
                (new BsonValue(5L), new BsonValue(5m)),
                (new BsonValue(new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc)), new BsonValue(new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc).ToLocalTime())),
                (new BsonValue("x"), new BsonValue("x")),
                (DocWithInt(), DocWithLong()),
            };
            foreach (var (a, b) in pairs)
            {
                Assert.True(BsonValueEqualityComparer.Instance.Equals(a, b), "expected equal: " + a + " / " + b);
                Assert.Equal(BsonValueEqualityComparer.Instance.GetHashCode(a), BsonValueEqualityComparer.Instance.GetHashCode(b));
                Assert.Equal(Collation.Binary.GetHashCode(a), Collation.Binary.GetHashCode(b));
            }

            // unequal values must not be forced equal by the hash
            Assert.False(BsonValueEqualityComparer.Instance.Equals(new BsonValue(1), new BsonValue(2)));
            Assert.False(BsonValueEqualityComparer.Instance.Equals(new BsonValue(1), new BsonValue("1")));
        }

        private static BsonValue DocWithInt()
        {
            var d = new BsonDocument();
            d["a"] = new BsonValue(1);
            return d;
        }

        private static BsonValue DocWithLong()
        {
            var d = new BsonDocument();
            d["a"] = new BsonValue(1L);
            return d;
        }

        [Fact]
        public void LoadRelated_Resolves_Cross_Numeric_Foreign_Keys()
        {
            using var db = new NanoDatabase(":memory:");
            var parents = db.Collection(RelatedParentSchema.Instance);
            var children = db.Collection(RelatedChildSchema.Instance);

            children.Insert(new RelatedChild { Id = 42L, Name = "the-answer" });
            parents.Insert(new RelatedParent { Id = 1, ChildKey = 42 }); // Int32 FK -> Int64 id (same numeric value)

            var all = parents.Find().ToList();
            var related = children.LoadRelated(all, p => new BsonValue(p.ChildKey));
            Assert.Single(related);
            Assert.Equal("the-answer", related[0].Child.Name);
        }

        // ---- P1-12: field path validation ---------------------------------------------

        [Theory]
        [InlineData("Na me")]
        [InlineData("Name; drop")]
        [InlineData("Name'")]
        [InlineData("Name\"")]
        [InlineData("Name = 1 OR $")]
        [InlineData("$.")]
        [InlineData("$..Name")]
        [InlineData("$.[\"unterminated]")]
        [InlineData("Name)")]
        public void Illegal_Field_Paths_Are_Rejected(string field)
        {
            Assert.Throws<ArgumentException>(() => Query.Eq(field, 1));
            Assert.Throws<ArgumentException>(() => Query.StartsWithLike(field, "a"));
            Assert.Throws<ArgumentException>(() => Query.BetweenValues(field, 1, 2));
            Assert.Throws<ArgumentException>(() => Query.InValues(field, 1, 2));
            Assert.Throws<ArgumentException>(() => new NanoQuery((BsonExpression)null).OrderBy(field));
        }

        [Fact]
        public void Legal_Field_Paths_Still_Work()
        {
            using var db = new NanoDatabase(":memory:");
            var hosts = db.Collection(NullHostSchema.Instance);
            hosts.Insert(new NullHost { Name = "a", Child = new NullChild { Label = "L", Value = 3 }, Kind = QueryKind.Alpha });

            Assert.Equal(1, hosts.Find(Query.Eq("Name", "a")).Count());
            Assert.Equal(1, hosts.Find(Query.Eq("$.Name", "a")).Count());
            Assert.Equal(1, hosts.Find(Query.Eq("Child.Label", "L")).Count());
            Assert.Equal(1, hosts.Find(Query.Eq("$.[\"Name\"]", "a")).Count());
            Assert.Equal(1, hosts.Find(Query.Eq("$.Child.Value", 3)).Count());
            Assert.Equal(1, hosts.Find(Query.Eq(NullHostFields.Name, "a")).Count());
        }

        private static string IndexNameUsed(NanoDatabase db, string collection, string expressionSource)
        {
            var q = new LiteDB.AOT.Query { Select = BsonExpression.Create("$"), ExplainPlan = true };
            q.Where.Add(BsonExpression.Create(expressionSource));
            using var r = db.Engine.Query(collection, q);
            Assert.True(r.Read());
            var plan = r.Current.AsDocument;
            Assert.True(plan.ContainsKey("index"), "no index used for " + expressionSource + " -> " + JsonSerializer.Serialize(plan));
            var mode = plan["index"].AsDocument["mode"].AsString;
            Assert.Contains("INDEX", mode, StringComparison.Ordinal);
            return plan["index"].AsDocument["name"].AsString;
        }
    }

    [Entity("dt_hosts")]
    public partial class DateTimeHost
    {
        [Id] public int Id { get; set; }
        public DateTime Utc { get; set; }
        public DateTime Unspecified { get; set; }
        public DateTime Local { get; set; }
    }
}
