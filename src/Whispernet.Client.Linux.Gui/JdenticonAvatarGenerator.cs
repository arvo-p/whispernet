using System.Text;
using System.Xml.Linq;
using Jdenticon;
using Whispernet.App.Messaging;

namespace Whispernet.Client.Linux.Gui;

/// <summary>
/// Local, offline Jdenticon avatar generator outputting crisp circular SVG for Aprillz.MewUI.Svg.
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
        string svgContent = identicon.ToSvg(fragment: false);
        if (string.IsNullOrWhiteSpace(svgContent))
        {
            return null;
        }

        svgContent = ClipToCircle(svgContent, sizePx);
        return new AvatarGeneratorResult(Encoding.UTF8.GetBytes(svgContent), ".svg");
    }

    private static string ClipToCircle(string svgContent, int sizePx)
    {
        try
        {
            XDocument doc = XDocument.Parse(svgContent);
            XElement? root = doc.Root;
            if (root is null)
            {
                return svgContent;
            }

            XNamespace ns = root.Name.Namespace;
            double half = sizePx / 2.0;
            const string clipId = "jdenticon-circle-clip";

            var defs = new XElement(
                ns + "defs",
                new XElement(
                    ns + "clipPath",
                    new XAttribute("id", clipId),
                    new XElement(
                        ns + "circle",
                        new XAttribute("cx", half),
                        new XAttribute("cy", half),
                        new XAttribute("r", half))));

            List<XElement> children = root.Elements().ToList();
            var clippedGroup = new XElement(ns + "g", new XAttribute("clip-path", $"url(#{clipId})"));
            foreach (XElement child in children)
            {
                child.Remove();
                clippedGroup.Add(child);
            }

            root.Add(defs, clippedGroup);
            return doc.ToString(SaveOptions.DisableFormatting);
        }
        catch
        {
            return svgContent;
        }
    }
}
