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
        internal bool HasOffset { get; }
        internal int? LimitValue { get; }

        public NanoQuery(BsonExpression filter)
        {
            Filter = filter;
        }

        private NanoQuery(BsonExpression filter, string fieldName, int? orderDirection, int offset, int? limit, bool hasOffset = false)
        {
            Filter = filter;
            FieldName = fieldName;
            OrderDirection = orderDirection;
            OffsetValue = offset;
            LimitValue = limit;
            HasOffset = hasOffset || offset > 0;
        }

        public static implicit operator NanoQuery(string expression) => new NanoQuery(BsonExpression.Create(expression));

        public static NanoQuery From(string expression, BsonDocument parameters = null) =>
            new NanoQuery(BsonExpression.Create(expression, parameters ?? new BsonDocument()));

        /// <summary>
        /// P1-12: validates a field path before it is spliced into an expression.
        /// Accepted grammar: "$" followed by one or more ".name" or ".[\"json name\"]" segments.
        /// Anything else (spaces, operators, quotes, unbalanced brackets) throws ArgumentException.
        /// </summary>
        internal static string NormalizePath(string field)
        {
            if (string.IsNullOrWhiteSpace(field)) throw new ArgumentNullException(nameof(field));
            var f = field.Trim();
            if (f[0] != '$') f = "$." + f;
            ValidatePath(f, field);
            return f;
        }

        private static void ValidatePath(string path, string original)
        {
            var i = 1;
            if (i < path.Length && path[i] != '.')
                throw InvalidPath(original);
            while (i < path.Length)
            {
                if (path[i] != '.') throw InvalidPath(original);
                i++;
                if (i >= path.Length) throw InvalidPath(original);
                if (path[i] == '[')
                {
                    i++;
                    if (i >= path.Length || path[i] != '"') throw InvalidPath(original);
                    i++;
                    while (i < path.Length && path[i] != '"')
                    {
                        if (path[i] == '\\') i++;
                        i++;
                    }
                    if (i >= path.Length) throw InvalidPath(original);
                    i++; // closing quote
                    if (i >= path.Length || path[i] != ']') throw InvalidPath(original);
                    i++;
                }
                else
                {
                    if (!Tokenizer.IsWordChar(path[i], true)) throw InvalidPath(original);
                    i++;
                    while (i < path.Length && path[i] != '.' && Tokenizer.IsWordChar(path[i], false)) i++;
                    if (i < path.Length && path[i] != '.') throw InvalidPath(original);
                }
            }
        }

        private static ArgumentException InvalidPath(string field) =>
            new ArgumentException("Field path '" + field + "' is not a valid LiteDB field path. Use a plain name (for example CustomerName or $.Customer.Name) or a bracket path for names with spaces or punctuation (for example $.[\"full name\"]).", "field");

        internal static NanoQuery CreatePredicate(string field, string op, object value)
        {
            var path = NormalizePath(field);
            // Left side stays a plain path so index matching (Left.Source == index.Expression) works;
            // right side is a full-precision literal so the expression is immutable and index-selectable.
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
                case BsonType.Double:
                    var dbl = value.AsDouble;
                    if (double.IsNaN(dbl)) return "DOUBLE('NaN')";
                    if (double.IsPositiveInfinity(dbl)) return "DOUBLE('Infinity')";
                    if (double.IsNegativeInfinity(dbl)) return "DOUBLE('-Infinity')";
                    // round-trip precision: the parser formats Source with 8 decimals, but literals parse at full double precision
                    return dbl.ToString("R", CultureInfo.InvariantCulture);
                case BsonType.Decimal:
                    // extended JSON literal is converted by DOCUMENT_INIT via invariant-culture DECIMAL(...), independent of DB collation
                    return "{ \"$numberDecimal\": \"" + value.AsDecimal.ToString(CultureInfo.InvariantCulture) + "\" }";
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

        public NanoQuery OrderBy(string field) => new NanoQuery(Filter, NormalizePath(field), Query.Ascending, OffsetValue, LimitValue, HasOffset);
        public NanoQuery OrderByDescending(string field) => new NanoQuery(Filter, NormalizePath(field), Query.Descending, OffsetValue, LimitValue, HasOffset);

        public NanoQuery Skip(int count) => new NanoQuery(Filter, FieldName, OrderDirection, Math.Max(0, count), LimitValue, true);
        public NanoQuery Take(int count) => new NanoQuery(Filter, FieldName, OrderDirection, OffsetValue, Math.Max(0, count), HasOffset);

        public NanoQuery And(NanoQuery other) => Combine(BsonExpressionType.And, other);

        public NanoQuery Or(NanoQuery other) => Combine(BsonExpressionType.Or, other);

        /// <summary>
        /// Combines two filters at the AST level instead of re-parsing their Source strings.
        /// Each side keeps its own parameter document (evaluated in its own parameter scope), so both
        /// sides may use overlapping placeholder names such as @0 without clobbering each other.
        /// </summary>
        private NanoQuery Combine(BsonExpressionType type, NanoQuery other)
        {
            if (other?.Filter == null) return this;
            if (Filter == null) return other;
            var combined = BsonExpressionParser.CreateLogicExpression(type, Filter, other.Filter);
            return new NanoQuery(combined, FieldName, OrderDirection, OffsetValue, LimitValue, HasOffset);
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
        // NOTE: named BetweenValues/InValues (not Between/In) because upstream Query already defines
        // static helpers with those exact names taking BsonValue parameters, and overload resolution
        // prefers BsonValue (better conversion target than object) which would silently return BsonExpression.
        public static NanoQuery BetweenValues(string field, object start, object end)
        {
            var path = NanoQuery.NormalizePath(field);
            var s = NanoQuery.ToLiteral(BsonValueHelper.ToBsonValue(start));
            var e = NanoQuery.ToLiteral(BsonValueHelper.ToBsonValue(end));
            return new NanoQuery(BsonExpression.Create($"{path} BETWEEN {s} AND {e}"));
        }
        public static NanoQuery InValues(string field, params object[] values) => InValues(field, (IEnumerable<object>)values);
        public static NanoQuery InValues(string field, IEnumerable<object> values)
        {
            var path = NanoQuery.NormalizePath(field);
            var lits = new List<string>();
            foreach (var v in values) lits.Add(NanoQuery.ToLiteral(BsonValueHelper.ToBsonValue(v)));
            return new NanoQuery(BsonExpression.Create($"{path} IN [{string.Join(", ", lits)}]"));
        }
        public static NanoQuery IsNull(string field) => Eq(field, null);

        /// <summary>
        /// P1-8: literal prefix match. Unlike a raw LIKE pattern, '%' and '_' inside <paramref name="prefix"/>
        /// are matched literally. Simple prefixes use LIKE (index-seekable); prefixes containing LIKE
        /// metacharacters are expressed with INDEXOF(path, prefix) = 0, because this engine's LIKE has no escape character.
        /// </summary>
        public static NanoQuery StartsWithLike(string field, string prefix)
        {
            if (prefix == null) throw new ArgumentNullException(nameof(prefix));
            var path = NanoQuery.NormalizePath(field);
            if (prefix.IndexOfAny(new[] { '%', '_' }) < 0)
                return new NanoQuery(BsonExpression.Create(path + " LIKE " + NanoQuery.ToLiteral(new BsonValue(prefix + "%"))));
            return new NanoQuery(BsonExpression.Create("INDEXOF(" + path + ", " + NanoQuery.ToLiteral(new BsonValue(prefix)) + ") = 0"));
        }

        /// <summary>
        /// P1-8: literal substring match. '%' and '_' inside <paramref name="substring"/> are matched literally
        /// (implemented with INDEXOF(path, substring) &gt;= 0, since LIKE has no escape character).
        /// </summary>
        public static NanoQuery ContainsLike(string field, string substring)
        {
            if (substring == null) throw new ArgumentNullException(nameof(substring));
            var path = NanoQuery.NormalizePath(field);
            return new NanoQuery(BsonExpression.Create("INDEXOF(" + path + ", " + NanoQuery.ToLiteral(new BsonValue(substring)) + ") >= 0"));
        }
    }
}
