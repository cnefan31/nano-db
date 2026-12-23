using System;

namespace LiteDB.AOT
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
        public IndexDefinition(string name, string expression, bool unique = false, string field = null)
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
        public string Field { get; }
    }

    /// <summary>
    /// Entity mapping schema consumed by NanoCollection&lt;T&gt;.
    /// </summary>
    public sealed class EntitySchema<T>
    {
        public required string Collection { get; init; }
        public required IBsonConverter<T> Converter { get; init; }
        public required Func<T, BsonValue> GetId { get; init; }
        public required Action<T, BsonValue> SetId { get; init; }

        /// <summary>
        /// Optional immutable-friendly id setter. When Id is an init-only property, SetId cannot assign in-place (CS8852),
        /// so generated code assigns via object initializer and returns the instance here. NanoCollection calls SetIdOrClone first when non-null.
        /// </summary>
        public Func<T, BsonValue, T> SetIdOrClone { get; init; }

        public IndexDefinition[] Indexes { get; init; } = Array.Empty<IndexDefinition>();

        /// <summary>Default BsonAutoId inferred from the Id CLR type by the generator (nullable -> inferred at runtime too).</summary>
        public BsonAutoId AutoId { get; init; } = BsonAutoId.Int32;

        /// <summary>Schema version from [Entity(Version = ...)] used for explicit migration tracking.</summary>
        public int Version { get; init; } = 1;
    }
}
