using System;
using System.Collections.Generic;
using System.Linq;
using OpenCvSharp;

namespace HDMICapture.Core.Astrometry;

/// <summary>
/// カメラとレンズの組み合わせで決まる、放射状の歪み（キャリブレーションで一度求めて保存し、以降は固定で使う）。
/// </summary>
/// <remarks>
/// 歪みのない（TAN 投影の）位置 q から、実際に写る位置 a を
///   a = 中心 + s·q·(1 + K1·|q|² + K2·|q|⁴)
/// で求める。q・a は画面の中心からの位置で、s（画像の高さの半分）を 1 とした値。光軸は画面の中心とする。
/// 位置の特定では、ASTAP の解から求めた天体の位置にこの歪みを付けて、映像の上の位置にする（計算は数ミリ秒）。
/// </remarks>
public sealed class LensDistortion
{
    /// <summary>この補正を求めたカメラとレンズの名前（設定の名前）。</summary>
    public string CameraName { get; set; } = "";
    public string LensName { get; set; } = "";
    public double K1 { get; set; }
    public double K2 { get; set; }
    /// <summary>求めたときの映像の大きさ（縦横比が違う映像には使わない）。</summary>
    public int FrameWidth { get; set; }
    public int FrameHeight { get; set; }
    /// <summary>求めたときに使った星の数と、補正後のずれ（二乗平均、画素）。</summary>
    public int MatchedStars { get; set; }
    public double RmsPx { get; set; }
    public DateTime CalibratedAt { get; set; }

    /// <summary>この大きさの映像に使えるか（縦横比が同じ）。</summary>
    public bool IsApplicable(int width, int height) =>
        FrameWidth > 0 && FrameHeight > 0 && width > 0 && height > 0 &&
        Math.Abs((double)width / height - (double)FrameWidth / FrameHeight) < 0.01;

    /// <summary>画面の隅での、歪みによるずれ（画素、高さ <paramref name="height"/> の映像で）。</summary>
    public double CornerShiftPx(int width, int height)
    {
        double s = height / 2.0, rho = Math.Sqrt(Math.Pow(width / 2.0 / s, 2) + 1);
        return Math.Abs(rho * (K1 * rho * rho + K2 * Math.Pow(rho, 4))) * s;
    }

    private double Factor(double rho2) => 1 + K1 * rho2 + K2 * rho2 * rho2;

    /// <summary>歪みのない位置（正規化）→ 実際に写る位置（正規化）。</summary>
    public (double X, double Y) Distort(double qx, double qy)
    {
        double f = Factor(qx * qx + qy * qy);
        return (qx * f, qy * f);
    }

    /// <summary>実際に写る位置（正規化）→ 歪みのない位置（正規化）。半径をニュートン法で戻す。</summary>
    public (double X, double Y) Undistort(double ax, double ay)
    {
        double ra = Math.Sqrt(ax * ax + ay * ay);
        if (ra < 1e-12) return (ax, ay);
        double r = ra;
        for (int i = 0; i < 20; i++)
        {
            double r2 = r * r;
            double g = r * Factor(r2) - ra;
            double dg = 1 + 3 * K1 * r2 + 5 * K2 * r2 * r2;
            if (Math.Abs(dg) < 1e-9) break;
            double next = r - g / dg;
            if (Math.Abs(next - r) < 1e-12) { r = next; break; }
            r = next;
        }
        return (ax * r / ra, ay * r / ra);
    }

    /// <summary>歪みのない位置（映像の座標系）→ 実際に写る位置（映像の座標）。</summary>
    public (double X, double Y) UndistortedToFrame(double x, double y, int width, int height)
    {
        double s = height / 2.0;
        var (ax, ay) = Distort((x - width / 2.0) / s, (y - height / 2.0) / s);
        return (width / 2.0 + ax * s, height / 2.0 + ay * s);
    }

    /// <summary>実際に写る位置（映像の座標）→ 歪みのない位置（映像の座標系）。</summary>
    public (double X, double Y) FrameToUndistorted(double x, double y, int width, int height)
    {
        double s = height / 2.0;
        var (qx, qy) = Undistort((x - width / 2.0) / s, (y - height / 2.0) / s);
        return (width / 2.0 + qx * s, height / 2.0 + qy * s);
    }

