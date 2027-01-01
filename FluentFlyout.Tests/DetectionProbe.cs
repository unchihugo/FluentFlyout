// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FluentFlyout.Classes.Utils;

internal static class DetectionProbe
{
    [STAThread]
    private static void Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (args.Length > 0 && args[0] == "--icons")
            Console.WriteLine(JsonSerializer.Serialize(args.Skip(1).Select(IconFromPath).ToArray()));
        else if (args.Length == 1 && args[0] == "--assembly")
        {
            string path = typeof(MediaPlayerData).Assembly.Location;
            Console.WriteLine(JsonSerializer.Serialize(new { Path = path, Sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) }));
        }
        else if (args.Length == 1 && args[0] == "--interactive")
        {
            Console.WriteLine("READY");
            string? id;
            while ((id = Console.ReadLine()) != null)
                Console.WriteLine(JsonSerializer.Serialize(Detect(id)));
        }
        else
            Console.WriteLine(JsonSerializer.Serialize(args.Select(Detect).ToArray()));
    }

    private static object Detect(string id)
    {
        var (title, icon) = MediaPlayerData.GetAndCacheMediaPlayerData(id);
        var pid = MediaPlayerData.GetAndCacheProcessId(id);
        return new { Title = title, ProcessId = pid, HasIcon = icon != null, IconFingerprint = Fingerprint(icon) };
    }

    private static string? IconFromPath(string path)
    {
        using var icon = Path.GetExtension(path).Equals(".ico", StringComparison.OrdinalIgnoreCase)
            ? new System.Drawing.Icon(path)
            : System.Drawing.Icon.ExtractAssociatedIcon(path);
        if (icon == null) return null;
        var image = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(
            icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        return Fingerprint(image);
    }

    private static string? Fingerprint(ImageSource? image)
    {
        if (image == null) return null;
        var drawing = new DrawingVisual();
        using (var context = drawing.RenderOpen())
            context.DrawImage(image, new Rect(0, 0, 32, 32));
        var bitmap = new RenderTargetBitmap(32, 32, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(drawing);
        byte[] pixels = new byte[32 * 32 * 4];
        bitmap.CopyPixels(pixels, 32 * 4, 0);
        return Convert.ToHexString(SHA256.HashData(pixels));
    }
}
