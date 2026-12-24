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
        private readonly NanoQuery? _query;
        private readonly string _orderField;
        private readonly bool _descending;
        // P1-4: null means "not set by the chain" so an explicit Skip(0) can reset an offset inherited from NanoQuery.
        private readonly int? _skip;
        private readonly int? _take;

        internal NanoFind(NanoCollection<T> collection, NanoQuery query, string orderField = null, bool descending = false, int? skip = null, int? take = null)
        {
            _collection = collection;
            _query = query;
            _orderField = orderField ?? query?.FieldName;
            _descending = orderField != null ? descending : (query?.OrderDirection == global::LiteDB.AOT.Query.Descending);
            _skip = skip ?? (query != null && query.HasOffset ? query.OffsetValue : (int?)null);
            _take = take ?? query?.LimitValue;
        }

        public NanoFind<T> OrderBy(string field) => new NanoFind<T>(_collection, _query, field, false, _skip, _take);
        public NanoFind<T> OrderByDescending(string field) => new NanoFind<T>(_collection, _query, field, true, _skip, _take);
        public NanoFind<T> Skip(int count) => new NanoFind<T>(_collection, _query, _orderField, _descending, Math.Max(0, count), _take);
        public NanoFind<T> Take(int count) => new NanoFind<T>(_collection, _query, _orderField, _descending, _skip, Math.Max(0, count));

        public List<T> ToList() => System.Linq.Enumerable.ToList(ExecuteMaterialized());

        public T? FirstOrDefault() => System.Linq.Enumerable.FirstOrDefault(ExecuteMaterialized());
        public T First() => System.Linq.Enumerable.First(ExecuteMaterialized());
        public T? SingleOrDefault() => System.Linq.Enumerable.SingleOrDefault(ExecuteMaterialized());
        public T Single() => System.Linq.Enumerable.Single(ExecuteMaterialized());
        public int Count() => (int)_collection.CountInternal(_query, _skip, _take);
        // P1-5: existence check with LIMIT 1; never counts the whole page.
        public bool Any() => _collection.ExistsInternal(_query, _skip, _take);

        private IEnumerable<T> ExecuteMaterialized() =>
            _collection.FindInternal(_query, _orderField, _descending, _skip, _take);

        public IEnumerator<T> GetEnumerator() => ExecuteMaterialized().GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
