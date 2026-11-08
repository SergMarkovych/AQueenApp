using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using AQueen.App.Engine.Runtime;
using Microsoft.Extensions.Logging;

namespace AQueen.App.BackgroundTasks
{
    // ADR-0021 D3: what a paused run's working tree looked like, so a resume can refuse a
    // tree that changed meanwhile. Null when the tree could not be read: a caller treats
    // that as unknown, never as a match.
    public interface IWorkingTreeFingerprint
    {
        Task<string> ComputeAsync(string workingDir, CancellationToken ct);

        // AB#879: the fingerprint, or when it is null and the cause is one the owner can fix
        // (a git config pointer, a link), that cause in owner words. Default: no cause.
        async Task<WorkingTreeFingerprintResult> ComputeWithReasonAsync(string workingDir, CancellationToken ct)
            => new(await ComputeAsync(workingDir, ct).ConfigureAwait(false), null);
    }

    // Refusal is null unless Value is null for a cause more specific than size or a read error.
    public sealed record WorkingTreeFingerprintResult(string Value, string Refusal);

    // Two walks, each entry by relative path in ordinal order with a hash of its content:
    //   - the working dir, as WorkingTree walks it, skipping only the
    //     BuildArtifactDirs.NotFingerprinted directories (BuildArtifactDirs.Names except build
    //     and dist; AB#887: those two are walked, a project may live there). A link inside the walked tree
    //     is recorded by its target, whose content is hashed at its own path; a link that leaves
    //     the tree, cannot be resolved, or lands in a BuildArtifactDirs directory (the wider set,
    //     kept as it was) hides content this may not read, so the tree cannot be verified.
    //   - AB#887: each HostTreeCopy.AncestorFiles name (Directory.Build.*, Directory.Packages.props,
    //     NuGet.config, global.json, ...) and .editorconfig / .globalconfig directly in every ancestor of the working dir up to
    //     the volume root, as `ancestor:../<name>`, `ancestor:../../<name>`, ...: MSBuild, NuGet
    //     and the SDK resolver read them. A missing one is "absent"; one that exists but cannot
    //     be read fails, naming it. No ancestor folder is walked.
    //   - every file of the git dir the working dir belongs to, and of its common dir, that
    //     can change what this worktree resolves, builds or commits (GitDirFiles): HEAD,
    //     refs, packed-refs, reftable, index, config, info and hooks, so a branch or HEAD
    //     move or an index rewrite is drift. Object stores are content-addressed (a commit
    //     is built from the hashed tree and index); reflogs, fetch state and other
    //     worktrees' state are left out. Any link in there fails.
    //
    // AB#851: git is never run. The working dir is agent-writable, and everything git
    // consults to decide what changed (index flags such as assume-unchanged and
    // skip-worktree, .gitignore, info/exclude, core.worktree, a config rewritten between
    // two git calls) can hide an edit from it. Its files are hashed, never trusted. So a
    // gitignored file is part of the fingerprint; an empty directory is not.
    //
    // AB#879: the repo config (config and config.worktree of each git dir) can point git at
    // hooks, includes, attributes or excludes: core.hooksPath, include.path,
    // includeIf.<cond>.path, core.attributesFile, core.excludesFile. Each must resolve, as
    // git resolves it, into the walked tree or the hashed part of a git dir; one that does
    // not, or a config that does not parse or holds a NUL, fails. An included file inside
    // the hashed set is read and checked the same way; an include in it fails. Build output
    // (bin/, obj/) is not hashed: RunPauseService deletes it on resume (BuildOutputPurge).
    //
    // A file that vanished between listing and reading hashes as "absent". Any other
    // failure to read one (a denied read, a sharing violation) returns null, as does a
    // tree past MaxFiles entries or MaxBytes of content: a tree that cannot be verified
    // refuses the resume. Content is streamed through one reused buffer. The work runs
    // while a resume holds the pause gate, so it is bounded; cancellation is honoured.
    // Singleton: stateless.
    public sealed class WorkingTreeFingerprint(ILogger<WorkingTreeFingerprint> logger) : IWorkingTreeFingerprint
    {
        public const int DefaultMaxFiles = 200_000;

