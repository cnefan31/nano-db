using System;

namespace PicoDB
{
    /// <summary>
    /// Static helpers for BSON coercions used by generated converters and predicate builders (no reflection).
    /// </summary>
    public static class BsonValueHelper
    {
        /// <summary>
        /// Reads a string member. Missing, null or non-string BSON values produce CLR null (never "").
        /// Empty strings are stored as empty strings, so null and "" stay distinguishable (P0-1).
        /// </summary>
        public static string? ReadString(BsonValue value) => value != null && value.IsString ? value.AsString : null;
        public static BsonValue GetField(BsonValue? doc, string key) => doc != null && doc.IsDocument ? doc.AsDocument[key] : BsonValue.Null;
        public static BsonValue ToBson(DateTimeOffset value) => new BsonValue(value.UtcDateTime);

        /// <summary>
        /// Normalizes a DateTime before it is stored: Local is converted to UTC, Utc is kept as-is and
        /// Unspecified is interpreted as UTC (never as machine-local time). The engine stores UTC ticks,
        /// so this makes persisted values independent of the writing machine's time zone (P1-9).
        /// </summary>
        public static DateTime NormalizeDateTime(DateTime value) =>
            value.Kind == DateTimeKind.Local ? value.ToUniversalTime() :
            value.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(value, DateTimeKind.Utc) :
            value;

        /// <summary>DateTime member write path used by generated converters (see NormalizeDateTime).</summary>
        public static BsonValue ToBson(DateTime value) => new BsonValue(NormalizeDateTime(value));

        /// <summary>
        /// Read path for a DateTime member: the engine stores UTC ticks; normalize so that a value read back
        /// has the same instant regardless of the local time zone kind reported by the buffer reader.
        /// </summary>
        public static DateTime FromDateTime(BsonValue? value)
        {
            if (value == null || value.IsNull || !value.IsDateTime) return default;
            // Same NormalizeDateTime as the write path: Local -> UTC, Unspecified -> treated as UTC, Utc kept.
            // (Using ToUniversalTime() here would silently read an Unspecified value as machine-local time.)
            return NormalizeDateTime(value.AsDateTime);
        }

        public static DateTimeOffset FromDateTimeOffset(BsonValue? value)
        {
            if (value == null || value.IsNull || !value.IsDateTime) return default;
            // R3-R5: reuse the same NormalizeDateTime as the write path and ToLiteral instead of a second
            // ToUniversalTime() implementation (Unspecified must be read as UTC here too).
            return new DateTimeOffset(NormalizeDateTime(value.AsDateTime), TimeSpan.Zero);
        }

        public static BsonValue ToBson(TimeSpan value) => new BsonValue(value.Ticks);

        public static TimeSpan FromTimeSpan(BsonValue value) => new TimeSpan(value.AsInt64);

        public static BsonValue ToBsonIdString(ObjectId value) => new BsonValue(value.ToString());

        /// <summary>
        /// Coerces common numeric/string parameter values to BSON matching upstream numeric comparisons.
        /// </summary>
        public static BsonValue ToBsonValue(object? value)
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
            if (value is DateTime dt) return new BsonValue(NormalizeDateTime(dt));
            if (value is DateTimeOffset dto) return new BsonValue(dto.UtcDateTime);
            if (value is Guid g) return new BsonValue(g);
            if (value is ObjectId oid) return new BsonValue(oid);
            if (value is TimeSpan ts) return new BsonValue(ts.Ticks);
            if (value is Enum en) return EnumToNumber(en);

            throw new NotSupportedException($"Unsupported query parameter type: {value.GetType().FullName}");
        }

        /// <summary>
        /// Enum predicates must use the same numeric representation the generated converter writes (P1-7):
        /// int for byte/sbyte/short/ushort/int enums, long for uint/long/ulong enums.
        /// </summary>
        private static BsonValue EnumToNumber(Enum value)
        {
            switch (Type.GetTypeCode(Enum.GetUnderlyingType(value.GetType())))
            {
                case TypeCode.Byte: return new BsonValue(Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture));
                case TypeCode.SByte: return new BsonValue(Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture));
                case TypeCode.Int16: return new BsonValue(Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture));
                case TypeCode.UInt16: return new BsonValue(Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture));
                case TypeCode.Int32: return new BsonValue(Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture));
                case TypeCode.UInt32: return new BsonValue(Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture));
                case TypeCode.Int64: return new BsonValue(Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture));
                case TypeCode.UInt64: return new BsonValue(unchecked((long)Convert.ToUInt64(value, System.Globalization.CultureInfo.InvariantCulture)));
                default: throw new NotSupportedException($"Unsupported enum underlying type for {value.GetType().FullName}.");
            }
        }
    }
}
