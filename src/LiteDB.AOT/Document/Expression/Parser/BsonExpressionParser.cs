using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using static LiteDB.AOT.Constants;

namespace LiteDB.AOT
{
    internal enum BsonExpressionParserMode { Full, Single, SelectDocument, UpdateDocument }

    /// <summary>
    /// Parses BSON expression strings into AST nodes (no System.Linq.Expressions, no reflection).
    /// Preserves upstream Source string formatting, Left/Right linkage, Fields, IsScalar and IsImmutable semantics.
    /// </summary>
    internal class BsonExpressionParser
    {
        private sealed class OperatorInfo
        {
            public string Format;
            public BsonExpressionType Type;
            public string MethodName; // null for AND/OR
            public bool IsAny;
        }

        private static readonly KeyValuePair<string, OperatorInfo>[] _operators =
        {
            new KeyValuePair<string, OperatorInfo>("%", new OperatorInfo { Format = "%", Type = BsonExpressionType.Modulo, MethodName = "MOD" }),
            new KeyValuePair<string, OperatorInfo>("/", new OperatorInfo { Format = "/", Type = BsonExpressionType.Divide, MethodName = "DIVIDE" }),
            new KeyValuePair<string, OperatorInfo>("*", new OperatorInfo { Format = "*", Type = BsonExpressionType.Multiply, MethodName = "MULTIPLY" }),
            new KeyValuePair<string, OperatorInfo>("+", new OperatorInfo { Format = "+", Type = BsonExpressionType.Add, MethodName = "ADD" }),
            new KeyValuePair<string, OperatorInfo>("-", new OperatorInfo { Format = "-", Type = BsonExpressionType.Subtract, MethodName = "MINUS" }),

            new KeyValuePair<string, OperatorInfo>("LIKE", new OperatorInfo { Format = " LIKE ", Type = BsonExpressionType.Like, MethodName = "LIKE" }),
            new KeyValuePair<string, OperatorInfo>("BETWEEN", new OperatorInfo { Format = " BETWEEN ", Type = BsonExpressionType.Between, MethodName = "BETWEEN" }),
            new KeyValuePair<string, OperatorInfo>("IN", new OperatorInfo { Format = " IN ", Type = BsonExpressionType.In, MethodName = "IN" }),
            new KeyValuePair<string, OperatorInfo>(">", new OperatorInfo { Format = ">", Type = BsonExpressionType.GreaterThan, MethodName = "GT" }),
            new KeyValuePair<string, OperatorInfo>(">=", new OperatorInfo { Format = ">=", Type = BsonExpressionType.GreaterThanOrEqual, MethodName = "GTE" }),
            new KeyValuePair<string, OperatorInfo>("<", new OperatorInfo { Format = "<", Type = BsonExpressionType.LessThan, MethodName = "LT" }),
            new KeyValuePair<string, OperatorInfo>("<=", new OperatorInfo { Format = "<=", Type = BsonExpressionType.LessThanOrEqual, MethodName = "LTE" }),
            new KeyValuePair<string, OperatorInfo>("!=", new OperatorInfo { Format = "!=", Type = BsonExpressionType.NotEqual, MethodName = "NEQ" }),
            new KeyValuePair<string, OperatorInfo>("=", new OperatorInfo { Format = "=", Type = BsonExpressionType.Equal, MethodName = "EQ" }),

            new KeyValuePair<string, OperatorInfo>("ANY LIKE", new OperatorInfo { Format = " ANY LIKE ", Type = BsonExpressionType.Like, MethodName = "LIKE_ANY", IsAny = true }),
            new KeyValuePair<string, OperatorInfo>("ANY BETWEEN", new OperatorInfo { Format = " ANY BETWEEN ", Type = BsonExpressionType.Between, MethodName = "BETWEEN_ANY", IsAny = true }),
            new KeyValuePair<string, OperatorInfo>("ANY IN", new OperatorInfo { Format = " ANY IN ", Type = BsonExpressionType.In, MethodName = "IN_ANY", IsAny = true }),
            new KeyValuePair<string, OperatorInfo>("ANY >", new OperatorInfo { Format = " ANY>", Type = BsonExpressionType.GreaterThan, MethodName = "GT_ANY", IsAny = true }),
            new KeyValuePair<string, OperatorInfo>("ANY >=", new OperatorInfo { Format = " ANY>=", Type = BsonExpressionType.GreaterThanOrEqual, MethodName = "GTE_ANY", IsAny = true }),
            new KeyValuePair<string, OperatorInfo>("ANY <", new OperatorInfo { Format = " ANY<", Type = BsonExpressionType.LessThan, MethodName = "LT_ANY", IsAny = true }),
            new KeyValuePair<string, OperatorInfo>("ANY <=", new OperatorInfo { Format = " ANY<=", Type = BsonExpressionType.LessThanOrEqual, MethodName = "LTE_ANY", IsAny = true }),
            new KeyValuePair<string, OperatorInfo>("ANY !=", new OperatorInfo { Format = " ANY!=", Type = BsonExpressionType.NotEqual, MethodName = "NEQ_ANY", IsAny = true }),
            new KeyValuePair<string, OperatorInfo>("ANY =", new OperatorInfo { Format = " ANY=", Type = BsonExpressionType.Equal, MethodName = "EQ_ANY", IsAny = true }),

            new KeyValuePair<string, OperatorInfo>("ALL LIKE", new OperatorInfo { Format = " ALL LIKE ", Type = BsonExpressionType.Like, MethodName = "LIKE_ALL" }),
            new KeyValuePair<string, OperatorInfo>("ALL BETWEEN", new OperatorInfo { Format = " ALL BETWEEN ", Type = BsonExpressionType.Between, MethodName = "BETWEEN_ALL" }),
            new KeyValuePair<string, OperatorInfo>("ALL IN", new OperatorInfo { Format = " ALL IN ", Type = BsonExpressionType.In, MethodName = "IN_ALL" }),
            new KeyValuePair<string, OperatorInfo>("ALL >", new OperatorInfo { Format = " ALL>", Type = BsonExpressionType.GreaterThan, MethodName = "GT_ALL" }),
            new KeyValuePair<string, OperatorInfo>("ALL >=", new OperatorInfo { Format = " ALL>=", Type = BsonExpressionType.GreaterThanOrEqual, MethodName = "GTE_ALL" }),
            new KeyValuePair<string, OperatorInfo>("ALL <", new OperatorInfo { Format = " ALL<", Type = BsonExpressionType.LessThan, MethodName = "LT_ALL" }),
            new KeyValuePair<string, OperatorInfo>("ALL <=", new OperatorInfo { Format = " ALL<=", Type = BsonExpressionType.LessThanOrEqual, MethodName = "LTE_ALL" }),
            new KeyValuePair<string, OperatorInfo>("ALL !=", new OperatorInfo { Format = " ALL!=", Type = BsonExpressionType.NotEqual, MethodName = "NEQ_ALL" }),
            new KeyValuePair<string, OperatorInfo>("ALL =", new OperatorInfo { Format = " ALL=", Type = BsonExpressionType.Equal, MethodName = "EQ_ALL" }),

            new KeyValuePair<string, OperatorInfo>("AND", new OperatorInfo { Format = " AND ", Type = BsonExpressionType.And }),
            new KeyValuePair<string, OperatorInfo>("OR", new OperatorInfo { Format = " OR ", Type = BsonExpressionType.Or })
        };

