using System.Text.RegularExpressions;

namespace WorkshopModManager;

internal sealed class ModSearch
{
    private readonly string keyword;
    private readonly Regex? regex;

    // 普通搜索去掉两端空白。正则保留原始输入，因为空格也可能是表达式的一部分。
    public ModSearch(string query, bool useRegex)
    {
        keyword = useRegex ? query : query.Trim();
        if (useRegex && keyword.Length != 0)
            regex = new(keyword, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
    }

    // 名称、作者、源文件名和标签逐项匹配。找到任意一项即可显示这个 Mod。
    public bool Matches(string name, string? author, string source, string tags) =>
        keyword.Length == 0 || Matches(name) || (author != null && Matches(author)) ||
        Matches(Path.GetFileName(source)) || Matches(tags);

    private bool Matches(string text) => regex?.IsMatch(text) ?? text.Contains(keyword, StringComparison.OrdinalIgnoreCase);
}
