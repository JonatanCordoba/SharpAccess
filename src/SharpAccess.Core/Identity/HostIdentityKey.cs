using System.Buffers.Binary;
using System.Text;

namespace SharpAccess.Identity;

// A typed identity in one realm, scope and account lifetime. Possession conveys no authority.
internal sealed class HostIdentityKey : IEquatable<HostIdentityKey>
{
    private const int MaximumSize = 310;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly byte[] bytes;

    // Snapshot bounded input before interpreting it so validation and equality use the same bytes.
    private HostIdentityKey(ReadOnlySpan<byte> source, bool permanentNonReuse)
    {
        if (source.Length is < 23 or > MaximumSize)
        {
            throw new ArgumentException("Invalid host identity size.");
        }

        bytes = source.ToArray();
        Validate(bytes, permanentNonReuse);
        HasIncarnation = !permanentNonReuse;
    }

    // Expose the validated lifetime policy without leaking a writable view of the encoding.
    internal bool HasIncarnation { get; }

    // Accept only the four exact runtime types. A missing incarnation requires independent host policy.
    internal static HostIdentityKey Create(Guid realm, Guid? tenant, object identifier, Guid? incarnation,
        bool permanentNonReuse = false)
    {
        Span<byte> buffer = stackalloc byte[MaximumSize];
        buffer[0] = 1;
        realm.TryWriteBytes(buffer[1..], bigEndian: true, out _);
        buffer[17] = tenant.HasValue ? (byte)1 : (byte)0;
        int offset = 18;
        if (tenant is Guid scope)
        {
            scope.TryWriteBytes(buffer[offset..], bigEndian: true, out _);
            offset += 16;
        }

        int length = WriteIdentifier(identifier, buffer[offset..]);
        int end = offset + 3 + length;
        buffer[end++] = incarnation.HasValue ? (byte)1 : (byte)0;
        if (incarnation is Guid lifetime)
        {
            lifetime.TryWriteBytes(buffer[end..], bigEndian: true, out _);
            end += 16;
        }

        return new HostIdentityKey(buffer[..end], permanentNonReuse);
    }

    // Write a type, byte count and payload into a buffer with space reserved for the final UUID.
    private static int WriteIdentifier(object identifier, Span<byte> target)
    {
        Span<byte> payload = target.Slice(3, 256);
        int length;
        switch (identifier)
        {
            case Guid id:
                target[0] = 1;
                id.TryWriteBytes(payload, bigEndian: true, out _);
                length = 16;
                break;
            case int number:
                target[0] = 2;
                BinaryPrimitives.WriteInt32BigEndian(payload, number);
                length = 4;
                break;
            case long number:
                target[0] = 3;
                BinaryPrimitives.WriteInt64BigEndian(payload, number);
                length = 8;
                break;
            case string text when text.Length is >= 1 and <= 256:
                target[0] = 4;
                length = StrictUtf8.GetBytes(text, payload);
                break;
            default:
                throw new ArgumentException("Unsupported host identifier.");
        }

        BinaryPrimitives.WriteUInt16BigEndian(target[1..], (ushort)length);
        return length;
    }

    // Parse exactly one version 01 key, requiring the lifetime mode selected outside the wire data.
    internal static HostIdentityKey Decode(ReadOnlySpan<byte> source, bool permanentNonReuse = false)
        => new(source, permanentNonReuse);

    // Validate the realm and optional tenant before reading the type and byte length.
    private static int ReadHeader(ReadOnlySpan<byte> source)
    {
        if (source[0] != 1 || source[17] > 1 || new Guid(source.Slice(1, 16)) == Guid.Empty)
        {
            throw new ArgumentException("Invalid host identity header.");
        }

        int offset = 18;
        if (source[17] == 1)
        {
            if (source.Length < 39 || new Guid(source.Slice(18, 16)) == Guid.Empty)
            {
                throw new ArgumentException("Invalid tenant identity.");
            }

            offset += 16;
        }

        return offset;
    }

    // Match the complete lifetime suffix to the external policy before slicing the typed payload.
    private static void Validate(ReadOnlySpan<byte> source, bool permanentNonReuse)
    {
        int offset = ReadHeader(source);
        int length = BinaryPrimitives.ReadUInt16BigEndian(source[(offset + 1)..]);
        int end = offset + 3 + length;
        int suffix = permanentNonReuse ? 1 : 17;
        if (end + suffix != source.Length || source[end] != (permanentNonReuse ? 0 : 1))
        {
            throw new ArgumentException("Invalid lifetime mode or length.");
        }

        if (!permanentNonReuse && new Guid(source[(end + 1)..]) == Guid.Empty)
        {
            throw new ArgumentException("Missing account incarnation.");
        }

        ValidatePayload(source[offset], source.Slice(offset + 3, length));
    }

    // Enforce fixed widths and strict UTF-8 without decoding opaque text into a second representation.
    private static void ValidatePayload(byte type, ReadOnlySpan<byte> payload)
    {
        bool valid = type switch
        {
            1 => payload.Length == 16 && new Guid(payload) != Guid.Empty,
            2 => payload.Length == 4,
            3 => payload.Length == 8,
            4 => payload.Length is >= 1 and <= 256 && !payload.Contains((byte)0)
                && StrictUtf8.GetCharCount(payload) > 0,
            _ => false
        };
        if (!valid)
        {
            throw new ArgumentException("Invalid typed identifier.");
        }
    }

    // Give each caller a separate writable copy of the canonical representation.
    internal byte[] Encode() => (byte[])bytes.Clone();

    // Match all bytes, including the scope and lifetime suffix, with no hash shortcut.
    public bool Equals(HostIdentityKey? other) => other is not null && bytes.AsSpan().SequenceEqual(other.bytes);

    // Keep object comparisons consistent with typed collection comparisons.
    public override bool Equals(object? obj) => obj is HostIdentityKey other && Equals(other);

    // Use the same complete encoding for in-process hash tables. Never persist this process-specific hash.
    public override int GetHashCode()
    {
        HashCode hash = new();
        hash.AddBytes(bytes);
        return hash.ToHashCode();
    }
}
