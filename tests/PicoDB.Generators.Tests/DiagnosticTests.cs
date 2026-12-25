using System;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using System.Collections.Generic;
using Xunit;

namespace PicoDB.Generators.Tests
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

            // Ensure PicoDB assembly metadata reference is present
            var aotAsm = typeof(EntityAttribute).Assembly.Location;
            if (!refs.OfType<PortableExecutableReference>().Any(r => r.FilePath == aotAsm))
                refs.Add(MetadataReference.CreateFromFile(aotAsm));

            var tree = CSharpSyntaxTree.ParseText(source);
            var comp = CSharpCompilation.Create("GenTest", new[] { tree }, refs,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

            var gen = new EntityGenerator();
            var driver = CSharpGeneratorDriver.Create(gen);
            driver.RunGeneratorsAndUpdateCompilation(comp, out var outputComp, out var diags);
            return diags.AddRange(outputComp.GetDiagnostics().Where(d => d.Id.StartsWith("PICODB")));
        }

        [Fact]
        public void Valid_Entity_Produces_No_Diagnostics_And_Emits_Schema()
        {
            var diags = RunGenerator(@"
using PicoDB;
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
        public void PICODB001_For_Abstract_Entity()
        {
            var diags = RunGenerator(@"
using PicoDB;
[Entity] public abstract partial class AbstractItem { [Id] public int Id { get; set; } }");
            Assert.Contains(diags, d => d.Id == "PICODB001");
        }

        [Fact]
        public void PICODB001_For_Private_Constructor_Only()
        {
            var diags = RunGenerator(@"
using PicoDB;
[Entity] public partial class PrivateCtor { private PrivateCtor() {} [Id] public int Id { get; set; } }");
            Assert.Contains(diags, d => d.Id == "PICODB001");
        }

        [Theory]
        [InlineData("object")]
        [InlineData("System.Collections.Generic.Dictionary<int, string>")]
        [InlineData("System.Collections.Generic.IList<string>")]
        public void PICODB002_For_Unsupported_Types(string typeName)
        {
            var diags = RunGenerator($@"
using PicoDB;
[Entity] public partial class BadType {{ [Id] public int Id {{ get; set; }} public {typeName} Value {{ get; set; }} }}");
            Assert.Contains(diags, d => d.Id == "PICODB002");
        }

        [Fact]
        public void PICODB003_When_Missing_Id()
        {
            var diags = RunGenerator(@"
using PicoDB;
[Entity] public partial class NoId { public string Name { get; set; } }");
            Assert.Contains(diags, d => d.Id == "PICODB003");
        }

        [Fact]
        public void PICODB003_When_Unsupported_Id_Type()
        {
            var diags = RunGenerator(@"
using PicoDB;
[Entity] public partial class BadId { [Id] public bool Id { get; set; } }");
            Assert.Contains(diags, d => d.Id == "PICODB003");
        }

        [Fact]
        public void PICODB004_When_Duplicate_Bson_Field_Name()
        {
            var diags = RunGenerator(@"
using PicoDB;
[Entity] public partial class Dup { [Id] public int Id { get; set; } [Field(""Same"")] public int A { get; set; } [Field(""same"")] public int B { get; set; } }");
            Assert.Contains(diags, d => d.Id == "PICODB004");
        }

        [Fact]
        public void PICODB005_When_Not_Partial()
        {
            var diags = RunGenerator(@"
using PicoDB;
[Entity] public class NotPartial { [Id] public int Id { get; set; } }");
            Assert.Contains(diags, d => d.Id == "PICODB005");
        }

        [Fact]
        public void PICODB006_When_Index_References_Ignored_Or_Missing_Field()
        {
            var diags = RunGenerator(@"
using PicoDB;
[Entity]
[Index(""Ghost"")]
public partial class BadIndex
{
    [Id] public int Id { get; set; }
    [Ignore] public string Secret { get; set; }
}");
            Assert.Contains(diags, d => d.Id == "PICODB006");
        }

        [Fact]
        public void Interface_Type_Member_Produces_PICODB002()
        {
            var diags = RunGenerator(@"
using PicoDB;
[Entity] public partial class IfaceField { [Id] public int Id { get; set; } public System.IDisposable Prop { get; set; } }");
            Assert.Contains(diags, d => d.Id == "PICODB002");
        }

        // ---- P0-2: init-only / get-only [Id] is a compile-time error instead of a silent no-op ----

        [Fact]
        public void PICODB007_For_InitOnly_Id()
        {
            var diags = RunGenerator(@"
using PicoDB;
[Entity] public partial class InitId { [Id] public int Id { get; init; } public string Name { get; set; } = """"; }");
            Assert.Contains(diags, d => d.Id == "PICODB007");
            Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error && !d.Id.StartsWith("PICODB"));
        }

        [Fact]
        public void PICODB007_For_GetOnly_Id()
        {
            var diags = RunGenerator(@"
using PicoDB;
[Entity] public partial class GetOnlyId { [Id] public int Id => 42; }");
            Assert.Contains(diags, d => d.Id == "PICODB007");
        }

        // ---- P0-4: self-referencing / cyclic entity graphs are rejected, never stack-overflow ----

        [Fact]
        public void PICODB008_For_Self_Referencing_Entity()
        {
            var diags = RunGenerator(@"
using PicoDB;
[Entity(""nodes"")]
public partial class Node { [Id] public int Id { get; set; } public Node Next { get; set; } }");
            Assert.Contains(diags, d => d.Id == "PICODB008");
        }

        [Fact]
        public void PICODB008_For_Self_Referencing_Collection()
        {
            var diags = RunGenerator(@"
using PicoDB;
[Entity(""tree"")]
public partial class Tree { [Id] public int Id { get; set; } public System.Collections.Generic.List<Tree> Children { get; set; } = new(); }");
            Assert.Contains(diags, d => d.Id == "PICODB008");
        }

        [Fact]
        public void PICODB008_For_Mutually_Referencing_Entities()
        {
            var diags = RunGenerator(@"
using PicoDB;
[Entity(""a"")] public partial class A { [Id] public int Id { get; set; } public B Child { get; set; } }
public partial class B { public A Parent { get; set; } }");
            Assert.Contains(diags, d => d.Id == "PICODB008");
        }

        [Fact]
        public void Non_Cyclic_Diamond_Graph_Still_Emits()
        {
            var diags = RunGenerator(@"
using PicoDB;
public partial class Leaf { public string Name { get; set; } = """"; }
[Entity(""diamond"")]
public partial class Diamond { [Id] public int Id { get; set; } public Leaf First { get; set; } public Leaf Second { get; set; } }");
            Assert.Empty(diags);
        }

        // ---- R3-R1: any back-edge is a cycle, not only a cycle that passes through the root ----

        [Fact]
        public void PICODB008_For_Nested_Self_Reference_That_Does_Not_Pass_Through_Root()
        {
            // Root -> Child -> Child: the cycle never returns to the root, but the emitter would recurse forever.
            var diags = RunGenerator(@"
using PicoDB;
[Entity(""roots"")]
public partial class Root { [Id] public int Id { get; set; } public Child Child { get; set; } }
public class Child { public Child Next { get; set; } }");
            Assert.Contains(diags, d => d.Id == "PICODB008");
            Assert.DoesNotContain(diags, d => d.Id == "PICODB002");
        }

        [Fact]
        public void PICODB008_For_Nested_Mutual_Reference_That_Does_Not_Pass_Through_Root()
        {
            // Root -> A -> B -> A
            var diags = RunGenerator(@"
using PicoDB;
[Entity(""roots"")]
public partial class Root { [Id] public int Id { get; set; } public A A { get; set; } }
public class A { public B B { get; set; } }
public class B { public A A { get; set; } }");
            Assert.Contains(diags, d => d.Id == "PICODB008");
        }

        [Fact]
        public void PICODB008_For_Nested_Cycle_Through_A_Collection()
        {
            var diags = RunGenerator(@"
using PicoDB;
[Entity(""roots"")]
public partial class Root { [Id] public int Id { get; set; } public System.Collections.Generic.List<A> Items { get; set; } }
public class A { public System.Collections.Generic.Dictionary<string, B> Map { get; set; } }
public class B { public A Back { get; set; } }");
            Assert.Contains(diags, d => d.Id == "PICODB008");
        }

        [Fact]
        public void PICODB008_Message_Contains_The_Cycle_Path()
        {
            var diags = RunGenerator(@"
using PicoDB;
[Entity(""roots"")]
public partial class Root { [Id] public int Id { get; set; } public Child Child { get; set; } }
public class Child { public Child Next { get; set; } }");
            var d = diags.Single(x => x.Id == "PICODB008");
            var msg = d.GetMessage(System.Globalization.CultureInfo.InvariantCulture);
            Assert.Contains("Root", msg);
            Assert.Contains("Child.Next", msg);
            Assert.Contains("cycle", msg);
        }

        // ---- P1-1: get-only computed properties are skipped like upstream BsonMapper, not PICODB002 ----

        [Fact]
        public void Computed_GetOnly_Property_Is_Skipped_And_Not_Emitted()
        {
            var diags = RunGenerator(@"
using PicoDB;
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
using PicoDB;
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
        public void PICODB009_For_Index_Name_Collision()
        {
            var diags = RunGenerator(@"
using PicoDB;
[Entity(""collide"")]
[Index(""A_B"")]
[Index(""AB"")]
public partial class Collide { [Id] public int Id { get; set; } public int A_B { get; set; } public int AB { get; set; } }");
            Assert.Contains(diags, d => d.Id == "PICODB009");
        }

        [Fact]
        public void Explicit_Index_Names_Avoid_Collision()
        {
            var diags = RunGenerator(@"
using PicoDB;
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
using PicoDB;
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
using PicoDB;
[Entity(""notes"")]
public partial class Note { [Id] public string Id { get; set; } = """"; public string Text { get; set; } = """"; }");
            Assert.Empty(diags);
            Assert.Contains("AutoIdSupported = false", generated);
        }

        [Fact]
        public void Int_Id_Schema_Keeps_AutoIdSupported_Default()
        {
            var (generated, _) = RunAndGetGenerated(@"
using PicoDB;
[Entity(""ints"")]
public partial class IntRow { [Id] public int Id { get; set; } public int Value { get; set; } }");
            Assert.DoesNotContain("AutoIdSupported", generated);
        }

        // ---- ENG-2: no static mutable state + per-entity output ----

        [Fact]
        public void Generator_Has_No_Static_Mutable_Fields_And_Uses_PerEntity_Output()
        {
            // R3-R8: only the reflection check stays. The old source-text assertion
            // (File.ReadAllText(LocateGeneratorSource()) + DoesNotContain("entities.Collect()")) depended on the
            // repository layout and failed when the package/tests were run from a published folder.
            // "per-entity output" is proven behaviourally by Second_Run_With_Unchanged_Input_Uses_Cached_Outputs.
            var fields = typeof(EntityGenerator)
                .GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
            Assert.All(fields, f => Assert.True(f.IsInitOnly || f.IsLiteral, "static field " + f.Name + " is mutable generator state"));
        }

        // ---- R3-R8: a setter that the converter cannot use is a dedicated diagnostic, not "unsupported type" ----

        [Fact]
        public void PICODB010_For_Private_Setter_Instead_Of_PICODB002()
        {
            var diags = RunGenerator(@"
using PicoDB;
[Entity(""sealed_props"")]
public partial class SealedProp { [Id] public int Id { get; set; } public string Name { get; private set; } }");
            Assert.Contains(diags, d => d.Id == "PICODB010");
            Assert.DoesNotContain(diags, d => d.Id == "PICODB002");
        }

        [Fact]
        public void PICODB010_Message_Names_The_Property_And_Explains_The_Fix()
        {
            var diags = RunGenerator(@"
using PicoDB;
[Entity(""sealed_props"")]
public partial class SealedProp { [Id] public int Id { get; set; } public string Name { get; private set; } }");
            var d = diags.Single(x => x.Id == "PICODB010");
            var msg = d.GetMessage(System.Globalization.CultureInfo.InvariantCulture);
            Assert.Contains("SealedProp.Name", msg);
            Assert.Contains("public or internal", msg);
        }

        [Fact]
        public void Private_Setter_Can_Be_Ignored_Explicitly()
        {
            var diags = RunGenerator(@"
using PicoDB;
[Entity(""sealed_props"")]
public partial class SealedProp { [Id] public int Id { get; set; } [Ignore] public string Name { get; private set; } }");
            Assert.Empty(diags);
        }

        [Fact]
        public void Second_Run_With_Unchanged_Input_Uses_Cached_Outputs()
        {
            // tracked steps prove the pipeline is incremental (no Collect() batch re-run of every entity).
            var sourceA = "using PicoDB; [Entity(\"as\")] public partial class A { [Id] public int Id { get; set; } public int V { get; set; } }";
            var sourceB = "using PicoDB; [Entity(\"bs\")] public partial class B { [Id] public int Id { get; set; } public int V { get; set; } }";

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
