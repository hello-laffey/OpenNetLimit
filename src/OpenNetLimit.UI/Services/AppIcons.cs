using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace OpenNetLimit.UI.Services;

/// <summary>
/// Recently displayed programs' icons, frozen for use across threads.
/// </summary>
internal static class AppIcons
{
    /// <summary>The pixels to read. The list draws 18 units, which is 36 pixels at 200% and more with bigger text.</summary>
    private const int Size = 48;

    private static readonly AppMetadataCache<ImageSource> Icons = new(256, Read);

    /// <summary>The icon of the program at <paramref name="path"/>, null when it has none or its file can't be read.</summary>
    public static Task<ImageSource?> Of(string path) => Icons.Of(path);

    internal static ImageSource? Read(string path)
    {
        try
        {
            using var icon = System.Drawing.Icon.ExtractIcon(path, 0, Size);
            if (icon is null)
                return null;
            var image = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            image.Freeze();
            return image;
        }
        catch
        {
            // Whatever is wrong with someone else's file, the list has its own icon to show instead.
            return null;
        }
    }
}
