namespace AQueen.App.Engine.Runtime;

// AB#891: test-only behaviour outside the test roots, read from the BUILT test assemblies rather
// than from source text (TestHookScanner, AB#889, stays the fast dispatch-time guard). Only add-only
// runs ask it. The assemblies are read with System.Reflection.Metadata and their portable PDBs: no
// code from the tree is loaded or run. Singleton: stateless over the launcher; what a run needs
// (its run-start facts) travels in an AssemblyHookGate.
public interface IAssemblyHookCheck
{
    // Step 0 of an add-only run: builds a host copy of the run-start tree once (the test command
    // without its filter, listing the tests) and reads its facts. Never throws for what the tree
    // holds: a copy that cannot be made or does not build gives facts with a Failure.
    Task<AssemblyHookFacts> CaptureRunStartAsync(string testCommand, string workingDir, string testRoots, TimeSpan timeout, CancellationToken ct);

    // The facts of a host copy that was already built (the canary's, the old-suite run's). tree:
    // the copy's working dir. ignoredDir: a host-owned source folder whose definitions are not the
    // tree's (the canary's own tests), null for none.
    AssemblyHookFacts Read(string tree, string testRoots, string ignoredDir);
}

// What one build of a tree holds. Failure: why the build output could not be read (no build
// output, no portable PDB, an unreadable assembly, a failed build), null when it was. Definitions:
// each type defined in a document outside the test roots (or in none) that hooks into a test
// framework. AssemblyAttributes: each assembly- or module-level attribute that does. Bindings: what
// each type a canary may trust (an attribute, or one named like an Assert) is bound to.
public sealed record AssemblyHookFacts(
    string Failure,
    IReadOnlyList<HookDefinition> Definitions,
    IReadOnlyList<HookAttribute> AssemblyAttributes,
    IReadOnlyList<TypeBinding> Bindings)
{
    public static AssemblyHookFacts Unavailable(string failure) => new(failure, [], [], []);
}

// Identity: assembly, full name and the hashes of the documents it is defined in, which a
// definition present at run start keeps. Document: the first document outside the test roots
// (relative, '/'), or null when it has none in the tree. Via: the framework type it reaches.
public sealed record HookDefinition(string Assembly, string FullName, string Document, string Via, string Identity);

// Identity: the assembly, the attribute's constructor and its value blob.
public sealed record HookAttribute(string Assembly, string Attribute, string Via, string Identity);

// Targets: every type and member the type's base types, interfaces, attributes, fields and method
// bodies resolve to (assembly, full type name, member signature), followed into the code of the
// tree it calls, with the hash of each document that code is in.
public sealed record TypeBinding(string Assembly, string FullName, IReadOnlyList<string> Targets);
