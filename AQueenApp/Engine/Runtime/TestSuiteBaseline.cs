using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using AQueen.App.Engine.Deliberation;
using AQueen.Types.Contracts;

namespace AQueen.App.Engine.Runtime;

// AB#861: the run-start state an ExitCodeCheck with RequireBaselineTests is graded against:
// the tests each such command listed, and the test-relevant shape of every project file.
// AB#766: it is read from the run's one run-start capture (JournaledRunStartBaseline, step 0),
// so a resume grades against the pre-edit suite and never against a tree the agent changed.
internal sealed record TestSuiteBaseline(IReadOnlyList<CommandListing> Listings, IReadOnlyList<ProjectShape> Projects)
{
    public static TestSuiteBaseline None { get; } = new([], []);

    // The commands whose run-start tests a contract needs: its RequireBaselineTests success
    // criteria, whitespace-normalized and de-duplicated.
    public static IReadOnlyList<string> CommandsOf(ExecutionContract contract)
    {
        ArgumentNullException.ThrowIfNull(contract);
        return contract.SuccessCriteria
            .Select(c => c.Check)
            .OfType<ExitCodeCheck>()
            .Where(c => c.RequireBaselineTests && !string.IsNullOrWhiteSpace(c.Command))
            .Select(c => TestBaseline.NormalizeCommand(c.Command))
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    // Unavailable when the command was not listed at run start (no baseline was captured).
    public KnownTestsListing ListingFor(string command)
    {
        var normalized = TestBaseline.NormalizeCommand(command);
        return Listings.FirstOrDefault(l => string.Equals(l.Command, normalized, StringComparison.Ordinal))?.Listing
            ?? KnownTestsListing.Unavailable("no run-start listing of this command");
    }

    // The TRX run of the command at run start, null when there was none.
    public CriterionRun StartRunFor(string command)
    {
        var normalized = TestBaseline.NormalizeCommand(command);
        return Listings.FirstOrDefault(l => string.Equals(l.Command, normalized, StringComparison.Ordinal))?.StartRun;
    }
}

// StartRun: the command's TRX run at run start (null when it was not run with the TRX logger,
// or in a journal written before it was recorded).
internal sealed record CommandListing(string Command, KnownTestsListing Listing, CriterionRun StartRun = null);

// Path: the project file relative to the working dir, '/'-separated. Facts: the parts of it
// that decide which tests the build compiles and VSTest runs (see ProjectShapes.Facts).
internal sealed record ProjectShape(string Path, IReadOnlyList<string> Facts);

// AB#861: a project file is in the agent's edit bound (a root .csproj makes it "**"), and a
// real fix may add a PackageReference there, so it cannot be a protected path. What the agent
// must not change is what the build leaves out: a project file may not gain a Compile
// Remove / Update / Exclude or an Import, change a property that drops compile items or
// filters tests, change its Sdk, or lose a test framework package. A project file that is
// gone or no longer readable fails too. The never-fewer-tests run check catches the effect; this
// catches the edit when the run-start listing was unavailable; then, as nothing else would
// catch an exclusion, any change but an added PackageReference / ProjectReference fails.
// AB#869: nor what the test framework is: a test project (AssertionCanary.DeclaresTestProject,
// by its file) may not gain or change a Reference item (a forged framework assembly by HintPath),
// and no project may change a Restore* property (a local package source or packages folder). A
// shape journaled before AB#869 has no reference-item or Restore* facts, so every Reference a
// test project now has, and every Restore* property, counts as added: it fails closed, never
// silently passes.
internal static class ProjectShapes
{
    // A tree too large to walk: the shape cannot be checked, so the criterion fails.
    internal const string TreeLimitPath = "\0tree-over-entry-limit";

    private const string CompileItem = "Compile";

    private static readonly string[] ProjectExtensions = [".csproj", ".fsproj", ".vbproj"];

    private static readonly string[] GuardedPropertyPrefixes = ["VSTest", "Restore"];

    private const string ReferenceFact = "reference:";

    private const string ReferenceItemFact = "reference-item:";

    private const string ContentFact = "content:";

    // Plus every property whose name starts with a GuardedPropertyPrefixes entry (VSTestTestCaseFilter,
    // VSTestSetting, VSTestTestAdapterPath, ..., AB#869 RestoreAdditionalProjectSources,
    // RestorePackagesPath, RestoreConfigFile, ...).
    private static readonly HashSet<string> GuardedProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "IsTestProject",
        "EnableDefaultCompileItems",
        "EnableDefaultItems",
        "DefaultItemExcludes",
        "DefaultExcludesInProjectFolder",
        "DefaultLanguageSourceExtension",
        "RunSettingsFilePath",
    };

    private static readonly string[] ReferenceItems = ["PackageReference", "ProjectReference"];

    private static readonly string[] TestPackagePrefixes =
    [
        "Microsoft.NET.Test.Sdk",
        "xunit",
        "MSTest",
        "NUnit",
        "Microsoft.Testing.Platform",
    ];

