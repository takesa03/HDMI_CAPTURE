using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace HDMICapture.Core.Astrometry;

/// <summary>
/// 画像の上の天体（座標は表示・解析の画像の座標：0 始まり・上の行から。解析画像がスーパーピクセルなら 1/2）。
/// </summary>
public sealed record Annotation
{
    public required SkyObject Object { get; init; }
    public required double X { get; init; }
    public required double Y { get; init; }
    /// <summary>楕円の長径・短径（画素、直径）。大きさの分からない天体は 0。</summary>
    public required double MajorPx { get; init; }
    public required double MinorPx { get; init; }
    /// <summary>楕円の長軸の向き（画像の x 軸から、時計回り・度。WPF の回転と同じ）。</summary>
    public required double AngleDeg { get; init; }

    public string Name => Object.ShortName;
}

/// <summary>プレートソルブの結果から、写野に入る天体を探す（計画書 §7.3）。</summary>
public static class Annotator
{
    public sealed record Options
    {
        /// <summary>表示する最大の数（目立つ順）。</summary>
        public int MaxObjects { get; init; } = 40;
        /// <summary>この大きさ（画素、長径）未満の天体は、メシエ・NGC/IC・恒星でなければ出さない。</summary>
        public double MinSizePx { get; init; } = 12;
        public bool IncludeStars { get; init; } = true;
    }

    /// <param name="scale">解析画像の倍率（スーパーピクセルなら 0.5）。</param>
    public static IReadOnlyList<Annotation> Find(Wcs wcs, DeepSkyCatalog catalog, double scale = 1, Options? options = null)
    {
        var o = options ?? new Options();
        var (cra, cdec) = wcs.Center;
        double radius = Math.Sqrt(wcs.FieldWidthDeg * wcs.FieldWidthDeg + wcs.FieldHeightDeg * wcs.FieldHeightDeg) / 2 + 0.5;
        double pxPerArcmin = 60 / wcs.PixelScaleArcsec;

        var found = new List<Annotation>();
        foreach (var obj in catalog.Objects)
        {
            if (obj.Kind == SkyObjectKind.Star && !o.IncludeStars) continue;
            if (Separation(cra, cdec, obj.RaDeg, obj.DecDeg) > radius + obj.MajorArcmin / 120) continue;
            if (wcs.SkyToPixel(obj.RaDeg, obj.DecDeg) is not { } p) continue;
            var (ix, iy) = wcs.ToImage(p.X, p.Y);
            double major = obj.MajorArcmin * pxPerArcmin, minor = obj.MinorArcmin * pxPerArcmin;
            // 画面に入る（大きな天体は中心が外でも一部が入る）
            double margin = major / 2;
            if (ix < -margin || iy < -margin || ix > wcs.Width + margin || iy > wcs.Height + margin) continue;
            bool notable = obj.Kind is SkyObjectKind.Messier or SkyObjectKind.NgcIc or SkyObjectKind.Star;
            if (!notable && major < o.MinSizePx) continue;

            found.Add(new Annotation
            {
                Object = obj,
                X = ix * scale,
                Y = iy * scale,
                MajorPx = major * scale,
                MinorPx = minor * scale,
                AngleDeg = ImageAngle(wcs, obj),
            });
        }

        // 目立つ順：メシエ → 恒星 → NGC/IC → そのほか、同じ種類なら大きい順
        static int Rank(SkyObjectKind k) => k switch
        {
            SkyObjectKind.Messier => 0, SkyObjectKind.Star => 1, SkyObjectKind.NgcIc => 2,
            SkyObjectKind.Nebula => 3, SkyObjectKind.Planetary => 3, _ => 4,
        };
        return found.OrderBy(a => Rank(a.Object.Kind)).ThenByDescending(a => a.MajorPx).Take(o.MaxObjects).ToList();
    }

    /// <summary>天体の向き（北から東回りの位置角）を、画像の上の角度（x 軸から時計回り）に直す。</summary>
    private static double ImageAngle(Wcs wcs, SkyObject obj)
    {
        if (obj.MajorArcmin <= 0) return 0;
        // 中心から位置角の向きに少し離れた点を画像に写す
        double d = Math.Max(obj.MajorArcmin / 60 / 2, 1.0 / 60);
        double pa = obj.PaDeg * Math.PI / 180;
        double dec2 = obj.DecDeg + d * Math.Cos(pa);
        double ra2 = obj.RaDeg + d * Math.Sin(pa) / Math.Max(Math.Cos(obj.DecDeg * Math.PI / 180), 1e-6);
        if (wcs.SkyToPixel(obj.RaDeg, obj.DecDeg) is not { } p1 || wcs.SkyToPixel(ra2, dec2) is not { } p2) return 0;
        var (x1, y1) = wcs.ToImage(p1.X, p1.Y);
        var (x2, y2) = wcs.ToImage(p2.X, p2.Y);
        return Math.Atan2(y2 - y1, x2 - x1) * 180 / Math.PI;
    }

    /// <summary>2 点の角距離（度）。</summary>
    public static double Separation(double ra1, double dec1, double ra2, double dec2)
    {
        double r = Math.PI / 180;
        double c = Math.Sin(dec1 * r) * Math.Sin(dec2 * r) + Math.Cos(dec1 * r) * Math.Cos(dec2 * r) * Math.Cos((ra1 - ra2) * r);
        return Math.Acos(Math.Clamp(c, -1, 1)) / r;
    }
}
