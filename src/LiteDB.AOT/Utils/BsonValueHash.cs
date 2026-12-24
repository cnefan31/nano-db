using System;
using System.Collections.Generic;
using System.Globalization;

namespace LiteDB.AOT
{
    /// <summary>
    /// Hash function consistent with <see cref="BsonValue.CompareTo(BsonValue, Collation)"/>:
    /// values that compare equal (cross numeric types, DateTime kinds, documents/arrays) produce the same hash.
    /// Used by <see cref="BsonValueEqualityComparer"/> and <see cref="Collation.GetHashCode(BsonValue)"/>.
    /// </summary>
    internal static class BsonValueHash
    {
        public static int Compute(BsonValue value, Collation collation = null)
        {
            if (value == null) return 0;

            unchecked
            {
                switch (value.Type)
                {
                    case BsonType.Null:
                    case BsonType.MinValue:
                    case BsonType.MaxValue:
                        return 0;

                    // cross-type numeric equality compares via decimal, so the hash must too
                    case BsonType.Int32:
                    case BsonType.Int64:
                    case BsonType.Double:
                    case BsonType.Decimal:
                        return SafeDecimal(value);

                    case BsonType.String:
                        return StringHash(value.AsString ?? string.Empty, collation);

                    case BsonType.Document:
                        var dh = 17;
                        foreach (var key in value.AsDocument.Keys)
                            dh = 37 * dh + Compute(value.AsDocument[key], collation);
                        return dh;

                    case BsonType.Array:
                        var ah = 19;
                        foreach (var item in value.AsArray)
                            ah = 37 * ah + Compute(item, collation);
                        return ah;

                    case BsonType.Binary:
                        var bh = 23;
                        foreach (var b in value.AsBinary ?? Array.Empty<byte>())
                            bh = 37 * bh + b;
                        return bh;

                    case BsonType.DateTime:
                        var dt = value.AsDateTime;
                        if (dt.Kind != DateTimeKind.Utc) dt = dt.ToUniversalTime();
                        return dt.Ticks.GetHashCode();

                    default:
                        return value.RawValue != null ? value.RawValue.GetHashCode() : 0;
                }
            }
        }

        private static int SafeDecimal(BsonValue value)
        {
            try
            {
                return Convert.ToDecimal(value.RawValue, CultureInfo.InvariantCulture).GetHashCode();
            }
            catch (OverflowException)
            {
                // doubles outside the decimal range: CompareTo would throw as well; keep the hash total
                return Convert.ToDouble(value.RawValue, CultureInfo.InvariantCulture).GetHashCode();
            }
        }

        private static int StringHash(string s, Collation collation)
        {
            if (collation == null || collation.SortOptions == CompareOptions.Ordinal)
                return StringComparer.Ordinal.GetHashCode(s);

            // culture-aware collations can equate strings that differ by case or culture rules.
            // A constant hash keeps the equality contract (equal => equal hash); the hash is coarse on purpose.
            return 1;
        }
    }
}
