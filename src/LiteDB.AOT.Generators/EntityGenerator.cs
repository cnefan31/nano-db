using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace LiteDB.AOT.Generators
{
    [Generator(LanguageNames.CSharp)]
    public sealed class EntityGenerator : IIncrementalGenerator
    {
        private const string EntityAttributeMetadata = "LiteDB.AOT.EntityAttribute";

        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            var entities = context.SyntaxProvider.ForAttributeWithMetadataName(
                EntityAttributeMetadata,
                predicate: static (node, _) => node is TypeDeclarationSyntax,
                transform: static (ctx, ct) => (INamedTypeSymbol)ctx.TargetSymbol);

            context.RegisterSourceOutput(entities.Collect(), static (spc, symbols) =>
            {
                foreach (var symbol in symbols.Distinct<INamedTypeSymbol>(SymbolEqualityComparer.Default))
                {
                    EmitEntity(spc, symbol);
                }
            });
        }

        private static string FullName(ISymbol symbol) => symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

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
            var idProps = props.Where(p => p.GetAttributes().Any(a => a.AttributeClass?.Name == "IdAttribute")).ToList();
            if (idProps.Count != 1 || !TryGetIdInfo(idProps[0].Type, out _, out _))
            {
                spc.ReportDiagnostic(Diagnostic.Create(Diagnostics.InvalidId, loc, typeName));
                return;
            }

            var idProp = idProps[0];
            var usedBsonNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var usedConstNames = new HashSet<string>(StringComparer.Ordinal);
            var members = new List<MemberPlan>();

            foreach (var p in props)
            {
                var isId = SymbolEqualityComparer.Default.Equals(p, idProp);
                var fieldAttr = p.GetAttributes().FirstOrDefault(a => a.AttributeClass?.Name == "FieldAttribute");
                var bsonName = isId ? "_id" : (fieldAttr?.ConstructorArguments.FirstOrDefault().Value as string ?? p.Name);
                string bsonPath = "$." + (IsSimpleWord(bsonName) ? bsonName : "[" + EscapeString(bsonName) + "]");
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
                    spc.ReportDiagnostic(Diagnostic.Create(Diagnostics.UnsupportedType, p.Locations.FirstOrDefault(), typeName, p.Name,
                        p.Type.ToDisplayString() + " (property must have a public or internal set/init accessor)"));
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

            var indexDefs = new List<(string Name, string Expr, bool Unique, string Field)>();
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
                indexDefs.Add((idxName, expr, unique, matched.BsonName));
            }

            _tempCounter = 0;
            var ns = type.ContainingNamespace.IsGlobalNamespace ? "" : type.ContainingNamespace.ToDisplayString();
            var w = new CodeWriter();
            w.Line("// <auto-generated />");
            w.Line("using System;");
            w.Line("using LiteDB.AOT;");
            w.Line("#nullable disable");
            if (ns.Length > 0) { w.Line($"namespace {ns}"); w.Open(); }

            EmitConverter(w, type, members);
            w.Line();
            EmitSchemaAndFields(w, type, members, indexDefs);

            if (ns.Length > 0) w.Close();

            var fullNameForHint = (ns.Length > 0 ? ns + "." : "") + typeName;
            var hint = string.Join("_", fullNameForHint.Split(new[] { '.', '+' }, StringSplitOptions.RemoveEmptyEntries)) + ".LiteDB.AOT.g.cs";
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

        private static List<IPropertySymbol> CollectMappableProperties(ITypeSymbol typeSymbol)
        {
            var result = new List<IPropertySymbol>();
            if (typeSymbol is not INamedTypeSymbol type) return result;
            var seen = new HashSet<string>(StringComparer.Ordinal);

            void AddFrom(INamedTypeSymbol t)
            {
                foreach (var m in t.GetMembers())
                {
                    if (m is IPropertySymbol ps && !ps.IsStatic && !ps.IsIndexer && ps.GetMethod != null &&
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

        private static bool TryGetIdInfo(ITypeSymbol type, out string bsonAs, out string autoIdExpr)
        {
            bsonAs = "";
            autoIdExpr = "BsonAutoId.Int32";
            if (type == null) return false;
            var t = type;
            if (t.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
                t = ((INamedTypeSymbol)t).TypeArguments[0];

            switch (t.ToDisplayString())
            {
                case "int": bsonAs = "AsInt32"; autoIdExpr = "BsonAutoId.Int32"; return true;
                case "long": bsonAs = "AsInt64"; autoIdExpr = "BsonAutoId.Int64"; return true;
                case "string": bsonAs = "AsString"; autoIdExpr = "BsonAutoId.Int32"; return true;
                case "System.Guid": bsonAs = "AsGuid"; autoIdExpr = "BsonAutoId.Guid"; return true;
                case "LiteDB.AOT.ObjectId": bsonAs = "AsObjectId"; autoIdExpr = "BsonAutoId.ObjectId"; return true;
            }
            return false;
        }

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

        private static string EscapeString(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");
        private static string Quote(string s) => "\"" + EscapeString(s) + "\"";

        #region Type Support

        private static bool IsSupportedMemberType(ITypeSymbol type, HashSet<ITypeSymbol> visiting, out string reason)
        {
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
                    case "LiteDB.AOT.ObjectId": case "LiteDB.AOT.BsonDocument": case "LiteDB.AOT.BsonValue": case "LiteDB.AOT.BsonArray":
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

            w.Line($"    internal sealed class {convName} : global::LiteDB.AOT.IBsonConverter<{fqType}>");
            w.Line("    {");
            w.Line($"        public void Write({fqType} v, global::LiteDB.AOT.BsonDocument d)");
            w.Line("        {");
            w.Line("            if (v is null) throw new ArgumentNullException(nameof(v));");
            foreach (var m in members)
            {
                WriteValueStatement(w, m.Symbol.Type, "v." + m.Symbol.Name, $"d[{Quote(m.BsonName)}]", "            ");
            }
            w.Line("        }");
            w.Line();
            w.Line($"        public {fqType} Read(global::LiteDB.AOT.BsonDocument d)");
            w.Line("        {");
            w.Line("            if (d is null) throw new ArgumentNullException(nameof(d));");
            foreach (var m in members)
            {
                w.Line($"            global::LiteDB.AOT.BsonValue __b_{m.ConstName} = d[{Quote(m.BsonName)}];");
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

        private static int _tempCounter;
        private static void WriteValueStatement(CodeWriter w, ITypeSymbol type, string valueExpr, string targetSlot, string indent)
        {
            var uid = "t" + (_tempCounter++).ToString(System.Globalization.CultureInfo.InvariantCulture);
            bool isNullable = type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T;
            var t = isNullable ? ((INamedTypeSymbol)type).TypeArguments[0] : type;

            if (type.SpecialType == SpecialType.System_String)
            {
                w.Line(indent + "{");
                w.Line($"{indent}    string __s = {valueExpr};");
                w.Line($"{indent}    {targetSlot} = (!string.IsNullOrEmpty(__s)) ? (global::LiteDB.AOT.BsonValue)__s : global::LiteDB.AOT.BsonValue.Null;");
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
                WriteNonNullableStatement(w, t, tmp + ".Value", targetSlot, indent + "        ");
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
                WriteNonNullableStatement(w, t, tmp, targetSlot, indent + "        ");
                w.Line($"{indent}    }}");
                w.Line(indent + "}");
                return;
            }

            WriteNonNullableStatement(w, t, valueExpr, targetSlot, indent);
        }

        private static void WriteNonNullableStatement(CodeWriter w, ITypeSymbol t, string val, string targetSlot, string indent)
        {
            if (t.TypeKind == TypeKind.Enum)
            {
                w.Line($"{indent}{targetSlot} = (global::LiteDB.AOT.BsonValue)((int)({val}));");
                return;
            }

            switch (t.ToDisplayString())
            {
                case "bool": case "int": case "long": case "double": case "decimal":
                case "System.DateTime": case "System.Guid": case "LiteDB.AOT.ObjectId":
                    w.Line($"{indent}{targetSlot} = (global::LiteDB.AOT.BsonValue)({val});");
                    return;
                case "short": case "ushort": case "byte": case "sbyte":
                    w.Line($"{indent}{targetSlot} = (global::LiteDB.AOT.BsonValue)((int)({val}));");
                    return;
                case "uint":
                    w.Line($"{indent}{targetSlot} = (global::LiteDB.AOT.BsonValue)((long)({val}));");
                    return;
                case "float":
                    w.Line($"{indent}{targetSlot} = (global::LiteDB.AOT.BsonValue)((double)({val}));");
                    return;
                case "System.DateTimeOffset":
                    w.Line($"{indent}{targetSlot} = global::LiteDB.AOT.BsonValueHelper.ToBson({val});");
                    return;
                case "System.TimeSpan":
                    w.Line($"{indent}{targetSlot} = global::LiteDB.AOT.BsonValueHelper.ToBson({val});");
                    return;
                case "LiteDB.AOT.BsonDocument": case "LiteDB.AOT.BsonValue": case "LiteDB.AOT.BsonArray":
                    w.Line($"{indent}{targetSlot} = ({val}) ?? global::LiteDB.AOT.BsonValue.Null;");
                    return;
            }

            if (t is IArrayTypeSymbol binArr && binArr.ElementType.SpecialType == SpecialType.System_Byte)
            {
                w.Line($"{indent}{targetSlot} = (global::LiteDB.AOT.BsonValue)({val});");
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
                w.Line($"{indent}    var __col = new global::LiteDB.AOT.BsonArray();");
                w.Line($"{indent}    foreach (var __item in {val})");
                w.Line(indent + "    {");
                w.Line($"{indent}        global::LiteDB.AOT.BsonValue __v = global::LiteDB.AOT.BsonValue.Null;");
                WriteValueStatement(w, elem, "__item", "__v", indent + "        ");
                w.Line($"{indent}        __col.Add(__v ?? global::LiteDB.AOT.BsonValue.Null);");
                w.Line($"{indent}    }}");
                w.Line($"{indent}    {targetSlot} = __col;");
                w.Line(indent + "}");
                return;
            }

            if (collectionKind == "dict")
            {
                w.Line(indent + "{");
                w.Line($"{indent}    var __doc = new global::LiteDB.AOT.BsonDocument();");
                w.Line($"{indent}    foreach (var __kv in {val})");
                w.Line(indent + "    {");
                w.Line($"{indent}        global::LiteDB.AOT.BsonValue __v = global::LiteDB.AOT.BsonValue.Null;");
                WriteValueStatement(w, elem, "__kv.Value", "__v", indent + "        ");
                w.Line($"{indent}        __doc[__kv.Key] = __v ?? global::LiteDB.AOT.BsonValue.Null;");
                w.Line($"{indent}    }}");
                w.Line($"{indent}    {targetSlot} = __doc;");
                w.Line(indent + "}");
                return;
            }

            // Composite nested object: read its [Entity]/record properties directly (no reflection)
            w.Line(indent + "{");
            w.Line($"{indent}    var __obj = new global::LiteDB.AOT.BsonDocument();");
            foreach (var p in CollectMappableProperties(t))
            {
                var bsonName = p.GetAttributes().FirstOrDefault(a => a.AttributeClass?.Name == "FieldAttribute")?.ConstructorArguments.FirstOrDefault().Value as string ?? p.Name;
                WriteValueStatement(w, p.Type, $"{val}.{p.Name}", $"__obj[{Quote(bsonName)}]", indent + "    ");
            }
            w.Line($"{indent}    {targetSlot} = __obj;");
            w.Line(indent + "}");
        }

        private static string ReadExpression(ITypeSymbol type, string bsonExpr)
        {
            bool isNullable = type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T;
            var t = isNullable ? ((INamedTypeSymbol)type).TypeArguments[0] : type;
            string core;

            if (t.SpecialType == SpecialType.System_String)
            {
                core = $"global::LiteDB.AOT.BsonValueHelper.ReadString({bsonExpr})";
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
            else if (t.SpecialType == SpecialType.System_DateTime) core = $"({bsonExpr}.IsDateTime ? {bsonExpr}.AsDateTime : default(global::System.DateTime))";
            else if (t.ToDisplayString() == "System.DateTimeOffset") core = $"global::LiteDB.AOT.BsonValueHelper.FromDateTimeOffset({bsonExpr})";
            else if (t.ToDisplayString() == "System.Guid") core = $"({bsonExpr}.IsGuid ? {bsonExpr}.AsGuid : global::System.Guid.Empty)";
            else if (t.ToDisplayString() == "System.TimeSpan") core = $"global::LiteDB.AOT.BsonValueHelper.FromTimeSpan({bsonExpr})";
            else if (t.ToDisplayString() == "LiteDB.AOT.ObjectId") core = $"({bsonExpr}.IsObjectId ? {bsonExpr}.AsObjectId : global::LiteDB.AOT.ObjectId.Empty)";
            else if (t is IArrayTypeSymbol arrBin && arrBin.ElementType.SpecialType == SpecialType.System_Byte)
                core = $"({bsonExpr}.IsBinary ? {bsonExpr}.AsBinary : global::System.Array.Empty<byte>())";
            else if (t.TypeKind == TypeKind.Enum)
                core = $"(({FullName(t)})({bsonExpr}.IsNumber ? {bsonExpr}.AsInt32 : 0))";
            else if (t.ToDisplayString() == "LiteDB.AOT.BsonDocument") core = $"({bsonExpr}.AsDocument ?? new global::LiteDB.AOT.BsonDocument())";
            else if (t.ToDisplayString() == "LiteDB.AOT.BsonValue") core = $"({bsonExpr} ?? global::LiteDB.AOT.BsonValue.Null)";
            else if (t.ToDisplayString() == "LiteDB.AOT.BsonArray") core = $"({bsonExpr}.AsArray ?? new global::LiteDB.AOT.BsonArray())";
            else if (t is IArrayTypeSymbol arr2)
            {
                var itemRead = ReadExpression(arr2.ElementType, "__el");
                var elemFq = FullName(arr2.ElementType);
                core = $"({bsonExpr}.IsArray ? System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Select({bsonExpr}.AsArray, __el => {itemRead})) : global::System.Array.Empty<{elemFq}>())";
            }
            else if (t is INamedTypeSymbol nt && nt.IsGenericType)
            {
                var def = nt.OriginalDefinition.ToDisplayString();
                if (def == "System.Collections.Generic.List<T>")
                {
                    var itemRead = ReadExpression(nt.TypeArguments[0], "__el");
                    var listType = $"global::System.Collections.Generic.List<{FullName(nt.TypeArguments[0])}>";
                    core = $"({bsonExpr}.IsArray ? new {listType}(System.Linq.Enumerable.Select({bsonExpr}.AsArray, __el => {itemRead})) : new {listType}())";
                }
                else if (def == "System.Collections.Generic.Dictionary<TKey, TValue>")
                {
                    var vt = nt.TypeArguments[1];
                    var itemRead = ReadExpression(vt, "__kv.Value");
                    var dictType = $"global::System.Collections.Generic.Dictionary<string, {FullName(vt)}>";
                    core = $"({bsonExpr}.IsDocument ? new {dictType}(System.Linq.Enumerable.ToDictionary({bsonExpr}.AsDocument.GetElements(), __kv => __kv.Key, __kv => {itemRead}, global::System.StringComparer.Ordinal)) : new {dictType}())";
                }
                else
                {
                    core = ReadComposite(t, bsonExpr);
                }
            }
            else
            {
                core = ReadComposite(t, bsonExpr);
            }

            if (isNullable)
            {
                return $"({bsonExpr}.IsNull ? default(global::System.Nullable<{FullName(t)}>) : new global::System.Nullable<{FullName(t)}>({core}))";
            }

            if (t.IsReferenceType && type.SpecialType != SpecialType.System_String)
            {
                string defaultInstance;
                if (t is IArrayTypeSymbol arrDef)
                    defaultInstance = $"global::System.Array.Empty<{FullName(arrDef.ElementType)}>()";
                else
                    defaultInstance = ReadCompositeDefault(t);
                return $"({bsonExpr}.IsNull ? {defaultInstance} : {core})";
            }

            return core;
        }

        private static string ReadComposite(ITypeSymbol t, string bsonExpr)
        {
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
                        args.Add(ReadExpression(mp.Type, $"global::LiteDB.AOT.BsonValueHelper.GetField({bsonExpr}, {Quote(bn)})"));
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
                remainingInits.Add($"{p.Name} = {ReadExpression(p.Type, $"global::LiteDB.AOT.BsonValueHelper.GetField({bsonExpr}, {Quote(bn)})")}");
            }

            var initTail = remainingInits.Count > 0 ? $" {{ {string.Join(", ", remainingInits)} }}" : "";
            var construct = $"new {fq}({ctorArgs}){initTail}";
            return $"(({bsonExpr}.IsDocument) ? {construct} : {construct})";
        }

        private static string ReadCompositeDefault(ITypeSymbol t)
        {
            var fq = FullName(t);
            HasAccessibleConstruction(t, out var ctor);
            if (ctor.Parameters.Count == 0) return $"new {fq}()";
            var args = ctor.Parameters.Select(cp => $"default({FullName(cp.Type)})");
            return $"new {fq}({string.Join(", ", args)})";
        }

        private static string GetBsonName(IPropertySymbol p) =>
            p.GetAttributes().FirstOrDefault(a => a.AttributeClass?.Name == "FieldAttribute")?.ConstructorArguments.FirstOrDefault().Value as string ?? p.Name;

        #endregion

        private static void EmitSchemaAndFields(CodeWriter w, INamedTypeSymbol type, List<MemberPlan> members,
            List<(string Name, string Expr, bool Unique, string Field)> indexDefs)
        {
            var schemaClass = type.Name + "Schema";
            var fieldsClass = type.Name + "Fields";
            var fqType = FullName(type);
            var idMember = members.First(m => m.IsId);
            TryGetIdInfo(idMember.Symbol.Type, out var bsonAs, out var autoIdExpr);

            w.Line($"    public static class {schemaClass}");
            w.Line("    {");
            w.Line($"        public static readonly global::LiteDB.AOT.EntitySchema<{fqType}> Instance = new global::LiteDB.AOT.EntitySchema<{fqType}>");
            w.Line("        {");
            w.Line($"            Collection = \"{EscapeString(GetCollectionName(type))}\",");
            w.Line($"            Converter = new {type.Name}__BsonConverter(),");
            var idIsNullable = idMember.Symbol.Type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T;
            if (idIsNullable)
            {
                w.Line($"            GetId = static x => x!.{idMember.Symbol.Name}.HasValue ? (global::LiteDB.AOT.BsonValue)({UnboxNullableExpr(idMember.Symbol.Type, "x." + idMember.Symbol.Name)}) : global::LiteDB.AOT.BsonValue.Null,");
            }
            else if (idMember.Symbol.Type.SpecialType == SpecialType.System_String)
            {
                w.Line($"            GetId = static x => x!.{idMember.Symbol.Name} == null ? global::LiteDB.AOT.BsonValue.Null : (global::LiteDB.AOT.BsonValue)x.{idMember.Symbol.Name},");
            }
            else
            {
                w.Line($"            GetId = static x => (global::LiteDB.AOT.BsonValue)x!.{idMember.Symbol.Name},");
            }
            var idIsInit = idMember.Symbol.SetMethod?.IsInitOnly == true;
            if (idIsInit)
            {
                // C# forbids assigning init-only properties inside a lambda (CS8852). Auto-generated _id is returned by Insert.
                w.Line("            SetId = static (x, v) => { },");
            }
            else
            {
                w.Line($"            SetId = static (x, v) => x.{idMember.Symbol.Name} = v.{bsonAs}!,");
            }
            w.Line("            SetIdOrClone = null,");
            var idxItems = new List<string>();
            foreach (var ix in indexDefs)
            {
                idxItems.Add($"new global::LiteDB.AOT.IndexDefinition(\"{EscapeString(ix.Name)}\", \"{EscapeString(ix.Expr)}\", {(ix.Unique ? "true" : "false")}, \"{EscapeString(ix.Field)}\")");
            }
            w.Line("            Indexes = new global::LiteDB.AOT.IndexDefinition[] { " + string.Join(", ", idxItems) + " },");
            w.Line($"            AutoId = {autoIdExpr},");
            w.Line($"            Version = {GetEntityVersion(type)}");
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
