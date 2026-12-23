using System;
using System.Collections.Generic;

namespace LiteDB.AOT
{
    /// <summary>
    /// Runtime evaluation context for AST expression nodes. Replaces System.Linq.Expressions parameters.
    /// </summary>
    internal sealed class EvalContext
    {
        public IEnumerable<BsonDocument> Source;
        public BsonDocument Root;
        public BsonValue Current;
        public Collation Collation;
        public BsonDocument Parameters;
    }

    /// <summary>
    /// Base class for interpreted AST nodes. Pure C# virtual dispatch, zero dynamic code generation.
    /// </summary>
    internal abstract class ExprNode
    {
        public abstract bool IsScalar { get; }

        public abstract BsonValue EvalScalar(EvalContext ctx);

        public virtual IEnumerable<BsonValue> EvalMulti(EvalContext ctx)
        {
            yield return this.EvalScalar(ctx);
        }
    }

    internal sealed class ConstNode : ExprNode
    {
        private readonly BsonValue _value;
        public ConstNode(BsonValue value) { _value = value; }
        public override bool IsScalar => true;
        public override BsonValue EvalScalar(EvalContext ctx) => _value;
    }

    internal sealed class ParameterNode : ExprNode
    {
        private readonly string _name;
        public ParameterNode(string name) { _name = name; }
        public override bool IsScalar => true;
        public override BsonValue EvalScalar(EvalContext ctx) =>
            BsonExpressionOperators.PARAMETER_PATH(ctx.Parameters, _name);
    }

    internal sealed class SourceNode : ExprNode
    {
        public override bool IsScalar => false;
        public override BsonValue EvalScalar(EvalContext ctx) =>
            throw new InvalidOperationException("Source expression is not scalar");

        public override IEnumerable<BsonValue> EvalMulti(EvalContext ctx)
        {
            foreach (var doc in ctx.Source)
            {
                yield return doc;
            }
        }
    }

    internal enum PathStepKind : byte
    {
        Member = 0,
        Index = 1,
        Filter = 2
    }

    internal sealed class PathStep
    {
        public PathStepKind Kind;
        public string Name;
        public int Index;
        public BsonExpression SubExpression; // inner expression for Parameter index or filter body
    }

    /// <summary>
    /// JSON-path navigation chain starting from root ($) or current (@).
    /// When the last step is Filter, path is non-scalar and yields all matching items.
    /// </summary>
    internal sealed class PathNode : ExprNode
    {
        private readonly bool _fromRoot;
        private readonly PathStep[] _steps;
        private readonly bool _endsWithFilter;

        public PathNode(bool fromRoot, PathStep[] steps, bool endsWithFilter)
        {
            _fromRoot = fromRoot;
            _steps = steps;
            _endsWithFilter = endsWithFilter;
        }

        public override bool IsScalar => !_endsWithFilter;

        public override BsonValue EvalScalar(EvalContext ctx)
        {
            var val = EvaluatePrefix(ctx, _steps.Length);
            return val;
        }

        public override IEnumerable<BsonValue> EvalMulti(EvalContext ctx)
        {
            if (!_endsWithFilter)
            {
                yield return this.EvalScalar(ctx);
                yield break;
            }

            var val = EvaluatePrefix(ctx, _steps.Length - 1);
            var last = _steps[_steps.Length - 1];
            foreach (var item in BsonExpressionOperators.ARRAY_FILTER(val, last.Index, last.SubExpression, ctx.Root, ctx.Collation, ctx.Parameters))
            {
                yield return item;
            }
        }

        private BsonValue EvaluatePrefix(EvalContext ctx, int count)
        {
            BsonValue val = _fromRoot ? ctx.Root : ctx.Current;

            for (var i = 0; i < count; i++)
            {
                var step = _steps[i];
                switch (step.Kind)
                {
                    case PathStepKind.Member:
                        val = BsonExpressionOperators.MEMBER_PATH(val, step.Name);
                        break;
                    case PathStepKind.Index:
                        val = BsonExpressionOperators.ARRAY_INDEX(val, step.Index, step.SubExpression ?? BsonExpression.ZeroConstant, ctx.Root, ctx.Collation, ctx.Parameters);
                        break;
                    case PathStepKind.Filter:
                        // only valid when part of EvalMulti prefix (should not happen in scalar chain)
                        throw new InvalidOperationException("Unexpected array filter in scalar path");
                }
            }

            return val;
        }
    }

    internal sealed class ItemsNode : ExprNode
    {
        private readonly ExprNode _inner;
        public ItemsNode(ExprNode inner) { _inner = inner; }
        public override bool IsScalar => false;

        public override BsonValue EvalScalar(EvalContext ctx) =>
            throw new InvalidOperationException("ITEMS expression is not scalar");

