using System;
using System.Collections.Generic;

namespace PicoDB
{
    /// <summary>
    /// Compile-time generated converter between a POCO and a BSON document. Only BsonDocument crosses the engine boundary.
    /// </summary>
    public interface IBsonConverter<T>
    {
        void Write(T value, BsonDocument doc);
        T Read(BsonDocument doc);
    }

    /// <summary>
    /// Static index metadata produced by the source generator.
    /// </summary>
    public sealed class IndexDefinition
    {
        public IndexDefinition(string name, string expression, bool unique = false, string? field = null)
        {
            Name = name;
            Expression = expression;
            Unique = unique;
            Field = field;
        }

        public string Name { get; }
        public string Expression { get; }
        public bool Unique { get; }
        /// <summary>BSON field name if single-field index, otherwise null.</summary>
        public string? Field { get; }
    }

    /// <summary>
    /// Entity mapping schema consumed by PicoCollection&lt;T&gt;.
    /// </summary>
    public sealed class EntitySchema<T>
    {
        public required string Collection { get; init; }
        public required IBsonConverter<T> Converter { get; init; }
        public required Func<T, BsonValue> GetId { get; init; }
        public required Action<T, BsonValue> SetId { get; init; }

        public IndexDefinition[] Indexes { get; init; } = Array.Empty<IndexDefinition>();

        /// <summary>Default BsonAutoId inferred from the Id CLR type by the generator (nullable -> inferred at runtime too).</summary>
        public BsonAutoId AutoId { get; init; } = BsonAutoId.Int32;

        /// <summary>
        /// False when the Id CLR type has no engine auto-increment (string ids). In that case Insert requires an
        /// explicitly assigned id and throws ArgumentException when it is missing/empty (PICODB/P0-3).
        /// </summary>
        public bool AutoIdSupported { get; init; } = true;

        /// <summary>Schema version from [Entity(Version = ...)] used for explicit migration tracking.</summary>
        public int Version { get; init; } = 1;

        /// <summary>
        /// issue #1: CLR property path -> BSON field path for members whose BSON name differs from the property
        /// name, e.g. "$.OwnerType" -> "$.owner_type" for <c>[Field("owner_type")] public string OwnerType</c>.
        /// Both sides are normalised tier-2 field paths ("$.A.B" / "$.[\"A B\"]"); the comparer is
        /// case-insensitive because BSON field names are matched case-insensitively by the engine.
        /// Only differing members are listed, so an absent/empty map means "nothing to translate".
        /// Emitted by the source generator; a hand-written schema may leave it null.
        /// </summary>
        public IReadOnlyDictionary<string, string>? FieldMap { get; init; }
    }
}
