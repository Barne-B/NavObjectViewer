using System.IO;
using System.Reflection;
using System.Xml;
using ICSharpCode.AvalonEdit.Highlighting;
using ICSharpCode.AvalonEdit.Highlighting.Xshd;

namespace NavObjectViewer;

/// <summary>C/AL syntax highlighting for the current theme, loaded once per theme.</summary>
public static class CalHighlighting
{
    private static IHighlightingDefinition? _dark;
    private static IHighlightingDefinition? _light;

    /// <summary>Beyond these sizes highlighting + no-wrap layout gets pathological (multi-MB RDLDATA lines).</summary>
    public const int LargeTextThreshold = 1_000_000;
    public const int LongLineThreshold = 5_000;

    public static IHighlightingDefinition? Current
        => ThemeManager.Current == ThemeManager.Mode.Light
            ? _light ??= Load("NavObjectViewer.Highlighting.CAL.Light.xshd")
            : _dark ??= Load("NavObjectViewer.Highlighting.CAL.xshd");

    public static bool IsHeavy(string text) => text.Length > LargeTextThreshold || HasLongLine(text, LongLineThreshold);

    private static IHighlightingDefinition? Load(string resource)
    {
        try
        {
            using Stream? stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resource);
            if (stream is null)
                return null;
            using XmlReader reader = XmlReader.Create(stream);
            return HighlightingLoader.Load(reader, HighlightingManager.Instance);
        }
        catch
        {
            return null; // highlighting is cosmetic
        }
    }

    private static bool HasLongLine(string text, int threshold)
    {
        int run = 0;
        foreach (char c in text)
        {
            if (c == '\n')
                run = 0;
            else if (++run > threshold)
                return true;
        }
        return false;
    }
}