        public override IEnumerable<BsonValue> EvalMulti(EvalContext ctx) =>
            BsonExpressionMethods.ITEMS(_inner.EvalScalar(ctx));
    }

    internal sealed class ArrayWrapNode : ExprNode
    {
        private readonly ExprNode _inner;
        public ArrayWrapNode(ExprNode inner) { _inner = inner; }
        public override bool IsScalar => true;
        public override BsonValue EvalScalar(EvalContext ctx) =>
            BsonExpressionMethods.ARRAY(_inner.EvalMulti(ctx));
    }

    internal enum BinaryOpKind : byte
    {
        Add, Subtract, Multiply, Divide, Modulo,
        EQ, NEQ, GT, GTE, LT, LTE, LIKE, BETWEEN, IN,
        EQ_ANY, NEQ_ANY, GT_ANY, GTE_ANY, LT_ANY, LTE_ANY, LIKE_ANY, BETWEEN_ANY, IN_ANY,
        EQ_ALL, NEQ_ALL, GT_ALL, GTE_ALL, LT_ALL, LTE_ALL, LIKE_ALL, BETWEEN_ALL, IN_ALL
    }

    internal sealed class BinaryOpNode : ExprNode
    {
        private readonly BinaryOpKind _op;
        private readonly ExprNode _left;
        private readonly ExprNode _right;

        public BinaryOpNode(BinaryOpKind op, ExprNode left, ExprNode right)
        {
            _op = op;
            _left = left;
            _right = right;
        }

        public override bool IsScalar => true;

        public override BsonValue EvalScalar(EvalContext ctx)
        {
            var col = ctx.Collation;
            switch (_op)
            {
                case BinaryOpKind.Add: return BsonExpressionOperators.ADD(_left.EvalScalar(ctx), _right.EvalScalar(ctx));
                case BinaryOpKind.Subtract: return BsonExpressionOperators.MINUS(_left.EvalScalar(ctx), _right.EvalScalar(ctx));
                case BinaryOpKind.Multiply: return BsonExpressionOperators.MULTIPLY(_left.EvalScalar(ctx), _right.EvalScalar(ctx));
                case BinaryOpKind.Divide: return BsonExpressionOperators.DIVIDE(_left.EvalScalar(ctx), _right.EvalScalar(ctx));
                case BinaryOpKind.Modulo: return BsonExpressionOperators.MOD(_left.EvalScalar(ctx), _right.EvalScalar(ctx));
                case BinaryOpKind.EQ: return BsonExpressionOperators.EQ(col, _left.EvalScalar(ctx), _right.EvalScalar(ctx));
                case BinaryOpKind.NEQ: return BsonExpressionOperators.NEQ(col, _left.EvalScalar(ctx), _right.EvalScalar(ctx));
                case BinaryOpKind.GT: return BsonExpressionOperators.GT(_left.EvalScalar(ctx), _right.EvalScalar(ctx));
                case BinaryOpKind.GTE: return BsonExpressionOperators.GTE(_left.EvalScalar(ctx), _right.EvalScalar(ctx));
                case BinaryOpKind.LT: return BsonExpressionOperators.LT(_left.EvalScalar(ctx), _right.EvalScalar(ctx));
                case BinaryOpKind.LTE: return BsonExpressionOperators.LTE(col, _left.EvalScalar(ctx), _right.EvalScalar(ctx));
                case BinaryOpKind.LIKE: return BsonExpressionOperators.LIKE(col, _left.EvalScalar(ctx), _right.EvalScalar(ctx));
                case BinaryOpKind.BETWEEN: return BsonExpressionOperators.BETWEEN(col, _left.EvalScalar(ctx), _right.EvalScalar(ctx));
                case BinaryOpKind.IN: return BsonExpressionOperators.IN(col, _left.EvalScalar(ctx), _right.EvalScalar(ctx));
            }

            // Quantified operators (ANY / ALL) — evaluate left via ITEMS semantics when left node is enumerable.
            var leftSeq = _left.EvalMulti(ctx);
            var rightVal = _right.EvalScalar(ctx);

            switch (_op)
            {
                case BinaryOpKind.EQ_ANY: return BsonExpressionOperators.EQ_ANY(col, leftSeq, rightVal);
                case BinaryOpKind.NEQ_ANY: return BsonExpressionOperators.NEQ_ANY(col, leftSeq, rightVal);
                case BinaryOpKind.GT_ANY: return BsonExpressionOperators.GT_ANY(col, leftSeq, rightVal);
                case BinaryOpKind.GTE_ANY: return BsonExpressionOperators.GTE_ANY(col, leftSeq, rightVal);
                case BinaryOpKind.LT_ANY: return BsonExpressionOperators.LT_ANY(col, leftSeq, rightVal);
                case BinaryOpKind.LTE_ANY: return BsonExpressionOperators.LTE_ANY(col, leftSeq, rightVal);
                case BinaryOpKind.LIKE_ANY: return BsonExpressionOperators.LIKE_ANY(col, leftSeq, rightVal);
                case BinaryOpKind.BETWEEN_ANY: return BsonExpressionOperators.BETWEEN_ANY(col, leftSeq, rightVal);
                case BinaryOpKind.IN_ANY: return BsonExpressionOperators.IN_ANY(col, leftSeq, rightVal);

                case BinaryOpKind.EQ_ALL: return BsonExpressionOperators.EQ_ALL(col, leftSeq, rightVal);
                case BinaryOpKind.NEQ_ALL: return BsonExpressionOperators.NEQ_ALL(col, leftSeq, rightVal);
                case BinaryOpKind.GT_ALL: return BsonExpressionOperators.GT_ALL(col, leftSeq, rightVal);
                case BinaryOpKind.GTE_ALL: return BsonExpressionOperators.GTE_ALL(col, leftSeq, rightVal);
                case BinaryOpKind.LT_ALL: return BsonExpressionOperators.LT_ALL(col, leftSeq, rightVal);
                case BinaryOpKind.LTE_ALL: return BsonExpressionOperators.LTE_ALL(col, leftSeq, rightVal);
                case BinaryOpKind.LIKE_ALL: return BsonExpressionOperators.LIKE_ALL(col, leftSeq, rightVal);
                case BinaryOpKind.BETWEEN_ALL: return BsonExpressionOperators.BETWEEN_ALL(col, leftSeq, rightVal);
                case BinaryOpKind.IN_ALL: return BsonExpressionOperators.IN_ALL(col, leftSeq, rightVal);
            }

            throw new NotSupportedException(_op.ToString());
        }