        public const long DefaultMaxBytes = 2L * 1024 * 1024 * 1024;

        // A `gitdir:` file and commondir are one line each; they are read to find the walks.
        internal const int MaxPointerBytes = 4 * 1024;

        internal const int MaxConfigBytes = 1024 * 1024;

        private const int BufferSize = 81920;

        private const string GitDirPrefix = "gitdir:";

        private const string RefPrefix = "ref:";

        private static readonly string[] ConfigFileNames = ["config", "config.worktree"];

        // AB#887: the compiler reads these from every folder above each source file
        // (.globalconfig has no root=true stop). Fingerprint only: HostTreeCopy does not copy them.
        private static readonly string[] CompilerAncestorFiles = [".editorconfig", ".globalconfig"];

        private static readonly string[] UnhashedGitDirTops = ["worktrees", "logs", "refs", "objects", "modules", "lfs"];

        private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

        private static readonly FileStreamOptions ReadOptions = new()
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.ReadWrite | FileShare.Delete,
            BufferSize = 0,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
        };

        private static readonly EnumerationOptions OneLevel = new()
        {
            RecurseSubdirectories = false,
            AttributesToSkip = FileAttributes.None,
            IgnoreInaccessible = false,
        };

        private static readonly StringComparison PathComparison =
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        internal int MaxFiles { get; init; } = DefaultMaxFiles;

        internal long MaxBytes { get; init; } = DefaultMaxBytes;

        internal ILinkTargetResolver LinkResolver { get; init; } = new FileSystemLinkTargetResolver();

        public async Task<string> ComputeAsync(string workingDir, CancellationToken ct)
            => (await ComputeWithReasonAsync(workingDir, ct).ConfigureAwait(false)).Value;

        public async Task<WorkingTreeFingerprintResult> ComputeWithReasonAsync(string workingDir, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(workingDir) || !Directory.Exists(workingDir))
            {
                return new(null, null);
            }

