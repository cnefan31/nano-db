using System;
using System.Globalization;
using System.Linq;
using LiteDB.AOT;

// Verifies Collation behavior under InvariantGlobalization=true vs false (design section 9 item 5).
bool invariant = CultureInfo.CurrentCulture.Name.Length == 0;
Console.WriteLine($"CurrentCulture='{CultureInfo.CurrentCulture.Name}' InvariantGlobalization={invariant} Mode={(args.Length > 0 ? args[0] : "check")}");

var names = new[] { "apple", "Banana", "Cherry", "apple2", "Éclair", "éclair" };
using var db = new NanoDatabase(":memory:");
var col = db.GetCollection("items");
int id = 1;
foreach (var n in names) col.Insert(new BsonDocument { ["_id"] = id++, ["Name"] = n });

// Binary collation is deterministic in both modes
var binaryOrder = names.OrderBy(x => x, StringComparer.Ordinal).ToArray();
var binCol = new Collation(127, CompareOptions.Ordinal);
var expr = BsonExpression.Create("UPPER($.Name)");
var upperVals = names.Select(n => expr.ExecuteScalar(new BsonDocument { ["Name"] = n }, binCol).AsString).ToArray();
if (!upperVals.SequenceEqual(names.Select(n => n.ToUpperInvariant())))
    throw new Exception("UPPER mismatch in Collation context");

// Collation.Binary compare on strings matches ordinal
foreach (var a in names)
{
    foreach (var b in names)
    {
        var cmp = binCol.Compare(new BsonValue(a), new BsonValue(b));
        if (Math.Sign(cmp) != Math.Sign(string.CompareOrdinal(a, b)))
            throw new Exception($"Binary collation mismatch for {a} vs {b}");
    }
}

// Default database collation under InvariantGlobalization: verify what happens when named cultures are stripped
string modeResult = "";
try
{
    var namedCol = new Collation("en-US/IgnoreCase");
    modeResult = "named-ok:" + namedCol.Equals(new BsonValue("apple"), new BsonValue("APPLE"));
}
catch (CultureNotFoundException)
{
    modeResult = "CultureNotFoundException";
}

if (invariant)
{
    // Under InvariantGlobalization ICU named culture tables are unavailable (except invariant ""), whereas Binary remains identical.
    if (modeResult != "CultureNotFoundException") throw new Exception("Expected CultureNotFoundException for named culture under invariant mode, got " + modeResult);
}
else
{
    if (modeResult != "named-ok:True") throw new Exception("Expected named culture case-insensitive comparison to succeed, got " + modeResult);
}
Console.WriteLine("NamedCultureResult=" + modeResult);

Console.WriteLine("COLLATION_PROBE_PASS");
return 0;
