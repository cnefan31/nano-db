using System;

namespace LiteDB.AOT
{
    /// <summary>
    /// Static helpers for BSON coercions used by generated converters and predicate builders (no reflection).
    /// </summary>
    public static class BsonValueHelper
    {
        public static string ReadString(BsonValue value) => value != null && value.IsString ? value.AsString : "";
        public static BsonValue GetField(BsonValue doc, string key) => doc != null && doc.IsDocument ? doc.AsDocument[key] : BsonValue.Null;
        public static BsonValue ToBson(DateTimeOffset value) => new BsonValue(value.UtcDateTime);

        public static DateTimeOffset FromDateTimeOffset(BsonValue value)
        {
            if (value == null || value.IsNull) return default;
            return value.AsDateTime.ToUniversalTime();
        }

        public static BsonValue ToBson(TimeSpan value) => new BsonValue(value.Ticks);

        public static TimeSpan FromTimeSpan(BsonValue value) => new TimeSpan(value.AsInt64);

        public static BsonValue ToBsonIdString(ObjectId value) => new BsonValue(value.ToString());

        /// <summary>
        /// Coerces common numeric/string parameter values to BSON matching upstream numeric comparisons.
        /// </summary>
        public static BsonValue ToBsonValue(object value)
        {
            if (value == null) return BsonValue.Null;
            if (value is BsonValue bv) return bv;
            if (value is int i) return new BsonValue(i);
            if (value is long l) return new BsonValue(l);
            if (value is short s) return new BsonValue((int)s);
            if (value is byte b) return new BsonValue((int)b);
            if (value is sbyte sb) return new BsonValue((int)sb);
            if (value is ushort us) return new BsonValue((int)us);
            if (value is uint ui) return new BsonValue((long)ui);
            if (value is ulong ul) return new BsonValue(unchecked((long)ul));
            if (value is float f) return new BsonValue((double)f);
            if (value is double d) return new BsonValue(d);
            if (value is decimal dec) return new BsonValue(dec);
            if (value is bool bo) return new BsonValue(bo);
            if (value is string str) return new BsonValue(str);
            if (value is byte[] bin) return new BsonValue(bin);
            if (value is DateTime dt) return new BsonValue(dt);
            if (value is DateTimeOffset dto) return new BsonValue(dto.UtcDateTime);
            if (value is Guid g) return new BsonValue(g);
            if (value is ObjectId oid) return new BsonValue(oid);
            if (value is TimeSpan ts) return new BsonValue(ts.Ticks);
            if (value is Enum) throw new NotSupportedException("Use an explicit numeric value or BsonValue for enum predicates to stay AOT-safe.");

            throw new NotSupportedException($"Unsupported query parameter type: {value.GetType().FullName}");
        }
    }
}
