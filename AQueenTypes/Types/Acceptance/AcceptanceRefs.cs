using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AQueen.Types.Contracts;
using AQueen.Types.Serialization;

namespace AQueen.Types.Acceptance;

// Content-address helper (seed of AB#753's content-addressed store). Produces
// "sha256:<lowercase-hex>" refs matching the schema pattern ^sha256:[a-f0-9]{64}$.
// ContractRef hashes the frozen contract (TDD-for-agents: criteria fixed before
// execution); EvidenceRef hashes the bundle; ContentRef hashes raw artifact bytes.
// The hash is over the repo-canonical System.Text.Json serialization (same options
// as LedgerEntryHash) — stable for a given input, not a cross-language canonical
// form. A full blob store is deferred to AB#753.
public static class AcceptanceRefs
{
    public static string ContractRef(ExecutionContract contract)
    {
        ArgumentNullException.ThrowIfNull(contract);
        return Sha256Ref(JsonSerializer.SerializeToUtf8Bytes(contract, AQueenJson.Options));
    }

    public static string EvidenceRef(EvidenceBundle bundle)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        return Sha256Ref(JsonSerializer.SerializeToUtf8Bytes(bundle, AQueenJson.Options));
    }

    public static string ContentRef(ReadOnlySpan<byte> content)
        => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(content));

    public static string ContentRef(string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        return ContentRef(Encoding.UTF8.GetBytes(content));
    }

    private static string Sha256Ref(byte[] bytes)
        => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes));
}
