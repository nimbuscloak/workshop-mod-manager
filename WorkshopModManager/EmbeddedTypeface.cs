using System.Windows;
using System.Windows.Media;

namespace WorkshopModManager;
internal static class EmbeddedTypeface
{
    internal static void Verify(ResourceDictionary resources)
    {
        foreach (var key in new object[] { "AppTextFont", SystemFonts.MessageFontFamilyKey })
        {
            if(resources[key] is not FontFamily font) throw new InvalidDataException("缺少程序字体资源。");
            var typeface=new Typeface(font,FontStyles.Normal,FontWeights.Normal,FontStretches.Normal);
            if(!typeface.TryGetGlyphTypeface(out var glyph) ||
                !glyph.FontUri.AbsoluteUri.EndsWith("/sourcehansanssc-regular.otf",StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(glyph.FontUri.Scheme,"pack",StringComparison.OrdinalIgnoreCase) ||
                !glyph.FontUri.AbsolutePath.Contains("/WorkshopModManager;",StringComparison.OrdinalIgnoreCase) ||
                "工坊管理核验包内容Aa09".Any(c=>!glyph.CharacterToGlyphMap.ContainsKey(c)))
                throw new InvalidDataException("程序应从自身程序集加载静态思源黑体 SC Regular，而不是回退到系统字体。\n"+font.Source+" ("+glyph?.FontUri+")");
        }
    }
}
