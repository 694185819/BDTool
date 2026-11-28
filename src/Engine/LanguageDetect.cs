using System.IO;
using System.Text.RegularExpressions;

namespace BDTool.Engine;

public static class LanguageDetect
{
    // 按优先级排列：先匹配更具体的词
    private static readonly (string Token, string Code)[] Map =
    {
        ("简体", "zho"), ("繁体", "zho"), ("繁體", "zho"), ("简中", "zho"), ("繁中", "zho"),
        ("简日", "zho"), ("繁日", "zho"), ("中日", "zho"), ("双语", "zho"),
        ("chs", "zho"), ("cht", "zho"), ("sc", "zho"), ("tc", "zho"),
        ("zho", "zho"), ("chi", "zho"), ("zh", "zho"),
        ("jpn", "jpn"), ("jp", "jpn"), ("日语", "jpn"), ("日文", "jpn"),
        ("eng", "eng"), ("en", "eng"), ("英语", "eng"), ("英文", "eng"),
        ("kor", "kor"), ("ko", "kor"), ("韩语", "kor"),
        ("yue", "zho"), ("粤", "zho"), ("粵", "zho"),
        ("fra", "fra"), ("fre", "fra"), ("fr", "fra"),
        ("deu", "deu"), ("ger", "deu"),
        ("spa", "spa"), ("es", "spa"),
        ("ita", "ita"), ("rus", "rus"),
    };

    public static string Detect(string filePath)
    {
        var name = Path.GetFileNameWithoutExtension(filePath).ToLowerInvariant();
        foreach (var (token, code) in Map)
        {
            var t = token.ToLowerInvariant();
            if (t.Length <= 3 && t.All(char.IsLetter))
            {
                // 短拉丁词按“词边界”匹配，避免 "sc" 命中 "score"
                if (Regex.IsMatch(name, $"(^|[^a-z]){Regex.Escape(t)}([^a-z]|$)"))
                    return code;
            }
            else
            {
                if (name.Contains(t)) return code;
            }
        }
        return "und";
    }
}
