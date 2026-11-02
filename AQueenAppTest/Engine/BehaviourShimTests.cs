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

        // Round-1 critic: a changed member keeps its run-start behaviour in the shim, so a test of
        // what it already did is not red there.
        [TestMethod]
        public void AChangedMember_GetsItsRunStartBodyBack_AndOnlyItsDifferingLinesAreChanged()
        {
            // Arrange
            var start = Cart.Replace("        _count += n;\n", "        var before = _count;\n        _count += n;\n        Console.WriteLine(before);\n", StringComparison.Ordinal);
            var end = start.Replace("_count += n;", "_count += n * 2;", StringComparison.Ordinal);

            // Act
            var shimmed = Shim(start, end);

            // Assert
            StringAssert.Contains(shimmed.Text, "        _count += n;\n");
            Assert.IsFalse(shimmed.Text.Contains("n * 2", StringComparison.Ordinal), shimmed.Text);
            CollectionAssert.AreEqual(new[] { LineOf(end, "_count += n * 2;") }, shimmed.ChangedLines.ToArray(), "only the changed statement, not the unchanged ones around it");
            Assert.AreEqual("'Cart.Add()'", shimmed.Restored.Single().Name);
        }

        // ADR-0025 FB2's shape: a parameter added to an existing method. The member is matched by
        // name; its old body still compiles in the new signature.
        [TestMethod]
        public void AChangedSignature_IsMatchedByName_AndKeepsTheOldBody()
        {
            var start = With(Cart, "    public decimal Total(decimal subtotal) => subtotal;\n");
            var end = start.Replace("public decimal Total(decimal subtotal) => subtotal;",
                "public decimal Total(decimal subtotal, string code = \"\") => code == \"SAVE10\" ? subtotal * 0.9m : subtotal;", StringComparison.Ordinal);

            var shimmed = Shim(start, end);

            StringAssert.Contains(shimmed.Text, "public decimal Total(decimal subtotal, string code = \"\") => subtotal;");
            CollectionAssert.AreEqual(new[] { LineOf(end, "code == \"SAVE10\"") }, shimmed.ChangedLines.ToArray());
        }

        // A renamed parameter: the old body does not compile in the new signature, so the shim
        // does not build (the proof names the restored member); never a silent neutral body.
        [TestMethod]
        public void ARenamedParameter_RestoresTheOldBody_WhichDoesNotCompile()
        {
            // Arrange
            var start = With(Cart, "    public int Scale(int x) => x * 2;\n");
            var end = start.Replace("public int Scale(int x) => x * 2;", "public int Scale(int factor) => factor * 3;", StringComparison.Ordinal);

            // Act
            var shimmed = Shim(start, end, shimCompiles: false);

            // Assert
            StringAssert.Contains(shimmed.Text, "public int Scale(int factor) => x * 2;");
            var restored = shimmed.Restored.Single();
            Assert.AreEqual("'Cart.Scale()'", restored.Name);
            var error = CompileErrors(shimmed.Text).Single();
            var line = error.Location.GetLineSpan().StartLinePosition.Line + 1;
            Assert.IsTrue(restored.StartLine <= line && line <= restored.EndLine, $"{error} at {line}, restored {restored.StartLine}-{restored.EndLine}");
        }

        [TestMethod]
        public void TheAsyncModifier_FollowsTheRestoredBody()
        {
            var start = With(Cart, "    public async Task<int> GetAsync() { await Task.Yield(); return _count; }\n    public Task<int> PeekAsync() => Task.FromResult(_count);\n");
            var end = start
                .Replace("public async Task<int> GetAsync() { await Task.Yield(); return _count; }", "public Task<int> GetAsync() => Task.FromResult(_count + 1);", StringComparison.Ordinal)
                .Replace("public Task<int> PeekAsync() => Task.FromResult(_count);", "public async Task<int> PeekAsync() { await Task.Yield(); return _count + 1; }", StringComparison.Ordinal);

            var shimmed = Shim(start, end);

            StringAssert.Contains(shimmed.Text, "public async Task<int> GetAsync() { await Task.Yield(); return _count; }");
            StringAssert.Contains(shimmed.Text, "public Task<int> PeekAsync() => Task.FromResult(_count);");
        }

        [TestMethod]
        public void AChangedPropertyShape_GetsItsOldAccessorsBack()
        {
            var start = With(Cart, "    public int Size => _count;\n");

            var shimmed = Shim(start, start.Replace("public int Size => _count;", "public int Size { get => _count * 2; }", StringComparison.Ordinal));

            StringAssert.Contains(shimmed.Text, "public int Size => _count;");
        }

        // A member moved to another file (here with its body changed) is matched to its old body,
        // whether its old file stays or is deleted.
        [TestMethod]
        [DataRow(true, DisplayName = "the old file stays")]
        [DataRow(false, DisplayName = "the old file is deleted")]
        public void AMovedMember_IsMatchedAcrossFiles_AndKeepsItsOldBody(bool oldFileStays)
        {
            // Arrange
            var helper = "public static class Helper\n{\n    public static int Half(int x) => x / 2;\n}\n";
            var startA = Cart.TrimEnd('\n') + "\n\n" + helper;
            var endB = Usings + helper.Replace("x / 2;", "x >> 1;\n\n    public static int Quarter(int x) => x / 4;", StringComparison.Ordinal);
            var sources = new List<ShimSource>
            {
                new("src/Cart.cs", startA, oldFileStays ? Cart : null),
                new("src/Helper.cs", null, endB),
            };

            // Act
            var change = _shim.Neutralise(sources);

            // Assert
            Assert.IsNull(change.Unsupported, change.Unsupported);
            var b = change.Files.Single(f => f.Path == "src/Helper.cs");
            AssertCompiles(b.Text, OutputKind.DynamicallyLinkedLibrary, "the shim");
            StringAssert.Contains(b.Text, "public static int Half(int x) => x / 2;");
            StringAssert.Contains(b.Text, "public static int Quarter(int x) => default!;");
            CollectionAssert.AreEqual(new[] { LineOf(endB, "x >> 1"), LineOf(endB, "x / 4") }, b.ChangedLines.ToArray());
        }

        [TestMethod]
        public void ARemovedMemberThatTwoNewOnesCouldReplace_IsRefused()
        {
            var start = With(Cart, "    public int F(int x) => x;\n");

            var end = start.Replace("    public int F(int x) => x;\n", "    public long F(long x) => x;\n    public double F(double x) => x;\n", StringComparison.Ordinal);

            Refused(Shim(start, end), "replaces a member the run removed or moved, and the shim cannot tell which one");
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

        // Round-1 critic, repro 2: one assignment added to an existing constructor keeps the old
        // assignments in the shim; an added constructor is emptied, its parameter-only
        // initializer kept.
        [TestMethod]
        public void AChangedConstructor_KeepsItsOldBody_AnAddedOneIsEmptied()
        {
            // Arrange
            var start = Usings + "public class Base\n{\n    public Base(int x) { }\n}\n\npublic class Basket : Base\n{\n    public int Id;\n    public int Seed;\n\n    public Basket(int x) : base(x) { Id = x; }\n}\n";
            var end = start.Replace("public Basket(int x) : base(x) { Id = x; }", "public Basket(int x) : base(x) { Id = x; Seed = x; }\n\n    public Basket(int x, int y) : this(x) { Seed = y; }", StringComparison.Ordinal);

            // Act
            var shimmed = Shim(start, end);

            // Assert
            StringAssert.Contains(shimmed.Text, "public Basket(int x) : base(x) { Id = x; }");
            StringAssert.Contains(shimmed.Text, "public Basket(int x, int y) : this(x) { }");
        }

        [TestMethod]
        public void AChangedConstructorInitializer_GetsItsRunStartOneBack()
        {
            var start = Usings + "public class Base\n{\n    public Base(int x) { }\n}\n\npublic class Basket : Base\n{\n    public Basket(int x) : base(x) { }\n}\n";

            var shimmed = Shim(start, start.Replace(": base(x) { }", ": base(x + 1) { }", StringComparison.Ordinal));

            StringAssert.Contains(shimmed.Text, "public Basket(int x) : base(x) { }");
        }

        [TestMethod]
        public void AnAddedConstructorWhoseInitializerComputes_IsRefused()
        {
            var start = Usings + "public class Base\n{\n    public Base(int x) { }\n}\n\npublic class Basket : Base\n{\n    public Basket(int x) : base(x) { }\n}\n";

            Refused(Shim(start, start.Replace("public Basket(int x) : base(x) { }", "public Basket(int x) : base(x) { }\n    public Basket(int x, int y) : base(x + y) { }", StringComparison.Ordinal)), "passes computed arguments to base(...)");
        }

        // On a type the run added: old code cannot name it, so its operators cannot capture old calls.
        [TestMethod]
        public void AFinalizer_OperatorsAndConversionsOfANewType_AreNeutralised()
        {
            var shimmed = Shim(Cart, Cart + "\npublic class Bag\n{\n    private int _count;\n\n"
                + "    ~Bag() { _count = 0; }\n"
                + "    public static Bag operator +(Bag a, Bag b) => a;\n"
                + "    public static bool operator true(Bag c) => c._count > 0;\n    public static bool operator false(Bag c) => c._count == 0;\n"
                + "    public static implicit operator int(Bag c) { return c._count; }\n}\n");

            StringAssert.Contains(shimmed.Text, "~Bag() { }");
            StringAssert.Contains(shimmed.Text, "operator +(Bag a, Bag b) => default!;");
            StringAssert.Contains(shimmed.Text, "public static implicit operator int(Bag c) { return default!; }");
        }

        // Round-2 critic: an added member that old code already dispatched or bound to through its
        // base delegates to that base member in the shim, as the code from before the change did.
        [TestMethod]
        public void AnAddedOverride_DelegatesToTheBaseMember()
        {
            // Arrange
            var start = Usings
                + "public class Invoice\n{\n    public decimal[] Lines { get; init; } = [];\n\n    public virtual decimal Total()\n    {\n        decimal sum = 0;\n        foreach (var line in Lines) { sum += line; }\n        return sum;\n    }\n\n    public virtual int Limit { get; set; }\n\n    public virtual Task<int> LoadAsync() => Task.FromResult(1);\n}\n\n"
                + "public class DiscountedInvoice : Invoice\n{\n    public string? Code { get; private set; }\n}\n";
            var end = start.Replace("    public string? Code { get; private set; }\n",
                "    public string? Code { get; private set; }\n\n"
                + "    public override decimal Total() => Code is null ? base.Total() : base.Total() * 0.9m;\n\n"
                + "    public void ApplyCode(string code) => Code = code;\n\n"
                + "    public override string ToString() => \"invoice \" + Code;\n\n"
                + "    public override bool Equals(object? obj) => obj is DiscountedInvoice d && d.Code == Code;\n\n"
                + "    public override int GetHashCode() => Code?.GetHashCode() ?? 0;\n\n"
                + "    public override int Limit { get; set; }\n\n"
                + "    public override async Task<int> LoadAsync() { await Task.Yield(); return 2; }\n", StringComparison.Ordinal);

            // Act
            var shimmed = Shim(start, end);

            // Assert
            StringAssert.Contains(shimmed.Text, "public override decimal Total() => base.Total()!;");
            StringAssert.Contains(shimmed.Text, "public void ApplyCode(string code) { }");
            StringAssert.Contains(shimmed.Text, "public override string ToString() => base.ToString()!;");
            StringAssert.Contains(shimmed.Text, "public override bool Equals(object? obj) => base.Equals(obj)!;");
            StringAssert.Contains(shimmed.Text, "public override int GetHashCode() => base.GetHashCode()!;");
            StringAssert.Contains(shimmed.Text, "public override int Limit { get => base.Limit!; set => base.Limit = value; }");
            StringAssert.Contains(shimmed.Text, "public override Task<int> LoadAsync() => base.LoadAsync()!;");
            CollectionAssert.Contains(shimmed.ChangedLines.ToArray(), LineOf(end, "Code is null ? base.Total()"), "an added override's lines are the change's");
        }

        [TestMethod]
        public void AnAddedNewMember_DelegatesToTheMemberItHides()
        {
            var start = Usings + "public class Shelf\n{\n    public int Describe(int x) => x;\n\n    public string Name => \"shelf\";\n}\n\npublic class TallShelf : Shelf\n{\n}\n";
            var end = start.Replace("public class TallShelf : Shelf\n{\n}", "public class TallShelf : Shelf\n{\n    public new int Describe(int x) => x * 2;\n\n    public new string Name => \"tall\";\n}", StringComparison.Ordinal);

            var shimmed = Shim(start, end);

            StringAssert.Contains(shimmed.Text, "public new int Describe(int x) => base.Describe(x)!;");
            StringAssert.Contains(shimmed.Text, "public new string Name => base.Name!;");
        }

        [TestMethod]
        [DataRow("    public new static int Count() => 1;\n", "hides an inherited member, and the shim cannot delegate a static member", DisplayName = "new static method")]
        [DataRow("    public new int Id;\n", "hides an inherited member, and a type, field or field-like event cannot delegate", DisplayName = "new field")]
        public void AnAddedNewMemberThatCannotDelegate_IsRefused(string member, string reason)
        {
            var start = Usings + "public class Shelf\n{\n    public int Id = 1;\n\n    public static int Count() => 0;\n}\n\npublic class TallShelf : Shelf\n{\n}\n";

            Refused(Shim(start, start.Replace("public class TallShelf : Shelf\n{\n}", "public class TallShelf : Shelf\n{\n" + member + "}", StringComparison.Ordinal)), reason);
        }

        [TestMethod]
        public void AnAddedOverrideOfAnAbstractMember_IsRefused()
        {
            var start = Usings + "public abstract class Shape\n{\n    public abstract double Area();\n}\n\npublic abstract class Flat : Shape\n{\n}\n";

            var end = start.Replace("public abstract class Flat : Shape\n{\n}", "public abstract class Flat : Shape\n{\n    public override double Area() => 1;\n}", StringComparison.Ordinal);

            Refused(Shim(start, end), "the base member is abstract");
        }

        [TestMethod]
        public void AnAddedOverrideOfARecordsOwnToString_IsRefused()
        {
            var start = Usings + "public sealed record Point(int X, int Y);\n";

            Refused(Shim(start, Usings + "public sealed record Point(int X, int Y)\n{\n    public override string ToString() => \"p\";\n}\n"), "the base of a record's own ToString");
        }

        // Round-2 critic, item 3: an added method that old call sites could now bind to.
        [TestMethod]
        [DataRow("    public void Add(long n) => _count += (int)n;\n", DisplayName = "same arity, another parameter type")]
        [DataRow("    public void Add(int n, string note = \"\") => _count += n;\n", DisplayName = "an optional parameter makes it callable with one argument")]
        [DataRow("    public void Add(params int[] ns) { }\n", DisplayName = "params")]
        public void AnAddedOverloadOldCallsCouldBindTo_IsRefused(string member)
        {
            Refused(Shim(Cart, With(Cart, member)), "can be called with the same number of arguments as a 'Add' the code from before the change has");
        }

        [TestMethod]
        public void AnAddedOverloadWithAnotherArity_IsNeutralised()
        {
            var shimmed = Shim(Cart, With(Cart, "    public void Add(int n, int times) => _count += n * times;\n"));

            StringAssert.Contains(shimmed.Text, "public void Add(int n, int times) { }");
        }

        [TestMethod]
        public void AnAddedMethodOnANewType_MayShareAnOldName()
        {
            var shimmed = Shim(Cart, Cart + "\npublic class Bag\n{\n    public void Add(int n) { }\n}\n");

            Assert.IsNull(shimmed.Unsupported, shimmed.Unsupported);
        }

        [TestMethod]
        public void AnAddedExtensionMethodWithAnOldName_IsRefused()
        {
            Refused(Shim(Cart, Cart + "\npublic static class CartExtensions\n{\n    public static void Add(this Cart cart, long n) { }\n}\n"), "can be called with the same number of arguments as a 'Add'");
        }

        // The clashing method is in a file the run did not touch.
        [TestMethod]
        public void AnOldNameInAnUnchangedFile_IsSeen()
        {
            var formatter = Usings + "public static class Formatter\n{\n    public static string Format(int x) => x.ToString();\n}\n";

            var change = _shim.Neutralise([new ShimSource("src/Cart.cs", Cart, With(Cart, "    public string Format(int x) => \"\";\n"))], [formatter]);

            StringAssert.Contains(change.Unsupported, "a 'Format' the code from before the change has");
        }

        [TestMethod]
        public void AnAddedConversionOrOperatorOnAnOldType_IsRefused()
        {
            Refused(Shim(Cart, With(Cart, "    public static implicit operator int(Cart c) => c._count;\n")), "is on a type from before the change, so old expressions could now bind to it");
            Refused(Shim(Cart, With(Cart, "    public static Cart operator +(Cart a, Cart b) => a;\n")), "is on a type from before the change");
        }

        [TestMethod]
        public void AnAddedConstructorOldNewExpressionsCouldBindTo_IsRefused()
        {
            Refused(Shim(Cart, With(Cart, "    public Cart() { _count = 1; }\n")), "old 'new' expressions could now bind to it");

            var shimmed = Shim(Cart, With(Cart, "    public Cart(int start) { _count = start; }\n"));

            StringAssert.Contains(shimmed.Text, "public Cart(int start) { }", "another arity than the implicit Cart() cannot capture old calls");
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
        public void ANestedTypesMember_IsHandled_AndOverloadsAreToldApart()
        {
            // Arrange
            var start = Usings + "public class Outer\n{\n    public class Inner\n    {\n        public int F(int x) => x;\n        public int F(string s) => s.Length;\n    }\n}\n";
            var end = start.Replace("public int F(int x) => x;", "public int F(int x) => x + 1;\n        public int G(int x) => x * 3;", StringComparison.Ordinal);

            // Act
            var shimmed = Shim(start, end);

            // Assert
            StringAssert.Contains(shimmed.Text, "public int F(int x) => x;", "the changed overload gets its old body back");
            StringAssert.Contains(shimmed.Text, "public int F(string s) => s.Length;", "the unchanged overload keeps its body");
            StringAssert.Contains(shimmed.Text, "public int G(int x) => default!;", "the added member is neutralised");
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

        // The shim of start -> end for src/Cart.cs; the end and (unless shimCompiles is false) a
        // supported shim must compile.
        private ShimmedFile Shim(string start, string end, bool compiles = true, OutputKind outputKind = OutputKind.DynamicallyLinkedLibrary, bool shimCompiles = true)
        {
            if (compiles)
            {
                AssertCompiles(end, outputKind, "the end state");
            }

            var shimmed = _shim.Neutralise([new ShimSource("src/Cart.cs", start, end)]).Files.Single();
            if (shimmed.Text is not null && shimCompiles)
            {
                AssertCompiles(shimmed.Text, outputKind, "the shim");
            }
            return shimmed;
        }

        private static List<Diagnostic> CompileErrors(string source)
            => [.. Compilation(source, OutputKind.DynamicallyLinkedLibrary).GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error)];

        private static CSharpCompilation Compilation(string source, OutputKind outputKind)
            => CSharpCompilation.Create(
                "Shim" + Guid.NewGuid().ToString("N"),
                [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview))],
                References.Value,
                new CSharpCompilationOptions(outputKind, nullableContextOptions: NullableContextOptions.Enable));

        private static void Refused(ShimmedFile shimmed, string reason)
        {
            Assert.IsNull(shimmed.Text, shimmed.Text);
            Assert.IsNotNull(shimmed.Unsupported);
            StringAssert.Contains(shimmed.Unsupported, reason);
        }

        private static void AssertCompiles(string source, OutputKind outputKind, string what)
        {
            var problems = Compilation(source, outputKind).GetDiagnostics()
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
