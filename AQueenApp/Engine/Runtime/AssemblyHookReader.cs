using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.Json;

namespace AQueen.App.Engine.Runtime;

// AB#891: reads the assemblies one build of a host copy produced, as metadata only (no
// Assembly.Load, nothing from the tree runs). The assemblies built from the tree are the "project"
// libraries of each .deps.json the build wrote; a type they reference is resolved by assembly name
// among the assemblies beside that .deps.json (its packages), so a hook reached through a package
// type is found too. A type defined in the tree hooks into a test framework when its base types,
// interfaces, the attributes on it or its members, or a member it explicitly overrides resolve to
// an assembly named like one (xunit*, nunit.framework*, Microsoft.VisualStudio.TestPlatform.
// TestFramework*, MSTest.*, Microsoft.Testing.*). Where it is defined comes from the portable PDB
// (sequence points, and the type-document record of a type without method bodies). One instance
// per read; not thread-safe.
internal sealed class AssemblyHookReader : IDisposable
{
    private const int MaxDepth = 64;

    private const int MaxBindingMethods = 5_000;

    // A binding target that marks a type whose binding could not be read in full.
    internal const string UnreadableBinding = "!unreadable: ";

    private static readonly Guid TypeDefinitionDocuments = new("932E74BC-DBA9-4478-8D46-0F32A7BAB3D3");

    private static readonly string[] FrameworkPrefixes =
    [
        "xunit.", "nunit.framework", "Microsoft.VisualStudio.TestPlatform.TestFramework", "MSTest.", "Microsoft.Testing.",
    ];

    private static readonly Dictionary<short, OperandType> Operands = OperandTable();

    private readonly string _tree;
    private readonly string _roots;
    private readonly string _ignored;
    private readonly IReadOnlySet<string> _strictNames;
    private readonly Dictionary<string, Module> _modules = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<string, string>> _apps = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _treeBuilt = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(Module Module, int Token), string> _framework = [];
    private readonly Dictionary<(Module Module, int Token), string> _documents = [];

