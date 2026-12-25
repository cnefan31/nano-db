using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace PicoDB.Generators
{
    /// <summary>
    /// issue #1: PICODB011 - a string literal passed as the field argument of a tier-2 Query.* builder is a C#
    /// property name of a known entity but not a BSON field name. PicoCollection&lt;T&gt; translates such a
    /// literal through the generated EntitySchema.FieldMap, but PicoBsonCollection and tier-1 string expressions
    /// only understand BSON names, so the literal silently matches nothing there.
    ///
    /// This is a pure diagnostic pipeline: it emits no sources, so per-entity source output stays unchanged.
    /// It needs the field vocabulary of every entity in the compilation, because "this literal is a valid BSON
    /// name" is a question about all of them (entity A renames OwnerType to owner_type, entity B does not).
    /// </summary>
    internal static class FieldArgumentDiagnostics
    {
        /// <summary>True for the tier-2 Query.* static builders whose first parameter is a field path.</summary>
        private static readonly HashSet<string> QueryPredicateMethods = new HashSet<string>(StringComparer.Ordinal)
        {
            "Eq", "NotEq", "Gt", "Gte", "Lt", "Lte", "Like", "BetweenValues", "InValues", "IsNull",
            "StartsWithLike", "ContainsLike"
        };

        private static readonly HashSet<string> OrderMethods = new HashSet<string>(StringComparer.Ordinal)
        {
            "OrderBy", "OrderByDescending"
        };

        /// <summary>Cheap syntax filter: only method calls whose name can possibly be one of the tracked ones.</summary>
        internal static bool IsCandidate(SyntaxNode node)
        {
            if (node is not InvocationExpressionSyntax inv) return false;
            string name;
            switch (inv.Expression)
            {
                case MemberAccessExpressionSyntax m:
                    name = m.Name.Identifier.ValueText;
                    break;
                case IdentifierNameSyntax id:
                    // `using static PicoDB.Query;` -> Eq("OwnerType", ...)
                    name = id.Identifier.ValueText;
                    break;
                default:
                    return false;
            }
            return QueryPredicateMethods.Contains(name) || OrderMethods.Contains(name) || name == "EnsureIndex";
        }

        /// <summary>One candidate call site: where the literal is and what it says.</summary>
        internal sealed class Tier2Call
        {
            public Location Location;
            public string Literal;
        }

        /// <summary>
        /// Semantic check of a candidate: is it really a PicoDB tier-2 field argument, and is that argument a
        /// string literal? Calls that pass a generated constant (ItemFields.OwnerType) are not interesting.
        /// </summary>
        internal static Tier2Call ExtractCall(GeneratorSyntaxContext ctx, CancellationToken ct)
        {
            var inv = (InvocationExpressionSyntax)ctx.Node;
            if (ctx.SemanticModel.GetSymbolInfo(inv, ct).Symbol is not IMethodSymbol method) return null;

            var type = method.ContainingType;
            if (type == null || type.ContainingNamespace?.ToDisplayString() != "PicoDB") return null;

            // Only the exactly-one-string-argument-field overloads are in scope: EnsureIndex(string field),
            // the Query.* builders and the OrderBy field. EnsureIndex(name, expression, unique) takes a raw
            // expression in the second parameter and is deliberately not part of this rule.
            var tracked =
                (type.Name == "Query" && method.IsStatic && QueryPredicateMethods.Contains(method.Name)) ||
                (type.Name == "PicoQuery" && OrderMethods.Contains(method.Name)) ||
                (type.Name == "PicoFind" && OrderMethods.Contains(method.Name)) ||
                (type.Name == "PicoCollection" && method.Name == "EnsureIndex" && method.Parameters.Length == 1);
            if (!tracked) return null;
            if (method.Parameters.Length == 0 || method.Parameters[0].Type.SpecialType != SpecialType.System_String) return null;

            if (inv.ArgumentList.Arguments.Count == 0) return null;
            var arg = inv.ArgumentList.Arguments[0];
            if (arg.NameColon != null) return null; // Query.Eq(field: "...") - not worth the noise
            if (arg.Expression is not LiteralExpressionSyntax lit || !lit.IsKind(SyntaxKind.StringLiteralExpression)) return null;

            var text = lit.Token.ValueText;
            if (string.IsNullOrEmpty(text)) return null;

            return new Tier2Call { Location = lit.GetLocation(), Literal = text };
        }

        /// <summary>The field vocabulary of one entity: its CLR property paths and the BSON paths they map to.</summary>
        internal sealed class EntityFieldVocabulary
        {
            public string EntityName;
            public string[] ClrPaths;   // "OwnerType", "Child.Label"  (no "$." prefix)
            public string[] BsonPaths;  // "owner_type", "Child.label_text"
            public string[] Constants;  // "OwnerType" -> "ItemFields.OwnerType" (null for nested members)
        }

        internal static EntityFieldVocabulary BuildVocabulary(INamedTypeSymbol type)
        {
            var paths = EntityGenerator.CollectFieldPaths(type);
            var clr = new List<string>();
            var bson = new List<string>();
            var constants = new List<string>();
            foreach (var p in paths)
            {
                clr.Add(StripRoot(p.ClrPath));
                bson.Add(StripRoot(p.BsonPath));
                constants.Add(p.ConstName == null ? null : type.Name + "Fields." + p.ConstName);
            }
            return new EntityFieldVocabulary
            {
                EntityName = type.Name,
                ClrPaths = clr.ToArray(),
                BsonPaths = bson.ToArray(),
                Constants = constants.ToArray()
            };
        }

        private static string StripRoot(string path) => path.StartsWith("$.", StringComparison.Ordinal) ? path.Substring(2) : path;

        /// <summary>
        /// Reports PICODB011 for every candidate literal that is a CLR property path of some entity and is not a
        /// BSON path of any entity in the compilation. Returns the number of diagnostics reported.
        /// </summary>
        internal static int Report(SourceProductionContext spc, Tier2Call call, ImmutableArray<EntityFieldVocabulary> vocabulary)
        {
            var normalized = NormalizeLiteralPath(call.Literal);
            if (normalized == null) return 0; // not a plain dotted path (raw expression, index step, ...)

            // If the literal is a BSON path of ANY entity it is already correct somewhere, and we cannot know
            // which collection the call targets - stay silent instead of guessing.
            foreach (var v in vocabulary)
            {
                for (var i = 0; i < v.BsonPaths.Length; i++)
                {
                    if (string.Equals(v.BsonPaths[i], normalized, StringComparison.OrdinalIgnoreCase)) return 0;
                }
            }

            // Deterministic pick: vocabulary is ordered by entity symbol name (see the pipeline's Sort).
            foreach (var v in vocabulary)
            {
                for (var i = 0; i < v.ClrPaths.Length; i++)
                {
                    if (!string.Equals(v.ClrPaths[i], normalized, StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(v.ClrPaths[i], v.BsonPaths[i], StringComparison.OrdinalIgnoreCase)) continue; // no rename: nothing to say
                    var suggestion = v.Constants[i] ?? v.BsonPaths[i];
                    spc.ReportDiagnostic(Diagnostic.Create(Diagnostics.FieldArgumentIsPropertyName, call.Location,
                        call.Literal, v.EntityName, suggestion));
                    return 1;
                }
            }
            return 0;
        }

        /// <summary>
        /// Turns "OwnerType" / "$.OwnerType" / "$.Child.Label" into "OwnerType" / "Child.Label". Returns null for
        /// anything that is not a plain dotted identifier path (raw expressions, index steps, bracket spelling with
        /// punctuation, operators), because those are not property names by construction.
        /// </summary>
        private static string NormalizeLiteralPath(string literal)
        {
            var text = literal.Trim();
            if (text.Length == 0) return null;
            if (text == "$") return null;
            if (text.StartsWith("$.", StringComparison.Ordinal)) text = text.Substring(2);
            if (text.Length == 0) return null;

            foreach (var segment in text.Split('.'))
            {
                if (segment.Length == 0) return null;
                if (!(char.IsLetter(segment[0]) || segment[0] == '_')) return null;
                foreach (var c in segment)
                {
                    if (!(char.IsLetterOrDigit(c) || c == '_')) return null;
                }
            }
            return text;
        }
    }
}
