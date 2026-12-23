using System;
using System.Collections;
using System.Collections.Generic;

namespace LiteDB.AOT
{
    /// <summary>
    /// Chainable find handle implementing IEnumerable&lt;T&gt; (not IQueryable). Executes directly via LiteEngine + generated converter.
    /// Supports OrderBy, OrderByDescending, Skip, Take, ToList, First, FirstOrDefault, Single, Count, Any.
    /// </summary>
    public sealed class NanoFind<T> : IEnumerable<T> where T : class
    {
        private readonly NanoCollection<T> _collection;
        private readonly NanoQuery _query;
        private readonly string _orderField;
        private readonly bool _descending;
        private readonly int _skip;
        private readonly int _take;

        internal NanoFind(NanoCollection<T> collection, NanoQuery query, string orderField = null, bool descending = false, int skip = 0, int take = -1)
        {
            _collection = collection;
            _query = query;
            _orderField = orderField ?? query?.FieldName;
            _descending = orderField != null ? descending : (query?.OrderDirection == global::LiteDB.AOT.Query.Descending);
            _skip = skip > 0 ? skip : (query?.OffsetValue ?? 0);
            _take = take >= 0 ? take : (query?.LimitValue ?? -1);
        }

        public NanoFind<T> OrderBy(string field) => new NanoFind<T>(_collection, _query, field, false, _skip, _take);
        public NanoFind<T> OrderByDescending(string field) => new NanoFind<T>(_collection, _query, field, true, _skip, _take);
        public NanoFind<T> Skip(int count) => new NanoFind<T>(_collection, _query, _orderField, _descending, Math.Max(0, count), _take);
        public NanoFind<T> Take(int count) => new NanoFind<T>(_collection, _query, _orderField, _descending, _skip, Math.Max(0, count));

        public List<T> ToList() => System.Linq.Enumerable.ToList(ExecuteMaterialized());

        public T FirstOrDefault() => System.Linq.Enumerable.FirstOrDefault(ExecuteMaterialized());
        public T First() => System.Linq.Enumerable.First(ExecuteMaterialized());
        public T SingleOrDefault() => System.Linq.Enumerable.SingleOrDefault(ExecuteMaterialized());
        public T Single() => System.Linq.Enumerable.Single(ExecuteMaterialized());
        public int Count() => (int)_collection.CountInternal(_query, _skip, _take);
        public bool Any() => _collection.CountInternal(_query, _skip, _take) > 0;

        private IEnumerable<T> ExecuteMaterialized() =>
            _collection.FindInternal(_query, _orderField, _descending, _skip, _take);

        public IEnumerator<T> GetEnumerator() => ExecuteMaterialized().GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
