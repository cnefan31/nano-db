using System;
using System.Collections.Generic;
using System.Linq;
using PicoDB.Engine;

namespace PicoDB
{
    /// <summary>
    /// Typed AOT collection wrapper over PicoEngine. Conversion is performed exclusively by generated IBsonConverter&lt;T&gt;.
    /// </summary>
    public sealed class PicoCollection<T> where T : class
    {
        private readonly IPicoEngine _engine;
        private readonly EntitySchema<T> _schema;
        private readonly string _name;

        internal PicoCollection(IPicoEngine engine, EntitySchema<T> schema, string name = null)
        {
            _engine = engine;
            _schema = schema;
            _name = name ?? schema.Collection;
        }

        public string Name => _name;
        public EntitySchema<T> Schema => _schema;

        public bool EnsureIndex(string name, string expression, bool unique = false) =>
            _engine.EnsureIndex(_name, name, BsonExpression.Create(expression), unique);

        public bool EnsureIndex(string field)
        {
            var path = TranslatePath(field);
            return EnsureIndex("idx_" + field, path, false);
        }
        public bool DropIndex(string name) => _engine.DropIndex(_name, name);

        #region Insert

        public BsonValue Insert(T entity)
        {
            if (entity == null) throw new ArgumentNullException(nameof(entity));
            var doc = ToDocument(entity);
            var removed = RemoveDefaultId(doc);

            _engine.Insert(_name, new[] { doc }, _schema.AutoId);
            var id = doc["_id"];

            if (removed)
            {
                ApplyId(entity, id);
            }
            return id;
        }

        public void Insert(BsonValue id, T entity)
        {
            if (id == null || id.IsNull) throw new ArgumentNullException(nameof(id));
            var doc = ToDocument(entity);
            doc["_id"] = id;
            _engine.Insert(_name, new[] { doc }, _schema.AutoId);
        }

        public int Insert(IEnumerable<T> entities)
        {
            if (entities == null) throw new ArgumentNullException(nameof(entities));
            var docs = new List<BsonDocument>();
            var targets = new List<(T Entity, BsonDocument Doc, bool AutoFilled)>();
            foreach (var e in entities)
            {
                var doc = ToDocument(e);
                var removed = RemoveDefaultId(doc);
                docs.Add(doc);
                targets.Add((e, doc, removed));
            }
            var count = _engine.Insert(_name, docs, _schema.AutoId);
            foreach (var (entity, doc, autoFilled) in targets)
            {
                if (autoFilled && doc.TryGetValue("_id", out var assigned) && assigned != null)
                {
                    ApplyId(entity, assigned);
                }
            }
            return count;
        }

        /// <summary>
        /// Inserts in batches inside one transaction: after each batch the generated ids are written back to
        /// the entities (like Insert(IEnumerable&lt;T&gt;)). When the caller already holds an explicit transaction
        /// (db.BeginTrans()) the outer transaction is reused and only the caller's Commit/Rollback decides the outcome
        /// (P1-2, same nesting rule as PicoEngine.AutoTransaction).
        /// </summary>
        public int InsertBulk(IEnumerable<T> entities, int batchSize = 1000)
        {
            if (entities == null) throw new ArgumentNullException(nameof(entities));
            if (batchSize < 1) throw new ArgumentOutOfRangeException(nameof(batchSize), "batchSize must be >= 1");
            var count = 0;
            var batch = new List<BsonDocument>(batchSize);
            var batchEntities = new List<(T Entity, BsonDocument Doc, bool AutoFilled)>(batchSize);

            var ownTransaction = _engine.BeginTrans();
            try
            {
                foreach (var e in entities)
                {
                    var doc = ToDocument(e);
                    var removed = RemoveDefaultId(doc);
                    batch.Add(doc);
                    batchEntities.Add((e, doc, removed));
                    if (batch.Count >= batchSize)
                    {
                        count += FlushBatch(batch, batchEntities);
                    }
                }
                if (batch.Count > 0) count += FlushBatch(batch, batchEntities);
                if (ownTransaction) _engine.Commit();
            }
            catch
            {
                if (ownTransaction) _engine.Rollback();
                throw;
            }
            return count;
        }

