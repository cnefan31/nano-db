using System;
using System.Collections.Generic;
using System.Linq;

namespace LiteDB.AOT.Compat
{
    /// <summary>
    /// Optional JIT-only LINQ convenience extension for LiteDB.AOT.
    /// NOTE: Core LiteDB.AOT intentionally omits IQueryable from its runtime surface to stay NativeAOT-clean.
    /// This package bridges to LINQ-to-Objects over a materialized enumerable (or uses IQueryable on BsonDocuments
    /// when you pass a queryable source), and is NOT included in the core package or recommended for hot paths.
    /// </summary>
    public static class LinqExtensions
    {
        public static IEnumerable<T> WhereLinq<T>(this NanoCollection<T> collection, Func<T, bool> predicate) where T : class
        {
            if (collection == null) throw new ArgumentNullException(nameof(collection));
            if (predicate == null) throw new ArgumentNullException(nameof(predicate));
            return collection.Find().Where(predicate);
        }

        public static IEnumerable<TResult> SelectLinq<T, TResult>(this NanoCollection<T> collection, Func<T, TResult> selector) where T : class
        {
            if (collection == null) throw new ArgumentNullException(nameof(collection));
            if (selector == null) throw new ArgumentNullException(nameof(selector));
            return collection.Find().Select(selector);
        }

        public static IEnumerable<T> OrderByLinq<T, TKey>(this NanoCollection<T> collection, Func<T, TKey> keySelector) where T : class
        {
            if (collection == null) throw new ArgumentNullException(nameof(collection));
            return collection.Find().OrderBy(keySelector);
        }

        /// <summary>
        /// Bridges a NanoFind handle into IQueryable over in-memory materialized results (JIT only).
        /// Does NOT push LINQ expression trees to the database engine.
        /// </summary>
        public static IQueryable<T> AsInMemoryQueryable<T>(this NanoFind<T> find) where T : class
        {
            if (find == null) throw new ArgumentNullException(nameof(find));
            return find.AsEnumerable().AsQueryable();
        }

        private static IEnumerable<T> AsEnumerable<T>(this NanoFind<T> find) where T : class => find;
    }
}
