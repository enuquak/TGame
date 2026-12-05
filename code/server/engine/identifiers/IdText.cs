#nullable enable

using System.Globalization;

namespace TGame;

public static class IdText
{
    public static bool IsValid(string? value)
    {
        // 数值解析允许末尾空字符，实体路由键要求规范的十进制文本。
        if (string.IsNullOrEmpty(value) || value[0] == '0' || value[^1] == '\0')
        {
            return false;
        }

        return long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long id) && id > 0;
    }
}
