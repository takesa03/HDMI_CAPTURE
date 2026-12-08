using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace HDMICapture.Core.Astrometry;

/// <summary>プレートソルブの結果。</summary>
public sealed record SolveResult
{
    public required bool Success { get; init; }
    public string Message { get; init; } = "";
    public Wcs? Wcs { get; init; }
    public long ElapsedMs { get; init; }
    /// <summary>解けたときに使った画角のヒント（縦、度）と星の数（-s）。</summary>
    public double? UsedFovHintDeg { get; init; }
    public int? UsedMaxStars { get; init; }
    public int Attempts { get; init; }

    public double? CenterRaDeg => Wcs?.Center.Ra;
    public double? CenterDecDeg => Wcs?.Center.Dec;
    public double? PixelScaleArcsec => Wcs?.PixelScaleArcsec;
    /// <summary>北の向き（画像の上方向からの回転、度）。</summary>
    public double? RotationDeg => Wcs?.RotationDeg;
    public double? FieldWidthDeg => Wcs?.FieldWidthDeg;
    public double? FieldHeightDeg => Wcs?.FieldHeightDeg;

    public static SolveResult Fail(string msg, long ms = 0, int attempts = 0) => new() { Success = false, Message = msg, ElapsedMs = ms, Attempts = attempts };
}

/// <summary>
/// ASTAP（astap_cli.exe）でプレートソルブする（AstroPhotoChecker の AstapSolver を元に、HDMI の映像向けに簡略化）。
/// </summary>
/// <remarks>
/// - 結果のファイル（.wcs・.ini）は一時フォルダに出力し、終わったら消す。
/// - 赤経・赤緯の当たりは無いので全天を探す（-r 180）。画角（縦）のヒントは必須に近い。
/// - 広角では、ヒントの画角や使う星の数（-s）が少し違うだけで解けないことがある（実測：縦 50.9° の画像が
///   ヒント 45° では解け、50° では解けない）。1 回は 1 秒未満なので、ヒントと星の数の組み合わせを順に試す。
/// - 最低の優先度・CPU の半分までの別プロセスで、一度に 1 つだけ実行する（流星検出・NDI 送出を邪魔しないため）。
/// </remarks>
public sealed class AstapSolver
{
    public const string DefaultPath = @"C:\Program Files\astap\astap_cli.exe";
    private static readonly SemaphoreSlim OneAtATime = new(1, 1);

    /// <summary>この画角（縦、度）以上なら広視野用の W08 データベースを使う（入っていれば）。</summary>
    public const double WideFieldThresholdDeg = 20;

    /// <summary>解いた画角（縦）が、ヒントの画角からこの割合より離れていたら誤った解とみなす。</summary>
    public const double MaxFovMismatch = 0.3;

    /// <summary>ヒントの画角に掛ける倍率と、使う星の数を試す順番。</summary>
    private static readonly double[] FovFactors = { 1.0, 0.9, 1.1, 0.8, 1.2, 0.7, 1.3 };
    private static readonly int[] MaxStarsTries = { 40, 25, 60 };

    public string ExePath { get; init; } = DefaultPath;
    /// <summary>星データベースの略称（d50・g05・w08 など）。空なら画角から自動で選ぶ。</summary>
    public string? Database { get; init; }
    /// <summary>
    /// レンズの歪みの補正係数（SIP）も求める。広角では画面の端で数十画素ずれるのを防ぐ。
    /// </summary>
    public bool UseSip { get; init; } = true;
    /// <summary>1 回の試行の制限時間。</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);

    public bool IsAvailable => File.Exists(ExePath);

    /// <summary>ASTAP のフォルダにある天体カタログ（deep_sky.csv）のパス。</summary>
    public string CatalogPath => Path.Combine(Path.GetDirectoryName(ExePath) ?? "", "deep_sky.csv");

    /// <summary>W08（広視野用）のデータベースが入っているか。</summary>
    public bool HasWideFieldDatabase =>
        Directory.Exists(Path.GetDirectoryName(ExePath)) &&
        Directory.EnumerateFiles(Path.GetDirectoryName(ExePath)!, "w08_*").Any();