    /// <summary>
    /// 予測位置（歪みのない解から）と写っている星の組から、歪みを求める。星が足りない・合わないときは null。
    /// </summary>
    /// <remarks>
    /// 解（直線の変換）は歪んだ星の並びに合わせてあるので、拡大縮小・回転・平行移動のずれも一緒に求める。
    /// 「星の位置の歪みを戻す → 予測位置から戻した位置へのアフィン変換を求める → 歪みの係数を求める」を繰り返す。
    /// </remarks>
    public static LensDistortion? Calibrate(IReadOnlyList<((double X, double Y) Pred, DetectedStar Obs)> pairs,
        int width, int height, string cameraName, string lensName, double maxRmsPx = 3)
    {
        int n = pairs.Count;
        if (n < 8) return null;
        bool useK2 = n >= 12;
        double s = height / 2.0, cx = width / 2.0, cy = height / 2.0;
        var pred = pairs.Select(p => ((p.Pred.X - cx) / s, (p.Pred.Y - cy) / s)).ToArray();
        var obs = pairs.Select(p => ((p.Obs.X - cx) / s, (p.Obs.Y - cy) / s)).ToArray();
        var model = new LensDistortion();
        var q = new (double X, double Y)[n];

        for (int iter = 0; iter < 30; iter++)
        {
            // 写っている位置の歪みを戻し、予測位置からのアフィン変換を求める
            var ataX = new double[3, 3]; var atbX = new double[3]; var atbY = new double[3];
            for (int i = 0; i < n; i++)
            {
                var (ux, uy) = model.Undistort(obs[i].Item1, obs[i].Item2);
                double[] row = { 1, pred[i].Item1, pred[i].Item2 };
                for (int a = 0; a < 3; a++)
                {
                    atbX[a] += row[a] * ux; atbY[a] += row[a] * uy;
                    for (int b = 0; b < 3; b++) ataX[a, b] += row[a] * row[b];
                }
            }
            var ax = Solve(ataX, atbX);
            var ay = Solve(ataX, atbY);
            if (ax == null || ay == null) return null;
            for (int i = 0; i < n; i++)
                q[i] = (ax[0] + ax[1] * pred[i].Item1 + ax[2] * pred[i].Item2, ay[0] + ay[1] * pred[i].Item1 + ay[2] * pred[i].Item2);

            // 歪みの係数：a − q = q·(K1·|q|² + K2·|q|⁴)
            int m = useK2 ? 2 : 1;
            var ata = new double[m, m]; var atb = new double[m];
            for (int i = 0; i < n; i++)
            {
                double r2 = q[i].X * q[i].X + q[i].Y * q[i].Y;
                foreach (var (qc, ac) in new[] { (q[i].X, obs[i].Item1), (q[i].Y, obs[i].Item2) })
                {
                    double[] row = useK2 ? new[] { qc * r2, qc * r2 * r2 } : new[] { qc * r2 };
                    for (int a = 0; a < m; a++)
                    {
                        atb[a] += row[a] * (ac - qc);
                        for (int b = 0; b < m; b++) ata[a, b] += row[a] * row[b];
                    }
                }
            }
            var k = Solve(ata, atb);
            if (k == null) return null;
            double dk = Math.Abs(k[0] - model.K1) + (useK2 ? Math.Abs(k[1] - model.K2) : 0);
            model.K1 = k[0];
            model.K2 = useK2 ? k[1] : 0;
            if (dk < 1e-9) break;
        }

        double rms = Math.Sqrt(Enumerable.Range(0, n).Average(i =>
        {
            var (dx, dy) = model.Distort(q[i].X, q[i].Y);
            return (Math.Pow(dx - obs[i].Item1, 2) + Math.Pow(dy - obs[i].Item2, 2)) * s * s;
        }));
        if (rms > maxRmsPx) return null;
        model.CameraName = cameraName;
        model.LensName = lensName;
        model.FrameWidth = width;
        model.FrameHeight = height;
        model.MatchedStars = n;
        model.RmsPx = rms;
        model.CalibratedAt = DateTime.Now;
        return model;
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
            if (Math.Abs(m[pivot, col]) < 1e-15) return null;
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
