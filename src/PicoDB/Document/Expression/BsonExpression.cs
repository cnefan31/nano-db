using System;
using System.Collections.Generic;
using System.Linq;
using static PicoDB.Constants;

namespace PicoDB
{
    /// <summary>
    /// String expression parsed into an AST and evaluated by a pure C# interpreter.
    /// Uses static function dispatch only — no System.Linq.Expressions, Expression.Compile or MethodInfo.Invoke.
    /// </summary>
    public sealed class BsonExpression
    {
        public string Source { get; internal set; }

        public BsonExpressionType Type { get; internal set; }

        public bool IsImmutable { get; internal set; }

        public BsonDocument Parameters { get; internal set; }

        internal BsonExpression Left { get; set; }

        internal BsonExpression Right { get; set; }

        internal bool UseSource { get; set; }

        internal ExprNode Node { get; set; }

        internal bool IsAnyOperator { get; set; }

        public HashSet<string> Fields { get; internal set; }

        public bool IsScalar { get; internal set; }

        /// <summary>
        /// issue #1: set only on a tier-2 predicate leaf built by the <see cref="Query"/> predicate builders.
        /// <see cref="Tier2FieldPath"/> is the normalised field path the caller passed ("$.OwnerType") and
        /// <see cref="FieldPathRebuilder"/> rebuilds the very same predicate with a different (BSON) path while
        /// keeping every literal byte-for-byte, so the runtime can translate a CLR property name argument.
        /// Both are null on tier-1 raw string expressions, which keep pure BSON path semantics (upstream LiteDB
        /// compatible) and are never translated.
        /// </summary>
        internal string Tier2FieldPath { get; set; }

        internal Func<string, BsonExpression> FieldPathRebuilder { get; set; }

        internal bool IsPredicate =>
            this.Type == BsonExpressionType.Equal ||
            this.Type == BsonExpressionType.Like ||
            this.Type == BsonExpressionType.Between ||
            this.Type == BsonExpressionType.GreaterThan ||
            this.Type == BsonExpressionType.GreaterThanOrEqual ||
            this.Type == BsonExpressionType.LessThan ||
            this.Type == BsonExpressionType.LessThanOrEqual ||
            this.Type == BsonExpressionType.NotEqual ||
            this.Type == BsonExpressionType.In;

        internal bool IsIndexable =>
            this.Fields.Count > 0 &&
            this.IsImmutable == true &&
            (this.Parameters?.Count ?? 0) == 0;

        internal bool IsValue =>
            this.Fields.Count == 0;

        internal bool IsANY =>
            this.IsPredicate && this.IsAnyOperator;

        internal static readonly BsonExpression ZeroConstant = new BsonExpression
        {
            Type = BsonExpressionType.Int,
            Source = "0",
            IsScalar = true,
            IsImmutable = true,
            Parameters = new BsonDocument(),
            Fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            Node = new ConstNode(new BsonValue(0))
        };

        internal string DefaultFieldName()
        {
            var name = string.Join("_", this.Fields.Where(x => x != "$"));
            return string.IsNullOrEmpty(name) ? "expr" : name;
        }

        internal BsonExpression()
        {
        }

        public static implicit operator String(BsonExpression expr) => expr.Source;

        public static implicit operator BsonExpression(String expr) => BsonExpression.Create(expr);

        #region Execute Enumerable

        public IEnumerable<BsonValue> Execute(Collation collation = null)
        {
            var root = new BsonDocument();
            var source = new BsonDocument[] { root };
            return this.Execute(source, root, root, collation);
        }

        public IEnumerable<BsonValue> Execute(BsonDocument root, Collation collation = null)
        {
            if (root == null) throw new ArgumentNullException(nameof(root));

            var source = new BsonDocument[] { root };
            return this.Execute(source, root, root, collation);
        }

        public IEnumerable<BsonValue> Execute(IEnumerable<BsonDocument> source, Collation collation = null)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            return this.Execute(source, null, null, collation);
        }

