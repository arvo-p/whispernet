using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Whispernet.App.Messaging;
using Whispernet.Core;

namespace Whispernet.Client.Wpf.Views;

/// <summary>
/// Avatars Jdenticon des utilisateurs (manuel, section 8), générés localement à partir de l'AuthorId
/// avec <see cref="JdenticonAvatarGenerator"/> et mis en cache en mémoire. Partagé par toutes les colonnes.
/// </summary>
public static class AvatarImages
{
    private static readonly JdenticonAvatarGenerator Generator = new();
    private static readonly Dictionary<string, ImageSource?> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Gate = new();

    public static ImageSource? ForUser(AuthorId authorId) => ForUser(authorId.Value);

    public static ImageSource? ForUser(string authorIdValue)
    {
        if (string.IsNullOrWhiteSpace(authorIdValue)) return null;

        lock (Gate)
        {
            if (Cache.TryGetValue(authorIdValue, out ImageSource? cached)) return cached;
        }

        ImageSource? image = null;
        try
        {
            AvatarGeneratorResult? result = Generator.Generate(authorIdValue, AvatarKind.Peer, 64);
            if (result is not null)
            {
                var bitmap = new BitmapImage();
                using var stream = new MemoryStream(result.Bytes);
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.StreamSource = stream;
                bitmap.EndInit();
                bitmap.Freeze(); // utilisable depuis n'importe quel thread
                image = bitmap;
            }
        }
        catch
        {
            // Pas d'avatar : l'interface garde le cercle gris.
        }

        lock (Gate) Cache[authorIdValue] = image;
        return image;
    }
}

/// <summary>Convertisseur XAML : AuthorId (ou chaîne) -> avatar Jdenticon.</summary>
public sealed class AuthorAvatarConverter : System.Windows.Data.IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture) =>
        value switch
        {
            AuthorId id => AvatarImages.ForUser(id),
            string s => AvatarImages.ForUser(s),
            _ => null,
        };

    public object ConvertBack(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture) =>
        throw new NotSupportedException();
}
