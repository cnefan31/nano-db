using Microsoft.CodeAnalysis;

namespace PicoDB.Generators
{
    internal static class Diagnostics
    {
        private const string Category = "PicoDB.Mapping";

        public static readonly DiagnosticDescriptor NoConstructor = new DiagnosticDescriptor(
            "PICODB001",
            "Entity lacks an accessible constructor path",
            "Entity '{0}' must be non-abstract and have a public or internal parameterless constructor (or a constructor with all-optional parameters)",
            Category, DiagnosticSeverity.Error, true);

        public static readonly DiagnosticDescriptor UnsupportedType = new DiagnosticDescriptor(
            "PICODB002",
            "Unsupported entity member type",
            "Member '{0}.{1}' of type '{2}' is not supported by the AOT mapper (object, interfaces, abstract types, non-string dictionary keys, or unsupported collection types)",
            Category, DiagnosticSeverity.Error, true);

        public static readonly DiagnosticDescriptor InvalidId = new DiagnosticDescriptor(
            "PICODB003",
            "Missing or unsupported [Id] member",
            "Entity '{0}' must declare exactly one [Id] property of type int, long, string, Guid, or ObjectId (nullable variants allowed)",
            Category, DiagnosticSeverity.Error, true);

        public static readonly DiagnosticDescriptor DuplicateField = new DiagnosticDescriptor(
            "PICODB004",
            "Conflicting BSON field names",
            "Entity '{0}' has conflicting BSON field or constant name '{1}' (field names are case-insensitive)",
            Category, DiagnosticSeverity.Error, true);

        public static readonly DiagnosticDescriptor NotPartial = new DiagnosticDescriptor(
            "PICODB005",
            "Entity must be partial",
            "Entity '{0}' must be declared 'partial' (and its containing types must also be partial)",
            Category, DiagnosticSeverity.Error, true);

        public static readonly DiagnosticDescriptor InvalidIndexField = new DiagnosticDescriptor(
            "PICODB006",
            "Index references missing or ignored field",
            "Index on entity '{0}' references field '{1}' which does not exist on the entity or is marked [Ignore]",
            Category, DiagnosticSeverity.Error, true);

        public static readonly DiagnosticDescriptor IdNotWritable = new DiagnosticDescriptor(
            "PICODB007",
            "[Id] property must be writable",
            "Entity '{0}' declares [Id] property '{1}' which must have a public or internal set accessor; init-only or get-only ids are not supported because the generated code writes the assigned id back to the instance",
            Category, DiagnosticSeverity.Error, true);

        public static readonly DiagnosticDescriptor CyclicEntityGraph = new DiagnosticDescriptor(
            "PICODB008",
            "Cyclic entity graph is not supported",
            "Entity '{0}' contains a cyclic member graph: {1} (self-referencing or mutually referencing types cannot be serialized as nested documents); store the id and resolve it explicitly with LoadRelated instead",
            Category, DiagnosticSeverity.Error, true);

        public static readonly DiagnosticDescriptor IndexNameCollision = new DiagnosticDescriptor(
            "PICODB009",
            "Index name collision",
            "Entity '{0}' declares more than one index named '{1}'; give one of them an explicit Name argument on the Index attribute",
            Category, DiagnosticSeverity.Error, true);

        public static readonly DiagnosticDescriptor InaccessibleSetter = new DiagnosticDescriptor(
            "PICODB010",
            "Mapped property setter is not accessible",
            "Member '{0}.{1}' has a set accessor that is not public or internal, so the generated converter cannot assign it; make the setter public/internal or mark the property [Ignore] (get-only computed properties are skipped automatically)",
            Category, DiagnosticSeverity.Error, true);

        /// <summary>
        /// issue #1: a string literal passed as the field argument of a tier-2 Query.* builder (or OrderBy) is a
        /// C# property name of a known entity but not one of its BSON field names. The typed collection
        /// (PicoCollection&lt;T&gt;) translates it through the generated EntitySchema.FieldMap, but the raw
        /// PicoBsonCollection and tier-1 string expressions only understand BSON paths, so the literal silently
        /// matches nothing there. Warning (not Error): the translated call is correct, the constant is clearer.
        /// </summary>
        public static readonly DiagnosticDescriptor FieldArgumentIsPropertyName = new DiagnosticDescriptor(
            "PICODB011",
            "Field argument is a C# property name, not a BSON field name",
            "Field argument '{0}' is the C# property name of entity '{1}', not a BSON field name; use '{2}' instead (PicoCollection<{1}> translates it automatically, PicoBsonCollection and tier-1 string expressions do not)",
            "PicoDB.Usage", DiagnosticSeverity.Warning, true);
    }
}
