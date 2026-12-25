using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace PicoDB.Generators
{
    [Generator(LanguageNames.CSharp)]
    public sealed class EntityGenerator : IIncrementalGenerator
    {
        private const string EntityAttributeMetadata = "PicoDB.EntityAttribute";

        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            var entities = context.SyntaxProvider.ForAttributeWithMetadataName(
                EntityAttributeMetadata,
                predicate: static (node, _) => node is TypeDeclarationSyntax,
                transform: static (ctx, ct) => (INamedTypeSymbol)ctx.TargetSymbol)
                .WithComparer(SymbolEqualityComparer.Default);

            // Per-entity source output: an edit to one entity only re-emits that entity (no Collect(), no static state).
            context.RegisterSourceOutput(entities, static (spc, symbol) => EmitEntity(spc, symbol));

            // issue #1 (PICODB011): diagnostic-only pipeline. It emits no sources, so per-entity output and its
            // caching stay exactly as before. The rule needs the field vocabulary of every entity in the
            // compilation, because "this literal is a valid BSON name" is a question about all of them.
            var candidates = context.SyntaxProvider.CreateSyntaxProvider(
                predicate: static (node, _) => FieldArgumentDiagnostics.IsCandidate(node),
                transform: static (ctx, ct) => FieldArgumentDiagnostics.ExtractCall(ctx, ct))
                .Where(static c => c != null);

            var vocabulary = entities
                .Select(static (symbol, _) => FieldArgumentDiagnostics.BuildVocabulary(symbol))
                .Collect()
                .Select(static (items, _) => SortVocabulary(items));

            context.RegisterSourceOutput(candidates.Collect().Combine(vocabulary),
                static (spc, pair) =>
                {
                    foreach (var call in pair.Left)
                    {
                        FieldArgumentDiagnostics.Report(spc, call, pair.Right);
                    }
                });
        }

        private static string FullName(ISymbol symbol) => symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

        /// <summary>Deterministic order for PICODB011's "which entity did you mean" pick (independent of file order).</summary>
        private static System.Collections.Immutable.ImmutableArray<FieldArgumentDiagnostics.EntityFieldVocabulary> SortVocabulary(
            System.Collections.Immutable.ImmutableArray<FieldArgumentDiagnostics.EntityFieldVocabulary> items)
        {
            var list = new List<FieldArgumentDiagnostics.EntityFieldVocabulary>(items);
            list.Sort(static (a, b) => string.CompareOrdinal(a.EntityName, b.EntityName));
            return System.Collections.Immutable.ImmutableArray.CreateRange(list);
        }

        private sealed class MemberPlan
        {
            public IPropertySymbol Symbol = null!;
            public bool IsId;
            public string BsonName = "";
            public string BsonPath = "";
            public string ConstName = "";
            public bool HasInitOrSet => Symbol.SetMethod != null;
        }

        private static void EmitEntity(SourceProductionContext spc, INamedTypeSymbol type)
        {
            var loc = type.Locations.FirstOrDefault();
            var typeName = type.Name;

            bool isPartial = type.DeclaringSyntaxReferences
                .Select(r => r.GetSyntax())
                .OfType<TypeDeclarationSyntax>()
                .Any(t => t.Modifiers.Any(m => m.ValueText == "partial"));

            bool allContainingPartial = true;
            for (var cur = type.ContainingType; cur != null; cur = cur.ContainingType)
            {
                var ok = cur.DeclaringSyntaxReferences.Select(r => r.GetSyntax()).OfType<TypeDeclarationSyntax>()
                    .Any(t => t.Modifiers.Any(m => m.ValueText == "partial"));
                if (!ok) allContainingPartial = false;
            }

            if (!isPartial || !allContainingPartial || type.TypeKind != TypeKind.Class)
            {
                spc.ReportDiagnostic(Diagnostic.Create(Diagnostics.NotPartial, loc, typeName));
                return;
            }

            if (!HasAccessibleConstruction(type, out _))
            {
                spc.ReportDiagnostic(Diagnostic.Create(Diagnostics.NoConstructor, loc, typeName));
                return;
            }

            var props = CollectMappableProperties(type);
            // inspect every public instance property for [Id] (including get-only / init-only, which are not mappable)
            var allPublicProps = CollectPublicProperties(type, requireSetter: false);
            var idProps = allPublicProps.Where(p => p.GetAttributes().Any(a => a.AttributeClass?.Name == "IdAttribute")).ToList();
            if (idProps.Count != 1 || !TryGetIdInfo(idProps[0].Type, out _, out _, out _))
            {
                spc.ReportDiagnostic(Diagnostic.Create(Diagnostics.InvalidId, loc, typeName));
                return;
            }

            var idProp = idProps[0];
            var idSet = idProp.SetMethod;
            if (idSet == null || idSet.IsStatic || idSet.IsInitOnly ||
                (idSet.DeclaredAccessibility != Accessibility.Public && idSet.DeclaredAccessibility != Accessibility.Internal))
            {
                // PICODB007: init-only ids cannot be written back after Insert, so refuse them at compile time instead of a silent no-op.
                spc.ReportDiagnostic(Diagnostic.Create(Diagnostics.IdNotWritable, idProp.Locations.FirstOrDefault() ?? loc, typeName, idProp.Name));
                return;
            }
            var usedBsonNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var usedConstNames = new HashSet<string>(StringComparer.Ordinal);
            var members = new List<MemberPlan>();

            foreach (var p in props)
            {
                var isId = SymbolEqualityComparer.Default.Equals(p, idProp);
                var fieldAttr = p.GetAttributes().FirstOrDefault(a => a.AttributeClass?.Name == "FieldAttribute");
                var bsonName = isId ? "_id" : (fieldAttr?.ConstructorArguments.FirstOrDefault().Value as string ?? p.Name);
                string bsonPath = "$." + (IsSimpleWord(bsonName) ? bsonName : "[" + JsonQuote(bsonName) + "]");
                var constName = SanitizeIdentifier(p.Name);

                if (!usedBsonNames.Add(bsonName) || !usedConstNames.Add(constName))
                {
                    spc.ReportDiagnostic(Diagnostic.Create(Diagnostics.DuplicateField, p.Locations.FirstOrDefault(), typeName, bsonName));
                    return;
                }

                if (!IsSupportedMemberType(p.Type, new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default), out _))
                {
                    spc.ReportDiagnostic(Diagnostic.Create(Diagnostics.UnsupportedType, p.Locations.FirstOrDefault(), typeName, p.Name, p.Type.ToDisplayString()));
                    return;
                }

                if (p.SetMethod == null || p.SetMethod.IsStatic ||
                    (p.SetMethod.DeclaredAccessibility != Accessibility.Public && p.SetMethod.DeclaredAccessibility != Accessibility.Internal))
                {
                    // R3-R8: this is an accessibility problem, not an unsupported type. Report a dedicated
                    // diagnostic (PICODB010) so the message names the real cause.
                    spc.ReportDiagnostic(Diagnostic.Create(Diagnostics.InaccessibleSetter, p.Locations.FirstOrDefault() ?? loc, typeName, p.Name));
                    return;
                }

                members.Add(new MemberPlan
                {
                    Symbol = p,
                    IsId = isId,
                    BsonName = bsonName,
                    BsonPath = bsonPath,
                    ConstName = constName
                });
            }

            var cyclePath = FindCyclePath(type);
            if (cyclePath != null)
            {
                spc.ReportDiagnostic(Diagnostic.Create(Diagnostics.CyclicEntityGraph, loc, typeName, cyclePath));
                return;
            }

            var indexDefs = new List<(string Name, string Expr, bool Unique, string Field)>();
            var usedIndexNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var attr in type.GetAttributes().Where(a => a.AttributeClass?.Name == "IndexAttribute"))
            {
                var arg = attr.ConstructorArguments.FirstOrDefault().Value as string;
                string name = attr.NamedArguments.FirstOrDefault(kv => kv.Key == "Name").Value.Value as string;
                bool unique = (attr.NamedArguments.FirstOrDefault(kv => kv.Key == "Unique").Value.Value as bool?) ?? false;

                if (string.IsNullOrWhiteSpace(arg))
                {
                    spc.ReportDiagnostic(Diagnostic.Create(Diagnostics.InvalidIndexField, attr.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? loc, typeName, arg ?? ""));
                    return;
                }

                var cleanField = arg.Trim();
                if (cleanField.StartsWith("$.", StringComparison.Ordinal)) cleanField = cleanField.Substring(2);

                var matched = members.FirstOrDefault(m =>
                    string.Equals(m.Symbol.Name, cleanField, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(m.BsonName, cleanField, StringComparison.OrdinalIgnoreCase));

                if (matched == null)
                {
                    spc.ReportDiagnostic(Diagnostic.Create(Diagnostics.InvalidIndexField, attr.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? loc, typeName, arg));
                    return;
                }

                var expr = matched.BsonPath;
                var idxName = name ?? ("idx_" + RegexSafeIndexName(expr).ToLowerInvariant());
                if (!usedIndexNames.Add(idxName))
                {
                    spc.ReportDiagnostic(Diagnostic.Create(Diagnostics.IndexNameCollision, attr.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? loc, typeName, idxName));
                    return;
                }
                indexDefs.Add((idxName, expr, unique, matched.BsonName));
            }

            var ns = type.ContainingNamespace.IsGlobalNamespace ? "" : type.ContainingNamespace.ToDisplayString();
            var w = new CodeWriter();
            w.Line("// <auto-generated />");
            w.Line("using System;");
            w.Line("using PicoDB;");
            // ENG-3: annotations only - generated code is compiled with nullable annotations enabled but
            // without producing warnings inside consumer projects that enable <Nullable>enable</Nullable>.
            w.Line("#nullable enable annotations");
            if (ns.Length > 0) { w.Line($"namespace {ns}"); w.Open(); }

            EmitConverter(w, type, members);
            w.Line();
            EmitSchemaAndFields(w, type, members, indexDefs);

            if (ns.Length > 0) w.Close();

            var fullNameForHint = (ns.Length > 0 ? ns + "." : "") + typeName;
            var hint = string.Join("_", fullNameForHint.Split(new[] { '.', '+' }, StringSplitOptions.RemoveEmptyEntries)) + ".PicoDB.g.cs";
            spc.AddSource(hint, SourceText.From(w.ToString(), Encoding.UTF8));
        }

        private sealed class CodeWriter
        {
            private readonly StringBuilder _sb = new StringBuilder();
            public void Line(string text = "") => _sb.AppendLine(text);
            public void Open() { _sb.AppendLine("{"); }
            public void Close() { _sb.AppendLine("}"); }
            public override string ToString() => _sb.ToString();
        }

        /// <summary>
        /// P1-1: get-only (computed) properties are not mapped and not diagnosed, like upstream BsonMapper.
        /// requireSetter=true is used for mapping; false is used only to inspect [Id] declarations.
        /// </summary>
        private static List<IPropertySymbol> CollectPublicProperties(ITypeSymbol typeSymbol, bool requireSetter)
        {
            var result = new List<IPropertySymbol>();
            if (typeSymbol is not INamedTypeSymbol type) return result;
            var seen = new HashSet<string>(StringComparer.Ordinal);

            void AddFrom(INamedTypeSymbol t)
            {
                foreach (var m in t.GetMembers())
                {
                    if (m is IPropertySymbol ps && !ps.IsStatic && !ps.IsIndexer && ps.GetMethod != null &&
                        (!requireSetter || ps.SetMethod != null) &&
                        ps.DeclaredAccessibility == Accessibility.Public &&
                        !ps.GetAttributes().Any(a => a.AttributeClass?.Name == "IgnoreAttribute") &&
                        seen.Add(ps.Name))
                    {
                        result.Add(ps);
                    }
                }
            }

            for (var t = type; t != null && t.SpecialType != SpecialType.System_Object; t = t.BaseType) AddFrom(t);
            return result;
        }

        private static List<IPropertySymbol> CollectMappableProperties(ITypeSymbol typeSymbol) =>
            CollectPublicProperties(typeSymbol, requireSetter: true);

        /// <summary>
        /// P0-4 / R3-R1: the emitter recurses into composite types, so any cycle in the reachable type
        /// graph would overflow the stack. Walk the whole graph reachable from the root entity and
        /// report the first back-edge (a member type that is already on the current DFS path). This
        /// also catches nested cycles that never pass through the root type, e.g.
        /// Root -> Child -> Child or Root -> A -> B -> A. A non-cyclic diamond (same leaf reached
        /// through two different members) is NOT a cycle because the leaf is no longer on the path
        /// when the second branch is visited.
        /// </summary>
        private static string FindCyclePath(INamedTypeSymbol root)
        {
            var onPath = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
            var path = new List<string>();
            return Visit(root) ? string.Join(" -> ", path) : null;

            bool Visit(INamedTypeSymbol current)
            {
                onPath.Add(current);
                foreach (var p in CollectMappableProperties(current))
                {
                    foreach (var nt in ExpandType(p.Type))
                    {
                        var step = current.Name + "." + p.Name;
                        if (onPath.Contains(nt))
                        {
                            // back-edge: the member type is an ancestor of the current type on this path.
                            path.Add(step);
                            path.Add(nt.Name + " (cycle)");
                            return true;
                        }
                        if (nt.TypeKind == TypeKind.Class && nt.SpecialType == SpecialType.None && !nt.IsAbstract)
                        {
                            path.Add(step);
                            if (Visit(nt)) return true;
                            path.RemoveAt(path.Count - 1);
                        }
                    }
                }
                onPath.Remove(current);
                return false;
            }

            IEnumerable<INamedTypeSymbol> ExpandType(ITypeSymbol t)
            {
                if (t is IArrayTypeSymbol arr) { foreach (var x in ExpandType(arr.ElementType)) yield return x; yield break; }
                if (t is INamedTypeSymbol nt && nt.IsGenericType)
                {
                    var def = nt.OriginalDefinition.ToDisplayString();
                    if (def == "System.Collections.Generic.List<T>" || def == "System.Collections.Generic.Dictionary<TKey, TValue>")
                    {
                        foreach (var x in ExpandType(nt.TypeArguments[nt.TypeArguments.Length - 1])) yield return x;
                        yield break;
                    }
                }
                if (t is INamedTypeSymbol named && named.TypeKind == TypeKind.Class && named.SpecialType == SpecialType.None) yield return named;
            }
        }

        private static bool HasAccessibleConstruction(ITypeSymbol typeSymbol, out ConstructorInfo ctor)
        {
            ctor = default;
            if (typeSymbol is not INamedTypeSymbol type) return false;
            if (type.IsAbstract || type.IsStatic || type.TypeKind != TypeKind.Class) return false;

            // Prefer parameterless constructor
            foreach (var c in type.InstanceConstructors)
            {
                if (c.DeclaredAccessibility != Accessibility.Public && c.DeclaredAccessibility != Accessibility.Internal) continue;
                if (c.Parameters.Length == 0)
                {
                    ctor = new ConstructorInfo { Parameters = new List<IParameterSymbol>() };
                    return true;
                }
            }

            // Next: constructor whose parameters all map to properties by name (e.g. positional record)
            foreach (var c in type.InstanceConstructors)
            {
                if (c.DeclaredAccessibility != Accessibility.Public && c.DeclaredAccessibility != Accessibility.Internal) continue;
                if (c.Parameters.Length > 0 && c.Parameters.All(p => p.Type != null &&
                    (p.HasExplicitDefaultValue || type.GetMembers().OfType<IPropertySymbol>()
                        .Any(pr => string.Equals(pr.Name, p.Name, StringComparison.OrdinalIgnoreCase) && SymbolEqualityComparer.Default.Equals(pr.Type, p.Type) && pr.GetMethod != null))))
                {
                    ctor = new ConstructorInfo { Parameters = c.Parameters.ToList() };
                    return true;
                }
            }

            return false;
        }

        private struct ConstructorInfo
        {
            public List<IParameterSymbol> Parameters;
        }

        private static bool TryGetIdInfo(ITypeSymbol type, out string bsonAs, out string autoIdExpr, out bool autoIdSupported)
        {
            bsonAs = "";
            autoIdExpr = "BsonAutoId.Int32";
            autoIdSupported = true;
            if (type == null) return false;
            var t = type;
            if (t.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
                t = ((INamedTypeSymbol)t).TypeArguments[0];

            switch (t.ToDisplayString())
            {
                case "int": bsonAs = "AsInt32"; autoIdExpr = "BsonAutoId.Int32"; return true;
                case "long": bsonAs = "AsInt64"; autoIdExpr = "BsonAutoId.Int64"; return true;
                // P0-3: string ids are never auto-incremented; an unset string id is rejected at insert time.
                case "string": bsonAs = "AsString"; autoIdExpr = "BsonAutoId.Int32"; autoIdSupported = false; return true;
                case "System.Guid": bsonAs = "AsGuid"; autoIdExpr = "BsonAutoId.Guid"; return true;
                case "PicoDB.ObjectId": bsonAs = "AsObjectId"; autoIdExpr = "BsonAutoId.ObjectId"; return true;
            }
            return false;
        }

        private static bool IsLongBackedEnum(ITypeSymbol t)
        {
            if (t is not INamedTypeSymbol nt || nt.EnumUnderlyingType == null) return false;
            var u = nt.EnumUnderlyingType.SpecialType;
            return u == SpecialType.System_Int64 || u == SpecialType.System_UInt64 || u == SpecialType.System_UInt32;
        }

        private static string EnumNumericCast(ITypeSymbol t) => IsLongBackedEnum(t) ? "long" : "int";

        private static bool IsSimpleWord(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            if (char.IsDigit(s[0])) return false;
            foreach (var c in s)
            {
                if (!(char.IsLetterOrDigit(c) || c == '_')) return false;
            }
            return true;
        }

        private static string SanitizeIdentifier(string s)
        {
            var sb = new StringBuilder();
            foreach (var c in s) sb.Append(char.IsLetterOrDigit(c) || c == '_' ? c : '_');
            var r = sb.ToString();
            return r.Length == 0 || char.IsDigit(r[0]) ? "_" + r : r;
        }

        private static string RegexSafeIndexName(string path)
        {
            var sb = new StringBuilder();
            foreach (var c in path)
            {
                if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')) sb.Append(c);
            }
            return sb.Length == 0 ? "expr" : sb.ToString();
        }

        /// <summary>Escapes a string so it can be embedded in a C# regular string literal (one escape level).</summary>
        private static string EscapeString(string s)
        {
            var sb = new StringBuilder(s.Length + 8);
            foreach (var c in s)
            {
                switch (c)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '"': sb.Append("\\\""); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    case '\0': sb.Append("\\0"); break;
                    default:
                        if (c < ' ' || c == '\u2028' || c == '\u2029')
                            sb.Append("\\u").Append(((int)c).ToString("x4", System.Globalization.CultureInfo.InvariantCulture));
                        else
                            sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }

        private static string Quote(string s) => "\"" + EscapeString(s) + "\"";

        /// <summary>JSON string literal (with quotes) as it must appear inside an expression bracket path: $.["name"].</summary>
        private static string JsonQuote(string s)
        {
            var sb = new StringBuilder(s.Length + 8);
            sb.Append('"');
            foreach (var c in s)
            {
                switch (c)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '"': sb.Append("\\\""); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < ' ' || c == '\u2028' || c == '\u2029')
                            sb.Append("\\u").Append(((int)c).ToString("x4", System.Globalization.CultureInfo.InvariantCulture));
                        else
                            sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
            return sb.ToString();
        }

        #region Type Support

        /// <summary>ENG-3: nullable reference annotations (string?, Child?) are erased before type classification;
        /// whether a member is nullable is a CLR fact (reference type) or the Nullable&lt;T&gt; wrapper (value type).</summary>
        private static ITypeSymbol StripAnnotations(ITypeSymbol type) =>
            type == null ? null : type.WithNullableAnnotation(NullableAnnotation.None);

        private static bool IsSupportedMemberType(ITypeSymbol type, HashSet<ITypeSymbol> visiting, out string reason)
        {
            type = StripAnnotations(type);
            reason = "";
            if (type.SpecialType == SpecialType.System_Object || type.TypeKind == TypeKind.Interface || type.TypeKind == TypeKind.TypeParameter)
            {
                reason = "object/interface/type parameter";
                return false;
            }

            if (type is IArrayTypeSymbol arr) return IsSupportedMemberType(arr.ElementType, visiting, out reason);

            if (type is INamedTypeSymbol nt)
            {
                if (nt.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
                    return IsSupportedMemberType(nt.TypeArguments[0], visiting, out reason);

                if (nt.TypeKind == TypeKind.Enum) return true;

                switch (nt.ToDisplayString())
                {
                    case "bool": case "int": case "long": case "short": case "ushort": case "byte": case "sbyte":
                    case "uint": case "double": case "float": case "decimal": case "string":
                    case "System.DateTime": case "System.DateTimeOffset": case "System.Guid": case "System.TimeSpan":
                    case "PicoDB.ObjectId": case "PicoDB.BsonDocument": case "PicoDB.BsonValue": case "PicoDB.BsonArray":
                        return true;
                }

                if (nt.IsGenericType)
                {
                    var def = nt.OriginalDefinition.ToDisplayString();
                    if (def == "System.Collections.Generic.List<T>")
                        return IsSupportedMemberType(nt.TypeArguments[0], visiting, out reason);
                    if (def == "System.Collections.Generic.Dictionary<TKey, TValue>")
                    {
                        if (nt.TypeArguments[0].SpecialType != SpecialType.System_String)
                        {
                            reason = "non-string dictionary key";
                            return false;
                        }
                        return IsSupportedMemberType(nt.TypeArguments[1], visiting, out reason);
                    }

                    reason = "unsupported generic collection (only T[], List<T>, Dictionary<string,T> are supported)";
                    return false;
                }

                if (nt.TypeKind == TypeKind.Class || nt.TypeKind == TypeKind.Struct)
                {
                    if (nt.IsAbstract || nt.SpecialType != SpecialType.None) { reason = "abstract/special type"; return false; }
                    if (visiting.Contains(nt)) return true;
                    visiting.Add(nt);

                    if (!HasAccessibleConstruction(nt, out _))
                    {
                        reason = "no accessible constructor";
                        return false;
                    }

                    foreach (var p in CollectMappableProperties(nt))
                    {
                        if (!IsSupportedMemberType(p.Type, visiting, out reason)) return false;
                    }

                    visiting.Remove(nt);
                    return true;
                }

                reason = "unsupported type kind " + nt.TypeKind;
                return false;
            }

            return false;
        }

        #endregion

        #region Converter Emission

        private static void EmitConverter(CodeWriter w, INamedTypeSymbol type, List<MemberPlan> members)
        {
            var fqType = FullName(type);
            var convName = type.Name + "__BsonConverter";

            w.Line($"    internal sealed class {convName} : global::PicoDB.IBsonConverter<{fqType}>");
            w.Line("    {");
            w.Line($"        public void Write({fqType} v, global::PicoDB.BsonDocument d)");
            w.Line("        {");
            w.Line("            if (v is null) throw new ArgumentNullException(nameof(v));");
            var writeCounter = 0;
            foreach (var m in members)
            {
                WriteValueStatement(w, m.Symbol.Type, "v." + m.Symbol.Name, $"d[{Quote(m.BsonName)}]", "            ", ref writeCounter);
            }
            w.Line("        }");
            w.Line();
            w.Line($"        public {fqType} Read(global::PicoDB.BsonDocument d)");
            w.Line("        {");
            w.Line("            if (d is null) throw new ArgumentNullException(nameof(d));");
            foreach (var m in members)
            {
                w.Line($"            global::PicoDB.BsonValue __b_{m.ConstName} = d[{Quote(m.BsonName)}];");
            }

            if (HasAccessibleConstruction(type, out var ctor) && ctor.Parameters.Count > 0)
            {
                // Map constructor parameters from matching members (positional record support)
                var ctorArgs = new List<string>();
                foreach (var p in ctor.Parameters)
                {
                    var m = members.FirstOrDefault(x => string.Equals(x.Symbol.Name, p.Name, StringComparison.OrdinalIgnoreCase));
                    if (m != null)
                    {
                        ctorArgs.Add(ReadExpression(m.Symbol.Type, $"__b_{m.ConstName}"));
                    }
                    else
                    {
                        ctorArgs.Add($"default({FullName(p.Type)})");
                    }
                }

                var remaining = members.Where(m => !ctor.Parameters.Any(p => string.Equals(p.Name, m.Symbol.Name, StringComparison.OrdinalIgnoreCase))).ToList();
                if (remaining.Count > 0)
                {
                    w.Line($"            return new {fqType}({string.Join(", ", ctorArgs)})");
                    w.Line("            {");
                    foreach (var m in remaining)
                        w.Line($"                {m.Symbol.Name} = {ReadExpression(m.Symbol.Type, $"__b_{m.ConstName}")},");
                    w.Line("            };");
                }
                else
                {
                    w.Line($"            return new {fqType}({string.Join(", ", ctorArgs)});");
                }
            }
            else
            {
                w.Line($"            return new {fqType}");
                w.Line("            {");
                foreach (var m in members)
                    w.Line($"                {m.Symbol.Name} = {ReadExpression(m.Symbol.Type, $"__b_{m.ConstName}")},");
                w.Line("            };");
            }

            w.Line("        }");
            w.Line("    }");
        }

        private static void WriteValueStatement(CodeWriter w, ITypeSymbol type, string valueExpr, string targetSlot, string indent, ref int counter)
        {
            type = StripAnnotations(type);
            var uid = "t" + (counter++).ToString(System.Globalization.CultureInfo.InvariantCulture);
            bool isNullable = type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T;
            var t = isNullable ? ((INamedTypeSymbol)type).TypeArguments[0] : type;

            if (type.SpecialType == SpecialType.System_String)
            {
                // P0-1: null strings are omitted from the document (like upstream SerializeNullValues=false),
                // while "" is persisted as an empty string so null and "" stay distinguishable on read.
                w.Line(indent + "{");
                w.Line($"{indent}    string __s = {valueExpr};");
                w.Line($"{indent}    if (__s != null) {{ {targetSlot} = (global::PicoDB.BsonValue)__s; }}");
                w.Line(indent + "}");
                return;
            }

            if (isNullable)
            {
                var tmp = "__n" + uid;
                w.Line(indent + "{");
                w.Line($"{indent}    global::System.Nullable<{FullName(t)}> {tmp} = {valueExpr};");
                w.Line($"{indent}    if (!{tmp}.HasValue) {{ /* SerializeNullValues=false: omit null member like upstream LiteDB */ }}");
                w.Line($"{indent}    else");
                w.Line(indent + "    {");
                WriteNonNullableStatement(w, t, tmp + ".Value", targetSlot, indent + "        ", ref counter);
                w.Line($"{indent}    }}");
                w.Line(indent + "}");
                return;
            }

            if (t.IsReferenceType)
            {
                var tmp = "__r" + uid;
                w.Line(indent + "{");
                w.Line($"{indent}    {FullName(t)} {tmp} = {valueExpr};");
                w.Line($"{indent}    if ({tmp} is null) {{ /* omit null member */ }}");
                w.Line($"{indent}    else");
                w.Line(indent + "    {");
                WriteNonNullableStatement(w, t, tmp, targetSlot, indent + "        ", ref counter);
                w.Line($"{indent}    }}");
                w.Line(indent + "}");
                return;
            }

            WriteNonNullableStatement(w, t, valueExpr, targetSlot, indent, ref counter);
        }

        private static void WriteNonNullableStatement(CodeWriter w, ITypeSymbol t, string val, string targetSlot, string indent, ref int counter)
        {
            t = StripAnnotations(t);
            if (t.TypeKind == TypeKind.Enum)
            {
                // P1-7: enums are stored as their underlying numeric type, matching BsonValueHelper.ToBsonValue(Enum).
                w.Line($"{indent}{targetSlot} = (global::PicoDB.BsonValue)(({EnumNumericCast(t)})({val}));");
                return;
            }

            switch (t.ToDisplayString())
            {
                case "System.DateTime":
                    // P1-9: Utc/Unspecified are treated as UTC, Local is converted to UTC (see BsonValueHelper.ToBson(DateTime)).
                    w.Line($"{indent}{targetSlot} = global::PicoDB.BsonValueHelper.ToBson({val});");
                    return;
                case "bool": case "int": case "long": case "double": case "decimal":
                case "System.Guid": case "PicoDB.ObjectId":
                    w.Line($"{indent}{targetSlot} = (global::PicoDB.BsonValue)({val});");
                    return;
                case "short": case "ushort": case "byte": case "sbyte":
                    w.Line($"{indent}{targetSlot} = (global::PicoDB.BsonValue)((int)({val}));");
                    return;
                case "uint":
                    w.Line($"{indent}{targetSlot} = (global::PicoDB.BsonValue)((long)({val}));");
                    return;
                case "float":
                    w.Line($"{indent}{targetSlot} = (global::PicoDB.BsonValue)((double)({val}));");
                    return;
                case "System.DateTimeOffset":
                    w.Line($"{indent}{targetSlot} = global::PicoDB.BsonValueHelper.ToBson({val});");
                    return;
                case "System.TimeSpan":
                    w.Line($"{indent}{targetSlot} = global::PicoDB.BsonValueHelper.ToBson({val});");
                    return;
                case "PicoDB.BsonDocument": case "PicoDB.BsonValue": case "PicoDB.BsonArray":
                    w.Line($"{indent}{targetSlot} = ({val}) ?? global::PicoDB.BsonValue.Null;");
                    return;
            }

            if (t is IArrayTypeSymbol binArr && binArr.ElementType.SpecialType == SpecialType.System_Byte)
            {
                w.Line($"{indent}{targetSlot} = (global::PicoDB.BsonValue)({val});");
                return;
            }

            ITypeSymbol elem = null;
            string collectionKind = null;
            if (t is IArrayTypeSymbol arr2)
            {
                elem = arr2.ElementType;
                collectionKind = "array";
            }
            else if (t is INamedTypeSymbol nt && nt.IsGenericType)
            {
                var def = nt.OriginalDefinition.ToDisplayString();
                if (def == "System.Collections.Generic.List<T>")
                {
                    elem = nt.TypeArguments[0];
                    collectionKind = "list";
                }
                else if (def == "System.Collections.Generic.Dictionary<TKey, TValue>")
                {
                    elem = nt.TypeArguments[1];
                    collectionKind = "dict";
                }
            }

            if (collectionKind == "array" || collectionKind == "list")
            {
                w.Line(indent + "{");
                w.Line($"{indent}    var __col = new global::PicoDB.BsonArray();");
                w.Line($"{indent}    foreach (var __item in {val})");
                w.Line(indent + "    {");
                w.Line($"{indent}        global::PicoDB.BsonValue __v = global::PicoDB.BsonValue.Null;");
                WriteValueStatement(w, elem, "__item", "__v", indent + "        ", ref counter);
                w.Line($"{indent}        __col.Add(__v ?? global::PicoDB.BsonValue.Null);");
                w.Line($"{indent}    }}");
                w.Line($"{indent}    {targetSlot} = __col;");
                w.Line(indent + "}");
                return;
            }

            if (collectionKind == "dict")
            {
                w.Line(indent + "{");
                w.Line($"{indent}    var __doc = new global::PicoDB.BsonDocument();");
                w.Line($"{indent}    foreach (var __kv in {val})");
                w.Line(indent + "    {");
                w.Line($"{indent}        global::PicoDB.BsonValue __v = global::PicoDB.BsonValue.Null;");
                WriteValueStatement(w, elem, "__kv.Value", "__v", indent + "        ", ref counter);
                w.Line($"{indent}        __doc[__kv.Key] = __v ?? global::PicoDB.BsonValue.Null;");
                w.Line($"{indent}    }}");
                w.Line($"{indent}    {targetSlot} = __doc;");
                w.Line(indent + "}");
                return;
            }

            // Composite nested object: read its [Entity]/record properties directly (no reflection)
            w.Line(indent + "{");
            w.Line($"{indent}    var __obj = new global::PicoDB.BsonDocument();");
            foreach (var p in CollectMappableProperties(t))
            {
                var bsonName = p.GetAttributes().FirstOrDefault(a => a.AttributeClass?.Name == "FieldAttribute")?.ConstructorArguments.FirstOrDefault().Value as string ?? p.Name;
                WriteValueStatement(w, p.Type, $"{val}.{p.Name}", $"__obj[{Quote(bsonName)}]", indent + "    ", ref counter);
            }
            w.Line($"{indent}    {targetSlot} = __obj;");
            w.Line(indent + "}");
        }

        /// <summary>
        /// R3-R4: a reference member that is annotated non-nullable (Nullable=enable + "string Name") must never
        /// silently read back as null. Members annotated T? (or declared in an oblivious/nullable-disabled
        /// compilation) keep the P0-1 "missing field => null" behaviour.
        /// </summary>
        private static bool IsNonNullableReference(ITypeSymbol type) =>
            type != null && type.IsReferenceType && type.NullableAnnotation == NullableAnnotation.NotAnnotated;

        /// <summary>
        /// R3-R4: the value a non-nullable reference member gets when the field is missing, null or of an
        /// unexpected BSON type. Empty string / empty collection / default-constructed composite instance.
        /// </summary>
        private static string FallbackExpression(ITypeSymbol stripped)
        {
            if (stripped.SpecialType == SpecialType.System_String) return "\"\"";
            if (stripped is IArrayTypeSymbol arr) return $"global::System.Array.Empty<{FullName(arr.ElementType)}>()";
            if (stripped is INamedTypeSymbol gnt && gnt.IsGenericType)
            {
                var gdef = gnt.OriginalDefinition.ToDisplayString();
                if (gdef == "System.Collections.Generic.List<T>")
                    return $"new global::System.Collections.Generic.List<{FullName(gnt.TypeArguments[0])}>()";
                if (gdef == "System.Collections.Generic.Dictionary<TKey, TValue>")
                    return $"new global::System.Collections.Generic.Dictionary<string, {FullName(gnt.TypeArguments[1])}>(global::System.StringComparer.Ordinal)";
            }
            return DefaultInstanceExpression(stripped);
        }

        private static string DefaultInstanceExpression(ITypeSymbol stripped)
        {
            var fq = FullName(stripped);
            if (stripped is INamedTypeSymbol nt && HasAccessibleConstruction(nt, out var ctor) && ctor.Parameters != null && ctor.Parameters.Count > 0)
            {
                return $"new {fq}({string.Join(", ", ctor.Parameters.Select(p => $"default({FullName(p.Type)})"))})";
            }
            return $"new {fq}()";
        }

        private static string ReadExpression(ITypeSymbol type, string bsonExpr)
        {
            // R3-R4: nullability is a fact of the *annotated* symbol, so decide before annotations are stripped.
            var nonNullableRef = IsNonNullableReference(type);
            type = StripAnnotations(type);
            bool isNullable = type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T;
            var t = isNullable ? ((INamedTypeSymbol)type).TypeArguments[0] : type;
            // R3-R6: when the stored value does not have the expected BSON type we now always produce the same
            // outcome as ReadComposite (which already returned default(T)) - never an empty collection for one
            // shape and null for another. Non-nullable reference members get their documented fallback instead.
            var mismatchDefault = nonNullableRef ? FallbackExpression(t) : $"default({FullName(t)})";
            string core;

            if (t.SpecialType == SpecialType.System_String)
            {
                core = nonNullableRef
                    ? $"(global::PicoDB.BsonValueHelper.ReadString({bsonExpr}) ?? \"\")"
                    : $"global::PicoDB.BsonValueHelper.ReadString({bsonExpr})";
            }
            else if (t.SpecialType == SpecialType.System_Int32) core = $"({bsonExpr}.IsNumber ? {bsonExpr}.AsInt32 : 0)";
            else if (t.SpecialType == SpecialType.System_Int64) core = $"({bsonExpr}.IsNumber ? {bsonExpr}.AsInt64 : 0L)";
            else if (t.SpecialType == SpecialType.System_Double) core = $"({bsonExpr}.IsNumber ? {bsonExpr}.AsDouble : 0.0)";
            else if (t.SpecialType == SpecialType.System_Decimal) core = $"({bsonExpr}.IsNumber ? {bsonExpr}.AsDecimal : 0m)";
            else if (t.SpecialType == SpecialType.System_Boolean) core = $"({bsonExpr}.IsBoolean ? {bsonExpr}.AsBoolean : false)";
            else if (t.SpecialType == SpecialType.System_Int16) core = $"({bsonExpr}.IsNumber ? (short){bsonExpr}.AsInt32 : (short)0)";
            else if (t.SpecialType == SpecialType.System_UInt16) core = $"({bsonExpr}.IsNumber ? (ushort){bsonExpr}.AsInt32 : (ushort)0)";
            else if (t.SpecialType == SpecialType.System_Byte) core = $"({bsonExpr}.IsNumber ? (byte){bsonExpr}.AsInt32 : (byte)0)";
            else if (t.SpecialType == SpecialType.System_SByte) core = $"({bsonExpr}.IsNumber ? (sbyte){bsonExpr}.AsInt32 : (sbyte)0)";
            else if (t.SpecialType == SpecialType.System_UInt32) core = $"({bsonExpr}.IsNumber ? (uint){bsonExpr}.AsInt64 : 0u)";
            else if (t.SpecialType == SpecialType.System_Single) core = $"({bsonExpr}.IsNumber ? (float){bsonExpr}.AsDouble : 0f)";
            else if (t.SpecialType == SpecialType.System_DateTime) core = $"global::PicoDB.BsonValueHelper.FromDateTime({bsonExpr})";
            else if (t.ToDisplayString() == "System.DateTimeOffset") core = $"global::PicoDB.BsonValueHelper.FromDateTimeOffset({bsonExpr})";
            else if (t.ToDisplayString() == "System.Guid") core = $"({bsonExpr}.IsGuid ? {bsonExpr}.AsGuid : global::System.Guid.Empty)";
            else if (t.ToDisplayString() == "System.TimeSpan") core = $"global::PicoDB.BsonValueHelper.FromTimeSpan({bsonExpr})";
            else if (t.ToDisplayString() == "PicoDB.ObjectId") core = $"({bsonExpr}.IsObjectId ? {bsonExpr}.AsObjectId : global::PicoDB.ObjectId.Empty)";
            else if (t is IArrayTypeSymbol arrBin && arrBin.ElementType.SpecialType == SpecialType.System_Byte)
                core = $"({bsonExpr}.IsBinary ? {bsonExpr}.AsBinary : {mismatchDefault})";
            else if (t.TypeKind == TypeKind.Enum)
            {
                // P1-7: read the enum from its underlying numeric representation (long for 64-bit/uint enums).
                core = IsLongBackedEnum(t)
                    ? $"(({FullName(t)})({bsonExpr}.IsNumber ? {bsonExpr}.AsInt64 : 0L))"
                    : $"(({FullName(t)})({bsonExpr}.IsNumber ? {bsonExpr}.AsInt32 : 0))";
            }
            else if (t.ToDisplayString() == "PicoDB.BsonDocument") core = $"({bsonExpr}.AsDocument ?? new global::PicoDB.BsonDocument())";
            else if (t.ToDisplayString() == "PicoDB.BsonValue") core = $"({bsonExpr} ?? global::PicoDB.BsonValue.Null)";
            else if (t.ToDisplayString() == "PicoDB.BsonArray") core = $"({bsonExpr}.AsArray ?? new global::PicoDB.BsonArray())";
            else if (t is IArrayTypeSymbol arr2)
            {
                var itemRead = ReadExpression(arr2.ElementType, "__el");
                var elemFq = FullName(arr2.ElementType);
                core = $"({bsonExpr}.IsArray ? System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Select({bsonExpr}.AsArray, __el => {itemRead})) : {mismatchDefault})";
            }
            else if (t is INamedTypeSymbol nt && nt.IsGenericType)
            {
                var def = nt.OriginalDefinition.ToDisplayString();
                if (def == "System.Collections.Generic.List<T>")
                {
                    var itemRead = ReadExpression(nt.TypeArguments[0], "__el");
                    var listType = $"global::System.Collections.Generic.List<{FullName(nt.TypeArguments[0])}>";
                    core = $"({bsonExpr}.IsArray ? new {listType}(System.Linq.Enumerable.Select({bsonExpr}.AsArray, __el => {itemRead})) : {mismatchDefault})";
                }
                else if (def == "System.Collections.Generic.Dictionary<TKey, TValue>")
                {
                    var vt = nt.TypeArguments[1];
                    var itemRead = ReadExpression(vt, "__kv.Value");
                    var dictType = $"global::System.Collections.Generic.Dictionary<string, {FullName(vt)}>";
                    core = $"({bsonExpr}.IsDocument ? new {dictType}(System.Linq.Enumerable.ToDictionary({bsonExpr}.AsDocument.GetElements(), __kv => __kv.Key, __kv => {itemRead}, global::System.StringComparer.Ordinal)) : {mismatchDefault})";
                }
                else
                {
                    core = ReadComposite(t, bsonExpr, mismatchDefault);
                }
            }
            else
            {
                core = ReadComposite(t, bsonExpr, mismatchDefault);
            }

            if (isNullable)
            {
                return $"({bsonExpr}.IsNull ? default(global::System.Nullable<{FullName(t)}>) : new global::System.Nullable<{FullName(t)}>({core}))";
            }

            if (t.ToDisplayString() == "PicoDB.BsonValue")
            {
                // BsonValue.Null is the null value of a BsonValue member (never a CLR null).
                return core;
            }

            if (t.IsReferenceType && type.SpecialType != SpecialType.System_String)
            {
                // R3-R4: for a non-nullable reference member the shape check inside `core` already yields the
                // documented fallback (empty collection / default instance), so the value is never null.
                if (nonNullableRef) return core;
                // P0-1: a missing/null BSON value maps to CLR null for reference members (nested object, collection, dictionary, byte[]).
                return $"({bsonExpr}.IsNull ? default({FullName(t)}) : {core})";
            }

            return core;
        }

        private static string ReadComposite(ITypeSymbol t, string bsonExpr, string mismatchDefault)
        {
            t = StripAnnotations(t);
            var fq = FullName(t);
            var props = CollectMappableProperties(t).ToList();
            HasAccessibleConstruction(t, out var ctor);

            string ctorArgs = "";
            var ctorPropNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (ctor.Parameters.Count > 0)
            {
                var args = new List<string>();
                foreach (var cp in ctor.Parameters)
                {
                    var mp = props.FirstOrDefault(p => string.Equals(p.Name, cp.Name, StringComparison.OrdinalIgnoreCase));
                    if (mp != null)
                    {
                        var bn = GetBsonName(mp);
                        args.Add(ReadExpression(mp.Type, $"global::PicoDB.BsonValueHelper.GetField({bsonExpr}, {Quote(bn)})"));
                        ctorPropNames.Add(mp.Name);
                    }
                    else
                    {
                        args.Add($"default({FullName(cp.Type)})");
                    }
                }
                ctorArgs = string.Join(", ", args);
            }

            var remainingInits = new List<string>();
            foreach (var p in props.Where(p => p.SetMethod != null && !ctorPropNames.Contains(p.Name)))
            {
                var bn = GetBsonName(p);
                remainingInits.Add($"{p.Name} = {ReadExpression(p.Type, $"global::PicoDB.BsonValueHelper.GetField({bsonExpr}, {Quote(bn)})")}");
            }

            var initTail = remainingInits.Count > 0 ? $" {{ {string.Join(", ", remainingInits)} }}" : "";
            var construct = $"new {fq}({ctorArgs}){initTail}";
            // P0-1: the IsDocument guard is real now: a value that is neither null nor a document has no mapping.
            // R3-R6: the mismatch outcome is passed in so it matches the policy used by every other member kind.
            return $"(({bsonExpr}.IsDocument) ? {construct} : {mismatchDefault})";
        }

        private static string GetBsonName(IPropertySymbol p) =>
            p.GetAttributes().FirstOrDefault(a => a.AttributeClass?.Name == "FieldAttribute")?.ConstructorArguments.FirstOrDefault().Value as string ?? p.Name;

        /// <summary>One reachable mapped member: its CLR path ("$.Child.Label"), its BSON path ("$.Child.label_text")
        /// and (for top-level members only) the generated constant name.</summary>
        internal sealed class FieldPathInfo
        {
            public string ClrPath;
            public string BsonPath;
            public string ConstName; // null for nested members (the Fields class only has top-level constants)
        }

        /// <summary>
        /// issue #1: every reachable mapped member of an entity as (CLR path, BSON path) pairs, used both to emit
        /// EntitySchema.FieldMap and to report PICODB011. Recurses into composite members the way the converter
        /// does; [Ignore] members are skipped by CollectMappableProperties and cycles were already rejected with
        /// PICODB008 (the onPath set is a second line of defence). Collection-shaped members (array / List&lt;T&gt; /
        /// Dictionary&lt;K,V&gt;) are NOT descended into: reaching a member of an array element needs "[*]"
        /// (e.g. "$.Children[*].Label"), which tier-2 field arguments do not accept, so there is no CLR path to
        /// translate. The collection member itself is still listed (Children -> $.child_list).
        /// </summary>
        internal static List<FieldPathInfo> CollectFieldPaths(INamedTypeSymbol root)
        {
            var result = new List<FieldPathInfo>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var onPath = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);

            void Walk(INamedTypeSymbol type, string clrPrefix, string bsonPrefix, int depth)
            {
                if (depth > 16 || !onPath.Add(type)) return;

                foreach (var p in CollectMappableProperties(type))
                {
                    var isId = depth == 0 && p.GetAttributes().Any(a => a.AttributeClass?.Name == "IdAttribute");
                    var bsonName = isId ? "_id" : GetBsonName(p);
                    var clrPath = clrPrefix + p.Name;
                    var bsonPath = bsonPrefix + (IsSimpleWord(bsonName) ? "." + bsonName : ".[" + JsonQuote(bsonName) + "]");

                    if (seen.Add(clrPath))
                    {
                        result.Add(new FieldPathInfo
                        {
                            ClrPath = clrPath,
                            BsonPath = bsonPath,
                            ConstName = depth == 0 ? SanitizeIdentifier(p.Name) : null
                        });
                    }

                    foreach (var nt in ExpandCompositeMemberType(p.Type))
                    {
                        Walk(nt, clrPath + ".", bsonPath, depth + 1);
                    }
                }

                onPath.Remove(type);
            }

            // both sides are normalised paths: "$.OwnerType" -> "$.owner_type", "$.Child.Label" -> "$.Child.label_text"
            Walk(root, "$.", "$", 0);
            return result;
        }

        /// <summary>
        /// issue #1: the EntitySchema.FieldMap entries - only the members whose BSON name differs from the CLR
        /// property name, because everything else is already a valid BSON path.
        /// </summary>
        private static List<KeyValuePair<string, string>> CollectFieldMap(INamedTypeSymbol root)
        {
            var map = new List<KeyValuePair<string, string>>();
            foreach (var fp in CollectFieldPaths(root))
            {
                if (string.Equals(fp.ClrPath, fp.BsonPath, StringComparison.Ordinal)) continue;
                map.Add(new KeyValuePair<string, string>(fp.ClrPath, fp.BsonPath));
            }
            return map;
        }

        /// <summary>
        /// The nested document type of a composite member, for the purpose of recursing into its members.
        /// Collection-shaped members (array / List&lt;T&gt; / Dictionary&lt;K,V&gt;) are deliberately not descended into:
        /// reaching a member of an array element needs "[*]" (e.g. "$.Children[*].Label"), which tier-2 field
        /// arguments do not accept, so there is no CLR path to translate. The collection member itself is still
        /// mapped (Children -> $.child_list).
        /// </summary>
        private static IEnumerable<INamedTypeSymbol> ExpandCompositeMemberType(ITypeSymbol t)
        {
            t = StripAnnotations(t);
            if (t is INamedTypeSymbol nullable && nullable.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
                t = StripAnnotations(nullable.TypeArguments[0]);

            // Collections are not descended into (see the doc comment above): their element members need "[*]".
            if (t is IArrayTypeSymbol) yield break;
            if (t is INamedTypeSymbol g && g.IsGenericType)
            {
                var def = g.OriginalDefinition.ToDisplayString();
                if (def == "System.Collections.Generic.List<T>" || def == "System.Collections.Generic.Dictionary<TKey, TValue>") yield break;
            }

            if (t is INamedTypeSymbol named && named.TypeKind == TypeKind.Class && named.SpecialType == SpecialType.None && !named.IsAbstract)
            {
                yield return named;
            }
        }

        #endregion

        private static void EmitSchemaAndFields(CodeWriter w, INamedTypeSymbol type, List<MemberPlan> members,
            List<(string Name, string Expr, bool Unique, string Field)> indexDefs)
        {
            var schemaClass = type.Name + "Schema";
            var fieldsClass = type.Name + "Fields";
            var fqType = FullName(type);
            var idMember = members.First(m => m.IsId);
            TryGetIdInfo(idMember.Symbol.Type, out var bsonAs, out var autoIdExpr, out var autoIdSupported);

            w.Line($"    public static class {schemaClass}");
            w.Line("    {");
            w.Line($"        public static readonly global::PicoDB.EntitySchema<{fqType}> Instance = new global::PicoDB.EntitySchema<{fqType}>");
            w.Line("        {");
            w.Line($"            Collection = \"{EscapeString(GetCollectionName(type))}\",");
            w.Line($"            Converter = new {type.Name}__BsonConverter(),");
            var idIsNullable = idMember.Symbol.Type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T;
            if (idIsNullable)
            {
                w.Line($"            GetId = static x => x!.{idMember.Symbol.Name}.HasValue ? (global::PicoDB.BsonValue)({UnboxNullableExpr(idMember.Symbol.Type, "x." + idMember.Symbol.Name)}) : global::PicoDB.BsonValue.Null,");
            }
            else if (idMember.Symbol.Type.SpecialType == SpecialType.System_String)
            {
                w.Line($"            GetId = static x => x!.{idMember.Symbol.Name} == null ? global::PicoDB.BsonValue.Null : (global::PicoDB.BsonValue)x.{idMember.Symbol.Name},");
            }
            else
            {
                w.Line($"            GetId = static x => (global::PicoDB.BsonValue)x!.{idMember.Symbol.Name},");
            }
            // PICODB007 guarantees a writable [Id] (init-only/get-only ids are rejected at compile time).
            w.Line($"            SetId = static (x, v) => x.{idMember.Symbol.Name} = v.{bsonAs}!,");
            var idxItems = new List<string>();
            foreach (var ix in indexDefs)
            {
                idxItems.Add($"new global::PicoDB.IndexDefinition(\"{EscapeString(ix.Name)}\", \"{EscapeString(ix.Expr)}\", {(ix.Unique ? "true" : "false")}, \"{EscapeString(ix.Field)}\")");
            }
            w.Line("            Indexes = new global::PicoDB.IndexDefinition[] { " + string.Join(", ", idxItems) + " },");
            w.Line($"            AutoId = {autoIdExpr},");
            if (!autoIdSupported) w.Line("            AutoIdSupported = false,");
            var fieldMap = CollectFieldMap(type);
            if (fieldMap.Count == 0)
            {
                w.Line($"            Version = {GetEntityVersion(type)}");
            }
            else
            {
                w.Line($"            Version = {GetEntityVersion(type)},");
                // issue #1: CLR property path -> BSON path suffix (".owner_type" / ".Child.label"). The runtime
                // uses it to translate tier-2 field arguments (Query.Eq("OwnerType", ...)) of PicoCollection<T>.
                w.Line("            FieldMap = new global::System.Collections.Generic.Dictionary<string, string>(global::System.StringComparer.OrdinalIgnoreCase)");
                w.Line("            {");
                foreach (var kv in fieldMap)
                {
                    w.Line($"                [{Quote(kv.Key)}] = {Quote(kv.Value)},");
                }
                w.Line("            }");
            }
            w.Line("        };");
            w.Line("    }");
            w.Line();
            w.Line($"    public static class {fieldsClass}");
            w.Line("    {");
            foreach (var m in members)
            {
                w.Line($"        public const string {m.ConstName} = \"{EscapeString(m.BsonName)}\";");
            }
            w.Line("    }");
        }

        private static string UnboxNullableExpr(ITypeSymbol nullableType, string expr)
        {
            var t = ((INamedTypeSymbol)nullableType).TypeArguments[0];
            return $"{expr}.Value";
        }

        private static string GetCollectionName(INamedTypeSymbol type)
        {
            var attr = type.GetAttributes().First(a => a.AttributeClass?.Name == "EntityAttribute");
            return (attr.ConstructorArguments.Length > 0 ? attr.ConstructorArguments[0].Value as string : null)
                ?? attr.NamedArguments.FirstOrDefault(kv => kv.Key == "Name").Value.Value as string
                ?? type.Name;
        }

        private static int GetEntityVersion(INamedTypeSymbol type)
        {
            var attr = type.GetAttributes().First(a => a.AttributeClass?.Name == "EntityAttribute");
            foreach (var kv in attr.NamedArguments)
            {
                if (kv.Key == "Version" && kv.Value.Value is int v) return v;
            }
            return 1;
        }
    }
}
