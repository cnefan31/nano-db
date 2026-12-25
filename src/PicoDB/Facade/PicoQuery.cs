using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace PicoDB
{
    /// <summary>
    /// Immutable predicate/query descriptor for tier-1 (string expressions) and tier-2 (field constants + predicate builders).
    /// Compiles to BsonExpression (AST-evaluated, no IQueryable or LINQ expression trees).
    /// </summary>
    public sealed class PicoQuery
    {
        internal BsonExpression Filter { get; }
        internal string FieldName { get; }
        internal int? OrderDirection { get; }
        internal int OffsetValue { get; }
        internal bool HasOffset { get; }
        internal int? LimitValue { get; }

        public PicoQuery(BsonExpression filter)
        {
            Filter = filter;
        }

        private PicoQuery(BsonExpression filter, string fieldName, int? orderDirection, int offset, int? limit, bool hasOffset = false)
        {
            Filter = filter;
            FieldName = fieldName;
            OrderDirection = orderDirection;
            OffsetValue = offset;
            LimitValue = limit;
            HasOffset = hasOffset || offset > 0;
        }

        public static implicit operator PicoQuery(string expression) => new PicoQuery(BsonExpression.Create(expression));

        public static PicoQuery From(string expression, BsonDocument parameters = null) =>
            new PicoQuery(BsonExpression.Create(expression, parameters ?? new BsonDocument()));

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
            new ArgumentException("Field path '" + field + "' is not a valid PicoDB field path. Use a plain name (for example CustomerName or $.Customer.Name) or a bracket path for names with spaces or punctuation (for example $.[\"full name\"]).", "field");

        internal static PicoQuery CreatePredicate(string field, string op, object value)
        {
            var path = NormalizePath(field);
            // Left side stays a plain path so index matching (Left.Source == index.Expression) works;
            // right side is a full-precision literal so the expression is immutable and index-selectable.
            var valueExpr = ToLiteral(BsonValueHelper.ToBsonValue(value));
            return CreateTier2(path, p => BsonExpression.Create($"{p} {op} {valueExpr}"));
        }

        /// <summary>
        /// issue #1: every tier-2 predicate leaf records the field path it was built from and how to rebuild
        /// itself with another path (same operator, same literal text, never re-serialised). Only these leaves
        /// are translated from CLR property names to BSON names by <see cref="TranslateFields"/>; tier-1 raw
        /// string expressions keep pure BSON path semantics (upstream LiteDB compatible) and are never touched.
        /// </summary>
        internal static PicoQuery CreateTier2(string normalizedPath, Func<string, BsonExpression> build)
        {
            BsonExpression Make(string path)
            {
                var e = build(path);
                e.Tier2FieldPath = path;
                // keep the leaf re-translatable (a translated query is itself a normal PicoQuery)
                e.FieldPathRebuilder = Make;
                return e;
            }
            return new PicoQuery(Make(normalizedPath));
        }

        /// <summary>
        /// issue #1: rewrites the tier-2 field arguments of this query (predicate paths and the OrderBy field)
        /// from CLR property names to the BSON names the generator wrote, using the entity schema's FieldMap.
        /// Returns <c>this</c> (no allocation) when the map is empty or nothing matched. The rewrite happens at
        /// the AST level: every leaf predicate is rebuilt on its own, which keeps the per-operand parameter
        /// scopes of And/Or (PicoQuery.And/Or "@0 on both sides" isolation) intact and never re-parses literals.
        /// </summary>
        internal PicoQuery TranslateFields(IReadOnlyDictionary<string, string> map)
        {
            if (map == null || map.Count == 0) return this;
            var filter = RewriteFilter(Filter, map);
            var fieldName = FieldName == null ? null : FieldPathTranslator.Translate(FieldName, map);
            if (ReferenceEquals(filter, Filter) && ReferenceEquals(fieldName, FieldName)) return this;
            return new PicoQuery(filter, fieldName, OrderDirection, OffsetValue, LimitValue, HasOffset);
        }

        private static BsonExpression RewriteFilter(BsonExpression expr, IReadOnlyDictionary<string, string> map)
        {
            if (expr == null) return null;

            if (expr.Type == BsonExpressionType.And || expr.Type == BsonExpressionType.Or)
            {
                var left = expr.Left;
                var right = expr.Right;
                if (left == null || right == null) return expr;
                var newLeft = RewriteFilter(left, map);
                var newRight = RewriteFilter(right, map);
                if (ReferenceEquals(newLeft, left) && ReferenceEquals(newRight, right)) return expr;
                // CreateLogicExpression re-wraps each side in its own parameter scope, so the
                // "same @0 on both sides" isolation from PicoQuery.And/Or survives the rebuild.
                return BsonExpressionParser.CreateLogicExpression(expr.Type, newLeft, newRight);
            }

            if (expr.Tier2FieldPath == null || expr.FieldPathRebuilder == null) return expr; // tier-1 raw expression: untouched

            var translated = FieldPathTranslator.Translate(expr.Tier2FieldPath, map);
            if (ReferenceEquals(translated, expr.Tier2FieldPath)) return expr;

            var rebuilt = expr.FieldPathRebuilder(translated);
            rebuilt.Tier2FieldPath = translated;
            return rebuilt;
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
                case BsonType.DateTime: return $"DATE('{BsonValueHelper.NormalizeDateTime(value.AsDateTime).ToString("O", CultureInfo.InvariantCulture)}')";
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

        public PicoQuery OrderBy(string field) => new PicoQuery(Filter, NormalizePath(field), Query.Ascending, OffsetValue, LimitValue, HasOffset);
        public PicoQuery OrderByDescending(string field) => new PicoQuery(Filter, NormalizePath(field), Query.Descending, OffsetValue, LimitValue, HasOffset);

        public PicoQuery Skip(int count) => new PicoQuery(Filter, FieldName, OrderDirection, Math.Max(0, count), LimitValue, true);
        public PicoQuery Take(int count) => new PicoQuery(Filter, FieldName, OrderDirection, OffsetValue, Math.Max(0, count), HasOffset);

        public PicoQuery And(PicoQuery other) => Combine(BsonExpressionType.And, other);

        public PicoQuery Or(PicoQuery other) => Combine(BsonExpressionType.Or, other);

        /// <summary>
        /// Combines two filters at the AST level instead of re-parsing their Source strings.
        /// Each side keeps its own parameter document (evaluated in its own parameter scope), so both
        /// sides may use overlapping placeholder names such as @0 without clobbering each other.
        /// </summary>
        private PicoQuery Combine(BsonExpressionType type, PicoQuery other)
        {
            if (other?.Filter == null) return this;
            if (Filter == null) return other;
            var combined = BsonExpressionParser.CreateLogicExpression(type, Filter, other.Filter);
            return new PicoQuery(combined, FieldName, OrderDirection, OffsetValue, LimitValue, HasOffset);
        }

        public string ToExpressionSource() => Filter?.Source ?? "$.true";
    }

    /// <summary>
    /// Tier-2 predicate builders (field constants + operator). Avoids lambda parsing and expression trees.
    /// </summary>
    public partial class Query
    {
        public static PicoQuery Gt(string field, object value) => PicoQuery.CreatePredicate(field, ">", value);
        public static PicoQuery Gte(string field, object value) => PicoQuery.CreatePredicate(field, ">=", value);
        public static PicoQuery Lt(string field, object value) => PicoQuery.CreatePredicate(field, "<", value);
        public static PicoQuery Lte(string field, object value) => PicoQuery.CreatePredicate(field, "<=", value);
        public static PicoQuery Eq(string field, object value) => PicoQuery.CreatePredicate(field, "=", value);
        public static PicoQuery NotEq(string field, object value) => PicoQuery.CreatePredicate(field, "!=", value);
        public static PicoQuery Like(string field, string pattern) => PicoQuery.CreatePredicate(field, "LIKE", pattern);
        // NOTE: named BetweenValues/InValues (not Between/In) because upstream Query already defines
        // static helpers with those exact names taking BsonValue parameters, and overload resolution
        // prefers BsonValue (better conversion target than object) which would silently return BsonExpression.
        public static PicoQuery BetweenValues(string field, object start, object end)
        {
            var path = PicoQuery.NormalizePath(field);
            var s = PicoQuery.ToLiteral(BsonValueHelper.ToBsonValue(start));
            var e = PicoQuery.ToLiteral(BsonValueHelper.ToBsonValue(end));
            return PicoQuery.CreateTier2(path, p => BsonExpression.Create($"{p} BETWEEN {s} AND {e}"));
        }
        public static PicoQuery InValues(string field, params object[] values) => InValues(field, (IEnumerable<object>)values);
        public static PicoQuery InValues(string field, IEnumerable<object> values)
        {
            var path = PicoQuery.NormalizePath(field);
            var lits = new List<string>();
            foreach (var v in values) lits.Add(PicoQuery.ToLiteral(BsonValueHelper.ToBsonValue(v)));
            var joined = string.Join(", ", lits);
            return PicoQuery.CreateTier2(path, p => BsonExpression.Create($"{p} IN [{joined}]"));
        }
        public static PicoQuery IsNull(string field) => Eq(field, null);

        /// <summary>
        /// P1-8: literal prefix match. Unlike a raw LIKE pattern, '%' and '_' inside <paramref name="prefix"/>
        /// are matched literally. Simple prefixes use LIKE (index-seekable); prefixes containing LIKE
        /// metacharacters are expressed with INDEXOF(path, prefix) = 0, because this engine's LIKE has no escape character.
        /// </summary>
        public static PicoQuery StartsWithLike(string field, string prefix)
        {
            if (prefix == null) throw new ArgumentNullException(nameof(prefix));
            var path = PicoQuery.NormalizePath(field);
            if (prefix.IndexOfAny(new[] { '%', '_' }) < 0)
            {
                var lit = PicoQuery.ToLiteral(new BsonValue(prefix + "%"));
                return PicoQuery.CreateTier2(path, p => BsonExpression.Create(p + " LIKE " + lit));
            }
            var literal = PicoQuery.ToLiteral(new BsonValue(prefix));
            return PicoQuery.CreateTier2(path, p => BsonExpression.Create("INDEXOF(" + p + ", " + literal + ") = 0"));
        }

        /// <summary>
        /// P1-8: literal substring match. '%' and '_' inside <paramref name="substring"/> are matched literally
        /// (implemented with INDEXOF(path, substring) &gt;= 0, since LIKE has no escape character).
        /// </summary>
        public static PicoQuery ContainsLike(string field, string substring)
        {
            if (substring == null) throw new ArgumentNullException(nameof(substring));
            var path = PicoQuery.NormalizePath(field);
            var literal = PicoQuery.ToLiteral(new BsonValue(substring));
            return PicoQuery.CreateTier2(path, p => BsonExpression.Create("INDEXOF(" + p + ", " + literal + ") >= 0"));
        }
    }
}
