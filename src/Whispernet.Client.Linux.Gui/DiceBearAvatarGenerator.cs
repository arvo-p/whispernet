using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using DiceBear;
using Whispernet.App.Messaging;

namespace Whispernet.Client.Linux.Gui;

/// <summary>
/// Local, offline DiceBear avatar generator outputting crisp SVG for Aprillz.MewUI.Svg.
/// Uses Shapes for groups and Sprouts for peers with a dark background.
/// </summary>
public sealed class DiceBearAvatarGenerator : IAvatarGenerator
{
    private readonly Lazy<Style> _groupStyle = new(() => Style.Parse(Styles.Shapes));
    private readonly Lazy<Style> _peerStyle = new(() => Style.Parse(Styles.Sprouts));

    public AvatarGeneratorResult? Generate(string seed, AvatarKind kind, int sizePx = 64)
    {
        if (string.IsNullOrWhiteSpace(seed))
        {
            return null;
        }

        string hashedSeed = ComputeHexHash(seed);
        Style style = kind == AvatarKind.Group ? _groupStyle.Value : _peerStyle.Value;

        var options = new JsonObject
        {
            ["seed"] = hashedSeed,
            ["size"] = sizePx,
            ["backgroundColor"] = new JsonArray("1e1f22")
        };

        string svgContent = new Avatar(style, options).ToSvg();
        return string.IsNullOrWhiteSpace(svgContent)
            ? null
            : new AvatarGeneratorResult(Encoding.UTF8.GetBytes(svgContent), ".svg");
    }

    private static string ComputeHexHash(string input)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
