// The tests in this file deliberately pass C# property names as tier-2 field arguments (that is the scenario
// issue #1 is about), so the PICODB011 "did you mean XxxFields.Yyy?" warning is expected here.
#pragma warning disable PICODB011
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using PicoDB;
using Xunit;

namespace PicoDB.Tests
{
    // issue #1: tier-2 field arguments (Query.Eq("OwnerType", ...)) are C# property names while the generator
    // writes the [Field] BSON name (owner_type). PicoCollection<T> translates the former to the latter through
    // the generated EntitySchema.FieldMap; PicoBsonCollection (no schema) keeps pure BSON semantics.
    [Entity("field_name_owners")]
    [Index("OwnerType")]
    public partial class FieldNameOwner
    {
        [Id] public int Id { get; set; }
        [Field("owner_type")] public string OwnerType { get; set; }
        [Field("display_name")] public string DisplayName { get; set; }
        public string Title { get; set; }
        public FieldNameChild Child { get; set; }
        [Field("child_list")] public List<FieldNameChild> Children { get; set; }
        [Field("full name")] public string FullName { get; set; }
    }

    public class FieldNameChild
    {
        [Field("label_text")] public string Label { get; set; }
        public int Rank { get; set; }
    }

    [Collection("issue1-field-names")]
    public class Issue1FieldNameTests : IDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), "picodb_issue1_" + Guid.NewGuid().ToString("N") + ".db");
        private readonly PicoDatabase _db;

        public Issue1FieldNameTests() { _db = new PicoDatabase(_path); }

        public void Dispose()
        {
            _db.Dispose();
            try { File.Delete(_path); } catch { }
        }

        private PicoCollection<FieldNameOwner> Seed()
        {
            var col = _db.Collection(FieldNameOwnerSchema.Instance);
            col.Insert(new FieldNameOwner { Id = 1, OwnerType = "bug", DisplayName = "Ada", Title = "t1", FullName = "A B", Child = new FieldNameChild { Label = "L1", Rank = 2 }, Children = new List<FieldNameChild> { new FieldNameChild { Label = "c1", Rank = 1 } } });
            col.Insert(new FieldNameOwner { Id = 2, OwnerType = "task", DisplayName = "Bob", Title = "t2", FullName = "C D", Child = new FieldNameChild { Label = "L2", Rank = 5 }, Children = new List<FieldNameChild> { new FieldNameChild { Label = "c2", Rank = 2 } } });
            col.Insert(new FieldNameOwner { Id = 3, OwnerType = "bug", DisplayName = "Cyd", Title = "t3", FullName = "E F", Child = new FieldNameChild { Label = "L3", Rank = 9 }, Children = new List<FieldNameChild> { new FieldNameChild { Label = "c3", Rank = 3 } } });
            return col;
        }

        [Fact]
        public void Tier2_ClrPropertyName_MatchesRenamedBsonField()
        {
            var col = Seed();
            // the reported repro: property name (or the generated constant, which is the property name here) finds the row
            Assert.Equal(2, col.Find(Query.Eq("OwnerType", "bug")).Count());
            Assert.Equal(2, col.Find(Query.Eq(FieldNameOwnerFields.OwnerType, "bug")).Count());
            // the BSON name keeps working, and so does the "$."-prefixed spelling
            Assert.Equal(2, col.Find(Query.Eq("owner_type", "bug")).Count());
            Assert.Equal(2, col.Find(Query.Eq("$.OwnerType", "bug")).Count());
            // unmapped names (BSON name == CLR name) are untouched
            Assert.Equal(1, col.Find(Query.Eq("Title", "t2")).Count());
            Assert.Equal(1, col.Find(Query.Eq("DisplayName", "Ada")).Count());
            // a name that is neither a property nor a BSON name still matches nothing
            Assert.Equal(0, col.Find(Query.Eq("NoSuchField", "bug")).Count());
        }

        [Fact]
        public void Tier2_AllOperators_Translated()
        {
            var col = Seed();
            Assert.Equal(1, col.Find(Query.NotEq("OwnerType", "bug")).Count());
            Assert.Equal(3, col.Find(Query.Gt("OwnerType", "a")).Count());
            Assert.Equal(3, col.Find(Query.Gte("OwnerType", "bug")).Count());
            Assert.Equal(3, col.Find(Query.Lt("OwnerType", "z")).Count());
            Assert.Equal(2, col.Find(Query.Lte("OwnerType", "bug")).Count());
            Assert.Equal(2, col.Find(Query.BetweenValues("OwnerType", "a", "bug")).Count());
            Assert.Equal(3, col.Find(Query.InValues("OwnerType", "bug", "task")).Count());
            Assert.Equal(1, col.Find(Query.StartsWithLike("OwnerType", "ta")).Count());
            Assert.Equal(1, col.Find(Query.ContainsLike("OwnerType", "as")).Count());
            Assert.Equal(0, col.Find(Query.IsNull("OwnerType")).Count());
        }

        [Fact]
        public void Tier2_CombinedAndOr_Translated()
        {
            var col = Seed();
            Assert.Equal(2, col.Find(Query.Eq("OwnerType", "bug").And(Query.Eq("DisplayName", "Ada").Or(Query.Eq("DisplayName", "Cyd")))).Count());
            Assert.Equal(2, col.Find(Query.Eq("OwnerType", "task").Or(Query.Eq("Title", "t3"))).Count());
        }

        [Fact]
        public void Tier2_FromWithParameters_StillTranslated()
        {
            var col = Seed();
            var p = new BsonDocument { ["v"] = "bug" };
            // tier-1 raw string expressions (PicoQuery.From / Find("...")) keep pure BSON path semantics:
            // the field name is NOT translated, exactly like upstream LiteDB. The BSON name is required.
            Assert.Equal(0, col.Find(PicoQuery.From("$.OwnerType = @v", p)).Count());
            Assert.Equal(2, col.Find(PicoQuery.From("$.owner_type = @v", p)).Count());
            Assert.Equal(0, col.Find("$.OwnerType = 'bug'").Count());
            Assert.Equal(2, col.Find("$.owner_type = 'bug'").Count());
        }

        [Fact]
        public void Tier2_NestedCompositeProperty_Translated()
        {
            var col = Seed();
            Assert.Equal(1, col.Find(Query.Eq("Child.Label", "L2")).Count());
            Assert.Equal(1, col.Find(Query.Eq("$.Child.Label", "L2")).Count());
            Assert.Equal(1, col.Find(Query.Eq("Child.Rank", 9)).Count());
            Assert.Equal(1, col.Find(Query.Eq("Child.label_text", "L2")).Count());
        }

        [Fact]
        public void Tier2_BracketPath_Translated()
        {
            var col = Seed();
            Assert.Equal(1, col.Find(Query.Eq("FullName", "C D")).Count());
            Assert.Equal(1, col.Find(Query.Eq("$.FullName", "C D")).Count());
            // the BSON spelling of the bracket path is already a BSON path and is left alone
            Assert.Equal(1, col.Find(Query.Eq("$.[\"full name\"]", "C D")).Count());
        }

        [Fact]
        public void PicoBsonCollection_KeepsPureBsonSemantics()
        {
            _db.Collection(FieldNameOwnerSchema.Instance).Insert(new FieldNameOwner { Id = 1, OwnerType = "bug", Title = "t1" });
            var raw = _db.GetCollection("field_name_owners");
            Assert.Equal(0, raw.Count(Query.Eq("OwnerType", "bug")));
            Assert.Equal(1, raw.Count(Query.Eq("owner_type", "bug")));
        }

        [Fact]
        public void CountFindOneExistsDeleteMany_AllTranslated()
        {
            var col = Seed();
            Assert.Equal(2, col.Count(Query.Eq("OwnerType", "bug")));
            Assert.Equal(2, col.Find(Query.Eq("OwnerType", "bug")).Count());
            Assert.NotNull(col.FindOne(Query.Eq("OwnerType", "bug")));
            Assert.Equal("bug", col.FindOne(Query.Eq("OwnerType", "bug")).OwnerType);
            Assert.True(col.Exists(Query.Eq("OwnerType", "bug")));
            Assert.True(col.Find(Query.Eq("OwnerType", "bug")).Any());
            Assert.Equal(1, col.Find(Query.Eq("OwnerType", "bug")).Skip(1).Take(1).Count());
            Assert.Equal(1, col.DeleteMany(Query.Eq("OwnerType", "task")));
            Assert.Equal(2, col.Count());
        }

        [Fact]
        public void OrderByField_Translated()
        {
            var col = Seed();
            var byName = col.Find(Query.Eq("OwnerType", "bug")).OrderBy("DisplayName").ToList();
            Assert.Equal(new[] { "Ada", "Cyd" }, byName.Select(x => x.DisplayName).ToArray());
            var desc = col.Find().OrderByDescending("OwnerType").ToList();
            Assert.Equal("task", desc.First().OwnerType);
            var queryOrder = col.Find(Query.Eq("OwnerType", "bug").OrderBy("DisplayName")).ToList();
            Assert.Equal(new[] { "Ada", "Cyd" }, queryOrder.Select(x => x.DisplayName).ToArray());
        }

        [Fact]
        public void IndexOnRenamedField_IsUsedAfterTranslation()
        {
            var col = _db.Collection(FieldNameOwnerSchema.Instance);  // [Index("OwnerType")] -> idx_owner_type on $.owner_type
            col.Insert(new FieldNameOwner { Id = 1, OwnerType = "bug", Title = "t1" });
            col.Insert(new FieldNameOwner { Id = 2, OwnerType = "task", Title = "t2" });
            // the translated source must be byte-identical to the index expression, otherwise the planner
            // falls back to a full scan (QueryOptimization.ChooseIndex compares Source strings)
            var translated = global::PicoDB.Query.Eq("OwnerType", "bug")
                .TranslateFields(FieldNameOwnerSchema.Instance.FieldMap)
                .ToExpressionSource();
            Assert.Equal("$.owner_type=\"bug\"", translated);
            Assert.Equal("$.owner_type", FieldNameOwnerSchema.Instance.Indexes.Single().Expression);
            Assert.Equal("idx_ownertype", IndexNameUsed("field_name_owners", translated));
            Assert.Equal("idx_ownertype", IndexNameUsed("field_name_owners", global::PicoDB.Query.Eq("OwnerType", "bug").TranslateFields(FieldNameOwnerSchema.Instance.FieldMap).ToExpressionSource()));
        }

        private string IndexNameUsed(string collection, string expressionSource)
        {
            var q = new PicoDB.Query { Select = BsonExpression.Create("$"), ExplainPlan = true };
            q.Where.Add(BsonExpression.Create(expressionSource));
            using var r = _db.Engine.Query(collection, q);
            Assert.True(r.Read());
            var plan = r.Current.AsDocument;
            Assert.True(plan.ContainsKey("index"), "no index used for " + expressionSource);
            return plan["index"].AsDocument["name"].AsString;
        }
    }
}
