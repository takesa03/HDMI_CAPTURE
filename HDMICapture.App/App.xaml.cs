using System;
using System.Windows;

namespace HDMICapture.App
{
    public partial class App : Application
    {
        public App()
        {
            InitializeNDIPath();
            DisableMsmfHardwareTransforms();
            DispatcherUnhandledException += App_DispatcherUnhandledException;
        }

        // OpenCVのMSMFバックエンドは既定でハードウェア変換(DXVA)を使うが、これが有効だと
        // デバイスのオープンに約2.5秒、解像度・FPSのSetに1回あたり約2秒かかり、
        // 「開始」からプレビュー表示まで9秒前後待たされていた(実測)。無効にすると
        // オープン約0.4秒・Setはほぼ0秒になる。OpenCVが最初にMSMFを使う前に
        // 設定する必要があるため、アプリ起動直後に行う。利用者が環境変数で明示的に
        // 指定している場合はそちらを優先する。
        private static void DisableMsmfHardwareTransforms()
        {
            const string name = "OPENCV_VIDEOIO_MSMF_ENABLE_HW_TRANSFORMS";
            if (Environment.GetEnvironmentVariable(name) == null)
                Environment.SetEnvironmentVariable(name, "0");
        }

        // ダイアログ等の未処理例外でアプリ全体が落ちるのを防ぐ。
        // キャプチャ・NDI送出中にダイアログ側の不具合で落ちると実害が大きいため、
        // メッセージ表示のうえで継続できるようにする。
        private void App_DispatcherUnhandledException(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
        {
            MessageBox.Show(
                $"予期しないエラーが発生しました:\n{e.Exception}",
                "エラー", MessageBoxButton.OK, MessageBoxImage.Error);
            e.Handled = true;
        }

        private static void InitializeNDIPath()
        {
            try
            {
                // Try to get NDI runtime directory from environment variable
                string? ndiRuntimeDir = Environment.GetEnvironmentVariable("NDI_RUNTIME_DIR_V6")
                    ?? Environment.GetEnvironmentVariable("NDI_RUNTIME_DIR_V5")
                    ?? Environment.GetEnvironmentVariable("NDI_RUNTIME_DIR_V4")
                    ?? Environment.GetEnvironmentVariable("NDI_RUNTIME_DIR_V3")
                    ?? Environment.GetEnvironmentVariable("NDI_RUNTIME_DIR_V2");

                if (!string.IsNullOrEmpty(ndiRuntimeDir))
                {
                    // Add NDI runtime directory to PATH
                    string? currentPath = Environment.GetEnvironmentVariable("PATH");
                    if (!currentPath?.Contains(ndiRuntimeDir, StringComparison.OrdinalIgnoreCase) ?? true)
                    {
                        string newPath = $"{ndiRuntimeDir};{currentPath}";
                        Environment.SetEnvironmentVariable("PATH", newPath);
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Warning: Failed to initialize NDI path: {ex.Message}");
            }
        }
    }
}
