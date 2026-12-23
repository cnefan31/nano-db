using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteDB.AOT;
using LiteDB.AOT.Engine;

namespace LiteDB.AOT.CrashRecovery
{
    internal sealed class TestDatabaseScope : IDisposable
    {
        public string DirectoryPath { get; }
        public string DbPath { get; }

        // LiteDB v5 log naming: <name-without-ext>-log<ext>
        public string LogPath =>
            Path.Combine(
                Path.GetDirectoryName(DbPath)!,
                Path.GetFileNameWithoutExtension(DbPath) + "-log" + Path.GetExtension(DbPath));

        public TestDatabaseScope(string label)
        {
            DirectoryPath = Path.Combine(
                Path.GetTempPath(),
                "litedb-aot-crash-" + label + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(DirectoryPath);
            DbPath = Path.Combine(DirectoryPath, "test.db");
        }

        public string GetArtifactPath(string name) => Path.Combine(DirectoryPath, name);

        public void Dispose()
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    if (Directory.Exists(DirectoryPath))
                    {
                        Directory.Delete(DirectoryPath, recursive: true);
                    }
                    return;
                }
                catch (IOException)
                {
                    System.Threading.Thread.Sleep(50 * (attempt + 1));
                }
                catch (UnauthorizedAccessException)
                {
                    System.Threading.Thread.Sleep(50 * (attempt + 1));
                }
            }
        }

        public static List<BsonDocument> ReadAllDocuments(ILiteEngine engine, string collection)
        {
            var result = new List<BsonDocument>();
            using (var reader = engine.Query(collection, new global::LiteDB.AOT.Query { Select = "$" }))
            {
                while (reader.Read())
                {
                    result.Add(reader.Current.AsDocument);
                }
            }
            return result;
        }

        public static Dictionary<int, BsonDocument> ReadByIntId(ILiteEngine engine, string collection)
        {
            return ReadAllDocuments(engine, collection)
                .ToDictionary(d => d["_id"].AsInt32);
        }
    }
}
