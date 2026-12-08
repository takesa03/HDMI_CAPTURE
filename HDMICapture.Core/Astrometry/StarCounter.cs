using System;
using System.Collections.Generic;
using System.Linq;
using OpenCvSharp;

namespace HDMICapture.Core.Astrometry;

/// <summary>画像の上の星（重心の位置と、背景を引いた明るさの合計）。</summary>
public readonly record struct DetectedStar(double X, double Y, double Flux);

/// <summary>
/// 平均画像に写っている星（点状の光源）を探す。プレートソルブを試す価値があるかの判定と、位置の補正に使う。
/// </summary>
/// <remarks>
/// 背景（ぼかした画像）を引き、背景のばらつき（MAD から求めた σ）の何倍か明るい画素の塊を星とみなす。
/// 雲の縁や飛行機・流星の線のような細長い塊、大きすぎる塊は除く。
/// </remarks>
public static class StarCounter
{
    public sealed record Result(int StarCount, double NoiseSigma);

    /// <param name="gray">CV_32FC1 の平均画像。</param>
    /// <param name="exclusionMask">除外する範囲が白（0 以外）の CV_8UC1 画像（流星検出のマスクと同じ）。null なら全体。</param>
    /// <param name="sigmaThreshold">背景の σ の何倍を星とみなすか。</param>
    public static Result Count(Mat gray, Mat? exclusionMask, double sigmaThreshold = 5)
    {
        var stars = Detect(gray, exclusionMask, out double sigma, sigmaThreshold);
        return new Result(stars.Count, sigma);
    }

    /// <summary>星を探し、明るい順に返す。</summary>
    public static List<DetectedStar> Detect(Mat gray, Mat? exclusionMask, out double noiseSigma, double sigmaThreshold = 5)
    {
        using var background = new Mat();
        Cv2.GaussianBlur(gray, background, new Size(0, 0), 12);
        using var residual = new Mat();
        Cv2.Subtract(gray, background, residual);

        noiseSigma = RobustSigma(residual, exclusionMask);
        // 平均した 8bit の映像は σ がとても小さくなる（量子化のため 0 に近い）ことがあるので、下限を設ける
        double threshold = Math.Max(noiseSigma * sigmaThreshold, 2.0);

        using var binary = new Mat();
        Cv2.Threshold(residual, binary, threshold, 255, ThresholdTypes.Binary);
        using var binary8 = new Mat();
        binary.ConvertTo(binary8, MatType.CV_8UC1);
        if (exclusionMask != null && !exclusionMask.Empty() && exclusionMask.Size() == binary8.Size())
            binary8.SetTo(Scalar.All(0), exclusionMask);

        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        int n = Cv2.ConnectedComponentsWithStats(binary8, labels, stats, centroids, PixelConnectivity.Connectivity8);
        var stars = new List<DetectedStar>();
        for (int i = 1; i < n; i++)
        {
            int area = stats.At<int>(i, (int)ConnectedComponentsTypes.Area);
            int left = stats.At<int>(i, (int)ConnectedComponentsTypes.Left);
            int top = stats.At<int>(i, (int)ConnectedComponentsTypes.Top);
            int w = stats.At<int>(i, (int)ConnectedComponentsTypes.Width);
            int h = stats.At<int>(i, (int)ConnectedComponentsTypes.Height);
            if (area < 1 || area > 200) continue;
            double aspect = (double)Math.Max(w, h) / Math.Max(1, Math.Min(w, h));
            if (aspect > 3) continue;

            // 塊の周り 1 画素まで含めた、背景を引いた明るさの重心
            double sx = 0, sy = 0, sf = 0;
            for (int y = Math.Max(0, top - 1); y <= Math.Min(residual.Height - 1, top + h); y++)
                for (int x = Math.Max(0, left - 1); x <= Math.Min(residual.Width - 1, left + w); x++)
                {
                    double v = residual.At<float>(y, x);
                    if (v <= 0) continue;
                    sx += v * x; sy += v * y; sf += v;
                }
            if (sf > 0) stars.Add(new DetectedStar(sx / sf, sy / sf, sf));
        }
        return stars.OrderByDescending(s => s.Flux).ToList();
    }

    /// <summary>中央値からの絶対偏差（MAD）× 1.4826。外れ値（星そのもの）に引っ張られない σ。</summary>
    private static double RobustSigma(Mat residual, Mat? exclusionMask)
    {
        int step = Math.Max(1, (int)Math.Sqrt(residual.Total() / 200000.0));
        bool useMask = exclusionMask != null && !exclusionMask.Empty() && exclusionMask.Size() == residual.Size();
        var values = new List<float>();
        var row = new float[residual.Width];
        var maskRow = useMask ? new byte[residual.Width] : null;
        for (int y = 0; y < residual.Height; y += step)
        {
            System.Runtime.InteropServices.Marshal.Copy(residual.Ptr(y), row, 0, row.Length);
            if (maskRow != null) System.Runtime.InteropServices.Marshal.Copy(exclusionMask!.Ptr(y), maskRow, 0, maskRow.Length);
            for (int x = 0; x < row.Length; x += step)
            {
                if (maskRow != null && maskRow[x] != 0) continue;
                values.Add(row[x]);
            }
        }
        if (values.Count == 0) return 0;
        values.Sort();
        float median = values[values.Count / 2];
        for (int i = 0; i < values.Count; i++) values[i] = Math.Abs(values[i] - median);
        values.Sort();
        return values[values.Count / 2] * 1.4826;
    }
}
