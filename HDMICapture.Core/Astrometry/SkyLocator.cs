using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenCvSharp;

namespace HDMICapture.Core.Astrometry;

public sealed class SkyLocateOptions
{
    public string AstapPath { get; init; } = AstapSolver.DefaultPath;
    /// <summary>画角（縦、度）のヒント。</summary>
    public double? FovHeightDeg { get; init; }
    /// <summary>これより星が少なければ解かずに終える。</summary>
    public int MinStars { get; init; } = 30;
    /// <summary>表示する恒星の最大の数（明るい順）。</summary>
    public int MaxStars { get; init; } = 25;
    /// <summary>表示するメシエ・NGC/IC などの最大の数（メシエ → NGC/IC → その他、同じ種類は大きい順）。</summary>
    public int MaxDeepSky { get; init; } = 20;
    /// <summary>レンズの歪みの補正（SIP）も ASTAP に求めさせる（広角では星が足りず求まらないことが多い）。</summary>
    public bool UseSip { get; init; } = true;
    /// <summary>キャリブレーション済みの歪み（null なら補正しない）。</summary>
    public LensDistortion? Distortion { get; init; }
    /// <summary>今回の画像で歪みを求める（キャリブレーション）。求めた歪みで位置も特定する。</summary>
    public bool Calibrate { get; init; }
    /// <summary>キャリブレーションの結果に記録するカメラ・レンズの名前。</summary>
    public string CameraName { get; init; } = "";
    public string LensName { get; init; } = "";
}

/// <summary>解の確かめ：名前のある明るい恒星の予測位置に、実際に星が写っているか。</summary>
/// <param name="Checked">確かめた恒星の数（隠れていない・画面の中）。</param>
/// <param name="Matched">近くに星が見つかった数。</param>
/// <param name="MedianOffsetPx">見つかった星のずれの中央値（画素）。</param>
public sealed record SolveCheck(int Checked, int Matched, double MedianOffsetPx, double TolerancePx)
{
    public double MatchRatio => Checked == 0 ? 0 : (double)Matched / Checked;
    /// <summary>確かめた恒星の半分以上（3 個以上）が合えば正しい解とみなす。恒星が少なすぎて確かめられないときも通す。</summary>
    public bool IsGood => Checked < 4 || (Matched >= 3 && MatchRatio >= 0.5);
    public override string ToString() => $"照合 {Matched}/{Checked}（ずれ {MedianOffsetPx:F1}px）";
}

public sealed record SkyLocateResult
{
    public required bool Success { get; init; }
    public required string Message { get; init; }
    public int StarCount { get; init; }
    public SolveResult? Solve { get; init; }
    public IReadOnlyList<Annotation> Annotations { get; init; } = Array.Empty<Annotation>();
    /// <summary>解析に使った平均画像（FITS、次の解析で上書き）。うまく解けないときの確認用。</summary>
    public string? StackImagePath { get; init; }
    /// <summary>使った歪みの補正（補正なしなら null）。</summary>
    public LensDistortion? Distortion { get; init; }
    /// <summary>キャリブレーションで新しく求めた歪み（Calibrate のときだけ）。</summary>
    public LensDistortion? Calibration { get; init; }
    /// <summary>解の確かめの結果。</summary>
    public SolveCheck? Check { get; init; }
    /// <summary>
    /// 赤経・赤緯（度）→ 映像の座標（歪みの補正込み）。画面から大きく外れる・視野の反対側なら null。
    /// </summary>
    public Func<double, double, (double X, double Y)?>? SkyToFrame { get; init; }
    /// <summary>映像の画角（度、中心の画素の大きさから）。歪みを取った画像で解いたときは Solve の画角は広げた画像のもの。</summary>
    public double? FrameFieldWidthDeg { get; init; }
    public double? FrameFieldHeightDeg { get; init; }
}

/// <summary>
/// 平均画像から、星の数を確かめ → （歪みを取って）ASTAP で解き → 解を確かめ → 写っている天体を求める。
/// </summary>
public static class SkyLocator
{
    /// <summary>平均画像を書き出す場所（毎回上書き）。</summary>
    public static string StackImagePath => Path.Combine(Path.GetTempPath(), "HDMICapture", "sky", "stack.fits");

    /// <summary>解の確かめに使う、名前のある恒星の数（明るい順）。</summary>
    private const int CheckStars = 40;

