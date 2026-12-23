using System;
using System.Collections.Generic;

namespace LiteDB.AOT
{
    /// <summary>
    /// Static dispatch table for all BSON expression methods. Replaces MethodInfo-based reflection lookup.
    /// </summary>
    internal static class BsonFunctionTable
    {
        private static readonly Dictionary<string, MethodDescriptor> Methods;

        // Static constructor guarantees single-threaded, once-only initialization with CLR memory barriers
        // (beforefieldinit is not emitted because an explicit static ctor exists).
        static BsonFunctionTable()
        {
            Methods = new Dictionary<string, MethodDescriptor>(StringComparer.OrdinalIgnoreCase);
            InitializeMethods();
        }

        public static void EnsureInitialized() { }

        public static MethodDescriptor GetMethod(string name, int parameterCount)
        {
            EnsureInitialized();
            return Methods.TryGetValue(name.ToUpperInvariant() + "~" + parameterCount, out var desc) ? desc : null;
        }

        private static void AddMethod(string key, bool ReturnsEnumerable, bool IsVolatile, bool HasCollation, ParamKind[] ParamKinds,
            Func<EvalContext, CallArgs, BsonValue> Scalar = null,
            Func<EvalContext, CallArgs, IEnumerable<BsonValue>> Multi = null)
        {
            Methods[key] = new MethodDescriptor
            {
                Key = key,
                ReturnsEnumerable = ReturnsEnumerable,
                IsVolatile = IsVolatile,
                HasCollation = HasCollation,
                ParamKinds = ParamKinds,
                Scalar = Scalar,
                Multi = Multi
            };
        }

