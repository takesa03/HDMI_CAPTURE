using HDMICapture.Core.Astrometry;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace HDMICapture.App
{
    // 直近の位置特定で分かった実測値(焦点距離の補正用)。
    public sealed record SkyMeasurement(double FieldWidthDeg, double FieldHeightDeg, double ArcsecPerPixel, int FrameWidth, int FrameHeight);

    // カメラ・レンズの一覧と、位置特定(ASTAP)の設定を編集するダイアログ。
    // 一覧は複製して編集し、OK のときだけ AppSettings へ書き戻す。
    public partial class CameraLensWindow : Window
    {
        private readonly AppSettings _settings;
        private readonly List<CameraProfile> _cameras;
        private readonly List<LensProfile> _lenses;
        private readonly int _frameWidth;
        private readonly int _frameHeight;
        private readonly SkyMeasurement? _measurement;
        private bool _loading;
        // 測定済みの歪み（OK で確定）と、編集前の名前（名前を変えても歪みを引き継ぐため）
        private readonly List<LensDistortion> _distortions;
        private readonly Dictionary<object, string> _originalNames = new(ReferenceEqualityComparer.Instance);

        public CameraLensWindow(AppSettings settings, int frameWidth, int frameHeight, SkyMeasurement? measurement)
        {
            _settings = settings;
            _cameras = settings.Cameras.Select(c => c.Clone()).ToList();
            _lenses = settings.Lenses.Select(l => l.Clone()).ToList();
            foreach (var c in _cameras) _originalNames[c] = c.Name;
            foreach (var l in _lenses) _originalNames[l] = l.Name;
            _distortions = settings.LensDistortions.ToList();
            _frameWidth = frameWidth > 0 ? frameWidth : 1920;
            _frameHeight = frameHeight > 0 ? frameHeight : 1080;
            _measurement = measurement;
            _loading = true;

            InitializeComponent();

            comboCamera.ItemsSource = _cameras;
            comboLens.ItemsSource = _lenses;
            comboCamera.SelectedIndex = Math.Max(0, _cameras.FindIndex(c => c.Name == settings.SelectedCamera?.Name));
            comboLens.SelectedIndex = Math.Max(0, _lenses.FindIndex(l => l.Name == settings.SelectedLens?.Name));

            textAstapPath.Text = settings.AstapPath;
            textStackSeconds.Text = settings.SkyStackSeconds.ToString(CultureInfo.InvariantCulture);
            textMinStars.Text = settings.SkyMinStars.ToString(CultureInfo.InvariantCulture);
            textMaxStars.Text = settings.SkyMaxStars.ToString(CultureInfo.InvariantCulture);
            textMaxDeepSky.Text = settings.SkyMaxDeepSky.ToString(CultureInfo.InvariantCulture);

            _loading = false;
            LoadCameraFields();
            LoadLensFields();
            UpdateAstapStatus();
            UpdateFov();
        }

        private CameraProfile? Camera => comboCamera.SelectedItem as CameraProfile;
        private LensProfile? Lens => comboLens.SelectedItem as LensProfile;

        private static string Num(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

        private static bool TryNum(string text, out double v) =>
            double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v) && v > 0;

        private void LoadCameraFields()
        {
            if (Camera is not { } c) return;
            _loading = true;
            textCameraName.Text = c.Name;
            textSensorWidth.Text = Num(c.SensorWidthMm);
            textSensorHeight.Text = Num(c.SensorHeightMm);
            textCropFactor.Text = Num(c.CropFactor);
            _loading = false;
        }

        private void LoadLensFields()
        {
            if (Lens is not { } l) return;
            _loading = true;
            textLensName.Text = l.Name;
            textFocalLength.Text = Num(l.FocalLengthMm);
            textAdapterFactor.Text = Num(l.AdapterFactor);
            comboProjection.SelectedIndex = l.Projection == LensProjection.Fisheye ? 1 : 0;
            _loading = false;
        }

        private void ComboCamera_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loading) return;
            LoadCameraFields();
            UpdateFov();
        }

        private void ComboLens_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loading) return;
            LoadLensFields();
            UpdateFov();
        }

        private void CameraField_Changed(object sender, RoutedEventArgs e)
        {
            if (_loading || Camera is not { } c) return;
            if (sender == textCameraName)
            {
                string name = textCameraName.Text.Trim();
                if (name.Length > 0 && name != c.Name) { c.Name = name; RefreshCombo(comboCamera); }
            }
            if (TryNum(textSensorWidth.Text, out var w)) c.SensorWidthMm = w;
            if (TryNum(textSensorHeight.Text, out var h)) c.SensorHeightMm = h;
            if (TryNum(textCropFactor.Text, out var crop)) c.CropFactor = crop;
            UpdateFov();
        }

        private void LensField_Changed(object sender, RoutedEventArgs e)
        {
            if (_loading || Lens is not { } l) return;
            if (sender == textLensName)
            {
                string name = textLensName.Text.Trim();
                if (name.Length > 0 && name != l.Name) { l.Name = name; RefreshCombo(comboLens); }
            }
            if (TryNum(textFocalLength.Text, out var f)) l.FocalLengthMm = f;
            if (TryNum(textAdapterFactor.Text, out var a)) l.AdapterFactor = a;
            l.Projection = comboProjection.SelectedIndex == 1 ? LensProjection.Fisheye : LensProjection.Rectilinear;
            UpdateFov();
        }

        // 名前を変えたときに ComboBox の表示を更新する(選択は保つ)。
        private void RefreshCombo(ComboBox combo)
        {
            _loading = true;
            var selected = combo.SelectedItem;
            combo.Items.Refresh();
            combo.SelectedItem = selected;
            _loading = false;
        }

        private void ButtonAddCamera_Click(object sender, RoutedEventArgs e)
        {
            var c = Camera?.Clone() ?? new CameraProfile { SensorWidthMm = 35.6, SensorHeightMm = 23.8 };
            c.Name = UniqueName("新しいカメラ", _cameras.Select(x => x.Name));
            _cameras.Add(c);
            comboCamera.Items.Refresh();
            comboCamera.SelectedItem = c;
        }

        private void ButtonDeleteCamera_Click(object sender, RoutedEventArgs e)
        {
            if (Camera is not { } c || _cameras.Count <= 1) return;
            _cameras.Remove(c);
            comboCamera.Items.Refresh();
            comboCamera.SelectedIndex = 0;
        }

        private void ButtonAddLens_Click(object sender, RoutedEventArgs e)
        {
            var l = Lens?.Clone() ?? new LensProfile { FocalLengthMm = 20 };
            l.Name = UniqueName("新しいレンズ", _lenses.Select(x => x.Name));
            _lenses.Add(l);
            comboLens.Items.Refresh();
            comboLens.SelectedItem = l;
        }

        private void ButtonDeleteLens_Click(object sender, RoutedEventArgs e)
        {
            if (Lens is not { } l || _lenses.Count <= 1) return;
            _lenses.Remove(l);
            comboLens.Items.Refresh();
            comboLens.SelectedIndex = 0;
        }

        private static string UniqueName(string baseName, IEnumerable<string> names)
        {
            var set = new HashSet<string>(names);
            if (!set.Contains(baseName)) return baseName;
            for (int i = 2; ; i++)
                if (!set.Contains($"{baseName} {i}")) return $"{baseName} {i}";
        }

        private void UpdateFov()
        {
            if (labelFov == null) return;
            labelFovWarning.Visibility = Visibility.Collapsed;
            if (Camera is not { } c || Lens is not { } l || FieldOfView.Compute(c, l, _frameWidth, _frameHeight) is not { } fov)
            {
                labelFov.Text = "数値を確認してください";
                buttonApplyMeasured.IsEnabled = false;
                return;
            }
            labelFov.Text = $"出力 {_frameWidth}×{_frameHeight}（センサーの {Num(Math.Round(fov.EffectiveWidthMm, 2))}×{Num(Math.Round(fov.EffectiveHeightMm, 2))}mm を使用）、" +
                            $"実効焦点距離 {Num(Math.Round(l.EffectiveFocalLengthMm, 2))}mm\n" +
                            $"横 {fov.WidthDeg:F1}° × 縦 {fov.HeightDeg:F1}°（対角 {fov.DiagonalDeg:F1}°）、中心で {fov.ArcsecPerPixel:F1}″/画素";

            var warnings = new List<string>();
            if (l.Projection == LensProjection.Fisheye)
                warnings.Add("魚眼レンズは位置特定に対応していません（ASTAP が解けません）。");
            if (fov.HeightDeg >= AstapSolver.WideFieldThresholdDeg && !new AstapSolver { ExePath = textAstapPath.Text.Trim() }.HasWideFieldDatabase)
                warnings.Add("広角のため W08 データベースが必要ですが、ASTAP のフォルダに見つかりません。");
            if (warnings.Count > 0)
            {
                labelFovWarning.Text = string.Join("\n", warnings);
                labelFovWarning.Visibility = Visibility.Visible;
            }
            UpdateMeasured(fov);
            UpdateDistortion();
        }

        // 選択中の組み合わせの、測定済みの歪み（編集前の名前で探す）
        private LensDistortion? CurrentDistortion()
        {
            if (Camera is not { } c || Lens is not { } l) return null;
            if (!_originalNames.TryGetValue(c, out var cn) || !_originalNames.TryGetValue(l, out var ln)) return null;
            return _distortions.LastOrDefault(d => d.CameraName == cn && d.LensName == ln);
        }

        private void UpdateDistortion()
        {
            var d = CurrentDistortion();
            buttonDeleteDistortion.IsEnabled = d != null;
            if (d == null)
            {
                labelDistortion.Text = "未測定（星の多い晴れた空で、メイン画面の「歪みを測定」を一度実行すると、画面の端の天体の位置ずれを補正します）";
                return;
            }
            labelDistortion.Text = $"測定済み {d.CalibratedAt:yyyy/MM/dd HH:mm}（恒星 {d.MatchedStars} 個、残差 {d.RmsPx:F1}px、" +
                                   $"画面の隅で {d.CornerShiftPx(d.FrameWidth, d.FrameHeight):F0}px の補正）" +
                                   (d.IsApplicable(_frameWidth, _frameHeight) ? "" : "。映像の縦横比が違うため使われません");
        }

        private void ButtonDeleteDistortion_Click(object sender, RoutedEventArgs e)
        {
            if (CurrentDistortion() is { } d) _distortions.Remove(d);
            UpdateDistortion();
        }

        // 実測の 1 画素あたりの角度から、選択中のカメラの画素の大きさで焦点距離を逆算して表示する。
        private void UpdateMeasured(FieldOfView fov)
        {
            if (_measurement is not { } m || m.FrameWidth != _frameWidth || Lens is not { } l)
            {
                labelMeasured.Text = _measurement == null ? "まだありません" : "映像の大きさが違うため使えません";
                buttonApplyMeasured.IsEnabled = false;
                return;
            }
            double focal = MeasuredEffectiveFocal(fov, m);
            labelMeasured.Text = $"横 {m.FieldWidthDeg:F1}° × 縦 {m.FieldHeightDeg:F1}°、中心で {m.ArcsecPerPixel:F1}″/画素 → 実効焦点距離 {focal:F1}mm" +
                                 (Math.Abs(l.AdapterFactor - 1) > 1e-6 ? $"（レンズ単体 {focal / l.AdapterFactor:F1}mm）" : "");
            buttonApplyMeasured.IsEnabled = true;
        }

        private double MeasuredEffectiveFocal(FieldOfView fov, SkyMeasurement m)
        {
            double pixelUm = fov.EffectiveWidthMm / _frameWidth * 1000;
            return Optics.FocalLengthMm(pixelUm, m.ArcsecPerPixel);
        }

        private void ButtonApplyMeasured_Click(object sender, RoutedEventArgs e)
        {
            if (_measurement is not { } m || Camera is not { } c || Lens is not { } l) return;
            if (FieldOfView.Compute(c, l, _frameWidth, _frameHeight) is not { } fov) return;
            l.FocalLengthMm = Math.Round(MeasuredEffectiveFocal(fov, m) / (l.AdapterFactor > 0 ? l.AdapterFactor : 1), 2);
            LoadLensFields();
            UpdateFov();
        }

        private void ButtonBrowseAstap_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Title = "astap_cli.exe を選択",
                Filter = "ASTAP (astap_cli.exe)|astap_cli.exe|実行ファイル (*.exe)|*.exe",
            };
            try { dialog.InitialDirectory = Path.GetDirectoryName(textAstapPath.Text.Trim()); } catch (ArgumentException) { }
            if (dialog.ShowDialog(this) == true) textAstapPath.Text = dialog.FileName;
        }

        private void TextAstapPath_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_loading) return;
            UpdateAstapStatus();
            UpdateFov();
        }

        private void UpdateAstapStatus()
        {
            var solver = new AstapSolver { ExePath = textAstapPath.Text.Trim() };
            if (!solver.IsAvailable)
            {
                labelAstapStatus.Text = "astap_cli.exe が見つかりません";
                return;
            }
            labelAstapStatus.Text = $"W08（広角用）: {(solver.HasWideFieldDatabase ? "あり" : "なし")}、" +
                                    $"天体カタログ deep_sky.csv: {(File.Exists(solver.CatalogPath) ? "あり" : "なし")}";
        }

        private void ButtonOk_Click(object sender, RoutedEventArgs e)
        {
            // フォーカスを持ったままの名前欄(LostFocus で反映)を確定させる
            CameraField_Changed(textCameraName, e);
            LensField_Changed(textLensName, e);

            if (!int.TryParse(textStackSeconds.Text.Trim(), out int seconds) || seconds < 1 || seconds > 60)
            {
                MessageBox.Show(this, "平均する時間は 1〜60 秒で指定してください。", "入力エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (!int.TryParse(textMinStars.Text.Trim(), out int minStars) || minStars < 0)
            {
                MessageBox.Show(this, "必要な星の数は 0 以上で指定してください。", "入力エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (!int.TryParse(textMaxStars.Text.Trim(), out int maxStars) || maxStars < 0 ||
                !int.TryParse(textMaxDeepSky.Text.Trim(), out int maxDeepSky) || maxDeepSky < 0)
            {
                MessageBox.Show(this, "表示する数は 0 以上で指定してください。", "入力エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (_cameras.Select(c => c.Name).Distinct().Count() != _cameras.Count || _lenses.Select(l => l.Name).Distinct().Count() != _lenses.Count)
            {
                MessageBox.Show(this, "カメラ・レンズの名前が重複しています。", "入力エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            // 名前を変えたカメラ・レンズの歪みは新しい名前で引き継ぎ、消したものの歪みは捨てる
            // 追加したもの（編集前の名前がない）は、既存の名前と重ならないキーにする
            const string NewItem = "\u0001new:";
            var cameraNames = _cameras.ToDictionary(c => _originalNames.TryGetValue(c, out var n) ? n : NewItem + c.Name, c => c.Name);
            var lensNames = _lenses.ToDictionary(l => _originalNames.TryGetValue(l, out var n) ? n : NewItem + l.Name, l => l.Name);
            foreach (var d in _distortions)
            {
                if (cameraNames.TryGetValue(d.CameraName, out var cn)) d.CameraName = cn;
                if (lensNames.TryGetValue(d.LensName, out var ln)) d.LensName = ln;
            }
            _settings.LensDistortions = _distortions
                .Where(d => _cameras.Any(c => c.Name == d.CameraName) && _lenses.Any(l => l.Name == d.LensName)).ToList();
            _settings.Cameras = _cameras;
            _settings.Lenses = _lenses;
            _settings.SelectedCameraName = Camera?.Name;
            _settings.SelectedLensName = Lens?.Name;
            _settings.AstapPath = textAstapPath.Text.Trim();
            _settings.SkyStackSeconds = seconds;
            _settings.SkyMinStars = minStars;
            _settings.SkyMaxStars = maxStars;
            _settings.SkyMaxDeepSky = maxDeepSky;
            AppConfig.Save(_settings);
            DialogResult = true;
        }
    }
}
