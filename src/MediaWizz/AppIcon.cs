using System.Runtime.Versioning;

namespace MediaWizz.App;

/// <summary>The icon of the program, for windows and tray.</summary>
[SupportedOSPlatform("windows")]
internal static class AppIcon
{
    public static Icon Get(Size size)
    {
        using var stream = typeof(AppIcon).Assembly.GetManifestResourceStream("mediawizz.ico")
            ?? throw new InvalidOperationException("mediawizz.ico");
        return new Icon(stream, size);
    }

    public static Icon Window { get; } = Get(new Size(256, 256));
}
