using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace HDMICapture.Core
{
    // RTSPストリーム(例: ATOM Cam2のatomcam_tools)を映像ソースとして読み込む。
    // 接続方式は ATOMCamFinder で実績のあるものに合わせている:
    // - 外部の ffmpeg.exe(5 以降)で受信する。OpenCV に同梱の FFmpeg 4.4 は ATOM Cam の RTSP、
    //   特にインターネット越し(TCP)を開けないことが多いため。見つからなければ OpenCV で受信する
    // - ホスト名は先に IPv4 アドレスに解決して URL に入れる(DDNS の名前でつまずかないように)
    // - 開くのに 10 秒以上かかることがあるので、接続・再接続は受信スレッドで行い、間隔を少しずつ延ばして試し続ける
    // - 5 秒映像が届かなければ止めてつなぎ直す
    // ログは %AppData%\HDMICapture\logs\rtsp-yyyyMMdd.log。
    public class StreamingVideoCapture : IVideoSource
    {
        private const int FfmpegOpenTimeoutMs = 15000;
        private const int OpenCvOpenTimeoutMs = 10000;
        private const int ReadTimeoutMs = 5000;
        private static readonly int[] ReconnectDelaysMs = { 500, 500, 500, 1000, 1000, 2000, 3000, 5000 };
        private static readonly Dictionary<string, string> ResolvedHosts = new();

        private readonly string _url;
        private readonly bool _useTcp;
        private readonly string? _ffmpegPath;
        private readonly object _lock = new();
        private CancellationTokenSource? _cts;
        private Task? _task;
        private OpenCvSharp.VideoCapture? _capture;
        private FfmpegFrameReader? _ffmpeg;
        private volatile bool _isRunning;
        private bool _disposed;
        private int _failures;
        private bool _gotFrame;
        private TaskCompletionSource<bool> _firstFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public event EventHandler<VideoFrameEventArgs>? FrameReceived;
        public event EventHandler<string>? ErrorOccurred;
        /// <summary>接続の状況(接続中・接続しました・再接続します など)。</summary>
        public event EventHandler<string>? StatusChanged;

        public string DeviceName => _url;
        public bool IsRunning => _isRunning;
        public int Width => ActualWidth;
        public int Height => ActualHeight;
        public double FrameRate => ActualFrameRate;
        public int ActualWidth { get; private set; }
        public int ActualHeight { get; private set; }
        public double ActualFrameRate { get; private set; }
        /// <summary>外部の ffmpeg.exe で受信しているか(見つからなければ OpenCV)。</summary>
        public bool UsesFfmpeg => _ffmpegPath != null;
        public string? FfmpegPath => _ffmpegPath;

        public static string LogDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HDMICapture", "logs");

        /// <param name="useTcp">RTSP を TCP で受ける(インターネット越しでは必須。ルーターは TCP の転送だけでよい)。</param>
        /// <param name="ffmpegPath">ffmpeg.exe の場所。空なら自動で探し、見つからなければ OpenCV で受信する。</param>
        public StreamingVideoCapture(string url, bool useTcp = true, string? ffmpegPath = null)
        {
            _url = url;
            _useTcp = useTcp;
            _ffmpegPath = FfmpegLocator.Locate(ffmpegPath);
        }

        // 受信を始める(接続は受信スレッドで行うので、すぐ戻る)。WaitForFirstFrameAsync で映像が届くのを待つ。
        public void Start()
        {
            if (_isRunning) return;
            lock (_lock)
            {
                _isRunning = true;
                _failures = 0;
                _gotFrame = false;
                _firstFrame = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _cts = new CancellationTokenSource();
                var token = _cts.Token;
                _task = Task.Factory.StartNew(() => Run(token), token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }
        }

        /// <summary>最初の映像が届くまで待つ(届いたら true、時間切れ・停止なら false)。</summary>
        public async Task<bool> WaitForFirstFrameAsync(TimeSpan timeout, CancellationToken token = default)
        {
            var tcs = _firstFrame;
            var done = await Task.WhenAny(tcs.Task, Task.Delay(timeout, token)).ConfigureAwait(false);
            return done == tcs.Task && tcs.Task.Result;
        }

        public void Stop()
        {
            if (!_isRunning) return;
            lock (_lock)
            {
                _isRunning = false;
                _cts?.Cancel();
                // 開いている最中の ffmpeg も止めて、受信スレッドを早く終わらせる
                _ffmpeg?.Kill();
                if (_task != null)
                {
                    try { _task.Wait(15000); }
                    catch (OperationCanceledException) { }
                    catch (AggregateException) { }
                }
                _firstFrame.TrySetResult(false);
            }
        }

        private void Run(CancellationToken token)
        {
            using var bgra = new Mat();
            using var frame = new Mat();
            try
            {
                while (!token.IsCancellationRequested && _isRunning)
                {
                    if (_capture == null && _ffmpeg == null)
                    {
                        if (!Connect(token)) continue;
                    }

                    if (_ffmpeg != null)
                    {
                        var data = _ffmpeg.ReadFrame(bgra);
                        if (!data)
                        {
                            if (!_isRunning) break;
                            Fail(token, _gotFrame ? (_ffmpeg.TimedOut ? "映像が止まりました" : "切断されました") : "映像が届きません");
                            continue;
                        }
                        Publish(bgra);
                    }
                    else if (_capture != null)
                    {
                        bool ok;
                        try { ok = _capture.Read(frame) && !frame.Empty(); }
                        catch (Exception) { ok = false; }
                        if (!ok)
                        {
                            if (!_isRunning) break;
                            Fail(token, _gotFrame ? "切断されました" : "映像が届きません");
                            continue;
                        }
                        if (frame.Channels() == 4) frame.CopyTo(bgra);
                        else if (frame.Channels() == 1) Cv2.CvtColor(frame, bgra, ColorConversionCodes.GRAY2BGRA);
                        else Cv2.CvtColor(frame, bgra, ColorConversionCodes.BGR2BGRA);
                        Publish(bgra);
                    }
                }
            }
            finally
            {
                ReleaseCapture();
                _firstFrame.TrySetResult(false);
                Log("受信を終了しました");
            }
        }

        private bool Connect(CancellationToken token)
        {
            Status($"接続中…{(_failures > 0 ? $"（{_failures + 1} 回目）" : "")}");
            string url = ResolveUrl(_url);
            var t0 = DateTime.Now;
            if (_ffmpegPath != null)
            {
                Log($"接続を試みます（ffmpeg: {_ffmpegPath}）: {url} ({(_useTcp ? "tcp" : "udp")})");
                try
                {
                    _ffmpeg = FfmpegFrameReader.Open(_ffmpegPath, url, _useTcp, FfmpegOpenTimeoutMs, ReadTimeoutMs, Log);
                    ActualWidth = _ffmpeg.Width;
                    ActualHeight = _ffmpeg.Height;
                    ActualFrameRate = _ffmpeg.FrameRate > 0 ? _ffmpeg.FrameRate : 30.0;
                    Status($"接続しました（{ActualWidth}×{ActualHeight}、ffmpeg）");
                    return true;
                }
                catch (Exception ex)
                {
                    _ffmpeg = null;
                    if (!_isRunning) return false;
                    Fail(token, ex.Message);
                    return false;
                }
            }

            // OpenCV(同梱の FFmpeg 4.4)。timeout は FFmpeg 4 では「待ち受け」の意味になって接続を壊すので使わない
            Log($"接続を試みます（OpenCV）: {url} ({(_useTcp ? "tcp" : "udp")})");
            Environment.SetEnvironmentVariable("OPENCV_FFMPEG_CAPTURE_OPTIONS",
                $"rtsp_transport;{(_useTcp ? "tcp" : "udp")}|stimeout;5000000|analyzeduration;2000000|probesize;1000000");
            // 53 = CAP_PROP_OPEN_TIMEOUT_MSEC, 54 = CAP_PROP_READ_TIMEOUT_MSEC(既定はどちらも 30 秒)
            var cap = new OpenCvSharp.VideoCapture(url, VideoCaptureAPIs.FFMPEG, new[] { 53, OpenCvOpenTimeoutMs, 54, ReadTimeoutMs });
            bool opened = cap.IsOpened();
            double sec = (DateTime.Now - t0).TotalSeconds;
            if (!opened)
            {
                cap.Dispose();
                if (!_isRunning) return false;
                Fail(token, $"RTSP を開けませんでした（OpenCV、{sec:0.0} 秒）。ffmpeg.exe を入れると、つながりやすくなります（winget install Gyan.FFmpeg）");
                return false;
            }
            cap.Set(VideoCaptureProperties.BufferSize, 1);
            _capture = cap;
            ActualWidth = (int)cap.Get(VideoCaptureProperties.FrameWidth);
            ActualHeight = (int)cap.Get(VideoCaptureProperties.FrameHeight);
            // 環境によっては FPS が異常値(例: 9000)を返すので上限を設ける
            double fps = cap.Get(VideoCaptureProperties.Fps);
            ActualFrameRate = fps > 0 && fps <= 120 ? fps : 30.0;
            Log($"OpenCV で開きました（{sec:0.0} 秒、{ActualWidth}×{ActualHeight}、{fps:0.#} fps）");
            Status($"接続しました（{ActualWidth}×{ActualHeight}、OpenCV）");
            return true;
        }

        private void Publish(Mat bgra)
        {
            if (!_gotFrame)
            {
                _gotFrame = true;
                _failures = 0;
                _firstFrame.TrySetResult(true);
            }
            var data = new byte[bgra.Total() * bgra.ElemSize()];
            System.Runtime.InteropServices.Marshal.Copy(bgra.Data, data, 0, data.Length);
            try
            {
                FrameReceived?.Invoke(this, new VideoFrameEventArgs
                {
                    FrameData = data, Width = bgra.Width, Height = bgra.Height, Timestamp = DateTime.Now.Ticks,
                });
            }
            catch (Exception ex)
            {
                Log($"フレームの処理でエラー: {ex.Message}");
            }
        }

        // 失敗したら受信をやめ、少し待ってからつなぎ直す(待ち時間は失敗が続くほど延ばす)
        private void Fail(CancellationToken token, string reason)
        {
            ReleaseCapture();
            int delay = ReconnectDelaysMs[Math.Min(_failures, ReconnectDelaysMs.Length - 1)];
            _failures++;
            _gotFrame = false;
            string msg = $"{reason}。{delay / 1000.0:0.#} 秒後に再接続します（{_failures} 回目の失敗）";
            Log(msg);
            ErrorOccurred?.Invoke(this, msg);
            Wait(token, delay);
        }

        // ホスト名を IPv4 アドレスに解決して URL に入れる。失敗が 3 回続くたびに解決し直す(DDNS のアドレスが変わったとき)
        private string ResolveUrl(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return url;
            string host = uri.Host;
            if (IPAddress.TryParse(host, out _)) return url;
            string? ip;
            lock (ResolvedHosts)
            {
                if (_failures >= 3 && _failures % 3 == 0) ResolvedHosts.Remove(host);
                ResolvedHosts.TryGetValue(host, out ip);
            }
            if (ip == null)
            {
                var t0 = DateTime.Now;
                try
                {
                    var task = Dns.GetHostAddressesAsync(host);
                    if (task.Wait(5000))
                        ip = task.Result.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)?.ToString();
                }
                catch (Exception ex)
                {
                    Log($"{host} の名前解決に失敗しました: {ex.GetBaseException().Message}");
                }
                if (ip == null) return url;
                lock (ResolvedHosts) ResolvedHosts[host] = ip;
                Log($"{host} → {ip}（{(DateTime.Now - t0).TotalSeconds:0.0} 秒）");
            }
            var b = new UriBuilder(uri) { Host = ip };
            // UriBuilder は既定のポートを消さないが、ユーザー名・パスワードもそのまま残る
            return b.Uri.ToString();
        }

        private void Status(string s)
        {
            Log(s);
            StatusChanged?.Invoke(this, s);
        }

        private static readonly object LogLock = new();

        private static void Log(string s)
        {
            try
            {
                lock (LogLock)
                {
                    Directory.CreateDirectory(LogDirectory);
                    File.AppendAllText(Path.Combine(LogDirectory, $"rtsp-{DateTime.Now:yyyyMMdd}.log"), $"{DateTime.Now:HH:mm:ss.fff} {s}{Environment.NewLine}");
                }
            }
            catch { }
        }

        private void ReleaseCapture()
        {
            var ff = _ffmpeg;
            _ffmpeg = null;
            if (ff != null)
            {
                var t0 = DateTime.Now;
                ff.Dispose();
                Log($"ffmpeg を止めました（{(DateTime.Now - t0).TotalMilliseconds:0} ms）");
            }
            var cap = _capture;
            _capture = null;
            if (cap != null)
            {
                try { cap.Release(); cap.Dispose(); } catch { }
            }
        }

        private static void Wait(CancellationToken token, int ms)
        {
            try { Task.Delay(ms, token).Wait(); } catch { }
        }

        public void Dispose()
        {
            if (_disposed) return;
            try
            {
                Stop();
                _cts?.Dispose();
                ReleaseCapture();
            }
            catch { }
            _cts = null;
            _task = null;
            _disposed = true;
            GC.SuppressFinalize(this);
        }
    }
}
