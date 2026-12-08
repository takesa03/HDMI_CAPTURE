using System;
using OpenCvSharp;

namespace HDMICapture.Core.Astrometry;

public sealed class FrameStackCompletedEventArgs : EventArgs
{
    /// <summary>加算平均した画像（CV_32FC1、値は 0〜255）。受け取った側で Dispose する。</summary>
    public required Mat Average { get; init; }
    public required int FrameCount { get; init; }
    public required DateTime StartTime { get; init; }
    public required DateTime EndTime { get; init; }
}

/// <summary>
/// 映像のフレームを指定枚数だけグレースケールで足し合わせ、平均画像を作る（ノイズを減らして暗い星を出すため）。
/// </summary>
/// <remarks>
/// <see cref="Add"/> はキャプチャのスレッドから呼ぶ。フレームはその場でコピー（グレースケール化）するので、
/// 呼び出し後に呼び出し側がバッファへオーバーレイを描いても平均画像には写らない。
/// 完了の <see cref="Completed"/> もキャプチャのスレッドで発生するので、重い処理は受け取った側で別スレッドに移す。
/// </remarks>
public sealed class FrameStacker : IDisposable
{
    private readonly object _lock = new();
    private Mat? _sum;
    private int _target;
    private int _count;
    private DateTime _startTime;
    private DateTime _lastTime;

    public event EventHandler<FrameStackCompletedEventArgs>? Completed;

    public bool IsActive
    {
        get { lock (_lock) return _target > 0; }
    }

    /// <summary>今まで足した枚数と、目標の枚数。</summary>
    public (int Count, int Target) Progress
    {
        get { lock (_lock) return (_count, _target); }
    }

    public void Start(int frameCount)
    {
        if (frameCount < 1) throw new ArgumentOutOfRangeException(nameof(frameCount));
        lock (_lock)
        {
            ResetUnlocked();
            _target = frameCount;
        }
    }

    public void Cancel()
    {
        lock (_lock) ResetUnlocked();
    }

    public void Add(byte[] bgraData, int width, int height, DateTime timestamp)
    {
        FrameStackCompletedEventArgs? completed = null;
        lock (_lock)
        {
            if (_target <= 0 || bgraData.Length < width * height * 4) return;

            // 途中で映像の大きさが変わったら、最初から数え直す
            if (_sum != null && (_sum.Width != width || _sum.Height != height))
            {
                _sum.Dispose();
                _sum = null;
                _count = 0;
            }
            if (_sum == null)
            {
                _sum = new Mat(height, width, MatType.CV_32FC1, Scalar.All(0));
                _startTime = timestamp;
            }

            using (var bgra = new Mat(height, width, MatType.CV_8UC4))
            using (var gray = new Mat())
            {
                System.Runtime.InteropServices.Marshal.Copy(bgraData, 0, bgra.Data, width * height * 4);
                Cv2.CvtColor(bgra, gray, ColorConversionCodes.BGRA2GRAY);
                Cv2.Accumulate(gray, _sum, null);
            }
            _count++;
            _lastTime = timestamp;

            if (_count >= _target)
            {
                var avg = new Mat();
                _sum.ConvertTo(avg, MatType.CV_32FC1, 1.0 / _count);
                completed = new FrameStackCompletedEventArgs { Average = avg, FrameCount = _count, StartTime = _startTime, EndTime = _lastTime };
                ResetUnlocked();
            }
        }
        if (completed != null) Completed?.Invoke(this, completed);
    }

    private void ResetUnlocked()
    {
        _sum?.Dispose();
        _sum = null;
        _target = 0;
        _count = 0;
    }

    public void Dispose()
    {
        lock (_lock) ResetUnlocked();
    }
}
