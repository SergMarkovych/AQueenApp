using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AQueen.Types.Ids;

// Minimal Crockford-Base32 ULID. 26 chars: 10 timestamp + 16 random.
// Sufficient for v1 — time-sortable, monotonic-per-millisecond not guaranteed
// (acceptable since ledger.stepNumber gives strict ordering inside a run).
[JsonConverter(typeof(UlidJsonConverter))]
public readonly record struct Ulid(string Value)
{
    public const int Length = 26;

    // Crockford Base32 alphabet: no I, L, O, U.
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    public static Ulid Empty { get; } = new(new string('0', Length));

    public override string ToString() => Value;

    public static Ulid New() => New(DateTimeOffset.UtcNow);

    public static Ulid New(DateTimeOffset timestamp)
    {
        var ms = timestamp.ToUnixTimeMilliseconds();
        Span<byte> random = stackalloc byte[10];
        RandomNumberGenerator.Fill(random);
        return new Ulid(Encode(ms, random));
    }

    public static Ulid Parse(string s)
    {
        ArgumentNullException.ThrowIfNull(s);
        if (s.Length != Length)
        {
            throw new FormatException($"ULID must be {Length} characters; got {s.Length}.");
        }
        for (var i = 0; i < s.Length; i++)
        {
            if (Alphabet.IndexOf(char.ToUpperInvariant(s[i])) < 0)
            {
                throw new FormatException(
                    $"Invalid Crockford Base32 character at position {i}: '{s[i]}'.");
            }
        }
        return new Ulid(s.ToUpperInvariant());
    }

    public static bool TryParse(string s, out Ulid ulid)
    {
        if (s is null || s.Length != Length)
        {
            ulid = default;
            return false;
        }
        for (var i = 0; i < s.Length; i++)
        {
            if (Alphabet.IndexOf(char.ToUpperInvariant(s[i])) < 0)
            {
                ulid = default;
                return false;
            }
        }
        ulid = new Ulid(s.ToUpperInvariant());
        return true;
    }

    private static string Encode(long timestampMs, ReadOnlySpan<byte> random)
    {
        Span<char> output = stackalloc char[Length];

        // 48-bit timestamp -> 10 Base32 chars (top 2 bits always zero by construction).
        var ts = (ulong)timestampMs;
        for (var i = 9; i >= 0; i--)
        {
            output[i] = Alphabet[(int)(ts & 0x1F)];
            ts >>= 5;
        }

        // 80-bit random as two independent 40-bit halves of 8 chars each.
        EncodeFortyBits(random[..5], output[10..18]);
        EncodeFortyBits(random[5..10], output[18..26]);

        return new string(output);
    }

    private static void EncodeFortyBits(ReadOnlySpan<byte> bytes, Span<char> output)
    {
        var val = ((ulong)bytes[0] << 32)
                | ((ulong)bytes[1] << 24)
                | ((ulong)bytes[2] << 16)
                | ((ulong)bytes[3] << 8)
                | bytes[4];
        for (var i = 7; i >= 0; i--)
        {
            output[i] = Alphabet[(int)(val & 0x1F)];
            val >>= 5;
        }
    }
}

public sealed class UlidJsonConverter : JsonConverter<Ulid>
{
    public override Ulid Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var s = reader.GetString() ?? throw new JsonException("ULID cannot be null.");
        // A System.Text.Json converter signals a parse failure with JsonException; the
        // JSONL readers' torn-final-line tolerance catches that exact type, so a raw
        // FormatException escaping here would turn a skippable truncated tail into a
        // hard read failure (dead memory layer / unresumable run).
        try
        {
            return Ulid.Parse(s);
        }
        catch (FormatException ex)
        {
            throw new JsonException($"Invalid ULID: '{s}'.", ex);
        }
    }

    public override void Write(Utf8JsonWriter writer, Ulid value, JsonSerializerOptions options)
        => writer.WriteStringValue(value.Value);
}