        public override IEnumerable<BsonValue> EvalMulti(EvalContext ctx)
        {
            yield return this.EvalScalar(ctx);
        }
    }

    internal sealed class LogicNode : ExprNode
    {
        private readonly bool _isAnd;
        private readonly ExprNode _left;
        private readonly ExprNode _right;

        public LogicNode(bool isAnd, ExprNode left, ExprNode right)
        {
            _isAnd = isAnd;
            _left = left;
            _right = right;
        }

        public override bool IsScalar => _left.IsScalar && _right.IsScalar;

        public override BsonValue EvalScalar(EvalContext ctx)
        {
            if (_isAnd)
            {
                return new BsonValue(_left.EvalScalar(ctx).AsBoolean && _right.EvalScalar(ctx).AsBoolean);
            }

            return new BsonValue(_left.EvalScalar(ctx).AsBoolean || _right.EvalScalar(ctx).AsBoolean);
        }
    }

    /// <summary>
    /// Evaluates an inner node against its own parameter document, so separately created expressions
    /// combined into one AST (for example via NanoQuery.And/Or) do not share/overwrite each other's @0, @1 placeholders.
    /// </summary>
    internal sealed class ParamScopeNode : ExprNode
    {
        private readonly ExprNode _inner;
        private readonly BsonDocument _parameters;

        public ParamScopeNode(ExprNode inner, BsonDocument parameters)
        {
            _inner = inner;
            _parameters = parameters;
        }

        public override bool IsScalar => _inner.IsScalar;

        private EvalContext Scope(EvalContext ctx) => new EvalContext
        {
            Source = ctx.Source,
            Root = ctx.Root,
            Current = ctx.Current,
            Collation = ctx.Collation,
            Parameters = _parameters ?? ctx.Parameters
        };

        public override BsonValue EvalScalar(EvalContext ctx) => _inner.EvalScalar(this.Scope(ctx));

        public override IEnumerable<BsonValue> EvalMulti(EvalContext ctx) => _inner.EvalMulti(this.Scope(ctx));
    }

    internal sealed class DocumentNode : ExprNode
    {
        private readonly string[] _keys;
        private readonly ExprNode[] _values;

        public DocumentNode(string[] keys, ExprNode[] values)
        {
            _keys = keys;
            _values = values;
        }

        public override bool IsScalar => true;

        public override BsonValue EvalScalar(EvalContext ctx)
        {
            var values = new BsonValue[_values.Length];
            for (var i = 0; i < _values.Length; i++)
            {
                values[i] = _values[i].EvalScalar(ctx);
            }
            return BsonExpressionOperators.DOCUMENT_INIT(_keys, values);
        }
    }

    internal sealed class ArrayInitNode : ExprNode
    {
        private readonly ExprNode[] _values;

