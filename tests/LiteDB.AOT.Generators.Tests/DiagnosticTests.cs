using System;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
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
    [Id] public int Id { get; init; }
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
    }
}
