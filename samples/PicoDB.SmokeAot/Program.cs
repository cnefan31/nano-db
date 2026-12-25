using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using PicoDB;

namespace PicoDB.SmokeAot
{
    public enum Role
    {
        Guest = 0,
        Admin = 1
    }

    public sealed class Address
    {
        public string City { get; set; } = "";
        public string Zip { get; set; } = "";
    }

    [Entity("users")]
    [Index("Age")]
    [Index("Name")]
    [Index("Role")]
    public partial class User
    {
        [Id] public int Id { get; set; }
        public string Name { get; set; } = "";
        public int Age { get; set; }
        public DateTime CreatedAt { get; set; }
        public Role Role { get; set; }
        public int? Score { get; set; }
        public string[]? Tags { get; set; }
        public List<string> TagsList { get; set; } = new();
        public Dictionary<string, string> Extra { get; set; } = new();
        public Address Address { get; set; } = new();
        [Field("owner_type")] public string OwnerType { get; set; } = "user";
        [Ignore] public string? RuntimeCache { get; set; }
    }

    public static class Program
    {
        public static int Main(string[] args)
        {
            var dbPath = Path.Combine(Path.GetTempPath(), "litdb-aot-smoke-" + Guid.NewGuid().ToString("N") + ".db");
            Console.WriteLine($"[SmokeAOT] RuntimeFeature.IsDynamicCodeSupported={System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported}");
            try
            {
                RunCrudAndQueries(dbPath);
                RunTransactions(dbPath);
                RunFileStorage(dbPath);
                RunExplicitRelations(dbPath);
                RunMigration(dbPath);
                Console.WriteLine("SMOKE_AOT_PASS");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("SMOKE_AOT_FAIL: " + ex);
                return 1;
            }
            finally
            {
                try { if (File.Exists(dbPath)) File.Delete(dbPath); } catch { }
            }
        }

        private static void RunCrudAndQueries(string dbPath)
        {
            using var db = new PicoDatabase(dbPath);
            var users = db.Collection(UserSchema.Instance);
            Assert(users.Schema.Collection == "users", "schema collection name");
            Assert(UserFields.Age == "Age", "field constant");

            var u1 = new User { Name = "Tom", Age = 20, CreatedAt = DateTime.UtcNow, Role = Role.Admin, Tags = new[] { "dev", "aot" }, Extra = new Dictionary<string, string> { ["k"] = "v" }, Address = new Address { City = "Shanghai" }, Score = null };
            var u2 = new User { Name = "Alice", Age = 17, CreatedAt = DateTime.UtcNow.AddDays(-1), Role = Role.Guest, Tags = new[] { "ops" }, Address = new Address { City = "Beijing" } };
            var u3 = new User { Name = "Bob", Age = 35, CreatedAt = DateTime.UtcNow.AddDays(-2), Tags = new[] { "dev" }, Score = 99 };

            var id1 = users.Insert(u1);
            Assert(id1.IsInt32 && id1.AsInt32 > 0 && u1.Id == id1.AsInt32, "auto-id written back to init Id");
            users.Insert(new[] { u2, u3 });

            var byId = users.FindById(u1.Id);
            Assert(byId != null && byId.Name == "Tom" && byId.Role == Role.Admin && byId.Tags != null && byId.Tags.Length == 2 && byId.Address.City == "Shanghai" && byId.Score == null, "point get round-trip");

            // Tier-1 string query
            var stringMatches = users.Find("$.Age > 18").ToList();
            Assert(stringMatches.Count == 2, "string predicate count");

            // Tier-2 predicate builder + pagination
            var tier2 = users.Find(Query.Gt(UserFields.Age, 18)).OrderBy(UserFields.Name).Skip(0).Take(10).ToList();
            Assert(tier2.Count == 2 && tier2[0].Name == "Bob" && tier2[1].Name == "Tom", "tier2 orderby names");

            // issue #1: tier-2 field arguments accept the C# property name as well as the BSON name
            // (EntitySchema.FieldMap translates OwnerType -> owner_type), and OrderBy does the same.
            // This is exactly what PICODB011 warns about (use UserFields.OwnerType instead), so the
            // warning is suppressed for these deliberate calls.
#pragma warning disable PICODB011
            Assert(UserFields.OwnerType == "owner_type", "renamed field constant");
            Assert(users.Find(Query.Eq("OwnerType", "user")).Count() == 3, "tier2 property-name field");
            Assert(users.Find(Query.Eq("owner_type", "user")).Count() == 3, "tier2 bson-name field");
            Assert(users.Find(Query.Eq("OwnerType", "user").And(Query.Gt("Age", 18))).Count() == 2, "tier2 combined");
            Assert(users.Find(Query.Eq("OwnerType", "user")).OrderBy("OwnerType").Count() == 3, "tier2 orderby property name");
            Assert(users.Find("$.owner_type = 'user'").Count() == 3, "tier1 bson name still matches");
            Assert(users.Find("$.OwnerType = 'user'").Count() == 0, "tier1 keeps pure bson semantics");
#pragma warning restore PICODB011

            // Built-in functions via AST static dispatch
            var upper = users.Find("UPPER($.Name) = 'TOM'").ToList();
            Assert(upper.Count == 1 && upper[0].Age == 20, "UPPER AST function");
            var between = users.Find("$.Age BETWEEN 18 AND 25 AND $.Role = 1").ToList();
            Assert(between.Count == 1 && between[0].Name == "Tom", "BETWEEN enum filter");

            // Index ensure + update + upsert + delete
            Assert(users.EnsureIndex("idx_extra_city", "$.Address.City", false), "ensure nested index");
            u2.Age = 18;
            Assert(users.Update(u2), "update");
            Assert(users.Find(Query.Eq(UserFields.Age, 18)).ToList().Count == 1, "index query after update");
            var u4 = new User { Id = 1000, Name = "Upserted", Age = 50 };
            users.Upsert(u4);
            Assert(users.FindById(1000)!.Name == "Upserted", "upsert explicit id");
            Assert(users.Delete(999999) == false, "delete non-existing int is false");
            Assert(users.Delete(u4.Id), "delete by int id");
            Console.WriteLine($"[SmokeAOT] CRUD/Queries OK (count={users.Count()})");
        }