        private int FlushBatch(List<BsonDocument> batch, List<(T Entity, BsonDocument Doc, bool AutoFilled)> batchEntities)
        {
            var inserted = _engine.Insert(_name, batch, _schema.AutoId);
            foreach (var (entity, doc, autoFilled) in batchEntities)
            {
                if (autoFilled && doc.TryGetValue("_id", out var assigned) && assigned != null)
                {
                    ApplyId(entity, assigned);
                }
            }
            batch.Clear();
            batchEntities.Clear();
            return inserted;
        }

        #endregion

        #region Find / Point Get

        public T? FindById(BsonValue id)
        {
            if (id == null || id.IsNull) return null;
            var q = new global::PicoDB.Query
            {
                Select = "$",
                Limit = 1
            };
            q.Where.Add(BsonExpression.Create("$._id = @0", new BsonDocument { ["0"] = id }));

            using (var reader = _engine.Query(_name, q))
            {
                if (reader.Read())
                {
                    return _schema.Converter.Read(reader.Current.AsDocument);
                }
                return null;
            }
        }

        public T? FindById(object? id) => FindById(BsonValueHelper.ToBsonValue(id));

        public PicoFind<T> Find(PicoQuery? query = null) =>
            new PicoFind<T>(this, query);

        public PicoFind<T> Find(string predicate, params BsonValue[] args) =>
            new PicoFind<T>(this, new PicoQuery(BsonExpression.Create(predicate, args)));

        public PicoFind<T> Find(string predicate, BsonDocument parameters) =>
            new PicoFind<T>(this, new PicoQuery(BsonExpression.Create(predicate, parameters)));

        internal IEnumerable<T> FindInternal(PicoQuery query, string orderByField, bool descending, int? skip, int? take)
        {
            var q = BuildQuery(query);
            if (orderByField != null)
            {
                q.OrderBy = BsonExpression.Create(TranslatePath(orderByField));
                q.Order = descending ? global::PicoDB.Query.Descending : global::PicoDB.Query.Ascending;
            }
            // P1-3/P1-4: an explicit chain argument (including Skip(0)/Take(0)) wins over the query descriptor;
            // only when the argument is unset (null) do the values carried by PicoQuery apply.
            q.Offset = skip ?? (query?.OffsetValue ?? 0);
            var limit = take ?? query?.LimitValue;
            if (limit.HasValue) q.Limit = limit.Value;

            return ExecuteTyped(q);
        }


        public T? FindOne(PicoQuery? query = null)
        {
            var q = BuildQuery(query);
            q.Limit = 1;
            foreach (var item in ExecuteTyped(q)) return item;
            return null;
        }

        public T FindOne(string predicate, params BsonValue[] args) =>
            FindOne(new PicoQuery(BsonExpression.Create(predicate, args)));



        public long Count(PicoQuery? query = null)
        {
            var q = new global::PicoDB.Query
            {
                Select = BsonExpression.Create("COUNT(*)")
            };
            if (query?.Filter != null) q.Where.Add(TranslateFilter(query));

            using (var reader = _engine.Query(_name, q))
            {
                // COUNT(*) over a collection that does not exist yet yields a null row (previously an NRE).
                if (reader.Read() && reader.Current != null && reader.Current.IsDocument)
                {
                    var d = reader.Current.AsDocument;
                    foreach (var el in d.GetElements()) return el.Value.AsInt64;
                }
                return 0;
            }
        }

        public long Count() => Count((PicoQuery)null);

        /// <summary>
        /// Counts documents after applying filter + skip/take (used by PicoFind.Count/Any).
        /// Engine fact (QueryPipe.Pipe): filters, ORDER BY, OFFSET and LIMIT run BEFORE the COUNT(*) aggregate,
        /// so Count() on a paged chain returns the size of the page, not the total collection count (P1-6).
        /// </summary>
        internal long CountInternal(PicoQuery query, int? skip, int? take)
        {
            var q = new global::PicoDB.Query
            {
                Select = BsonExpression.Create("COUNT(*)")
            };
            if (query?.Filter != null) q.Where.Add(TranslateFilter(query));
            q.Offset = skip ?? (query?.OffsetValue ?? 0);
            var limit = take ?? query?.LimitValue;
            if (limit.HasValue) q.Limit = limit.Value;

            using (var reader = _engine.Query(_name, q))
            {
                if (reader.Read() && reader.Current != null && reader.Current.IsDocument)
                {
                    var d = reader.Current.AsDocument;
                    foreach (var el in d.GetElements()) return el.Value.AsInt64;
                }
                return 0;
            }
        }