        internal IEnumerable<BsonValue> Execute(IEnumerable<BsonDocument> source, BsonDocument root, BsonValue current, Collation collation)
        {
            var ctx = new EvalContext
            {
                Source = source,
                Root = root,
                Current = current,
                Collation = collation ?? Collation.Binary,
                Parameters = this.Parameters
            };

            if (this.IsScalar)
            {
                yield return Node.EvalScalar(ctx);
            }
            else
            {
                foreach (var value in Node.EvalMulti(ctx))
                {
                    yield return value;
                }
            }
        }

        internal IEnumerable<BsonValue> GetIndexKeys(BsonDocument doc, Collation collation)
        {
            return this.Execute(doc, collation).Distinct();
        }

        #endregion

        #region ExecuteScalar

        public BsonValue ExecuteScalar(Collation collation = null)
        {
            var root = new BsonDocument();
            var source = new BsonDocument[] { };
            return this.ExecuteScalar(source, root, root, collation);
        }

        public BsonValue ExecuteScalar(BsonDocument root, Collation collation = null)
        {
            if (root == null) throw new ArgumentNullException(nameof(root));

            var source = new BsonDocument[] { root };
            return this.ExecuteScalar(source, root, root, collation);
        }

        public BsonValue ExecuteScalar(IEnumerable<BsonDocument> source, Collation collation = null)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            return this.ExecuteScalar(source, null, null, collation);
        }

        internal BsonValue ExecuteScalar(IEnumerable<BsonDocument> source, BsonDocument root, BsonValue current, Collation collation)
        {
            if (!this.IsScalar)
            {
                throw new PicoException(0, $"Expression `{this.Source}` is not a scalar expression and can return more than one result");
            }

            var ctx = new EvalContext
            {
                Source = source,
                Root = root,
                Current = current,
                Collation = collation ?? Collation.Binary,
                Parameters = this.Parameters
            };

            return Node.EvalScalar(ctx);
        }

        #endregion

        #region Static method

        public static BsonExpression Create(string expression) => Create(expression, new BsonDocument());

        public static BsonExpression Create(string expression, params BsonValue[] args)
        {
            var parameters = new BsonDocument();
            for (var i = 0; i < args.Length; i++)
            {
                parameters[i.ToString()] = args[i];
            }
            return Create(expression, parameters);
        }

        public static BsonExpression Create(string expression, BsonDocument parameters)
        {
            if (string.IsNullOrWhiteSpace(expression)) throw new ArgumentNullException(nameof(expression));

            var tokenizer = new Tokenizer(expression);
            var expr = Create(tokenizer, BsonExpressionParserMode.Full, parameters ?? new BsonDocument());
            tokenizer.LookAhead().Expect(TokenType.EOF);

            return expr;
        }

        internal static BsonExpression Create(Tokenizer tokenizer, BsonExpressionParserMode mode, BsonDocument parameters)
        {
            if (tokenizer == null) throw new ArgumentNullException(nameof(tokenizer));
            return ParseAndCompile(tokenizer, mode, parameters ?? new BsonDocument(), DocumentScope.Root);
        }

        internal static BsonExpression ParseAndCompile(Tokenizer tokenizer, BsonExpressionParserMode mode, BsonDocument parameters, DocumentScope scope)
        {
            if (tokenizer == null) throw new ArgumentNullException(nameof(tokenizer));
            parameters = parameters ?? new BsonDocument();

            var expr =
                mode == BsonExpressionParserMode.Full ? BsonExpressionParser.ParseFullExpression(tokenizer, parameters, scope) :
                mode == BsonExpressionParserMode.Single ? BsonExpressionParser.ParseSingleExpression(tokenizer, parameters, scope) :
                mode == BsonExpressionParserMode.SelectDocument ? BsonExpressionParser.ParseSelectDocumentBuilder(tokenizer, parameters) :
                BsonExpressionParser.ParseUpdateDocumentBuilder(tokenizer, parameters);

            return expr;
        }

        internal static void SetParameters(BsonExpression expr, BsonDocument parameters)
        {
            expr.Parameters = parameters;
            if (expr.Left != null) SetParameters(expr.Left, parameters);
            if (expr.Right != null) SetParameters(expr.Right, parameters);
        }

        public static readonly BsonExpression Root = Create("$");

        #endregion

        public override string ToString()
        {
            return $"`{this.Source}` [{this.Type}]";
        }
    }
}
