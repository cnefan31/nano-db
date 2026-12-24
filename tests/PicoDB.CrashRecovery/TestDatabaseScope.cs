using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using PicoDB;
using PicoDB.Engine;

namespace PicoDB.CrashRecovery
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

        public static List<BsonDocument> ReadAllDocuments(IPicoEngine engine, string collection)
        {
            var result = new List<BsonDocument>();
            using (var reader = engine.Query(collection, new global::PicoDB.Query { Select = "$" }))
            {
                while (reader.Read())
                {
                    result.Add(reader.Current.AsDocument);
                }
            }
            return result;
        }

        public static Dictionary<int, BsonDocument> ReadByIntId(IPicoEngine engine, string collection)
        {
            return ReadAllDocuments(engine, collection)
                .ToDictionary(d => d["_id"].AsInt32);
        }
    }
}