            ct.ThrowIfCancellationRequested();
            var budget = new Budget(MaxFiles, MaxBytes);
            try
            {
                var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workingDir));
                return new(await FingerprintAsync(root, budget, LinkResolver, ct).ConfigureAwait(false), null);
            }
            catch (UnverifiableTreeException ex)
            {
                logger.LogWarning("The working tree of {WorkingDir} cannot be verified: {Reason}; resume refused.", workingDir, ex.Message);
                return new(null, ex.OwnerReason);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "The working tree of {WorkingDir} could not be read; resume refused.", workingDir);
                return new(null, null);
            }
        }

        private static async Task<string> FingerprintAsync(string root, Budget budget, ILinkTargetResolver linkResolver, CancellationToken ct)
        {
            // The walk stops one entry past the cap, so an oversized tree is never listed in full.
            if (!WorkingTree.TryEnumerate(root, out var entries, budget.MaxFiles, BuildArtifactDirs.NotFingerprinted))
            {
                throw new UnverifiableTreeException($"working tree has more than {budget.MaxFiles} files");
            }

            var (top, gitDirs) = await FindGitDirsAsync(root, ct).ConfigureAwait(false);
            await RefuseConfigPointersOutsideAsync(root, top, gitDirs, ct).ConfigureAwait(false);

            using var tree = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var file = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
            try
            {
                AppendField(tree, "tree");
                foreach (var entry in entries.OrderBy(e => e.RelativePath, StringComparer.Ordinal))
                {
                    AppendField(tree, entry.RelativePath);
                    if (entry.LinkTarget is { } target)
                    {
                        if (!LinkTargets.StaysInWalkedTree(root, linkResolver.Resolve(Path.Combine(root, entry.RelativePath))))
                        {
                            throw new UnverifiableTreeException($"link {entry.RelativePath} leaves the working tree or points into skipped build output", $"a link in the tree leads outside it ({entry.RelativePath})");
                        }

                        AppendField(tree, "link:" + target);
                    }
                    else
                    {
                        AppendField(tree, await ContentHashAsync(entry.FullPath, file, buffer, budget, ct).ConfigureAwait(false));
                    }
                }

                AppendField(tree, "ancestors");
                foreach (var (relative, path) in AncestorBuildFiles(root))
                {
                    AppendField(tree, "ancestor:" + relative);
                    AppendField(tree, await AncestorContentHashAsync(path, file, buffer, budget, ct).ConfigureAwait(false));
                }

                var headRef = gitDirs.Count > 0 ? await HeadRefAsync(gitDirs[0].Dir, ct).ConfigureAwait(false) : null;
                if (headRef is not null)
                {
                    foreach (var (_, dir) in gitDirs)
                    {
                        await RefuseSymbolicLooseRefAsync(Path.Combine(dir, headRef), ct).ConfigureAwait(false);
                    }
                }

                foreach (var (label, dir) in gitDirs)
                {
                    AppendField(tree, label);
                    AppendField(tree, dir);
                    foreach (var (relative, path) in GitDirFiles(dir, headRef, budget))
                    {
                        AppendField(tree, relative);
                        AppendField(tree, await ContentHashAsync(path, file, buffer, budget, ct).ConfigureAwait(false));
                    }
                }

                return Convert.ToHexString(tree.GetHashAndReset());
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        // Every path the repo config points git at must be one the fingerprint hashes, so it
        // cannot change unseen. Resolved as git resolves it: `~/` is the user profile; a
        // relative core.hooksPath, attributesFile or excludesFile is relative to the worktree
        // (where the .git was found, and core.worktree too when set, relative to the git
        // dir); a relative include path is relative to the including file's directory. Every
        // occurrence is checked, whatever an includeIf condition says. An included file
        // inside the hashed set is read too and its pointers checked the same way; an include
        // in it fails rather than being followed.
        private static async Task RefuseConfigPointersOutsideAsync(string root, string top, IReadOnlyList<(string Label, string Dir)> gitDirs, CancellationToken ct)
        {
            var entries = new List<(GitConfigFile.Entry Entry, string ConfigDir, string IncludedFrom)>();
            foreach (var (_, dir) in gitDirs)
            {
                foreach (var name in ConfigFileNames)
                {
                    var path = Path.Combine(dir, name);
                    if (await ReadConfigEntriesAsync(path, ct).ConfigureAwait(false) is { } parsed)
                    {
                        entries.AddRange(parsed.Select(e => (e, dir, (string)null)));
                    }
                }
            }

            foreach (var (entry, configDir, _) in entries.Where(e => IsInclude(e.Entry)).ToList())
            {
                foreach (var target in CheckedTargets(entry, [configDir], isDirectory: false, root, gitDirs))
                {
                    if (await ReadConfigEntriesAsync(target, ct).ConfigureAwait(false) is { } included)
                    {
                        entries.AddRange(included.Select(e => (e, Path.GetDirectoryName(target), target)));
                    }
                }
            }

            var worktrees = new List<string> { top };
            worktrees.AddRange(entries
                .Where(e => IsCoreKey(e.Entry, "worktree") && !string.IsNullOrEmpty(e.Entry.Value))
                .Select(e => Resolve(gitDirs[0].Dir, e.Entry.Value)));
            foreach (var (entry, _, includedFrom) in entries)
            {
                if (IsInclude(entry))
                {
                    if (includedFrom is not null)
                    {
                        throw new UnverifiableTreeException(
                            $"{includedFrom} includes another config",
                            $"git config includes a file from an included one ({DisplayName(entry)} -> {entry.Value} in {includedFrom})");
                    }

                    continue;
                }

                var isDirectory = IsCoreKey(entry, "hookspath");
                if (isDirectory || IsCoreKey(entry, "attributesfile") || IsCoreKey(entry, "excludesfile"))
                {
                    _ = CheckedTargets(entry, worktrees, isDirectory, root, gitDirs);
                }
            }
        }

        // The entry's resolved targets, each one checked to be in the hashed set.
        private static List<string> CheckedTargets(GitConfigFile.Entry entry, IReadOnlyList<string> bases, bool isDirectory, string root, IReadOnlyList<(string Label, string Dir)> gitDirs)
        {
            var targets = ConfigPathCandidates(entry, bases);
            var outside = targets.Find(t => !IsHashed(t, isDirectory, root, gitDirs));
            return outside is null
                ? targets
                : throw new UnverifiableTreeException($"{DisplayName(entry)} points at {outside}, outside what the fingerprint hashes", PointerReason(entry));
        }

        // Null when the file is absent.
        private static async Task<IReadOnlyList<GitConfigFile.Entry>> ReadConfigEntriesAsync(string path, CancellationToken ct)
        {
            var text = await ReadConfigAsync(path, ct).ConfigureAwait(false);
            if (text is null)
            {
                return null;
            }

            return GitConfigFile.TryParse(text, out var parsed)
                ? parsed
                : throw new UnverifiableTreeException($"{path} cannot be parsed", $"git config cannot be read the way git reads it ({path})");
        }

        private static bool IsInclude(GitConfigFile.Entry entry)
            => IsKey(entry, "path") && ((IsSection(entry, "include") && entry.Subsection is null) || IsSection(entry, "includeif"));

        private static bool IsCoreKey(GitConfigFile.Entry entry, string key)
            => IsSection(entry, "core") && entry.Subsection is null && IsKey(entry, key);

        private static bool IsSection(GitConfigFile.Entry entry, string section) => string.Equals(entry.Section, section, StringComparison.Ordinal);

        private static bool IsKey(GitConfigFile.Entry entry, string key) => string.Equals(entry.Key, key, StringComparison.Ordinal);

        // The key as git's documentation spells it, for the owner.
        private static string DisplayName(GitConfigFile.Entry entry) => entry switch
        {
            _ when IsCoreKey(entry, "hookspath") => "core.hooksPath",
            _ when IsCoreKey(entry, "attributesfile") => "core.attributesFile",
            _ when IsCoreKey(entry, "excludesfile") => "core.excludesFile",
            _ when IsSection(entry, "includeif") => entry.Subsection is null ? "includeIf.path" : $"includeIf.{entry.Subsection}.path",
            _ => $"{entry.Section}.{entry.Key}",
        };

        private static string PointerReason(GitConfigFile.Entry entry)
            => $"git config points git outside the checked files ({DisplayName(entry)} -> {entry.Value})";

        // As Git for Windows expands `~`: %HOME% when set, else %USERPROFILE%. Elsewhere
        // the user profile is $HOME too.
        private static string HomeDirectory()
            => Environment.GetEnvironmentVariable("HOME") is { Length: > 0 } home ? home
                : Environment.GetEnvironmentVariable("USERPROFILE") is { Length: > 0 } profile ? profile
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        private static List<string> ConfigPathCandidates(GitConfigFile.Entry entry, IReadOnlyList<string> bases)
        {
            var value = entry.Value;
            if (string.IsNullOrEmpty(value))
            {
                throw new UnverifiableTreeException($"{DisplayName(entry)} is set without a path", PointerReason(entry));
            }

            if (value == "~" || value.StartsWith("~/", StringComparison.Ordinal))
            {
                var profile = HomeDirectory();
                return string.IsNullOrEmpty(profile)
                    ? throw new UnverifiableTreeException($"{DisplayName(entry)} names the home directory, which is unknown here", PointerReason(entry))
                    : [Resolve(profile, value.Length > 2 ? value[2..] : ".", PointerReason(entry))];
            }

            return value[0] == '~' || value.StartsWith("%(prefix)", StringComparison.Ordinal)
                ? throw new UnverifiableTreeException($"{DisplayName(entry)} names a path this cannot resolve: {value}", PointerReason(entry))
                : bases.Select(b => Resolve(b, value, PointerReason(entry))).ToList();
        }

        // Lexically: the walked tree (no BuildArtifactDirs directory on the way: the wider set,
        // so a pointer into build/ or dist/ still refuses as it did), or a git dir outside
        // the parts GitDirFiles leaves out (taken coarsely: anything under worktrees, logs,
        // refs, objects, modules or lfs, any objects directory, FETCH_HEAD).
        private static bool IsHashed(string path, bool isDirectory, string root, IReadOnlyList<(string Label, string Dir)> gitDirs)
        {
            if (TryDirectoriesUnder(path, isDirectory, root, out var walked) && !Array.Exists(walked, BuildArtifactDirs.Names.Contains))
            {
                return true;
            }

            foreach (var (_, dir) in gitDirs)
            {
                if (TryDirectoriesUnder(path, isDirectory, dir, out var inGitDir)
                    && !(inGitDir.Length > 0 && Array.Exists(UnhashedGitDirTops, t => Is(inGitDir[0], t)))
                    && !Array.Exists(inGitDir, d => Is(d, "objects"))
                    && !(!isDirectory && inGitDir.Length == 0 && Is(Path.GetFileName(path), "FETCH_HEAD")))
                {
                    return true;
                }
            }

            return false;
        }

        // The directories between dir and path (all of path's segments when path is a
        // directory). False when path is not under dir, or, on Windows, when a segment could
        // name another entry: an 8.3 short name (NODE_M~1) or an alternate stream.
        private static bool TryDirectoriesUnder(string path, bool isDirectory, string dir, out string[] directories)
        {
            directories = [];
            if (!LinkTargets.IsSameOrUnder(path, dir))
            {
                return false;
            }

            if (string.Equals(path, dir, PathComparison))
            {
                return true;
            }

            var segments = Path.GetRelativePath(dir, path).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (OperatingSystem.IsWindows() && Array.Exists(segments, IsAmbiguousOnWindows))
            {
                return false;
            }

            directories = isDirectory ? segments : segments[..^1];
            return true;
        }

        private static bool IsAmbiguousOnWindows(string segment)
        {
            var tilde = segment.IndexOf('~', StringComparison.Ordinal);
            return segment.Contains(':', StringComparison.Ordinal)
                || (tilde >= 0 && tilde + 1 < segment.Length && char.IsAsciiDigit(segment[tilde + 1]));
        }

        // Null when the file is absent. Strict UTF-8: a path git reads as raw bytes must not
        // decode to a different one here.
        private static async Task<string> ReadConfigAsync(string path, CancellationToken ct)
        {
            byte[] bytes;
            try
            {
                bytes = await ReadBoundedAsync(path, MaxConfigBytes, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return null;
            }

            // git ends a quoted subsection at a NUL (`[core "hookspath\0"]` is core.hooksPath
            // to it), where this reader would not; no config git reads here may hold one.
            if (Array.IndexOf(bytes, (byte)0) >= 0)
            {
                throw new UnverifiableTreeException($"{path} holds a NUL byte", $"git config cannot be read the way git reads it ({path})");
            }

            try
            {
                return StrictUtf8.GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                throw new UnverifiableTreeException($"{path} is not valid UTF-8", $"git config cannot be read the way git reads it ({path})");
            }
        }

        // Each hashed file spends one of the file budget, and its length must fit the byte
        // budget before it is read; what is actually read is charged as it streams, so a
        // file that grows mid-read still stops at the cap.
        private static async Task<string> ContentHashAsync(string path, IncrementalHash hash, byte[] buffer, Budget budget, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            FileStream stream;
            try
            {
                stream = new FileStream(path, ReadOptions);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                budget.SpendFile(0);
                return "absent";
            }

            await using (stream.ConfigureAwait(false))
            {
                return await StreamHashAsync(stream, hash, buffer, budget, ct).ConfigureAwait(false);
            }
        }

        // A missing ancestor build file is "absent" and spends no budget; one that exists but
        // cannot be opened or read (a denied read, a sharing violation, a folder by that name)
        // fails with its path in owner words.
        private static async Task<string> AncestorContentHashAsync(string path, IncrementalHash hash, byte[] buffer, Budget budget, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            FileStream stream;
            try
            {
                stream = new FileStream(path, ReadOptions);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return "absent";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new UnverifiableTreeException($"{path} cannot be read: {ex.Message}", AncestorReason(path));
            }

            await using (stream.ConfigureAwait(false))
            {
                try
                {
                    return await StreamHashAsync(stream, hash, buffer, budget, ct).ConfigureAwait(false);
                }
                catch (IOException ex)
                {
                    throw new UnverifiableTreeException($"{path} cannot be read: {ex.Message}", AncestorReason(path));
                }
            }
        }

        private static string AncestorReason(string path) => $"a build file above the working dir cannot be read ({path})";

        private static async Task<string> StreamHashAsync(FileStream stream, IncrementalHash hash, byte[] buffer, Budget budget, CancellationToken ct)
        {
            budget.SpendFile(stream.Length);
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(0, BufferSize), ct).ConfigureAwait(false)) > 0)
            {
                budget.SpendBytes(read);
                hash.AppendData(buffer, 0, read);
            }

            return Convert.ToHexString(hash.GetHashAndReset());
        }

        // Every ancestor of root, nearest first, up to and including the volume root, with each
        // AncestorFiles name directly in it, in ordinal order. Relative is the up-path from root.
        private static IEnumerable<(string Relative, string Path)> AncestorBuildFiles(string root)
        {
            var names = HostTreeCopy.AncestorFiles.Concat(CompilerAncestorFiles).Order(StringComparer.Ordinal).ToList();
            var up = string.Empty;
            for (var dir = Path.GetDirectoryName(root); dir is not null; dir = Path.GetDirectoryName(dir))
            {
                up += "../";
                foreach (var name in names)
                {
                    yield return (up + name, Path.Combine(dir, name));
                }
            }
        }

        // Found as git would, without running it: the nearest .git directory or `gitdir:`
        // file at or above the working dir, then its commondir if it names another dir.
        // Empty when there is none. A pointer that cannot be read or parsed throws. Top is the
        // directory the .git was found in (the worktree, unless core.worktree moves it).
        private static async Task<(string Top, IReadOnlyList<(string Label, string Dir)> Dirs)> FindGitDirsAsync(string root, CancellationToken ct)
        {
            string gitDir = null;
            string top = null;
            for (var dir = root; dir is not null && gitDir is null; dir = Path.GetDirectoryName(dir))
            {
                var dotGit = Path.Combine(dir, ".git");
                if (Directory.Exists(dotGit))
                {
                    gitDir = dotGit;
                }
                else if (File.Exists(dotGit))
                {
                    var pointer = (await ReadPointerAsync(dotGit, ct).ConfigureAwait(false)).Trim();
                    gitDir = pointer.StartsWith(GitDirPrefix, StringComparison.Ordinal)
                        ? Resolve(dir, pointer[GitDirPrefix.Length..].Trim())
                        : throw new UnverifiableTreeException($"{dotGit} is not a gitdir file");
                }

                top = dir;
            }

            if (gitDir is null)
            {
                return (null, []);
            }

            var commonDirFile = Path.Combine(gitDir, "commondir");
            if (!File.Exists(commonDirFile))
            {
                return (top, [("git", gitDir)]);
            }

            var commonDir = Resolve(gitDir, (await ReadPointerAsync(commonDirFile, ct).ConfigureAwait(false)).Trim());
            return string.Equals(commonDir, gitDir, PathComparison)
                ? (top, [("git", gitDir)])
                : (top, [("git", gitDir), ("gitcommon", commonDir)]);
        }

        // The ref HEAD names, or null when HEAD is detached. Read only to pick which ref files
        // to hash (HEAD itself is hashed with the rest): an unreadable HEAD, or one that is
        // neither a commit id nor a plain `ref: refs/...` name, throws.
        private static async Task<string> HeadRefAsync(string gitDir, CancellationToken ct)
        {
            var head = (await ReadPointerAsync(Path.Combine(gitDir, "HEAD"), ct).ConfigureAwait(false)).Trim();
            if (head.StartsWith(RefPrefix, StringComparison.Ordinal))
            {
                var name = head[RefPrefix.Length..].Trim();
                var plain = name.StartsWith("refs/", StringComparison.Ordinal)
                    && !name.Contains('\\', StringComparison.Ordinal)
                    && Array.TrueForAll(name.Split('/'), segment => segment.Length > 0 && segment is not "." and not "..");
                return plain ? name : throw new UnverifiableTreeException($"HEAD names an invalid ref: {name}");
            }

            return IsObjectId(head)
                ? null
                : throw new UnverifiableTreeException("HEAD is neither a ref nor a commit id");
        }

        // Only HEAD's own branch file is hashed, so it must hold a commit id: a symref there
        // (`ref: refs/heads/other`) would resolve through a branch the walk skips. Chains are
        // never followed. An absent loose file is fine; packed-refs is hashed whole.
        private static async Task RefuseSymbolicLooseRefAsync(string path, CancellationToken ct)
        {
            if (!File.Exists(path))
            {
                return;
            }

            var content = await ReadPointerAsync(path, ct).ConfigureAwait(false);
            var id = content.EndsWith('\n') ? content[..^1] : content;
            if (!IsObjectId(id))
            {
                throw new UnverifiableTreeException($"the ref HEAD names is not a commit id: {path}");
            }
        }

        private static bool IsObjectId(string value) => value.Length is 40 or 64 && value.All(Uri.IsHexDigit);

        // Every file under a git dir in ordinal order of the relative path, except state that
        // does not change what this worktree resolves, builds or commits:
        //   - worktrees/: other worktrees' own HEAD, index and reflogs (this worktree's entry
        //     is its git dir, walked on its own);
        //   - logs/: reflogs;
        //   - loose refs/heads/ files other than the branch HEAD names (none when detached):
        //     another worktree's branch; packed-refs is hashed whole, so a gc or pack-refs
        //     rewriting it is drift;
        //   - FETCH_HEAD and loose refs/remotes/ (unless HEAD names a remote ref);
        //   - any object store (objects/ beside a HEAD, as in modules/<name>/, or lfs/objects/):
        //     content-addressed, and never one under refs/, where it would be a branch.
        // Directories spend the entry budget too. Any reparse point that is walked fails.
        private static List<(string Relative, string Path)> GitDirFiles(string gitDir, string headRef, Budget budget)
        {
            var files = new List<(string Relative, string Path)>();
            var pending = new Stack<(DirectoryInfo Dir, string Prefix)>();
            var top = new DirectoryInfo(gitDir);
            RefuseReparsePoint(top, gitDir);
            pending.Push((top, string.Empty));
            while (pending.Count > 0)
            {
                var (current, prefix) = pending.Pop();
                foreach (var info in current.EnumerateFileSystemInfos("*", OneLevel))
                {
                    if (IsOutOfScope(info, current, prefix, headRef))
                    {
                        continue;
                    }

                    var relative = prefix.Length == 0 ? info.Name : prefix + "/" + info.Name;
                    RefuseReparsePoint(info, relative);
                    if (info is DirectoryInfo dir)
                    {
                        budget.SpendEntry();
                        pending.Push((dir, relative));
                    }
                    else
                    {
                        files.Add((relative, info.FullName));
                    }
                }
            }

            files.Sort((a, b) => string.CompareOrdinal(a.Relative, b.Relative));
            return files;
        }

        private static bool IsOutOfScope(FileSystemInfo info, DirectoryInfo parent, string prefix, string headRef)
        {
            if (Is(prefix, "refs/heads") || prefix.StartsWith("refs/heads/", PathComparison))
            {
                var relative = prefix + "/" + info.Name;
                return headRef is null || (info is DirectoryInfo
                    ? !headRef.StartsWith(relative + "/", PathComparison)
                    : !Is(relative, headRef));
            }

            if (info is not DirectoryInfo)
            {
                return prefix.Length == 0 && Is(info.Name, "FETCH_HEAD");
            }

            if (prefix.Length == 0 && (Is(info.Name, "worktrees") || Is(info.Name, "logs")))
            {
                return true;
            }

            if (headRef?.StartsWith("refs/remotes/", StringComparison.Ordinal) != true && Is(prefix, "refs") && Is(info.Name, "remotes"))
            {
                return true;
            }

            return Is(info.Name, "objects")
                && !Array.Exists(prefix.Split('/'), segment => Is(segment, "refs"))
                && (File.Exists(Path.Combine(parent.FullName, "HEAD"))
                    || (Is(parent.Name, "lfs") && parent.Parent is { } owner && File.Exists(Path.Combine(owner.FullName, "HEAD"))));
        }

        private static bool Is(string name, string expected) => string.Equals(name, expected, PathComparison);

        private static void RefuseReparsePoint(FileSystemInfo info, string name)
        {
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw new UnverifiableTreeException($"the git dir holds a link or reparse point at {name}", $"a link in the git dir leads outside it ({name})");
            }
        }

        private static async Task<string> ReadPointerAsync(string path, CancellationToken ct)
            => Encoding.UTF8.GetString(await ReadBoundedAsync(path, MaxPointerBytes, ct).ConfigureAwait(false));

        private static async Task<byte[]> ReadBoundedAsync(string path, int maxBytes, CancellationToken ct)
        {
            var stream = new FileStream(path, ReadOptions);
            await using (stream.ConfigureAwait(false))
            {
                var bytes = ArrayPool<byte>.Shared.Rent(maxBytes + 1);
                try
                {
                    var total = 0;
                    int read;
                    while (total <= maxBytes && (read = await stream.ReadAsync(bytes.AsMemory(total, maxBytes + 1 - total), ct).ConfigureAwait(false)) > 0)
                    {
                        total += read;
                    }

                    return total > maxBytes
                        ? throw new UnverifiableTreeException($"{path} is larger than {maxBytes} bytes")
                        : bytes.AsSpan(0, total).ToArray();
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(bytes);
                }
            }
        }

        private static string Resolve(string baseDir, string path, string ownerReason = null)
        {
            if (path.Length == 0 || path.Contains('\0', StringComparison.Ordinal))
            {
                throw new UnverifiableTreeException($"an empty or invalid git path under {baseDir}", ownerReason);
            }

            try
            {
                return Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(baseDir, path)));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw new UnverifiableTreeException($"an invalid git path under {baseDir}", ownerReason);
            }
        }

        // NUL ends each field: no path, link target or marker can contain it, so two trees
        // never feed the hash the same bytes.
        private static void AppendField(IncrementalHash hash, string value)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(value));
            hash.AppendData([0]);
        }

        private sealed class Budget(int maxFiles, long maxBytes)
        {
            private int _entries;
            private long _bytes;

            public int MaxFiles => maxFiles;

            public void SpendEntry()
            {
                if (++_entries > maxFiles)
                {
                    throw new UnverifiableTreeException($"working tree has more than {maxFiles} files");
                }
            }

            public void SpendFile(long length)
            {
                SpendEntry();
                if (_bytes + length > maxBytes)
                {
                    throw new UnverifiableTreeException($"working tree has more than {maxBytes / (1024 * 1024)} MB of content");
                }
            }

            public void SpendBytes(int read)
            {
                _bytes += read;
                if (_bytes > maxBytes)
                {
                    throw new UnverifiableTreeException($"working tree has more than {maxBytes / (1024 * 1024)} MB of content");
                }
            }
        }

        // OwnerReason: the cause in owner words, when the owner can fix it (a git config
        // pointer, a link); null for size and read failures.
        private sealed class UnverifiableTreeException(string message, string ownerReason = null) : Exception(message)
        {
            public string OwnerReason => ownerReason;
        }
    }
}
