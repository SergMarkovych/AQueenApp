using AQueen.App.Engine.Runtime;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#890 (ADR-0025 D1): the neutralised-behaviour shim of one file. Every supported shape is
    // rewritten so the result compiles (checked with an in-memory compilation, nullable on) and
    // has none of the member's behaviour; every shape the shim cannot neutralise is refused with
    // a specific reason; unchanged members stay byte for byte.
    [TestClass]
    public class BehaviourShimTests
    {
        private const string Usings = "using System;\nusing System.Collections.Generic;\nusing System.Threading.Tasks;\n\nnamespace Shop;\n\n";

        private const string Cart = Usings
            + "public class Cart\n{\n"
            + "    private int _count;\n\n"
            + "    public int Count => _count;\n\n"
            + "    public void Add(int n)\n    {\n        _count += n;\n    }\n"
            + "}\n";

        private static readonly Lazy<MetadataReference[]> References = new(() =>
            [.. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")).Split(Path.PathSeparator)
                .Where(p => Path.GetFileName(p) is var name && (name.StartsWith("System.", StringComparison.Ordinal) || name is "netstandard.dll" or "mscorlib.dll"))
                .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))]);

        private readonly BehaviourShim _shim = new();

        [TestMethod]
        public void AnAddedExpressionBodiedMethod_ReturnsDefault_AndItsExpressionLineIsChanged()
        {
            // Arrange
            var end = With(Cart, "    public int Twice(int x) => x * 2;\n");

            // Act
            var shimmed = Shim(Cart, end);

            // Assert
            StringAssert.Contains(shimmed.Text, "public int Twice(int x) => default!;");
            StringAssert.Contains(shimmed.Text, "        _count += n;\n", "the unchanged Add keeps its body");
            CollectionAssert.AreEqual(new[] { LineOf(end, "x * 2") }, shimmed.ChangedLines.ToArray());
        }

        [TestMethod]
        public void AChangedVoidBlockMethod_DoesNothing()
        {
            var end = Cart.Replace("_count += n;", "_count += n * 2;", StringComparison.Ordinal);

            var shimmed = Shim(Cart, end);

            StringAssert.Contains(shimmed.Text, "public void Add(int n)\n    { }");
            CollectionAssert.AreEqual(new[] { LineOf(end, "_count += n * 2;") }, shimmed.ChangedLines.ToArray());
        }

        [TestMethod]
        public void AnAddedVoidExpressionBodiedMethod_BecomesAnEmptyBlock()
        {
            var shimmed = Shim(Cart, With(Cart, "    public void Reset() => _count = 0;\n"));

            StringAssert.Contains(shimmed.Text, "public void Reset() { }");
        }

        [TestMethod]
        public void AValueBlockMethod_ReturnsDefault_AndOnlyStatementLinesAreChanged()
        {
            // Arrange
            var end = With(Cart,
                "    public int Sum(int[] xs)\n    {\n        const int Start = 0;\n        var s = Start;\n"
                + "        foreach (var x in xs)\n        {\n            s += x;\n        }\n        return s;\n    }\n");

            // Act
            var shimmed = Shim(Cart, end);

            // Assert
            StringAssert.Contains(shimmed.Text, "public int Sum(int[] xs)\n    { return default!; }");
            CollectionAssert.AreEqual(
                new[] { LineOf(end, "const int Start"), LineOf(end, "var s = Start"), LineOf(end, "foreach"), LineOf(end, "s += x"), LineOf(end, "return s") },
                shimmed.ChangedLines.ToArray(),
                "statements and a compound statement's header; braces are not");
        }

        [TestMethod]
        [DataRow("public async Task<int> TwiceAsync(int x)\n    {\n        await Task.Yield();\n        return x * 2;\n    }", "global::System.Threading.Tasks.Task.FromResult<int>(default!)", DisplayName = "async Task<T>")]
        [DataRow("public async Task SaveAsync()\n    {\n        await Task.Delay(1);\n    }", "global::System.Threading.Tasks.Task.CompletedTask", DisplayName = "async Task")]
        [DataRow("public async ValueTask<int> PeekAsync() => await Task.FromResult(_count);", "=> default;", DisplayName = "async ValueTask<T>, expression-bodied")]
        [DataRow("public async System.Threading.Tasks.ValueTask FlushAsync() { await Task.Yield(); }", "return default;", DisplayName = "async ValueTask, qualified")]
        [DataRow("public async void Fire() { await Task.Yield(); _count++; }", "public void Fire() { }", DisplayName = "async void")]
        public void AnAsyncMethod_ReturnsACompletedTaskOfDefault_WithoutAsync(string member, string expected)
        {
            var shimmed = Shim(Cart, With(Cart, "    " + member + "\n"));

            StringAssert.Contains(shimmed.Text, expected);
            Assert.IsFalse(shimmed.Text.Contains("async", StringComparison.Ordinal), shimmed.Text);
        }

        [TestMethod]
        public void AnAsyncIterator_IsRefused()
        {
            var shimmed = Shim(Cart, With(Cart, "    public async IAsyncEnumerable<int> Stream() { await Task.Yield(); yield return 1; }\n"));

            Refused(shimmed, "'Cart.Stream()' is an async iterator");
        }

        [TestMethod]
        public void AnAsyncMethodReturningAnotherType_IsRefused()
        {
            var shimmed = Shim(Cart, With(Cart, "    public async Task<int>[] Odd() { await Task.Yield(); return []; }\n"), compiles: false);

            Assert.IsNull(shimmed.Text);
        }

        [TestMethod]
        public void AnIterator_YieldsNothing()
        {
            var shimmed = Shim(Cart, With(Cart, "    public IEnumerable<int> Items()\n    {\n        yield return _count;\n    }\n"));

            StringAssert.Contains(shimmed.Text, "{ yield break; }");
        }

        [TestMethod]
        public void OutParameters_AreAssignedDefault()
        {
            var shimmed = Shim(Cart, With(Cart, "    public bool TryTake(out int taken, int n) { taken = n; return true; }\n    public void Split(out int a, out int b) => (a, b) = (1, 2);\n"));

            StringAssert.Contains(shimmed.Text, "{ taken = default!; return default!; }");
            StringAssert.Contains(shimmed.Text, "public void Split(out int a, out int b) { a = default!; b = default!; }");
        }

        [TestMethod]
        public void ARefReturn_IsRefused()
        {
            var shimmed = Shim(Cart, With(Cart, "    public ref int Slot() => ref _count;\n"));

            Refused(shimmed, "returns by reference");
        }

        [TestMethod]
        public void Properties_Indexers_AndEvents_AreNeutralised()
        {
            // Arrange
            var end = With(Cart,
                "    public string Name => \"cart\";\n"
                + "    public int Size { get { return _count; } set { _count = value; } }\n"
                + "    public int Half { get => _count / 2; init => _count = value * 2; }\n"
                + "    public int this[int i] => i * _count;\n"
                + "    private EventHandler? _changed;\n"
                + "    public event EventHandler Changed { add { _changed += value; } remove => _changed -= value; }\n");

            // Act
            var shimmed = Shim(Cart, end);

            // Assert
            StringAssert.Contains(shimmed.Text, "public string Name => default!;");
            StringAssert.Contains(shimmed.Text, "public int Size { get { return default!; } set { } }");
            StringAssert.Contains(shimmed.Text, "public int Half { get => default!; init { } }");
            StringAssert.Contains(shimmed.Text, "public int this[int i] => default!;");
            StringAssert.Contains(shimmed.Text, "public event EventHandler Changed { add { } remove { } }");
            StringAssert.Contains(shimmed.Text, "private EventHandler? _changed;", "a field without an initializer is a declaration");
        }

        [TestMethod]
        public void AnAddedAutoProperty_StaysAsWritten_AndHoldsNoChangedLine()
        {
            var end = With(Cart, "    public int Max { get; set; }\n");

            var shimmed = Shim(Cart, end);

            Assert.AreEqual(end, shimmed.Text);
            Assert.AreEqual(0, shimmed.ChangedLines.Count);
        }

        [TestMethod]
        [DataRow("    public int Max { get; set; } = 10;\n", "'Cart.Max' has an initializer the run added or changed", DisplayName = "auto-property initializer")]
        [DataRow("    private int _limit = 10;\n", "'Cart._limit' has an initializer the run added or changed", DisplayName = "field initializer")]
        [DataRow("    private static readonly int Seed = Environment.ProcessorCount;\n", "'Cart.Seed' has an initializer", DisplayName = "static readonly initializer")]
        [DataRow("    static Cart() { }\n", "'the constructor of Cart' is a static constructor", DisplayName = "static constructor")]
        [DataRow("    [Obsolete(\"x\")] public int Twice(int x) => x * 2;\n", "the attributes of 'Cart.Twice()' changed", DisplayName = "attributes on an added member")]
        public void ChangesTheShimCannotNeutralise_AreRefused(string member, string reason)
        {
            var shimmed = Shim(Cart, With(Cart, member));

            Refused(shimmed, reason);
        }

        [TestMethod]
        public void AnAddedConstant_IsKept_AndHoldsNoChangedLine()
        {
            var end = With(Cart, "    public const int Max = 100;\n");

            var shimmed = Shim(Cart, end);

            Assert.AreEqual(end, shimmed.Text);
            Assert.AreEqual(0, shimmed.ChangedLines.Count, "a constant is a declaration, not an executable line");
        }

        [TestMethod]
        public void AChangedConstant_IsRefused()
        {
            var start = With(Cart, "    public const int Max = 100;\n");

            Refused(Shim(start, start.Replace("Max = 100", "Max = 200", StringComparison.Ordinal)), "the value of constant 'Cart.Max' changed");
        }

        [TestMethod]
        public void AnUnchangedInitializer_OnAChangedField_IsKept()
        {
            var start = With(Cart, "    private int _limit = 10;\n");

            var shimmed = Shim(start, start.Replace("private int _limit = 10;", "internal int _limit = 10;", StringComparison.Ordinal));

            Assert.IsNull(shimmed.Unsupported, shimmed.Unsupported);
        }

        [TestMethod]
        public void Constructors_AreEmptied_AndAParameterOnlyInitializerIsKept()
        {
            // Arrange
            var start = Usings + "public class Base\n{\n    public Base(int x) { }\n}\n\npublic class Basket : Base\n{\n    public int Seed;\n\n    public Basket(int x) : base(x) { }\n}\n";
            var end = start.Replace("public Basket(int x) : base(x) { }", "public Basket(int x) : base(x) { Seed = x; }\n\n    public Basket(int x, int y) : this(x) { Seed = y; }", StringComparison.Ordinal);

            // Act
            var shimmed = Shim(start, end);

            // Assert
            StringAssert.Contains(shimmed.Text, "public Basket(int x) : base(x) { }");
            StringAssert.Contains(shimmed.Text, "public Basket(int x, int y) : this(x) { }");
        }

        [TestMethod]
        public void AConstructorInitializerTheRunMadeCompute_IsRefused()
        {
            var start = Usings + "public class Base\n{\n    public Base(int x) { }\n}\n\npublic class Basket : Base\n{\n    public Basket(int x) : base(x) { }\n}\n";

            Refused(Shim(start, start.Replace(": base(x) { }", ": base(x + 1) { }", StringComparison.Ordinal)), "passes computed arguments to base(...)");
        }

        [TestMethod]
        public void AnUnchangedComputingInitializer_IsKept_WhenOnlyTheBodyChanged()
        {
            var start = Usings + "public class Base\n{\n    public Base(int x) { }\n}\n\npublic class Basket : Base\n{\n    public int Seed;\n\n    public Basket(int x) : base(x + 1) { }\n}\n";

            var shimmed = Shim(start, start.Replace("base(x + 1) { }", "base(x + 1) { Seed = x; }", StringComparison.Ordinal));

            StringAssert.Contains(shimmed.Text, "public Basket(int x) : base(x + 1) { }");
        }

        [TestMethod]
        public void AFinalizer_OperatorsAndConversions_AreNeutralised()
        {
            var shimmed = Shim(Cart, With(Cart,
                "    ~Cart() { _count = 0; }\n"
                + "    public static Cart operator +(Cart a, Cart b) => a;\n"
                + "    public static bool operator true(Cart c) => c._count > 0;\n    public static bool operator false(Cart c) => c._count == 0;\n"
                + "    public static implicit operator int(Cart c) { return c._count; }\n"));

            StringAssert.Contains(shimmed.Text, "~Cart() { }");
            StringAssert.Contains(shimmed.Text, "operator +(Cart a, Cart b) => default!;");
            StringAssert.Contains(shimmed.Text, "public static implicit operator int(Cart c) { return default!; }");
        }

        [TestMethod]
        public void EnumMembers_AddedAreKept_ChangedValuesAreRefused()
        {
            var start = Usings + "public enum Size\n{\n    Small = 1,\n    Large = 2,\n}\n";

            Assert.IsNull(Shim(start, start.Replace("    Large = 2,\n", "    Large = 2,\n    Huge = 3,\n", StringComparison.Ordinal)).Unsupported);
            Refused(Shim(start, start.Replace("Large = 2", "Large = 4", StringComparison.Ordinal)), "the value of enum member 'Size.Large' changed");
        }

        [TestMethod]
        public void ARecordShapeChange_IsRefused()
        {
            var start = Usings + "public sealed record Range(int Low, int High);\n";

            Refused(Shim(start, start.Replace("(int Low, int High)", "(int Low, int High, int Step)", StringComparison.Ordinal)), "the declaration of 'type Range' changed");
        }

        [TestMethod]
        public void AMemberAddedToAPositionalRecord_IsNotAShapeChange()
        {
            var start = Usings + "public sealed record Range(int Low, int High);\n";
            var end = Usings + "public sealed record Range(int Low, int High)\n{\n    public int Width => High - Low;\n}\n";

            var shimmed = Shim(start, end);

            StringAssert.Contains(shimmed.Text, "public int Width => default!;");
        }

        [TestMethod]
        [DataRow("public class Cart\n", "public class Cart : IDisposable\n", "    public void Dispose() { }\n", DisplayName = "a new base type")]
        [DataRow("public class Cart\n", "public sealed class Cart\n", "", DisplayName = "a new modifier")]
        [DataRow("public class Cart\n", "[Serializable]\npublic class Cart\n", "", DisplayName = "a new type attribute")]
        public void AChangedTypeDeclaration_IsRefused(string from, string to, string member)
        {
            var end = With(Cart, member).Replace(from, to, StringComparison.Ordinal);

            Refused(Shim(Cart, end), "the declaration of 'type Cart' changed");
        }

        [TestMethod]
        public void ChangedGenericConstraints_AreRefused()
        {
            var start = With(Cart, "    public T Pick<T>(T a) where T : class => a;\n");

            Refused(Shim(start, start.Replace("where T : class", "where T : class, new()", StringComparison.Ordinal)), "the generic constraints of 'Cart.Pick()' changed");
        }

        [TestMethod]
        public void AttributesOnAChangedMember_AreRefused()
        {
            var end = Cart.Replace("    public void Add(int n)", "    [Obsolete]\n    public void Add(int n)", StringComparison.Ordinal);

            Refused(Shim(Cart, end), "the attributes of 'Cart.Add()' changed");
        }

        [TestMethod]
        public void APartialMember_IsRefused()
        {
            var start = Usings + "public partial class Cart\n{\n    public partial int Count();\n}\n\npublic partial class Cart\n{\n    public partial int Count() => 0;\n}\n";

            Refused(Shim(start, start.Replace("=> 0;", "=> 1;", StringComparison.Ordinal)), "is declared more than once under one name");
            Refused(Shim(null, start), "is declared more than once");
        }

        [TestMethod]
        public void ChangedTopLevelStatements_AreRefused()
        {
            var start = "using System;\n\nConsole.WriteLine(1);\n";

            Refused(Shim(start, start.Replace("(1)", "(2)", StringComparison.Ordinal), outputKind: OutputKind.ConsoleApplication), "the top-level statements changed");
        }

        [TestMethod]
        public void AnIfRegion_IsRefused()
        {
            var end = With(Cart, "#if DEBUG\n    public int Twice(int x) => x * 2;\n#endif\n");

            Refused(Shim(Cart, end), "has #if regions");
        }

        [TestMethod]
        public void AChangedAssemblyAttribute_IsRefused()
        {
            var end = Cart.Replace("namespace Shop;", "[assembly: CLSCompliant(false)]\n\nnamespace Shop;", StringComparison.Ordinal);

            Refused(Shim(Cart, end), "the assembly attributes in 'src/Cart.cs' changed");
        }

        [TestMethod]
        public void ANestedTypesMember_IsNeutralised_AndOverloadsAreToldApart()
        {
            // Arrange
            var start = Usings + "public class Outer\n{\n    public class Inner\n    {\n        public int F(int x) => x;\n        public int F(string s) => s.Length;\n    }\n}\n";
            var end = start.Replace("public int F(int x) => x;", "public int F(int x) => x + 1;", StringComparison.Ordinal);

            // Act
            var shimmed = Shim(start, end);

            // Assert
            StringAssert.Contains(shimmed.Text, "public int F(int x) => default!;");
            StringAssert.Contains(shimmed.Text, "public int F(string s) => s.Length;", "the unchanged overload keeps its body");
        }

        [TestMethod]
        public void ACreatedFile_HasEveryBodyNeutralised()
        {
            // Arrange
            var created = Usings + "public static class Pricing\n{\n    public const decimal Rate = 0.2m;\n\n    public static decimal Gross(decimal net) => net * (1 + Rate);\n\n    public static string Label { get { return \"gross\"; } }\n}\n";

            // Act
            var shimmed = Shim(null, created);

            // Assert
            StringAssert.Contains(shimmed.Text, "public static decimal Gross(decimal net) => default!;");
            StringAssert.Contains(shimmed.Text, "public static string Label { get { return default!; } }");
            StringAssert.Contains(shimmed.Text, "public const decimal Rate = 0.2m;");
            CollectionAssert.AreEqual(new[] { LineOf(created, "net * (1 + Rate)"), LineOf(created, "return \"gross\"") }, shimmed.ChangedLines.ToArray());
        }

        [TestMethod]
        public void ACommentOrWhitespaceOnlyChange_ChangesNothing()
        {
            var end = Cart.Replace("        _count += n;", "        // add\n        _count  +=  n;", StringComparison.Ordinal);

            var shimmed = Shim(Cart, end);

            Assert.AreEqual(end, shimmed.Text);
            Assert.AreEqual(0, shimmed.ChangedLines.Count);
        }

        [TestMethod]
        public void ChangedLines_AreFilled_EvenWhenTheShimIsRefused()
        {
            var end = With(Cart, "    static Cart() { Console.WriteLine(1); }\n    public int Twice(int x) => x * 2;\n");

            var shimmed = Shim(Cart, end);

            Assert.IsNull(shimmed.Text);
            CollectionAssert.AreEquivalent(new[] { LineOf(end, "Console.WriteLine(1)"), LineOf(end, "x * 2") }, shimmed.ChangedLines.ToArray());
        }

        // The shim of start -> end for src/Cart.cs; both the end and a supported shim must compile.
        private ShimmedFile Shim(string start, string end, bool compiles = true, OutputKind outputKind = OutputKind.DynamicallyLinkedLibrary)
        {
            if (compiles)
            {
                AssertCompiles(end, outputKind, "the end state");
            }

            var shimmed = _shim.Neutralise("src/Cart.cs", start, end);
            if (shimmed.Text is not null)
            {
                AssertCompiles(shimmed.Text, outputKind, "the shim");
            }
            return shimmed;
        }

        private static void Refused(ShimmedFile shimmed, string reason)
        {
            Assert.IsNull(shimmed.Text, shimmed.Text);
            Assert.IsNotNull(shimmed.Unsupported);
            StringAssert.Contains(shimmed.Unsupported, reason);
        }

        private static void AssertCompiles(string source, OutputKind outputKind, string what)
        {
            var compilation = CSharpCompilation.Create(
                "Shim" + Guid.NewGuid().ToString("N"),
                [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview))],
                References.Value,
                new CSharpCompilationOptions(outputKind, nullableContextOptions: NullableContextOptions.Enable));
            var problems = compilation.GetDiagnostics()
                .Where(d => d.Severity == DiagnosticSeverity.Error || d.Id is "CS1998" || d.Id.StartsWith("CS86", StringComparison.Ordinal))
                .ToList();
            Assert.AreEqual(0, problems.Count, $"{what} does not compile cleanly: {string.Join("; ", problems)}\n{source}");
        }

        private static string With(string type, string members)
        {
            var close = type.LastIndexOf('}');
            return type[..close] + "\n" + members + type[close..];
        }

        private static int LineOf(string text, string fragment)
            => text[..text.IndexOf(fragment, StringComparison.Ordinal)].Count(c => c == '\n') + 1;
    }
}
