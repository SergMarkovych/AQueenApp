using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using AQueen.App.Engine.ModelGateway;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // ADR-0024 D3: the host-only secret store. DPAPI CurrentUser scope, in a file whose
    // directory and file ACLs grant the current user only. Every test uses its own temp
    // directory and its own secret name, never the owner's real store.
    [TestClass]
    [SupportedOSPlatform("windows")]
    public class DpapiHostSecretStoreTests
    {
        private const string Name = "AQUEEN_TEST_STORE_SECRET";

        private string _directory;

        [TestInitialize]
        public void Setup()
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("DPAPI is Windows-only.");
            }

            _directory = Path.Combine(Path.GetTempPath(), $"aqueen-store-{Guid.NewGuid():N}", "secrets");
        }

        [TestCleanup]
        public void Cleanup()
        {
            if (_directory is null)
            {
                return;
            }

            try { Directory.Delete(Path.GetDirectoryName(_directory), recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        public async Task WrittenSecret_ReadsBackUnchanged()
        {
            // Setup
            var store = new DpapiHostSecretStore(_directory);

            // Retrieve
            await store.WriteAsync(Name, "the-ledger-key-value", CancellationToken.None).ConfigureAwait(false);

            // Capture
            var value = await new DpapiHostSecretStore(_directory).ReadAsync(Name, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual("the-ledger-key-value", value);
        }

        [TestMethod]
        public async Task TheFileOnDisk_IsNotThePlaintext()
        {
            // Setup
            var store = new DpapiHostSecretStore(_directory);

            // Retrieve
            await store.WriteAsync(Name, "plaintext-marker-7f3a", CancellationToken.None).ConfigureAwait(false);

            // Capture
            var onDisk = await File.ReadAllBytesAsync(Directory.GetFiles(_directory).Single()).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(System.Text.Encoding.UTF8.GetString(onDisk).Contains("plaintext-marker-7f3a", StringComparison.Ordinal));
        }

        [TestMethod]
        public async Task AMissingSecret_ReadsAsNull_AndIsNotContained()
        {
            // Setup
            var store = new DpapiHostSecretStore(_directory);

            // Capture
            var value = await store.ReadAsync(Name, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.IsNull(value);
            Assert.IsFalse(store.Contains(Name));
        }

        [TestMethod]
        public async Task AWrite_OverwritesThePreviousValue()
        {
            // Setup
            var store = new DpapiHostSecretStore(_directory);
            await store.WriteAsync(Name, "first", CancellationToken.None).ConfigureAwait(false);

            // Retrieve
            await store.WriteAsync(Name, "second", CancellationToken.None).ConfigureAwait(false);

            // Capture
            var value = await store.ReadAsync(Name, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual("second", value);
            Assert.AreEqual(1, Directory.GetFiles(_directory).Length, "No temp file is left behind.");
        }

        [TestMethod]
        public async Task TheDirectoryAndFile_GrantTheCurrentUserOnly_WithInheritanceCut()
        {
            // Setup
            var store = new DpapiHostSecretStore(_directory);
            using var identity = WindowsIdentity.GetCurrent();
            var me = identity.User;

            // Retrieve
            await store.WriteAsync(Name, "acl-check", CancellationToken.None).ConfigureAwait(false);

            // Capture
            var directoryAcl = new DirectoryInfo(_directory).GetAccessControl();
            var fileAcl = new FileInfo(Directory.GetFiles(_directory).Single()).GetAccessControl();

            // Assert
            foreach (var acl in new FileSystemSecurity[] { directoryAcl, fileAcl })
            {
                Assert.IsTrue(acl.AreAccessRulesProtected, "Inherited ACEs (Authenticated Users, Users) must not apply.");
                var rules = acl.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
                    .Cast<FileSystemAccessRule>()
                    .ToList();
                Assert.IsTrue(rules.Count > 0);
                Assert.IsTrue(rules.All(rule => rule.AccessControlType == AccessControlType.Allow && me.Equals(rule.IdentityReference)),
                    $"Only {me} may hold an ACE; found: {string.Join(", ", rules.Select(rule => rule.IdentityReference.Value))}");
            }
        }

        [TestMethod]
        public async Task ABlobCopiedUnderAnotherName_DoesNotDecrypt()
        {
            // Setup
            var store = new DpapiHostSecretStore(_directory);
            await store.WriteAsync(Name, "bound-to-its-name", CancellationToken.None).ConfigureAwait(false);
            var source = Directory.GetFiles(_directory).Single();
            File.Copy(source, Path.Combine(_directory, "AQUEEN_TEST_OTHER_SECRET" + Path.GetExtension(source)));

            // Capture
            var thrown = await Assert.ThrowsAsync<CryptographicException>(
                () => store.ReadAsync("AQUEEN_TEST_OTHER_SECRET", CancellationToken.None)).ConfigureAwait(false);

            // Assert
            Assert.IsNotNull(thrown);
        }

        [TestMethod]
        public async Task Remove_DeletesTheSecret()
        {
            // Setup
            var store = new DpapiHostSecretStore(_directory);
            await store.WriteAsync(Name, "to-remove", CancellationToken.None).ConfigureAwait(false);

            // Retrieve
            await store.RemoveAsync(Name, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(store.Contains(Name));
            Assert.IsNull(await store.ReadAsync(Name, CancellationToken.None).ConfigureAwait(false));
        }

        [TestMethod]
        [DataRow("..\\escape")]
        [DataRow("a/b")]
        [DataRow("with space")]
        [DataRow("")]
        public async Task ANameThatIsNotAPlainIdentifier_IsRejected(string name)
        {
            // Setup
            var store = new DpapiHostSecretStore(_directory);

            // Capture
            var thrown = await Assert.ThrowsAsync<ArgumentException>(
                () => store.WriteAsync(name, "v", CancellationToken.None)).ConfigureAwait(false);

            // Assert
            Assert.IsNotNull(thrown);
        }

        // AB#862: create-if-absent never replaces an existing entry.
        [TestMethod]
        public async Task CreateAsync_WritesOnlyWhenAbsent()
        {
            // Setup
            var store = new DpapiHostSecretStore(_directory);

            // Retrieve
            var created = await store.CreateAsync(Name, "first", CancellationToken.None).ConfigureAwait(false);
            var again = await store.CreateAsync(Name, "second", CancellationToken.None).ConfigureAwait(false);

            // Capture
            var value = await store.ReadAsync(Name, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(created);
            Assert.IsFalse(again);
            Assert.AreEqual("first", value);
            Assert.AreEqual(1, Directory.GetFiles(_directory).Length, "no temp file is left behind");
        }

        [TestMethod]
        public void ARelativeDirectory_IsRejected()
        {
            // Capture
            var thrown = Assert.ThrowsExactly<ArgumentException>(() => new DpapiHostSecretStore("relative/secrets"));

            // Assert
            StringAssert.Contains(thrown.Message, "absolute");
        }

        [TestMethod]
        public void TheDefaultDirectory_IsUnderLocalAppData()
        {
            // Capture — the production default; in this test process DefaultDirectory is the
            // temp root (TestSecretRoot, AB#862).
            var directory = DpapiHostSecretStore.RealDefaultDirectory;

            // Assert
            StringAssert.StartsWith(directory, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
            StringAssert.EndsWith(directory, Path.Combine("AQueen", "secrets"));
        }
    }
}
