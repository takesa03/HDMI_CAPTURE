using System;
using System.Collections.Generic;

namespace HDMICapture.Core.Astrometry;

/// <summary>レンズの射影方式。</summary>
public enum LensProjection
{
    /// <summary>通常のレンズ（中心射影）。</summary>
    Rectilinear,
    /// <summary>魚眼（等立体角射影）。プレートソルブ（TAN 投影）には使えない。</summary>
    Fisheye,
}

/// <summary>カメラの設定（設定ファイルに保存する）。</summary>
public sealed class CameraProfile
{
    public string Name { get; set; } = "";
    /// <summary>センサーの幅・高さ（mm）。</summary>
    public double SensorWidthMm { get; set; }
    public double SensorHeightMm { get; set; }
    /// <summary>カメラ側のクロップ（APS-C モード・Super35 モードなど）の倍率。使わなければ 1。</summary>
    public double CropFactor { get; set; } = 1.0;

    public CameraProfile Clone() => (CameraProfile)MemberwiseClone();

    public static List<CameraProfile> Presets() => new()
    {
        new() { Name = "SONY α7S（Super35 モード）", SensorWidthMm = 35.6, SensorHeightMm = 23.8, CropFactor = 1.5 },
        new() { Name = "フルサイズ", SensorWidthMm = 35.6, SensorHeightMm = 23.8 },
        new() { Name = "APS-C", SensorWidthMm = 23.5, SensorHeightMm = 15.6 },
        new() { Name = "マイクロフォーサーズ", SensorWidthMm = 17.3, SensorHeightMm = 13.0 },
        new() { Name = "1 型", SensorWidthMm = 13.2, SensorHeightMm = 8.8 },
    };
}

/// <summary>レンズの設定（設定ファイルに保存する）。</summary>
public sealed class LensProfile
{
    public string Name { get; set; } = "";
    public double FocalLengthMm { get; set; }
    /// <summary>
    /// マウントアダプターの倍率（スピードブースター・フォーカルレデューサーなら 0.71 など、テレコンなら 1.4 など）。
    /// 使わなければ 1。実効の焦点距離は FocalLengthMm × AdapterFactor。
    /// </summary>
    public double AdapterFactor { get; set; } = 1.0;
    public LensProjection Projection { get; set; } = LensProjection.Rectilinear;

    public double EffectiveFocalLengthMm => FocalLengthMm * (AdapterFactor > 0 ? AdapterFactor : 1.0);

    public LensProfile Clone() => (LensProfile)MemberwiseClone();

    public static List<LensProfile> Presets() => new()
    {
        new() { Name = "SIGMA 20mm F1.8 EX DG + VILTROX EF-E II（0.71x）", FocalLengthMm = 20, AdapterFactor = 0.71 },
        new() { Name = "14mm", FocalLengthMm = 14 },
        new() { Name = "20mm", FocalLengthMm = 20 },
        new() { Name = "24mm", FocalLengthMm = 24 },
        new() { Name = "35mm", FocalLengthMm = 35 },
    };
}

/// <summary>画角の計算結果。</summary>
public sealed record FieldOfView(double WidthDeg, double HeightDeg, double DiagonalDeg, double ArcsecPerPixel,
    double EffectiveWidthMm, double EffectiveHeightMm)
{
    /// <summary>
    /// カメラとレンズから、出力映像（frameWidth × frameHeight）に写る画角を求める。
    /// </summary>
    /// <remarks>
    /// HDMI の出力は、センサー（クロップ後）の中で出力映像と同じ縦横比の最も大きい範囲を写すものとする。
    /// 3:2 のセンサーを 16:9 で出力するなら、幅はセンサーいっぱい・高さは幅 × 9/16（上下を切る）。
    /// 1 画素あたりの角度は、画面中心での値（広角ほど周辺では小さくなる）。
    /// </remarks>
    public static FieldOfView? Compute(CameraProfile camera, LensProfile lens, int frameWidth, int frameHeight)
    {
        if (camera.SensorWidthMm <= 0 || camera.SensorHeightMm <= 0 || lens.FocalLengthMm <= 0 || frameWidth <= 0 || frameHeight <= 0)
            return null;
        double crop = camera.CropFactor > 0 ? camera.CropFactor : 1.0;
        double sw = camera.SensorWidthMm / crop, sh = camera.SensorHeightMm / crop;
        double frameAspect = (double)frameWidth / frameHeight;
        double ew, eh;
        if (sw / sh >= frameAspect) { eh = sh; ew = sh * frameAspect; }   // センサーの方が横長：左右を切る
        else { ew = sw; eh = sw / frameAspect; }                         // センサーの方が縦長：上下を切る
        double ed = Math.Sqrt(ew * ew + eh * eh);

        double f = lens.EffectiveFocalLengthMm;
        double Angle(double size) => lens.Projection == LensProjection.Fisheye
            ? 4 * Math.Asin(Math.Min(1, size / 2 / (2 * f))) * 180 / Math.PI   // 等立体角射影 r = 2f·sin(θ/2)
            : 2 * Math.Atan(size / 2 / f) * 180 / Math.PI;
        double pixelUm = ew / frameWidth * 1000;
        return new FieldOfView(Angle(ew), Angle(eh), Angle(ed), Optics.ArcsecPerPixel(pixelUm, f), ew, eh);
    }
}

public static class Optics
{
    /// <summary>1 画素あたりの角度（″）＝ 206.265 × 画素サイズ（µm）÷ 焦点距離（mm）。</summary>
    public static double ArcsecPerPixel(double pixelUm, double focalMm) => 206.265 * pixelUm / focalMm;

    /// <summary>1 画素あたりの角度から、焦点距離（mm）を逆算する。</summary>
    public static double FocalLengthMm(double pixelUm, double arcsecPerPixel) => 206.265 * pixelUm / arcsecPerPixel;
}
