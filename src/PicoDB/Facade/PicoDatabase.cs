using System;
using System.Collections.Generic;
using PicoDB.Engine;

namespace PicoDB
{
    /// <summary>
    /// AOT-friendly database facade over PicoEngine. Only BsonDocument crosses the storage boundary.
    /// </summary>
    public sealed class PicoDatabase : IDisposable
    {
        private readonly IPicoEngine _engine;
        private bool _disposed;

        public PicoDatabase(string filename, string? password = null, Collation? collation = null)
        {
            if (string.IsNullOrWhiteSpace(filename)) throw new ArgumentNullException(nameof(filename));
            _engine = new PicoEngine(new EngineSettings
            {
                Filename = filename,
                Password = password,
                Collation = collation
            });
        }

        public PicoDatabase(EngineSettings settings)
        {
            _engine = new PicoEngine(settings ?? throw new ArgumentNullException(nameof(settings)));
        }

        public PicoDatabase(IPicoEngine engine)
        {
            _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        }

        /// <summary>Underlying BSON engine for advanced scenarios (IPicoEngine).</summary>
        public IPicoEngine Engine => _engine;

        public PicoCollection<T> Collection<T>(EntitySchema<T> schema) where T : class
        {
            if (schema == null) throw new ArgumentNullException(nameof(schema));
            var col = new PicoCollection<T>(_engine, schema);
            foreach (var ix in schema.Indexes)
            {
                col.EnsureIndex(ix.Name, ix.Expression, ix.Unique);
            }
            return col;
        }

        public PicoCollection<T> Collection<T>(EntitySchema<T> schema, string collectionName) where T : class
        {
            if (schema == null) throw new ArgumentNullException(nameof(schema));
            var col = new PicoCollection<T>(_engine, schema, collectionName);
            foreach (var ix in schema.Indexes)
            {
                col.EnsureIndex(ix.Name, ix.Expression, ix.Unique);
            }
            return col;
        }

        /// <summary>Raw BSON collection access (for BsonOnly comparison harness or dynamic-free document manipulation).</summary>
        public PicoBsonCollection GetCollection(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentNullException(nameof(name));
            return new PicoBsonCollection(_engine, name);
        }

        public PicoFileStorage FileStorage(string filesCollection = "_files", string chunksCollection = "_chunks") =>
            new PicoFileStorage(_engine, filesCollection, chunksCollection);

        public bool BeginTrans() => _engine.BeginTrans();
        public bool Commit() => _engine.Commit();
        public bool Rollback() => _engine.Rollback();

        public int Checkpoint() => _engine.Checkpoint();

        public bool EnsureIndex(string collection, string name, string expression, bool unique = false) =>
            _engine.EnsureIndex(collection, name, BsonExpression.Create(expression), unique);

        public bool DropIndex(string collection, string name) => _engine.DropIndex(collection, name);

        public IEnumerable<string> GetCollectionNames() => (_engine as PicoEngine)?.GetCollectionNames() ?? Array.Empty<string>();

        public bool DropCollection(string name) => _engine.DropCollection(name);

        /// <summary>
        /// Runs schema migration hooks if the stored schema version in _picodb_schema is behind entity.Version.
        /// Hooks receive the database facade to execute idempotent transforms in a transaction.
        /// </summary>
        public void Migrate<T>(EntitySchema<T> schema, IEnumerable<ISchemaMigration> migrations = null) where T : class
        {
            if (schema == null) throw new ArgumentNullException(nameof(schema));
            var state = GetCollection("_picodb_schema");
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
            if (_disposed) throw new ObjectDisposedException(nameof(PicoDatabase));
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
        void Apply(PicoDatabase db);
    }

    public sealed class DelegateSchemaMigration : ISchemaMigration
    {
        private readonly Action<PicoDatabase> _apply;
        public string EntityCollection { get; }
        public int FromVersion { get; }
        public int ToVersion { get; }

        public DelegateSchemaMigration(string collection, int fromVersion, int toVersion, Action<PicoDatabase> apply)
        {
            EntityCollection = collection;
            FromVersion = fromVersion;
            ToVersion = toVersion;
            _apply = apply;
        }

        public void Apply(PicoDatabase db) => _apply(db);
    }
}
