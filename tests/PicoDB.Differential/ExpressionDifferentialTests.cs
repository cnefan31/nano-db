using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace PicoDB.Differential
{
    /// <summary>
    /// Runs identical expression strings through upstream LiteDB 5.0.21 (JIT, Expression.Compile + MethodInfo)
    /// and PicoDB (AST interpreter) and compares exact results, scalar flags and Source strings.
    /// </summary>
    public class ExpressionDifferentialTests
    {
        private static readonly string[] Expressions =
        {
            "$",
            "$.Age",
            "$.Name",
            "UPPER($.Name)",
            "LOWER($.Name)",
            "LENGTH($.Name)",
            "TRIM($.Name)",
            "LTRIM($.Name)",
            "RTRIM($.Name)",
            "INDEXOF($.Name, 'o')",
            "INDEXOF($.Name, 'a', 1)",
            "SUBSTRING($.Name, 1)",
            "SUBSTRING($.Name, 1, 2)",
            "REPLACE($.Name, 'o', '0')",
            "LPAD($.Name, 10, '*')",
            "RPAD($.Name, 10, '*')",
            "SPLIT($.Tags, ',')",
            "JOIN($.Tags)",
            "JOIN($.Tags, ';')",
            "ABS($.Age - 50)",
            "ROUND($.Score, 1)",
            "POW($.Age, 2)",
            "$.Age + 5",
            "$.Age - 3",
            "$.Age * 2",
            "$.Age / 3",
            "$.Age % 3",
            "$.Age > 18",
            "$.Age >= 18",
            "$.Age < 30",
            "$.Age <= 30",
            "$.Age = 25",
            "$.Age != 25",
            "$.Name LIKE 'T%'",
            "$.Age BETWEEN 18 AND 30",
            "$.Age IN [18, 20, 25]",
            "($.Age > 18) AND ($.Active = true)",
            "($.Age < 18) OR ($.Active = true)",
            "IIF($.Age >= 18, 'adult', 'minor')",
            "COALESCE($.Missing, 'fallback')",
            "INT32('42')",
            "INT64('1234567890123')",
            "DOUBLE('3.14')",
            "DOUBLE('3,5', 'fr-FR')",
            "DECIMAL('10.5')",
            "DECIMAL('10,5', 'fr-FR')",
            "STRING($.Age)",
            "BOOLEAN('true')",
            "BOOL(1)",
            "DATETIME('2024-01-02T03:04:05Z')",
            "DATETIME(2024, 1, 2)",
            "DATETIME_UTC(2024, 1, 2)",
            "DATE('2024-01-02T03:04:05Z')",
            "DATE_UTC('2024-01-02T03:04:05Z')",
            "YEAR($.CreatedAt)",
            "MONTH($.CreatedAt)",
            "DAY($.CreatedAt)",
            "HOUR($.CreatedAt)",
            "MINUTE($.CreatedAt)",
            "SECOND($.CreatedAt)",
            "DATEADD('year', 1, $.CreatedAt)",
            "DATEADD('month', 2, $.CreatedAt)",
            "DATEADD('day', -3, $.CreatedAt)",
            "DATEDIFF('day', $.CreatedAt, $.CreatedAt + 5)",
            "TO_LOCAL($.CreatedAt)",
            "TO_UTC($.CreatedAt)",
            "IS_INT32($.Age)",
            "IS_NUMBER($.Score)",
            "IS_STRING($.Name)",
            "IS_NULL($.Missing)",
            "IS_DOCUMENT($.Address)",
            "IS_ARRAY($.Tags)",
            "MINVALUE()",
            "MAXVALUE()",
            "IS_MINVALUE(MINVALUE())",
            "IS_MAXVALUE(MAXVALUE())",
            "JSON('{\"a\": 1, \"b\": [2, 3]}')",
            "EXTEND($.Address, { City: 'Shanghai' })",
            "{ Name: $.Name, Adult: $.Age >= 18 }",
            "{ $.Name, $.Age }",
            "{ Name: UPPER($.Name) }",
            "[ $.Age, 2, 'three' ]",
            "ARRAY($.Tags[*])",
            "COUNT($.Tags[*])",
            "SUM($.Numbers[*])",
            "MIN($.Numbers[*])",
            "MAX($.Numbers[*])",
            "AVG($.Numbers[*])",
            "FIRST($.Numbers[*])",
            "LAST($.Numbers[*])",
            "KEYS($.Address)",
            "VALUES($.Address)",
            "ITEMS($.Tags)",
            "CONCAT($.Tags, ['x', 'y'])",
            "TOP($.Tags[*], 2)",
            "UNION($.Tags, ['Tom'])",
            "EXCEPT($.Tags, ['dev'])",
            "DISTINCT(['a', 'a', 'b'])",
            
            "MAP($.Items => @.Price * @.Qty)",
            "FILTER($.Items => @.Price > 10)",
            "SORT($.Items => @.Price, 'desc')",
            "SORT($.Items => @.Price, 1)",
            "$.Tags[*]",
            "$.Tags[*].ToString()",
            "MAP($.Tags => UPPER(@))",
            "FILTER($.Tags => @ = 'dev')",
            "$.Items[*].Name",
            "$.Items[0].Price",
            "$.Items[-1].Price",
            "$.Items[COUNT($.Items[*]) - 1].Price",
            "$.Tags[@0]",
            "$.Tags[INT32(@0)]",
            "{ '$oid': '0123456789abcdef01234567' }",
            "{ '$date': '2024-01-02T00:00:00Z' }",
            "{ '$numberLong': '99999999999' }",
            "{ '$minValue': true }",
            "BIN(1)"
        };

        // Replace BN nonexistent with valid BINARY test
        private static IEnumerable<string> GetExpressions()
        {
            foreach (var e in Expressions)
            {
                yield return e == "BIN(1)" ? "BINARY('0102')" : e;
            }
        }

        private static LiteDB.BsonDocument SampleDoc() => new LiteDB.BsonDocument
        {
            ["_id"] = 1,
            ["Name"] = "Tom",
            ["Age"] = 25,
            ["Score"] = 3.14159,
            ["Active"] = true,
            ["CreatedAt"] = new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc),
            ["Tags"] = new LiteDB.BsonArray { "dev", "net", "dev" },
            ["Numbers"] = new LiteDB.BsonArray { 3, 1, 4, 1, 5 },
            ["Address"] = new LiteDB.BsonDocument { ["City"] = "Paris", ["Zip"] = "75000" },
            ["Items"] = new LiteDB.BsonArray
            {
                new LiteDB.BsonDocument { ["Name"] = "a", ["Price"] = 5, ["Qty"] = 2 },
                new LiteDB.BsonDocument { ["Name"] = "b", ["Price"] = 20, ["Qty"] = 3 },
                new LiteDB.BsonDocument { ["Name"] = "c", ["Price"] = 12, ["Qty"] = 1 }
            }
        };

        private static PicoDB.BsonValue ToAotValue(LiteDB.BsonValue v)
        {
            if (v == null || v.IsNull) return PicoDB.BsonValue.Null;
            switch (v.Type)
            {
                case LiteDB.BsonType.Int32: return new PicoDB.BsonValue(v.AsInt32);
                case LiteDB.BsonType.Int64: return new PicoDB.BsonValue(v.AsInt64);
                case LiteDB.BsonType.Double: return new PicoDB.BsonValue(v.AsDouble);
                case LiteDB.BsonType.Decimal: return new PicoDB.BsonValue(v.AsDecimal);
                case LiteDB.BsonType.Boolean: return new PicoDB.BsonValue(v.AsBoolean);
                case LiteDB.BsonType.String: return new PicoDB.BsonValue(v.AsString);
                case LiteDB.BsonType.DateTime: return new PicoDB.BsonValue(v.AsDateTime);
                case LiteDB.BsonType.Guid: return new PicoDB.BsonValue(v.AsGuid);
                case LiteDB.BsonType.ObjectId: return new PicoDB.BsonValue(v.AsObjectId);
                case LiteDB.BsonType.Binary: return new PicoDB.BsonValue(v.AsBinary);
                case LiteDB.BsonType.Array:
                    var arr = new PicoDB.BsonArray();
                    foreach (var item in v.AsArray) arr.Add(ToAotValue(item));
                    return arr;
                case LiteDB.BsonType.Document:
                    var doc = new PicoDB.BsonDocument();
                    foreach (var el in v.AsDocument.GetElements()) doc[el.Key] = ToAotValue(el.Value);
                    return doc;
            }
            return PicoDB.BsonValue.Null;
        }

        // PicoDB renamed the engine exception type (LiteException -> PicoException); compare by role, not by literal CLR name.
        private static string ExceptionName(Exception ex)
        {
            var name = ex.GetType().Name;
            return name == "PicoException" ? "LiteException" : name;
        }

        private static string Normalize(LiteDB.BsonValue v)
        {
            if (v == null || v.IsNull) return "null";
            if (v.IsDateTime) return v.AsDateTime.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
            if (v.IsDouble) return v.AsDouble.ToString("0.#####", System.Globalization.CultureInfo.InvariantCulture);
            if (v.IsDecimal) return v.AsDecimal.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (v.IsArray) return "[" + string.Join(",", v.AsArray.Select(Normalize)) + "]";
            if (v.IsDocument) return "{" + string.Join(",", v.AsDocument.GetElements().Select(e => e.Key + ":" + Normalize(e.Value))) + "}";
            if (v.IsGuid) return v.AsGuid.ToString("D");
            if (v.IsBinary) return Convert.ToBase64String(v.AsBinary);
            return v.ToString();
        }

        private static string NormalizeAot(PicoDB.BsonValue v)
        {
            if (v == null || v.IsNull) return "null";
            if (v.IsDateTime) return v.AsDateTime.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
            if (v.IsDouble) return v.AsDouble.ToString("0.#####", System.Globalization.CultureInfo.InvariantCulture);
            if (v.IsDecimal) return v.AsDecimal.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (v.IsArray) return "[" + string.Join(",", v.AsArray.Select(NormalizeAot)) + "]";
            if (v.IsDocument) return "{" + string.Join(",", v.AsDocument.GetElements().Select(e => e.Key + ":" + NormalizeAot(e.Value))) + "}";
            if (v.IsGuid) return v.AsGuid.ToString("D");
            if (v.IsBinary) return Convert.ToBase64String(v.AsBinary);
            return v.ToString();
        }

        [Fact]
        public void Differential_Scalar_And_Multi_Expressions_Match_Upstream()
        {
            var upDoc = SampleDoc();
            var aotDoc = (PicoDB.BsonDocument)ToAotValue(upDoc);
            var mismatches = new List<string>();
            int checkedCount = 0;

            foreach (var src in GetExpressions())
            {
                string expected, actual, expectedSource = null, actualSource = null;
                bool expectedScalar = true, actualScalar = true;

                try
                {
                    var e = LiteDB.BsonExpression.Create(src);
                    expectedScalar = e.IsScalar;
                    expectedSource = e.Source;
                    var r = e.IsScalar
                        ? (IEnumerable<LiteDB.BsonValue>)new[] { e.ExecuteScalar(upDoc, LiteDB.Collation.Binary) }
                        : e.Execute(upDoc, LiteDB.Collation.Binary);
                    expected = string.Join("|", r.Select(Normalize));
                }
                catch (Exception ex)
                {
                    expected = "EX:" + ExceptionName(ex);
                }

                try
                {
                    var e = PicoDB.BsonExpression.Create(src);
                    actualScalar = e.IsScalar;
                    actualSource = e.Source;
                    var r = e.IsScalar
                        ? (IEnumerable<PicoDB.BsonValue>)new[] { e.ExecuteScalar(aotDoc, PicoDB.Collation.Binary) }
                        : e.Execute(aotDoc, PicoDB.Collation.Binary);
                    actual = string.Join("|", r.Select(NormalizeAot));
                }
                catch (Exception ex)
                {
                    actual = "EX:" + ExceptionName(ex);
                }

                checkedCount++;
                if (expected != actual || expectedScalar != actualScalar || (expected != null && expected.StartsWith("EX:") == false && expectedSource != actualSource))
                {
                    mismatches.Add($"`{src}`\n  UP : scalar={expectedScalar} source={expectedSource} -> {expected}\n  AOT: scalar={actualScalar} source={actualSource} -> {actual}");
                }
            }

            Assert.True(checkedCount >= 100);
            Assert.True(mismatches.Count == 0, $"Found {mismatches.Count} mismatches:\n" + string.Join("\n", mismatches));
        }

        [Fact]
        public void Differential_Randomized_Predicates_Against_Upstream_Index_And_Filters()
        {
            using var upDb = new LiteDB.LiteDatabase(":memory:");
            var upCol = upDb.GetCollection("users");
            using var aotDb = new PicoDB.PicoDatabase(":memory:");
            var aotCol = aotDb.GetCollection("users");

            var rng = new Random(42);
            var upDocs = new List<LiteDB.BsonDocument>();
            var aotDocs = new List<PicoDB.BsonDocument>();

            for (int i = 1; i <= 200; i++)
            {
                var u = new LiteDB.BsonDocument
                {
                    ["_id"] = i,
                    ["Name"] = "User" + (i % 20).ToString("D2"),
                    ["Age"] = rng.Next(15, 70),
                    ["Score"] = Math.Round(rng.NextDouble() * 100, 2),
                    ["Active"] = rng.Next(0, 2) == 1,
                    ["Tags"] = new LiteDB.BsonArray { "tag" + (i % 5), "group" + (i % 3) }
                };
                upDocs.Add(u);
                aotDocs.Add((PicoDB.BsonDocument)ToAotValue(u));
            }

            upCol.Insert(upDocs);
            aotCol.Insert(aotDocs);
            upCol.EnsureIndex("$.Age");
            aotCol.EnsureIndex("idx_age", "$.Age");
            upCol.EnsureIndex("$.Name");
            aotCol.EnsureIndex("idx_name", "$.Name");

            var predicates = new List<string>
            {
                "Age > 30 AND Age < 50",
                "Age = 25",
                "Age BETWEEN 20 AND 35",
                "Name LIKE 'User0%'",
                "Tags ANY = 'tag2'",
                "Tags ALL = 'tag1'",
                "Age IN [20, 22, 25]",
                "Active = true AND Score >= 50",
                "Score > 80 OR Age > 65",
                "Age NOT IN [25, 30]",
                "Name = 'User10'"
            };
            // Adjust predicate syntax to valid upstream syntax (field names without $. allowed)
            predicates.Remove("Age NOT IN [25, 30]");
            predicates.Add("Name != 'User10'");

            foreach (var p in predicates)
            {
                var upRes = upCol.Find(LiteDB.BsonExpression.Create(p)).Select(d => Normalize(d)).ToList();
                var aotRes = aotCol.Find(new PicoDB.PicoQuery(PicoDB.BsonExpression.Create(p))).Select(NormalizeAot).ToList();

                // R3-R7: no ORDER BY in these predicates, so the engine makes no ordering promise (index walk order
                // depends on the shared skip-list level randomizer). Weakening the assertion is compensated by
                // asserting COUNT and the SORTED sequence separately, so duplicates or dropped rows still fail.
                Assert.True(upRes.Count == aotRes.Count,
                    $"Row count mismatch for `{p}`: upstream={upRes.Count} aot={aotRes.Count}");
                var upSorted = upRes.OrderBy(x => x, StringComparer.Ordinal).ToList();
                var aotSorted = aotRes.OrderBy(x => x, StringComparer.Ordinal).ToList();
                Assert.True(upSorted.SequenceEqual(aotSorted),
                    $"Sorted content mismatch for `{p}`: upstream=[{string.Join("|", upSorted)}] aot=[{string.Join("|", aotSorted)}]");
            }

            // R3-R7: ORDER BY scenarios stay STRICT - the engine must return the exact upstream sequence.
            // OrderBy + skip/take via predicate builder
            var orderedAot = aotCol.Find(PicoDB.Query.Gt("$.Age", 25).OrderBy("$._id"), skip: 3, take: 10).ToList();
            var orderedUp = upDb.Execute("SELECT $ FROM users WHERE $.Age > 25 ORDER BY $._id LIMIT 10 OFFSET 3");
            var uIds = LiteDB.BsonDataReaderExtensions.ToList(orderedUp).Select(d => d["_id"].AsInt32).ToList();
            var aIds = orderedAot.Select(d => Convert.ToInt32(d["_id"].RawValue)).ToList();
            Assert.True(uIds.SequenceEqual(aIds), $"ORDER BY $._id strict sequence differs: UP=[{string.Join(",", uIds)}] AOT=[{string.Join(",", aIds)}]");

            // ORDER BY a non-key, non-unique field (stable tie-break must match upstream)
            var orderedAot2 = aotCol.Find(new PicoDB.PicoQuery(PicoDB.BsonExpression.Create("$.Age > 20")).OrderBy("$.Age"), skip: 0, take: 25).ToList();
            var orderedUp2 = upDb.Execute("SELECT $ FROM users WHERE $.Age > 20 ORDER BY $.Age LIMIT 25 OFFSET 0");
            var uAges = LiteDB.BsonDataReaderExtensions.ToList(orderedUp2).Select(d => d["Age"].AsInt32).ToList();
            var aAges = orderedAot2.Select(d => Convert.ToInt32(d["Age"].RawValue)).ToList();
            Assert.True(uAges.SequenceEqual(aAges), $"ORDER BY $.Age strict sequence differs: UP=[{string.Join(",", uAges)}] AOT=[{string.Join(",", aAges)}]");

            // ORDER BY with Take(0): both engines must return no rows
            Assert.Empty(aotCol.Find(new PicoDB.PicoQuery(PicoDB.BsonExpression.Create("$.Age > 20")).OrderBy("$._id")).Take(0).ToList());
            Assert.Empty(LiteDB.BsonDataReaderExtensions.ToList(upDb.Execute("SELECT $ FROM users WHERE $.Age > 20 ORDER BY $._id LIMIT 0")));

            // unordered BsonOnly paging: same contents regardless of walk order (count + sorted sequence)
            var bsonUnordered = aotCol.Find(new PicoDB.PicoQuery(PicoDB.BsonExpression.Create("$.Age > 20")), null, false, null, null)
                .Select(NormalizeAot).ToList();
            var upUnordered = LiteDB.BsonDataReaderExtensions.ToList(upDb.Execute("SELECT $ FROM users WHERE $.Age > 20")).Select(Normalize).ToList();
            Assert.Equal(upUnordered.Count, bsonUnordered.Count);
            Assert.True(upUnordered.OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(bsonUnordered.OrderBy(x => x, StringComparer.Ordinal)),
                "unordered BsonOnly result content differs from upstream");
        }
    }
}
