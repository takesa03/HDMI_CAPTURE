using System;
using System.Collections.Generic;
using System.Linq;
using OpenCvSharp;

namespace HDMICapture.Core.Astrometry;

/// <summary>
/// プレートソルブの解（TAN 投影）で求めた位置を、実際に写っている位置に直す補正（広角レンズの歪み用）。
/// </summary>
/// <remarks>
/// 広角では ASTAP の解（直線の変換だけ。SIP は星が足りず求まらない）が画面の端で 30 画素ほどずれた（実測）。
/// 名前のある恒星の予測位置と、画像で見つけた星を突き合わせ、
/// 「拡大縮小・回転・平行移動（アフィン）＋ 放射状の歪み（r²・r⁴）」を最小二乗法で求める。
/// 画面中心からの位置 (u, v) は画像の高さの半分を 1 とした値。
///   x' = cx + s·(p0 + p1·u + p2·v + k1·r²·u + k2·r⁴·u)
///   y' = cy + s·(p3 + p4·u + p5·v + k1·r²·v + k2·r⁴·v)
/// </remarks>
public sealed class DistortionModel
{
    private readonly double _cx, _cy, _s;
    private readonly double[] _p;   // p0..p5, k1, k2

    private DistortionModel(double cx, double cy, double s, double[] p)
    {
        _cx = cx; _cy = cy; _s = s; _p = p;
    }

    /// <summary>突き合わせた星の数と、補正後の位置のずれ（二乗平均、画素）。</summary>
    public int MatchedStars { get; private init; }
    public double RmsPx { get; private init; }
    /// <summary>突き合わせた「予測位置（解から）」と「写っている星」の組（キャリブレーションに使う）。</summary>
    public IReadOnlyList<((double X, double Y) Pred, DetectedStar Obs)> Pairs { get; private init; } = Array.Empty<((double, double), DetectedStar)>();

    public static DistortionModel Identity(int width, int height) =>
        new(width / 2.0, height / 2.0, height / 2.0, new double[] { 0, 1, 0, 0, 0, 1, 0, 0 });

    public (double X, double Y) Apply(double x, double y)
    {
        double u = (x - _cx) / _s, v = (y - _cy) / _s;
        double r2 = u * u + v * v, r4 = r2 * r2;
        double xu = _p[0] + _p[1] * u + _p[2] * v + _p[6] * r2 * u + _p[7] * r4 * u;
        double yv = _p[3] + _p[4] * u + _p[5] * v + _p[6] * r2 * v + _p[7] * r4 * v;
        return (_cx + _s * xu, _cy + _s * yv);
    }

    /// <summary>
    /// 予測位置と見つけた星を突き合わせて補正を求める。突き合わせられた星が少ない・ずれが大きいときは null。
    /// </summary>
    /// <param name="predicted">名前のある恒星の、解から求めた位置。</param>
    /// <param name="detected">画像で見つけた星（明るい順）。</param>
    public static DistortionModel? Fit(IReadOnlyList<(double X, double Y)> predicted, IReadOnlyList<DetectedStar> detected,
        int width, int height, int minMatches = 4, double maxRmsPx = 4)
    {
        // 恒星は明るいので、明るい星だけと突き合わせる（暗い星と取り違えないため）
        var bright = detected.Take(Math.Max(300, predicted.Count * 4)).ToList();
        var model = Identity(width, height);
        DistortionModel? best = null;

        // 最初は広く探して大きなずれを直し、段々と狭くして取り違えを除く
        foreach (double radius in new[] { 60.0, 30.0, 15.0, 8.0, 5.0 })
        {
            var pairs = Match(predicted, bright, model, radius, preferBright: radius >= 60);
            if (pairs.Count < minMatches) break;
            var fitted = LeastSquares(pairs, width, height);
            if (fitted == null) break;

            // 外れ値（取り違え）を除いてもう一度
            var res = pairs.Select(p => Residual(fitted, p)).ToList();
            double med = res.OrderBy(r => r).ElementAt(res.Count / 2);
            var kept = pairs.Where((p, i) => res[i] <= Math.Max(3 * med, 2.0)).ToList();
            if (kept.Count >= minMatches && kept.Count < pairs.Count)
                fitted = LeastSquares(kept, width, height) ?? fitted;
            else
                kept = pairs;

            double rms = Math.Sqrt(kept.Average(p => Math.Pow(Residual(fitted, p), 2)));
            model = fitted;
            best = new DistortionModel(fitted._cx, fitted._cy, fitted._s, fitted._p) { MatchedStars = kept.Count, RmsPx = rms, Pairs = kept };
        }
        return best != null && best.RmsPx <= maxRmsPx ? best : null;
    }

    private static double Residual(DistortionModel m, ((double X, double Y) Pred, DetectedStar Obs) p)
    {
        var (x, y) = m.Apply(p.Pred.X, p.Pred.Y);
        return Math.Sqrt((x - p.Obs.X) * (x - p.Obs.X) + (y - p.Obs.Y) * (y - p.Obs.Y));
    }

