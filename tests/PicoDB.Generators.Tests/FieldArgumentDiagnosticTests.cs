using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace PicoDB.Generators.Tests
{
    /// <summary>
    /// issue #1 (PICODB011): a string literal passed as a tier-2 Query.* field argument that is a C# property
    /// name of an entity (and not a BSON name of any entity) gets a warning suggesting the generated constant.
    /// </summary>
    public class FieldArgumentDiagnosticTests
    {
        private static ImmutableArray<Diagnostic> Run(string source)
        {
            var refs = AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
                .Select(a => (MetadataReference)MetadataReference.CreateFromFile(a.Location))
                .ToList();
            var aotAsm = typeof(EntityAttribute).Assembly.Location;
            if (!refs.OfType<PortableExecutableReference>().Any(r => r.FilePath == aotAsm))
                refs.Add(MetadataReference.CreateFromFile(aotAsm));

            var comp = CSharpCompilation.Create("FieldArgTest", new[] { CSharpSyntaxTree.ParseText(source) }, refs,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            var driver = CSharpGeneratorDriver.Create(new EntityGenerator());
            driver.RunGeneratorsAndUpdateCompilation(comp, out var outputComp, out var genDiags);
            // generator-reported diagnostics plus compiler diagnostics (which is how an IDE reports both)
            return genDiags.AddRange(outputComp.GetDiagnostics().Where(d => d.Id.StartsWith("PICODB")));
        }

        private const string Entity = @"
using System.Collections.Generic;
using PicoDB;
namespace Demo;

[Entity(""items"")]
public partial class Item
{
    [Id] public string Id { get; set; } = """";
    [Field(""owner_type"")] public string OwnerType { get; set; } = """";
    public string Title { get; set; } = """";
    public Child Child { get; set; }
    [Field(""full name"")] public string FullName { get; set; } = """";
}

public class Child
{
    [Field(""label_text"")] public string Label { get; set; } = """";
    public int Rank { get; set; }
}
";

        [Fact]
        public void PICODB011_For_Literal_Property_Name_With_Renamed_Bson_Field()
        {
            var diags = Run(Entity + @"
namespace Demo {
    public static class Uses
    {
        public static PicoQuery Q() => Query.Eq(""OwnerType"", ""bug"");
    }
}");
            var d = Assert.Single(diags, x => x.Id == "PICODB011");
            Assert.Equal(DiagnosticSeverity.Warning, d.Severity);
            var msg = d.GetMessage(System.Globalization.CultureInfo.InvariantCulture);
            Assert.Contains("'OwnerType'", msg);
            Assert.Contains("'Item'", msg);
            Assert.Contains("ItemFields.OwnerType", msg);
        }

        [Fact]
        public void PICODB011_Covers_Every_Tier2_Operator()
        {
            var diags = Run(Entity + @"
namespace Demo {
    public static class Uses
    {
        public static PicoQuery Q() =>
            Query.Eq(""OwnerType"", ""a"")
                .And(Query.NotEq(""OwnerType"", ""b""))
                .And(Query.Gt(""OwnerType"", ""c""))
                .And(Query.Gte(""OwnerType"", ""d""))
                .And(Query.Lt(""OwnerType"", ""e""))
                .And(Query.Lte(""OwnerType"", ""f""))
                .And(Query.Like(""OwnerType"", ""a%""))
                .And(Query.BetweenValues(""OwnerType"", ""a"", ""z""))
                .And(Query.InValues(""OwnerType"", ""a"", ""b""))
                .And(Query.IsNull(""OwnerType""))
                .And(Query.StartsWithLike(""OwnerType"", ""a""))
                .And(Query.ContainsLike(""OwnerType"", ""a""));
    }
}");
            Assert.Equal(12, diags.Count(x => x.Id == "PICODB011"));
        }

        [Fact]
        public void PICODB011_For_Nested_Composite_And_Bracket_Paths()
        {
            var diags = Run(Entity + @"
namespace Demo {
    public static class Uses
    {
        public static PicoQuery Q1() => Query.Eq(""Child.Label"", ""L"");
        public static PicoQuery Q2() => Query.Eq(""$.Child.Label"", ""L"");
        public static PicoQuery Q3() => Query.Eq(""FullName"", ""n"");
    }
}");
            Assert.Equal(3, diags.Count(x => x.Id == "PICODB011"));
            // nested members have no generated constant, so the suggestion is the BSON path itself
            var nested = diags.First(x => x.Id == "PICODB011" && x.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Contains("Child.Label"));
            Assert.Contains("Child.label_text", nested.GetMessage(System.Globalization.CultureInfo.InvariantCulture));
            var bracket = diags.First(x => x.Id == "PICODB011" && x.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Contains("'FullName'"));
            Assert.Contains("ItemFields.FullName", bracket.GetMessage(System.Globalization.CultureInfo.InvariantCulture));
        }

        [Fact]
        public void PICODB011_For_OrderBy_Literal_Field()
        {
            var diags = Run(Entity + @"
namespace Demo {
    public static class Uses
    {
        public static PicoQuery Q(PicoQuery q) => q.OrderBy(""OwnerType"");
    }
}");
            Assert.Contains(diags, x => x.Id == "PICODB011");
        }

        [Fact]
        public void No_Diagnostic_When_Argument_Is_The_Generated_Constant()
        {
            var diags = Run(Entity + @"
namespace Demo {
    public static class Uses
    {
        public static PicoQuery Q() => Query.Eq(ItemFields.OwnerType, ""bug"");
    }
}");
            Assert.DoesNotContain(diags, x => x.Id == "PICODB011");
        }

        [Fact]
        public void No_Diagnostic_For_Bson_Names_Paths_And_Unknown_Literals()
        {
            var diags = Run(Entity + @"
namespace Demo {
    public static class Uses
    {
        public static PicoQuery Q1() => Query.Eq(""owner_type"", ""bug"");          // real BSON name
        public static PicoQuery Q2() => Query.Eq(""$.owner_type"", ""bug"");       // real BSON name, rooted
        public static PicoQuery Q3() => Query.Eq(""Title"", ""t"");                // property name == BSON name
        public static PicoQuery Q4() => Query.Eq(""Child.label_text"", ""L"");     // nested BSON name
        public static PicoQuery Q5() => Query.Eq(""Child.Rank"", 1);               // nested property name == BSON name
        public static PicoQuery Q6() => Query.Eq("""", ""x"");                    // empty literal: normalised to an error elsewhere
        public static PicoQuery Q7() => Query.Eq(Q8, ""x"");
        public static string Q8 = ""OwnerType"";
    }
}");
            Assert.DoesNotContain(diags, x => x.Id == "PICODB011");
        }

        [Fact]
        public void No_Diagnostic_For_Tier1_String_Expressions()
        {
            var diags = Run(Entity + @"
namespace Demo {
    public static class Uses
    {
        public static PicoQuery Q1() => PicoQuery.From(""$.OwnerType = 'bug'"");
        public static PicoQuery Q2() => ""$.OwnerType = 'bug'"";
        public static PicoQuery Q3() => Query.Eq(""$.OwnerType = 'bug'"", 1); // raw expression, not a plain path
    }
}");
            Assert.DoesNotContain(diags, x => x.Id == "PICODB011");
        }

        [Fact]
        public void No_Diagnostic_When_Literal_Is_A_Bson_Name_Of_Another_Entity()
        {
            // Entity "other" has a field literally named OwnerType (no [Field] rename): a literal "OwnerType"
            // is a valid BSON name somewhere, and the analyzer cannot know which collection a call targets.
            var diags = Run(Entity + @"
namespace Demo {
    [Entity(""others"")]
    public partial class Other
    {
        [Id] public int Id { get; set; }
        public string OwnerType { get; set; } = """";
    }
    public static class Uses
    {
        public static PicoQuery Q() => Query.Eq(""OwnerType"", ""bug"");
    }
}");
            Assert.DoesNotContain(diags, x => x.Id == "PICODB011");
        }

        [Fact]
        public void Diagnostic_Only_Pipeline_Does_Not_Change_Generated_Sources()
        {
            var source = Entity + @"
namespace Demo {
    public static class Uses
    {
        public static PicoQuery Q() => Query.Eq(""OwnerType"", ""bug"");
    }
}";
            var refs = AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
                .Select(a => (MetadataReference)MetadataReference.CreateFromFile(a.Location)).ToList();
            var aotAsm = typeof(EntityAttribute).Assembly.Location;
            if (!refs.OfType<PortableExecutableReference>().Any(r => r.FilePath == aotAsm))
                refs.Add(MetadataReference.CreateFromFile(aotAsm));
            var comp = CSharpCompilation.Create("FieldArgTest", new[] { CSharpSyntaxTree.ParseText(source) }, refs,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            GeneratorDriver driver = CSharpGeneratorDriver.Create(new EntityGenerator());
            driver = driver.RunGenerators(comp);
            var run = driver.GetRunResult().Results.Single();
            // still exactly one source per entity (Item + Child is nested, not an [Entity] -> only Item):
            var only = Assert.Single(run.GeneratedSources);
            Assert.Contains("FieldMap", only.SourceText.ToString());
        }
    }
}