        private static void InitializeMethods()
        {
            // Auto-generated static dispatch entries from BsonExpressionMethods (explicit lambdas, zero reflection).
            AddMethod("ABS~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.ABS(a.V[0]));
            AddMethod("ANY~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Enumerable }, Scalar: static (c, a) => BsonExpressionMethods.ANY(a.S[0]));
            AddMethod("ARRAY~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Enumerable }, Scalar: static (c, a) => BsonExpressionMethods.ARRAY(a.S[0]));
            AddMethod("AVG~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Enumerable }, Scalar: static (c, a) => BsonExpressionMethods.AVG(a.S[0]));
            AddMethod("BINARY~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.BINARY(a.V[0]));
            AddMethod("BOOLEAN~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.BOOLEAN(a.V[0]));
            AddMethod("BOOL~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.BOOL(a.V[0]));
            AddMethod("COALESCE~2", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar, ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.COALESCE(a.V[0], a.V[1]));
            AddMethod("COUNT~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Enumerable }, Scalar: static (c, a) => BsonExpressionMethods.COUNT(a.S[0]));
            AddMethod("DATEADD~3", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar, ParamKind.Scalar, ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.DATEADD(a.V[0], a.V[1], a.V[2]));
            AddMethod("DATEDIFF~3", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar, ParamKind.Scalar, ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.DATEDIFF(a.V[0], a.V[1], a.V[2]));
            AddMethod("DATETIME_UTC~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: true, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.DATETIME_UTC(c.Collation, a.V[0]));
            AddMethod("DATETIME_UTC~2", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar, ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.DATETIME_UTC(a.V[0], a.V[1]));
            AddMethod("DATETIME_UTC~3", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar, ParamKind.Scalar, ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.DATETIME_UTC(a.V[0], a.V[1], a.V[2]));
            AddMethod("DATETIME~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: true, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.DATETIME(c.Collation, a.V[0]));
            AddMethod("DATETIME~2", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar, ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.DATETIME(a.V[0], a.V[1]));
            AddMethod("DATETIME~3", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar, ParamKind.Scalar, ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.DATETIME(a.V[0], a.V[1], a.V[2]));
            AddMethod("DATE_UTC~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: true, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.DATE_UTC(c.Collation, a.V[0]));
            AddMethod("DATE_UTC~2", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar, ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.DATE_UTC(a.V[0], a.V[1]));
            AddMethod("DATE_UTC~3", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar, ParamKind.Scalar, ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.DATE_UTC(a.V[0], a.V[1], a.V[2]));
            AddMethod("DATE~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: true, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.DATE(c.Collation, a.V[0]));
            AddMethod("DATE~2", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar, ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.DATE(a.V[0], a.V[1]));
            AddMethod("DATE~3", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar, ParamKind.Scalar, ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.DATE(a.V[0], a.V[1], a.V[2]));
            AddMethod("DAY~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.DAY(a.V[0]));
            AddMethod("DECIMAL~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: true, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.DECIMAL(c.Collation, a.V[0]));
            AddMethod("DECIMAL~2", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar, ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.DECIMAL(a.V[0], a.V[1]));
            AddMethod("DOUBLE~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: true, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.DOUBLE(c.Collation, a.V[0]));
            AddMethod("DOUBLE~2", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar, ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.DOUBLE(a.V[0], a.V[1]));
            AddMethod("EXTEND~2", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar, ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.EXTEND(a.V[0], a.V[1]));
            AddMethod("FIRST~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Enumerable }, Scalar: static (c, a) => BsonExpressionMethods.FIRST(a.S[0]));
            AddMethod("FORMAT~2", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar, ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.FORMAT(a.V[0], a.V[1]));
            AddMethod("GUID~0", ReturnsEnumerable: false, IsVolatile: true, HasCollation: false, ParamKinds: new ParamKind[0], Scalar: static (c, a) => BsonExpressionMethods.GUID());
            AddMethod("GUID~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.GUID(a.V[0]));
            AddMethod("HOUR~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.HOUR(a.V[0]));
            AddMethod("IIF~3", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar, ParamKind.Scalar, ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.IIF(a.V[0], a.V[1], a.V[2]));
            AddMethod("INDEXOF~2", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar, ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.INDEXOF(a.V[0], a.V[1]));
            AddMethod("INDEXOF~3", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar, ParamKind.Scalar, ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.INDEXOF(a.V[0], a.V[1], a.V[2]));
            AddMethod("INT32~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.INT32(a.V[0]));
            AddMethod("INT64~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.INT64(a.V[0]));
            AddMethod("INT~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.INT(a.V[0]));
            AddMethod("IS_ARRAY~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.IS_ARRAY(a.V[0]));
            AddMethod("IS_BINARY~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.IS_BINARY(a.V[0]));
            AddMethod("IS_BOOLEAN~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.IS_BOOLEAN(a.V[0]));
            AddMethod("IS_BOOL~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.IS_BOOL(a.V[0]));
            AddMethod("IS_DATETIME~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.IS_DATETIME(a.V[0]));
            AddMethod("IS_DATE~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.IS_DATE(a.V[0]));
            AddMethod("IS_DECIMAL~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.IS_DECIMAL(a.V[0]));
            AddMethod("IS_DOCUMENT~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.IS_DOCUMENT(a.V[0]));
            AddMethod("IS_DOUBLE~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.IS_DOUBLE(a.V[0]));
            AddMethod("IS_GUID~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.IS_GUID(a.V[0]));
            AddMethod("IS_INT32~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.IS_INT32(a.V[0]));
            AddMethod("IS_INT64~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.IS_INT64(a.V[0]));
            AddMethod("IS_INT~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.IS_INT(a.V[0]));
            AddMethod("IS_LONG~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.IS_LONG(a.V[0]));
            AddMethod("IS_MATCH~2", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar, ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.IS_MATCH(a.V[0], a.V[1]));
            AddMethod("IS_MAXVALUE~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.IS_MAXVALUE(a.V[0]));
            AddMethod("IS_MINVALUE~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.IS_MINVALUE(a.V[0]));
            AddMethod("IS_NULL~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.IS_NULL(a.V[0]));
            AddMethod("IS_NUMBER~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.IS_NUMBER(a.V[0]));
            AddMethod("IS_OBJECTID~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.IS_OBJECTID(a.V[0]));
            AddMethod("IS_STRING~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.IS_STRING(a.V[0]));
            AddMethod("JOIN~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Enumerable }, Scalar: static (c, a) => BsonExpressionMethods.JOIN(a.S[0]));
            AddMethod("JOIN~2", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Enumerable, ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.JOIN(a.S[0], a.V[1]));
            AddMethod("JSON~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.JSON(a.V[0]));
            AddMethod("LAST~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Enumerable }, Scalar: static (c, a) => BsonExpressionMethods.LAST(a.S[0]));
            AddMethod("LENGTH~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.LENGTH(a.V[0]));
            AddMethod("LONG~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.LONG(a.V[0]));
            AddMethod("LOWER~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.LOWER(a.V[0]));
            AddMethod("LPAD~3", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar, ParamKind.Scalar, ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.LPAD(a.V[0], a.V[1], a.V[2]));
            AddMethod("LTRIM~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.LTRIM(a.V[0]));
            AddMethod("MATCH~3", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar, ParamKind.Scalar, ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.MATCH(a.V[0], a.V[1], a.V[2]));
            AddMethod("MAXVALUE~0", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new ParamKind[0], Scalar: static (c, a) => BsonExpressionMethods.MAXVALUE());
            AddMethod("MAX~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Enumerable }, Scalar: static (c, a) => BsonExpressionMethods.MAX(a.S[0]));
            AddMethod("MINUTE~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.MINUTE(a.V[0]));
            AddMethod("MINVALUE~0", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new ParamKind[0], Scalar: static (c, a) => BsonExpressionMethods.MINVALUE());
            AddMethod("MIN~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Enumerable }, Scalar: static (c, a) => BsonExpressionMethods.MIN(a.S[0]));
            AddMethod("MONTH~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.MONTH(a.V[0]));
            AddMethod("NOW_UTC~0", ReturnsEnumerable: false, IsVolatile: true, HasCollation: false, ParamKinds: new ParamKind[0], Scalar: static (c, a) => BsonExpressionMethods.NOW_UTC());
            AddMethod("NOW~0", ReturnsEnumerable: false, IsVolatile: true, HasCollation: false, ParamKinds: new ParamKind[0], Scalar: static (c, a) => BsonExpressionMethods.NOW());
            AddMethod("OBJECTID~0", ReturnsEnumerable: false, IsVolatile: true, HasCollation: false, ParamKinds: new ParamKind[0], Scalar: static (c, a) => BsonExpressionMethods.OBJECTID());
            AddMethod("OBJECTID~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.OBJECTID(a.V[0]));
            AddMethod("OID_CREATIONTIME~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.OID_CREATIONTIME(a.V[0]));
            AddMethod("POW~2", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar, ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.POW(a.V[0], a.V[1]));
            AddMethod("RANDOM~0", ReturnsEnumerable: false, IsVolatile: true, HasCollation: false, ParamKinds: new ParamKind[0], Scalar: static (c, a) => BsonExpressionMethods.RANDOM());
            AddMethod("RANDOM~2", ReturnsEnumerable: false, IsVolatile: true, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar, ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.RANDOM(a.V[0], a.V[1]));
            AddMethod("REPLACE~3", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar, ParamKind.Scalar, ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.REPLACE(a.V[0], a.V[1], a.V[2]));
            AddMethod("ROUND~2", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar, ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.ROUND(a.V[0], a.V[1]));
            AddMethod("RPAD~3", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar, ParamKind.Scalar, ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.RPAD(a.V[0], a.V[1], a.V[2]));
            AddMethod("RTRIM~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.RTRIM(a.V[0]));
            AddMethod("SECOND~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.SECOND(a.V[0]));
            AddMethod("STRING~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.STRING(a.V[0]));
            AddMethod("SUBSTRING~2", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar, ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.SUBSTRING(a.V[0], a.V[1]));
            AddMethod("SUBSTRING~3", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar, ParamKind.Scalar, ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.SUBSTRING(a.V[0], a.V[1], a.V[2]));
            AddMethod("SUM~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Enumerable }, Scalar: static (c, a) => BsonExpressionMethods.SUM(a.S[0]));
            AddMethod("TODAY~0", ReturnsEnumerable: false, IsVolatile: true, HasCollation: false, ParamKinds: new ParamKind[0], Scalar: static (c, a) => BsonExpressionMethods.TODAY());
            AddMethod("TO_LOCAL~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.TO_LOCAL(a.V[0]));
            AddMethod("TO_UTC~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.TO_UTC(a.V[0]));
            AddMethod("TRIM~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.TRIM(a.V[0]));
            AddMethod("UPPER~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.UPPER(a.V[0]));
            AddMethod("YEAR~1", ReturnsEnumerable: false, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Scalar: static (c, a) => BsonExpressionMethods.YEAR(a.V[0]));
            AddMethod("CONCAT~2", ReturnsEnumerable: true, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Enumerable, ParamKind.Enumerable }, Multi: static (c, a) => BsonExpressionMethods.CONCAT(a.S[0], a.S[1]));
            AddMethod("DISTINCT~1", ReturnsEnumerable: true, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Enumerable }, Multi: static (c, a) => BsonExpressionMethods.DISTINCT(a.S[0]));
            AddMethod("EXCEPT~2", ReturnsEnumerable: true, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Enumerable, ParamKind.Enumerable }, Multi: static (c, a) => BsonExpressionMethods.EXCEPT(a.S[0], a.S[1]));
            AddMethod("ITEMS~1", ReturnsEnumerable: true, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Multi: static (c, a) => BsonExpressionMethods.ITEMS(a.V[0]));
            AddMethod("KEYS~1", ReturnsEnumerable: true, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Multi: static (c, a) => BsonExpressionMethods.KEYS(a.V[0]));
            AddMethod("SPLIT~2", ReturnsEnumerable: true, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar, ParamKind.Scalar }, Multi: static (c, a) => BsonExpressionMethods.SPLIT(a.V[0], a.V[1]));
            AddMethod("SPLIT~3", ReturnsEnumerable: true, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar, ParamKind.Scalar, ParamKind.Scalar }, Multi: static (c, a) => BsonExpressionMethods.SPLIT(a.V[0], a.V[1], a.V[2]));
            AddMethod("TOP~2", ReturnsEnumerable: true, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Enumerable, ParamKind.Scalar }, Multi: static (c, a) => BsonExpressionMethods.TOP(a.S[0], a.V[1]));
            AddMethod("UNION~2", ReturnsEnumerable: true, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Enumerable, ParamKind.Enumerable }, Multi: static (c, a) => BsonExpressionMethods.UNION(a.S[0], a.S[1]));
            AddMethod("VALUES~1", ReturnsEnumerable: true, IsVolatile: false, HasCollation: false, ParamKinds: new[] { ParamKind.Scalar }, Multi: static (c, a) => BsonExpressionMethods.VALUES(a.V[0]));
        }
    }
}
