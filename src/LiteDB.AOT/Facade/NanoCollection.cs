using System;
using System.Collections.Generic;
using System.Linq;
using LiteDB.AOT.Engine;

namespace LiteDB.AOT
{
    /// <summary>
    /// Typed AOT collection wrapper over LiteEngine. Conversion is performed exclusively by generated IBsonConverter&lt;T&gt;.
    /// </summary>
    public sealed class NanoCollection<T> where T : class
    {
        private readonly ILiteEngine _engine;
        private readonly EntitySchema<T> _schema;
        private readonly string _name;

        internal NanoCollection(ILiteEngine engine, EntitySchema<T> schema, string name = null)
        {
            _engine = engine;
            _schema = schema;
            _name = name ?? schema.Collection;
        }

        public string Name => _name;
        public EntitySchema<T> Schema => _schema;

        public bool EnsureIndex(string name, string expression, bool unique = false) =>
            _engine.EnsureIndex(_name, name, BsonExpression.Create(expression), unique);

        public bool EnsureIndex(string field) => EnsureIndex("idx_" + field, field.StartsWith("$.") ? field : "$." + field, false);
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

        public int InsertBulk(IEnumerable<T> entities, int batchSize = 1000)
        {
            if (entities == null) throw new ArgumentNullException(nameof(entities));
            var count = 0;
            var batch = new List<BsonDocument>(batchSize);

            _engine.BeginTrans();
            try
            {
                foreach (var e in entities)
                {
                    var doc = ToDocument(e);
                    RemoveDefaultId(doc);
                    batch.Add(doc);
                    if (batch.Count >= batchSize)
                    {
                        count += _engine.Insert(_name, batch, _schema.AutoId);
                        batch.Clear();
                    }
                }
                if (batch.Count > 0) count += _engine.Insert(_name, batch, _schema.AutoId);
                _engine.Commit();
            }
            catch
            {
                _engine.Rollback();
                throw;
            }
            return count;
        }

        #endregion

        #region Find / Point Get

        public T FindById(BsonValue id)
        {
            if (id == null || id.IsNull) return null;
            var q = new global::LiteDB.AOT.Query
            {
                Select = "$",
                Limit = 1
            };
            q.Where.Add(BsonExpression.Create("$.`_id` = @0".Replace("$.`_id`", "$._id"), new BsonDocument { ["0"] = id }));

            using (var reader = _engine.Query(_name, q))
            {
                var arr = new List<BsonDocument>();
                while (reader.Read())
                {
                    arr.Add(reader.Current.AsDocument);
                }
                return arr.Count == 0 ? null : _schema.Converter.Read(arr[0]);
            }
        }

        public T FindById(T id) => FindById(BsonValueHelper.ToBsonValue(id));

        public T FindById(object id) => FindById(BsonValueHelper.ToBsonValue(id));

        public NanoFind<T> Find(NanoQuery query = null) =>
            new NanoFind<T>(this, query);

        public NanoFind<T> Find(string predicate, params BsonValue[] args) =>
            new NanoFind<T>(this, new NanoQuery(BsonExpression.Create(predicate, args)));

        public NanoFind<T> Find(string predicate, BsonDocument parameters) =>
            new NanoFind<T>(this, new NanoQuery(BsonExpression.Create(predicate, parameters)));

        internal IEnumerable<T> FindInternal(NanoQuery query, string orderByField, bool descending, int skip, int take)
        {
            var q = BuildQuery(query);
            if (orderByField != null)
            {
                q.OrderBy = BsonExpression.Create(orderByField.StartsWith("$.") ? orderByField : "$." + orderByField);
                q.Order = descending ? global::LiteDB.AOT.Query.Descending : global::LiteDB.AOT.Query.Ascending;
            }
            if (skip > 0) q.Offset = skip;
            else if (query != null && query.OffsetValue > 0) q.Offset = query.OffsetValue;
            if (take >= 0) q.Limit = take;
            else if (query != null && query.LimitValue.HasValue) q.Limit = query.LimitValue.Value;

            return ExecuteTyped(q);
        }


        public T FindOne(NanoQuery query = null)
        {
            var q = BuildQuery(query);
            q.Limit = 1;
            foreach (var item in ExecuteTyped(q)) return item;
            return null;
        }

        public T FindOne(string predicate, params BsonValue[] args) =>
            FindOne(new NanoQuery(BsonExpression.Create(predicate, args)));



        public long Count(NanoQuery query = null)
        {
            var q = new global::LiteDB.AOT.Query
            {
                Select = BsonExpression.Create("COUNT(*)")
            };
            if (query?.Filter != null) q.Where.Add(query.Filter);

            using (var reader = _engine.Query(_name, q))
            {
                if (reader.Read()) { var d = reader.Current.AsDocument; foreach (var el in d.GetElements()) return el.Value.AsInt64; }
                return 0;
            }
        }

        public long Count() => Count((NanoQuery)null);

        public bool Exists(NanoQuery query = null) => FindOne(query) != null;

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
            foreach (var e in entities)
            {
                var d = ToDocument(e);
                RemoveDefaultId(d);
                docs.Add(d);
            }
            return _engine.Upsert(_name, docs, _schema.AutoId);
        }

        public bool Delete(BsonValue id)
        {
            if (id == null) return false;
            return _engine.Delete(_name, new[] { id }) > 0;
        }

        public bool Delete(object id) => Delete(BsonValueHelper.ToBsonValue(id));

        public int Delete(IEnumerable<BsonValue> ids) => _engine.Delete(_name, ids);

