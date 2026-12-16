#nullable enable

using System;
using System.Globalization;

namespace TGame;

public static class IdText
{
    public static bool IsValid(string? value)
    {
        if (string.IsNullOrEmpty(value) || value[0] == '0' || !char.IsAsciiDigit(value[^1]))
        {
            return false;
        }

        return UInt128.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out _);
    }
}
