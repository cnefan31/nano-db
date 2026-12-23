using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace LiteDB.AOT
{
    /// <summary>
    /// Immutable predicate/query descriptor for tier-1 (string expressions) and tier-2 (field constants + predicate builders).
    /// Compiles to BsonExpression (AST-evaluated, no IQueryable or LINQ expression trees).
    /// </summary>
    public sealed class NanoQuery
    {
        internal BsonExpression Filter { get; }
        internal string FieldName { get; }
        internal int? OrderDirection { get; }
        internal int OffsetValue { get; }
        internal int? LimitValue { get; }

        public NanoQuery(BsonExpression filter)
        {
            Filter = filter;
        }

        private NanoQuery(BsonExpression filter, string fieldName, int? orderDirection, int offset, int? limit)
        {
            Filter = filter;
            FieldName = fieldName;
            OrderDirection = orderDirection;
            OffsetValue = offset;
            LimitValue = limit;
        }

        public static implicit operator NanoQuery(string expression) => new NanoQuery(BsonExpression.Create(expression));

        public static NanoQuery From(string expression, BsonDocument parameters = null) =>
            new NanoQuery(BsonExpression.Create(expression, parameters ?? new BsonDocument()));

        internal static NanoQuery CreatePredicate(string field, string op, object value)
        {
            if (string.IsNullOrWhiteSpace(field)) throw new ArgumentNullException(nameof(field));
            var path = field.StartsWith("$", StringComparison.Ordinal) ? field : "$." + field;
            var paramName = "__p" + Guid.NewGuid().ToString("N").Substring(0, 8);
            // Use positional parameter syntax so Source stays deterministic? Source equality for index matching uses Left.Source == index.Expression ("$.Age"),
            // so keep left side as plain path and right side as literal string when immutable or parameter. Use literal serialization for stable Source matching with index definitions.
            var valueExpr = ToLiteral(BsonValueHelper.ToBsonValue(value));
            var expr = BsonExpression.Create($"{path} {op} {valueExpr}");
            return new NanoQuery(expr);
        }

        internal static string ToLiteral(BsonValue value)
        {
            if (value == null || value.IsNull) return "null";
            switch (value.Type)
            {
                case BsonType.Int32: return value.AsInt32.ToString(CultureInfo.InvariantCulture);
                case BsonType.Int64: return value.AsInt64.ToString(CultureInfo.InvariantCulture);
                case BsonType.Double: return value.AsDouble.ToString("0.0########", CultureInfo.InvariantCulture);
                case BsonType.Decimal: return value.AsDecimal.ToString(CultureInfo.InvariantCulture) + "m";
                case BsonType.Boolean: return value.AsBoolean ? "true" : "false";
                case BsonType.String: return JsonSerializer.Serialize(value);
                case BsonType.DateTime: return $"DATE('{value.AsDateTime.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)}')";
                case BsonType.Guid: return $"GUID('{value.AsGuid:D}')";
                case BsonType.ObjectId: return $"OBJECTID('{value.AsObjectId}')";
                case BsonType.Array:
                    var items = new List<string>();
                    foreach (var item in value.AsArray) items.Add(ToLiteral(item));
                    return "[" + string.Join(", ", items) + "]";
                default:
                    return JsonSerializer.Serialize(value);
            }
        }

        public NanoQuery OrderBy(string field) => new NanoQuery(Filter, field, Query.Ascending, OffsetValue, LimitValue);
        public NanoQuery OrderByDescending(string field) => new NanoQuery(Filter, field, Query.Descending, OffsetValue, LimitValue);

        public NanoQuery Skip(int count) => new NanoQuery(Filter, FieldName, OrderDirection, Math.Max(0, count), LimitValue);
        public NanoQuery Take(int count) => new NanoQuery(Filter, FieldName, OrderDirection, OffsetValue, Math.Max(0, count));

        public NanoQuery And(NanoQuery other)
        {
            if (other?.Filter == null) return this;
            if (Filter == null) return other;
            var combined = BsonExpression.Create($"({Filter.Source}) AND ({other.Filter.Source})");
            return new NanoQuery(combined, FieldName, OrderDirection, OffsetValue, LimitValue);
        }

        public NanoQuery Or(NanoQuery other)
        {
            if (other == null) return this;
            var combined = BsonExpression.Create($"({Filter.Source}) OR ({other.Filter.Source})");
            return new NanoQuery(combined, FieldName, OrderDirection, OffsetValue, LimitValue);
        }

        public string ToExpressionSource() => Filter?.Source ?? "$.true";
    }

    /// <summary>
    /// Tier-2 predicate builders (field constants + operator). Avoids lambda parsing and expression trees.
    /// </summary>
    public partial class Query
    {
        public static NanoQuery Gt(string field, object value) => NanoQuery.CreatePredicate(field, ">", value);
        public static NanoQuery Gte(string field, object value) => NanoQuery.CreatePredicate(field, ">=", value);
        public static NanoQuery Lt(string field, object value) => NanoQuery.CreatePredicate(field, "<", value);
        public static NanoQuery Lte(string field, object value) => NanoQuery.CreatePredicate(field, "<=", value);
        public static NanoQuery Eq(string field, object value) => NanoQuery.CreatePredicate(field, "=", value);
        public static NanoQuery NotEq(string field, object value) => NanoQuery.CreatePredicate(field, "!=", value);
        public static NanoQuery Like(string field, string pattern) => NanoQuery.CreatePredicate(field, "LIKE", pattern);
        public static NanoQuery Between(string field, object start, object end)
        {
            var path = field.StartsWith("$", StringComparison.Ordinal) ? field : "$." + field;
            var s = NanoQuery.ToLiteral(BsonValueHelper.ToBsonValue(start));
            var e = NanoQuery.ToLiteral(BsonValueHelper.ToBsonValue(end));
            return new NanoQuery(BsonExpression.Create($"{path} BETWEEN {s} AND {e}"));
        }
        public static NanoQuery In(string field, params object[] values) => InValues(field, values);
        public static NanoQuery InValues(string field, IEnumerable<object> values)
        {
            var path = field.StartsWith("$", StringComparison.Ordinal) ? field : "$." + field;
            var lits = new List<string>();
            foreach (var v in values) lits.Add(NanoQuery.ToLiteral(BsonValueHelper.ToBsonValue(v)));
            return new NanoQuery(BsonExpression.Create($"{path} IN [{string.Join(", ", lits)}]"));
        }
        public static NanoQuery IsNull(string field) => Eq(field, null);
        public static NanoQuery StartsWithLike(string field, string prefix) => Like(field, prefix + "%");
        public static NanoQuery ContainsLike(string field, string substring) => Like(field, "%" + substring + "%");
    }
}
