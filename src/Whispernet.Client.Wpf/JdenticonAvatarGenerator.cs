using System.IO;
using Jdenticon;
using Whispernet.App.Messaging;

namespace Whispernet.Client.Wpf;

/// <summary>
/// Local, offline Jdenticon avatar generator outputting PNG bytes for WPF (no Skia/SVG required).
/// Used for peers; groups use hash-colored initial badges or admin-uploaded WebP/JPEG icons.
/// </summary>
public sealed class JdenticonAvatarGenerator : IAvatarGenerator
{
    private static readonly IdenticonStyle PeerStyle = new()
    {
        // Hues omitted because config allows all hues.
        BackColor = Jdenticon.Rendering.Color.FromRgba(0x5d, 0x40, 0x0a, 0x18), // #5d400a18
        ColorLightness = Jdenticon.Range.Create(0.26f, 1.00f),
        GrayscaleLightness = Jdenticon.Range.Create(0.18f, 0.75f),
        ColorSaturation = 0.33f,
        GrayscaleSaturation = 0.52f,
        Padding = 0.14f
    };

    public AvatarGeneratorResult? Generate(string seed, AvatarKind kind, int sizePx = 64)
    {
        if (kind != AvatarKind.Peer || string.IsNullOrWhiteSpace(seed))
        {
            return null;
        }

        Identicon identicon = Identicon.FromValue(seed, sizePx);
        identicon.Style = PeerStyle;

        using var ms = new MemoryStream();
        identicon.SaveAsPng(ms);
        byte[] pngBytes = ms.ToArray();

        return pngBytes.Length > 0
            ? new AvatarGeneratorResult(pngBytes, ".png")
            : null;
    }
}
