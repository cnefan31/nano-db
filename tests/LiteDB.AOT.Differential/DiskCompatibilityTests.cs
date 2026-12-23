using System;
using System.IO;
using System.Linq;
using LiteDB.AOT;
using Xunit;

namespace LiteDB.AOT.Differential
{
    public enum TestRole
    {
        Guest = 0,
        Admin = 1,
        SuperAdmin = 2
    }

    [Entity("users")]
    [Index("Age")]
    [Index("Name")]
    public partial class DiskUser
    {
        [Id] public int Id { get; set; }
        public string Name { get; set; } = "";
        public int Age { get; set; }
        public TestRole Role { get; set; }
        public int? OptionalAge { get; set; }
        public DateTime CreatedAt { get; set; }
        public System.Collections.Generic.List<string> Tags { get; set; } = new();
        public System.Collections.Generic.Dictionary<string, string> Labels { get; set; } = new();
        public DiskAddress Address { get; set; } = new();
        [Ignore] public string RuntimeOnly { get; set; } = "cache";
    }

    public partial class DiskAddress
    {
        public string City { get; set; } = "";
        public string Street { get; set; } = "";
    }

    public class DiskCompatibilityTests
    {
        [Fact]
        public void NanoDb_Reads_Upstream_LiteDb_Poco_File_And_Writes_Back()
        {
            var path = Path.Combine(Path.GetTempPath(), "nanodb-compat-" + Guid.NewGuid().ToString("N") + ".db");
            try
            {
                // 1. Write with upstream LiteDB reflection mapper
                using (var up = new global::LiteDB.LiteDatabase(path))
                {
                    var col = up.GetCollection<UpUser>("users");
                    col.EnsureIndex(x => x.Age);
                    for (int i = 1; i <= 50; i++)
                    {
                        col.Insert(new UpUser
                        {
                            Id = i,
                            Name = "User" + i,
                            Age = 18 + (i % 40),
                            Role = (TestRole)(i % 3),
                            OptionalAge = i % 2 == 0 ? (int?)null : i,
                            CreatedAt = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(i),
                            Tags = new System.Collections.Generic.List<string> { "t" + (i % 5) },
                            Labels = new System.Collections.Generic.Dictionary<string, string> { ["k"] = "v" + i },
                            Address = new UpAddress { City = "City" + (i % 10), Street = "S" + i }
                        });
                    }
                }

                // 2. Open with NanoDatabase (POCO via generated converter) and verify
                using (var db = new NanoDatabase(path))
                {
                    var users = db.Collection(DiskUserSchema.Instance);
                    Assert.Equal(50, (int)users.Count());
                    var u10 = users.FindById(10);
                    Assert.NotNull(u10);
                    Assert.Equal("User10", u10.Name);
                    Assert.Equal(TestRole.Guest, u10.Role);
                    Assert.Null(u10.OptionalAge);
                    Assert.Equal("City0", u10.Address.City);

                    // Predicate builder query + index
                    var adults = users.Find(LiteDB.AOT.Query.BetweenValues(DiskUserFields.Age, 20, 30)).ToList();
                    Assert.True(adults.Count > 0);

                    // Insert via NanoDB and update upstream doc via NanoDB
                    var inserted = users.Insert(new DiskUser { Name = "FromNano", Age = 77, Tags = new(), Labels = new(), Address = new() });
                    Assert.True(inserted.AsInt32 > 50);

                    var target = users.FindById(10);
                    target.Name = "UpdatedByNano";
                    Assert.True(users.Update(target));
                }

                // 3. Reopen with upstream LiteDB and confirm cross-compatibility of data & index format
                using (var up = new global::LiteDB.LiteDatabase(path))
                {
                    var col = up.GetCollection<UpUser>("users");
                    Assert.Equal("UpdatedByNano", col.FindById(10).Name);
                    var fromNano = col.FindOne("$.Name = 'FromNano'");
                    Assert.NotNull(fromNano);
                    Assert.Equal(77, fromNano.Age);
                }
            }
            finally
            {
                if (File.Exists(path)) File.Delete(path);
                var log = path + "-log";
                if (File.Exists(log)) File.Delete(log);
            }
        }

        private sealed class UpUser
        {
            [global::LiteDB.BsonId] public int Id { get; set; }
            public string Name { get; set; } = "";
            public int Age { get; set; }
            public TestRole Role { get; set; }
            public int? OptionalAge { get; set; }
            public DateTime CreatedAt { get; set; }
            public System.Collections.Generic.List<string> Tags { get; set; } = new();
            public System.Collections.Generic.Dictionary<string, string> Labels { get; set; } = new();
            public UpAddress Address { get; set; } = new();
        }

        private sealed class UpAddress
        {
            public string City { get; set; } = "";
            public string Street { get; set; } = "";
        }

        [Fact]
        public void Encrypted_Upstream_File_Can_Be_Opened_By_NanoDb()
        {
            var path = Path.Combine(Path.GetTempPath(), "nanodb-enc-" + Guid.NewGuid().ToString("N") + ".db");
            try
            {
                using (var up = new global::LiteDB.LiteDatabase("filename=" + path + ";password=Secret123"))
                {
                    var col = up.GetCollection("items");
                    col.Insert(new global::LiteDB.BsonDocument { ["_id"] = 1, ["Value"] = "secret-payload" });
                }

                using (var db = new NanoDatabase(path, password: "Secret123"))
                {
                    var col = db.GetCollection("items");
                    var doc = col.FindById(1);
                    Assert.NotNull(doc);
                    Assert.Equal("secret-payload", doc["Value"].AsString);
                    col.Insert(new LiteDB.AOT.BsonDocument { ["_id"] = 2, ["Value"] = "written-by-aot" });
                }

                using (var up = new global::LiteDB.LiteDatabase("filename=" + path + ";password=Secret123"))
                {
                    var doc = up.GetCollection("items").FindById(2);
                    Assert.Equal("written-by-aot", doc["Value"].AsString);
                }
            }
            finally
            {
                if (File.Exists(path)) File.Delete(path);
                var log = path + "-log";
                if (File.Exists(log)) File.Delete(log);
            }
        }
    }
}
