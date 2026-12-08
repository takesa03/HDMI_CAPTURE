using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using OpenCvSharp;

namespace HDMICapture.Core.Astrometry;

/// <summary>
/// グレースケール画像を 16bit の FITS に書き出す（BZERO=32768、上の行から＝ROWORDER 'TOP-DOWN'）。
/// AstroPhotoChecker の FitsWriter を、OpenCV の Mat を受け取る形にしたもの。
/// </summary>
public static class FitsWriter
{
    /// <param name="gray">CV_32FC1 の画像。</param>
    /// <param name="scale">画素値に掛ける倍率（0〜255 の値なら 257 で 0〜65535 になる）。</param>
    public static void Write16(string path, Mat gray, double scale = 257)
    {
        if (gray.Type() != MatType.CV_32FC1) throw new ArgumentException("CV_32FC1 の画像を渡してください", nameof(gray));
        int w = gray.Width, h = gray.Height;

        var cards = new List<string>
        {
            Card("SIMPLE", true, "C# FITS"),
            Card("BITPIX", 16, null),
            Card("NAXIS", 2, null),
            Card("NAXIS1", w, null),
            Card("NAXIS2", h, null),
            Card("BZERO", 32768, null),
            Card("BSCALE", 1, null),
            Card("ROWORDER", "TOP-DOWN", "FITS Image Orientation"),
            "END".PadRight(80),
        };
        var header = new StringBuilder();
        foreach (var c in cards) header.Append(c);
        while (header.Length % 2880 != 0) header.Append(' ');

        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        fs.Write(Encoding.ASCII.GetBytes(header.ToString()));

        var row = new float[w];
        var buf = new byte[w * 2];
        long written = 0;
        for (int y = 0; y < h; y++)
        {
            System.Runtime.InteropServices.Marshal.Copy(gray.Ptr(y), row, 0, w);
            for (int x = 0; x < w; x++)
            {
                double v = row[x] * scale;
                int u = double.IsNaN(v) ? 0 : (int)Math.Clamp(Math.Round(v), 0, 65535);
                BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(x * 2, 2), (short)(u - 32768));
            }
            fs.Write(buf);
            written += buf.Length;
        }
        int pad = (int)((2880 - written % 2880) % 2880);
        if (pad > 0) fs.Write(new byte[pad]);
    }

    private static string Card(string key, object value, string? comment)
    {
        string v = value switch
        {
            bool b => (b ? "T" : "F").PadLeft(20),
            string s => ("'" + s.Replace("'", "''").PadRight(8) + "'").PadRight(20),
            int i => i.ToString(CultureInfo.InvariantCulture).PadLeft(20),
            double d => d.ToString("R", CultureInfo.InvariantCulture).PadLeft(20),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture)!.PadLeft(20),
        };
        var s2 = key.PadRight(8)[..8] + "= " + v + (comment != null ? " / " + comment : "");
        return s2.Length > 80 ? s2[..80] : s2.PadRight(80);
    }
}
