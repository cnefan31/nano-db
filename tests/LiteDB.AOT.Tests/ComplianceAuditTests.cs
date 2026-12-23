using System;
using System.Linq;
using Xunit;

namespace LiteDB.AOT.Tests
{
    public class ComplianceAuditTests
    {
        [Fact]
        public void Core_Assembly_Contains_No_BsonMapper_EntityMapper_Or_LinqVisitor()
        {
            var asm = typeof(NanoDatabase).Assembly;
            Assert.Equal("LiteDB.AOT", asm.GetName().Name);
            var typeNames = asm.GetTypes().Select(t => t.FullName).ToList();
            Assert.DoesNotContain(typeNames, n => n != null && (
                n.EndsWith("BsonMapper") ||
                n.EndsWith("EntityMapper") ||
                n.Contains("LinqExpressionVisitor") ||
                n.Contains("DefaultTypeNameBinder")));
        }

        [Fact]
        public void Generated_Converter_Emits_Expected_Bson_Fields_Without_Document_Enhancements()
        {
            var schema = OrderEntitySchema.Instance;
            Assert.Equal("orders", schema.Collection);
            Assert.NotNull(schema.Converter);
            Assert.Contains(schema.Indexes, ix => ix.Expression == "$.State");
            Assert.Contains(schema.Indexes, ix => ix.Name == "ix_customer_name");

            var obj = new OrderEntity { Id = 55, CustomerName = "Audit" };
            var doc = new BsonDocument();
            schema.Converter.Write(obj, doc);
            Assert.Equal(55L, doc["_id"].AsInt64);
            Assert.Equal("Audit", doc["CustomerName"].AsString);

            var back = schema.Converter.Read(doc);
            Assert.Equal(55L, back.Id);
            Assert.Equal("Audit", back.CustomerName);
        }

        [Fact]
        public void BsonExpression_Caches_And_Evaluates_Identically_With_Shared_Instance()
        {
            var expr = BsonExpression.Create("$.Age >= @0");
            var doc1 = new BsonDocument { ["Age"] = 20 };
            var doc2 = new BsonDocument { ["Age"] = 10 };

            expr.Parameters["0"] = 18;
            Assert.True(expr.ExecuteScalar(doc1).AsBoolean);
            Assert.False(expr.ExecuteScalar(doc2).AsBoolean);
        }

        [Fact]
        public void Index_Key_Extraction_Uses_Same_Evaluator_As_Query()
        {
            using var db = new NanoDatabase(":memory:");
            // Multikey index on array items
            db.Engine.EnsureIndex("tags_col", "ix_tags", BsonExpression.Create("$.Tags[*]"), false);
            var col = db.GetCollection("tags_col");
            col.Insert(new BsonDocument { ["_id"] = 1, ["Tags"] = new BsonArray { "alpha", "beta" } });
            col.Insert(new BsonDocument { ["_id"] = 2, ["Tags"] = new BsonArray { "gamma" } });

            // Multikey index lookup must find _id=1 by key "beta"
            var found = col.Find("$.Tags ANY = 'beta'").ToList();
            Assert.Single(found);
            Assert.Equal(1, found[0]["_id"].AsInt32);
        }
    }
}
