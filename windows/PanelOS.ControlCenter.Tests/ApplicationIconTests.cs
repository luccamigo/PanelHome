using System.Drawing;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PanelOS.ControlCenter.Tray;

namespace PanelOS.ControlCenter.Tests;

[TestClass]
public sealed class ApplicationIconTests
{
    [TestMethod]
    public void ShippedIcoHasAllSizesAndDecodable32BitAlphaFrames()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "PanelOS.ico");
        Assert.IsTrue(File.Exists(path), path);
        using var stream = File.OpenRead(path);
        using var reader = new BinaryReader(stream);
        Assert.AreEqual((ushort)0, reader.ReadUInt16());
        Assert.AreEqual((ushort)1, reader.ReadUInt16());
        var count = reader.ReadUInt16();
        Assert.AreEqual(8, (int)count);
        var sizes = new List<int>();
        for (var i = 0; i < count; i++)
        {
            var widthByte = reader.ReadByte();
            var heightByte = reader.ReadByte();
            var width = widthByte == 0 ? 256 : widthByte;
            Assert.AreEqual(width, heightByte == 0 ? 256 : heightByte);
            Assert.AreEqual((byte)0, reader.ReadByte());
            Assert.AreEqual((byte)0, reader.ReadByte());
            Assert.AreEqual((ushort)1, reader.ReadUInt16());
            Assert.AreEqual((ushort)32, reader.ReadUInt16());
            var length = reader.ReadUInt32();
            var offset = reader.ReadUInt32();
            Assert.IsTrue(length > 0 && offset >= 6 + count * 16);
            Assert.IsTrue(offset + length <= stream.Length);
            sizes.Add(width);
        }
        CollectionAssert.AreEqual(new[] { 16, 20, 24, 32, 40, 48, 64, 256 }, sizes);
        stream.Position = 0;
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat,
            BitmapCacheOption.OnLoad);
        Assert.AreEqual(sizes.Count, decoder.Frames.Count);
        foreach (var frame in decoder.Frames)
        {
            var size = frame.PixelWidth;
            Assert.IsTrue(sizes.Contains(size));
            Assert.AreEqual(size, frame.PixelHeight);
            var bitmap = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
            var pixels = new byte[size * size * 4];
            bitmap.CopyPixels(pixels, size * 4, 0);
            Assert.AreEqual(0, (int)pixels[3], $"{size}px transparent corner");
            Assert.AreEqual(255, (int)pixels[((size / 2) * size + size / 2) * 4 + 3]);
        }
    }

    [TestMethod]
    public void TrayLoadsBundledPanelIconRatherThanGenericHostIcon()
    {
        foreach (var size in new[] { 16, 20, 32 })
        {
            using var actual = TrayIconLoader.Load(size: new Size(size, size));
            using var stream = TrayIconLoader.OpenResource();
            Assert.IsNotNull(stream);
            using var expected = new Icon(stream, new Size(size, size));
            using var generic = new Icon(SystemIcons.Application, new Size(size, size));
            CollectionAssert.AreEqual(Pixels(expected), Pixels(actual));
            CollectionAssert.AreNotEqual(Pixels(generic), Pixels(actual));
            Assert.AreEqual(new Size(size, size), actual.Size);
        }
    }

    [TestMethod]
    public void MissingResourceFallsBackWithoutThrowing() =>
        AssertFallback(() => null);

    [TestMethod]
    public void CorruptResourceFallsBackWithoutThrowing() =>
        AssertFallback(() => new MemoryStream([1, 2, 3, 4]));

    [TestMethod]
    public void AccessDeniedFallsBackWithoutThrowing() =>
        AssertFallback(() => throw new UnauthorizedAccessException("Test resource denied"));

    [TestMethod]
    public void MissingManifestFallsBackWithoutThrowing() =>
        AssertFallback(() => throw new System.Resources.MissingManifestResourceException());

    private static void AssertFallback(Func<Stream?> openResource)
    {
        using var actual = TrayIconLoader.Load(openResource);
        CollectionAssert.AreEqual(Pixels(SystemIcons.Application), Pixels(actual));
        Assert.AreNotSame(SystemIcons.Application, actual, "Fallback must be an owned clone.");
    }

    private static int[] Pixels(Icon icon)
    {
        using var bitmap = icon.ToBitmap();
        var pixels = new int[bitmap.Width * bitmap.Height];
        for (var y = 0; y < bitmap.Height; y++)
        {
            for (var x = 0; x < bitmap.Width; x++)
            {
                pixels[y * bitmap.Width + x] = bitmap.GetPixel(x, y).ToArgb();
            }
        }
        return pixels;
    }
}
