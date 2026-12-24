using System;
using System.Collections.Generic;
using LiteDB.AOT.Engine;

namespace LiteDB.AOT
{
    /// <summary>
    /// AOT-friendly database facade over LiteEngine. Only BsonDocument crosses the storage boundary.
    /// </summary>
    public sealed class NanoDatabase : IDisposable
    {
        private readonly ILiteEngine _engine;
        private bool _disposed;

        public NanoDatabase(string filename, string? password = null, Collation? collation = null)
        {
            if (string.IsNullOrWhiteSpace(filename)) throw new ArgumentNullException(nameof(filename));
            _engine = new LiteEngine(new EngineSettings
            {
                Filename = filename,
                Password = password,
                Collation = collation
            });
        }

        public NanoDatabase(EngineSettings settings)
        {
            _engine = new LiteEngine(settings ?? throw new ArgumentNullException(nameof(settings)));
        }

        public NanoDatabase(ILiteEngine engine)
        {
            _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        }

        /// <summary>Underlying BSON engine for advanced scenarios (ILiteEngine).</summary>
        public ILiteEngine Engine => _engine;

        public NanoCollection<T> Collection<T>(EntitySchema<T> schema) where T : class
        {
            if (schema == null) throw new ArgumentNullException(nameof(schema));
            var col = new NanoCollection<T>(_engine, schema);
            foreach (var ix in schema.Indexes)
            {
                col.EnsureIndex(ix.Name, ix.Expression, ix.Unique);
            }
            return col;
        }

        public NanoCollection<T> Collection<T>(EntitySchema<T> schema, string collectionName) where T : class
        {
            if (schema == null) throw new ArgumentNullException(nameof(schema));
            var col = new NanoCollection<T>(_engine, schema, collectionName);
            foreach (var ix in schema.Indexes)
            {
                col.EnsureIndex(ix.Name, ix.Expression, ix.Unique);
            }
            return col;
        }

        /// <summary>Raw BSON collection access (for BsonOnly comparison harness or dynamic-free document manipulation).</summary>
        public NanoBsonCollection GetCollection(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentNullException(nameof(name));
            return new NanoBsonCollection(_engine, name);
        }

        public NanoFileStorage FileStorage(string filesCollection = "_files", string chunksCollection = "_chunks") =>
            new NanoFileStorage(_engine, filesCollection, chunksCollection);

        public bool BeginTrans() => _engine.BeginTrans();
        public bool Commit() => _engine.Commit();
        public bool Rollback() => _engine.Rollback();

        public int Checkpoint() => _engine.Checkpoint();

        public bool EnsureIndex(string collection, string name, string expression, bool unique = false) =>
            _engine.EnsureIndex(collection, name, BsonExpression.Create(expression), unique);

        public bool DropIndex(string collection, string name) => _engine.DropIndex(collection, name);

        public IEnumerable<string> GetCollectionNames() => (_engine as LiteEngine)?.GetCollectionNames() ?? Array.Empty<string>();

        public bool DropCollection(string name) => _engine.DropCollection(name);

        /// <summary>
        /// Runs schema migration hooks if the stored schema version in _nanodb_schema is behind entity.Version.
        /// Hooks receive the database facade to execute idempotent transforms in a transaction.
        /// </summary>
        public void Migrate<T>(EntitySchema<T> schema, IEnumerable<ISchemaMigration> migrations = null) where T : class
        {
            if (schema == null) throw new ArgumentNullException(nameof(schema));
            var state = GetCollection("_nanodb_schema");
            BsonValue id = schema.Collection;
            var doc = state.FindById(id);
            var current = doc != null && doc.TryGetValue("version", out var v) && v.IsNumber ? v.AsInt32 : 0;

            if (current >= schema.Version) return;

            BeginTrans();
            try
            {
                if (migrations != null)
                {
                    foreach (var m in migrations)
                    {
                        if (m.EntityCollection == schema.Collection && m.FromVersion == current)
                        {
                            m.Apply(this);
                            current = m.ToVersion;
                            state.Upsert(new BsonDocument { ["_id"] = id, ["version"] = current });
                        }
                    }
                }

                if (current < schema.Version)
                {
                    state.Upsert(new BsonDocument { ["_id"] = id, ["version"] = schema.Version });
                }

                Commit();
            }
            catch
            {
                Rollback();
                throw;
            }
        }

        private void ThrowIfDisposed()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(NanoDatabase));
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _engine.Dispose();
        }
    }

    public interface ISchemaMigration
    {
        string EntityCollection { get; }
        int FromVersion { get; }
        int ToVersion { get; }
        void Apply(NanoDatabase db);
    }

    public sealed class DelegateSchemaMigration : ISchemaMigration
    {
        private readonly Action<NanoDatabase> _apply;
        public string EntityCollection { get; }
        public int FromVersion { get; }
        public int ToVersion { get; }

        public DelegateSchemaMigration(string collection, int fromVersion, int toVersion, Action<NanoDatabase> apply)
        {
            EntityCollection = collection;
            FromVersion = fromVersion;
            ToVersion = toVersion;
            _apply = apply;
        }

        public void Apply(NanoDatabase db) => _apply(db);
    }
}
