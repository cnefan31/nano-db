using System;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using System.Collections.Generic;
using Xunit;

namespace LiteDB.AOT.Generators.Tests
{
    public class DiagnosticTests
    {
        private static ImmutableArray<Diagnostic> RunGenerator(string source)
        {
            var refs = AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
                .Select(a => MetadataReference.CreateFromFile(a.Location))
                .Cast<MetadataReference>()
                .ToList();

            // Ensure LiteDB.AOT assembly metadata reference is present
            var aotAsm = typeof(EntityAttribute).Assembly.Location;
            if (!refs.OfType<PortableExecutableReference>().Any(r => r.FilePath == aotAsm))
                refs.Add(MetadataReference.CreateFromFile(aotAsm));

            var tree = CSharpSyntaxTree.ParseText(source);
            var comp = CSharpCompilation.Create("GenTest", new[] { tree }, refs,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

            var gen = new EntityGenerator();
            var driver = CSharpGeneratorDriver.Create(gen);
            driver.RunGeneratorsAndUpdateCompilation(comp, out var outputComp, out var diags);
            return diags.AddRange(outputComp.GetDiagnostics().Where(d => d.Id.StartsWith("NANODB")));
        }

        [Fact]
        public void Valid_Entity_Produces_No_Diagnostics_And_Emits_Schema()
        {
            var diags = RunGenerator(@"
using LiteDB.AOT;
namespace Demo;
[Entity(""items"")]
public partial class Item
{
    [Id] public int Id { get; set; }
    public string Name { get; set; } = """";
    [Ignore] public string Cache { get; set; }
}");
            Assert.Empty(diags);
        }

        [Fact]
        public void NANODB001_For_Abstract_Entity()
        {
            var diags = RunGenerator(@"
using LiteDB.AOT;
[Entity] public abstract partial class AbstractItem { [Id] public int Id { get; set; } }");
            Assert.Contains(diags, d => d.Id == "NANODB001");
        }

        [Fact]
        public void NANODB001_For_Private_Constructor_Only()
        {
            var diags = RunGenerator(@"
using LiteDB.AOT;
[Entity] public partial class PrivateCtor { private PrivateCtor() {} [Id] public int Id { get; set; } }");
            Assert.Contains(diags, d => d.Id == "NANODB001");
        }

        [Theory]
        [InlineData("object")]
        [InlineData("System.Collections.Generic.Dictionary<int, string>")]
        [InlineData("System.Collections.Generic.IList<string>")]
        public void NANODB002_For_Unsupported_Types(string typeName)
        {
            var diags = RunGenerator($@"
using LiteDB.AOT;
[Entity] public partial class BadType {{ [Id] public int Id {{ get; set; }} public {typeName} Value {{ get; set; }} }}");
            Assert.Contains(diags, d => d.Id == "NANODB002");
        }

        [Fact]
        public void NANODB003_When_Missing_Id()
        {
            var diags = RunGenerator(@"
using LiteDB.AOT;
[Entity] public partial class NoId { public string Name { get; set; } }");
            Assert.Contains(diags, d => d.Id == "NANODB003");
        }

        [Fact]
        public void NANODB003_When_Unsupported_Id_Type()
        {
            var diags = RunGenerator(@"
using LiteDB.AOT;
[Entity] public partial class BadId { [Id] public bool Id { get; set; } }");
            Assert.Contains(diags, d => d.Id == "NANODB003");
        }

        [Fact]
        public void NANODB004_When_Duplicate_Bson_Field_Name()
        {
            var diags = RunGenerator(@"
using LiteDB.AOT;
[Entity] public partial class Dup { [Id] public int Id { get; set; } [Field(""Same"")] public int A { get; set; } [Field(""same"")] public int B { get; set; } }");
            Assert.Contains(diags, d => d.Id == "NANODB004");
        }

        [Fact]
        public void NANODB005_When_Not_Partial()
        {
            var diags = RunGenerator(@"
using LiteDB.AOT;
[Entity] public class NotPartial { [Id] public int Id { get; set; } }");
            Assert.Contains(diags, d => d.Id == "NANODB005");
        }

        [Fact]
        public void NANODB006_When_Index_References_Ignored_Or_Missing_Field()
        {
            var diags = RunGenerator(@"
using LiteDB.AOT;
[Entity]
[Index(""Ghost"")]
public partial class BadIndex
{
    [Id] public int Id { get; set; }
    [Ignore] public string Secret { get; set; }
}");
            Assert.Contains(diags, d => d.Id == "NANODB006");
        }

        [Fact]
        public void Interface_Type_Member_Produces_NANODB002()
        {
            var diags = RunGenerator(@"
using LiteDB.AOT;
[Entity] public partial class IfaceField { [Id] public int Id { get; set; } public System.IDisposable Prop { get; set; } }");
            Assert.Contains(diags, d => d.Id == "NANODB002");
        }

        // ---- P0-2: init-only / get-only [Id] is a compile-time error instead of a silent no-op ----

        [Fact]
        public void NANODB007_For_InitOnly_Id()
        {
            var diags = RunGenerator(@"
using LiteDB.AOT;
[Entity] public partial class InitId { [Id] public int Id { get; init; } public string Name { get; set; } = """"; }");
            Assert.Contains(diags, d => d.Id == "NANODB007");
            Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error && !d.Id.StartsWith("NANODB"));
        }

        [Fact]
        public void NANODB007_For_GetOnly_Id()
        {
            var diags = RunGenerator(@"
using LiteDB.AOT;
[Entity] public partial class GetOnlyId { [Id] public int Id => 42; }");
            Assert.Contains(diags, d => d.Id == "NANODB007");
        }

        // ---- P0-4: self-referencing / cyclic entity graphs are rejected, never stack-overflow ----

        [Fact]
        public void NANODB008_For_Self_Referencing_Entity()
        {
            var diags = RunGenerator(@"
using LiteDB.AOT;
[Entity(""nodes"")]
public partial class Node { [Id] public int Id { get; set; } public Node Next { get; set; } }");
            Assert.Contains(diags, d => d.Id == "NANODB008");
        }

        [Fact]
        public void NANODB008_For_Self_Referencing_Collection()
        {
            var diags = RunGenerator(@"
using LiteDB.AOT;
[Entity(""tree"")]
public partial class Tree { [Id] public int Id { get; set; } public System.Collections.Generic.List<Tree> Children { get; set; } = new(); }");
            Assert.Contains(diags, d => d.Id == "NANODB008");
        }

        [Fact]
        public void NANODB008_For_Mutually_Referencing_Entities()
        {
            var diags = RunGenerator(@"
using LiteDB.AOT;
[Entity(""a"")] public partial class A { [Id] public int Id { get; set; } public B Child { get; set; } }
public partial class B { public A Parent { get; set; } }");
            Assert.Contains(diags, d => d.Id == "NANODB008");
        }

        [Fact]
        public void Non_Cyclic_Diamond_Graph_Still_Emits()
        {
            var diags = RunGenerator(@"
using LiteDB.AOT;
public partial class Leaf { public string Name { get; set; } = """"; }
[Entity(""diamond"")]
public partial class Diamond { [Id] public int Id { get; set; } public Leaf First { get; set; } public Leaf Second { get; set; } }");
            Assert.Empty(diags);
        }

        // ---- P1-1: get-only computed properties are skipped like upstream BsonMapper, not NANODB002 ----

        [Fact]
        public void Computed_GetOnly_Property_Is_Skipped_And_Not_Emitted()
        {
            var diags = RunGenerator(@"
using LiteDB.AOT;
namespace Demo;
[Entity(""items"")]
public partial class Item
{
    [Id] public int Id { get; set; }
    public string First { get; set; } = """";
    public string Last { get; set; } = """";
    public string Display => First + Last;
}");
            Assert.Empty(diags);

            var (generated, _) = RunAndGetGenerated(@"
using LiteDB.AOT;
namespace Demo;
[Entity(""items"")]
public partial class Item
{
    [Id] public int Id { get; set; }
    public string First { get; set; } = """";
    public string Last { get; set; } = """";
    public string Display => First + Last;
}");
            Assert.Contains("public const string First = \"First\";", generated);
            Assert.DoesNotContain("Display", generated);
        }

        // ---- ENG-5: index name collision is a diagnostic, not a silent overwrite ----

        [Fact]
        public void NANODB009_For_Index_Name_Collision()
        {
            var diags = RunGenerator(@"
using LiteDB.AOT;
[Entity(""collide"")]
[Index(""A_B"")]
[Index(""AB"")]
public partial class Collide { [Id] public int Id { get; set; } public int A_B { get; set; } public int AB { get; set; } }");
            Assert.Contains(diags, d => d.Id == "NANODB009");
        }

        [Fact]
        public void Explicit_Index_Names_Avoid_Collision()
        {
            var diags = RunGenerator(@"
using LiteDB.AOT;
[Entity(""collide"")]
[Index(""A_B"", Name = ""ix_a_b"")]
[Index(""AB"", Name = ""ix_ab"")]
public partial class Collide { [Id] public int Id { get; set; } public int A_B { get; set; } public int AB { get; set; } }");
            Assert.Empty(diags);
        }

        // ---- ENG-4: escaping of collection / field / index names ----

        [Fact]
        public void Special_Characters_In_Names_Produce_Compilable_Code()
        {
            var (generated, diags) = RunAndGetGenerated(@"
using LiteDB.AOT;
[Entity(""a\""b"")]
[Index(""x\\y"", Name = ""ix\\\\y"")]
public partial class Weird
{
    [Id] public int Id { get; set; }
    [Field(""x\\y"")] public string Backslash { get; set; } = """";
    [Field(""line\nbreak"")] public string Newline { get; set; } = """";
    [Field(""中文 名"")] public string Han { get; set; } = """";
    [Field(""quote'and dot."")] public string Punct { get; set; } = """";
}");
            Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("Collection = \"a\\\"b\"", generated);
            Assert.Contains("Backslash = \"x\\\\y\"", generated);
            Assert.Contains("Newline = \"line\\nbreak\"", generated);
        }

        // ---- P0-3: string ids have no auto-increment ----

        [Fact]
        public void String_Id_Schema_Disables_AutoId()
        {
            var (generated, diags) = RunAndGetGenerated(@"
using LiteDB.AOT;
[Entity(""notes"")]
public partial class Note { [Id] public string Id { get; set; } = """"; public string Text { get; set; } = """"; }");
            Assert.Empty(diags);
            Assert.Contains("AutoIdSupported = false", generated);
        }

        [Fact]
        public void Int_Id_Schema_Keeps_AutoIdSupported_Default()
        {
            var (generated, _) = RunAndGetGenerated(@"
using LiteDB.AOT;
[Entity(""ints"")]
public partial class IntRow { [Id] public int Id { get; set; } public int Value { get; set; } }");
            Assert.DoesNotContain("AutoIdSupported", generated);
        }

        // ---- ENG-2: no static mutable state + per-entity output ----

        [Fact]
        public void Generator_Has_No_Static_Mutable_Fields_And_Uses_PerEntity_Output()
        {
            var fields = typeof(EntityGenerator)
                .GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
            Assert.All(fields, f => Assert.True(f.IsInitOnly || f.IsLiteral, "static field " + f.Name + " is mutable generator state"));

            var src = System.IO.File.ReadAllText(LocateGeneratorSource());
            Assert.DoesNotContain("entities.Collect()", src);
            Assert.Contains("RegisterSourceOutput(entities", src);
        }

        [Fact]
        public void Second_Run_With_Unchanged_Input_Uses_Cached_Outputs()
        {
            // tracked steps prove the pipeline is incremental (no Collect() batch re-run of every entity).
            var sourceA = "using LiteDB.AOT; [Entity(\"as\")] public partial class A { [Id] public int Id { get; set; } public int V { get; set; } }";
            var sourceB = "using LiteDB.AOT; [Entity(\"bs\")] public partial class B { [Id] public int Id { get; set; } public int V { get; set; } }";

            var refs = AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
                .Select(a => (MetadataReference)MetadataReference.CreateFromFile(a.Location)).ToList();
            var aotAsm = typeof(EntityAttribute).Assembly.Location;
            if (!refs.OfType<PortableExecutableReference>().Any(r => r.FilePath == aotAsm))
                refs.Add(MetadataReference.CreateFromFile(aotAsm));

            var comp = CSharpCompilation.Create("IncTest", new[] { CSharpSyntaxTree.ParseText(sourceA), CSharpSyntaxTree.ParseText(sourceB) }, refs,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            GeneratorDriver driver = CSharpGeneratorDriver.Create(
                new[] { new EntityGenerator().AsSourceGenerator() },
                driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true));
            driver = driver.RunGenerators(comp);
            var run1 = driver.GetRunResult().Results.Single();
            Assert.Equal(2, run1.GeneratedSources.Length);
            var reasons1 = run1.TrackedOutputSteps.SelectMany(kv => kv.Value).SelectMany(s => s.Outputs).Select(o => o.Reason).ToList();
            Assert.Contains(reasons1, r => r == IncrementalStepRunReason.New);

            driver = driver.RunGenerators(comp);
            var run2 = driver.GetRunResult().Results.Single();
            var reasons2 = run2.TrackedOutputSteps.SelectMany(kv => kv.Value).SelectMany(s => s.Outputs).Select(o => o.Reason).ToList();
            Assert.NotEmpty(reasons2);
            Assert.All(reasons2, r => Assert.True(r == IncrementalStepRunReason.Cached || r == IncrementalStepRunReason.Unchanged));
        }

        private static string LocateGeneratorSource()
        {
            var dir = new System.IO.DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !System.IO.Directory.Exists(System.IO.Path.Combine(dir.FullName, "src")))
                dir = dir.Parent;
            return System.IO.Path.Combine(dir!.FullName, "src", "LiteDB.AOT.Generators", "EntityGenerator.cs");
        }

        private static (string Generated, ImmutableArray<Diagnostic> Diagnostics) RunAndGetGenerated(string source)
        {
            var refs = AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
                .Select(a => MetadataReference.CreateFromFile(a.Location))
                .Cast<MetadataReference>()
                .ToList();
            var aotAsm = typeof(EntityAttribute).Assembly.Location;
            if (!refs.OfType<PortableExecutableReference>().Any(r => r.FilePath == aotAsm))
                refs.Add(MetadataReference.CreateFromFile(aotAsm));

            var tree = CSharpSyntaxTree.ParseText(source);
            var comp = CSharpCompilation.Create("GenTest", new[] { tree }, refs,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

            GeneratorDriver driver = CSharpGeneratorDriver.Create(new EntityGenerator());
            driver = driver.RunGeneratorsAndUpdateCompilation(comp, out var outputComp, out var diags);
            var run = driver.GetRunResult().Results.Single();
            var text = string.Join("\n", run.GeneratedSources.Select(s => s.SourceText.ToString()));
            return (text, diags.AddRange(outputComp.GetDiagnostics()));
        }
    }
}