    /// <param name="average">CV_32FC1 の平均画像（0〜255）。</param>
    /// <param name="exclusionMask">除外する範囲が白の CV_8UC1 画像（流星検出のマスク）。null なら全体を使う。</param>
    public static async Task<SkyLocateResult> LocateAsync(Mat average, Mat? exclusionMask, SkyLocateOptions options, CancellationToken token = default)
    {
        var solver = new AstapSolver { ExePath = options.AstapPath, UseSip = options.UseSip };
        if (!solver.IsAvailable)
            return new SkyLocateResult { Success = false, Message = $"ASTAP が見つかりません: {options.AstapPath}" };

        Mat? mask = exclusionMask != null && !exclusionMask.Empty() && exclusionMask.Size() == average.Size() ? exclusionMask : null;

        var detected = StarCounter.Detect(average, mask, out _);
        if (detected.Count < options.MinStars)
            return new SkyLocateResult { Success = false, StarCount = detected.Count, Message = $"星が少ないため中止しました（{detected.Count} 個、必要 {options.MinStars} 個以上）" };

        var catalog = DeepSkyCatalog.Load(solver.CatalogPath);
        if (catalog == null)
            return new SkyLocateResult { Success = false, StarCount = detected.Count, Message = $"天体カタログが見つかりません: {solver.CatalogPath}" };

        int width = average.Width, height = average.Height;

        // マスクの範囲（カメラの表示・地上の景色など）は背景の明るさで塗り、ASTAP に星として拾わせない
        string path = StackImagePath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var forSolve = average.Clone())
        {
            if (mask != null)
            {
                using var inverse = new Mat();
                Cv2.BitwiseNot(mask, inverse);
                forSolve.SetTo(Cv2.Mean(average, inverse), mask);
            }
            FitsWriter.Write16(path, forSolve);
        }

        // ASTAP は元の画像で 1 回だけ解く。写っている星と合わない（誤った）解は捨てて次の条件を試す
        // （歪みで端がずれるので、画面の中央寄りの恒星で確かめる）
        Func<double, double, (double X, double Y)> toFrame = (x, y) => (x, y);
        string? Validate(SolveResult r)
        {
            var check = Check(r.Wcs!, catalog, detected, mask, width, height, toFrame, calibrated: false);
            return check.IsGood ? null : $"写っている星と合わない解を除外（{check}）";
        }
        var solve = await solver.SolveAsync(path, width, height, options.FovHeightDeg, token, Validate);
        if (!solve.Success || solve.Wcs == null)
            return new SkyLocateResult
            {
                Success = false, StarCount = detected.Count, Solve = solve, StackImagePath = path,
                Message = solve.Message + "。平均した間にカメラが動いた・雲が多い・画角の設定が違う、などが考えられます",
            };

        // キャリブレーション：恒星の予測位置と写っている星を突き合わせて、歪みを求める（数ミリ秒）
        LensDistortion? calibration = null;
        if (options.Calibrate)
        {
            var named = NamedStars(solve.Wcs, catalog).ToList();
            var fit = DistortionModel.Fit(named, detected, width, height, minMatches: 8);
            calibration = fit == null ? null : LensDistortion.Calibrate(fit.Pairs, width, height, options.CameraName, options.LensName);
            if (calibration == null)
                return new SkyLocateResult
                {
                    Success = false, StarCount = detected.Count, Solve = solve, StackImagePath = path,
                    Message = $"歪みを求められませんでした（突き合わせられた恒星 {fit?.MatchedStars ?? 0} 個、8 個以上必要）。星の多い晴れた空で試してください",
                };
        }

        // 固定の歪みを注釈の位置に当てる。解の座標は歪みのない位置の 1 次式なので、
        // 写っている恒星に合わせた 1 次変換（位置・向き・大きさの微調整）の後に歪みを付ける
        LensDistortion? distortion = calibration
            ?? (options.Distortion != null && options.Distortion.IsApplicable(width, height) ? options.Distortion : null);
        bool corrected = false;
        if (distortion != null)
        {
            Func<double, double, (double X, double Y)> distort = (x, y) => distortion.UndistortedToFrame(x, y, width, height);
            var refine = RefineAlignment(solve.Wcs, catalog, detected, mask, width, height, distort,
                (x, y) => distortion.FrameToUndistorted(x, y, width, height));
            if (refine != null)
            {
                toFrame = (x, y) => { var (ax, ay) = refine(x, y); return distort(ax, ay); };
                corrected = true;
            }
        }
        var finalCheck = Check(solve.Wcs, catalog, detected, mask, width, height, toFrame, calibrated: corrected);

