using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;

namespace HDMICapture.Core
{
    /// <summary>
    /// 外部の ffmpeg.exe に RTSP を受信させ、YUV420(I420)の生のフレームを標準出力から読んで BGRA にする
    /// (ATOMCamFinder の FfmpegGrayReader を元に、カラーの映像向けにしたもの)。
    /// BGRA で受け取るより送るデータが少ない(FHD 30fps で約 90MB/s。BGRA なら約 250MB/s)。
    /// </summary>
    internal sealed class FfmpegFrameReader : IDisposable
    {
        private static readonly Regex SizePattern = new(@"Video: rawvideo.*?,\s*(\d{2,5})x(\d{2,5})", RegexOptions.Compiled);
        private static readonly Regex FpsPattern = new(@"(\d+(?:\.\d+)?) fps", RegexOptions.Compiled);

        private readonly Process _process;
        private readonly Stream _stdout;
        private readonly Timer _watchdog;
        private readonly int _readTimeoutMs;
        private readonly byte[] _buffer;
        private long _lastDataTicks;
        private volatile bool _killed;

        public int Width { get; }
        public int Height { get; }
        public double FrameRate { get; }

        private FfmpegFrameReader(Process process, int width, int height, double fps, int readTimeoutMs)
        {
            _process = process;
            _stdout = process.StandardOutput.BaseStream;
            Width = width;
            Height = height;
            FrameRate = fps;
            _readTimeoutMs = readTimeoutMs;
            _buffer = new byte[width * height * 3 / 2];
            _lastDataTicks = Environment.TickCount64;
            // 読む処理を止めずに打ち切るため、データが来なくなったら ffmpeg を止める(Read が 0 を返して終わる)
            _watchdog = new Timer(_ =>
            {
                if (Environment.TickCount64 - Interlocked.Read(ref _lastDataTicks) > _readTimeoutMs) Kill();
            }, null, 500, 500);
        }

        /// <summary>ffmpeg を起動し、出力の画像の大きさが分かるまで待つ。開けなければ例外。</summary>
        public static FfmpegFrameReader Open(string exe, string url, bool tcp, int openTimeoutMs, int readTimeoutMs, Action<string> log)
        {
            var args = new List<string> { "-hide_banner", "-nostdin", "-nostats", "-loglevel", "info" };
            args.AddRange(new[] { "-rtsp_transport", tcp ? "tcp" : "udp" });
            args.AddRange(new[] { "-analyzeduration", "2000000", "-probesize", "1000000" });
            args.AddRange(new[] { "-i", url, "-an", "-sn", "-dn", "-f", "rawvideo", "-pix_fmt", "yuv420p", "pipe:1" });

            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);

            var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            var ready = new ManualResetEventSlim(false);
            int w = 0, h = 0;
            double fps = 0;
            bool inOutput = false;
            var lines = new Queue<string>();

            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is not { } line) { ready.Set(); return; }
                lock (lines)
                {
                    lines.Enqueue(line);
                    while (lines.Count > 6) lines.Dequeue();
                }
                if (line.StartsWith("Input #", StringComparison.Ordinal)) inOutput = false;
                if (line.StartsWith("Output #", StringComparison.Ordinal)) inOutput = true;
                if (line.Contains("Video:", StringComparison.Ordinal))
                {
                    if (fps <= 0 && FpsPattern.Match(line) is { Success: true } fm
                        && double.TryParse(fm.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var f)) fps = f;
                    if (inOutput && SizePattern.Match(line) is { Success: true } sm)
                    {
                        w = int.Parse(sm.Groups[1].Value);
                        h = int.Parse(sm.Groups[2].Value);
                        ready.Set();
                    }
                }
            };
            process.Exited += (_, _) => ready.Set();

            var sw = Stopwatch.StartNew();
            process.Start();
            process.BeginErrorReadLine();

            bool ok = ready.Wait(openTimeoutMs) && w > 0 && h > 0 && w % 2 == 0 && h % 2 == 0 && !process.HasExited;
            double sec = sw.Elapsed.TotalSeconds;
            if (!ok)
            {
                try { process.Kill(true); } catch { }
                process.Dispose();
                string tail;
                lock (lines) tail = string.Join(" / ", lines);
                log($"ffmpeg で開けませんでした（{sec:0.0} 秒）: {tail}");
                throw new InvalidOperationException($"RTSP を開けませんでした（ffmpeg、{sec:0.0} 秒）");
            }

            var reader = new FfmpegFrameReader(process, w, h, fps is > 0 and <= 120 ? fps : 0, readTimeoutMs);
            log($"ffmpeg で開きました（{sec:0.0} 秒、{w}×{h}、{fps:0.#} fps）");
            return reader;
        }

        /// <summary>1 フレーム読んで BGRA にする。切れた・止まったら false。</summary>
        public bool ReadFrame(Mat bgra)
        {
            int got = 0;
            while (got < _buffer.Length)
            {
                int n;
                try { n = _stdout.Read(_buffer, got, _buffer.Length - got); }
                catch (Exception) { return false; }
                if (n <= 0) return false;
                got += n;
                Interlocked.Exchange(ref _lastDataTicks, Environment.TickCount64);
            }
            using var yuv = Mat.FromPixelData(Height * 3 / 2, Width, MatType.CV_8UC1, _buffer);
            Cv2.CvtColor(yuv, bgra, ColorConversionCodes.YUV2BGRA_I420);
            return true;
        }

        public bool TimedOut => _killed;

        public void Kill()
        {
            if (_killed) return;
            _killed = true;
            try { if (!_process.HasExited) _process.Kill(true); } catch { }
        }

        public void Dispose()
        {
            _watchdog.Dispose();
            Kill();
            try { _process.WaitForExit(3000); } catch { }
            _process.Dispose();
        }
    }

    /// <summary>ffmpeg.exe を探す(ATOMCamFinder と同じ順)。</summary>
    public static class FfmpegLocator
    {
        /// <summary>
        /// 指定があればそれ、無ければアプリと同じフォルダ、PATH、winget の場所の順に探す。見つからなければ null。
        /// </summary>
        public static string? Locate(string? configured)
        {
            if (!string.IsNullOrWhiteSpace(configured)) return File.Exists(configured) ? configured : null;

            var candidates = new List<string> { Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe") };
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try { candidates.Add(Path.Combine(dir.Trim('"'), "ffmpeg.exe")); } catch { }
            }
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            candidates.Add(Path.Combine(local, "Microsoft", "WinGet", "Links", "ffmpeg.exe"));
            foreach (var c in candidates)
                if (File.Exists(c)) return c;

            // winget のパッケージのフォルダ(Gyan.FFmpeg など)の中
            try
            {
                string pkgs = Path.Combine(local, "Microsoft", "WinGet", "Packages");
                if (Directory.Exists(pkgs))
                    foreach (var d in Directory.EnumerateDirectories(pkgs, "*FFmpeg*"))
                        foreach (var f in Directory.EnumerateFiles(d, "ffmpeg.exe", SearchOption.AllDirectories))
                            return f;
            }
            catch { }
            return null;
        }
    }
}
