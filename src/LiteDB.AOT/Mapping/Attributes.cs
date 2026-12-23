using System;

namespace LiteDB.AOT
{
    /// <summary>
    /// Marks a class or record for compile-time BSON mapping generation.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class, Inherited = false)]
    public sealed class EntityAttribute : Attribute
    {
        public string Name { get; }
        public int Version { get; set; } = 1;

        public EntityAttribute()
        {
        }

        public EntityAttribute(string name)
        {
            Name = name;
        }
    }

    /// <summary>
    /// Marks the primary key member. Stored as BSON field "_id" to preserve LiteDB v5 file compatibility.
    /// </summary>
    [AttributeUsage(AttributeTargets.Property)]
    public sealed class IdAttribute : Attribute
    {
    }

    /// <summary>
    /// Excludes a property from generated BSON mapping.
    /// </summary>
    [AttributeUsage(AttributeTargets.Property)]
    public sealed class IgnoreAttribute : Attribute
    {
    }

    /// <summary>
    /// Overrides the BSON field name of a mapped property (useful when migrating/renaming fields).
    /// </summary>
    [AttributeUsage(AttributeTargets.Property)]
    public sealed class FieldAttribute : Attribute
    {
        public string Name { get; }

        public FieldAttribute(string name)
        {
            Name = name;
        }
    }

    /// <summary>
    /// Declares an index to be created with EntitySchema.Indexes and ensured by NanoDatabase.
    /// FieldOrPath is the member name or mapped field name; non-Id paths are stored without "$." prefix internally.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
    public sealed class IndexAttribute : Attribute
    {
        public string Field { get; }
        public string Name { get; set; }
        public bool Unique { get; set; }

        public IndexAttribute(string field)
        {
            Field = field;
        }
    }
}