        // 建物などに隠れた天体も、本来ある位置に出す（マスクは解析にだけ使う）
        var inFrame = Annotator.Find(solve.Wcs, catalog, 1, new Annotator.Options { MaxObjects = int.MaxValue })
            .Select(a =>
            {
                var (x, y) = toFrame(a.X, a.Y);
                return a with { X = x, Y = y };
            })
            .Where(a => a.X >= 0 && a.Y >= 0 && a.X < width && a.Y < height)
            .ToList();
        // 恒星と、メシエ・NGC/IC などで別々に上限を設ける（Find の並びは種類ごとに目立つ順・恒星は明るい順）
        var annotations = inFrame.Where(a => a.Object.Kind != SkyObjectKind.Star).Take(Math.Max(0, options.MaxDeepSky))
            .Concat(inFrame.Where(a => a.Object.Kind == SkyObjectKind.Star).Take(Math.Max(0, options.MaxStars)))
            .ToList();

        return new SkyLocateResult
        {
            Success = true, StarCount = detected.Count, Solve = solve, Annotations = annotations, StackImagePath = path,
            Message = distortion != null && !corrected ? "解けました（歪みの補正に必要な恒星が足りず、補正なし）" : "解けました",
            Distortion = corrected ? distortion : null, Check = finalCheck, Calibration = calibration,
            SkyToFrame = MakeSkyToFrame(solve.Wcs, toFrame, width, height),
            FrameFieldWidthDeg = solve.Wcs.PixelScaleArcsec * width / 3600, FrameFieldHeightDeg = solve.Wcs.PixelScaleArcsec * height / 3600,
        };
    }

    private static Func<double, double, (double X, double Y)?> MakeSkyToFrame(Wcs wcs, Func<double, double, (double X, double Y)> toFrame, int width, int height)
    {
        // 歪みの式は画面の外では当てにならないので、少し外までに限る
        double mx = width * 0.15, my = height * 0.15;
        return (ra, dec) =>
        {
            if (wcs.SkyToPixel(ra, dec) is not { } p) return null;
            var (ix, iy) = wcs.ToImage(p.X, p.Y);
            if (ix < -mx || iy < -my || ix > width + mx || iy > height + my) return null;
            return toFrame(ix, iy);
        };
    }

    /// <summary>
    /// 名前のある恒星の予測位置と写っている星を、歪みを取った画像の上で突き合わせ、アフィン変換で合わせる。
    /// 突き合わせられた恒星が少ないときは null（調整しない）。
    /// </summary>
    private static Func<double, double, (double X, double Y)>? RefineAlignment(Wcs wcs, DeepSkyCatalog catalog, List<DetectedStar> detected,
        Mat? mask, int width, int height, Func<double, double, (double X, double Y)> toFrame, Func<double, double, (double X, double Y)> frameToSolve)
    {
        var bright = detected.Take(Math.Max(150, CheckStars * 4)).ToList();
        var named = NamedStars(wcs, catalog).Take(CheckStars * 3).ToList();
        double[] a = { 0, 1, 0 }, b = { 0, 0, 1 };   // x' = a0 + a1·x + a2·y、y' = b0 + b1·x + b2·y
        (double X, double Y) Map(double x, double y) => (a[0] + a[1] * x + a[2] * y, b[0] + b[1] * x + b[2] * y);
        bool fitted = false;
        foreach (double tol in new[] { 20.0, 10.0, 5.0, 3.0 })
        {
            var pairs = new List<((double X, double Y) P, (double X, double Y) O)>();
            foreach (var (px, py) in named)
            {
                var (mx, my) = Map(px, py);
                var (fx, fy) = toFrame(mx, my);
                if (fx < 3 || fy < 3 || fx >= width - 3 || fy >= height - 3) continue;
                if (mask != null && mask.At<byte>((int)fy, (int)fx) != 0) continue;
                DetectedStar? best = null;
                double bestD = tol;
                foreach (var d in bright)
                {
                    double dist = Math.Sqrt((d.X - fx) * (d.X - fx) + (d.Y - fy) * (d.Y - fy));
                    if (dist < bestD) { bestD = dist; best = d; }
                }
                if (best is { } o) pairs.Add(((px, py), frameToSolve(o.X, o.Y)));
            }
            if (pairs.Count < 6) break;
            var ata = new double[3, 3]; var atx = new double[3]; var aty = new double[3];
            foreach (var (p, o) in pairs)
            {
                double[] row = { 1, p.X, p.Y };
                for (int i = 0; i < 3; i++)
                {
                    atx[i] += row[i] * o.X; aty[i] += row[i] * o.Y;
                    for (int j = 0; j < 3; j++) ata[i, j] += row[i] * row[j];
                }
            }
            var nx = SolveLinear(ata, atx);
            var ny = SolveLinear(ata, aty);
            if (nx == null || ny == null) break;
            a = nx; b = ny; fitted = true;
        }
        if (!fitted) return null;
        return Map;
    }

    private static double[]? SolveLinear(double[,] m0, double[] y0)
    {
        int n = y0.Length;
        var m = (double[,])m0.Clone(); var y = (double[])y0.Clone();
        for (int c = 0; c < n; c++)
        {
            int p = c;
            for (int r = c + 1; r < n; r++) if (Math.Abs(m[r, c]) > Math.Abs(m[p, c])) p = r;
            if (Math.Abs(m[p, c]) < 1e-12) return null;
            if (p != c) { for (int k = 0; k < n; k++) (m[c, k], m[p, k]) = (m[p, k], m[c, k]); (y[c], y[p]) = (y[p], y[c]); }
            for (int r = c + 1; r < n; r++) { double f = m[r, c] / m[c, c]; for (int k = c; k < n; k++) m[r, k] -= f * m[c, k]; y[r] -= f * y[c]; }
        }
        var x = new double[n];
        for (int r = n - 1; r >= 0; r--) { double sum = y[r]; for (int k = r + 1; k < n; k++) sum -= m[r, k] * x[k]; x[r] = sum / m[r, r]; }
        return x;
    }

    /// <summary>解から求めた、名前のある恒星の位置（解いた画像の座標、明るい順）。</summary>
    private static IEnumerable<(double X, double Y)> NamedStars(Wcs wcs, DeepSkyCatalog catalog) =>
        Annotator.Find(wcs, catalog, 1, new Annotator.Options { MaxObjects = int.MaxValue })
            .Where(a => a.Object.Kind == SkyObjectKind.Star)
            .Select(a => (a.X, a.Y));

    /// <summary>
    /// 名前のある明るい恒星の予測位置の近くに、実際に星が写っているかを確かめる。
    /// 歪みを補正していないときは、端で数十画素ずれるので、画面の中央寄りの恒星だけで確かめる。
    /// </summary>
    private static SolveCheck Check(Wcs wcs, DeepSkyCatalog catalog, List<DetectedStar> detected, Mat? mask, int width, int height,
        Func<double, double, (double X, double Y)> toFrame, bool calibrated)
    {
        double tol = calibrated ? 6 : 10;
        double maxRho = calibrated ? double.MaxValue : 0.7;
        double s = height / 2.0;
        // 明るい恒星は明るい星と合うはずなので、明るい方の星だけと比べる（暗い星との偶然の一致を減らす）
        var bright = detected.Take(Math.Max(150, CheckStars * 4)).ToList();
        int checkedCount = 0;
        var offsets = new List<double>();
        foreach (var (px, py) in NamedStars(wcs, catalog).Take(CheckStars * 2))
        {
            var (x, y) = toFrame(px, py);
            if (x < 3 || y < 3 || x >= width - 3 || y >= height - 3) continue;
            if (Math.Sqrt(Math.Pow(x - width / 2.0, 2) + Math.Pow(y - height / 2.0, 2)) / s > maxRho) continue;
            if (mask != null && mask.At<byte>((int)y, (int)x) != 0) continue;
            if (++checkedCount > CheckStars) { checkedCount--; break; }
            double best = double.MaxValue;
            foreach (var d in bright)
            {
                double dist = Math.Sqrt((d.X - x) * (d.X - x) + (d.Y - y) * (d.Y - y));
                if (dist < best) best = dist;
            }
            if (best <= tol) offsets.Add(best);
        }
        offsets.Sort();
        return new SolveCheck(checkedCount, offsets.Count, offsets.Count > 0 ? offsets[offsets.Count / 2] : double.NaN, tol);
    }
}
