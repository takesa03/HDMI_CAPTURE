using HDMICapture.Core.Astrometry;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HDMICapture.App
{
    public class AppSettings
    {
        public string MeteorOutputDirectory { get; set; } = "meteor_output";
        public string NdiName { get; set; } = "HDMI Capture";
        public bool AudioEnabled { get; set; } = true;
        public int ExposureSeconds { get; set; } = 4;
        public string? MaskFilePath { get; set; }
        public double OverlayFontScale { get; set; } = 1.0;
        public int OverlayMarginX { get; set; } = 12;
        public int OverlayMarginY { get; set; } = 12;
        public string OverlayFontFace { get; set; } = "HersheySimplex";
        public bool MeteorDetectionEnabled { get; set; } = true;
        public string? RtspUrl { get; set; }
        /// <summary>RTSP を TCP で受信する(インターネット越しでは必須)。</summary>
        public bool RtspUseTcp { get; set; } = true;
        /// <summary>RTSP の受信に使う ffmpeg.exe(空なら自動で探す。見つからなければ OpenCV で受信)。</summary>
        public string? FfmpegPath { get; set; }
        public string? ReviewFolder { get; set; }

        public string NumberedExportFontFamily { get; set; } = "Segoe UI";
        public double NumberedExportFontScale { get; set; } = 1.0;
        public int NumberedExportMarginX { get; set; } = 20;
        public int NumberedExportMarginY { get; set; } = 20;

        // 天体位置(プレートソルブ)とアノテーション
        public List<CameraProfile> Cameras { get; set; } = CameraProfile.Presets();
        public List<LensProfile> Lenses { get; set; } = LensProfile.Presets();
        public string? SelectedCameraName { get; set; }
        public string? SelectedLensName { get; set; }
        public string AstapPath { get; set; } = AstapSolver.DefaultPath;
        public int SkyStackSeconds { get; set; } = 5;
        public int SkyMinStars { get; set; } = 30;
        /// <summary>表示する恒星の数（明るい順）と、メシエ・NGC/IC などの数。</summary>
        public int SkyMaxStars { get; set; } = 25;
        public int SkyMaxDeepSky { get; set; } = 20;
        public bool SkyAnnotationVisible { get; set; } = true;
        /// <summary>歪みグリッドをプレビューに重ねる。</summary>
        public bool DistortionGridVisible { get; set; }
        /// <summary>赤経・赤緯の線をプレビューに重ねる。</summary>
        public bool RaDecGridVisible { get; set; }
        /// <summary>流星検出以下の設定パネルを折りたたむ（プレビューを大きくする）。</summary>
        public bool SettingsPanelsCollapsed { get; set; }
        /// <summary>カメラとレンズの組み合わせごとの、キャリブレーションで求めた歪み。</summary>
        public List<LensDistortion> LensDistortions { get; set; } = new();

        /// <summary>カメラとレンズの組み合わせの歪み（未測定なら null）。</summary>
        public LensDistortion? FindDistortion(string? cameraName, string? lensName) =>
            LensDistortions.LastOrDefault(d => d.CameraName == cameraName && d.LensName == lensName);

        /// <summary>歪みを保存する（同じ組み合わせの古いものは置き換える）。</summary>
        public void SetDistortion(LensDistortion distortion)
        {
            LensDistortions.RemoveAll(d => d.CameraName == distortion.CameraName && d.LensName == distortion.LensName);
            LensDistortions.Add(distortion);
        }

        public void RemoveDistortion(string? cameraName, string? lensName) =>
            LensDistortions.RemoveAll(d => d.CameraName == cameraName && d.LensName == lensName);

        // 選択中のカメラ・レンズ(名前が見つからなければ先頭)。
        [JsonIgnore]
        public CameraProfile? SelectedCamera =>
            Cameras.FirstOrDefault(c => c.Name == SelectedCameraName) ?? Cameras.FirstOrDefault();
        [JsonIgnore]
        public LensProfile? SelectedLens =>
            Lenses.FirstOrDefault(l => l.Name == SelectedLensName) ?? Lenses.FirstOrDefault();
    }

    public static class AppConfig
    {
        private static readonly string ConfigDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HDMICapture");
        private static readonly string ConfigPath = Path.Combine(ConfigDir, "settings.json");

        public static AppSettings Load()
        {
            try
            {
                if (File.Exists(ConfigPath))
                {
                    string json = File.ReadAllText(ConfigPath);
                    var settings = JsonSerializer.Deserialize<AppSettings>(json);
                    if (settings != null) return settings;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"設定読み込みエラー: {ex.Message}");
            }

            return new AppSettings();
        }

        public static void Save(AppSettings settings)
        {
            try
            {
                Directory.CreateDirectory(ConfigDir);
                string json = JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(ConfigPath, json);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"設定保存エラー: {ex.Message}");
            }
        }
    }
}