    private static List<((double X, double Y) Pred, DetectedStar Obs)> Match(IReadOnlyList<(double X, double Y)> predicted,
        IReadOnlyList<DetectedStar> stars, DistortionModel model, double radius, bool preferBright)
    {
        // 予測位置ごとに候補を選び、同じ星が複数に選ばれたら近い方だけ残す
        var chosen = new Dictionary<int, (int PredIndex, double Dist)>();
        for (int i = 0; i < predicted.Count; i++)
        {
            var (px, py) = model.Apply(predicted[i].X, predicted[i].Y);
            int bestJ = -1;
            double bestScore = double.MaxValue, bestDist = 0;
            for (int j = 0; j < stars.Count; j++)
            {
                double d = Math.Sqrt((stars[j].X - px) * (stars[j].X - px) + (stars[j].Y - py) * (stars[j].Y - py));
                if (d > radius) continue;
                // 広く探すときは明るい星を優先（stars は明るい順なので、添字が小さいほど明るい）
                double score = preferBright ? j : d;
                if (score < bestScore) { bestScore = score; bestJ = j; bestDist = d; }
            }
            if (bestJ < 0) continue;
            if (!chosen.TryGetValue(bestJ, out var prev) || bestDist < prev.Dist)
                chosen[bestJ] = (i, bestDist);
        }
        return chosen.Select(kv => (predicted[kv.Value.PredIndex], stars[kv.Key])).ToList();
    }

    private static DistortionModel? LeastSquares(List<((double X, double Y) Pred, DetectedStar Obs)> pairs, int width, int height)
    {
        double cx = width / 2.0, cy = height / 2.0, s = height / 2.0;
        // 星が少ないときは項を減らす（合わせすぎを防ぐ）。
        //   12 個以上: アフィン＋r²＋r⁴、8 個以上: アフィン＋r²、それ未満: 拡大縮小・回転・平行移動だけ
        if (pairs.Count < 8) return Similarity(pairs, cx, cy, s);
        int n = pairs.Count >= 12 ? 8 : 7;
        var ata = new double[n, n];
        var atb = new double[n];
        void Add(double[] row, double b)
        {
            for (int i = 0; i < n; i++)
            {
                atb[i] += row[i] * b;
                for (int j = 0; j < n; j++) ata[i, j] += row[i] * row[j];
            }
        }
        foreach (var (pred, obs) in pairs)
        {
            double u = (pred.X - cx) / s, v = (pred.Y - cy) / s;
            double r2 = u * u + v * v, r4 = r2 * r2;
            Add(new[] { 1, u, v, 0, 0, 0, r2 * u, r4 * u }, (obs.X - cx) / s);
            Add(new[] { 0, 0, 0, 1, u, v, r2 * v, r4 * v }, (obs.Y - cy) / s);
        }
        var x = Solve(ata, atb);
        if (x == null) return null;
        var p = new double[8];
        Array.Copy(x, p, n);
        return new DistortionModel(cx, cy, s, p);
    }

    /// <summary>拡大縮小・回転・平行移動だけの補正（x' = a·u − b·v + tx、y' = b·u + a·v + ty）。</summary>
    private static DistortionModel? Similarity(List<((double X, double Y) Pred, DetectedStar Obs)> pairs, double cx, double cy, double s)
    {
        if (pairs.Count < 2) return null;
        var ata = new double[4, 4];
        var atb = new double[4];
        void Add(double[] row, double b)
        {
            for (int i = 0; i < 4; i++)
            {
                atb[i] += row[i] * b;
                for (int j = 0; j < 4; j++) ata[i, j] += row[i] * row[j];
            }
        }
        foreach (var (pred, obs) in pairs)
        {
            double u = (pred.X - cx) / s, v = (pred.Y - cy) / s;
            Add(new[] { u, -v, 1, 0 }, (obs.X - cx) / s);
            Add(new[] { v, u, 0, 1 }, (obs.Y - cy) / s);
        }
        var x = Solve(ata, atb);
        if (x == null) return null;
        double a = x[0], b = x[1];
        return new DistortionModel(cx, cy, s, new[] { x[2], a, -b, x[3], b, a, 0, 0 });
    }

    /// <summary>連立一次方程式（部分ピボット選択のガウスの消去法）。解けなければ null。</summary>
    private static double[]? Solve(double[,] a, double[] b)
    {
        int n = b.Length;
        var m = (double[,])a.Clone();
        var y = (double[])b.Clone();
        for (int col = 0; col < n; col++)
        {
            int pivot = col;
            for (int r = col + 1; r < n; r++)
                if (Math.Abs(m[r, col]) > Math.Abs(m[pivot, col])) pivot = r;
            if (Math.Abs(m[pivot, col]) < 1e-12) return null;
            if (pivot != col)
            {
                for (int c = 0; c < n; c++) (m[col, c], m[pivot, c]) = (m[pivot, c], m[col, c]);
                (y[col], y[pivot]) = (y[pivot], y[col]);
            }
            for (int r = col + 1; r < n; r++)
            {
                double f = m[r, col] / m[col, col];
                for (int c = col; c < n; c++) m[r, c] -= f * m[col, c];
                y[r] -= f * y[col];
            }
        }
        var x = new double[n];
        for (int r = n - 1; r >= 0; r--)
        {
            double sum = y[r];
            for (int c = r + 1; c < n; c++) sum -= m[r, c] * x[c];
            x[r] = sum / m[r, r];
        }
        return x;
    }
}