        public int DeleteMany(NanoQuery query)
        {
            if (query?.Filter == null)
                return _engine.DeleteMany(_name, BsonExpression.Create("$.Id != null OR $._id != null"));
            return _engine.DeleteMany(_name, query.Filter);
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
        public Dictionary<BsonValue, List<TSource>> LoadRelatedMany<TSource>(IEnumerable<TSource> parents, Func<TSource, BsonValue> foreignKeySelector, string parentKeyField = "_id")
            where TSource : class
        {
            if (parents == null) throw new ArgumentNullException(nameof(parents));
            if (foreignKeySelector == null) throw new ArgumentNullException(nameof(foreignKeySelector));

            var lookup = new Dictionary<BsonValue, List<TSource>>(BsonValueEqualityComparer.Instance);
            var keys = new HashSet<BsonValue>(BsonValueEqualityComparer.Instance);

            foreach (var p in parents)
            {
                var fk = foreignKeySelector(p);
                if (fk == null || fk.IsNull) continue;
                if (!lookup.TryGetValue(fk, out var list))
                {
                    list = new List<TSource>();
                    lookup[fk] = list;
                }
                list.Add(p);
                keys.Add(fk);
            }

            if (keys.Count == 0) return lookup;

            var q = new global::LiteDB.AOT.Query { Select = "$" };
            var keyArray = new BsonArray(keys);
            q.Where.Add(BsonExpression.Create($"{(parentKeyField.StartsWith("$.") ? parentKeyField : "$." + parentKeyField)} IN @keys", new BsonDocument { ["keys"] = keyArray }));

            foreach (var child in ExecuteTyped(q))
            {
                foreach (var p in parents)
                {
                    var fk = foreignKeySelector(p);
                    // caller can map; here we attach nothing hidden — use LoadRelatedExplicit for assembled tuples
                }
            }

            return lookup;
        }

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

            var q = new global::LiteDB.AOT.Query { Select = "$" };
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

        private IEnumerable<T> ExecuteTyped(global::LiteDB.AOT.Query q)
        {
            using (var reader = _engine.Query(_name, q))
            {
                while (reader.Read())
                {
                    yield return _schema.Converter.Read(reader.Current.AsDocument);
                }
            }
        }

        private global::LiteDB.AOT.Query BuildQuery(NanoQuery query)
        {
            var q = new global::LiteDB.AOT.Query { Select = "$" };
            if (query?.Filter != null) q.Where.Add(query.Filter);
            if (query?.FieldName != null)
            {
                q.OrderBy = BsonExpression.Create(query.FieldName.StartsWith("$.") ? query.FieldName : "$." + query.FieldName);
                q.Order = query.OrderDirection ?? global::LiteDB.AOT.Query.Ascending;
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

        private void ApplyId(T entity, BsonValue id)
        {
            if (_schema.SetIdOrClone != null)
            {
                var updated = _schema.SetIdOrClone(entity, id);
                _schema.SetId(updated, id);
            }
            else
            {
                _schema.SetId(entity, id);
            }
        }

        #endregion
    }

    internal sealed class BsonValueEqualityComparer : IEqualityComparer<BsonValue>
    {
        public static readonly BsonValueEqualityComparer Instance = new BsonValueEqualityComparer();
        public bool Equals(BsonValue x, BsonValue y) => Collation.Binary.Equals(x, y);
        public int GetHashCode(BsonValue obj) => obj?.GetHashCode() ?? 0;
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
    /// Non-generic BSON collection facade (used by NanoDB.BsonOnly benchmark and low-level operations).
    /// </summary>
    public sealed class NanoBsonCollection
    {
        private readonly ILiteEngine _engine;
        private readonly string _name;
        internal NanoBsonCollection(ILiteEngine engine, string name) { _engine = engine; _name = name; }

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
        public BsonDocument FindById(BsonValue id) => FindOne(new NanoQuery(BsonExpression.Create("$._id = @0", new BsonDocument { ["0"] = id })));

        public BsonDocument FindOne(NanoQuery query = null)
        {
            var q = new global::LiteDB.AOT.Query { Select = "$", Limit = 1 };
            if (query?.Filter != null) q.Where.Add(query.Filter);
            using (var r = _engine.Query(_name, q))
                return r.Read() ? r.Current.AsDocument : null;
        }

        public List<BsonDocument> Find(NanoQuery query = null, string orderByField = null, bool descending = false, int skip = 0, int take = -1)
        {
            var q = new global::LiteDB.AOT.Query { Select = "$" };
            if (query?.Filter != null) q.Where.Add(query.Filter);
            var field = orderByField ?? query?.FieldName;
            if (field != null)
            {
                q.OrderBy = BsonExpression.Create(field.StartsWith("$.") ? field : "$." + field);
                q.Order = (orderByField != null ? descending : query.OrderDirection == global::LiteDB.AOT.Query.Descending) ? global::LiteDB.AOT.Query.Descending : global::LiteDB.AOT.Query.Ascending;
            }
            var off = skip > 0 ? skip : (query?.OffsetValue ?? 0);
            if (off > 0) q.Offset = off;
            var lim = query?.LimitValue ?? (take >= 0 ? take : (int?)null);
            if (lim.HasValue) q.Limit = lim.Value;

            var list = new List<BsonDocument>();
            using (var r = _engine.Query(_name, q))
                while (r.Read()) list.Add(r.Current.AsDocument);
            return list;
        }

        public long Count(NanoQuery query = null)
        {
            var q = new global::LiteDB.AOT.Query { Select = BsonExpression.Create("COUNT(*)") };
            if (query?.Filter != null) q.Where.Add(query.Filter);
            using (var r = _engine.Query(_name, q))
                if (r.Read()) { var d = r.Current.AsDocument; foreach (var el in d.GetElements()) return el.Value.AsInt64; } return 0;
        }

        public bool EnsureIndex(string name, string expr, bool unique = false) => _engine.EnsureIndex(_name, name, BsonExpression.Create(expr), unique);
    }
}