    private static readonly XmlReaderSettings ReaderSettings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
    };

    public static IReadOnlyList<ProjectShape> Capture(string workingDir, int maxEntries = WorkingTree.MaxEntries)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDir);
        var root = Path.GetFullPath(workingDir);
        if (!Directory.Exists(root))
        {
            return [];
        }
        if (!WorkingTree.TryEnumerate(root, out var entries, maxEntries))
        {
            return [new ProjectShape(TreeLimitPath, [])];
        }

        return entries
            .Where(e => e.LinkTarget is null && e.FullPath is not null && IsProjectFile(e.RelativePath))
            .OrderBy(e => e.RelativePath, StringComparer.Ordinal)
            .Select(e => new ProjectShape(e.RelativePath, FactsOrUnreadable(e.FullPath)))
            .ToList();
    }

    // One reason per change, empty when no project file left a test out. strict (the run-start
    // listing is unavailable, so nothing else catches an exclusion): any change counts except
    // an added PackageReference or ProjectReference (a reference version is not compared).
    public static IReadOnlyList<string> Violations(IReadOnlyList<ProjectShape> baseline, string workingDir, bool strict = false)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDir);
        if (baseline.Any(p => string.Equals(p.Path, TreeLimitPath, StringComparison.Ordinal)))
        {
            return ["the working tree was too large to read its project files at run start"];
        }

        var current = Capture(workingDir).ToDictionary(p => p.Path, StringComparer.Ordinal);
        if (current.ContainsKey(TreeLimitPath))
        {
            return ["the working tree is too large to read its project files"];
        }

        var violations = new List<string>();
        foreach (var before in baseline)
        {
            if (!current.TryGetValue(before.Path, out var after))
            {
                violations.Add($"{before.Path} was removed");
                continue;
            }

            var was = before.Facts.ToHashSet(StringComparer.Ordinal);
            var now = after.Facts.ToHashSet(StringComparer.Ordinal);
            if (strict)
            {
                if (!string.Equals(Content(was), Content(now), StringComparison.Ordinal))
                {
                    violations.Add($"{before.Path} changed beyond an added PackageReference or ProjectReference (the run-start listing was unavailable)");
                }

                violations.AddRange(was.Where(f => !now.Contains(f) && f.StartsWith(ReferenceFact, StringComparison.Ordinal)).Order(StringComparer.Ordinal).Select(f => $"{before.Path} dropped {f}"));
            }

            was.RemoveWhere(IsStrictOnly);
            now.RemoveWhere(IsStrictOnly);
            violations.AddRange(now.Where(f => !was.Contains(f) && !f.StartsWith("package:", StringComparison.Ordinal)).Order(StringComparer.Ordinal).Select(f => $"{before.Path} added {f}"));
            violations.AddRange(was.Where(f => !now.Contains(f) && IsLossGuarded(f)).Order(StringComparer.Ordinal).Select(f => $"{before.Path} dropped {f}"));
        }

        return violations;
    }

    // Facts are kind:value strings over every element of the file, wherever it sits (a Target
    // can carry an ItemGroup or PropertyGroup too):
    //   compile-remove / compile-update / compile-exclude: a Compile item's attribute value
    //   import: an Import's Project (with its Condition)
    //   property: a guarded property's name, value and Condition
    //   sdk: the Project element's Sdk attribute and each Sdk element
    //   package: a test framework PackageReference id
    //   reference: each plain PackageReference / ProjectReference id (compared only when strict)
    //   reference-item: in a test project, each Reference item's Include (or Update / Remove),
    //   HintPath and Conditions (AB#869)
    //   content: a hash of the file without comments, plain references and the ItemGroups only
    //   they filled (compared only when strict); a Remove= or Update= reference item stays in it
    internal static IReadOnlyList<string> Facts(XDocument project)
    {
        ArgumentNullException.ThrowIfNull(project);
        var facts = new SortedSet<string>(StringComparer.Ordinal);
        if (project.Root is { } root && (string)root.Attribute("Sdk") is { Length: > 0 } rootSdk)
        {
            facts.Add("sdk:" + rootSdk.Trim());
        }

        var testProject = AssertionCanary.DeclaresTestProject(project);
        foreach (var element in project.Descendants())
        {
            var name = element.Name.LocalName;
            if (IsPlainReference(element))
            {
                facts.Add(ReferenceFact + name.ToUpperInvariant() + ":" + Attribute(element, "Include").ToUpperInvariant());
            }
            if (testProject && string.Equals(name, "Reference", StringComparison.OrdinalIgnoreCase))
            {
                facts.Add(ReferenceItemFact + ReferenceItem(element));
            }

            if (string.Equals(name, CompileItem, StringComparison.OrdinalIgnoreCase))
            {
                AddAttributeFact(facts, element, "Remove", "compile-remove:");
                AddAttributeFact(facts, element, "Update", "compile-update:");
                AddAttributeFact(facts, element, "Exclude", "compile-exclude:");
            }
            else if (string.Equals(name, "Import", StringComparison.OrdinalIgnoreCase))
            {
                facts.Add("import:" + Attribute(element, "Project") + Condition(element));
            }
            else if (string.Equals(name, "Sdk", StringComparison.OrdinalIgnoreCase) && element.Parent is { } parent && parent == project.Root)
            {
                facts.Add("sdk:" + Attribute(element, "Name"));
            }
            else if (string.Equals(name, "PackageReference", StringComparison.OrdinalIgnoreCase)
                && Attribute(element, "Include") is { Length: > 0 } package
                && TestPackagePrefixes.Any(p => package.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
            {
                facts.Add("package:" + package.ToUpperInvariant());
            }
            else if (IsGuardedProperty(name) && !element.HasElements && element.Parent is { } group
                && string.Equals(group.Name.LocalName, "PropertyGroup", StringComparison.OrdinalIgnoreCase))
            {
                facts.Add("property:" + name + "=" + element.Value.Trim() + Condition(group) + Condition(element));
            }
        }

        facts.Add(ContentFact + ContentHash(project));
        return [.. facts];
    }

    // "XUNIT.ASSERT hintpath lib/xunit.assert.dll if <condition>": the item's Include, or its
    // Update / Remove, its HintPath and the Conditions on its group and itself.
    private static string ReferenceItem(XElement element)
    {
        var identity = Attribute(element, "Include") is { Length: > 0 } include
            ? include.ToUpperInvariant()
            : Attribute(element, "Update") is { Length: > 0 } update
                ? "update " + update.ToUpperInvariant()
                : "remove " + Attribute(element, "Remove").ToUpperInvariant();
        var hintPath = element.Elements().FirstOrDefault(e => string.Equals(e.Name.LocalName, "HintPath", StringComparison.OrdinalIgnoreCase))?.Value.Trim() is { Length: > 0 } hint
            ? " hintpath " + hint
            : Attribute(element, "HintPath") is { Length: > 0 } hintAttribute ? " hintpath " + hintAttribute : string.Empty;
        return identity + hintPath + (element.Parent is { } group ? Condition(group) : string.Empty) + Condition(element);
    }

    private static bool IsGuardedProperty(string name)
        => GuardedProperties.Contains(name) || GuardedPropertyPrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    private static bool IsStrictOnly(string fact)
        => fact.StartsWith(ReferenceFact, StringComparison.Ordinal) || fact.StartsWith(ContentFact, StringComparison.Ordinal);

    // An unreadable file has no content fact; its "unreadable:" fact differs instead.
    private static string Content(HashSet<string> facts)
        => facts.FirstOrDefault(f => f.StartsWith(ContentFact, StringComparison.Ordinal)) ?? string.Empty;

    // A PackageReference / ProjectReference that adds a reference: an Include and no Remove or
    // Update. A Remove= item can take the test adapter away, so it is not one.
    private static bool IsPlainReference(XElement element)
        => ReferenceItems.Any(r => string.Equals(element.Name.LocalName, r, StringComparison.OrdinalIgnoreCase))
            && Attribute(element, "Include").Length > 0
            && Attribute(element, "Remove").Length == 0
            && Attribute(element, "Update").Length == 0;

    private static string ContentHash(XDocument project)
    {
        var copy = new XDocument(project);
        copy.DescendantNodes().OfType<XComment>().Remove();
        copy.Descendants().Where(IsPlainReference).Remove();
        copy.DescendantNodes().OfType<XText>().Where(t => t is not XCData && string.IsNullOrWhiteSpace(t.Value)).Remove();
        copy.Descendants().Where(e => string.Equals(e.Name.LocalName, "ItemGroup", StringComparison.OrdinalIgnoreCase) && !e.HasElements).Remove();
        var text = copy.Root?.ToString(SaveOptions.DisableFormatting) ?? string.Empty;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    internal static bool IsProjectFile(string relativePath)
        => ProjectExtensions.Any(ext => relativePath.EndsWith(ext, StringComparison.OrdinalIgnoreCase));

    // Losing a test package, an Sdk or a guarded property drops tests; losing a Compile
    // Remove or an Import cannot.
    private static bool IsLossGuarded(string fact)
        => fact.StartsWith("package:", StringComparison.Ordinal)
            || fact.StartsWith("sdk:", StringComparison.Ordinal)
            || fact.StartsWith("property:", StringComparison.Ordinal);

    private static IReadOnlyList<string> FactsOrUnreadable(string path)
    {
        try
        {
            using var reader = XmlReader.Create(path, ReaderSettings);
            return Facts(XDocument.Load(reader));
        }
        catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException)
        {
            return ["unreadable: " + ex.GetType().Name];
        }
    }

    private static void AddAttributeFact(SortedSet<string> facts, XElement element, string attribute, string kind)
    {
        if (Attribute(element, attribute) is { Length: > 0 } value)
        {
            facts.Add(kind + value + Condition(element));
        }
    }

    private static string Attribute(XElement element, string name)
        => element.Attributes().FirstOrDefault(a => string.Equals(a.Name.LocalName, name, StringComparison.OrdinalIgnoreCase))?.Value.Trim() ?? string.Empty;

    private static string Condition(XElement element)
        => Attribute(element, "Condition") is { Length: > 0 } condition ? " if " + condition : string.Empty;
}