        private static BinaryOpKind GetBinaryOpKind(string methodName)
        {
            switch (methodName)
            {
                case "ADD": return BinaryOpKind.Add;
                case "MINUS": return BinaryOpKind.Subtract;
                case "MULTIPLY": return BinaryOpKind.Multiply;
                case "DIVIDE": return BinaryOpKind.Divide;
                case "MOD": return BinaryOpKind.Modulo;
                case "EQ": return BinaryOpKind.EQ;
                case "NEQ": return BinaryOpKind.NEQ;
                case "GT": return BinaryOpKind.GT;
                case "GTE": return BinaryOpKind.GTE;
                case "LT": return BinaryOpKind.LT;
                case "LTE": return BinaryOpKind.LTE;
                case "LIKE": return BinaryOpKind.LIKE;
                case "BETWEEN": return BinaryOpKind.BETWEEN;
                case "IN": return BinaryOpKind.IN;
                case "EQ_ANY": return BinaryOpKind.EQ_ANY;
                case "NEQ_ANY": return BinaryOpKind.NEQ_ANY;
                case "GT_ANY": return BinaryOpKind.GT_ANY;
                case "GTE_ANY": return BinaryOpKind.GTE_ANY;
                case "LT_ANY": return BinaryOpKind.LT_ANY;
                case "LTE_ANY": return BinaryOpKind.LTE_ANY;
                case "LIKE_ANY": return BinaryOpKind.LIKE_ANY;
                case "BETWEEN_ANY": return BinaryOpKind.BETWEEN_ANY;
                case "IN_ANY": return BinaryOpKind.IN_ANY;
                case "EQ_ALL": return BinaryOpKind.EQ_ALL;
                case "NEQ_ALL": return BinaryOpKind.NEQ_ALL;
                case "GT_ALL": return BinaryOpKind.GT_ALL;
                case "GTE_ALL": return BinaryOpKind.GTE_ALL;
                case "LT_ALL": return BinaryOpKind.LT_ALL;
                case "LTE_ALL": return BinaryOpKind.LTE_ALL;
                case "LIKE_ALL": return BinaryOpKind.LIKE_ALL;
                case "BETWEEN_ALL": return BinaryOpKind.BETWEEN_ALL;
                case "IN_ALL": return BinaryOpKind.IN_ALL;
            }
            throw new NotSupportedException(methodName);
        }

        public static BsonExpression ParseFullExpression(Tokenizer tokenizer, BsonDocument parameters, DocumentScope scope)
        {
            var first = ParseSingleExpression(tokenizer, parameters, scope);
            var values = new List<BsonExpression> { first };
            var ops = new List<string>();

            while (!tokenizer.EOF)
            {
                var op = ReadOperant(tokenizer);

                if (op == null) break;

                var expr = ParseSingleExpression(tokenizer, parameters, scope);

                if (op.EndsWith("BETWEEN", StringComparison.OrdinalIgnoreCase))
                {
                    var and = tokenizer.ReadToken(true).Expect("AND");
                    var expr2 = ParseSingleExpression(tokenizer, parameters, scope);
                    expr = NewArray(expr, expr2);
                }

                values.Add(expr);
                ops.Add(op.ToUpperInvariant());
            }

            var order = 0;

            while (values.Count >= 2)
            {
                var op = _operators[order];
                var n = ops.IndexOf(op.Key);

                if (n == -1)
                {
                    order++;
                }
                else
                {
                    var left = values.ElementAt(n);
                    var right = values.ElementAt(n + 1);
                    var info = op.Value;

                    var isLeftEnum = op.Key.StartsWith("ALL") || op.Key.StartsWith("ANY");

                    if (isLeftEnum && left.IsScalar) left = ConvertToEnumerable(left);
                    if (!isLeftEnum && !left.IsScalar) throw new LiteException(0, $"Left expression `{left.Source}` returns more than one result. Try use ANY or ALL before operant.");
                    if (!isLeftEnum && !right.IsScalar) throw new LiteException(0, $"Left expression `{right.Source}` must return a single value");
                    if (right.IsScalar == false) throw new LiteException(0, $"Right expression `{right.Source}` must return a single value");

                    BsonExpression result;

                    if (info.Type == BsonExpressionType.And || info.Type == BsonExpressionType.Or)
                    {
                        result = CreateLogicExpression(info.Type, left, right);
                    }
                    else
                    {
                        result = new BsonExpression
                        {
                            Type = info.Type,
                            Parameters = parameters,
                            IsImmutable = left.IsImmutable && right.IsImmutable,
                            UseSource = left.UseSource || right.UseSource,
                            IsScalar = true,
                            Fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase).AddRange(left.Fields).AddRange(right.Fields),
                            Node = new BinaryOpNode(GetBinaryOpKind(info.MethodName), left.Node, right.Node),
                            Left = left,
                            Right = right,
                            IsAnyOperator = info.IsAny,
                            Source = left.Source + info.Format + right.Source
                        };
                    }

                    values.Insert(n, result);
                    values.RemoveRange(n + 1, 2);
                    ops.RemoveAt(n);
                }
            }

