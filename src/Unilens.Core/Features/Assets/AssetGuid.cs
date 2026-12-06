namespace Unilens.Features.Assets;

/// <summary>A Unity asset GUID (32 hexadecimal characters) stored as 128 bits.</summary>
internal readonly record struct AssetGuid(ulong High, ulong Low)
{
    /// <summary>The number of hexadecimal characters of a GUID.</summary>
    public const int Length = 32;

    /// <summary>Parses exactly 32 hexadecimal ASCII bytes (either case).</summary>
    public static bool TryParse(ReadOnlySpan<byte> hex, out AssetGuid guid)
    {
        guid = default;
        if (hex.Length != Length)
        {
            return false;
        }

        ulong high = 0;
        ulong low = 0;
        for (int index = 0; index < Length; index++)
        {
            int value = HexValue(hex[index]);
            if (value < 0)
            {
                return false;
            }

            if (index < 16)
            {
                high = (high << 4) | (uint)value;
            }
            else
            {
                low = (low << 4) | (uint)value;
            }
        }

        guid = new AssetGuid(high, low);
        return true;
    }

    /// <summary>Parses exactly 32 hexadecimal characters (either case).</summary>
    public static bool TryParse(ReadOnlySpan<char> hex, out AssetGuid guid)
    {
        guid = default;
        if (hex.Length != Length)
        {
            return false;
        }

        Span<byte> bytes = stackalloc byte[Length];
        for (int index = 0; index < Length; index++)
        {
            if (hex[index] > 127)
            {
                return false;
            }

            bytes[index] = (byte)hex[index];
        }

        return TryParse(bytes, out guid);
    }

    /// <summary>Whether the byte is an ASCII hexadecimal digit.</summary>
    public static bool IsHex(byte value) => HexValue(value) >= 0;

    /// <summary>The 32 lowercase hexadecimal characters Unity writes.</summary>
    public override string ToString() => High.ToString("x16") + Low.ToString("x16");

    private static int HexValue(byte value) => value switch
    {
        >= (byte)'0' and <= (byte)'9' => value - '0',
        >= (byte)'a' and <= (byte)'f' => value - 'a' + 10,
        >= (byte)'A' and <= (byte)'F' => value - 'A' + 10,
        _ => -1,
    };
}