        private static void RunTransactions(string dbPath)
        {
            using var db = new PicoDatabase(dbPath);
            var users = db.Collection(UserSchema.Instance, "tx_users");
            Assert(db.BeginTrans(), "begin trans");
            users.Insert(new User { Name = "Tx1", Age = 1 });
            users.Insert(new User { Name = "Tx2", Age = 2 });
            Assert(db.Commit(), "commit");
            Assert(users.Count() == 2, "committed rows");

            db.BeginTrans();
            users.Insert(new User { Name = "RollbackMe", Age = 3 });
            Assert(db.Rollback(), "rollback");
            Assert(users.Count() == 2, "rolled back row not persisted");
            Console.WriteLine("[SmokeAOT] Transactions OK");
        }

        private static void RunFileStorage(string dbPath)
        {
            using var db = new PicoDatabase(dbPath);
            var fs = db.FileStorage();
            var payload = new byte[300_000];
            new Random(123).NextBytes(payload);
            using var ms = new MemoryStream(payload);
            var uploaded = fs.Upload("notes.bin", ms, new BsonDocument { ["tag"] = "smoke" });
            Assert(uploaded.Chunks == 2 && uploaded.Length == 300_000, "chunk count and length");
            var readBack = fs.ReadAllBytes("notes.bin");
            Assert(readBack.SequenceEqual(payload), "file bytes identical");
            Assert(fs.Delete("notes.bin"), "delete file");
            Assert(fs.ReadAllBytes("notes.bin").Length == 0, "chunks deleted");
            Console.WriteLine("[SmokeAOT] FileStorage OK");
        }

        private static void RunExplicitRelations(string dbPath)
        {
            using var db = new PicoDatabase(dbPath);
            var users = db.Collection(UserSchema.Instance, "rel_users");
            users.Insert(new User { Name = "Parent1", Age = 40 });
            var p = users.Find(Query.Eq(UserFields.Name, "Parent1")).First();
            var pairs = users.LoadRelated(new[] { p }, x => x.Id);
            Assert(pairs.Count == 1 && pairs[0].Child.Id == p.Id, "explicit relation batch lookup");
            Console.WriteLine("[SmokeAOT] Explicit relations OK");
        }

        private static void RunMigration(string dbPath)
        {
            using var db = new PicoDatabase(dbPath);
            var migrated = false;
            var m = new DelegateSchemaMigration("users", 0, 1, d =>
            {
                migrated = true;
                d.GetCollection("users");
            });
            db.Migrate(UserSchema.Instance, new[] { m });
            Assert(migrated, "migration hook ran");
            // Second run should be a no-op because schema version recorded
            migrated = false;
            db.Migrate(UserSchema.Instance, new[] { new DelegateSchemaMigration("users", 0, 1, _ => migrated = true) });
            Assert(!migrated, "migration idempotent via version record");
            Console.WriteLine("[SmokeAOT] Schema migration OK");
        }

        private static void Assert(bool cond, string message)
        {
            if (!cond) throw new InvalidOperationException("Assertion failed: " + message);
        }
    }
}