        public bool Exists(PicoQuery? query = null) => FindOne(query) != null;

        /// <summary>P1-5: existence check with LIMIT 1 (never counts the whole page); Take(0) means "no rows" -> false.</summary>
        internal bool ExistsInternal(PicoQuery query, int? skip, int? take)
        {
            var limit = take ?? query?.LimitValue;
            if (limit.HasValue && limit.Value <= 0) return false;

            var q = BuildQuery(query);
            q.Limit = 1;
            var off = skip ?? (query?.OffsetValue ?? 0);
            if (off > 0) q.Offset = off;
            using (var reader = _engine.Query(_name, q))
            {
                return reader.Read();
            }
        }

        #endregion

        #region Update / Upsert / Delete

        public bool Update(T entity)
        {
            if (entity == null) throw new ArgumentNullException(nameof(entity));
            var doc = ToDocument(entity);
            return _engine.Update(_name, new[] { doc }) > 0;
        }

        public int Update(IEnumerable<T> entities)
        {
            if (entities == null) throw new ArgumentNullException(nameof(entities));
            var docs = new List<BsonDocument>();
            foreach (var e in entities) docs.Add(ToDocument(e));
            return _engine.Update(_name, docs);
        }

        public BsonValue Upsert(T entity)
        {
            if (entity == null) throw new ArgumentNullException(nameof(entity));
            var doc = ToDocument(entity);
            var removed = RemoveDefaultId(doc);
            _engine.Upsert(_name, new[] { doc }, _schema.AutoId);
            if (removed)
            {
                var id = doc["_id"];
                ApplyId(entity, id);
                return id;
            }
            return doc["_id"];
        }

        public int Upsert(IEnumerable<T> entities)
        {
            if (entities == null) throw new ArgumentNullException(nameof(entities));
            var docs = new List<BsonDocument>();
            var targets = new List<(T Entity, BsonDocument Doc, bool AutoFilled)>();
            foreach (var e in entities)
            {
                var d = ToDocument(e);
                var removed = RemoveDefaultId(d);
                docs.Add(d);
                targets.Add((e, d, removed));
            }
            var count = _engine.Upsert(_name, docs, _schema.AutoId);
            foreach (var (entity, doc, autoFilled) in targets)
            {
                if (autoFilled && doc.TryGetValue("_id", out var assigned) && assigned != null)
                {
                    ApplyId(entity, assigned);
                }
            }
            return count;
        }

        public bool Delete(BsonValue id)
        {
            if (id == null) return false;
            return _engine.Delete(_name, new[] { id }) > 0;
        }

        public bool Delete(object id) => Delete(BsonValueHelper.ToBsonValue(id));

        public int Delete(IEnumerable<BsonValue> ids) => _engine.Delete(_name, ids);

        public int DeleteMany(PicoQuery? query)
        {
            // null query means "no filter" and deletes every document in the collection (matches LiteDB DeleteMany(null) semantics)
            if (query?.Filter == null) return _engine.DeleteMany(_name, null);
            return _engine.DeleteMany(_name, TranslateFilter(query));
        }

        public int DeleteMany(string predicate, params BsonValue[] args) =>
            _engine.DeleteMany(_name, BsonExpression.Create(predicate, args));

        public bool Drop() => _engine.DropCollection(_name);

        #endregion

        #region Explicit relations (replaces lazy proxy / Include)

