#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using PicoDB;
using Xunit;

namespace PicoDB.Tests
{
    // ---- R3-R4: nullability contract for a Nullable=enable consumer ------------------------------
    // Everything in this file is compiled with nullable reference types ENABLED, so "string" is a
    // non-nullable annotation and "string?" is a nullable one. Oblivious (NRT-disabled) members are
    // covered by ReviewRegressionTests / Review3ContractTests and keep the "missing => null" behaviour.

    public partial class NrtChild
    {
        public string Label { get; set; } = "";
        public int Value { get; set; }
    }

    [Entity("nrt_hosts")]
    public partial class NrtHost
    {
        [Id] public int Id { get; set; }

        // non-nullable reference members: never null after a read
        public string Name { get; set; } = "";
        public string? NickName { get; set; }
        public NrtChild Child { get; set; } = new NrtChild();
        public List<string> Tags { get; set; } = new List<string>();
        public int[] Numbers { get; set; } = Array.Empty<int>();
        public Dictionary<string, string> Map { get; set; } = new Dictionary<string, string>();
        public byte[] Blob { get; set; } = Array.Empty<byte>();
        public string? MaybeName { get; set; }
    }

    public class NullableContractTests
    {
        [Fact]
        public void NonNullable_And_Nullable_String_Members_Behave_Differently_On_A_Missing_Field()
        {
            using var db = new PicoDatabase(":memory:");
            var bson = db.GetCollection("nrt_hosts");
            bson.Insert(new BsonDocument { ["_id"] = 1 });          // nothing stored at all

            var loaded = db.Collection(NrtHostSchema.Instance).FindById(1)!;
            Assert.NotNull(loaded);

            // R3-R4 policy A: non-nullable members fall back to "" / empty collection / new instance ...
            Assert.Equal("", loaded.Name);
            Assert.NotNull(loaded.Child);
            Assert.NotNull(loaded.Tags);
            Assert.Empty(loaded.Tags);
            Assert.NotNull(loaded.Numbers);
            Assert.Empty(loaded.Numbers);
            Assert.NotNull(loaded.Map);
            Assert.Empty(loaded.Map);
            Assert.NotNull(loaded.Blob);
            Assert.Empty(loaded.Blob);

            // ... while nullable members still read back as null
            Assert.Null(loaded.NickName);
            Assert.Null(loaded.MaybeName);
        }

        [Fact]
        public void Explicit_Null_And_Empty_Values_Round_Trip_For_Nullable_Enabled_Entities()
        {
            using var db = new PicoDatabase(":memory:");
            var col = db.Collection(NrtHostSchema.Instance);
            col.Insert(new NrtHost { Name = "", NickName = null, Tags = new List<string>(), Numbers = Array.Empty<int>(), Map = new Dictionary<string, string>(), Blob = Array.Empty<byte>() });
            col.Insert(new NrtHost { Name = "x", NickName = "nick", Tags = new List<string> { "a" }, Numbers = new[] { 1, 2 }, Map = new Dictionary<string, string> { ["k"] = "v" }, Blob = new byte[] { 7, 8 } });

            var first = col.FindById(1)!;
            Assert.Equal("", first.Name);
            Assert.Null(first.NickName);
            Assert.Empty(first.Tags);
            Assert.Empty(first.Numbers);
            Assert.Empty(first.Map);
            Assert.Empty(first.Blob);

            var second = col.FindById(2)!;
            Assert.Equal("x", second.Name);
            Assert.Equal("nick", second.NickName);
            Assert.Equal(new[] { "a" }, second.Tags);
            Assert.Equal(new[] { 1, 2 }, second.Numbers);
            Assert.Equal("v", second.Map["k"]);
            Assert.Equal(new byte[] { 7, 8 }, second.Blob);
        }

        [Fact]
        public void Wrong_Bson_Type_Also_Falls_Back_For_NonNullable_Members_And_Nulls_Nullable_Ones()
        {
            using var db = new PicoDatabase(":memory:");
            db.GetCollection("nrt_hosts").Insert(new BsonDocument
            {
                ["_id"] = 1,
                ["Name"] = 123,
                ["NickName"] = 123,
                ["Child"] = "nope",
                ["Tags"] = 5,
                ["Numbers"] = 5,
                ["Map"] = 5,
                ["Blob"] = 5
            });

            var loaded = db.Collection(NrtHostSchema.Instance).FindById(1)!;
            Assert.Equal("", loaded.Name);
            Assert.Null(loaded.NickName);
            Assert.NotNull(loaded.Child);
            Assert.Equal("", loaded.Child.Label);
            Assert.Empty(loaded.Tags);
            Assert.Empty(loaded.Numbers);
            Assert.Empty(loaded.Map);
            Assert.Empty(loaded.Blob);
        }

        [Fact]
        public void Nested_NonNullable_Child_Missing_Fields_Use_The_Same_Fallback()
        {
            using var db = new PicoDatabase(":memory:");
            db.GetCollection("nrt_hosts").Insert(new BsonDocument { ["_id"] = 1, ["Child"] = new BsonDocument() });

            var loaded = db.Collection(NrtHostSchema.Instance).FindById(1)!;
            Assert.NotNull(loaded.Child);
            Assert.Equal("", loaded.Child.Label);
            Assert.Equal(0, loaded.Child.Value);
        }

        [Fact]
        public void Nullable_Annotation_Is_Preserved_In_The_Generated_Code()
        {
            // the generated reader must not unconditionally apply `?? ""` to a `string?` member
            using var db = new PicoDatabase(":memory:");
            var col = db.Collection(NrtHostSchema.Instance);
            col.Insert(new NrtHost { Name = "a" });
            var loaded = col.FindById(1)!;
            Assert.Null(loaded.NickName);
        }
    }
}