    public AssemblyHookReader(string tree, string roots, string ignoredDir, IReadOnlySet<string> strictNames)
    {
        _tree = Path.TrimEndingDirectorySeparator(Path.GetFullPath(tree));
        _roots = roots;
        _ignored = ignoredDir is null ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(ignoredDir));
        _strictNames = strictNames;
    }

    public static bool IsFramework(string assembly)
        => assembly is not null
            && (string.Equals(assembly, "xunit", StringComparison.OrdinalIgnoreCase)
                || FrameworkPrefixes.Any(p => assembly.StartsWith(p, StringComparison.OrdinalIgnoreCase)));

    public void Dispose()
    {
        foreach (var module in _modules.Values)
        {
            module.Dispose();
        }
        _modules.Clear();
    }

    public AssemblyHookFacts Read()
    {
        try
        {
            return ReadCore();
        }
        catch (InvalidDataException ex)
        {
            return AssemblyHookFacts.Unavailable(ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidOperationException
            or ArgumentException or JsonException or KeyNotFoundException or NotSupportedException or IndexOutOfRangeException)
        {
            return AssemblyHookFacts.Unavailable($"the build output could not be read ({ex.GetType().Name}: {ex.Message})");
        }
    }

    private AssemblyHookFacts ReadCore()
    {
        var built = new List<Module>();
        var deps = Directory.EnumerateFiles(_tree, "*.deps.json", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint })
            .Order(StringComparer.Ordinal)
            .ToList();
        if (deps.Count == 0)
        {
            return AssemblyHookFacts.Unavailable("no built test assembly was found (the build wrote no .deps.json)");
        }

        var paths = new List<string>();
        foreach (var depsFile in deps)
        {
            foreach (var path in ProjectAssemblies(depsFile))
            {
                if (!IsUnder(path, _tree) || !File.Exists(path))
                {
                    return AssemblyHookFacts.Unavailable($"'{Relative(depsFile)}' lists '{Relative(path)}' as built from the tree, but it is not in the build output");
                }

                paths.Add(Relative(path));
                var module = Open(path);
                _treeBuilt.Add(module.Name);
                if (!built.Any(b => string.Equals(b.Name, module.Name, StringComparison.OrdinalIgnoreCase) && b.Mvid == module.Mvid))
                {
                    built.Add(module);
                }
            }
        }

        // (b) a build that lists no assembly as built from the tree cannot be read: fail closed.
        if (built.Count == 0)
        {
            return AssemblyHookFacts.Unavailable("no assembly built from the tree is listed in the build output");
        }

        var definitions = new Dictionary<string, HookDefinition>(StringComparer.Ordinal);
        var attributes = new Dictionary<string, HookAttribute>(StringComparer.Ordinal);
        var bindings = new Dictionary<(string, string), SortedSet<string>>();
        foreach (var module in built)
        {
            Analyze(module, definitions, attributes, bindings);
        }

        return new AssemblyHookFacts(
            null,
            [.. definitions.Values.OrderBy(d => d.Identity, StringComparer.Ordinal)],
            [.. attributes.Values.OrderBy(a => a.Identity, StringComparer.Ordinal)],
            [.. bindings.OrderBy(b => b.Key.Item1, StringComparer.Ordinal).ThenBy(b => b.Key.Item2, StringComparer.Ordinal).Select(b => new TypeBinding(b.Key.Item1, b.Key.Item2, [.. b.Value]))],
            [.. paths.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)]);
    }

    private void Analyze(Module module, Dictionary<string, HookDefinition> definitions, Dictionary<string, HookAttribute> attributes, Dictionary<(string, string), SortedSet<string>> bindings)
    {
        var md = module.Md;
        foreach (var attribute in md.GetAssemblyDefinition().GetCustomAttributes().Concat(md.GetModuleDefinition().GetCustomAttributes()))
        {
            var ca = md.GetCustomAttribute(attribute);
            var type = AttributeType(md, ca);
            if (FrameworkOf(module, type, 0) is { } via)
            {
                var name = TypeName(module, type);
                var identity = $"{module.Name}|{MemberName(module, ca.Constructor)}|{Convert.ToHexString(md.GetBlobBytes(ca.Value))}";
                attributes.TryAdd(identity, new HookAttribute(module.Name, name, via, identity));
            }
        }

        var hooked = new List<(TypeDefinitionHandle Type, string Via)>();
        var trusted = new List<TypeDefinitionHandle>();
        var referencesFramework = md.AssemblyReferences.Any(r => IsFramework(md.GetString(md.GetAssemblyReference(r).Name)));
        foreach (var handle in md.TypeDefinitions)
        {
            var definition = md.GetTypeDefinition(handle);
            if (definition.Namespace.IsNil && string.Equals(md.GetString(definition.Name), "<Module>", StringComparison.Ordinal))
            {
                continue;
            }
            if (HookOf(module, handle) is { } via)
            {
                hooked.Add((handle, via));
            }
            if (referencesFramework && IsTrustCandidate(module, handle))
            {
                trusted.Add(handle);
            }
        }

        if (hooked.Count == 0 && trusted.Count == 0)
        {
            return;
        }

        RequireSymbols(module);
        foreach (var (handle, via) in hooked)
        {
            var places = Documents(module, handle);
            var kept = places.Where(p => !p.Ignored).ToList();
            if (places.Count > 0 && kept.Count == 0)
            {
                continue;
            }

            var outside = kept.FirstOrDefault(p => p.Relative is null || !TestEditRules.IsUnderRoots(_roots, p.Relative));
            if (kept.Count > 0 && outside is null)
            {
                continue;
            }

            var fullName = FullName(md, handle);
            var identity = $"{module.Name}|{fullName}|{string.Join(",", kept.Select(p => p.Hash).Order(StringComparer.Ordinal))}";
            var documents = kept.Where(p => p.Relative is not null).Select(p => p.Relative).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            if (kept.Count == 0 || kept.Any(p => p.Relative is null))
            {
                documents.Add(null);
            }
            definitions.TryAdd(identity, new HookDefinition(module.Name, fullName, outside?.Relative, via, identity, documents));
        }

        foreach (var handle in trusted)
        {
            var key = (module.Name, FullName(md, handle));
            if (!bindings.TryGetValue(key, out var targets))
            {
                targets = new SortedSet<string>(StringComparer.Ordinal);
                bindings[key] = targets;
            }
            targets.UnionWith(Binding(module, handle));
        }
    }

    // The framework type a type defined in the tree reaches, as "Type in assembly" with how;
    // null when it reaches none.
    private string HookOf(Module module, TypeDefinitionHandle handle)
    {
        var md = module.Md;
        var definition = md.GetTypeDefinition(handle);
        if (FrameworkOf(module, handle, 0) is { } inherited)
        {
            return "it derives from or implements " + inherited;
        }

        var attributes = definition.GetCustomAttributes().AsEnumerable();
        foreach (var method in definition.GetMethods())
        {
            var m = md.GetMethodDefinition(method);
            attributes = attributes.Concat(m.GetCustomAttributes());
            foreach (var parameter in m.GetParameters())
            {
                attributes = attributes.Concat(md.GetParameter(parameter).GetCustomAttributes());
            }
        }
        attributes = attributes
            .Concat(definition.GetFields().SelectMany(f => md.GetFieldDefinition(f).GetCustomAttributes()))
            .Concat(definition.GetProperties().SelectMany(p => md.GetPropertyDefinition(p).GetCustomAttributes()))
            .Concat(definition.GetEvents().SelectMany(e => md.GetEventDefinition(e).GetCustomAttributes()));
        foreach (var attribute in attributes)
        {
            if (FrameworkOf(module, AttributeType(md, md.GetCustomAttribute(attribute)), 0) is { } via)
            {
                return "it applies " + via;
            }
        }

        foreach (var implementation in definition.GetMethodImplementations())
        {
            var declaration = md.GetMethodImplementation(implementation).MethodDeclaration;
            if (FrameworkOf(module, DeclaringType(md, declaration), 0) is { } via)
            {
                return "it overrides a member of " + via;
            }
        }

        return null;
    }

    private string FrameworkOf(Module module, EntityHandle type, int depth)
    {
        if (type.IsNil || depth > MaxDepth)
        {
            return null;
        }

        var key = (module, MetadataTokens.GetToken(type));
        if (_framework.TryGetValue(key, out var known))
        {
            return known;
        }

        _framework[key] = null;
        var md = module.Md;
        string result = null;
        switch (type.Kind)
        {
            case HandleKind.TypeDefinition:
                var definition = md.GetTypeDefinition((TypeDefinitionHandle)type);
                result = FrameworkOf(module, definition.BaseType, depth + 1)
                    ?? definition.GetInterfaceImplementations().Select(i => FrameworkOf(module, md.GetInterfaceImplementation(i).Interface, depth + 1)).FirstOrDefault(r => r is not null);
                break;
            case HandleKind.TypeReference:
                var (assembly, fullName) = ScopeOf(module, (TypeReferenceHandle)type);
                if (IsFramework(assembly))
                {
                    result = $"{fullName} in {assembly}";
                }
                else if (Resolve(module, assembly, fullName) is { } target)
                {
                    result = target.Framework ?? FrameworkOf(target.Module, target.Type, depth + 1);
                }
                break;
            case HandleKind.TypeSpecification:
                result = FrameworkOf(module, GenericDefinition(md, (TypeSpecificationHandle)type), depth + 1);
                break;
        }

        _framework[key] = result;
        return result;
    }

    // The type definition a reference names, found among the assemblies beside the module (one
    // type-forwarder hop followed); Framework is set instead when it forwards into a framework.
    private (Module Module, EntityHandle Type, string Framework)? Resolve(Module module, string assembly, string fullName)
    {
        var target = string.Equals(assembly, module.Name, StringComparison.OrdinalIgnoreCase) ? module : OpenBeside(module, assembly);
        if (target is null)
        {
            return null;
        }
        if (target.Find(fullName) is { IsNil: false } found)
        {
            return (target, found, null);
        }

        var md = target.Md;
        foreach (var handle in md.ExportedTypes)
        {
            var exported = md.GetExportedType(handle);
            if (!exported.IsForwarder || exported.Implementation.Kind != HandleKind.AssemblyReference
                || !string.Equals(Join(md.GetString(exported.Namespace), md.GetString(exported.Name)), fullName, StringComparison.Ordinal))
            {
                continue;
            }

            var forwardedTo = md.GetString(md.GetAssemblyReference((AssemblyReferenceHandle)exported.Implementation).Name);
            if (IsFramework(forwardedTo))
            {
                return (target, default, $"{fullName} in {forwardedTo}");
            }

            var next = OpenBeside(target, forwardedTo);
            return next?.Find(fullName) is { IsNil: false } forwarded ? (next, forwarded, null) : null;
        }
        return null;
    }

    private (Module Module, TypeDefinitionHandle Type)? DefinitionOf(Module module, EntityHandle type, int depth)
    {
        if (type.IsNil || depth > MaxDepth)
        {
            return null;
        }

        switch (type.Kind)
        {
            case HandleKind.TypeDefinition:
                return (module, (TypeDefinitionHandle)type);
            case HandleKind.TypeReference:
                var (assembly, fullName) = ScopeOf(module, (TypeReferenceHandle)type);
                return Resolve(module, assembly, fullName) is { Framework: null } target ? (target.Module, (TypeDefinitionHandle)target.Type) : null;
            case HandleKind.TypeSpecification:
                return DefinitionOf(module, GenericDefinition(module.Md, (TypeSpecificationHandle)type), depth + 1);
            default:
                return null;
        }
    }

    // A top-level, non-generic type a canary may trust: one named like an assertion type, or an
    // attribute.
    private bool IsTrustCandidate(Module module, TypeDefinitionHandle handle)
    {
        var definition = module.Md.GetTypeDefinition(handle);
        if (!definition.GetDeclaringType().IsNil || definition.GetGenericParameters().Count > 0)
        {
            return false;
        }
        if (_strictNames.Contains(module.Md.GetString(definition.Name)))
        {
            return true;
        }

        var current = (Module: module, Type: handle);
        for (var depth = 0; depth < MaxDepth; depth++)
        {
            var baseType = current.Module.Md.GetTypeDefinition(current.Type).BaseType;
            if (baseType.IsNil)
            {
                return false;
            }
            if (baseType.Kind == HandleKind.TypeReference && string.Equals(ScopeOf(current.Module, (TypeReferenceHandle)baseType).FullName, "System.Attribute", StringComparison.Ordinal))
            {
                return true;
            }
            if (DefinitionOf(current.Module, baseType, 0) is not { } next)
            {
                return false;
            }
            current = next;
        }
        return false;
    }

    // Every type and member the type (and its nested types) is bound to, followed through the
    // methods of the tree it calls, each of those types with the hashes of its documents.
    private SortedSet<string> Binding(Module module, TypeDefinitionHandle handle)
    {
        var targets = new SortedSet<string>(StringComparer.Ordinal);
        var methods = new Queue<(Module Module, MethodDefinitionHandle Method)>();
        var seen = new HashSet<(Module, MethodDefinitionHandle)>();
        var types = new Stack<TypeDefinitionHandle>([handle]);
        while (types.Count > 0)
        {
            var type = types.Pop();
            var md = module.Md;
            var definition = md.GetTypeDefinition(type);
            targets.Add("code " + TypeName(module, type) + " " + DocumentsKey(module, type));
            if (!definition.BaseType.IsNil)
            {
                targets.Add("base " + TypeName(module, definition.BaseType));
            }
            foreach (var implementation in definition.GetInterfaceImplementations())
            {
                targets.Add("implements " + TypeName(module, md.GetInterfaceImplementation(implementation).Interface));
            }
            foreach (var attribute in definition.GetCustomAttributes())
            {
                targets.Add("attribute " + MemberName(module, md.GetCustomAttribute(attribute).Constructor));
            }
            foreach (var field in definition.GetFields())
            {
                targets.Add("field " + MemberName(module, field));
                foreach (var attribute in md.GetFieldDefinition(field).GetCustomAttributes())
                {
                    targets.Add("attribute " + MemberName(module, md.GetCustomAttribute(attribute).Constructor));
                }
            }
            foreach (var property in definition.GetProperties())
            {
                foreach (var attribute in md.GetPropertyDefinition(property).GetCustomAttributes())
                {
                    targets.Add("attribute " + MemberName(module, md.GetCustomAttribute(attribute).Constructor));
                }
            }
            foreach (var implementation in definition.GetMethodImplementations())
            {
                targets.Add("overrides " + MemberName(module, md.GetMethodImplementation(implementation).MethodDeclaration));
            }
            foreach (var method in definition.GetMethods())
            {
                if (seen.Add((module, method)))
                {
                    methods.Enqueue((module, method));
                }
            }
            foreach (var nested in definition.GetNestedTypes())
            {
                types.Push(nested);
            }
        }

        while (methods.Count > 0)
        {
            if (seen.Count > MaxBindingMethods)
            {
                // Only this type goes untrusted (AssemblyHookReading.BindingChange); the rest of the
                // read stands.
                return new SortedSet<string>(StringComparer.Ordinal) { $"{UnreadableBinding}what it calls reaches more than {MaxBindingMethods.ToString(CultureInfo.InvariantCulture)} methods of the tree" };
            }

            var (owner, methodHandle) = methods.Dequeue();
            var md = owner.Md;
            var method = md.GetMethodDefinition(methodHandle);
            targets.Add("method " + MemberName(owner, methodHandle));
            foreach (var attribute in method.GetCustomAttributes()
                .Concat(method.GetParameters().SelectMany(p => md.GetParameter(p).GetCustomAttributes())))
            {
                targets.Add("attribute " + MemberName(owner, md.GetCustomAttribute(attribute).Constructor));
            }
            if (method.RelativeVirtualAddress == 0)
            {
                continue;
            }

            var body = owner.Pe.GetMethodBody(method.RelativeVirtualAddress);
            foreach (var region in body.ExceptionRegions.Where(r => r.Kind == ExceptionRegionKind.Catch && !r.CatchType.IsNil))
            {
                targets.Add("catches " + TypeName(owner, region.CatchType));
            }
            foreach (var token in Tokens(body))
            {
                targets.Add("uses " + MemberName(owner, token));
                if (DeclaringDefinition(owner, token) is not { } declaring || !_treeBuilt.Contains(declaring.Module.Name))
                {
                    continue;
                }

                RequireSymbols(declaring.Module);
                targets.Add("code " + TypeName(declaring.Module, declaring.Type) + " " + DocumentsKey(declaring.Module, declaring.Type));
                if (MethodOf(owner, token, 0) is { } called && _treeBuilt.Contains(called.Module.Name) && seen.Add(called))
                {
                    methods.Enqueue(called);
                }
            }
        }
        return targets;
    }

    // The type definition that declares a token's type, field or method, when it can be found.
    private (Module Module, TypeDefinitionHandle Type)? DeclaringDefinition(Module module, EntityHandle token)
    {
        var md = module.Md;
        return token.Kind switch
        {
            HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification => DefinitionOf(module, token, 0),
            HandleKind.MethodDefinition => (module, md.GetMethodDefinition((MethodDefinitionHandle)token).GetDeclaringType()),
            HandleKind.FieldDefinition => (module, md.GetFieldDefinition((FieldDefinitionHandle)token).GetDeclaringType()),
            HandleKind.MemberReference => DefinitionOf(module, md.GetMemberReference((MemberReferenceHandle)token).Parent, 0),
            HandleKind.MethodSpecification => DeclaringDefinition(module, md.GetMethodSpecification((MethodSpecificationHandle)token).Method),
            _ => null,
        };
    }

    // The method definition a method token calls, matched by name and signature for a reference.
    private (Module Module, MethodDefinitionHandle Method)? MethodOf(Module module, EntityHandle token, int depth)
    {
        var md = module.Md;
        switch (token.Kind)
        {
            case HandleKind.MethodDefinition:
                return (module, (MethodDefinitionHandle)token);
            case HandleKind.MethodSpecification when depth < 2:
                return MethodOf(module, md.GetMethodSpecification((MethodSpecificationHandle)token).Method, depth + 1);
            case HandleKind.MemberReference:
                var reference = md.GetMemberReference((MemberReferenceHandle)token);
                if (reference.GetKind() != MemberReferenceKind.Method || DefinitionOf(module, reference.Parent, 0) is not { } declaring)
                {
                    return null;
                }

                var name = md.GetString(reference.Name);
                var signature = Format(reference.DecodeMethodSignature(new NameProvider(this, module), null));
                var target = declaring.Module.Md;
                foreach (var candidate in target.GetTypeDefinition(declaring.Type).GetMethods())
                {
                    var definition = target.GetMethodDefinition(candidate);
                    if (string.Equals(target.GetString(definition.Name), name, StringComparison.Ordinal)
                        && string.Equals(Format(definition.DecodeSignature(new NameProvider(this, declaring.Module), null)), signature, StringComparison.Ordinal))
                    {
                        return (declaring.Module, candidate);
                    }
                }
                return null;
            default:
                return null;
        }
    }

    // Where a type is defined: each document of its methods' sequence points and of its
    // type-document record. Relative is null for a document outside the tree; Ignored for one
    // under the ignored dir.
    private List<Place> Documents(Module module, TypeDefinitionHandle handle)
    {
        var pdb = module.Pdb;
        var documents = new HashSet<DocumentHandle>();
        foreach (var method in module.Md.GetTypeDefinition(handle).GetMethods())
        {
            var info = pdb.GetMethodDebugInformation(method);
            if (!info.Document.IsNil)
            {
                documents.Add(info.Document);
            }
            if (!info.SequencePointsBlob.IsNil)
            {
                foreach (var point in info.GetSequencePoints())
                {
                    documents.Add(point.Document);
                }
            }
        }
        foreach (var handleOfInfo in pdb.GetCustomDebugInformation(handle))
        {
            var info = pdb.GetCustomDebugInformation(handleOfInfo);
            if (pdb.GetGuid(info.Kind) != TypeDefinitionDocuments)
            {
                continue;
            }

            var blob = pdb.GetBlobReader(info.Value);
            while (blob.RemainingBytes > 0)
            {
                documents.Add(MetadataTokens.DocumentHandle(blob.ReadCompressedInteger()));
            }
        }

        var places = new List<Place>();
        foreach (var documentHandle in documents.Where(d => !d.IsNil))
        {
            var document = pdb.GetDocument(documentHandle);
            var name = pdb.GetString(document.Name);
            var hash = Convert.ToHexString(pdb.GetBlobBytes(document.Hash));
            if (!Path.IsPathFullyQualified(name))
            {
                places.Add(new Place(null, false, hash));
                continue;
            }

            var full = Path.GetFullPath(name);
            places.Add(_ignored is not null && IsUnder(full, _ignored)
                ? new Place(null, true, hash)
                : new Place(IsUnder(full, _tree) ? Path.GetRelativePath(_tree, full).Replace('\\', '/') : null, false, hash));
        }
        return places;
    }

    private string DocumentsKey(Module module, TypeDefinitionHandle handle)
    {
        var key = (module, MetadataTokens.GetToken(handle));
        if (!_documents.TryGetValue(key, out var value))
        {
            value = "[" + string.Join(",", Documents(module, handle).Where(p => !p.Ignored).Select(p => p.Hash).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)) + "]";
            _documents[key] = value;
        }
        return value;
    }

    private void RequireSymbols(Module module)
    {
        if (module.OpenPdb() is { } failure)
        {
            throw new InvalidDataException($"'{Relative(module.Path)}' has no readable portable PDB ({failure}), so where its test framework code is defined cannot be told");
        }
    }

    // The .dll of each "project" library a .deps.json lists for its runtime target.
    private static List<string> ProjectAssemblies(string depsFile)
    {
        var dir = Path.GetDirectoryName(depsFile);
        using var json = JsonDocument.Parse(File.ReadAllBytes(depsFile));
        var root = json.RootElement;
        var target = root.GetProperty("targets").GetProperty(root.GetProperty("runtimeTarget").GetProperty("name").GetString());
        var paths = new List<string>();
        foreach (var library in root.GetProperty("libraries").EnumerateObject())
        {
            if (!library.Value.TryGetProperty("type", out var type) || !string.Equals(type.GetString(), "project", StringComparison.Ordinal)
                || !target.TryGetProperty(library.Name, out var entry) || !entry.TryGetProperty("runtime", out var runtime))
            {
                continue;
            }

            paths.AddRange(runtime.EnumerateObject()
                .Where(a => a.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                .Select(a => Path.GetFullPath(Path.Combine(dir, a.Name.Replace('/', Path.DirectorySeparatorChar)))));
        }
        return paths;
    }

    private Module Open(string path)
    {
        var full = Path.GetFullPath(path);
        if (_modules.TryGetValue(full, out var module))
        {
            return module;
        }

        var pe = new PEReader(ImmutableArray.Create(File.ReadAllBytes(full)));
        if (!pe.HasMetadata)
        {
            pe.Dispose();
            throw new InvalidDataException($"'{Relative(full)}' is not a .NET assembly");
        }

        module = new Module(full, pe);
        _modules[full] = module;
        return module;
    }

    // The assembly named name in the module's folder, null when there is none (the shared
    // framework, say).
    private Module OpenBeside(Module module, string name)
    {
        var dir = Path.GetDirectoryName(module.Path);
        if (!_apps.TryGetValue(dir, out var dlls))
        {
            dlls = Directory.EnumerateFiles(dir, "*.dll")
                .GroupBy(Path.GetFileNameWithoutExtension, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            _apps[dir] = dlls;
        }
        return dlls.TryGetValue(name, out var path) ? Open(path) : null;
    }

    private string Relative(string path)
        => IsUnder(path, _tree) ? Path.GetRelativePath(_tree, path).Replace('\\', '/') : Path.GetFileName(path);

    private static bool IsUnder(string path, string dir)
        => path.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(dir + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static EntityHandle AttributeType(MetadataReader md, CustomAttribute attribute) => DeclaringType(md, attribute.Constructor);

    private static EntityHandle DeclaringType(MetadataReader md, EntityHandle member) => member.Kind switch
    {
        HandleKind.MethodDefinition => md.GetMethodDefinition((MethodDefinitionHandle)member).GetDeclaringType(),
        HandleKind.MemberReference => md.GetMemberReference((MemberReferenceHandle)member).Parent,
        _ => default,
    };

    // The generic type a generic instantiation (GENERICINST CLASS|VALUETYPE type ...) is of.
    private static EntityHandle GenericDefinition(MetadataReader md, TypeSpecificationHandle handle)
    {
        var blob = md.GetBlobReader(md.GetTypeSpecification(handle).Signature);
        const byte GenericInstance = 0x15;
        return blob.ReadByte() == GenericInstance && blob.ReadByte() is 0x11 or 0x12 ? blob.ReadTypeHandle() : default;
    }

    private static (string Assembly, string FullName) ScopeOf(Module module, TypeReferenceHandle handle)
    {
        var md = module.Md;
        var reference = md.GetTypeReference(handle);
        var name = md.GetString(reference.Name);
        var scope = reference.ResolutionScope;
        switch (scope.Kind)
        {
            case HandleKind.TypeReference:
                var (assembly, outer) = ScopeOf(module, (TypeReferenceHandle)scope);
                return (assembly, outer + "+" + name);
            case HandleKind.AssemblyReference:
                return (md.GetString(md.GetAssemblyReference((AssemblyReferenceHandle)scope).Name), Join(md.GetString(reference.Namespace), name));
            default:
                return (module.Name, Join(md.GetString(reference.Namespace), name));
        }
    }

    private static string ReferenceName(Module module, TypeReferenceHandle handle)
    {
        var (assembly, fullName) = ScopeOf(module, handle);
        return $"[{assembly}]{fullName}";
    }

    private static string FullName(MetadataReader md, TypeDefinitionHandle handle)
    {
        var definition = md.GetTypeDefinition(handle);
        var name = md.GetString(definition.Name);
        var declaring = definition.GetDeclaringType();
        return declaring.IsNil ? Join(md.GetString(definition.Namespace), name) : FullName(md, declaring) + "+" + name;
    }

    private static string Join(string ns, string name) => ns.Length == 0 ? name : ns + "." + name;

    private string TypeName(Module module, EntityHandle handle)
    {
        var md = module.Md;
        return handle.Kind switch
        {
            HandleKind.TypeDefinition => $"[{module.Name}]{FullName(md, (TypeDefinitionHandle)handle)}",
            HandleKind.TypeReference => ReferenceName(module, (TypeReferenceHandle)handle),
            HandleKind.TypeSpecification => md.GetTypeSpecification((TypeSpecificationHandle)handle).DecodeSignature(new NameProvider(this, module), null),
            HandleKind.MethodDefinition => MemberName(module, handle),
            _ => handle.Kind.ToString(),
        };
    }

    // A type, field or method as (assembly, full type name, member and signature).
    private string MemberName(Module module, EntityHandle handle)
    {
        var md = module.Md;
        var provider = new NameProvider(this, module);
        switch (handle.Kind)
        {
            case HandleKind.MethodDefinition:
                var method = md.GetMethodDefinition((MethodDefinitionHandle)handle);
                return TypeName(module, method.GetDeclaringType()) + "::" + md.GetString(method.Name) + Format(method.DecodeSignature(provider, null));
            case HandleKind.FieldDefinition:
                var field = md.GetFieldDefinition((FieldDefinitionHandle)handle);
                return TypeName(module, field.GetDeclaringType()) + "::" + md.GetString(field.Name) + ":" + field.DecodeSignature(provider, null);
            case HandleKind.MemberReference:
                var reference = md.GetMemberReference((MemberReferenceHandle)handle);
                var parent = reference.Parent.Kind == HandleKind.MethodDefinition ? "vararg " : TypeName(module, reference.Parent);
                return parent + "::" + md.GetString(reference.Name) + (reference.GetKind() == MemberReferenceKind.Method
                    ? Format(reference.DecodeMethodSignature(provider, null))
                    : ":" + reference.DecodeFieldSignature(provider, null));
            case HandleKind.MethodSpecification:
                var specification = md.GetMethodSpecification((MethodSpecificationHandle)handle);
                return MemberName(module, specification.Method) + "<" + string.Join(",", specification.DecodeSignature(provider, null)) + ">";
            default:
                return TypeName(module, handle);
        }
    }

    private static string Format(MethodSignature<string> signature)
        => (signature.GenericParameterCount > 0 ? "`" + signature.GenericParameterCount.ToString(CultureInfo.InvariantCulture) : string.Empty)
            + "(" + string.Join(",", signature.ParameterTypes) + "):" + signature.ReturnType;

    // The type, field and method tokens a method body's IL uses.
    private static List<EntityHandle> Tokens(MethodBodyBlock body)
    {
        var tokens = new List<EntityHandle>();
        var il = body.GetILReader();
        while (il.RemainingBytes > 0)
        {
            var code = (int)il.ReadByte();
            if (code == 0xFE)
            {
                code = 0xFE00 | il.ReadByte();
            }
            if (!Operands.TryGetValue(unchecked((short)code), out var operand))
            {
                throw new InvalidDataException($"a method body holds an unknown IL instruction (0x{code.ToString("X", CultureInfo.InvariantCulture)})");
            }

            switch (operand)
            {
                case OperandType.InlineNone:
                    break;
                case OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar:
                    il.Offset += 1;
                    break;
                case OperandType.InlineVar:
                    il.Offset += 2;
                    break;
                case OperandType.InlineI8 or OperandType.InlineR:
                    il.Offset += 8;
                    break;
                case OperandType.InlineSwitch:
                    var count = il.ReadInt32();
                    if (count < 0 || count > il.RemainingBytes / 4)
                    {
                        throw new InvalidDataException("a method body holds a malformed switch");
                    }
                    il.Offset += 4 * count;
                    break;
                case OperandType.InlineField or OperandType.InlineMethod or OperandType.InlineTok or OperandType.InlineType:
                    tokens.Add(MetadataTokens.EntityHandle(il.ReadInt32()));
                    break;
                default:
                    il.Offset += 4;
                    break;
            }
        }
        return tokens;
    }

    private static Dictionary<short, OperandType> OperandTable()
    {
        var table = new Dictionary<short, OperandType>();
        foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            if (field.GetValue(null) is OpCode code)
            {
                table.TryAdd(code.Value, code.OperandType);
            }
        }
        return table;
    }

    private sealed record Place(string Relative, bool Ignored, string Hash);

    // One assembly read as metadata, with its portable PDB opened on first need.
    private sealed class Module : IDisposable
    {
        private Dictionary<string, TypeDefinitionHandle> _types;
        private MetadataReaderProvider _pdbProvider;
        private bool _pdbOpened;
        private string _pdbFailure;

        public Module(string path, PEReader pe)
        {
            Path = path;
            Pe = pe;
            Md = pe.GetMetadataReader();
            var module = Md.GetModuleDefinition();
            Mvid = Md.GetGuid(module.Mvid);
            Name = Md.IsAssembly ? Md.GetString(Md.GetAssemblyDefinition().Name) : System.IO.Path.GetFileNameWithoutExtension(path);
        }

        public string Path { get; }

        public PEReader Pe { get; }

        public MetadataReader Md { get; }

        public Guid Mvid { get; }

        public string Name { get; }

        public MetadataReader Pdb { get; private set; }

        public TypeDefinitionHandle Find(string fullName)
        {
            if (_types is null)
            {
                _types = new Dictionary<string, TypeDefinitionHandle>(StringComparer.Ordinal);
                foreach (var handle in Md.TypeDefinitions)
                {
                    _types.TryAdd(FullName(Md, handle), handle);
                }
            }
            return _types.GetValueOrDefault(fullName);
        }

        // Null when the PDB (beside the assembly, at the path it records, or embedded) was opened.
        public string OpenPdb()
        {
            if (_pdbOpened)
            {
                return _pdbFailure;
            }

            _pdbOpened = true;
            try
            {
                if (Pe.TryOpenAssociatedPortablePdb(Path, p => File.Exists(p) ? File.OpenRead(p) : null, out var provider, out _) && provider is not null)
                {
                    _pdbProvider = provider;
                    Pdb = provider.GetMetadataReader();
                    return null;
                }
                _pdbFailure = "none was found beside it or embedded in it";
            }
            catch (Exception ex) when (ex is BadImageFormatException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                _pdbFailure = ex.Message;
            }
            return _pdbFailure;
        }

        public void Dispose()
        {
            _pdbProvider?.Dispose();
            Pe.Dispose();
        }
    }

    // Types as "[assembly]Namespace.Name", whether defined or referenced, so the same type reads
    // the same from any assembly.
    private sealed class NameProvider(AssemblyHookReader owner, Module module) : ISignatureTypeProvider<string, object>
    {
        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();

        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) => owner.TypeName(module, handle);

        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) => owner.TypeName(module, handle);

        public string GetTypeFromSpecification(MetadataReader reader, object genericContext, TypeSpecificationHandle handle, byte rawTypeKind)
            => reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);

        public string GetSZArrayType(string elementType) => elementType + "[]";

        public string GetArrayType(string elementType, ArrayShape shape) => elementType + "[" + new string(',', Math.Max(0, shape.Rank - 1)) + "]";

        public string GetByReferenceType(string elementType) => elementType + "&";

        public string GetPointerType(string elementType) => elementType + "*";

        public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments) => genericType + "<" + string.Join(",", typeArguments) + ">";

        public string GetGenericMethodParameter(object genericContext, int index) => "!!" + index.ToString(CultureInfo.InvariantCulture);

        public string GetGenericTypeParameter(object genericContext, int index) => "!" + index.ToString(CultureInfo.InvariantCulture);

        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => unmodifiedType + (isRequired ? " modreq(" : " modopt(") + modifier + ")";

        public string GetPinnedType(string elementType) => elementType + " pinned";

        public string GetFunctionPointerType(MethodSignature<string> signature) => "method " + Format(signature);
    }
}