            return values.Single();
        }

        public static BsonExpression ParseSingleExpression(Tokenizer tokenizer, BsonDocument parameters, DocumentScope scope)
        {
            var token = tokenizer.ReadToken();

            return
                TryParseDouble(tokenizer, parameters) ??
                TryParseInt(tokenizer, parameters) ??
                TryParseBool(tokenizer, parameters) ??
                TryParseNull(tokenizer, parameters) ??
                TryParseString(tokenizer, parameters) ??
                TryParseSource(tokenizer, parameters, scope) ??
                TryParseDocument(tokenizer, parameters, scope) ??
                TryParseArray(tokenizer, parameters, scope) ??
                TryParseParameter(tokenizer, parameters, scope) ??
                TryParseInnerExpression(tokenizer, parameters, scope) ??
                TryParseFunction(tokenizer, parameters, scope) ??
                TryParseMethodCall(tokenizer, parameters, scope) ??
                TryParsePath(tokenizer, parameters, scope) ??
                throw LiteException.UnexpectedToken(token);
        }

        public static BsonExpression ParseSelectDocumentBuilder(Tokenizer tokenizer, BsonDocument parameters)
        {
            var fields = new List<KeyValuePair<string, BsonExpression>>();
            var names = new HashSet<string>();
            var counter = 1;

            bool stop(Token t) => t.Is("FROM") || t.Is("INTO") || t.Type == TokenType.EOF || t.Type == TokenType.SemiColon;

            void Add(string alias, BsonExpression expr)
            {
                if (names.Contains(alias)) alias += counter++;

                names.Add(alias);

                if (!expr.IsScalar) expr = ConvertToArray(expr);

                fields.Add(new KeyValuePair<string, BsonExpression>(alias, expr));
            };

            while (true)
            {
                var expr = ParseFullExpression(tokenizer, parameters, DocumentScope.Root);
                var next = tokenizer.LookAhead();

                if (stop(next))
                {
                    Add(expr.DefaultFieldName(), expr);
                    break;
                }
                if (next.Type == TokenType.Comma)
                {
                    tokenizer.ReadToken();
                    Add(expr.DefaultFieldName(), expr);
                }
                else
                {
                    if (next.Is("AS")) tokenizer.ReadToken();

                    var alias = tokenizer.ReadToken().Expect(TokenType.Word);
                    Add(alias.Value, expr);

                    next = tokenizer.LookAhead();
                    if (stop(next)) break;

                    tokenizer.ReadToken().Expect(TokenType.Comma);
                }
            }

            var first = fields[0].Value;

            if (fields.Count == 1)
            {
                if (first.Type == BsonExpressionType.Path && first.Source == "$") return BsonExpression.Root;
                if (fields.Count == 1 && first.Type == BsonExpressionType.Document) return first;
                if (fields.Count == 1 && first.Type == BsonExpressionType.Call && first.Source.StartsWith("EXTEND")) return first;
            }

            return CreateDocumentExpression(fields.Select(x => x.Key).ToArray(), fields.Select(x => x.Value).ToArray(), parameters,
                "{" + string.Join(",", fields.Select(x => x.Key + ":" + x.Value.Source)) + "}");
        }

        public static BsonExpression ParseUpdateDocumentBuilder(Tokenizer tokenizer, BsonDocument parameters)
        {
            var next = tokenizer.LookAhead();

            if (next.Type == TokenType.OpenBrace)
            {
                tokenizer.ReadToken();
                return TryParseDocument(tokenizer, parameters, DocumentScope.Root);
            }

            var keys = new List<string>();
            var values = new List<BsonExpression>();
            var src = new StringBuilder();
            var isImmutable = true;
            var useSource = false;
            var fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            src.Append("{");

            while (!tokenizer.CheckEOF())
            {
                var key = ReadKey(tokenizer, src);
                tokenizer.ReadToken().Expect(TokenType.Equals);
                src.Append(":");

                var value = ParseFullExpression(tokenizer, parameters, DocumentScope.Root);
                if (!value.IsScalar) value = ConvertToArray(value);

                if (value.IsImmutable == false) isImmutable = false;
                if (value.UseSource) useSource = true;

                fields.AddRange(value.Fields);
                keys.Add(key);
                values.Add(value);
                src.Append(value.Source);

                if (tokenizer.LookAhead().Type == TokenType.Comma)
                {
                    src.Append(tokenizer.ReadToken().Value);
                    continue;
                }
                break;
            }

            src.Append("}");

            var result = CreateDocumentExpression(keys.ToArray(), values.ToArray(), parameters, src.ToString());
            result.IsImmutable = isImmutable;
            result.UseSource = useSource;
            result.Fields = fields;
            return result;
        }