        /// <summary>
        /// Explicitly resolves a foreign-key field (e.g. "CustomerId") on a batch of documents against target collection's Id.
        /// Avoids N+1 queries and never uses reflection/proxies.
        /// </summary>
        public List<(TSource Parent, T Child)> LoadRelated<TSource>(IEnumerable<TSource> parents, Func<TSource, BsonValue> foreignKeySelector)
            where TSource : class
        {
            var parentList = parents.ToList();
            var keys = new HashSet<BsonValue>(BsonValueEqualityComparer.Instance);
            foreach (var p in parentList)
            {
                var k = foreignKeySelector(p);
                if (k != null && !k.IsNull) keys.Add(k);
            }

            var result = new List<(TSource, T)>();
            if (keys.Count == 0) return result;

            var q = new global::PicoDB.Query { Select = "$" };
            q.Where.Add(BsonExpression.Create("$._id IN @keys", new BsonDocument { ["keys"] = new BsonArray(keys) }));

            var childrenById = new Dictionary<BsonValue, T>(BsonValueEqualityComparer.Instance);
            foreach (var child in ExecuteTyped(q))
            {
                childrenById[_schema.GetId(child)] = child;
            }

            foreach (var p in parentList)
            {
                var k = foreignKeySelector(p);
                if (k != null && childrenById.TryGetValue(k, out var child))
                {
                    result.Add((p, child));
                }
            }
            return result;
        }

        #endregion

        #region Internal helpers

        public BsonDocument ToDocument(T entity) => _schema.Converter.WriteToNew(entity);

        private IEnumerable<T> ExecuteTyped(global::PicoDB.Query q)
        {
            using (var reader = _engine.Query(_name, q))
            {
                while (reader.Read())
                {
                    yield return _schema.Converter.Read(reader.Current.AsDocument);
                }
            }
        }

        /// <summary>
        /// issue #1: tier-2 field arguments are CLR property names, so they are translated to the BSON names the
        /// generator wrote (schema.FieldMap) before the query reaches the engine. Tier-1 raw string expressions
        /// are not touched (pure BSON semantics). Returns the caller's own filter when nothing needed translation.
        /// </summary>
        private BsonExpression TranslateFilter(PicoQuery query) =>
            query.TranslateFields(_schema.FieldMap).Filter;

        /// <summary>Same translation for a single field path argument (OrderBy field, EnsureIndex(field)).</summary>
        private string TranslatePath(string field) =>
            FieldPathTranslator.Translate(PicoQuery.NormalizePath(field), _schema.FieldMap);

        private global::PicoDB.Query BuildQuery(PicoQuery query)
        {
            var q = new global::PicoDB.Query { Select = "$" };
            var translated = query?.TranslateFields(_schema.FieldMap);
            if (translated?.Filter != null) q.Where.Add(translated.Filter);
            if (translated?.FieldName != null)
            {
                q.OrderBy = BsonExpression.Create(translated.FieldName);
                q.Order = translated.OrderDirection ?? global::PicoDB.Query.Ascending;
            }
            if (query != null)
            {
                if (query.OffsetValue > 0) q.Offset = query.OffsetValue;
                if (query.LimitValue.HasValue) q.Limit = query.LimitValue.Value;
            }
            return q;
        }

        private bool RemoveDefaultId(BsonDocument doc)
        {
            if (!_schema.AutoIdSupported)
            {
                // P0-3: string primary keys are never auto-generated. An unset/empty id is a caller bug,
                // reported explicitly instead of failing deep inside the engine (or silently writing "").
                if (!doc.TryGetValue("_id", out var sid) || sid == null || sid.IsNull || (sid.IsString && string.IsNullOrEmpty(sid.AsString)))
                {
                    throw new ArgumentException("Entity has a string [Id] that is null or empty. String primary keys are not auto-generated; assign the id before Insert.");
                }
                return false;
            }

            if (doc.TryGetValue("_id", out var id) && id != null)
            {
                if ((_schema.AutoId == BsonAutoId.Int32 && id.IsInt32 && id.AsInt32 == 0) ||
                    (_schema.AutoId == BsonAutoId.Int64 && id.IsInt64 && id.AsInt64 == 0) ||
                    (_schema.AutoId == BsonAutoId.ObjectId && (id.IsNull || (id.IsObjectId && id.AsObjectId == ObjectId.Empty))) ||
                    (_schema.AutoId == BsonAutoId.Guid && id.IsGuid && id.AsGuid == Guid.Empty))
                {
                    doc.Remove("_id");
                    return true;
                }
            }
            return false;
        }

        private void ApplyId(T entity, BsonValue id) => _schema.SetId(entity, id);

        #endregion
    }