    /// <param name="imagePath">解く画像（FITS・PNG・JPEG など）。</param>
    /// <param name="width">画像の幅（画素）。WCS の画像サイズに使う。</param>
    /// <param name="height">画像の高さ（画素）。</param>
    /// <param name="fovHeightDeg">画角（縦、度）のヒント。null なら ASTAP に推定させる（広角ではまず解けない）。</param>
    /// <param name="validate">解けた結果を確かめる処理。理由（文字列）を返したらその解は捨てて次を試す。</param>
    public async Task<SolveResult> SolveAsync(string imagePath, int width, int height, double? fovHeightDeg, CancellationToken token = default,
        Func<SolveResult, string?>? validate = null)
    {
        if (!IsAvailable) return SolveResult.Fail($"ASTAP が見つかりません: {ExePath}");
        imagePath = Path.GetFullPath(imagePath);
        if (!File.Exists(imagePath)) return SolveResult.Fail($"画像が見つかりません: {imagePath}");

        string? db = !string.IsNullOrWhiteSpace(Database) ? Database
            : fovHeightDeg is { } f && f >= WideFieldThresholdDeg && HasWideFieldDatabase ? "w08"
            : null;

        var tries = new List<(double? Fov, int Stars)>();
        if (fovHeightDeg is { } fov && fov > 0)
        {
            foreach (var factor in FovFactors)
                foreach (var s in MaxStarsTries)
                    tries.Add((fov * factor, s));
        }
        else
        {
            foreach (var s in MaxStarsTries) tries.Add((null, s));
        }

        var sw = Stopwatch.StartNew();
        string lastMessage = "";
        int attempts = 0;
        var rejected = new List<string>();
        await OneAtATime.WaitAsync(token);
        try
        {
            foreach (var (tryFov, stars) in tries)
            {
                token.ThrowIfCancellationRequested();
                attempts++;
                var r = await SolveOnceAsync(imagePath, width, height, tryFov, stars, db, token);
                // 広角では、星の並びの偶然の一致で画角がまるで違う解（実測：縦 50° の画像に 124°）が出ることがある。
                // カメラ・レンズの設定から求めた画角と大きく違う解は捨てて、次の組み合わせを試す
                if (r.Success && fovHeightDeg is { } expected && expected > 0 && r.FieldHeightDeg is { } solved
                    && Math.Abs(solved / expected - 1) > MaxFovMismatch)
                {
                    rejected.Add($"画角が設定と大きく違う解（縦 {solved:F1}°、設定 {expected:F1}°）");
                    continue;
                }
                if (r.Success && validate?.Invoke(r) is { } reason)
                {
                    rejected.Add(reason);
                    continue;
                }
                if (r.Success)
                    return r with { ElapsedMs = sw.ElapsedMilliseconds, Attempts = attempts, UsedFovHintDeg = tryFov, UsedMaxStars = stars };
                lastMessage = r.Message;
            }
        }
        finally
        {
            OneAtATime.Release();
        }
        string detail = rejected.Count > 0 ? $"誤った解を {rejected.Count} 件除外（最後: {rejected[^1]}）" : lastMessage;
        return SolveResult.Fail($"解けませんでした（{attempts} 通り試行）: {detail}", sw.ElapsedMilliseconds, attempts);
    }

    private async Task<SolveResult> SolveOnceAsync(string imagePath, int width, int height, double? fovHeightDeg, int maxStars, string? db, CancellationToken token)
    {
        var tmp = Path.Combine(Path.GetTempPath(), "HDMICapture", "astap", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        var outBase = Path.Combine(tmp, "solve");
        try
        {
            var psi = new ProcessStartInfo(ExePath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = tmp,
            };
            foreach (var a in Arguments(imagePath, outBase, fovHeightDeg, maxStars, db, UseSip)) psi.ArgumentList.Add(a);

            using var p = Process.Start(psi) ?? throw new InvalidOperationException("ASTAP を起動できません");
            LowerLoad(p);
            var stdout = p.StandardOutput.ReadToEndAsync(token);
            var stderr = p.StandardError.ReadToEndAsync(token);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(Timeout);
            try { await p.WaitForExitAsync(cts.Token); }
            catch (OperationCanceledException)
            {
                try { p.Kill(true); } catch (InvalidOperationException) { }
                token.ThrowIfCancellationRequested();
                return SolveResult.Fail($"ASTAP が {Timeout.TotalSeconds:0} 秒以内に終わりませんでした");
            }
            var log = (await stdout) + (await stderr);

            var ini = outBase + ".ini";
            var wcsFile = outBase + ".wcs";
            if (!File.Exists(ini)) return SolveResult.Fail("ASTAP の結果がありません: " + LastLine(log));
            var iniHeader = Wcs.ReadHeaderFile(ini);
            if (iniHeader.GetBool("PLTSOLVD") != true)
                return SolveResult.Fail(iniHeader.GetString("ERROR") ?? iniHeader.GetString("WARNING") ?? LastLine(log));

            var header = File.Exists(wcsFile) ? Wcs.ReadHeaderFile(wcsFile) : iniHeader;
            // 書き出す FITS は上の行から（TOP-DOWN）。JPEG・PNG も上の行から読まれる
            var wcs = Wcs.FromHeader(header, width, height);
            if (wcs == null) return SolveResult.Fail("ASTAP の結果に座標がありません");
            return new SolveResult { Success = true, Wcs = wcs, Message = LastLine(log) };
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// 流星検出と NDI 送出を邪魔しないよう、ASTAP は最も低い優先度で、CPU の半分までで動かす。
    /// </summary>
    private static void LowerLoad(Process p)
    {
        try { p.PriorityClass = ProcessPriorityClass.Idle; } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        try
        {
            int n = Math.Min(Environment.ProcessorCount, 63);
            int half = Math.Max(1, n / 2);
            p.ProcessorAffinity = (IntPtr)((1L << half) - 1);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or PlatformNotSupportedException) { }
    }

    internal static IEnumerable<string> Arguments(string imagePath, string outBase, double? fovHeightDeg, int maxStars, string? db, bool sip)
    {
        var inv = CultureInfo.InvariantCulture;
        yield return "-f"; yield return imagePath;
        yield return "-o"; yield return outBase;
        yield return "-wcs";
        if (!string.IsNullOrEmpty(db)) { yield return "-D"; yield return db; }
        yield return "-fov"; yield return fovHeightDeg is { } f ? f.ToString("0.###", inv) : "0";
        yield return "-r"; yield return "180";
        yield return "-s"; yield return maxStars.ToString(inv);
        if (sip) yield return "-sip";
    }

    private static string LastLine(string log)
        => log.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "";
}
