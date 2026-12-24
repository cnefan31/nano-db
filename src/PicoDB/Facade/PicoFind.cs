using System;
using System.Collections;
using System.Collections.Generic;

namespace PicoDB
{
    /// <summary>
    /// Chainable find handle implementing IEnumerable&lt;T&gt; (not IQueryable). Executes directly via PicoEngine + generated converter.
    /// Supports OrderBy, OrderByDescending, Skip, Take, ToList, First, FirstOrDefault, Single, Count, Any.
    /// </summary>
    public sealed class PicoFind<T> : IEnumerable<T> where T : class
    {
        private readonly PicoCollection<T> _collection;
        private readonly PicoQuery? _query;
        private readonly string _orderField;
        private readonly bool _descending;
        // P1-4: null means "not set by the chain" so an explicit Skip(0) can reset an offset inherited from PicoQuery.
        private readonly int? _skip;
        private readonly int? _take;

        internal PicoFind(PicoCollection<T> collection, PicoQuery query, string orderField = null, bool descending = false, int? skip = null, int? take = null)
        {
            _collection = collection;
            _query = query;
            _orderField = orderField ?? query?.FieldName;
            _descending = orderField != null ? descending : (query?.OrderDirection == global::PicoDB.Query.Descending);
            _skip = skip ?? (query != null && query.HasOffset ? query.OffsetValue : (int?)null);
            _take = take ?? query?.LimitValue;
        }

        public PicoFind<T> OrderBy(string field) => new PicoFind<T>(_collection, _query, field, false, _skip, _take);
        public PicoFind<T> OrderByDescending(string field) => new PicoFind<T>(_collection, _query, field, true, _skip, _take);
        public PicoFind<T> Skip(int count) => new PicoFind<T>(_collection, _query, _orderField, _descending, Math.Max(0, count), _take);
        public PicoFind<T> Take(int count) => new PicoFind<T>(_collection, _query, _orderField, _descending, _skip, Math.Max(0, count));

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