    internal sealed class BsonValueEqualityComparer : IEqualityComparer<BsonValue>
    {
        public static readonly BsonValueEqualityComparer Instance = new BsonValueEqualityComparer();
        public bool Equals(BsonValue x, BsonValue y) => Collation.Binary.Equals(x, y);
        // P1-11: must match Collation.Binary.Equals (cross numeric types compare via decimal, DateTime via UTC ticks)
        public int GetHashCode(BsonValue obj) => BsonValueHash.Compute(obj, Collation.Binary);
    }

    internal static class ConverterExtensions
    {
        public static BsonDocument WriteToNew<T>(this IBsonConverter<T> converter, T entity)
        {
            var doc = new BsonDocument();
            converter.Write(entity, doc);
            return doc;
        }
    }

    /// <summary>
    /// Non-generic BSON collection facade (used by PicoDB.BsonOnly benchmark and low-level operations).
    /// </summary>
    public sealed class PicoBsonCollection
    {
        private readonly IPicoEngine _engine;
        private readonly string _name;
        internal PicoBsonCollection(IPicoEngine engine, string name) { _engine = engine; _name = name; }

        public BsonValue Insert(BsonDocument doc)
        {
            _engine.Insert(_name, new[] { doc }, BsonAutoId.ObjectId);
            return doc["_id"];
        }

        public int Insert(IEnumerable<BsonDocument> docs) => _engine.Insert(_name, docs, BsonAutoId.ObjectId);
        public bool Update(BsonDocument doc) => _engine.Update(_name, new[] { doc }) > 0;
        public BsonValue Upsert(BsonDocument doc)
        {
            _engine.Upsert(_name, new[] { doc }, BsonAutoId.ObjectId);
            return doc["_id"];
        }
        public bool Delete(BsonValue id) => _engine.Delete(_name, new[] { id }) > 0;
        public BsonDocument? FindById(BsonValue id) => FindOne(new PicoQuery(BsonExpression.Create("$._id = @0", new BsonDocument { ["0"] = id })));

        public BsonDocument? FindOne(PicoQuery? query = null)
        {
            var q = new global::PicoDB.Query { Select = "$", Limit = 1 };
            if (query?.Filter != null) q.Where.Add(query.Filter);
            using (var r = _engine.Query(_name, q))
                return r.Read() ? r.Current.AsDocument : null;
        }

        public List<BsonDocument> Find(PicoQuery? query = null, string? orderByField = null, bool descending = false, int? skip = null, int? take = null)
        {
            var q = new global::PicoDB.Query { Select = "$" };
            if (query?.Filter != null) q.Where.Add(query.Filter);
            var field = orderByField ?? query?.FieldName;
            if (field != null)
            {
                q.OrderBy = BsonExpression.Create(PicoQuery.NormalizePath(field));
                q.Order = (orderByField != null ? descending : query.OrderDirection == global::PicoDB.Query.Descending) ? global::PicoDB.Query.Descending : global::PicoDB.Query.Ascending;
            }
            // R3-R3 (P1-3/P1-4): same precedence and null semantics as PicoCollection.FindInternal, so the typed and
            // the BsonOnly path agree on Skip(0) / Take(0) / unset. An explicit argument (even 0) wins over the query.
            q.Offset = skip ?? (query?.OffsetValue ?? 0);
            var lim = take ?? query?.LimitValue;
            if (lim.HasValue) q.Limit = lim.Value;

            var list = new List<BsonDocument>();
            using (var r = _engine.Query(_name, q))
                while (r.Read()) list.Add(r.Current.AsDocument);
            return list;
        }

        public long Count(PicoQuery? query = null)
        {
            var q = new global::PicoDB.Query { Select = BsonExpression.Create("COUNT(*)") };
            if (query?.Filter != null) q.Where.Add(query.Filter);
            using (var r = _engine.Query(_name, q))
                if (r.Read() && r.Current != null && r.Current.IsDocument) { var d = r.Current.AsDocument; foreach (var el in d.GetElements()) return el.Value.AsInt64; }
            return 0;
        }

        public bool EnsureIndex(string name, string expr, bool unique = false) => _engine.EnsureIndex(_name, name, BsonExpression.Create(expr), unique);
    }
}
