using System.IO;
using System.Windows.Media.Imaging;

namespace Byteroom;

/// <summary>Åpner bilder til utvalgsvisningen. RAW-filer vises med JPEG-bildet kameraet la inn i fila.</summary>
public static class CullImage
{
    /// <summary>
    /// Laster bildet nedskalert til omtrent <paramref name="decodeWidth"/> piksler (0 = full oppløsning).
    /// Trygg å kalle fra en bakgrunnstråd; resultatet er fryst. Null hvis bildet ikke kan åpnes.
    /// </summary>
    public static BitmapSource? Load(string path, bool isRaw, int decodeWidth)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (!isRaw)
            {
                int o = PhotoCull.ReadJpegOrientation(fs);
                fs.Position = 0;
                return Decode(fs, decodeWidth, o, 0);
            }

            var all = PhotoCull.FindEmbeddedJpegs(fs, out int rawOrientation);
            // Miniatyr: minste holder. Tilpasset skjerm: minste som er stor nok. Full: største.
            IEnumerable<EmbeddedJpeg> order =
                decodeWidth == 0 ? all.OrderByDescending(j => j.Width)
                : all.Where(j => j.Width >= Math.Min(decodeWidth, 1600)).OrderBy(j => j.Width)
                     .Concat(all.Where(j => j.Width < Math.Min(decodeWidth, 1600)).OrderByDescending(j => j.Width));
            foreach (var j in order)
            {
                try
                {
                    var buf = new byte[j.Length];
                    fs.Position = j.Offset;
                    fs.ReadExactly(buf, 0, buf.Length);
                    using var ms = new MemoryStream(buf);
                    int o = PhotoCull.ReadJpegOrientation(ms);
                    ms.Position = 0;
                    return Decode(ms, decodeWidth, o > 1 ? o : rawOrientation, j.Width);
                }
                catch { /* prøv neste innebygde bilde */ }
            }

            // Ingen innebygd JPEG: la Windows prøve (krever RAW-utvidelsen fra Microsoft Store).
            fs.Position = 0;
            return Decode(fs, decodeWidth, rawOrientation, 0);
        }
        catch { return null; }
    }

    private static BitmapSource Decode(Stream s, int decodeWidth, int orientation, int knownWidth)
    {
        var bi = new BitmapImage();
        bi.BeginInit();
        bi.CacheOption = BitmapCacheOption.OnLoad;
        bi.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        if (decodeWidth > 0 && (knownWidth == 0 || knownWidth > decodeWidth)) bi.DecodePixelWidth = decodeWidth;
        bi.Rotation = orientation switch { 3 => Rotation.Rotate180, 6 => Rotation.Rotate90, 8 => Rotation.Rotate270, _ => Rotation.Rotate0 };
        bi.StreamSource = s;
        bi.EndInit();
        bi.Freeze();
        return bi;
    }
}