        private static BsonExpression CreateDocumentExpression(string[] keys, BsonExpression[] values, BsonDocument parameters, string source)
        {
            var nodes = new ExprNode[values.Length];
            for (var i = 0; i < values.Length; i++) nodes[i] = values[i].Node;

            return new BsonExpression
            {
                Type = BsonExpressionType.Document,
                Parameters = parameters,
                IsImmutable = values.All(x => x.IsImmutable),
                UseSource = values.Any(x => x.UseSource),
                IsScalar = true,
                Fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase).AddRange(values.SelectMany(x => x.Fields)),
                Node = new DocumentNode(keys, nodes),
                Source = source
            };
        }

        private static BsonExpression TryParseDouble(Tokenizer tokenizer, BsonDocument parameters)
        {
            string value = null;

            if (tokenizer.Current.Type == TokenType.Double)
            {
                value = tokenizer.Current.Value;
            }
            else if (tokenizer.Current.Type == TokenType.Minus)
            {
                var ahead = tokenizer.LookAhead(false);
                if (ahead.Type == TokenType.Double) value = "-" + tokenizer.ReadToken().Value;
            }

            if (value != null)
            {
                var number = Convert.ToDouble(value, CultureInfo.InvariantCulture.NumberFormat);
                return new BsonExpression
                {
                    Type = BsonExpressionType.Double,
                    Parameters = parameters,
                    IsImmutable = true,
                    UseSource = false,
                    IsScalar = true,
                    Fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                    Node = new ConstNode(new BsonValue(number)),
                    Source = number.ToString("0.0########", CultureInfo.InvariantCulture.NumberFormat)
                };
            }

            return null;
        }

        private static BsonExpression TryParseInt(Tokenizer tokenizer, BsonDocument parameters)
        {
            string value = null;

            if (tokenizer.Current.Type == TokenType.Int)
            {
                value = tokenizer.Current.Value;
            }
            else if (tokenizer.Current.Type == TokenType.Minus)
            {
                var ahead = tokenizer.LookAhead(false);
                if (ahead.Type == TokenType.Int) value = "-" + tokenizer.ReadToken().Value;
            }

            if (value != null)
            {
                var isInt32 = Int32.TryParse(value, NumberStyles.Any, CultureInfo.InvariantCulture.NumberFormat, out var i32);
                if (isInt32)
                {
                    return new BsonExpression
                    {
                        Type = BsonExpressionType.Int,
                        Parameters = parameters,
                        IsImmutable = true,
                        UseSource = false,
                        IsScalar = true,
                        Fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                        Node = new ConstNode(new BsonValue(i32)),
                        Source = i32.ToString(CultureInfo.InvariantCulture.NumberFormat)
                    };
                }

                var i64 = Int64.Parse(value, NumberStyles.Any, CultureInfo.InvariantCulture.NumberFormat);
                return new BsonExpression
                {
                    Type = BsonExpressionType.Int,
                    Parameters = parameters,
                    IsImmutable = true,
                    UseSource = false,
                    IsScalar = true,
                    Fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                    Node = new ConstNode(new BsonValue(i64)),
                    Source = i64.ToString(CultureInfo.InvariantCulture.NumberFormat)
                };
            }

            return null;
        }

        private static BsonExpression TryParseBool(Tokenizer tokenizer, BsonDocument parameters)
        {
            if (tokenizer.Current.Type == TokenType.Word && (tokenizer.Current.Is("true") || tokenizer.Current.Is("false")))
            {
                var boolean = Convert.ToBoolean(tokenizer.Current.Value);
                return new BsonExpression
                {
                    Type = BsonExpressionType.Boolean,
                    Parameters = parameters,
                    IsImmutable = true,
                    UseSource = false,
                    IsScalar = true,
                    Fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                    Node = new ConstNode(new BsonValue(boolean)),
                    Source = boolean.ToString().ToLower()
                };
            }

            return null;
        }

        private static BsonExpression TryParseNull(Tokenizer tokenizer, BsonDocument parameters)
        {
            if (tokenizer.Current.Type == TokenType.Word && tokenizer.Current.Is("null"))
            {
                return new BsonExpression
                {
                    Type = BsonExpressionType.Null,
                    Parameters = parameters,
                    IsImmutable = true,
                    UseSource = false,
                    IsScalar = true,
                    Fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                    Node = new ConstNode(BsonValue.Null),
                    Source = "null"
                };
            }

            return null;
        }

        private static BsonExpression TryParseString(Tokenizer tokenizer, BsonDocument parameters)
        {
            if (tokenizer.Current.Type == TokenType.String)
            {
                var bstr = new BsonValue(tokenizer.Current.Value);
                return new BsonExpression
                {
                    Type = BsonExpressionType.String,
                    Parameters = parameters,
                    IsImmutable = true,
                    UseSource = false,
                    IsScalar = true,
                    Fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                    Node = new ConstNode(bstr),
                    Source = JsonSerializer.Serialize(bstr)
                };
            }

            return null;
        }

        private static BsonExpression TryParseDocument(Tokenizer tokenizer, BsonDocument parameters, DocumentScope scope)
        {
            if (tokenizer.Current.Type != TokenType.OpenBrace) return null;

            var keys = new List<string>();
            var values = new List<BsonExpression>();
            var src = new StringBuilder();
            var isImmutable = true;
            var useSource = false;
            var fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            src.Append("{");

            if (tokenizer.LookAhead().Type == TokenType.CloseBrace)
            {
                src.Append(tokenizer.ReadToken().Value);
            }
            else
            {
                while (!tokenizer.CheckEOF())
                {
                    var innerSrc = new StringBuilder();
                    var key = ReadKey(tokenizer, innerSrc);
                    src.Append(innerSrc);
                    tokenizer.ReadToken();
                    src.Append(":");

                    BsonExpression value;

                    if (tokenizer.Current.Type == TokenType.Colon)
                    {
                        value = ParseFullExpression(tokenizer, parameters, scope);
                        tokenizer.ReadToken();
                    }
                    else
                    {
                        var fname = innerSrc.ToString();
                        var node = new MemberRootNode(true, key);
                        value = new BsonExpression
                        {
                            Type = BsonExpressionType.Path,
                            Parameters = parameters,
                            IsImmutable = true,
                            UseSource = false,
                            IsScalar = true,
                            Fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase).AddRange(new string[] { key }),
                            Node = node,
                            Source = "$." + (fname.IsWord() ? fname : "[" + fname + "]")
                        };
                    }

                    if (!value.IsScalar) value = ConvertToArray(value);
                    if (value.IsImmutable == false) isImmutable = false;
                    if (value.UseSource) useSource = true;

                    fields.AddRange(value.Fields);
                    keys.Add(key);
                    values.Add(value);
                    src.Append(value.Source);

                    tokenizer.Current.Expect(TokenType.Comma, TokenType.CloseBrace);
                    src.Append(tokenizer.Current.Value);

                    if (tokenizer.Current.Type == TokenType.Comma) continue;
                    break;
                }
            }

            var nodes = new ExprNode[values.Count];
            for (var i = 0; i < values.Count; i++) nodes[i] = values[i].Node;

            return new BsonExpression
            {
                Type = BsonExpressionType.Document,
                Parameters = parameters,
                IsImmutable = isImmutable,
                UseSource = useSource,
                IsScalar = true,
                Fields = fields,
                Node = new DocumentNode(keys.ToArray(), nodes),
                Source = src.ToString()
            };
        }

        private static BsonExpression TryParseSource(Tokenizer tokenizer, BsonDocument parameters, DocumentScope scope)
        {
            if (tokenizer.Current.Type != TokenType.Asterisk) return null;

            var sourceExpr = new BsonExpression
            {
                Type = BsonExpressionType.Source,
                Parameters = parameters,
                IsImmutable = true,
                UseSource = true,
                IsScalar = false,
                Fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "$" },
                Node = new SourceNode(),
                Source = "*"
            };

            if (tokenizer.LookAhead(false).Type == TokenType.Period)
            {
                tokenizer.ReadToken(); // consume .

                var pathExpr = BsonExpression.ParseAndCompile(tokenizer, BsonExpressionParserMode.Single, parameters, DocumentScope.Source);
                if (pathExpr == null) throw LiteException.UnexpectedToken(tokenizer.Current);

                return new BsonExpression
                {
                    Type = BsonExpressionType.Map,
                    Parameters = parameters,
                    IsImmutable = pathExpr.IsImmutable,
                    UseSource = true,
                    IsScalar = false,
                    Fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase).AddRange(pathExpr.Fields),
                    Node = new LambdaFunctionNode(BsonExpressionType.Map, sourceExpr.Node, pathExpr, null),
                    Source = "MAP(*=>" + pathExpr.Source + ")"
                };
            }

            return sourceExpr;
        }

        private static BsonExpression TryParseArray(Tokenizer tokenizer, BsonDocument parameters, DocumentScope scope)
        {
            if (tokenizer.Current.Type != TokenType.OpenBracket) return null;

            var values = new List<BsonExpression>();
            var src = new StringBuilder();
            var isImmutable = true;
            var useSource = false;
            var fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            src.Append("[");

            if (tokenizer.LookAhead().Type == TokenType.CloseBracket)
            {
                src.Append(tokenizer.ReadToken().Value);
            }
            else
            {
                while (!tokenizer.CheckEOF())
                {
                    var value = ParseFullExpression(tokenizer, parameters, scope);
                    if (!value.IsScalar) value = ConvertToArray(value);

                    src.Append(value.Source);

                    if (value.IsImmutable == false) isImmutable = false;
                    if (value.UseSource) useSource = true;

                    fields.AddRange(value.Fields);
                    values.Add(value);

                    var next = tokenizer.ReadToken().Expect(TokenType.Comma, TokenType.CloseBracket);
                    src.Append(next.Value);

                    if (next.Type == TokenType.Comma) continue;
                    break;
                }
            }

            var nodes = new ExprNode[values.Count];
            for (var i = 0; i < values.Count; i++) nodes[i] = values[i].Node;

            return new BsonExpression
            {
                Type = BsonExpressionType.Array,
                Parameters = parameters,
                IsImmutable = isImmutable,
                UseSource = useSource,
                IsScalar = true,
                Fields = fields,
                Node = new ArrayInitNode(nodes),
                Source = src.ToString()
            };
        }

        private static BsonExpression TryParseParameter(Tokenizer tokenizer, BsonDocument parameters, DocumentScope scope)
        {
            if (tokenizer.Current.Type != TokenType.At) return null;

            var ahead = tokenizer.LookAhead(false);

            if (ahead.Type == TokenType.Word || ahead.Type == TokenType.Int)
            {
                var parameterName = tokenizer.ReadToken(false).Value;
                return new BsonExpression
                {
                    Type = BsonExpressionType.Parameter,
                    Parameters = parameters,
                    IsImmutable = false,
                    UseSource = false,
                    IsScalar = true,
                    Fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                    Node = new ParameterNode(parameterName),
                    Source = "@" + parameterName
                };
            }

            return null;
        }

        private static BsonExpression TryParseInnerExpression(Tokenizer tokenizer, BsonDocument parameters, DocumentScope scope)
        {
            if (tokenizer.Current.Type != TokenType.OpenParenthesis) return null;

            var inner = ParseFullExpression(tokenizer, parameters, scope);
            tokenizer.ReadToken().Expect(TokenType.CloseParenthesis);

            return new BsonExpression
            {
                Type = inner.Type,
                Parameters = inner.Parameters,
                IsImmutable = inner.IsImmutable,
                UseSource = inner.UseSource,
                IsScalar = inner.IsScalar,
                Fields = inner.Fields,
                Node = inner.Node,
                Left = inner.Left,
                Right = inner.Right,
                IsAnyOperator = inner.IsAnyOperator,
                Source = "(" + inner.Source + ")"
            };
        }

        private static BsonExpression TryParseMethodCall(Tokenizer tokenizer, BsonDocument parameters, DocumentScope scope)
        {
            var token = tokenizer.Current;

            if (tokenizer.Current.Type != TokenType.Word) return null;
            if (tokenizer.LookAhead().Type != TokenType.OpenParenthesis) return null;

            tokenizer.ReadToken(); // read (

            var pars = new List<BsonExpression>();
            var src = new StringBuilder();
            var isImmutable = true;
            var useSource = false;
            var fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            src.Append(token.Value.ToUpperInvariant() + "(");

            if (tokenizer.LookAhead().Type == TokenType.CloseParenthesis)
            {
                src.Append(tokenizer.ReadToken().Value);
            }
            else
            {
                while (!tokenizer.CheckEOF())
                {
                    var parameter = ParseFullExpression(tokenizer, parameters, scope);
                    if (parameter.IsImmutable == false) isImmutable = false;
                    if (parameter.UseSource) useSource = true;

                    fields.AddRange(parameter.Fields);
                    pars.Add(parameter);
                    src.Append(parameter.Source);

                    var next = tokenizer.ReadToken().Expect(TokenType.Comma, TokenType.CloseParenthesis);
                    src.Append(next.Value);

                    if (next.Type == TokenType.Comma) continue;
                    break;
                }
            }

            var method = BsonFunctionTable.GetMethod(token.Value, pars.Count);

            if (method == null) throw LiteException.UnexpectedToken($"Method '{token.Value.ToUpperInvariant()}' does not exist or contains invalid parameters", token);

            if (method.IsVolatile) isImmutable = false;

            if (method.Key.StartsWith("IIF~", StringComparison.Ordinal) && pars.Count == 3)
            {
                return CreateConditionalExpression(pars[0], pars[1], pars[2]);
            }

            var coerced = new ExprNode[pars.Count];
            for (var i = 0; i < pars.Count; i++)
            {
                var item = pars[i];
                var wantsEnum = method.ParamKinds[i] == ParamKind.Enumerable;

                if (!wantsEnum && !item.IsScalar)
                {
                    coerced[i] = new ArrayWrapNode(item.Node);
                }
                else if (wantsEnum && item.IsScalar)
                {
                    coerced[i] = new ItemsNode(item.Node);
                }
                else
                {
                    coerced[i] = item.Node;
                }
            }

            return new BsonExpression
            {
                Type = BsonExpressionType.Call,
                Parameters = parameters,
                IsImmutable = isImmutable,
                UseSource = useSource,
                IsScalar = !method.ReturnsEnumerable,
                Fields = fields,
                Node = new MethodCallNode(method, coerced),
                Source = src.ToString()
            };
        }

        private static BsonExpression TryParsePath(Tokenizer tokenizer, BsonDocument parameters, DocumentScope scope)
        {
            if (tokenizer.Current.Type != TokenType.At && tokenizer.Current.Type != TokenType.Dollar && tokenizer.Current.Type != TokenType.Word) return null;

            var defaultScope = (scope == DocumentScope.Root ? TokenType.Dollar : TokenType.At);

            if (tokenizer.Current.Type == TokenType.At || tokenizer.Current.Type == TokenType.Dollar)
            {
                defaultScope = tokenizer.Current.Type;

                var ahead = tokenizer.LookAhead(false);
                if (ahead.Type == TokenType.Period)
                {
                    tokenizer.ReadToken(); // read .
                    tokenizer.ReadToken(); // read word or [
                }
            }

            var src = new StringBuilder();
            var isImmutable = true;
            var useSource = false;
            var isScalar = true;
            var fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var steps = new List<PathStep>();

            src.Append(defaultScope == TokenType.Dollar ? "$" : "@");

            var field = ReadField(tokenizer, src);
            steps.Add(new PathStep { Kind = PathStepKind.Member, Name = field });

            if (defaultScope == TokenType.Dollar || scope == DocumentScope.Source)
            {
                fields.Add(field.Length == 0 ? "$" : field);
            }

            while (!tokenizer.EOF)
            {
                var step = ReadPathStep(tokenizer, parameters, fields, ref isImmutable, ref useSource, ref isScalar, src);
                if (step != null) steps.Add(step);

                if (isScalar == false || step == null) break;
            }

            var pathNode = new PathNode(defaultScope == TokenType.Dollar, steps.ToArray(), !isScalar);

            var pathExpr = new BsonExpression
            {
                Type = BsonExpressionType.Path,
                Parameters = parameters,
                IsImmutable = isImmutable,
                UseSource = useSource,
                IsScalar = isScalar,
                Fields = fields,
                Node = pathNode,
                Source = src.ToString()
            };

            if (isScalar == false && tokenizer.LookAhead(false).Type == TokenType.Period)
            {
                tokenizer.ReadToken(); // consume .

                var mapExpr = BsonExpression.ParseAndCompile(tokenizer, BsonExpressionParserMode.Single, parameters, DocumentScope.Current);
                if (mapExpr == null) throw LiteException.UnexpectedToken(tokenizer.Current);

                return new BsonExpression
                {
                    Type = BsonExpressionType.Map,
                    Parameters = parameters,
                    IsImmutable = pathExpr.IsImmutable && mapExpr.IsImmutable,
                    UseSource = pathExpr.UseSource || mapExpr.UseSource,
                    IsScalar = false,
                    Fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase).AddRange(pathExpr.Fields).AddRange(mapExpr.Fields),
                    Node = new LambdaFunctionNode(BsonExpressionType.Map, pathNode, mapExpr, null),
                    Source = "MAP(" + pathExpr.Source + "=>" + mapExpr.Source + ")"
                };
            }

            return pathExpr;
        }

        private static PathStep ReadPathStep(Tokenizer tokenizer, BsonDocument parameters, HashSet<string> fields, ref bool isImmutable, ref bool useSource, ref bool isScalar, StringBuilder src)
        {
            var ahead = tokenizer.LookAhead(false);

            if (ahead.Type == TokenType.Period)
            {
                tokenizer.ReadToken(); // read .
                tokenizer.ReadToken(false); // read word or [

                var field = ReadField(tokenizer, src);
                return new PathStep { Kind = PathStepKind.Member, Name = field };
            }
            else if (ahead.Type == TokenType.OpenBracket)
            {
                src.Append("[");

                tokenizer.ReadToken(); // read [
                ahead = tokenizer.LookAhead();

                var index = 0;
                BsonExpression inner = null;
                var isFilter = false;

                if (ahead.Type == TokenType.Int)
                {
                    src.Append(tokenizer.ReadToken().Value);
                    index = Convert.ToInt32(tokenizer.Current.Value);
                }
                else if (ahead.Type == TokenType.Minus)
                {
                    src.Append(tokenizer.ReadToken().Value + tokenizer.ReadToken().Expect(TokenType.Int).Value);
                    index = -Convert.ToInt32(tokenizer.Current.Value);
                }
                else if (ahead.Type == TokenType.Asterisk)
                {
                    isFilter = true;
                    isScalar = false;
                    index = int.MaxValue;
                    src.Append(tokenizer.ReadToken().Value);
                }
                else
                {
                    inner = BsonExpression.ParseAndCompile(tokenizer, BsonExpressionParserMode.Full, parameters, DocumentScope.Current);
                    if (inner == null) throw LiteException.UnexpectedToken(tokenizer.Current);

                    if (inner.IsImmutable == false) isImmutable = false;
                    if (inner.UseSource) useSource = true;

                    if (inner.Type != BsonExpressionType.Parameter)
                    {
                        isFilter = true;
                        isScalar = false;
                    }

                    fields.AddRange(inner.Fields);
                    src.Append(inner.Source);
                }

                tokenizer.ReadToken().Expect(TokenType.CloseBracket);
                src.Append("]");

                if (isFilter)
                {
                    return new PathStep { Kind = PathStepKind.Filter, Index = index, SubExpression = inner };
                }

                return new PathStep { Kind = PathStepKind.Index, Index = index, SubExpression = inner };
            }

            return null;
        }

        private static BsonExpression TryParseFunction(Tokenizer tokenizer, BsonDocument parameters, DocumentScope scope)
        {
            if (tokenizer.Current.Type != TokenType.Word) return null;
            if (tokenizer.LookAhead().Type != TokenType.OpenParenthesis) return null;

            var token = tokenizer.Current.Value.ToUpperInvariant();

            switch (token)
            {
                case "MAP": return ParseFunction(token, BsonExpressionType.Map, tokenizer, parameters, scope);
                case "FILTER": return ParseFunction(token, BsonExpressionType.Filter, tokenizer, parameters, scope);
                case "SORT": return ParseFunction(token, BsonExpressionType.Sort, tokenizer, parameters, scope);
            }

            return null;
        }

        private static BsonExpression ParseFunction(string functionName, BsonExpressionType type, Tokenizer tokenizer, BsonDocument parameters, DocumentScope scope)
        {
            if (tokenizer.LookAhead().Type != TokenType.OpenParenthesis) return null;

            tokenizer.ReadToken().Expect(TokenType.OpenParenthesis);

            var left = ParseSingleExpression(tokenizer, parameters, scope);

            if (left.IsScalar) left = ConvertToEnumerable(left);

            var src = new StringBuilder(functionName + "(" + left.Source);
            var isImmutable = left.IsImmutable;
            var useSource = left.UseSource;
            var fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            fields.AddRange(left.Fields);

            BsonExpression lambda = null;
            var extraNodes = new List<ExprNode>();

            if (tokenizer.LookAhead().Type == TokenType.Equals)
            {
                tokenizer.ReadToken().Expect(TokenType.Equals);
                tokenizer.ReadToken().Expect(TokenType.Greater);

                var right = BsonExpression.ParseAndCompile(tokenizer, BsonExpressionParserMode.Full, parameters,
                    left.Type == BsonExpressionType.Source ? DocumentScope.Source : DocumentScope.Current);

                lambda = right;
                src.Append("=>" + right.Source);
                fields.AddRange(right.Fields);
            }

            if (tokenizer.LookAhead().Type != TokenType.CloseParenthesis)
            {
                tokenizer.ReadToken().Expect(TokenType.Comma);
                src.Append(",");

                while (!tokenizer.CheckEOF())
                {
                    var parameter = ParseFullExpression(tokenizer, parameters, scope);
                    if (parameter.IsImmutable == false) isImmutable = false;
                    if (parameter.UseSource) useSource = true;

                    extraNodes.Add(parameter.Node);
                    src.Append(parameter.Source);
                    fields.AddRange(parameter.Fields);

                    if (tokenizer.LookAhead().Type == TokenType.Comma)
                    {
                        src.Append(tokenizer.ReadToken().Value);
                        continue;
                    }
                    break;
                }
            }

            tokenizer.ReadToken().Expect(TokenType.CloseParenthesis);
            src.Append(")");

            if (lambda == null) throw LiteException.UnexpectedToken($"Function '{functionName}' requires a lambda expression (=>)", tokenizer.Current);

            // SORT has an optional 2nd argument (order)
            ExprNode orderNode = extraNodes.Count > 0 ? extraNodes[0] : null;

            return new BsonExpression
            {
                Type = type,
                Parameters = parameters,
                IsImmutable = isImmutable,
                UseSource = useSource,
                IsScalar = false,
                Fields = fields,
                Node = new LambdaFunctionNode(type, left.Node, lambda, orderNode),
                Source = src.ToString()
            };
        }

        private static BsonExpression NewArray(BsonExpression item0, BsonExpression item1)
        {
            if (item0.IsScalar == false) throw new LiteException(0, $"Expression `{item0.Source}` must be a scalar expression");
            if (item1.IsScalar == false) throw new LiteException(0, $"Expression `{item0.Source}` must be a scalar expression");

            return new BsonExpression
            {
                Type = BsonExpressionType.Array,
                Parameters = item0.Parameters,
                IsImmutable = item0.IsImmutable && item1.IsImmutable,
                UseSource = item0.UseSource || item1.UseSource,
                IsScalar = true,
                Fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase).AddRange(item0.Fields).AddRange(item1.Fields),
                Node = new ArrayInitNode(new[] { item0.Node, item1.Node }),
                Source = item0.Source + " AND " + item1.Source
            };
        }

        private static string ReadField(Tokenizer tokenizer, StringBuilder source)
        {
            var field = "";

            if (tokenizer.Current.Type == TokenType.OpenBracket)
            {
                field = tokenizer.ReadToken().Expect(TokenType.String).Value;
                tokenizer.ReadToken().Expect(TokenType.CloseBracket);
            }
            else if (tokenizer.Current.Type == TokenType.Word)
            {
                field = tokenizer.Current.Value;
            }

            if (field.Length > 0)
            {
                source.Append(".");

                if (field.IsWord())
                {
                    source.Append(field);
                }
                else
                {
                    source.Append("[");
                    JsonSerializer.Serialize(field, source);
                    source.Append("]");
                }
            }

            return field;
        }

        public static string ReadKey(Tokenizer tokenizer, StringBuilder source)
        {
            var token = tokenizer.ReadToken();
            string key;

            if (token.Type == TokenType.String) key = token.Value;
            else key = token.Expect(TokenType.Word, TokenType.Int).Value;

            if (key.IsWord()) source.Append(key);
            else JsonSerializer.Serialize(key, source);

            return key;
        }

        private static string ReadOperant(Tokenizer tokenizer)
        {
            var token = tokenizer.LookAhead(true);

            if (token.IsOperand)
            {
                tokenizer.ReadToken();
                return token.Value;
            }

            if (token.Is("ALL") || token.Is("ANY"))
            {
                var key = token.Value.ToUpperInvariant();
                tokenizer.ReadToken();
                token = tokenizer.ReadToken();

                if (token.IsOperand == false) throw LiteException.UnexpectedToken("Expected valid operand", token);
                return key + " " + token.Value;
            }

            return null;
        }

        private static BsonExpression ConvertToEnumerable(BsonExpression expr)
        {
            var src = expr.Type == BsonExpressionType.Path ? expr.Source + "[*]" : "ITEMS(" + expr.Source + ")";
            var exprType = expr.Type == BsonExpressionType.Path ? BsonExpressionType.Path : BsonExpressionType.Call;

            return new BsonExpression
            {
                Type = exprType,
                Parameters = expr.Parameters,
                IsImmutable = expr.IsImmutable,
                UseSource = expr.UseSource,
                IsScalar = false,
                Fields = expr.Fields,
                Node = new ItemsNode(expr.Node),
                Source = src
            };
        }

        private static BsonExpression ConvertToArray(BsonExpression expr)
        {
            return new BsonExpression
            {
                Type = BsonExpressionType.Call,
                Parameters = expr.Parameters,
                IsImmutable = expr.IsImmutable,
                UseSource = expr.UseSource,
                IsScalar = true,
                Fields = expr.Fields,
                Node = new ArrayWrapNode(expr.Node),
                Source = "ARRAY(" + expr.Source + ")"
            };
        }

        internal static BsonExpression CreateLogicExpression(BsonExpressionType type, BsonExpression left, BsonExpression right)
        {
            return new BsonExpression
            {
                Type = type,
                Parameters = left.Parameters,
                IsImmutable = left.IsImmutable && right.IsImmutable,
                UseSource = left.UseSource || right.UseSource,
                IsScalar = left.IsScalar && right.IsScalar,
                Fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase).AddRange(left.Fields).AddRange(right.Fields),
                Node = new LogicNode(type == BsonExpressionType.And, new ParamScopeNode(left.Node, left.Parameters), new ParamScopeNode(right.Node, right.Parameters)),
                Left = left,
                Right = right,
                Source = left.Source + " " + (type.ToString().ToUpperInvariant()) + " " + right.Source
            };
        }

        internal static BsonExpression CreateConditionalExpression(BsonExpression test, BsonExpression ifTrue, BsonExpression ifFalse)
        {
            return new BsonExpression
            {
                Type = BsonExpressionType.Call,
                Parameters = test.Parameters,
                IsImmutable = test.IsImmutable && ifTrue.IsImmutable || ifFalse.IsImmutable,
                UseSource = test.UseSource || ifTrue.UseSource || ifFalse.UseSource,
                IsScalar = test.IsScalar && ifTrue.IsScalar && ifFalse.IsScalar,
                Fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase).AddRange(test.Fields).AddRange(ifTrue.Fields).AddRange(ifFalse.Fields),
                Node = new ConditionalNode(test.Node, ifTrue.Node, ifFalse.Node),
                Source = "IIF(" + test.Source + "," + ifTrue.Source + "," + ifFalse.Source + ")"
            };
        }

        /// <summary>
        /// Simple root member node for { field } shorthand.
        /// </summary>
        private sealed class MemberRootNode : ExprNode
        {
            private readonly bool _root;
            private readonly string _name;
            public MemberRootNode(bool root, string name) { _root = root; _name = name; }
            public override bool IsScalar => true;
            public override BsonValue EvalScalar(EvalContext ctx) => BsonExpressionOperators.MEMBER_PATH(_root ? ctx.Root : ctx.Current, _name);
        }
    }
}
