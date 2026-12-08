using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace HDMICapture.Core.Astrometry;

/// <summary>
/// 天球座標と画素の対応（FITS の WCS、TAN 投影、SIP の補正つき）。
/// 画素は FITS の規約（1 始まり、ファイルに格納された行の順）。表示用の座標との変換は <see cref="FromImage"/> / <see cref="ToImage"/>。
/// </summary>
public sealed class Wcs
{
    public required double CrPix1 { get; init; }
    public required double CrPix2 { get; init; }
    /// <summary>基準点の赤経・赤緯（度）。</summary>
    public required double CrVal1 { get; init; }
    public required double CrVal2 { get; init; }
    public required double Cd11 { get; init; }
    public required double Cd12 { get; init; }
    public required double Cd21 { get; init; }
    public required double Cd22 { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    /// <summary>SIP の補正（A_p_q, B_p_q）。無ければ空。</summary>
    public IReadOnlyDictionary<(int P, int Q), double> SipA { get; init; } = new Dictionary<(int, int), double>();
    public IReadOnlyDictionary<(int P, int Q), double> SipB { get; init; } = new Dictionary<(int, int), double>();
    /// <summary>ファイルが「下の行から」（FITS の標準）なら true。N.I.N.A は ROWORDER='TOP-DOWN'。</summary>
    public bool BottomUp { get; init; }

    /// <summary>画素スケール（"/px）。</summary>
    public double PixelScaleArcsec => Math.Sqrt(Math.Abs(Cd11 * Cd22 - Cd12 * Cd21)) * 3600;

    /// <summary>
    /// 表示の向き（上の行が上、y は上向き）での CD 行列。ファイルが上の行から格納されている（TOP-DOWN）なら、
    /// FITS の画素の y は下向きなので、y の列の符号を反転する。
    /// </summary>
    private (double A, double B, double C, double D) DisplayCd => BottomUp ? (Cd11, Cd12, Cd21, Cd22) : (Cd11, -Cd12, Cd21, -Cd22);

    /// <summary>表示した画像が鏡像か（普通の写真は東が左。鏡像だと東が右）。</summary>
    public bool Flipped
    {
        get { var (a, b, c, d) = DisplayCd; return a * d - b * c > 0; }
    }

    /// <summary>表示した画像の上方向から北の方向までの角度（度、反時計回り、0〜360）。北が真上なら 0。</summary>
    public double RotationDeg
    {
        get
        {
            var (a, b, c, d) = DisplayCd;
            double det = a * d - b * c;
            // 北（ξ = 0, η = 1）に向かう画素の向き = CD⁻¹ (0, 1)
            double nx = -b / det, ny = a / det;
            double rot = Math.Atan2(-nx, ny) * 180 / Math.PI;
            return (rot + 360) % 360;
        }
    }

    public double FieldWidthDeg => Width * PixelScaleArcsec / 3600;
    public double FieldHeightDeg => Height * PixelScaleArcsec / 3600;

    /// <summary>画面中央の赤経・赤緯（度）。</summary>
    public (double Ra, double Dec) Center => PixelToSky((Width + 1) / 2.0, (Height + 1) / 2.0);

    /// <summary>FITS の画素 (x, y)（1 始まり）を赤経・赤緯（度）にする。</summary>
    public (double Ra, double Dec) PixelToSky(double x, double y)
    {
        double u = x - CrPix1, v = y - CrPix2;
        (u, v) = (u + Poly(SipA, u, v), v + Poly(SipB, u, v));
        double xi = (Cd11 * u + Cd12 * v) * Math.PI / 180;    // 標準座標（ラジアン）
        double eta = (Cd21 * u + Cd22 * v) * Math.PI / 180;
        double ra0 = CrVal1 * Math.PI / 180, dec0 = CrVal2 * Math.PI / 180;
        double den = Math.Cos(dec0) - eta * Math.Sin(dec0);
        double ra = ra0 + Math.Atan2(xi, den);
        double dec = Math.Atan2(Math.Sin(dec0) + eta * Math.Cos(dec0), Math.Sqrt(xi * xi + den * den));
        double raDeg = ra * 180 / Math.PI;
        return ((raDeg % 360 + 360) % 360, dec * 180 / Math.PI);
    }

    /// <summary>赤経・赤緯（度）を FITS の画素（1 始まり）にする。視野の反対側（裏）なら null。</summary>
    public (double X, double Y)? SkyToPixel(double raDeg, double decDeg)
    {
        double ra = raDeg * Math.PI / 180, dec = decDeg * Math.PI / 180;
        double ra0 = CrVal1 * Math.PI / 180, dec0 = CrVal2 * Math.PI / 180;
        double cosc = Math.Sin(dec0) * Math.Sin(dec) + Math.Cos(dec0) * Math.Cos(dec) * Math.Cos(ra - ra0);
        if (cosc <= 0) return null;
        double xi = Math.Cos(dec) * Math.Sin(ra - ra0) / cosc * 180 / Math.PI;
        double eta = (Math.Cos(dec0) * Math.Sin(dec) - Math.Sin(dec0) * Math.Cos(dec) * Math.Cos(ra - ra0)) / cosc * 180 / Math.PI;
        double det = Cd11 * Cd22 - Cd12 * Cd21;
        double u = (Cd22 * xi - Cd12 * eta) / det;
        double v = (-Cd21 * xi + Cd11 * eta) / det;
        // SIP の逆変換は反復で求める
        if (SipA.Count > 0 || SipB.Count > 0)
        {
            double u0 = u, v0 = v;
            for (int i = 0; i < 10; i++)
            {
                double du = Poly(SipA, u, v), dv = Poly(SipB, u, v);
                u = u0 - du; v = v0 - dv;
            }
        }
        return (u + CrPix1, v + CrPix2);
    }

    /// <summary>表示・解析の画像の座標（0 始まり、上の行から）を FITS の画素にする。</summary>
    public (double X, double Y) FromImage(double x, double y) => (x + 1, BottomUp ? Height - y : y + 1);

    /// <summary>FITS の画素を表示・解析の画像の座標（0 始まり、上の行から）にする。</summary>
    public (double X, double Y) ToImage(double x, double y) => (x - 1, BottomUp ? Height - y : y - 1);

    private static double Poly(IReadOnlyDictionary<(int P, int Q), double> c, double u, double v)
    {
        double s = 0;
        foreach (var ((p, q), a) in c) s += a * Math.Pow(u, p) * Math.Pow(v, q);
        return s;
    }

    /// <summary>FITS ヘッダー（.wcs ファイル・画像のヘッダー）から読む。WCS が無ければ null。</summary>
    public static Wcs? FromHeader(FitsHeader h, int width = 0, int height = 0)
    {
        double? D(string k) => h.GetDouble(k);
        if (D("CRVAL1") is not { } cv1 || D("CRVAL2") is not { } cv2 || D("CRPIX1") is not { } cp1 || D("CRPIX2") is not { } cp2) return null;
        double cd11, cd12, cd21, cd22;
        if (D("CD1_1") is { } a && D("CD2_2") is { } d)
        {
            cd11 = a; cd22 = d; cd12 = D("CD1_2") ?? 0; cd21 = D("CD2_1") ?? 0;
        }
        else if (D("CDELT1") is { } c1 && D("CDELT2") is { } c2)
        {
            double rot = (D("CROTA2") ?? 0) * Math.PI / 180;
            cd11 = c1 * Math.Cos(rot); cd12 = -c2 * Math.Sin(rot); cd21 = c1 * Math.Sin(rot); cd22 = c2 * Math.Cos(rot);
        }
        else return null;

        Dictionary<(int, int), double> Sip(string prefix)
        {
            var dct = new Dictionary<(int, int), double>();
            int order = h.GetInt(prefix + "_ORDER") ?? 0;
            for (int p = 0; p <= order; p++)
                for (int q = 0; q <= order - p; q++)
                    if (p + q >= 2 && D($"{prefix}_{p}_{q}") is { } v) dct[(p, q)] = v;
            return dct;
        }

        return new Wcs
        {
            CrPix1 = cp1, CrPix2 = cp2, CrVal1 = cv1, CrVal2 = cv2,
            Cd11 = cd11, Cd12 = cd12, Cd21 = cd21, Cd22 = cd22,
            Width = width > 0 ? width : h.GetInt("IMAGEW") ?? h.GetInt("NAXIS1") ?? 0,
            Height = height > 0 ? height : h.GetInt("IMAGEH") ?? h.GetInt("NAXIS2") ?? 0,
            SipA = Sip("A"),
            SipB = Sip("B"),
            BottomUp = string.Equals(h.GetString("ROWORDER")?.Trim(), "BOTTOM-UP", StringComparison.OrdinalIgnoreCase),
        };
    }

    /// <summary>
    /// .wcs ファイル（FITS ヘッダーと同じ 80 文字のカードの並び。改行で区切られていることもある）を読む。
    /// </summary>
    public static FitsHeader ReadHeaderFile(string path)
    {
        var text = File.ReadAllText(path);
        var h = new FitsHeader();
        IEnumerable<string> cards = text.Contains('\n')
            ? text.Split('\n').Select(l => l.TrimEnd('\r'))
            : Enumerable.Range(0, text.Length / 80).Select(i => text.Substring(i * 80, 80));
        foreach (var raw in cards)
        {
            var c = raw.PadRight(80);
            var key = c[..8].Trim();
            if (key == "END") break;
            if (key.Length == 0) continue;
            h.Add(FitsCards.Parse(key, c));
        }
        return h;
    }
}

/// <summary>FITS のカードの読み取り（Core の FitsReader と同じ規則）。</summary>
internal static class FitsCards
{
    public static HeaderCard Parse(string key, string card)
    {
        if (card.Length < 10 || card[8] != '=') return new HeaderCard(key, null, card.Length > 8 ? card[8..].Trim() : null, false);
        var rest = card[9..].Trim();
        if (rest.StartsWith('\''))
        {
            int end = rest.IndexOf('\'', 1);
            while (end > 0 && end + 1 < rest.Length && rest[end + 1] == '\'') end = rest.IndexOf('\'', end + 2);
            var val = end > 0 ? rest[1..end].Replace("''", "'").TrimEnd() : rest.Trim('\'');
            return new HeaderCard(key, val, null, true);
        }
        int slash = rest.IndexOf('/');
        var v = (slash >= 0 ? rest[..slash] : rest).Trim();
        return new HeaderCard(key, v, slash >= 0 ? rest[(slash + 1)..].Trim() : null, false);
    }

    public static string Invariant(double v) => v.ToString("R", CultureInfo.InvariantCulture);
}
