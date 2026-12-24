using Microsoft.CodeAnalysis;

namespace LiteDB.AOT.Generators
{
    internal static class Diagnostics
    {
        private const string Category = "LiteDB.AOT.Mapping";

        public static readonly DiagnosticDescriptor NoConstructor = new DiagnosticDescriptor(
            "NANODB001",
            "Entity lacks an accessible constructor path",
            "Entity '{0}' must be non-abstract and have a public or internal parameterless constructor (or a constructor with all-optional parameters)",
            Category, DiagnosticSeverity.Error, true);

        public static readonly DiagnosticDescriptor UnsupportedType = new DiagnosticDescriptor(
            "NANODB002",
            "Unsupported entity member type",
            "Member '{0}.{1}' of type '{2}' is not supported by the AOT mapper (object, interfaces, abstract types, non-string dictionary keys, or unsupported collection types)",
            Category, DiagnosticSeverity.Error, true);

        public static readonly DiagnosticDescriptor InvalidId = new DiagnosticDescriptor(
            "NANODB003",
            "Missing or unsupported [Id] member",
            "Entity '{0}' must declare exactly one [Id] property of type int, long, string, Guid, or ObjectId (nullable variants allowed)",
            Category, DiagnosticSeverity.Error, true);

        public static readonly DiagnosticDescriptor DuplicateField = new DiagnosticDescriptor(
            "NANODB004",
            "Conflicting BSON field names",
            "Entity '{0}' has conflicting BSON field or constant name '{1}' (field names are case-insensitive)",
            Category, DiagnosticSeverity.Error, true);

        public static readonly DiagnosticDescriptor NotPartial = new DiagnosticDescriptor(
            "NANODB005",
            "Entity must be partial",
            "Entity '{0}' must be declared 'partial' (and its containing types must also be partial)",
            Category, DiagnosticSeverity.Error, true);

        public static readonly DiagnosticDescriptor InvalidIndexField = new DiagnosticDescriptor(
            "NANODB006",
            "Index references missing or ignored field",
            "Index on entity '{0}' references field '{1}' which does not exist on the entity or is marked [Ignore]",
            Category, DiagnosticSeverity.Error, true);

        public static readonly DiagnosticDescriptor IdNotWritable = new DiagnosticDescriptor(
            "NANODB007",
            "[Id] property must be writable",
            "Entity '{0}' declares [Id] property '{1}' which must have a public or internal set accessor; init-only or get-only ids are not supported because the generated code writes the assigned id back to the instance",
            Category, DiagnosticSeverity.Error, true);

        public static readonly DiagnosticDescriptor CyclicEntityGraph = new DiagnosticDescriptor(
            "NANODB008",
            "Cyclic entity graph is not supported",
            "Member '{0}.{1}' leads back to entity type '{0}' (self-referencing or mutually referencing types cannot be serialized as nested documents); store the id and resolve it explicitly with LoadRelated instead",
            Category, DiagnosticSeverity.Error, true);

        public static readonly DiagnosticDescriptor IndexNameCollision = new DiagnosticDescriptor(
            "NANODB009",
            "Index name collision",
            "Entity '{0}' declares more than one index named '{1}'; give one of them an explicit Name argument on the Index attribute",
            Category, DiagnosticSeverity.Error, true);
    }
}