        public ArrayInitNode(ExprNode[] values) { _values = values; }

        public override bool IsScalar => true;

        public override BsonValue EvalScalar(EvalContext ctx)
        {
            var values = new BsonValue[_values.Length];
            for (var i = 0; i < _values.Length; i++)
            {
                values[i] = _values[i].EvalScalar(ctx);
            }
            return BsonExpressionOperators.ARRAY_INIT(values);
        }
    }

    internal enum ParamKind : byte
    {
        Scalar = 0,
        Enumerable = 1
    }

    internal sealed class MethodDescriptor
    {
        public string Key;
        public bool ReturnsEnumerable;
        public bool IsVolatile;
        public bool HasCollation;
        public ParamKind[] ParamKinds;
        public Func<EvalContext, CallArgs, BsonValue> Scalar;
        public Func<EvalContext, CallArgs, IEnumerable<BsonValue>> Multi;
    }

    internal struct CallArgs
    {
        public BsonValue[] V;
        public IEnumerable<BsonValue>[] S;
    }

    internal sealed class MethodCallNode : ExprNode
    {
        private readonly MethodDescriptor _desc;
        private readonly ExprNode[] _args;

        public MethodCallNode(MethodDescriptor desc, ExprNode[] args)
        {
            _desc = desc;
            _args = args;
        }

        public override bool IsScalar => !_desc.ReturnsEnumerable;

        private CallArgs EvaluateArgs(EvalContext ctx)
        {
            var ca = new CallArgs
            {
                V = new BsonValue[_args.Length],
                S = new IEnumerable<BsonValue>[_args.Length]
            };

            for (var i = 0; i < _args.Length; i++)
            {
                if (_desc.ParamKinds[i] == ParamKind.Scalar)
                {
                    ca.V[i] = _args[i].EvalScalar(ctx);
                }
                else
                {
                    ca.S[i] = _args[i].EvalMulti(ctx);
                }
            }

            return ca;
        }

        public override BsonValue EvalScalar(EvalContext ctx) =>
            _desc.Scalar(ctx, this.EvaluateArgs(ctx));

        public override IEnumerable<BsonValue> EvalMulti(EvalContext ctx) =>
            _desc.Multi(ctx, this.EvaluateArgs(ctx));
    }

    internal sealed class ConditionalNode : ExprNode
    {
        private readonly ExprNode _test;
        private readonly ExprNode _ifTrue;
        private readonly ExprNode _ifFalse;

        public ConditionalNode(ExprNode test, ExprNode ifTrue, ExprNode ifFalse)
        {
            _test = test;
            _ifTrue = ifTrue;
            _ifFalse = ifFalse;
        }

        public override bool IsScalar => _test.IsScalar && _ifTrue.IsScalar && _ifFalse.IsScalar;

        public override BsonValue EvalScalar(EvalContext ctx) =>
            _test.EvalScalar(ctx).AsBoolean ? _ifTrue.EvalScalar(ctx) : _ifFalse.EvalScalar(ctx);
    }

    internal sealed class LambdaFunctionNode : ExprNode
    {
        private readonly BsonExpressionType _kind; // Map, Filter, Sort
        private readonly ExprNode _input;
        private readonly BsonExpression _lambda;
        private readonly ExprNode _order; // SORT extra order parameter (nullable)

        public LambdaFunctionNode(BsonExpressionType kind, ExprNode input, BsonExpression lambda, ExprNode order)
        {
            _kind = kind;
            _input = input;
            _lambda = lambda;
            _order = order;
        }

        public override bool IsScalar => false;

        public override BsonValue EvalScalar(EvalContext ctx) =>
            throw new InvalidOperationException($"{_kind} expression is not scalar");

        public override IEnumerable<BsonValue> EvalMulti(EvalContext ctx)
        {
            var input = _input.EvalMulti(ctx);

            switch (_kind)
            {
                case BsonExpressionType.Map:
                    return BsonExpressionFunctions.MAP(ctx.Root, ctx.Collation, ctx.Parameters, input, _lambda);
                case BsonExpressionType.Filter:
                    return BsonExpressionFunctions.FILTER(ctx.Root, ctx.Collation, ctx.Parameters, input, _lambda);
                case BsonExpressionType.Sort:
                    if (_order != null)
                    {
                        var orderVal = _order.EvalScalar(ctx);
                        return BsonExpressionFunctions.SORT(ctx.Root, ctx.Collation, ctx.Parameters, input, _lambda, orderVal);
                    }
                    return BsonExpressionFunctions.SORT(ctx.Root, ctx.Collation, ctx.Parameters, input, _lambda);
            }

            throw new NotSupportedException(_kind.ToString());
        }
    }

}
